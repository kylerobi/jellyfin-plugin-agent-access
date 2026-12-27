using System.Net;
using Jellyfin.Plugin.AgentAccess.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>Marks an agent endpoint with the scope it needs (null = any active token).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AgentScopeAttribute : Attribute
{
    public AgentScopeAttribute(string? scope = null)
    {
        Scope = scope;
    }

    public string? Scope { get; }

    /// <summary>The endpoint proposes something rather than reading.</summary>
    public bool Proposes { get; set; }
}

/// <summary>
/// Checks the agent token on every agent endpoint: kill switch, lockouts, expiry, revocation, allowed networks, rate
/// limit and scope, then records the request in the audit log. Jellyfin's own sign-in isn't used or accepted here.
/// The checks run as an authorization filter, before the request body is read, so nothing an unknown caller sends is
/// parsed.
/// </summary>
public class AgentAuthFilter : IAsyncAuthorizationFilter, IAsyncActionFilter
{
    public const string HeaderName = "X-Agent-Token";
    private const string TokenItem = "AgentAccess.Token";

    private readonly AccessStore _store;
    private readonly AuditLog _audit;
    private readonly RequestLimiter _limiter;

    public AgentAuthFilter(AccessStore store, AuditLog audit, RequestLimiter limiter)
    {
        _store = store;
        _audit = audit;
        _limiter = limiter;
    }

    public static AgentToken CurrentToken(HttpContext context) => (AgentToken)context.Items[TokenItem]!;

    public static string ClientAddress(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null)
        {
            return "unknown";
        }

