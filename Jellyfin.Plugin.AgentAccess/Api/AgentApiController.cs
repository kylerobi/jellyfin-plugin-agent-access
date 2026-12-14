using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Jellyfin.Plugin.AgentAccess.Data;
using Jellyfin.Plugin.AgentAccess.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AgentAccess.Api;

/// <summary>
/// What an assistant or script calls, with its token in the X-Agent-Token header. Jellyfin's own sign-in isn't used:
/// every action checks the agent token, its scopes and limits first (see <see cref="AgentAuthFilter"/>).
/// </summary>
[ApiController]
[Route("AgentAccess/Api")]
[AllowAnonymous]
[ServiceFilter(typeof(AgentAuthFilter), Order = -3000)]
[Produces("application/json")]
public class AgentApiController : ControllerBase
{
    private readonly ServerReader _reader;
    private readonly AccessStore _store;
    private readonly AuditLog _audit;

    public AgentApiController(ServerReader reader, AccessStore store, AuditLog audit)
    {
        _reader = reader;
        _store = store;
        _audit = audit;
    }

    private AgentToken Token => AgentAuthFilter.CurrentToken(HttpContext);

    /// <summary>This token: its name, expiry, what it may read and whether it may propose changes.</summary>
    [HttpGet("Me")]
    [AgentScope]
    public object Me()
    {
        var t = Token;
        return new
        {
            t.Name,
            t.ExpiresUtc,
            t.CanPropose,
            Scopes = Scopes.All.Select(s => new
            {
                s.Key,
                s.Label,
                s.Sensitive,
                Allowed = t.HasScope(s.Key),
                Until = t.HasScope(s.Key) ? t.Scopes[s.Key] : null,
            }),
            PendingProposals = _store.PendingCount(t.Id),
        };
    }

    /// <summary>How to use this API.</summary>
    [HttpGet("Help")]
    [AgentScope]
    public object Help() => new
    {
        About = "Read-mostly access to this Jellyfin server. Reads are limited to the scopes the administrator allowed for your token; secrets, emails and IP addresses are always blanked out. You can't change anything directly: propose a change and the administrator approves or rejects it in the Dashboard.",
        Auth = "Send the token in the X-Agent-Token header on every request. Never put it in a URL, a file you share, or a message.",
        Read = new[]
        {
            "GET /AgentAccess/Api/Me",
            "GET /AgentAccess/Api/System                         (system)",
            "GET /AgentAccess/Api/Plugins                        (plugins)",
            "GET /AgentAccess/Api/Tasks                          (tasks)",
            "GET /AgentAccess/Api/Libraries                      (libraries)",
            "GET /AgentAccess/Api/Items?search=&type=&libraryId=&missingPrimary=true&start=0&limit=50   (items)",
            "GET /AgentAccess/Api/Logs                           (logs)",
            "GET /AgentAccess/Api/Logs/{fileName}?tail=500&contains=error   (logs)",
            "GET /AgentAccess/Api/Activity?start=0&limit=100&since=2026-01-01T00:00:00Z   (activity)",
            "GET /AgentAccess/Api/Sessions                       (sessions)",
            "GET /AgentAccess/Api/Users                          (users)",
            "GET /AgentAccess/Api/Config/Server                  (config)",
            "GET /AgentAccess/Api/Config/Server/Keys             (config)",
            "GET /AgentAccess/Api/Config/Server/{key}            (config, e.g. encoding, network, branding)",
            "GET /AgentAccess/Api/Config/Plugins/{pluginId}      (config)",
        },
        Propose = new[]
        {
            "POST /AgentAccess/Api/Proposals  { \"title\": \"...\", \"reason\": \"...\", \"method\": \"POST\", \"path\": \"/ScheduledTasks/Running/{taskId}\", \"body\": { ... } }",
            "POST /AgentAccess/Api/ScopeRequests  { \"scope\": \"logs\", \"reason\": \"...\", \"hours\": 1 }",
            "GET /AgentAccess/Api/Proposals, GET /AgentAccess/Api/Proposals/{id}, DELETE /AgentAccess/Api/Proposals/{id} (cancel while pending)",
        },
        Rules = new[]
        {
            "A proposal is a Jellyfin API call (POST, PUT, DELETE or PATCH, path relative to the server root). It runs only after the administrator approves it, with their sign-in, and you can read its result afterwards.",
            "To change settings, send the whole settings object you read from Config, with your edits. Hidden values read as __REDACTED:kind, notes__ (for example __REDACTED:email, valid__ or __REDACTED:secret, set, 35 chars, SPACES at start or end__): they describe the value without showing it, and are not the real value. Sending any __REDACTED...__ value back keeps the value on the server as it is.",
            "Sign-in, passwords, API keys, first-run setup, backups, Agent Access itself and plugins that keep email addresses (Account Requests, Password Reset) can never be proposed.",
            "Plugin settings can be read only for plugins the administrator allowed. For plugins that keep email addresses, every address, user name and sender/recipient field is blanked too. Email addresses are blanked out everywhere.",
            "Explain each proposal in plain words in title and reason: that's what the administrator reads.",
        },
        Scopes = Scopes.All.Select(s => new { s.Key, s.Label, s.Description, s.Sensitive }),
    };

