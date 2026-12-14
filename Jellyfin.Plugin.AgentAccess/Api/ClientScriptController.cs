using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AgentAccess.Api;

/// <summary>Serves the web client script that shows waiting proposals to administrators. It holds no data.</summary>
[ApiController]
[Route("AgentAccess")]
public class ClientScriptController : ControllerBase
{
    [HttpGet("client.js")]
    [AllowAnonymous]
    public IActionResult Client()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.Web.client.js")!;
        using var reader = new StreamReader(stream);
        Response.Headers.CacheControl = "no-cache";
        return Content(reader.ReadToEnd(), "text/javascript; charset=utf-8");
    }
}
