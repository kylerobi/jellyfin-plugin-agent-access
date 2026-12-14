namespace Jellyfin.Plugin.AgentAccess.Data;

/// <summary>One kind of data a token can be allowed to read.</summary>
public sealed record ScopeInfo(string Key, string Label, string Description, bool Sensitive);

/// <summary>
/// Every read scope. Non-sensitive scopes are ticked for new tokens; sensitive ones are off until an administrator allows
/// them for a token (optionally for a limited time).
/// </summary>
public static class Scopes
{
    public const string System = "system";
    public const string Plugins = "plugins";
    public const string Tasks = "tasks";
    public const string Libraries = "libraries";
    public const string Items = "items";
    public const string Logs = "logs";
    public const string Activity = "activity";
    public const string Sessions = "sessions";
    public const string Users = "users";
    public const string Config = "config";
    public const string Paths = "paths";
    public const string Usernames = "usernames";
    public const string Hosts = "hosts";

    public static readonly IReadOnlyList<ScopeInfo> All = new[]
    {
        new ScopeInfo(System, "Server status", "Jellyfin version, operating system, whether a restart is pending.", false),
        new ScopeInfo(Plugins, "Plugins", "Installed plugins, their versions and status.", false),
        new ScopeInfo(Tasks, "Scheduled tasks", "Scheduled tasks, their state and last result.", false),
        new ScopeInfo(Libraries, "Library overview", "Library names, types and item counts (no file paths).", false),
        new ScopeInfo(Items, "Library contents", "Search titles in your libraries and see their metadata and image status.", true),
        new ScopeInfo(Logs, "Server logs", "Read Jellyfin's log files. Secrets, emails and IP addresses are still blanked out.", true),
        new ScopeInfo(Activity, "Activity log", "The Dashboard activity log: sign-ins, playback, errors.", true),
        new ScopeInfo(Sessions, "Active sessions", "Who is watching what, on which device, and how it's being played.", true),
        new ScopeInfo(Users, "Users", "User accounts and their permissions (never passwords).", true),
        new ScopeInfo(Config, "Settings", "Server, branding and plugin settings. Passwords, keys and tokens are always blanked out.", true),
        new ScopeInfo(Paths, "File paths", "Show real file and folder paths instead of hiding them.", true),
        new ScopeInfo(Hosts, "Server addresses", "Show host names, domains and network addresses (service URLs, mail and directory servers, local networks, proxies) instead of hiding them. Addresses of people in logs stay hidden.", true),
        new ScopeInfo(Usernames, "Real user and device names", "Show real user names and device names instead of stand-ins such as user-3f9a and device-0b12.", true),
    };

    public static ScopeInfo? Find(string key) => All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

    public static IEnumerable<string> Defaults => All.Where(s => !s.Sensitive).Select(s => s.Key);
}
