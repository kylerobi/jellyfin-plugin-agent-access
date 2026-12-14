using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.AgentAccess.Data;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Blanks out secrets in everything a token reads. These rules always apply; no scope turns them off.
/// </summary>
public partial class Redactor
{
    /// <summary>
    /// Stands in for a whole setting value. Hidden values read as <c>__REDACTED:what__</c>, which says what kind of value
    /// was hidden and whether it looks well formed (for example <c>__REDACTED:email,valid__</c>), never the value itself.
    /// A proposed change that sends any marker back keeps the current value.
    /// </summary>
    public const string Marker = "__REDACTED__";

    /// <summary>True for <see cref="Marker"/> and every described marker.</summary>
    public static bool IsMarker(string? s) => s is not null && MarkerShape().IsMatch(s);

    /// <summary>A marker that describes the hidden value without giving any of it away.</summary>
    public static string Describe(string value, string? key, string kind)
    {
        var notes = new List<string> { kind };
        var v = value.Trim();
        switch (kind)
        {
            case "email":
                var parts = v.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var bad = parts.Count(x => !StrictEmail().IsMatch(x));
                if (parts.Length > 1) { notes.Add(parts.Length + " addresses"); }
                notes.Add(bad == 0 ? "valid" : parts.Length > 1 ? bad + " INVALID" : "INVALID");
                break;
            case "ip":
                notes.Add(IPv4Cidr().IsMatch(v) ? "valid" : "INVALID");
                break;
            case "secret":
                notes.Add("set");
                if (key is null || !Regex.IsMatch(key, "(?i)pass")) { notes.Add(v.Length + " chars"); }
                break;
            default:
                notes.Add("set");
                break;
        }

        if (v.Length != value.Length) { notes.Add("SPACES at start or end"); }
        return "__REDACTED:" + string.Join(", ", notes) + "__";
    }

    private static bool IsSecretKey(string key, string value)
    {
        if (!SecretName().IsMatch(key) || NotSecretSuffix().IsMatch(key))
        {
            return false;
        }

        // A bare "Key" holding a short word or keystroke (keyboard shortcuts, section keys) isn't a secret.
        return !(key.Equals("key", StringComparison.OrdinalIgnoreCase) && value.Trim().Length <= 12);
    }

    private static readonly string[] PublicHosts =
    {
        "github.com", "githubusercontent.com", "jsdelivr.net", "unpkg.com", "googleapis.com", "gstatic.com", "jellyfin.org",
        "themoviedb.org", "tmdb.org", "imdb.com", "omdbapi.com", "thetvdb.com", "trakt.tv", "opensubtitles.com", "opensubtitles.org",
        "letterboxd.com", "musicbrainz.org", "theaudiodb.com", "fanart.tv", "anilist.co", "youtube.com", "cloudflare.com",
    };

    private static bool IsPublicHost(string host)
    {
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        return PublicHosts.Any(p => h == p || h.EndsWith("." + p, StringComparison.Ordinal));
    }

    private static string DescribeUrl(string value, Uri uri)
    {
        var notes = new List<string> { "url", uri.Scheme };
        if (!uri.IsDefaultPort)
        {
            notes.Add("port " + uri.Port);
        }

        if (uri.AbsolutePath.Length > 1)
        {
            notes.Add("path " + uri.AbsolutePath.TrimEnd('/'));
        }

        notes.Add(System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out _) ? "host is an IP" : "host is a name");
        if (value.Trim().Length != value.Length)
        {
            notes.Add("SPACES at start or end");
        }