    [HttpGet("System")]
    [AgentScope(Scopes.System)]
    public object SystemInfo() => _reader.System(Token);

    [HttpGet("Plugins")]
    [AgentScope(Scopes.Plugins)]
    public object Plugins() => _reader.Plugins(Token);

    [HttpGet("Tasks")]
    [AgentScope(Scopes.Tasks)]
    public object Tasks() => _reader.Tasks(Token);

    [HttpGet("Libraries")]
    [AgentScope(Scopes.Libraries)]
    public object Libraries() => _reader.Libraries(Token);

    [HttpGet("Items")]
    [AgentScope(Scopes.Items)]
    public IActionResult Items([FromQuery] string? search, [FromQuery] string? type, [FromQuery] Guid? libraryId, [FromQuery] bool? missingPrimary, [FromQuery] int start = 0, [FromQuery] int limit = 50)
    {
        try
        {
            return Ok(_reader.Items(Token, search, type, libraryId, missingPrimary, start, limit));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("Logs")]
    [AgentScope(Scopes.Logs)]
    public object Logs() => _reader.LogFiles();

    [HttpGet("Logs/{name}")]
    [AgentScope(Scopes.Logs)]
    public async Task<IActionResult> Log([FromRoute] string name, [FromQuery] int tail = 500, [FromQuery] string? contains = null, CancellationToken ct = default)
    {
        var r = await _reader.ReadLog(Token, name, tail, contains, ct).ConfigureAwait(false);
        return r is null ? NotFound(new { error = "No log file with that name. GET /AgentAccess/Api/Logs lists them." }) : Ok(r);
    }

    [HttpGet("Activity")]
    [AgentScope(Scopes.Activity)]
    public Task<object> Activity([FromQuery] int start = 0, [FromQuery] int limit = 100, [FromQuery] DateTime? since = null) =>
        _reader.Activity(Token, start, limit, since?.ToUniversalTime());

    [HttpGet("Sessions")]
    [AgentScope(Scopes.Sessions)]
    public object Sessions() => _reader.Sessions(Token);

    [HttpGet("Users")]
    [AgentScope(Scopes.Users)]
    public object Users() => _reader.Users(Token);

    [HttpGet("Config/Server")]
    [AgentScope(Scopes.Config)]
    public IActionResult ServerConfig() => Json(_reader.ServerConfig(Token, null));

    [HttpGet("Config/Server/Keys")]
    [AgentScope(Scopes.Config)]
    public object ServerConfigKeys() => _reader.ConfigKeys();

    [HttpGet("Config/Server/{key}")]
    [AgentScope(Scopes.Config)]
    public IActionResult ServerConfigSection([FromRoute] string key)
    {
        var node = _reader.ServerConfig(Token, key);
        return node is null ? NotFound(new { error = "No settings section with that name. GET /AgentAccess/Api/Config/Server/Keys lists them." }) : Json(node);
    }

    [HttpGet("Config/Plugins/{id}")]
    [AgentScope(Scopes.Config)]
    public IActionResult PluginConfig([FromRoute] Guid id)
    {
        if (!ServerReader.PluginSettingsReadable(id))
        {
            return StatusCode(403, new { error = "The administrator hasn't allowed reading this plugin's settings (Agent Access → Settings)." });
        }

        var node = _reader.PluginConfig(Token, id);
        return node is null ? NotFound(new { error = "No plugin with settings has that id." }) : Json(node);
    }

    // ---------------- Proposals ----------------

    [HttpGet("Proposals")]
    [AgentScope]
    public object MyProposals() => _store.Proposals(Token.Id).Take(100).Select(ForAgent);

    [HttpGet("Proposals/{id}")]
    [AgentScope]
    public IActionResult MyProposal([FromRoute] Guid id)
    {
        var p = _store.Proposal(id);
        return p is null || p.TokenId != Token.Id ? NotFound(new { error = "No such proposal." }) : Ok(ForAgent(p));
    }

    [HttpDelete("Proposals/{id}")]
    [AgentScope(Proposes = true)]
    public IActionResult Cancel([FromRoute] Guid id)
    {
        var p = _store.Proposal(id);
        if (p is null || p.TokenId != Token.Id)
        {
            return NotFound(new { error = "No such proposal." });
        }

        var done = _store.Transition(id, ProposalStatus.Pending, x =>
        {
            x.Status = ProposalStatus.Cancelled;
            x.DecidedUtc = DateTime.UtcNow;
        });
        return done is null ? Conflict(new { error = "Only a pending proposal can be cancelled." }) : Ok(ForAgent(done));
    }

    [HttpPost("Proposals")]
    [AgentScope(Proposes = true)]
    public IActionResult Propose([FromBody] ProposalBody body)
    {
        var t = Token;
        var config = Plugin.Instance!.Configuration;
        var method = (body.Method ?? string.Empty).Trim().ToUpperInvariant();
        var path = (body.Path ?? string.Empty).Trim();
        var json = body.Body is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } b ? b.GetRawText() : string.Empty;

        if (string.IsNullOrWhiteSpace(body.Title))
        {
            return BadRequest(new { error = "Give the proposal a title: one line saying what it changes." });
        }

        var refusal = ChangePolicy.Refuse(method, path, json, config.ExtraBlockedPaths);
        if (refusal is not null)
        {
            _audit.Add(t.Name, t.Id, "propose", $"{method} {path}: refused ({refusal})", "denied", AgentAuthFilter.ClientAddress(HttpContext));
            return BadRequest(new { error = refusal });
        }

        var codeRisk = _reader.CodeRisk(method, path, json);
        if (codeRisk is not null && !config.AllowCodeChanges)
        {
            var why = codeRisk + " Proposals like this are turned off (Agent Access → Settings).";
            _audit.Add(t.Name, t.Id, "propose", $"{method} {ChangePolicy.Split(path).Path}: refused ({why})", "denied", AgentAuthFilter.ClientAddress(HttpContext));
            return BadRequest(new { error = why });
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, new { error = "Too many proposals are waiting. Wait for the administrator, or cancel some." });
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Change,
            TokenId = t.Id,
            TokenName = t.Name,
            Title = Clip(body.Title, 200),
            Reason = Clip(body.Reason, 4000),
            Method = method,
            Path = path,
            Body = json,
            Warning = codeRisk is not null ? "Runs new code or grants full control: " + codeRisk + " Read the whole body below before approving." : ChangePolicy.Warn(method, path),
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        _audit.Add(t.Name, t.Id, "propose", $"{method} {ChangePolicy.Split(path).Path}: {p.Title}", "info", AgentAuthFilter.ClientAddress(HttpContext));
        return Ok(ForAgent(p));
    }

