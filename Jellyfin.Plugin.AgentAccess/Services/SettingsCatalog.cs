using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Serialization;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Users;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Works out from a settings class which settings it has, what each one accepts, and how to change one by its dotted name
/// (such as TrickplayOptions.Interval or TypeOptions.Series.MetadataFetchers). It only looks at the class, never at the
/// saved values, so what it returns is safe to show an agent.
/// </summary>
public static partial class SettingsCatalog
{
    private const int MaxDepth = 3;

    private const int MaxText = 20000;

    private const int MaxList = 500;

    /// <summary>Lists whose entries are found by one of their own fields, so an entry can be named in a dotted path.</summary>
    private static readonly Dictionary<Type, string> KeyedBy = new()
    {
        [typeof(TypeOptions)] = nameof(TypeOptions.Type),
        [typeof(ImageOption)] = nameof(ImageOption.Type),
        [typeof(MetadataOptions)] = nameof(MetadataOptions.ItemType),
    };

    /// <summary>
    /// Settings the server keeps for itself. SplashscreenLocation is here because Jellyfin shows the file it names to anyone,
    /// without a sign-in.
    /// </summary>
    private static readonly HashSet<string> Internal = new(StringComparer.Ordinal)
    {
        "IsStartupWizardCompleted", "PreviousVersion", "PreviousVersionStr", "PathInfos", "EnableNormalizedItemByNameIds", "EnableCaseSensitiveItemIds", "SkipDeserializationForBasicTypes", "ConfigurationVersion", "SchemaVersion", "SplashscreenLocation", "MediaLocationsCreated", "CodecsUsed",
    };

    /// <summary>Settings of one class that an agent can never change: sign-in, administrator rights and passwords.</summary>
    private static readonly Dictionary<Type, HashSet<string>> OffLimits = new()
    {
        [typeof(UserPolicy)] = new(StringComparer.Ordinal) { nameof(UserPolicy.IsAdministrator), nameof(UserPolicy.AuthenticationProviderId), nameof(UserPolicy.PasswordResetProviderId), nameof(UserPolicy.InvalidLoginAttemptCount), nameof(UserPolicy.BlockedMediaFolders), nameof(UserPolicy.BlockedChannels), nameof(UserPolicy.AccessSchedules) },
        [typeof(UserConfiguration)] = new(StringComparer.Ordinal) { nameof(UserConfiguration.EnableLocalPassword) },
        [typeof(NetworkConfiguration)] = new(StringComparer.Ordinal) { nameof(NetworkConfiguration.CertificatePassword), nameof(NetworkConfiguration.BaseUrl) },
    };

    /// <summary>Numbers Jellyfin accepts without complaint but that break something outside these limits.</summary>
    private static readonly Dictionary<string, (double Min, double Max)> Limits = new(StringComparer.Ordinal)
    {
        ["InternalHttpPort"] = (1, 65535),
        ["InternalHttpsPort"] = (1, 65535),
        ["PublicHttpPort"] = (1, 65535),
        ["PublicHttpsPort"] = (1, 65535),
        ["LoginAttemptsBeforeLockout"] = (-1, 100),
        ["MaxActiveSessions"] = (0, 1000),
        ["MaxParentalRating"] = (0, 10000),
        ["MaxParentalSubRating"] = (0, 10000),
        ["MinResumePct"] = (0, 100),
        ["MaxResumePct"] = (1, 100),
        ["MinResumeDurationSeconds"] = (0, 86400),
        ["MinAudiobookResume"] = (0, 1440),
        ["MaxAudiobookResume"] = (0, 1440),
        ["InactiveSessionThreshold"] = (0, 525600),
        ["LibraryMonitorDelay"] = (1, 86400),
        ["LibraryUpdateDuration"] = (1, 86400),
        ["CacheSize"] = (3, 1000000),
        ["RemoteClientBitrateLimit"] = (0, 2000000000),
        ["ImageExtractionTimeoutMs"] = (0, 3600000),
        ["SlowResponseThresholdMs"] = (1, 3600000),
        ["ActivityLogRetentionDays"] = (1, 36500),
        ["LogFileRetentionDays"] = (1, 36500),
        ["LibraryScanFanoutConcurrency"] = (0, 64),
        ["LibraryMetadataRefreshConcurrency"] = (0, 64),
        ["ParallelImageEncodingLimit"] = (0, 64),
        ["DummyChapterDuration"] = (0, 86400),
        ["AutomaticRefreshIntervalDays"] = (0, 3650),
        ["EncodingThreadCount"] = (-1, 256),
        ["DownMixAudioBoost"] = (0.5, 3),
        ["MaxMuxingQueueSize"] = (128, 2147483647),
        ["ThrottleDelaySeconds"] = (10, 3600),
        ["SegmentKeepSeconds"] = (10, 86400),
        ["H264Crf"] = (0, 51),
        ["H265Crf"] = (0, 51),
        ["TonemappingDesat"] = (0, 100),
        ["TonemappingPeak"] = (0, 10000),
        ["VppTonemappingBrightness"] = (0, 100),
        ["VppTonemappingContrast"] = (1, 10),
        ["SubtitleExtractionTimeoutMinutes"] = (1, 1440),
        ["TrickplayOptions.Interval"] = (1, 3600000),
        ["TrickplayOptions.TileWidth"] = (1, 100),
        ["TrickplayOptions.TileHeight"] = (1, 100),
        ["TrickplayOptions.Qscale"] = (2, 31),
        ["TrickplayOptions.JpegQuality"] = (0, 100),
        ["TrickplayOptions.ProcessThreads"] = (0, 256),
        ["PrePaddingSeconds"] = (0, 86400),
        ["PostPaddingSeconds"] = (0, 86400),
    };