        return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }

    public static bool InNetworks(string address, IEnumerable<string> networks)
    {
        if (!IPAddress.TryParse(address, out var ip))
        {
            return false;
        }

        foreach (var n in networks)
        {
            var entry = n.Trim();
            if (entry.Length == 0)
            {
                continue;
            }

            if (IPAddress.TryParse(entry, out var single))
            {
                if (single.Equals(ip))
                {
                    return true;
                }
            }
            else if (IPNetwork.TryParse(entry, out var net) && net.Contains(ip))
            {
                return true;
            }
        }

        return false;
    }

    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        Check(context);
        return Task.CompletedTask;
    }

    private void Check(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";

        var meta = context.ActionDescriptor.EndpointMetadata.OfType<AgentScopeAttribute>().FirstOrDefault();
        var action = http.Request.Method + " " + http.Request.Path.Value;
        var from = ClientAddress(http);
        var config = Plugin.Instance!.Configuration;

        if (_limiter.IsLockedOut(from))
        {
            context.Result = Error(429, "locked_out", "Too many wrong tokens from this address. Try again in 15 minutes.", AgentError.SettingsPage + " → Settings → Wrong tokens before an address is locked out", next: "Wait 15 minutes, and check the token file.");
            return;
        }

        var secret = ReadSecret(http.Request);
        if (secret is null)
        {
            if (http.Request.Query.Keys.Any(k => k.Contains("token", StringComparison.OrdinalIgnoreCase) || k.Equals("api_key", StringComparison.OrdinalIgnoreCase)))
            {
                context.Result = Error(400, "token_in_address", $"Send the token in the {HeaderName} header, never in the address.", next: "Remove it from the URL and send the header instead. Treat a token sent in an address as leaked: ask for a new secret.");
            }
            else
            {
                context.Result = Error(401, "missing_token", $"Send your token in the {HeaderName} header.");
            }

            return;
        }

        var token = _store.FindBySecret(secret);
        if (token is null)
        {
            var locked = _limiter.Fail(from, config.FailedAttemptsBeforeLockout);
            _audit.Add("unknown", null, action, locked ? "Wrong token; address locked out for 15 minutes" : "Wrong token", "denied", from);
            context.Result = Error(401, "invalid_token", "That token isn't valid.", AgentError.SettingsPage + " → Tokens", next: "The secret is wrong, was replaced (New secret) or the token was deleted. Ask the administrator for the current secret.");
            return;
        }

        string? refusal = null;
        string code = "forbidden";
        string? setting = null;
        string? nextStep = null;
        var status = 403;
        if (config.Paused)
        {
            refusal = "Access is paused by the server administrator.";
            code = "access_paused";
            setting = AgentError.SettingsPage + " → Resume access (top of the page)";
            status = 503;
        }
        else if (token.RevokedUtc is not null)
        {
            refusal = "This token was revoked.";
            code = "token_revoked";
            setting = AgentError.SettingsPage + " → Tokens";
            nextStep = "Ask the administrator for a new token. Open threads can be moved to it.";
            status = 401;
        }
        else if (token.PausedUtc is not null)
        {
            refusal = "This token is paused by the server administrator.";
            code = "token_paused";
            setting = AgentError.SettingsPage + " → Tokens → Resume";
            status = 503;
        }
        else if (token.ExpiresUtc <= DateTime.UtcNow)
        {
            refusal = "This token has expired. Ask the server administrator to extend it or make a new secret for it.";
            code = "token_expired";
            setting = AgentError.SettingsPage + " → Tokens → Edit (expiry)";
            status = 401;
        }
        else if (token.AllowedNetworks.Count > 0 && !InNetworks(from, token.AllowedNetworks))
        {
            refusal = "This token can't be used from this address.";
            code = "address_not_allowed";
            setting = AgentError.SettingsPage + " → Tokens → Edit → Allowed addresses";
        }
        else if (!_limiter.TryHit(token.Id, token.RequestsPerMinute > 0 ? Math.Min(token.RequestsPerMinute, Math.Max(1, config.RequestsPerMinute)) : Math.Max(1, config.RequestsPerMinute)))
        {
            refusal = "Too many requests. Slow down and try again in a minute.";
            code = "rate_limited";
            setting = AgentError.SettingsPage + " → Settings → Requests per minute per token";
            status = 429;
        }
        else if (meta?.Proposes == true && !token.CanPropose)
        {
            refusal = "This token is read-only: it can't propose changes.";
            code = "read_only_token";
            setting = AgentError.SettingsPage + " → Tokens → Edit → Can propose changes";
        }
        else if (meta?.Scope is not null && token.HideAll)
        {
            refusal = "This token is set to hide everything: it can't read this.";
            code = "everything_hidden";
            setting = AgentError.SettingsPage + " → Tokens → Edit → Hide everything";
            nextStep = "You don't need it for most work. Name what to change or check: GET /AgentAccess/Api/Help. If you're stuck, ask the administrator to share a detail.";
        }
        else if (meta?.Scope is { } scope && !token.HasScope(scope))
        {
            refusal = $"This token isn't allowed to read \"{scope}\". Ask for it with POST /AgentAccess/Api/ScopeRequests; the administrator decides in the Dashboard.";
            code = "scope_missing";
            setting = AgentError.SettingsPage + " → Tokens → Edit → scopes, or approve a scope request on Waiting for you";
            nextStep = $"POST /AgentAccess/Api/ScopeRequests {{\"scope\":\"{scope}\",\"reason\":\"...\",\"hours\":1}}";
        }

        if (refusal is not null)
        {
            // A revoked token counts toward the lockout. An expired one doesn't at a normal pace: the secret was right, it just
            // ran out, and an agent that hasn't noticed yet shouldn't lock itself out. Past its per-minute limit it does count,
            // so an old token can't be used to flood the server or push other entries out of the audit log.
            if (status == 401 && (code != "token_expired" || !_limiter.TryHit(token.Id, Math.Max(1, config.RequestsPerMinute))))
            {
                _limiter.Fail(from, config.FailedAttemptsBeforeLockout);
            }

            _audit.Add(token.Name, token.Id, action, refusal, "denied", from);
            context.Result = Error(status, code, refusal, setting, next: nextStep);
            return;
        }

        if (http.Request.ContentLength > Api.AgentApiController.MaxRequestBytes)
        {
            _audit.Add(token.Name, token.Id, action, "Request too large", "denied", from);
            context.Result = Error(413, "too_large", "Request too large (1 MB at most).", received: new { bytes = http.Request.ContentLength });
            return;
        }

        http.Items[TokenItem] = token;
        _store.Touch(token.Id, from);
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (http.Items[TokenItem] is not AgentToken token)
        {
            context.Result = Error(401, "missing_token", $"Send your token in the {HeaderName} header.");
            return;
        }

        var action = http.Request.Method + " " + http.Request.Path.Value;
        var from = ClientAddress(http);
        var executed = await next().ConfigureAwait(false);
        var code = executed.Exception is not null && !executed.ExceptionHandled
            ? 500
            : (executed.Result as IStatusCodeActionResult)?.StatusCode ?? 200;
        var detail = http.Request.QueryString.HasValue ? http.Request.QueryString.Value! : string.Empty;
        _audit.Add(token.Name, token.Id, action, (detail + " -> " + code).Trim(), code < 400 ? "allowed" : "error", from);
    }

    private static string? ReadSecret(HttpRequest request)
    {
        if (request.Headers.TryGetValue(HeaderName, out var v) && !string.IsNullOrWhiteSpace(v))
        {
            return v.ToString().Trim();
        }

        return null;
    }

    private static ObjectResult Error(int status, string code, string message, string? setting = null, object? received = null, string? next = null) =>
        new(AgentError.Make(code, message, setting, received, next)) { StatusCode = status };
}