        return "__REDACTED:" + string.Join(", ", notes).Replace("_", "-", StringComparison.Ordinal) + "__";
    }

    private static string KindFor(string value, string? key)
    {
        if (key is not null && Regex.IsMatch(key, "(?i)domain"))
        {
            return "domains";
        }

        if (value.Contains('@', StringComparison.Ordinal) || value.Contains("%40", StringComparison.OrdinalIgnoreCase) || (key is not null && Regex.IsMatch(key, "(?i)e-?mail|recipient|sender|^from|^to$|^to[A-Z]|reply|^cc|bcc")))
        {
            return "email";
        }

        return key is not null && Regex.IsMatch(key, "(?i)user|login|name") ? "name" : "text";
    }

    private readonly IUserManager _users;
    private readonly IServiceProvider _services;

    public Redactor(IUserManager users, IServiceProvider services)
    {
        _users = users;
        _services = services;
    }

    /// <summary>Stand-in for a device name, stable for a name, such as device-3f9a.</summary>
    public static string DeviceAlias(string name) =>
        "device-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("agent-access-device:" + name.Trim().ToLowerInvariant()))).Substring(0, 4).ToLowerInvariant();

    public string DeviceName(string? name, AgentToken token) =>
        string.IsNullOrEmpty(name) || token.HasScope(Scopes.Usernames) ? name ?? string.Empty : DeviceAlias(name);

    // Device names people chose (like "Sam's iPhone" or "Living Room TV"), from current sessions. Plain one-word
    // names such as "Chrome" are left alone.
    private IEnumerable<string> PersonalDeviceNames()
    {
        var sessions = _services.GetService(typeof(MediaBrowser.Controller.Session.ISessionManager)) as MediaBrowser.Controller.Session.ISessionManager;
        return sessions is null
            ? Enumerable.Empty<string>()
            : sessions.Sessions.Select(s => s.DeviceName).Where(n => n is { Length: >= 3 } && n.Trim().IndexOfAny(new[] { ' ', '\'', '\u2019' }) > 0).Distinct(StringComparer.OrdinalIgnoreCase)!;
    }

    /// <summary>Stand-in for a user name, stable for a user, such as user-3f9a.</summary>
    public static string Alias(Guid userId) =>
        "user-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("agent-access:" + userId.ToString("N")))).Substring(0, 4).ToLowerInvariant();

    public string UserName(Guid userId, string? name, AgentToken token) =>
        token.HasScope(Scopes.Usernames) ? name ?? string.Empty : Alias(userId);

    /// <summary>Blanks secrets, emails, IP addresses and (without the usernames scope) user names in free text.</summary>
    public string Text(string? text, AgentToken token)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var s = AgentSecret().Replace(text, "[redacted]");
        s = UrlCredentials().Replace(s, "://[redacted]@");
        s = AuthHeader().Replace(s, m => m.Groups[1].Value + "[redacted]");
        s = KeyValueSecret().Replace(s, m => m.Groups[1].Value + "[redacted]");
        s = Email().Replace(s, "[redacted-email]");
        s = IPv4().Replace(s, m => IsHarmlessIp(m.Value) || LooksLikeVersion(s, m) ? m.Value : "[redacted-ip]");
        s = IPv6().Replace(s, m => LooksLikeIPv6(m.Value) ? "[redacted-ip]" : m.Value);

        if (!token.HasScope(Scopes.Paths))
        {
            s = HideServerPaths(s);
        }

        if (!token.HasScope(Scopes.Usernames))
        {
            foreach (var d in PersonalDeviceNames())
            {
                s = s.Replace(d, DeviceAlias(d), StringComparison.OrdinalIgnoreCase);
            }

            foreach (var u in _users.GetUsers())
            {
                if (u.Username is { Length: >= 3 } name)
                {
                    s = Regex.Replace(s, @"(?<![\w-])" + Regex.Escape(name) + @"(?![\w-])", Alias(u.Id), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                }
            }

        }

        return s;
    }

    /// <summary>
    /// Replaces secret-looking settings (by name), and whole values that are an email or IP address, with a described marker.
    /// Other text gets <see cref="Text"/>. Paths are hidden without the paths scope.
    /// </summary>
    public JsonNode? Settings(JsonNode? node, AgentToken token, string? key = null)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    obj[name] = Settings(obj[name], token, name);
                }

                return obj;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    arr[i] = Settings(arr[i]?.DeepClone(), token, key);
                }

                return arr;
            case JsonValue v when v.TryGetValue<string>(out var str):
                if (string.IsNullOrEmpty(str) || IsMarker(str))
                {
                    return v;
                }

                // Version numbers such as 10.11.0.0 look like IP addresses; they aren't.
                if (key is not null && VersionName().IsMatch(key) && Regex.IsMatch(str, @"^\s*v?\d+(\.\d+){1,4}([-+][\w.]+)?\s*$"))
                {
                    return v;
                }

                if (key is not null && IsSecretKey(key, str))
                {
                    return JsonValue.Create(Describe(str, key, "secret"));
                }

                if (Email().IsMatch(str) && Email().Match(str).Length == str.Trim().Length)
                {
                    return JsonValue.Create(Describe(str, key, "email"));
                }

                if ((key is null || !VersionName().IsMatch(key)) && IPv4Cidr().IsMatch(str.Trim()) && !IsHarmlessIp(str.Trim().Split('/')[0]))
                {
                    return JsonValue.Create(Describe(str, key, "ip"));
                }

                // Jellyfin user ids: a stable stand-in, like user names elsewhere.
                if (!token.HasScope(Scopes.Users) && key is not null && UserIdName().IsMatch(key) && Guid.TryParse(str, out var uid))
                {
                    return JsonValue.Create("__REDACTED:user id, " + Alias(uid) + "__");
                }

                if (!token.HasScope(Scopes.Usernames) && key is not null && IdentityName().IsMatch(key))
                {
                    return JsonValue.Create(Describe(str, key, "name"));
                }

                if (!token.HasScope(Scopes.Hosts))
                {
                    if (Uri.TryCreate(str.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0 && !uri.IsFile && !IsPublicHost(uri.Host))
                    {
                        return JsonValue.Create(DescribeUrl(str, uri));
                    }

                    if (key is not null && HostName().IsMatch(key) && !VersionName().IsMatch(key) && str.Trim().Length > 0 && !str.Contains(' ', StringComparison.Ordinal) && !IsPublicHost(str.Trim()))
                    {
                        return JsonValue.Create(Describe(str, key, "host"));
                    }
                }

                if (!token.HasScope(Scopes.Paths) && key is not null && PathName().IsMatch(key) && LooksLikePath(str))
                {
                    return JsonValue.Create(Describe(str, key, "path"));
                }

                var redacted = Text(str, token);
                return redacted == str ? v : JsonValue.Create(redacted);
            default:
                return node;
        }
    }

    /// <summary>
    /// Stricter pass for plugins that keep people's email addresses: blanks any text containing "@" and any field whose
    /// name is about a person or an address (email, sender, recipient, user name, login).
    /// </summary>
    public static JsonNode? HideContactFields(JsonNode? node, string? key = null)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    obj[name] = HideContactFields(obj[name], name);
                }

                return obj;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    arr[i] = HideContactFields(arr[i]?.DeepClone(), key);
                }

                return arr;
            case JsonValue v when v.TryGetValue<string>(out var str):
                var wholeEmails = str.Split(new[] { ',', ';', ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries).All(x => x.Contains('@', StringComparison.Ordinal) || x.Contains("%40", StringComparison.OrdinalIgnoreCase));
                var markup = key is not null && MarkupName().IsMatch(key);
                if (str.Length > 0 && !IsMarker(str) && !markup && (wholeEmails || (key is not null && ContactName().IsMatch(key))))
                {
                    return JsonValue.Create(Describe(str, key, KindFor(str, key)));
                }

                return v;
            default:
                return node;
        }
    }

    public string? Path(string? path, AgentToken token) => token.HasScope(Scopes.Paths) ? path : null;

    private static bool IsHarmlessIp(string ip) =>
        ip is "127.0.0.1" or "0.0.0.0" or "255.255.255.255" or "255.255.255.0" || ip.StartsWith("127.", StringComparison.Ordinal);

    /// <summary>Version numbers such as 10.11.0.0 match the IPv4 pattern; keep them when the text says it's a version.</summary>
    private static bool LooksLikeVersion(string text, Match m)
    {
        if (m.Value.StartsWith("0.", StringComparison.Ordinal))
        {
            return true;
        }

        var before = text.Substring(Math.Max(0, m.Index - 12), Math.Min(12, m.Index));
        return VersionBefore().IsMatch(before);
    }

    /// <summary>Replaces the server's own folders (data, config, cache, logs, program, web, libraries) with labels.</summary>
    private string HideServerPaths(string s)
    {
        foreach (var (path, label) in ServerPaths())
        {
            s = s.Replace(path, label, StringComparison.Ordinal);
        }

        return s;
    }

    private List<(string Path, string Label)> ServerPaths()
    {
        var list = new List<(string, string)>();
        try
        {
            if (_services.GetService(typeof(MediaBrowser.Common.Configuration.IApplicationPaths)) is MediaBrowser.Common.Configuration.IApplicationPaths ap)
            {
                list.Add((ap.LogDirectoryPath, "[log-folder]"));
                list.Add((ap.CachePath, "[cache-folder]"));
                list.Add((ap.PluginsPath, "[plugins-folder]"));
                list.Add((ap.ConfigurationDirectoryPath, "[config-folder]"));
                list.Add((ap.DataPath, "[data-folder]"));
                list.Add((ap.WebPath, "[web-folder]"));
                list.Add((ap.ProgramDataPath, "[program-data-folder]"));
                list.Add((ap.ProgramSystemPath, "[program-folder]"));
            }

            if (_services.GetService(typeof(ILibraryManager)) is ILibraryManager lm)
            {
                foreach (var f in lm.GetVirtualFolders())
                {
                    foreach (var loc in f.Locations ?? Array.Empty<string>())
                    {
                        list.Add((loc, "[library:" + f.Name + "]"));
                    }
                }
            }
        }
        catch (Exception)
        {
            // Labels are a convenience; never fail a read because of them.
        }

        // Longest first, so a folder inside another is replaced before its parent.
        return list.Where(x => !string.IsNullOrEmpty(x.Item1) && x.Item1.Length > 3)
            .Select(x => (x.Item1.TrimEnd('/', '\\'), x.Item2))
            .Distinct()
            .OrderByDescending(x => x.Item1.Length)
            .ToList();
    }

    [GeneratedRegex(@"(?i)(version[\s=:""']*v?|_v?|\bv)$")]
    private static partial Regex VersionBefore();

    private static bool LooksLikeIPv6(string s) =>
        s.Contains("::", StringComparison.Ordinal) ? s.Length > 3 : s.Count(c => c == ':') >= 4 && s.Any(char.IsAsciiLetter);

    private static bool LooksLikePath(string s) =>
        s.StartsWith('/') || s.StartsWith(@"\\", StringComparison.Ordinal) || (s.Length > 2 && s[1] == ':' && (s[2] == '\\' || s[2] == '/'));

    [GeneratedRegex(@"jfaa_[A-Za-z0-9_\-]{10,}")]
    private static partial Regex AgentSecret();

    [GeneratedRegex(@"://[^/\s:@]+:[^/\s@]+@")]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"(?i)((?:\b(?:Token|api_key|ApiKey|access_token|X-Emby-Token|X-MediaBrowser-Token|X-Api-Key|X-Agent-Token)\s*[=:]\s*""?)|\bBearer\s+)[A-Za-z0-9._\-+/=]{8,}")]
    private static partial Regex AuthHeader();

    [GeneratedRegex(@"(?i)\b((?:password|passwd|pwd|secret|client_secret|apikey|api_key|private_key|session_key|smtp_?pass\w*)\s*[""']?\s*[=:]\s*[""']?)[^\s""'&,;]+")]
    private static partial Regex KeyValueSecret();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+(?:@|%40|&#64;|\\u0040)[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.IgnoreCase)]
    private static partial Regex Email();

    [GeneratedRegex(@"(?<![\d.])(?:25[0-5]|2[0-4]\d|1?\d?\d)(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3}(?![\d.])")]
    private static partial Regex IPv4();

    [GeneratedRegex(@"^(?:25[0-5]|2[0-4]\d|1?\d?\d)(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3}(?:/\d{1,2})?$")]
    private static partial Regex IPv4Cidr();

    [GeneratedRegex(@"(?i)(?<![\w:])(?:[0-9a-f]{0,4}:){2,7}[0-9a-f]{0,4}(?:%\w+)?(?![\w:])")]
    private static partial Regex IPv6();

    [GeneratedRegex(@"(?i)(password|passwd|secret|token|apikey|api_key|privatekey|private_key|credential|cookie|^key$|accesskey|webhook|certificatepassword)")]
    private static partial Regex SecretName();

    [GeneratedRegex(@"(?i)(e-?mail|address|recipient|sender|^from|from(name|email|address)|^to$|^to[A-Z]|replyto|reply_to|^cc|bcc|user(name)?$|^login$|login(name|user|email)|domains?$|notify|host$|server$)")]
    private static partial Regex ContactName();

    [GeneratedRegex(@"^__REDACTED(:[^_]*)?__$")]
    private static partial Regex MarkerShape();

    [GeneratedRegex(@"^[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}$")]
    private static partial Regex StrictEmail();

    [GeneratedRegex(@"(?i)(method|name|attribute|type|mode|enabled|format|field|header|length|count|position|size|policy|style|label)$")]
    private static partial Regex NotSecretSuffix();

    [GeneratedRegex(@"(?i)version")]
    private static partial Regex VersionName();

    [GeneratedRegex(@"(?i)user_?ids?$")]
    private static partial Regex UserIdName();

    [GeneratedRegex(@"(?i)(user(name)?$|^login$|loginname|binduser|binddn|accountname|(from|sender)name$)")]
    private static partial Regex IdentityName();

    [GeneratedRegex(@"(?i)(host(name)?$|server$|domain$|basedn$|^dn$|searchbase$)")]
    private static partial Regex HostName();

    [GeneratedRegex(@"(?i)(css|html|template|body|script|style)$")]
    private static partial Regex MarkupName();

    [GeneratedRegex(@"(?i)(path|folder|directory|location)")]
    private static partial Regex PathName();
}
