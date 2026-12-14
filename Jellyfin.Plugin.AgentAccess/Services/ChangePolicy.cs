using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Decides which Jellyfin API calls may be proposed at all, and which get a warning for the administrator.
/// Built-in blocks can't be turned off: they cover sign-in, passwords, API keys, first-run setup and this plugin itself.
/// </summary>
public static partial class ChangePolicy
{
    public const int MaxBodyBytes = 512 * 1024;

    public static readonly string[] Methods = { "POST", "PUT", "DELETE", "PATCH" };

    /// <summary>
    /// Plugins that keep people's email addresses or mail settings. Nothing can be proposed to their API, their settings,
    /// or to uninstall them, whatever a token's scopes or the Settings tab say. Their settings can be read only if ticked
    /// in Settings, and then every address, user name and sender/recipient field is blanked (Redactor.HideContactFields).
    /// </summary>
    public static readonly IReadOnlyList<(Guid Id, string Name, string ApiPrefix)> PersonalDataPlugins = new[]
    {
        (Guid.Parse("e7320961-a331-4df7-83c5-419a2475020b"), "Account Requests", "/AccountRequests"),
        (Guid.Parse("74fd02ad-e01a-4833-b88b-d85d8cf59157"), "Password Reset", "/PasswordReset"),
    };

    public static bool IsPersonalDataPlugin(Guid id) => PersonalDataPlugins.Any(p => p.Id == id);

    private static readonly string[] BuiltInBlocks =
    {
        "/AgentAccess",
        "/Auth",
        "/Startup",
        "/QuickConnect",
        "/Users/AuthenticateByName",
        "/Users/AuthenticateWithQuickConnect",
        "/Users/ForgotPassword",
        "/Users/Password",
        "/Sessions/Logout",
        "/System/Restore",
        "/Backup",
    };

    /// <summary>Returns why the call can't be proposed, or null when it can.</summary>
    public static string? Refuse(string method, string path, string body, string extraBlocks)
    {
        if (!Methods.Contains(method))
        {
            return "Method must be POST, PUT, DELETE or PATCH. Reading goes through the token's read endpoints.";
        }

        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Length > 2000)
        {
            return "Path must be a Jellyfin API path starting with a single /, such as /ScheduledTasks/Running/{id}.";
        }

        var (bare, _) = Split(path);
        if (!SafePath().IsMatch(bare) || bare.Contains("..", StringComparison.Ordinal) || bare.Contains("/./", StringComparison.Ordinal) || bare.EndsWith("/.", StringComparison.Ordinal))
        {
            return "Path contains characters that aren't allowed.";
        }

        if (path.Contains('#') || path.Contains('\\') || path.Any(char.IsControl))
        {
            return "Path contains characters that aren't allowed.";
        }

        var normal = Normalise(bare);
        foreach (var block in BuiltInBlocks.Concat(Lines(extraBlocks)))
        {
            if (normal.StartsWith(Normalise(block), StringComparison.OrdinalIgnoreCase))
            {
                return $"Changes under {block} can never be proposed.";
            }
        }

        if (PasswordPath().IsMatch(normal))
        {
            return "Password changes can never be proposed.";
        }

        foreach (var (pid, name, prefix) in PersonalDataPlugins)
        {
            if (normal.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || MentionsGuid(path, pid))
            {
                return $"{name} keeps people's email addresses, so nothing can be proposed to it.";
            }
        }

        // Nothing that touches this plugin (its settings, uninstalling or disabling it).
        var id = Plugin.PluginGuid;
        if (normal.Contains(id, StringComparison.OrdinalIgnoreCase) || normal.Contains(id.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase)
            || Uri.UnescapeDataString(path).Contains(id, StringComparison.OrdinalIgnoreCase))
        {
            return "Changes to Agent Access itself can never be proposed.";
        }

        if (System.Text.Encoding.UTF8.GetByteCount(body) > MaxBodyBytes)
        {
            return "Body is too large (512 KB at most).";
        }

        if (body.Length > 0)
        {
            try
            {
                using var _ = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                return "Body must be JSON (or empty).";
            }
        }

