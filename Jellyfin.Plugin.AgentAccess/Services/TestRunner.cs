using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.AgentAccess.Data;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Tests: read-only steps whose answers never go to the agent. The administrator's browser makes the calls; the answer
/// is checked here and only the checks' outcomes and the values the agent asked for (redacted) are kept and sent back.
/// </summary>
public static partial class TestRunner
{
    public static readonly string[] Ops = { "exists", "missing", "equals", "notEquals", "min", "max", "contains", "notContains" };

    private const int MaxItems = 10;

    /// <summary>Answers that are never worth testing and could be used to dig out secrets one question at a time.</summary>
    private static readonly string[] BlockedReads =
    {
        "/System/Logs/Log",
        "/Auth",
        "/Users/AuthenticateByName",
        "/Users/AuthenticateWithQuickConnect",
        "/QuickConnect",
        "/Startup",
        "/Backup",
    };

    /// <summary>Returns why the step can't be a test, or null.</summary>
    public static string? RefuseStep(string method, string path, string extraBlocks)
    {
        if (!method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            return "A test can only read: every step must be a GET.";
        }

        // The same path rules as for changes (safe characters, blocked areas, nothing about this plugin). PUT, because a
        // POST to /System/Configuration has an extra rule about its body that makes no sense for a read.
        var refusal = ChangePolicy.Refuse("PUT", path, string.Empty, extraBlocks);
        if (refusal is not null)
        {
            return refusal.Replace("Changes under", "Tests under", StringComparison.Ordinal).Replace("Changes to", "Tests of", StringComparison.Ordinal);
        }

        var normal = ChangePolicy.Normalise(ChangePolicy.Split(path).Path);
        foreach (var block in BlockedReads)
        {
            if (normal.StartsWith(ChangePolicy.Normalise(block), StringComparison.OrdinalIgnoreCase))
            {
                return $"Tests under {block} are never allowed (their answers hold secrets).";
            }
        }

        // These are GETs too, but they start playback or transcoding, or download whole files.
        if (MediaPath().IsMatch(normal))
        {
            return "Tests can't open media streams or downloads: that would start playback work or download whole files.";
        }

        return null;
    }