    /// <summary>One setting, as an agent sees it.</summary>
    public sealed record Entry(string Setting, string Type, IReadOnlyList<string>? Choices, string? Limits, bool CanChange, string? Note);

    /// <summary>One step of a dotted name: a property, and the entry's key when the property is a keyed list.</summary>
    public sealed record Step(PropertyInfo Property, string? KeyField, string? Key, Type? EntryType)
    {
        /// <summary>The name in the settings themselves, which a plugin can make different from the one in its code.</summary>
        public string JsonName => Property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? Property.Name;
    }

    /// <summary>A setting that was found: how to get to it and the type of its value.</summary>
    public sealed record Found(string Name, IReadOnlyList<Step> Steps, Type Type)
    {
        public string Leaf => Steps[^1].Property.Name;
    }

    /// <summary>Settings are read and written the way Jellyfin's own Dashboard API does it, except that nothing is left out.</summary>
    public static readonly JsonSerializerOptions Json = new(Jellyfin.Extensions.Json.JsonDefaults.PascalCaseOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static List<Entry> Describe(Type type, bool limited)
    {
        var list = new List<Entry>();
        Describe(type, string.Empty, 0, limited, list);
        return list;
    }

    private static void Describe(Type type, string prefix, int depth, bool limited, List<Entry> list)
    {
        foreach (var p in Settings(type))
        {
            var name = prefix + p.Name;
            var t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            if (Internal.Contains(p.Name) || IsOffLimits(type, p.Name))
            {
                continue;
            }

            if (Simple(t) is { } kind)
            {
                var item = ItemType(t) ?? t;
                list.Add(new Entry(name, kind, item.IsEnum ? Choices(item) : null, limited && Limit(name) is { } l ? Range(l) : null, true, null));
            }
            else if (ItemType(t) is { } entry && KeyedBy.TryGetValue(entry, out var key))
            {
                foreach (var inner in Settings(entry).Where(x => x.Name != key))
                {
                    var it = Nullable.GetUnderlyingType(inner.PropertyType) ?? inner.PropertyType;
                    if (Simple(it) is { } k)
                    {
                        list.Add(new Entry($"{name}.<{key}>.{inner.Name}", k, null, null, true, null));
                    }
                    else if (ItemType(it) is { } deeper && KeyedBy.TryGetValue(deeper, out var deepKey))
                    {
                        list.AddRange(Settings(deeper).Where(x => x.Name != deepKey && Simple(x.PropertyType) is not null)
                            .Select(x => new Entry($"{name}.<{key}>.{inner.Name}.<{(deepKey == key ? "Image" + deepKey : deepKey)}>.{x.Name}", Simple(x.PropertyType)!, null, null, true, null)));
                    }
                }
            }
            else if (IsGroup(t) && depth < MaxDepth)
            {
                Describe(t, name + ".", depth + 1, limited, list);
            }
            else
            {
                list.Add(new Entry(name, "other", null, null, false, "A list of entries. Change it with a normal proposal step instead (see Help)."));
            }
        }
    }

    /// <summary>Finds a setting by its dotted name, in any letter case, or says why it can't be changed.</summary>
    public static (Found? Found, string? Error) Find(Type root, string setting)
    {
        var parts = setting.Split('.');
        var steps = new List<Step>();
        var names = new List<string>();
        var type = root;
        for (var i = 0; i < parts.Length; i++)
        {
            var p = Settings(type).FirstOrDefault(x => x.Name.Equals(parts[i], StringComparison.OrdinalIgnoreCase));
            if (p is null || steps.Count > MaxDepth)
            {
                return (null, $"There's no setting called \"{Text.Clean(setting, 120)}\" here. GET /AgentAccess/Api/Settings lists them.");
            }

            if (Internal.Contains(p.Name) || IsOffLimits(type, p.Name))
            {
                // With a new base address saved, Jellyfin answers at neither address until it restarts, so it can't be checked.
                return (null, $"{p.Name} can't be changed by proposal." + (p.Name == nameof(NetworkConfiguration.BaseUrl) ? " Jellyfin stops answering until it restarts, so the administrator has to change it in Dashboard → Networking." : string.Empty));
            }

            names.Add(p.Name);
            var t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            var last = i == parts.Length - 1;
            if (Simple(t) is not null)
            {
                steps.Add(new Step(p, null, null, null));
                return last ? (new Found(string.Join('.', names), steps, p.PropertyType), null) : (null, $"{p.Name} has nothing inside it to change.");
            }

            if (ItemType(t) is { } entry && KeyedBy.TryGetValue(entry, out var field))
            {
                if (i + 2 >= parts.Length)
                {
                    return (null, $"Name the entry and the setting inside it, as in {string.Join('.', names)}.<{field}>.<setting>.");
                }

                var keyType = entry.GetProperty(field)!.PropertyType;
                var key = parts[++i];
                if (keyType.IsEnum)
                {
                    key = Enum.GetNames(keyType).FirstOrDefault(x => x.Equals(key, StringComparison.OrdinalIgnoreCase));
                    if (key is null)
                    {
                        return (null, $"\"{Text.Clean(parts[i], 60)}\" isn't one of: {string.Join(", ", Enum.GetNames(keyType))}.");
                    }
                }

                if (!EntryName().IsMatch(key))
                {
                    return (null, $"\"{Text.Clean(key, 60)}\" isn't a valid entry name.");
                }

                names.Add(key);
                steps.Add(new Step(p, field, key, entry));
                type = entry;
                if (Settings(entry).FirstOrDefault(x => x.Name == field)!.Name.Equals(parts[i + 1], StringComparison.OrdinalIgnoreCase))
                {
                    return (null, $"{field} names the entry and can't be changed.");
                }
            }
            else if (IsGroup(t))
            {
                if (last)
                {
                    return (null, $"{p.Name} is a group. Name one setting inside it, as in {string.Join('.', names)}.{Settings(t).First().Name}.");
                }

                steps.Add(new Step(p, null, null, null));
                type = t;
            }
            else
            {
                return (null, $"{p.Name} is a list of entries, which can't be changed this way. Use a normal proposal step (see Help).");
            }
        }

        return (null, $"There's no setting called \"{Text.Clean(setting, 120)}\" here.");
    }

    /// <summary>Checks a value against the setting's type and limits. Returns it in the form it is stored in.</summary>
    public static (JsonNode? Value, string? Error) Check(Found found, JsonElement v, bool limited)
    {
        var name = found.Name;
        if (v.ValueKind is JsonValueKind.Undefined)
        {
            return (null, $"Give a value for {name}.");
        }

        var under = Nullable.GetUnderlyingType(found.Type);
        if (v.ValueKind is JsonValueKind.Null)
        {
            return under is not null ? (null, null) : (null, $"{name} can't be null. To clear a text or a list, send \"\" or [].");
        }

        var type = under ?? found.Type;
        if (ItemType(type) is { } item)
        {
            if (v.ValueKind != JsonValueKind.Array)
            {
                return (null, $"{name} is a list: send [\"...\"].");
            }

            if (v.GetArrayLength() > MaxList)
            {
                return (null, $"{name}: at most {MaxList} entries.");
            }

            var list = new JsonArray();
            foreach (var x in v.EnumerateArray())
            {
                var (one, error) = One(name, item, x, null);
                if (error is not null)
                {
                    return (null, error);
                }

                if (item != typeof(string) && !item.IsEnum && found.Leaf == "WidthResolutions" && one!.GetValue<int>() is < 32 or > 7680)
                {
                    return (null, $"{name}: each width must be 32 to 7680.");
                }

                list.Add(one);
            }

            return (list, null);
        }

        return One(name, type, v, limited ? Limit(name) : null);
    }

    private static (JsonNode? Value, string? Error) One(string name, Type type, JsonElement v, (double Min, double Max)? limit)
    {
        if (type == typeof(bool))
        {
            return v.ValueKind is JsonValueKind.True or JsonValueKind.False ? (JsonValue.Create(v.GetBoolean()), null) : (null, $"{name} must be true or false.");
        }

        if (type.IsEnum)
        {
            var choices = Choices(type);
            var match = v.ValueKind == JsonValueKind.String ? choices.FirstOrDefault(x => x.Equals(v.GetString(), StringComparison.OrdinalIgnoreCase)) : null;
            return match is not null ? (JsonValue.Create(match), null) : (null, $"{name} must be one of: {string.Join(", ", choices)}.");
        }

        if (type == typeof(Guid))
        {
            return v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var id) ? (JsonSerializer.SerializeToNode(id, Json), null) : (null, $"{name} must be an id.");
        }

        if (type == typeof(string))
        {
            if (v.ValueKind != JsonValueKind.String)
            {
                return (null, $"{name} is text: send it in quotes.");
            }

            var s = v.GetString()!;
            if (s.Length > MaxText)
            {
                return (null, $"{name}: at most {MaxText} characters.");
            }

            if (s.Contains("__REDACTED", StringComparison.Ordinal) || s.Contains("[redacted", StringComparison.OrdinalIgnoreCase))
            {
                return (null, $"{name}: that's a stand-in for a hidden value, not a real one. Leave settings out that should stay as they are.");
            }

            // Settings are saved as XML, which can't hold these.
            return s.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || !WellFormed(s)
                ? (null, $"{name} contains characters that can't be saved.")
                : (JsonValue.Create(s), null);
        }

        if (v.ValueKind != JsonValueKind.Number)
        {
            return (null, $"{name} must be a number.");
        }

        try
        {
            var number = JsonSerializer.Deserialize(v.GetRawText(), type, Json)!;
            var d = Convert.ToDouble(number, CultureInfo.InvariantCulture);
            if (!double.IsFinite(d))
            {
                return (null, $"{name}: that number is too large.");
            }

            return limit is { } l && (d < l.Min || d > l.Max)
                ? (null, $"{name} must be {Range(l)}.")
                : (JsonSerializer.SerializeToNode(number, type, Json), null);
        }
        catch (JsonException)
        {
            return (null, $"{name} must be a {(type == typeof(double) || type == typeof(float) || type == typeof(decimal) ? "number" : "whole number")} in range.");
        }
    }

