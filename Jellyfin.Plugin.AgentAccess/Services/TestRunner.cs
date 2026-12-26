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

        // The same path rules as for changes (safe characters, blocked areas, nothing about this plugin).
        var refusal = ChangePolicy.Refuse("POST", path, string.Empty, extraBlocks);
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
    public static string Describe(TestCheck c) => (string.IsNullOrEmpty(c.Path) ? "the status" : c.Path) + c.Op switch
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

    /// <summary>Runs the checks on the answer and picks out the requested values. The answer itself is not kept.</summary>
    public static void Evaluate(ProposalStep step, int? status, string? body, Func<string, string> redact)
    {
        JsonNode? root = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                root = JsonNode.Parse(body);
            }
            catch (JsonException)
            {
                root = JsonValue.Create(body.Length > 100_000 ? body[..100_000] : body);
            }
        }

        var results = new List<string>();
        foreach (var c in step.Checks)
        {
            var found = Lookup(root, c.Path, status, out var value);
            bool pass;
            switch (c.Op)
            {
                case "exists": pass = found; break;
                case "missing": pass = !found; break;
                case "equals": pass = found && Same(value, c.Value!); break;
                case "notEquals": pass = !found || !Same(value, c.Value!); break;
                case "min": pass = found && Number(value) is { } n1 && n1 >= double.Parse(c.Value!, CultureInfo.InvariantCulture); break;
                case "max": pass = found && Number(value) is { } n2 && n2 <= double.Parse(c.Value!, CultureInfo.InvariantCulture); break;
                case "contains": pass = found && Text(value).Contains(c.Value!, StringComparison.OrdinalIgnoreCase); break;
                case "notContains": pass = !found || !Text(value).Contains(c.Value!, StringComparison.OrdinalIgnoreCase); break;
                default: pass = false; break;
            }

            results.Add((pass ? "PASS: " : "FAIL: ") + Describe(c));
        }

        var returned = new Dictionary<string, string>();
        foreach (var path in step.Returns)
        {
            if (!Lookup(root, path, status, out var value))
            {
                returned[path] = "(not found)";
                continue;
            }

            // A version number (1.0.7.0) reads like an address to the redaction, so a value asked for as a version is kept.
            var text = Text(value);
            returned[path] = LastName(path).Contains("version", StringComparison.OrdinalIgnoreCase) && VersionNumber().IsMatch(text) ? text : Clip(redact(text), 300);
        }

        step.CheckResults = results;
        step.Returned = returned;
        step.ResultStatus = status;
        var passed = results.Count(r => r.StartsWith("PASS", StringComparison.Ordinal));
        step.Result = $"{passed} of {results.Count} checks passed" + (returned.Count > 0 ? $"; {returned.Count} value(s) returned" : string.Empty) + ".";
    }

    private static string LastName(string path) => path[(path.LastIndexOfAny(new[] { '.', ']' }) + 1)..];

    [GeneratedRegex(@"^\d{1,5}(\.\d{1,5}){1,3}$")]
    private static partial Regex VersionNumber();

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static bool Same(JsonNode? value, string expected) =>
        string.Equals(Text(value), expected, StringComparison.OrdinalIgnoreCase);

    private static double? Number(JsonNode? value) =>
        double.TryParse(Text(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static string Text(JsonNode? value) => value switch
    {
        null => "null",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => value.ToJsonString(),
    };

    /// <summary>Follows a path such as Items[0].Name or Plugins.length. An empty path is the HTTP status.</summary>
    private static bool Lookup(JsonNode? root, string path, int? status, out JsonNode? value)
    {
        value = null;
        if (string.IsNullOrEmpty(path))
        {
            value = status is null ? null : JsonValue.Create(status.Value);
            return status is not null;
        }

        var node = root;
        foreach (Match m in PathPart().Matches(path))
        {
            if (node is null)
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
                var hit = obj.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (hit.Key is not null)
                {
                    node = hit.Value;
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

                node = JsonValue.Create(len);
                continue;
            }

            return false;
        }

        value = node;
        return true;
    }

    [GeneratedRegex(@"^(?:[A-Za-z0-9_\-]+|\[\d{1,4}\])(?:\.[A-Za-z0-9_\-]+|\[\d{1,4}\])*$|^$")]
    private static partial Regex SafeJsonPath();

    [GeneratedRegex(@"([A-Za-z0-9_\-]+)|\[(\d+)\]")]
    private static partial Regex PathPart();

    [GeneratedRegex(@"(?i)pass(word)?|secret|token|api[_-]?key|apikey|pin($|[^a-z])|hash|salt|private|credential|accesskey")]
    private static partial Regex SecretName();
}