    [HttpPost("ScopeRequests")]
    [AgentScope]
    public IActionResult AskForScope([FromBody] ScopeRequestBody body)
    {
        var t = Token;
        var config = Plugin.Instance!.Configuration;
        var scope = Scopes.Find(body.Scope ?? string.Empty);
        if (scope is null)
        {
            return BadRequest(new { error = "Unknown scope. GET /AgentAccess/Api/Help lists them." });
        }

        if (t.HasScope(scope.Key))
        {
            return BadRequest(new { error = "This token already has that scope." });
        }

        if (_store.Proposals(t.Id).Any(p => p.Kind == ProposalKind.Scope && p.Status == ProposalStatus.Pending && p.Scope == scope.Key))
        {
            return Conflict(new { error = "That scope has already been asked for and is waiting." });
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, new { error = "Too many requests are waiting. Wait for the administrator, or cancel some." });
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Scope,
            TokenId = t.Id,
            TokenName = t.Name,
            Scope = scope.Key,
            Hours = Math.Clamp(body.Hours ?? 1, 0, 24 * 90),
            Title = "Allow reading: " + scope.Label,
            Reason = Clip(body.Reason, 4000),
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        _audit.Add(t.Name, t.Id, "ask-scope", $"{scope.Key} for {(p.Hours == 0 ? "the token's lifetime" : p.Hours + " h")}", "info", AgentAuthFilter.ClientAddress(HttpContext));
        return Ok(ForAgent(p));
    }

    private static object ForAgent(Proposal p) => new
    {
        p.Id,
        Kind = p.Kind.ToString(),
        Status = p.Status.ToString(),
        p.Title,
        p.Reason,
        p.Method,
        p.Path,
        p.Scope,
        p.Hours,
        p.CreatedUtc,
        p.ExpiresUtc,
        p.DecidedUtc,
        p.Note,
        p.ResultStatus,
        p.Result,
        p.FinishedUtc,
    };

    private ContentResult Json(System.Text.Json.Nodes.JsonNode? node) =>
        Content(node?.ToJsonString() ?? "null", "application/json; charset=utf-8");

    private static string Clip(string? s, int max)
    {
        s = (s ?? string.Empty).Trim();
        return s.Length <= max ? s : s[..max];
    }

    public class ProposalBody
    {
        [Required]
        public string? Title { get; set; }

        public string? Reason { get; set; }

        [Required]
        public string? Method { get; set; }

        [Required]
        public string? Path { get; set; }

        public JsonElement? Body { get; set; }
    }

    public class ScopeRequestBody
    {
        [Required]
        public string? Scope { get; set; }

        public string? Reason { get; set; }

        /// <summary>How long, in hours. 0 = until the token expires. Default 1.</summary>
        public int? Hours { get; set; }
    }
}
