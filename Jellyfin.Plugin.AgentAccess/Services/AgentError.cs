namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// The shape of every refusal an agent gets: a stable machine-readable <c>code</c>, a plain-words <c>error</c>, and when
/// it helps, the administrator setting that controls it (<c>adminSetting</c>), what the plugin received
/// (<c>received</c>) and what to do next (<c>next</c>).
/// </summary>
public static class AgentError
{
    public const string SettingsPage = "Dashboard → Plugins → Agent Access";

    public static Dictionary<string, object?> Make(string code, string message, string? adminSetting = null, object? received = null, string? next = null, IDictionary<string, object?>? extra = null)
    {
        var d = new Dictionary<string, object?> { ["code"] = code, ["error"] = message };
        if (adminSetting is not null)
        {
            d["adminSetting"] = adminSetting;
        }

        if (received is not null)
        {
            d["received"] = received;
        }

        if (next is not null)
        {
            d["next"] = next;
        }

        if (extra is not null)
        {
            foreach (var (k, v) in extra)
            {
                d[k] = v;
            }
        }

        return d;
    }
}
