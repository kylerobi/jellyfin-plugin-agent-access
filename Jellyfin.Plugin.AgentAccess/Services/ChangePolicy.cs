using System.Text.Json;
using System.Text.Json.Nodes;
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

    public static readonly Guid PasswordResetId = Guid.Parse("74fd02ad-e01a-4833-b88b-d85d8cf59157");

    public static readonly Guid EmailHubId = Guid.Parse("e78845b2-a6c7-4435-8fee-010c030069be");

    /// <summary>
    /// Plugins that keep people's email addresses or mail settings. They're treated like any other plugin, except that
    /// when their settings are read every address, user name and sender/recipient field is also hidden
    /// (Redactor.HideContactFields). Emails and keys are redacted everywhere anyway.
    /// </summary>
    public static readonly IReadOnlyList<(Guid Id, string Name, string ApiPrefix)> PersonalDataPlugins = new[]
    {
        (Guid.Parse("e7320961-a331-4df7-83c5-419a2475020b"), "Account Requests", "/AccountRequests"),
        (PasswordResetId, "Password Reset", "/PasswordReset"),
        (EmailHubId, "Email Hub", "/EmailHub"),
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

        var (bare, query) = Split(path);
        if (query.Length > 0 && !SafeQuery().IsMatch(query))
        {
            return "The query (after ?) may only use printable ASCII without spaces; percent-encode anything else (%20 for a space).";
        }

        if (!SafePath().IsMatch(bare))
        {
            return "Path contains characters that aren't allowed. Use letters, digits, / _ - . ~ and percent-encoding (%20 for a space), as in /Packages/Installed/Custom%20Tabs.";
        }

        // Percent-encoding may only spell out ordinary characters (letters, digits, spaces and - _ . ~), never a slash,
        // a dot-segment or anything else that could change which endpoint is reached.
        var decoded = Uri.UnescapeDataString(bare);
        if (!SafeDecoded().IsMatch(decoded) || decoded.Count(c => c == '/') != bare.Count(c => c == '/')
            || decoded.Contains("..", StringComparison.Ordinal) || decoded.Contains("/./", StringComparison.Ordinal) || decoded.EndsWith("/.", StringComparison.Ordinal))
        {
            return "Path contains characters that aren't allowed. Percent-encoding may only stand for letters, digits, spaces and - _ . ~.";
        }

        // Doubled slashes could slip a path past the blocked prefixes below, so they're never allowed (only %2F could
        // produce one and that is refused above).
        if (bare.Contains("//", StringComparison.Ordinal) || decoded.Contains("//", StringComparison.Ordinal))
        {
            return "Path must not contain // (two slashes in a row).";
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

        // A plugin whose name contains "Password" (Password Reset) is installed by name, so the package path is exempt.
        if (!IsPackageInstallPath(normal) && PasswordPath().IsMatch(normal))
        {
            return "Password changes can never be proposed.";
        }

        // Nothing that touches this plugin (its settings, uninstalling or disabling it).
        var id = Plugin.PluginGuid;
        if (normal.Contains(id, StringComparison.OrdinalIgnoreCase) || normal.Contains(id.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase)
            || Uri.UnescapeDataString(path).Contains(id, StringComparison.OrdinalIgnoreCase))
        {
            return "Changes to Agent Access itself can never be proposed.";
        }

        if (normal.StartsWith("/Packages/Installed/Agent Access", StringComparison.OrdinalIgnoreCase))
        {
            return "Changes to Agent Access itself can never be proposed. Update it from the Dashboard yourself.";
        }

        if (System.Text.Encoding.UTF8.GetByteCount(body) > MaxBodyBytes)
        {
            return "Body is too large (512 KB at most).";
        }

        if (AccountTakeoverPath().IsMatch(normal))
        {
            return "Creating accounts, or changing the address a password reset link is sent to, can never be proposed: either would give the agent a way to sign in.";
        }

        JsonNode? node = null;
        if (body.Length > 0)
        {
            try
            {
                node = JsonNode.Parse(body);
            }
            catch (JsonException)
            {
                return "Body must be JSON (or empty).";
            }
        }

        // ServerConfiguration.IsStartupWizardCompleted defaults to false, so leaving it out reopens first-run setup too.
        // While setup is open, anyone can use the setup pages and browse the server's folders without signing in.
        if (string.Equals(method, "POST", StringComparison.Ordinal) && normal.Equals("/System/Configuration", StringComparison.OrdinalIgnoreCase))
        {
            var wizard = ValuesOf(node, "IsStartupWizardCompleted").ToList();
            if (wizard.Count == 0 || wizard.Any(v => !IsTrue(v)))
            {
                return "Reopening Jellyfin's first-run setup can never be proposed. Send the whole settings object from GET /AgentAccess/Api/Config/Server, with IsStartupWizardCompleted left as true.";
            }
        }

        return null;
    }

    /// <summary>Every value stored under <paramref name="key"/> (any letter case) anywhere in the JSON.</summary>
    public static IEnumerable<JsonNode?> ValuesOf(JsonNode? node, string key)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var kv in o)
                {
                    if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                    {
                        yield return kv.Value;
                    }

                    foreach (var inner in ValuesOf(kv.Value, key))
                    {
                        yield return inner;
                    }
                }

                break;
            case JsonArray a:
                foreach (var x in a)
                {
                    foreach (var inner in ValuesOf(x, key))
                    {
                        yield return inner;
                    }
                }

                break;
        }
    }

    /// <summary>JSON true. Used for "keeps it on" checks such as the setup wizard.</summary>
    public static bool IsTrue(JsonNode? v) => v is JsonValue j && j.TryGetValue<bool>(out var b) && b;

    /// <summary>Anything but false or null: what to treat as "turns it on" when a value could be read loosely.</summary>
    public static bool MaybeTrue(JsonNode? v) => v is not null && !(v is JsonValue j && j.TryGetValue<bool>(out var b) && !b);

    /// <summary>Parses a body, or null when it's empty or not JSON.</summary>
    public static JsonNode? Parse(string body)
    {
        try
        {
            return string.IsNullOrEmpty(body) ? null : JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Says why a call destroys or shuts something down (deletes of any kind, shutting the server down, disabling a
    /// user). Refused unless the administrator allowed destructive changes in Settings.
    /// </summary>
    public static string? Destructive(string method, string path, string body)
    {
        var p = Normalise(Split(path).Path);
        if (method == "DELETE" && StopTask().IsMatch(p))
        {
            // Stopping a running scheduled task deletes nothing.
            return null;
        }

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

        if (p.StartsWith("/users", StringComparison.OrdinalIgnoreCase) && ValuesOf(Parse(body), "IsDisabled").Any(MaybeTrue))
        {
            return "Disables a user account, locking that person out.";
        }

        if (IsLibraryOptions(path) && ValuesOf(Parse(body), "Enabled").Any(v => !IsTrue(v)))
        {
            return "Turns a library off. Its items disappear from Jellyfin.";
        }

        return null;
    }

    public const string LibraryOptionsPath = "/Library/VirtualFolders/LibraryOptions";

    public static bool IsLibraryOptions(string path) =>
        Normalise(Split(path).Path).Equals(LibraryOptionsPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Checks a change to one library's options and returns the body to store, or why it's refused. Jellyfin replaces the
    /// whole block, so the page fills in everything the agent leaves out, folder paths included. The agent sends only what
    /// it wants to change and never the folders.
    /// </summary>
    public static (string? Refusal, string Body) LibraryOptions(string method, string path, string body)
    {
        if (method != "POST" || Split(path).Query.Length > 0)
        {
            return ($"Change library options with POST {LibraryOptionsPath} and no query.", body);
        }

        const string Shape = "Send {\"Id\": \"<the library's ItemId from GET /AgentAccess/Api/Libraries>\", \"LibraryOptions\": { only the options to change }}.";
        var known = typeof(MediaBrowser.Model.Configuration.LibraryOptions).GetProperties().Select(x => x.Name).ToList();
        try
        {
            if (Parse(body) is not JsonObject root || root.Count != 2
                || root.FirstOrDefault(x => x.Key.Equals("Id", StringComparison.OrdinalIgnoreCase)).Value is not JsonValue idValue
                || !idValue.TryGetValue<string>(out var idText) || !Guid.TryParse(idText, out var id)
                || root.FirstOrDefault(x => x.Key.Equals("LibraryOptions", StringComparison.OrdinalIgnoreCase)).Value is not JsonObject asked || asked.Count == 0)
            {
                return (Shape, body);
            }

            var options = new JsonObject();
            foreach (var (key, value) in asked)
            {
                var name = known.FirstOrDefault(x => x.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (name is null)
                {
                    return ($"\"{Services.Text.Clean(key, 60)}\" isn't a library option.", body);
                }

                if (name == "PathInfos")
                {
                    return ("Leave PathInfos out: a library's folders can't be changed this way. They're kept as they are.", body);
                }

                if (options.ContainsKey(name))
                {
                    return ($"{name} is there twice.", body);
                }

                options[name] = value?.DeepClone();
            }

            return (null, new JsonObject { ["Id"] = id.ToString("N"), ["LibraryOptions"] = options }.ToJsonString());
        }
        catch (ArgumentException)
        {
            // The same name twice in the JSON.
            return (Shape, body);
        }
    }

    /// <summary>True for POST /System/Restart.</summary>
    public static bool IsRestart(string method, string path) =>
        string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && Normalise(Split(path).Path).Equals("/System/Restart", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?i)^/ScheduledTasks/Running/[0-9a-f\-]{32,36}$")]
    private static partial Regex StopTask();


    /// <summary>A warning for risky calls, shown in red on the approval card. Null for ordinary ones.</summary>
    public static string? Warn(string method, string path)
    {
        var normal = Normalise(Split(path).Path);
        if (IsLibraryOptions(path))
        {
            return "Changes one library's settings. Its folders and media stay as they are.";
        }

        if (Regex.IsMatch(normal, @"(?i)^/Items/[^/]+/Refresh$"))
        {
            return RefreshWarning(Split(path).Query);
        }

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
            return "Restarts Jellyfin. Playback stops for everyone and the server is unavailable for about a minute. People signed in get an on-screen warning first.";
        }

        if (method == "DELETE" && StopTask().IsMatch(normal))
        {
            return null;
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
            return "Changes network settings. A mistake can make the server unreachable, and a new known proxy lets that address claim to be anyone (it would get past Agent Access's allowed addresses and lockouts).";
        }

        if (Regex.IsMatch(normal, @"(?i)^/Sessions/[^/]+/(Message|Command|Playing|System)"))
        {
            return "Shows a message or sends a command to someone's screen. Check the text: it will look like it comes from the server.";
        }

        if (normal.StartsWith("/livetv/tunerhosts", StringComparison.OrdinalIgnoreCase) || normal.StartsWith("/livetv/listingproviders", StringComparison.OrdinalIgnoreCase))
        {
            return "Makes the server fetch the address or open the file given here, from inside your network.";
        }

        if (normal.StartsWith("/environment", StringComparison.OrdinalIgnoreCase))
        {
            return "Checks files or folders on the server; the answer tells the agent whether they exist.";
        }

        if (Regex.IsMatch(normal, @"(?i)^/AccountRequests/Requests/[^/]+/Approve$"))
        {
            return "Creates a Jellyfin account for a sign-up request. Check who asked: an agent could have filed the request itself.";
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

    // Exactly /Packages/Installed/{name}: one segment, so nothing else can hide behind the exemption.
    private static bool IsPackageInstallPath(string normal) =>
        normal.StartsWith("/Packages/Installed/", StringComparison.OrdinalIgnoreCase)
        && normal.IndexOf('/', "/Packages/Installed/".Length) < 0;

    private static bool MentionsGuid(string path, Guid id)
    {
        var p = Uri.UnescapeDataString(path);
        return p.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase) || p.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the path belongs to a plugin that keeps people's addresses (its own API or its settings).</summary>
    public static bool TouchesPersonalDataPlugin(string path)
    {
        var p = Normalise(Split(path).Path);
        return PersonalDataPlugins.Any(x => p.StartsWith(x.ApiPrefix, StringComparison.OrdinalIgnoreCase) || MentionsGuid(path, x.Id));
    }

    /// <summary>
    /// A warning when a user's policy sets how that person signs in or resets a password, or when a library is given a
    /// folder. Both go on the approval card in red; null for anything else.
    /// </summary>
    public static string? Sensitive(string method, string path, string body)
    {
        var (bare, query) = Split(path);
        var normal = Normalise(bare);
        if (Regex.IsMatch(normal, @"(?i)^/Users/[^/]+/Policy$")
            && (ValuesOf(Parse(body), "AuthenticationProviderId").Any() || ValuesOf(Parse(body), "PasswordResetProviderId").Any()))
        {
            return "Sets how this person signs in or resets their password (authentication provider). A wrong or hostile value can lock them out or hand sign-in to another plugin. Only approve it if you know the provider.";
        }

        if (method == "DELETE" || !normal.StartsWith("/Library/VirtualFolders", StringComparison.OrdinalIgnoreCase) || IsLibraryOptions(path))
        {
            return null;
        }

        var folders = new List<string>();
        foreach (var key in new[] { "paths", "path" })
        {
            if (Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query).TryGetValue(key, out var v))
            {
                folders.AddRange(v.SelectMany(x => (x ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)));
            }
        }

        folders.AddRange(ValuesOf(Parse(body), "Path").Select(x => x?.ToString() ?? string.Empty));
        folders = folders.Where(x => x.Length > 0).Distinct().ToList();
        if (folders.Count == 0)
        {
            return null;
        }

        var system = folders.Any(f => Regex.IsMatch(f.Replace('\\', '/').TrimEnd('/'), @"(?i)^(/|/etc|/root|/home|/var|/usr|/proc|/sys|/boot|/bin|/sbin|/opt|/run|[A-Za-z]:|[A-Za-z]:/Windows|[A-Za-z]:/Users)(/.*)?$") && !Regex.IsMatch(f, @"(?i)^/(mnt|media|data|srv|home/[^/]+/(media|videos|movies|tv))/"));
        return "Gives a library this folder: " + string.Join(", ", folders.Take(5).Select(f => "\"" + Text.Clean(f, 200) + "\""))
            + ". Everyone who can see that library will see every media file in it." + (system ? " This looks like a system folder, not a media folder." : string.Empty);
    }

    /// <summary>What a metadata refresh would throw away, or null when it only fills in what is missing.</summary>
    private static string? RefreshWarning(string query)
    {
        var asked = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query);
        // Any value but a plain "false" counts, so an odd spelling can't hide it.
        bool On(string key) => asked.TryGetValue(key, out var v) && v.Any(x => !string.Equals(x?.Trim(), "false", StringComparison.OrdinalIgnoreCase));
        var parts = new List<string>();
        if (On("replaceAllMetadata"))
        {
            parts.Add(ReplacesMetadata);
        }

        if (On("replaceAllImages"))
        {
            parts.Add("Replaces all images: posters and backgrounds you chose yourself are lost.");
        }

        return parts.Count == 0 ? null : string.Join(" ", parts) + " This can't be undone.";
    }

    public const string ReplacesMetadata = "Replaces all metadata: tags, titles and other details you edited by hand are removed unless the metadata sites supply them. If those sites are down, descriptions can be lost. Locked items are skipped.";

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

    [GeneratedRegex(@"^(?:[A-Za-z0-9/_\-.~]|%[0-9A-Fa-f]{2})+$")]
    private static partial Regex SafePath();

    [GeneratedRegex(@"^\?[\x21-\x7E]*$")]
    private static partial Regex SafeQuery();

    // POST /Users/New; Password Reset's "set this user's reset address", "send a reset link", "my own address" and
    // "use this address from Seerr".
    [GeneratedRegex(@"(?i)^/Users/New$|^/PasswordReset/(Users/[^/]+/(Email|Send)|Me/|Seerr/Sync)")]
    private static partial Regex AccountTakeoverPath();

    [GeneratedRegex(@"^[A-Za-z0-9/_\-.~ ]+$")]
    private static partial Regex SafeDecoded();

    [GeneratedRegex(@"(?i)/password\b|/easypassword\b")]
    private static partial Regex PasswordPath();
}
