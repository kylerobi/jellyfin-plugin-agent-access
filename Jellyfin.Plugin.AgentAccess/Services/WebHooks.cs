using System.Text;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>Puts <see cref="WebHooks"/> in front of Jellyfin's own request pipeline.</summary>
public class WebHooksStartupFilter : IStartupFilter
{
    private readonly WebHooks _hooks;

    public WebHooksStartupFilter(WebHooks hooks)
    {
        _hooks = hooks;
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextStep) => _hooks.InvokeAsync(context, nextStep));
        next(app);
    };
}

/// <summary>
/// Adds a script tag for client.js to the web client's index.html. The script shows administrators how many proposals
/// are waiting, on their avatar and in the profile menu. Any failure falls through to Jellyfin's own handling.
/// </summary>
public class WebHooks
{
    private const string Marker = "data-agent-access";

    private readonly IServerConfigurationManager _config;
    private readonly ILogger<WebHooks> _logger;
    private readonly string _version = typeof(WebHooks).Assembly.GetName().Version?.ToString() ?? "1";

    public WebHooks(IServerConfigurationManager config, ILogger<WebHooks> logger)
    {
        _config = config;
        _logger = logger;
    }

    private string BaseUrl
    {
        get
        {
            var b = (((NetworkConfiguration)_config.GetConfiguration("network")).BaseUrl ?? string.Empty).Trim().TrimEnd('/');
            return b.Length == 0 || b.StartsWith('/') ? b : "/" + b;
        }
    }

    public async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var method = context.Request.Method;
        if (Plugin.Instance?.Configuration.ShowWaitingBadge != true || !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method)))
        {
            await next().ConfigureAwait(false);
            return;
        }

        string baseUrl;
        try
        {
            baseUrl = BaseUrl;
        }
        catch (Exception ex) when (ex is InvalidCastException or InvalidOperationException)
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (!path.StartsWith(baseUrl, StringComparison.OrdinalIgnoreCase))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var local = path[baseUrl.Length..];
        if (!local.Equals("/web/", StringComparison.OrdinalIgnoreCase) && !local.Equals("/web/index.html", StringComparison.OrdinalIgnoreCase))
        {
            await next().ConfigureAwait(false);
            return;
        }

        try
        {
            await IndexAsync(context, baseUrl, next).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Agent Access couldn't add its script to {Path}", local);
            if (!context.Response.HasStarted)
            {
                await next().ConfigureAwait(false);
            }
        }
    }

    private async Task IndexAsync(HttpContext context, string baseUrl, Func<Task> next)
    {
        // Ask for the plain file so it can be edited: no compression, no 304, no ranges.
        var headers = context.Request.Headers;
        headers.Remove("Accept-Encoding");
        headers.Remove("If-None-Match");
        headers.Remove("If-Modified-Since");
        headers.Remove("Range");

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var bytes = buffer.ToArray();
        var isHtml = (context.Response.ContentType ?? string.Empty).StartsWith("text/html", StringComparison.OrdinalIgnoreCase);
        var encoded = context.Response.Headers.ContentEncoding.Count > 0;
        if (context.Response.StatusCode == 200 && isHtml && !encoded)
        {
            var html = Encoding.UTF8.GetString(bytes);
            if (!html.Contains(Marker, StringComparison.Ordinal))
            {
                var tag = $"<script defer {Marker} src=\"{baseUrl}/AgentAccess/client.js?v={_version}\"></script>";
                var at = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
                html = at >= 0 ? html.Insert(at, tag) : html + tag;
                bytes = Encoding.UTF8.GetBytes(html);
                context.Response.Headers.ETag = default;
                context.Response.Headers.LastModified = default;
            }
        }

        context.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await original.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