    /// <summary>Returns why the checks or returned paths are not acceptable, or null.</summary>
    public static string? RefuseQuestions(IReadOnlyList<TestCheck> checks, IReadOnlyList<string> returns)
    {
        if (checks.Count + returns.Count == 0)
        {
            return "Say what to check or return: add checks (yes/no questions) or returns (values to send back). A step with neither would send nothing back.";
        }

        if (checks.Count > MaxItems || returns.Count > MaxItems)
        {
            return $"At most {MaxItems} checks and {MaxItems} returned values per step.";
        }

        foreach (var c in checks)
        {
            if (!Ops.Contains(c.Op, StringComparer.Ordinal))
            {
                return $"Unknown check \"{c.Op}\". Use one of: {string.Join(", ", Ops)}.";
            }

            if (c.Op is "equals" or "notEquals" or "min" or "max" or "contains" or "notContains" && c.Value is null)
            {
                return $"The check \"{c.Op}\" on {c.Path} needs a value.";
            }

            if (c.Op is "min" or "max" && !double.TryParse(c.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                return $"The check \"{c.Op}\" on {c.Path} needs a number.";
            }

            if (c.Value is { Length: > 200 })
            {
                return "A check's value can be at most 200 characters.";
            }
        }

        foreach (var path in checks.Select(c => c.Path).Concat(returns))
        {
            if (path.Length > 200 || !SafeJsonPath().IsMatch(path))
            {
                return $"\"{path}\" isn't a valid path into the answer. Use names, dots, [0] for list items and .length, such as Items[0].Name or Plugins.length.";
            }

            if (SecretName().IsMatch(path))
            {
                return $"\"{path}\" looks like a password, key or token. Tests can't ask about those.";
            }
        }

        return null;
    }

    /// <summary>One line in words for each question, shown on the card and kept in the history.</summary>
    public static string Describe(TestCheck c) => (string.IsNullOrEmpty(c.Path) ? "the answer code" : c.Path) + c.Op switch
    {
        "exists" => " is present",
        "missing" => " is missing",
        "equals" => $" equals \"{c.Value}\"",
        "notEquals" => $" is not \"{c.Value}\"",
        "min" => $" is at least {c.Value}",
        "max" => $" is at most {c.Value}",
        "contains" => $" contains \"{c.Value}\"",
        "notContains" => $" does not contain \"{c.Value}\"",
        _ => string.Empty,
    };

    /// <summary>
    /// Runs the checks on the answer and picks out the requested values. The answer itself is not kept.
    /// <paramref name="redact"/> applies the settings rules to a value, given the name it is stored under. A check on a
    /// value those rules hide isn't answered: yes/no answers would otherwise let an agent guess it piece by piece.
    /// </summary>
    public static void Evaluate(ProposalStep step, int status, string? body, bool tooLarge, Func<JsonNode?, string?, JsonNode?> redact)
    {
        var answered = status > 0;
        var good = status is >= 200 and < 300;
        JsonNode? root = null;
        string? problem = !answered ? "no answer from Jellyfin" : !good ? $"Jellyfin answered {status}" : tooLarge ? "the answer is too large" : null;
        if (problem is null && !string.IsNullOrWhiteSpace(body))
        {
            try
            {
                root = JsonNode.Parse(body);
            }
            catch (JsonException)
            {
                problem = "the answer isn't JSON";
            }
        }

        var results = new List<string>();
        foreach (var c in step.Checks)
        {
            var why = c.Path.Length == 0 ? (answered ? null : problem) : problem;
            string line;
            try
            {
                line = why is not null ? $"NOT CHECKED: {Describe(c)} ({why})" : Check(c, root, status, redact);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or RegexMatchTimeoutException)
            {
                line = $"NOT CHECKED: {Describe(c)} (the answer couldn't be read)";
            }

            results.Add(line);
        }

        var returned = new Dictionary<string, string>();
        foreach (var path in step.Returns)
        {
            var why = path.Length == 0 ? (answered ? null : problem) : problem;
            try
            {
                returned[path.Length == 0 ? "status" : path] = why is not null ? $"(not read: {why})"
                    : !Lookup(root, path, status, out var hit) ? "(not found)"
                    : TooBig(hit.Source) ? "(too much text: ask for something smaller)"
                    : hit.IsLength && Hidden(hit, redact) ? "(hidden)"
                    : hit.IsLength ? Text(hit.Value)
                    : Clip(Text(redact(hit.Value?.DeepClone(), hit.Key)), 300);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or RegexMatchTimeoutException)
            {
                returned[path] = "(the answer couldn't be read)";
            }
        }

        step.CheckResults = results;
        step.Returned = returned;
        step.ResultStatus = status;
        step.Result = Summary(results) + (returned.Count > 0 ? $" {returned.Count} value(s) returned." : string.Empty);
    }

    public static string Summary(IReadOnlyCollection<string> results)
    {
        var passed = results.Count(r => r.StartsWith("PASS", StringComparison.Ordinal));
        var skipped = results.Count(r => r.StartsWith("NOT CHECKED", StringComparison.Ordinal));
        return results.Count == 0 ? "No checks." : $"{passed} of {results.Count} checks passed{(skipped > 0 ? $", {skipped} not checked" : string.Empty)}.";
    }

    private static string Check(TestCheck c, JsonNode? root, int status, Func<JsonNode?, string?, JsonNode?> redact)
    {
        var found = Lookup(root, c.Path, status, out var hit);
        if (c.Op is "exists" or "missing")
        {
            return (found == (c.Op == "exists") ? "PASS: " : "FAIL: ") + Describe(c);
        }

        // Not found is a failure for the "is not" checks too: a mistyped path must not look like a pass.
        if (!found)
        {
            return $"FAIL: {Describe(c)} (not found)";
        }

        if (TooBig(hit.Source))
        {
            return $"NOT CHECKED: {Describe(c)} (too much text: check something smaller)";
        }

        if (Hidden(hit, redact))
        {
            return $"NOT CHECKED: {Describe(c)} (the value is hidden)";
        }

        var text = Text(hit.Value);
        var pass = c.Op switch
        {
            "equals" => text.Equals(c.Value, StringComparison.OrdinalIgnoreCase),
            "notEquals" => !text.Equals(c.Value, StringComparison.OrdinalIgnoreCase),
            "min" => Number(text) is { } n && n >= Number(c.Value),
            "max" => Number(text) is { } n && n <= Number(c.Value),
            "contains" => text.Contains(c.Value!, StringComparison.OrdinalIgnoreCase),
            "notContains" => !text.Contains(c.Value!, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        return (pass ? "PASS: " : "FAIL: ") + Describe(c);
    }

    /// <summary>What a path leads to: the value, the node it was read from and the name that node is stored under.</summary>
    private readonly record struct Hit(JsonNode? Value, JsonNode? Source, string? Key, bool IsLength);

    /// <summary>True when the redaction rules change the value (for a length: the text it was measured on).</summary>
    private static bool Hidden(Hit hit, Func<JsonNode?, string?, JsonNode?> redact)
    {
        // How many items a list or object has gives nothing away.
        if (hit.Source is null || (hit.IsLength && hit.Source is not JsonValue))
        {
            return false;
        }

        var raw = Text(hit.Source);
        var shown = Text(redact(hit.Source.DeepClone(), hit.Key));
        return !string.Equals(raw, shown, StringComparison.Ordinal);
    }

    private static bool TooBig(JsonNode? node) => node is JsonArray or JsonObject && node.ToJsonString().Length > 200_000;

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static string Text(JsonNode? value) => value switch
    {
        null => "null",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => value.ToJsonString(),
    };

    /// <summary>Follows a path such as Items[0].Name or Plugins.length. An empty path is the HTTP status.</summary>
    private static bool Lookup(JsonNode? root, string path, int status, out Hit hit)
    {
        hit = default;
        if (string.IsNullOrEmpty(path))
        {
            var code = JsonValue.Create(status);
            hit = new Hit(code, null, null, false);
            return true;
        }

        var node = root;
        JsonNode? source = null;
        string? name = null;
        var isLength = false;
        foreach (Match m in PathPart().Matches(path))
        {
            if (node is null || isLength)
            {
                return false;
            }

            if (m.Groups[2].Success)
            {
                if (node is not JsonArray arr || !int.TryParse(m.Groups[2].Value, out var i) || i < 0 || i >= arr.Count)
                {
                    return false;
                }

                node = arr[i];
                continue;
            }

            var key = m.Groups[1].Value;
            if (node is JsonObject obj)
            {
                var field = obj.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (field.Key is not null)
                {
                    node = field.Value;
                    name = field.Key;
                    continue;
                }
            }

            if (key.Equals("length", StringComparison.OrdinalIgnoreCase))
            {
                var len = node switch
                {
                    JsonArray a => a.Count,
                    JsonObject o => o.Count,
                    JsonValue v when v.TryGetValue<string>(out var s) => s.Length,
                    _ => -1,
                };
                if (len < 0)
                {
                    return false;
                }

                source = node;
                isLength = true;
                node = JsonValue.Create(len);
                continue;
            }

            return false;
        }

        hit = new Hit(node, isLength ? source : node, name, isLength);
        return true;
    }

    [GeneratedRegex(@"^(?:[A-Za-z0-9_\-]+|\[\d{1,4}\])(?:\.[A-Za-z0-9_\-]+|\[\d{1,4}\])*$|^$")]
    private static partial Regex SafeJsonPath();

    [GeneratedRegex(@"(?i)^/(Videos|Audio|LiveStreams|LiveTv/LiveStreamFiles|LiveTv/LiveRecordings|socket)(/|$)|^/Items/[^/]+/(Download|File)$")]
    private static partial Regex MediaPath();

    [GeneratedRegex(@"([A-Za-z0-9_\-]+)|\[(\d+)\]")]
    private static partial Regex PathPart();

    [GeneratedRegex(@"(?i)pass(word)?|secret|token|api[_-]?key|apikey|pin($|[^a-z])|hash|salt|private|credential|accesskey")]
    private static partial Regex SecretName();
}
