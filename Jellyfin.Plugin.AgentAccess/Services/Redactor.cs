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
    /// <summary>Stands in for a whole setting value. A proposed change that sends it back keeps the current value.</summary>
    public const string Marker = "__REDACTED__";

    private readonly IUserManager _users;

    public Redactor(IUserManager users)
    {
        _users = users;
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
        s = IPv4().Replace(s, m => IsHarmlessIp(m.Value) ? m.Value : "[redacted-ip]");
        s = IPv6().Replace(s, m => LooksLikeIPv6(m.Value) ? "[redacted-ip]" : m.Value);

        if (!token.HasScope(Scopes.Usernames))
        {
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
    /// Blanks secret-looking settings (by name) with <see cref="Marker"/>, and whole values that are an email or IP address.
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
                if (string.IsNullOrEmpty(str))
                {
                    return v;
                }

                if (key is not null && SecretName().IsMatch(key))
                {
                    return JsonValue.Create(Marker);
                }

                if (Email().IsMatch(str) && Email().Match(str).Length == str.Trim().Length)
                {
                    return JsonValue.Create(Marker);
                }

                if (IPv4Cidr().IsMatch(str.Trim()) && !IsHarmlessIp(str.Trim().Split('/')[0]))
                {
                    return JsonValue.Create(Marker);
                }

                if (!token.HasScope(Scopes.Paths) && key is not null && PathName().IsMatch(key) && LooksLikePath(str))
                {
                    return JsonValue.Create(Marker);
                }

                var redacted = Text(str, token);
                return redacted == str ? v : JsonValue.Create(redacted);
            default:
                return node;
        }
    }

    public string? Path(string? path, AgentToken token) => token.HasScope(Scopes.Paths) ? path : null;

    private static bool IsHarmlessIp(string ip) =>
        ip is "127.0.0.1" or "0.0.0.0" or "255.255.255.255" or "255.255.255.0" || ip.StartsWith("127.", StringComparison.Ordinal);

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

    [GeneratedRegex(@"(?i)(path|folder|directory|location)")]
    private static partial Regex PathName();
}