    /// <summary>The value at a dotted name, or null when it (or the entry it is in) isn't there.</summary>
    public static JsonNode? Get(JsonObject root, Found found)
    {
        JsonNode? node = root;
        foreach (var step in found.Steps)
        {
            node = (node as JsonObject)?[step.JsonName];
            if (step.Key is not null)
            {
                node = Entry_(node as JsonArray, step);
            }
        }

        return node;
    }

    /// <summary>Sets one value. A keyed entry that isn't there yet is made by <paramref name="create"/>.</summary>
    public static void Set(JsonObject root, Found found, JsonNode? value, Func<Step, JsonObject> create)
    {
        var node = root;
        foreach (var step in found.Steps.Take(found.Steps.Count - 1))
        {
            if (step.Key is null)
            {
                if (node[step.JsonName] is not JsonObject inner)
                {
                    node[step.JsonName] = inner = (JsonObject)JsonSerializer.SerializeToNode(Activator.CreateInstance(step.Property.PropertyType), step.Property.PropertyType, Json)!;
                }

                node = inner;
                continue;
            }

            if (node[step.JsonName] is not JsonArray list)
            {
                node[step.JsonName] = list = new JsonArray();
            }

            var entry = Entry_(list, step);
            if (entry is null)
            {
                entry = create(step);
                list.Add(entry);
            }

            node = entry;
        }

        node[found.Steps[^1].JsonName] = value?.DeepClone();
    }