        return null;
    }

    /// <summary>
    /// Says why a call destroys or shuts something down (deletes of any kind, shutting the server down, disabling a
    /// user). Refused unless the administrator allowed destructive changes in Settings.
    /// </summary>
    public static string? Destructive(string method, string path, string body)
    {
        var p = Normalise(Split(path).Path);
        if (method == "DELETE")
        {
            return "Deletes something (media, a library, a user, a device, a plugin or similar). This may not be undoable.";
        }

        if (p.StartsWith("/system/shutdown", StringComparison.OrdinalIgnoreCase))
        {
            return "Shuts the server down. It won't come back by itself.";
        }

        if (p.Contains("/delete", StringComparison.OrdinalIgnoreCase) || p.Contains("/remove", StringComparison.OrdinalIgnoreCase) || p.Contains("/uninstall", StringComparison.OrdinalIgnoreCase))
        {
            return "Removes or deletes something. This may not be undoable.";
        }

        if (p.StartsWith("/users", StringComparison.OrdinalIgnoreCase) && DisablesUser().IsMatch(body))
        {
            return "Disables a user account, locking that person out.";
        }

        return null;
    }

    [GeneratedRegex(@"(?i)""IsDisabled""\s*:\s*true")]
    private static partial Regex DisablesUser();

    /// <summary>A warning for risky calls, shown in red on the approval card. Null for ordinary ones.</summary>
    public static string? Warn(string method, string path)
    {
        var normal = Normalise(Split(path).Path);
        if (normal.StartsWith("/users", StringComparison.OrdinalIgnoreCase))
        {
            return "Changes a user account or its permissions. Check it doesn't make anyone an administrator or give access you don't expect.";
        }

        if (normal.StartsWith("/system/shutdown", StringComparison.OrdinalIgnoreCase))
        {
            return "Shuts the server down. It won't come back by itself.";
        }

        if (normal.StartsWith("/system/restart", StringComparison.OrdinalIgnoreCase))
        {
            return "Restarts the server. Anyone watching will be interrupted.";
        }

        if (method == "DELETE")
        {
            return "Deletes something. This may not be undoable.";
        }

        if (normal.StartsWith("/packages", StringComparison.OrdinalIgnoreCase) || normal.StartsWith("/repositories", StringComparison.OrdinalIgnoreCase))
        {
            return "Installs software or changes plugin repositories. Only approve sources you trust.";
        }

        if (normal.StartsWith("/plugins", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (normal.StartsWith("/system/configuration/network", StringComparison.OrdinalIgnoreCase))
        {
            return "Changes network settings. A mistake can make the server unreachable.";
        }

        if (normal.StartsWith("/library/virtualfolders", StringComparison.OrdinalIgnoreCase) || normal.StartsWith("/items", StringComparison.OrdinalIgnoreCase) && method == "DELETE")
        {
            return "Changes libraries or deletes media.";
        }

        if (normal.StartsWith("/devices", StringComparison.OrdinalIgnoreCase) || normal.StartsWith("/apikeys", StringComparison.OrdinalIgnoreCase))
        {
            return "Changes signed-in devices.";
        }

        return null;
    }

    private static bool MentionsGuid(string path, Guid id)
    {
        var p = Uri.UnescapeDataString(path);
        return p.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase) || p.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase);
    }

    public static (string Path, string Query) Split(string path)
    {
        var i = path.IndexOf('?', StringComparison.Ordinal);
        return i < 0 ? (path, string.Empty) : (path[..i], path[i..]);
    }

    internal static string Normalise(string path)
    {
        var p = Uri.UnescapeDataString(path).Replace("//", "/", StringComparison.Ordinal).TrimEnd('/');
        return p.Length == 0 ? "/" : p;
    }

    private static IEnumerable<string> Lines(string s) =>
        (s ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.StartsWith('/'));

    [GeneratedRegex(@"^[A-Za-z0-9/_\-.~]+$")]
    private static partial Regex SafePath();

    [GeneratedRegex(@"(?i)/password\b|/easypassword\b")]
    private static partial Regex PasswordPath();
}