    private static JsonObject? Entry_(JsonArray? list, Step step) =>
        list?.OfType<JsonObject>().FirstOrDefault(x => string.Equals(x[step.KeyField!]?.ToString(), step.Key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Equal once saved: XML turns every line break into a plain one.</summary>
    public static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(Plain(a), Plain(b));

    private static JsonNode? Plain(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(s.ReplaceLineEndings("\n")),
        JsonArray a => new JsonArray(a.Select(Plain).ToArray()),
        JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, Plain(kv.Value)))),
        _ => n?.DeepClone(),
    };

    /// <summary>A choice's names as they are written in the settings. A plugin can give them other names there than in its code.</summary>
    private static List<string> Choices(Type type) => Enum.GetValues(type).Cast<object>()
        .Select(x => JsonSerializer.SerializeToNode(x, type, Json) is JsonValue v && v.TryGetValue<string>(out var s) ? s : x.ToString()!)
        .Distinct(StringComparer.Ordinal).ToList();

    private static IEnumerable<PropertyInfo> Settings(Type type) => type
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod is { IsPublic: true } && p.SetMethod is { IsPublic: true }
            && !p.IsDefined(typeof(XmlIgnoreAttribute)) && !p.IsDefined(typeof(JsonIgnoreAttribute)) && !p.IsDefined(typeof(ObsoleteAttribute)))
        .GroupBy(p => p.Name).Select(g => g.First());

    private static string? Simple(Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        if (t == typeof(bool))
        {
            return "true or false";
        }

        if (t == typeof(string))
        {
            return "text";
        }

        if (t == typeof(Guid))
        {
            return "id";
        }

        if (t.IsEnum)
        {
            return t.IsDefined(typeof(FlagsAttribute)) ? null : "choice";
        }

        if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort) || t == typeof(sbyte))
        {
            return "whole number";
        }

        if (t == typeof(double) || t == typeof(float) || t == typeof(decimal))
        {
            return "number";
        }

        return ItemType(t) is { } item && ItemType(item) is null && Simple(item) is { } s ? "list of " + s : null;
    }

    private static Type? ItemType(Type t) =>
        t == typeof(string) || typeof(IDictionary).IsAssignableFrom(t) ? null
        : t.IsArray ? (t.GetArrayRank() == 1 ? t.GetElementType() : null)
        : t.IsGenericType && typeof(IEnumerable).IsAssignableFrom(t) && t.GetGenericArguments() is { Length: 1 } a ? a[0]
        : typeof(IEnumerable).IsAssignableFrom(t) && t.BaseType is { IsGenericType: true } b && b.GetGenericArguments() is { Length: 1 } c ? c[0] : null;

    private static bool IsGroup(Type t) =>
        t.IsClass && !t.IsAbstract && !typeof(IEnumerable).IsAssignableFrom(t) && t.Namespace?.StartsWith("System", StringComparison.Ordinal) != true
        && t.GetConstructor(Type.EmptyTypes) is not null && Settings(t).Any();

    private static bool IsOffLimits(Type type, string name) => OffLimits.TryGetValue(type, out var names) && names.Contains(name);

    private static (double Min, double Max)? Limit(string name) => Limits.TryGetValue(name, out var l) ? l : null;

    private static string Range((double Min, double Max) l) => string.Create(CultureInfo.InvariantCulture, $"{l.Min} to {l.Max}");

    private static bool WellFormed(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(s[i]) || s[i] is '\uFFFE' or '\uFFFF')
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]{0,40}$")]
    private static partial Regex EntryName();
}
