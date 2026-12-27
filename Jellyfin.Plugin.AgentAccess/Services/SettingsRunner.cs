using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.AgentAccess.Data;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using MediaBrowser.Model.Users;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Changes settings by name after the administrator approved it. The agent never sees the current values: it names a
/// setting and a new value, and this keeps everything else as it is, checks that the server still works, puts everything
/// back when it doesn't, and remembers the old values for the Undo button.
/// </summary>
public partial class SettingsRunner
{
    public const string Server = "server";
    public const string Library = "library";
    public const string PluginArea = "plugin";

    public const string Users = "user";
    public const string Preferences = "userpreferences";
    public const string Tasks = "task";
    public const string Network = "network";

    /// <summary>In place of a user's name: everyone who isn't an administrator.</summary>
    public const string Everyone = "everyone";

    public const int UndoDays = 30;

    private const string Saved = "The new values were saved";
    private const string NothingElse = "No other setting changed";

    /// <summary>
    /// Sections left out, because they belong to Jellyfin itself.
    /// </summary>
    private static readonly HashSet<string> LeftOut = new(StringComparer.OrdinalIgnoreCase) { "database", "migrations", "system" };

    /// <summary>Library and server lists that hold names of installed metadata sites and similar.</summary>
    private static readonly Dictionary<string, MetadataPluginType[]> Providers = new(StringComparer.Ordinal)
    {
        ["MetadataFetchers"] = new[] { MetadataPluginType.MetadataFetcher },
        ["MetadataFetcherOrder"] = new[] { MetadataPluginType.MetadataFetcher },
        ["DisabledMetadataFetchers"] = new[] { MetadataPluginType.MetadataFetcher },
        ["ImageFetchers"] = new[] { MetadataPluginType.ImageFetcher },
        ["ImageFetcherOrder"] = new[] { MetadataPluginType.ImageFetcher },
        ["DisabledImageFetchers"] = new[] { MetadataPluginType.ImageFetcher },
        ["MetadataSavers"] = new[] { MetadataPluginType.MetadataSaver },
        ["DisabledMetadataSavers"] = new[] { MetadataPluginType.MetadataSaver },
        ["LocalMetadataReaderOrder"] = new[] { MetadataPluginType.LocalMetadataProvider },
        ["DisabledLocalMetadataReaders"] = new[] { MetadataPluginType.LocalMetadataProvider },
        ["SubtitleFetcherOrder"] = new[] { MetadataPluginType.SubtitleFetcher },
        ["DisabledSubtitleFetchers"] = new[] { MetadataPluginType.SubtitleFetcher },
        ["LyricFetcherOrder"] = new[] { MetadataPluginType.LyricFetcher },
        ["DisabledLyricFetchers"] = new[] { MetadataPluginType.LyricFetcher },
        ["MediaSegmentProviderOrder"] = new[] { MetadataPluginType.MediaSegmentProvider },
        ["DisabledMediaSegmentProviders"] = new[] { MetadataPluginType.MediaSegmentProvider },
        ["SimilarItemProviders"] = new[] { MetadataPluginType.SimilarityProvider, MetadataPluginType.LocalSimilarityProvider },
        ["SimilarItemProviderOrder"] = new[] { MetadataPluginType.SimilarityProvider, MetadataPluginType.LocalSimilarityProvider },
    };

    private static readonly HashSet<string> HardwareSettings = new(StringComparer.Ordinal)
    {
        "HardwareAccelerationType", "VaapiDevice", "QsvDevice", "EnableHardwareEncoding", "EncoderAppPath",
    };

    private readonly AccessStore _store;
    private readonly AuditLog _audit;
    private readonly ServerReader _reader;
    private readonly ServerHealth _health;
    private readonly IServerApplicationHost _host;
    private readonly IServerConfigurationManager _config;
    private readonly ILibraryManager _library;
    private readonly IPluginManager _plugins;
    private readonly IProviderManager _providers;
    private readonly ILocalizationManager _localization;
    private readonly IMediaEncoder _encoder;
    private readonly IXmlSerializer _xml;
    private readonly IUserManager _users;
    private readonly ITaskManager _tasks;
    private readonly ISystemManager _system;
    private readonly IServiceProvider _services;
    private readonly ILogger<SettingsRunner> _logger;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly string _undoFolder;

    public SettingsRunner(AccessStore store, AuditLog audit, ServerReader reader, ServerHealth health, IServerApplicationHost host, IServerConfigurationManager config, ILibraryManager library, IPluginManager plugins, IProviderManager providers, ILocalizationManager localization, IMediaEncoder encoder, IXmlSerializer xml, IUserManager users, ITaskManager tasks, ISystemManager system, ILogger<SettingsRunner> logger, IServiceProvider services)
    {
        _store = store;
        _audit = audit;
        _reader = reader;
        _health = health;
        _host = host;
        _config = config;
        _library = library;
        _plugins = plugins;
        _providers = providers;
        _localization = localization;
        _encoder = encoder;
        _xml = xml;
        _users = users;
        _tasks = tasks;
        _system = system;
        _services = services;
        _logger = logger;
        _undoFolder = Path.Combine(store.DataFolder, "undo");
    }

    // ---------------- What can be changed ----------------

    /// <summary>One settings object: a class, how to read it and how to save it.</summary>
    private sealed record Section(string Area, Guid? Id, string? Name, Type Type, Func<object> Load, Action<object> Save, string? File)
    {
        public string Label => Area switch
        {
            Server => "Server settings",
            Library => "Library " + Name,
            PluginArea => "Plugin " + Name,
            Users => "User " + Name,
            Preferences => "Playback and display choices of " + Name,
            Tasks => "Scheduled task " + Name,
            _ => "Server settings, " + Area,
        };

        public bool Is(SettingItem x) => x.Area == Area && x.TargetId == Id;
    }

    private sealed record Change(SettingItem Item, SettingsCatalog.Found Found, JsonNode? Value);

    public IEnumerable<string> Areas() => new[] { Server }.Concat(_config.GetConfigurationStores().Select(s => s.Key).Where(k => !LeftOut.Contains(k)).Order(StringComparer.Ordinal)).Append(Library).Append(Users).Append(Preferences).Append(Tasks);

    /// <summary>Loaded plugins that have settings, apart from this one.</summary>
    public IEnumerable<string> PluginNames() => PluginsWithSettings().Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<LocalPlugin> PluginsWithSettings() => _plugins.Plugins
        .Where(p => p.Instance is IHasPluginConfiguration && p.Id != Guid.Parse(Plugin.PluginGuid))
        .GroupBy(p => p.Id).Select(g => g.OrderByDescending(p => p.Version).First());

    private (Section? Section, string? Error) Open(string? area, string? target)
    {
        area = (area ?? string.Empty).Trim();
        target = string.IsNullOrWhiteSpace(target) ? null : target.Trim();
        if (area.Equals(Library, StringComparison.OrdinalIgnoreCase))
        {
            if (target is null)
            {
                return (null, "Give target: the library's name.");
            }

            var byId = Guid.TryParse(target, out var g) ? g : (Guid?)null;
            var found = _library.GetVirtualFolders().Where(f => Guid.TryParse(f.ItemId, out var id) && (id == byId || string.Equals(f.Name, target, StringComparison.OrdinalIgnoreCase))).ToList();
            return found.Count != 1 || _library.GetItemById(Guid.Parse(found[0].ItemId)) is not CollectionFolder folder
                ? (null, "No library has that name. GET /AgentAccess/Api/Libraries lists them.")
                : (new Section(Library, folder.Id, found[0].Name, typeof(LibraryOptions), folder.GetLibraryOptions, o => folder.UpdateLibraryOptions((LibraryOptions)o), Path.Combine(folder.Path, "options.xml")), null);
        }

        if (area.Equals(PluginArea, StringComparison.OrdinalIgnoreCase))
        {
            if (target is null)
            {
                return (null, "Give target: the plugin's name.");
            }

            var byId = Guid.TryParse(target.Trim('{', '}'), out var g) ? g : (Guid?)null;
            var p = PluginsWithSettings().FirstOrDefault(x => x.Id == byId || x.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
            if (p is null)
            {
                return (null, byId == Guid.Parse(Plugin.PluginGuid) || target.Equals("Agent Access", StringComparison.OrdinalIgnoreCase)
                    ? "Changes to Agent Access itself can never be proposed."
                    : "No loaded plugin with settings has that name.");
            }

            var has = (IHasPluginConfiguration)p.Instance!;
            return (new Section(PluginArea, p.Id, p.Name, has.ConfigurationType, () => has.Configuration, o => has.UpdateConfiguration((BasePluginConfiguration)o), p.Instance!.GetType().GetProperty("ConfigurationFilePath")?.GetValue(p.Instance) as string), null);
        }

        if (IsUserArea(area))
        {
            return OpenUser(area, target);
        }

        if (area.Equals(Tasks, StringComparison.OrdinalIgnoreCase))
        {
            return OpenTask(target);
        }

        if (target is not null)
        {
            return (null, "Leave target out: only library, plugin, user and task settings have one.");
        }

        if (area.Equals(Server, StringComparison.OrdinalIgnoreCase))
        {
            return (new Section(Server, null, null, typeof(ServerConfiguration), () => _config.Configuration, o => _config.ReplaceConfiguration((ServerConfiguration)o), _config.CommonApplicationPaths.SystemConfigurationFilePath), null);
        }

        if (LeftOut.Contains(area))
        {
            return (null, $"The {area.ToLowerInvariant()} settings belong to Jellyfin itself and can't be changed this way.");
        }

        var store = _config.GetConfigurationStores().FirstOrDefault(s => s.Key.Equals(area, StringComparison.OrdinalIgnoreCase));
        return store is null
            ? (null, $"There's no settings area with that name. Areas: {string.Join(", ", Areas())}, {PluginArea}.")
            : (new Section(store.Key, null, null, store.ConfigurationType, () => _config.GetConfiguration(store.Key), o => _config.SaveConfiguration(store.Key, o), Path.Combine(_config.CommonApplicationPaths.ConfigurationDirectoryPath, store.Key.ToLowerInvariant() + ".xml")), null);
    }

    /// <summary>The settings in one area: names, types and choices, never the current values.</summary>
    public (List<SettingsCatalog.Entry>? List, string? Error) Describe(string area, string? target, bool withProviders)
    {
        Type type;
        if (area.Equals(Library, StringComparison.OrdinalIgnoreCase))
        {
            type = typeof(LibraryOptions);
        }
        else if (IsUserArea(area))
        {
            type = UserType(area);
        }
        else if (area.Equals(Tasks, StringComparison.OrdinalIgnoreCase))
        {
            type = typeof(TaskSettings);
        }
        else
        {
            var (section, error) = Open(area, target);
            if (section is null)
            {
                return (null, error);
            }

            type = section.Type;
        }

        var isPlugin = area.Equals(PluginArea, StringComparison.OrdinalIgnoreCase);
        return (SettingsCatalog.Describe(type, !isPlugin).Select(e =>
        {
            var leaf = e.Setting[(e.Setting.LastIndexOf('.') + 1)..];
            return isPlugin || !e.CanChange ? e
                : Providers.TryGetValue(leaf, out var kinds) ? (withProviders ? e with { Choices = Installed(kinds, null) } : e with { Note = "Names of installed metadata sites and similar. Needs the plugins scope to list them." })
                : Hint(leaf) is { } hint ? e with { Note = hint }
                : e;
        }).ToList(), null);
    }

    private static string? Hint(string leaf) => leaf switch
    {
        "PreferredMetadataLanguage" => "A language code such as en or pt-BR.",
        "SubtitleDownloadLanguages" => "Language codes such as eng.",
        "MetadataCountryCode" => "A two-letter country code such as US.",
        "UICulture" => "A language code Jellyfin is translated into, such as en-US.",
        "Schedule" => TaskSchedule.Forms,
        "LoginAttemptsBeforeLockout" => "-1 = never lock out.",
        "MaxParentalRating" => "Jellyfin's own rating score, or null for no limit.",
        "RemoteClientBitrateLimit" => "Bits per second. 0 = no limit.",
        "MaxActiveSessions" => "0 = no limit.",
        _ when LibraryLists.Contains(leaf) => "Library names.",
        _ => null,
    };

    private List<string> Installed(MetadataPluginType[] kinds, string? itemType) => _providers.GetAllMetadataPlugins()
        .Where(s => itemType is null || s.ItemType == itemType)
        .SelectMany(s => s.Plugins).Where(p => kinds.Contains(p.Type)).Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Checks what the agent asked for. Nothing here depends on the current values, because the agent sees the answer.
    /// </summary>
    public (List<SettingItem>? Items, string? Code, string? Error) Check(IReadOnlyList<(string? Area, string? Target, string? Setting, JsonElement Value)> asked, Configuration.PluginConfiguration config, bool knowsUsers = false)
    {
        var items = new List<SettingItem>();
        for (var i = 0; i < asked.Count; i++)
        {
            var a = asked[i];
            var label = asked.Count > 1 ? $"Setting {i + 1}: " : string.Empty;
            var (section, error) = Open(a.Area, a.Target);
            if (section is null && error == UnknownUser && !knowsUsers)
            {
                // Saying so would let an agent find out who has an account. The administrator's card says it instead.
                section = Nobody(a.Area!, a.Target!);
            }

            if (section is null)
            {
                return (null, "invalid_request", label + error);
            }

            if (ApiPath(section) is var path && ChangePolicy.Refuse("POST", path, section.Area == Server ? "{\"IsStartupWizardCompleted\":true}" : string.Empty, config.ExtraBlockedPaths) is { } blocked)
            {
                return (null, "proposal_blocked", label + blocked);
            }

            var (found, notFound) = SettingsCatalog.Find(section.Type, (a.Setting ?? string.Empty).Trim());
            if (found is null)
            {
                return (null, "invalid_request", label + notFound);
            }

            var isPlugin = section.Area == PluginArea;
            var (names, badName) = FromNames(section, found, a.Value);
            var (value, bad) = badName is null ? SettingsCatalog.Check(found, names, !isPlugin) : (null, badName);
            if (bad is null && !isPlugin)
            {
                bad = CheckNames(section, found, ref value);
            }

            if (bad is not null)
            {
                return (null, "invalid_request", label + bad);
            }

            // Compared as written while the agent may not know who has an account: finding two names for one person would tell it.
            var byName = IsUserArea(section.Area) && !knowsUsers;
            if (items.Any(x => x.Area == section.Area && x.Setting == found.Name && (byName || section.Id is null ? string.Equals(x.Target, Called(section, a.Target), StringComparison.OrdinalIgnoreCase) : section.Is(x))))
            {
                return (null, "invalid_request", $"{label}{found.Name} is there twice.");
            }

            var risk = _reader.SettingRisk(section.Area, isPlugin ? section.Id : null, found.Name, value is JsonValue v && v.TryGetValue<string>(out _));
            if (risk is not null && !config.AllowCodeChanges)
            {
                return (null, "code_changes_disabled", label + risk + " Proposals like this are turned off (Agent Access → Settings).");
            }

            var harm = section.Area == Library && found.Name == nameof(LibraryOptions.Enabled) && !ChangePolicy.IsTrue(value) ? "Turns a library off. Its items disappear from Jellyfin."
                : section.Area == Users && found.Name == nameof(UserPolicy.IsDisabled) && ChangePolicy.IsTrue(value) ? "Disables an account. That person is signed out and can't sign in."
                : null;
            if (harm is not null && !config.AllowDestructiveChanges)
            {
                return (null, "destructive_changes_disabled", label + harm + " Destructive proposals are turned off (Agent Access → Settings).");
            }

            if (isPlugin && !SurvivesSaving(section))
            {
                return (null, "invalid_request", $"{label}{section.Name} keeps its settings in a way that can't be changed one at a time. Use a normal proposal step instead (see Help).");
            }

            if (!Accepts(section, found, value))
            {
                return (null, "invalid_request", $"{label}{found.Name} doesn't accept that value.");
            }

            items.Add(new SettingItem
            {
                Area = section.Area,
                Target = Called(section, a.Target),
                TargetId = section.Id,
                Setting = found.Name,
                Value = (names.ValueKind == JsonValueKind.Array && LibraryLists.Contains(found.Leaf) ? a.Value.GetRawText() : value?.ToJsonString()) ?? "null",
                Warning = risk ?? harm ?? Caution(section, found.Name, path),
            });
        }

        // These lists are ignored while their "all" switch is on, which the agent couldn't find out by itself.
        foreach (var (list, all) in new[] { ("EnabledFolders", "EnableAllFolders"), ("EnabledDevices", "EnableAllDevices"), ("EnabledChannels", "EnableAllChannels") })
        {
            if (items.FirstOrDefault(x => x.Area == Users && x.Setting == list) is { } x && !items.Any(y => y.Area == Users && y.TargetId == x.TargetId && y.Target == x.Target && y.Setting == all && y.Value == "false"))
            {
                return (null, "invalid_request", $"Also set {all} to false for the same user: {list} does nothing while it is on.");
            }
        }

        return (items, null, null);
    }

    private static string ApiPath(Section s) => s.Area switch
    {
        Server => "/System/Configuration",
        Library => ChangePolicy.LibraryOptionsPath,
        PluginArea => $"/Plugins/{s.Id:N}/Configuration",
        // Without the real id, so that the answer doesn't depend on whether the user exists.
        Users => $"/Users/{Guid.Empty:N}/Policy",
        Preferences => $"/Users/{Guid.Empty:N}/Configuration",
        Tasks => $"/ScheduledTasks/{s.Id:N}/Triggers",
        _ => "/System/Configuration/" + s.Area,
    };

    private string? Caution(Section section, string setting, string path)
    {
        if (section.Area == PluginArea)
        {
            return _reader.ResetLinkRisk("POST", path, new JsonObject { [setting] = "\u0001" }.ToJsonString());
        }

        if (section.Area == Network)
        {
            return NetworkSettings.Caution(setting);
        }

        return setting switch
        {
            nameof(UserPolicy.EnableContentDeletion) or nameof(UserPolicy.EnableContentDeletionFromFolders) => "Decides whether this person can delete media files from the disk.",
            nameof(UserPolicy.EnableRemoteAccess) => "Decides whether this person can connect from outside your home network.",
            nameof(UserPolicy.EnableLiveTvManagement) => "Decides whether this person can manage recordings.",
            "TranscodingTempPath" or "CachePath" => "Jellyfin deletes every old file inside this folder by itself, subfolders included. It must be an empty folder used for nothing else.",
            "MetadataPath" => "Pictures and metadata already saved in the old folder are not moved. They're missing until you move them or scan again.",
            "CorsHosts" => "Decides which websites may talk to this server from a visitor's browser.",
            "QuickConnectAvailable" or "EnableLegacyAuthorization" => "Changes how people and apps can sign in.",
            "EnableMetrics" => "Publishes server statistics at /metrics without a sign-in.",
            "SaveLocalMetadata" or "MetadataSavers" => "Decides whether Jellyfin writes files into your media folders.",
            "EnableInternetProviders" => "Decides whether this library asks metadata sites on the internet.",
            _ => null,
        };
    }

    /// <summary>Languages, countries, device names, folders and names of installed metadata sites.</summary>
    private string? CheckNames(Section section, SettingsCatalog.Found found, ref JsonNode? value)
    {
        if (section.Area == Network && NetworkSettings.Check(found.Name, value) is { } wrong)
        {
            return wrong;
        }

        if (section.Area == Tasks)
        {
            var lines = new JsonArray();
            foreach (var line in ((JsonArray)value!).Select(x => x!.ToString()))
            {
                var trigger = TaskSchedule.Read(line);
                if (trigger is null || trigger.IntervalTicks < TimeSpan.TicksPerMinute || trigger.IntervalTicks > 366 * TimeSpan.TicksPerDay)
                {
                    return $"\"{Text.Clean(line, 60)}\" isn't a schedule. Use {TaskSchedule.Forms}";
                }

                lines.Add(TaskSchedule.Write(trigger));
            }

            value = lines;
            return null;
        }

        var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (found.Leaf == nameof(UserPolicy.LoginAttemptsBeforeLockout) && value!.ToString() == "0")
        {
            return "LoginAttemptsBeforeLockout must be -1 (never lock out) or at least 1.";
        }

        if (section.Area == Preferences && found.Leaf.EndsWith("LanguagePreference", StringComparison.Ordinal) && text is { Length: > 0 } && !IsLanguage(text))
        {
            return $"\"{Text.Clean(text, 20)}\" isn't a language code Jellyfin knows.";
        }

        switch (found.Leaf)
        {
            case "PreferredMetadataLanguage" when !(text!.Length == 0 && section.Area == Library) && !IsLanguage(text):
                return $"\"{Text.Clean(text, 20)}\" isn't a language code Jellyfin knows.";
            case "MetadataCountryCode" when !(text!.Length == 0 && section.Area == Library) && !_localization.GetCountries().Any(c => c.TwoLetterISORegionName.Equals(text, StringComparison.OrdinalIgnoreCase)):
                return $"\"{Text.Clean(text, 20)}\" isn't a country code Jellyfin knows.";
            case "UICulture" when !_localization.GetLocalizationOptions().Any(o => o.Value.Equals(text, StringComparison.OrdinalIgnoreCase)):
                return $"Jellyfin isn't translated into \"{Text.Clean(text, 20)}\".";
            case "SubtitleDownloadLanguages" when (value as JsonArray)!.Select(x => x!.ToString()).FirstOrDefault(x => !IsLanguage(x)) is { } bad:
                return $"\"{Text.Clean(bad, 20)}\" isn't a language code Jellyfin knows.";
            // These two end up unquoted on ffmpeg's command line, so nothing but a device name may get through.
            case "VaapiDevice" or "QsvDevice" when section.Area == "encoding" && !DeviceName().IsMatch(text!):
                return $"{found.Leaf} must be a device such as /dev/dri/renderD128, or empty.";
        }

        if (text is not null && FolderName().IsMatch(found.Leaf) && text.IndexOfAny(new[] { '"', '\'', '\n', '\r', '\t', '`' }) >= 0)
        {
            return $"{found.Leaf} can't contain quotes or line breaks.";
        }

        var itemType = found.Steps.FirstOrDefault(x => x.EntryType == typeof(TypeOptions) || x.EntryType == typeof(MetadataOptions))?.Key;
        if (itemType is not null)
        {
            var known = _providers.GetAllMetadataPlugins().Select(x => x.ItemType).ToList();
            if (!known.Contains(itemType))
            {
                return $"\"{Text.Clean(itemType, 40)}\" isn't a kind of item. Use one of: {string.Join(", ", known)}.";
            }
        }

        if (value is JsonArray list && Providers.TryGetValue(found.Leaf, out var kinds))
        {
            var installed = Installed(kinds, itemType);
            var names = new JsonArray();
            foreach (var name in list.Select(x => x!.ToString()))
            {
                var match = installed.FirstOrDefault(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    return $"{found.Name}: nothing called \"{Text.Clean(name, 60)}\" is installed for this. GET /AgentAccess/Api/Settings lists the choices.";
                }

                names.Add(match);
            }

            value = names;
        }

        return null;
    }

    private bool IsLanguage(string code) => LanguageCode().IsMatch(code) && (_localization.FindLanguageInfo(code) ?? _localization.FindLanguageInfo(code.Split('-')[0])) is not null;

    // ---------------- Before approval ----------------

    /// <summary>One row on the administrator's card.</summary>
    public sealed record Row(string Where, string Setting, string Now, string After, bool Same, string? Warning);

    /// <summary>What the administrator approves. The mark changes when any of the values shown has changed since.</summary>
    public sealed record Preview(List<Row> Rows, List<string> Problems, string Mark);

    /// <summary>The current and new values, for the administrator only.</summary>
    public Preview Show(Proposal p)
    {
        var rows = new List<Row>();
        var problems = new List<string>();
        var seen = new StringBuilder();
        foreach (var (section, changes, error) in Plan(p.Settings!.Items))
        {
            if (section is null)
            {
                problems.Add(error!);
                continue;
            }

            var current = ToJson(section);
            var after = Apply(section, current, changes);
            var keepsSecret = section.Area == PluginArea && HasSecret(current);
            foreach (var c in changes)
            {
                var now = SettingsCatalog.Get(current, c.Found);
                seen.Append(section.Label).Append('\n').Append(c.Found.Name).Append('\n').Append(now?.ToJsonString() ?? "null").Append('\n');
                var secret = now is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 && Redactor.IsSecretKey(c.Found.Leaf, s);
                var warnings = new[]
                {
                    c.Item.Warning,
                    keepsSecret && MovesTo().IsMatch(c.Found.Leaf) ? "This plugin has a saved password or key. If this is a server the agent controls, the saved secret could be sent to it." : null,
                    section.Area == Users && c.Found.Name == nameof(UserPolicy.EnableRemoteAccess) && !ChangePolicy.IsTrue(c.Value) && IsAdministrator(section) ? "This person is an administrator: without remote access they can only manage the server from home." : null,
                };
                rows.Add(new Row(section.Label, c.Found.Name, secret ? "(hidden)" : Readable(ToNames(c.Found, now)), Readable(ToNames(c.Found, c.Value)), SettingsCatalog.Same(now, c.Value), string.Join(" ", warnings.Where(x => x is not null)) is { Length: > 0 } w ? w : null));
            }

            problems.AddRange(Problems(section, current, after, changes));
        }

        return new Preview(rows, problems, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seen.ToString()))));
    }

    private static string Readable(JsonNode? n) => n is null ? "(not set)" : n is JsonArray { Count: 0 } ? "(empty list)" : n is JsonValue v && v.TryGetValue<string>(out var s) ? (s.Length == 0 ? "(empty)" : s) : n.ToJsonString(Plain);

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static bool HasSecret(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(kv => (kv.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 && Redactor.IsSecretKey(kv.Key, s)) || HasSecret(kv.Value)),
        JsonArray a => a.Any(HasSecret),
        _ => false,
    };

    /// <summary>Reasons not to start, which only the administrator sees because they say something about the server.</summary>
    private List<string> Problems(Section section, JsonObject current, JsonObject after, List<Change> changes)
    {
        var list = new List<string>();
        if (!SurvivesSaving(section))
        {
            list.Add(section.Label + ": saving these settings would lose some of them, so they're left alone.");
        }

        if (section.Area == PluginArea)
        {
            return list;
        }

        if (section.Area == Server && after["MinResumePct"]!.GetValue<int>() >= after["MaxResumePct"]!.GetValue<int>())
        {
            list.Add("MinResumePct must be lower than MaxResumePct.");
        }

        if (section.Area == Users && IsAdministrator(section) && ChangePolicy.IsTrue(after[nameof(UserPolicy.IsDisabled)]))
        {
            list.Add(section.Label + " is an administrator and can't be disabled this way.");
        }

        if (IsUserArea(section.Area) && ChangePolicy.Refuse("POST", $"/Users/{section.Id:N}/{(section.Area == Users ? "Policy" : "Configuration")}", string.Empty, Plugin.Instance!.Configuration.ExtraBlockedPaths) is { } blocked)
        {
            list.Add(blocked);
        }

        if (section.Area == Network)
        {
            if (_keep is not null)
            {
                list.Add("Another network change is still waiting for Keep or Undo.");
            }

            list.AddRange(NetworkSettings.Problems((NetworkConfiguration)section.Load(), after.Deserialize<NetworkConfiguration>(SettingsCatalog.Json)!));
            return list;
        }

        foreach (var c in changes.Where(c => FolderName().IsMatch(c.Found.Leaf) && c.Value is JsonValue))
        {
            var path = c.Value!.ToString();
            if (path.Length == 0 || SettingsCatalog.Same(c.Value, SettingsCatalog.Get(current, c.Found)))
            {
                continue;
            }

            if (c.Found.Leaf is "EncoderAppPath" or "EncoderAppPathDisplay")
            {
                if (!File.Exists(path))
                {
                    list.Add($"{c.Found.Name}: there is no such file.");
                }

                continue;
            }

            if (!Directory.Exists(path))
            {
                list.Add($"{c.Found.Name}: there is no such folder on the server.");
            }
            else if (!CanWrite(path) && c.Found.Leaf != "FallbackFontPath")
            {
                list.Add($"{c.Found.Name}: Jellyfin can't write to that folder.");
            }
            else if (c.Found.Leaf is "TranscodingTempPath" or "CachePath" && Directory.EnumerateFileSystemEntries(path).Any())
            {
                list.Add($"{c.Found.Name}: that folder isn't empty, and Jellyfin would delete the files in it as they get old. Choose an empty folder.");
            }
        }

        return list;
    }

    private static bool CanWrite(string folder)
    {
        try
        {
            using var _ = new FileStream(Path.Combine(folder, ".agent-access-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private IEnumerable<(Section? Section, List<Change> Changes, string? Error)> Plan(IEnumerable<SettingItem> items)
    {
        foreach (var group in items.GroupBy(x => (x.Area, x.TargetId, x.TargetId is null ? x.Target : null)).SelectMany(ForEachUser))
        {
            var (section, error) = Open(group.Key.Area, group.Key.TargetId?.ToString("N") ?? group.Items[0].Target);
            var changes = new List<Change>();
            foreach (var x in section is null ? new List<SettingItem>() : group.Items)
            {
                var (found, notFound) = SettingsCatalog.Find(section!.Type, x.Setting);
                if (found is null)
                {
                    error = notFound;
                    section = null;
                    break;
                }

                var (value, unknown) = FromNames(section, found, JsonDocument.Parse(x.Value).RootElement);
                if (unknown is not null)
                {
                    error = unknown;
                    section = null;
                    break;
                }

                changes.Add(new Change(x, found, JsonNode.Parse(value.GetRawText())));
            }

            yield return (section, changes, section is null ? $"{group.Items[0].Target ?? group.Key.Area}: {error}" : null);
        }
    }

    private JsonObject Apply(Section section, JsonObject current, List<Change> changes)
    {
        var after = (JsonObject)current.DeepClone();
        foreach (var c in changes)
        {
            SettingsCatalog.Set(after, c.Found, c.Value, step => NewEntry(step, c.Found));
        }

        return after;
    }

    /// <summary>
    /// A keyed entry that isn't there means Jellyfin uses its defaults. Once it exists, an empty list means "none", so a new
    /// one starts with what the defaults gave.
    /// </summary>
    private JsonObject NewEntry(SettingsCatalog.Step step, SettingsCatalog.Found found)
    {
        object entry;
        if (step.EntryType == typeof(TypeOptions))
        {
            var server = _config.Configuration.MetadataOptions.FirstOrDefault(x => string.Equals(x.ItemType, step.Key, StringComparison.OrdinalIgnoreCase));
            string[] On(MetadataPluginType kind, string[]? disabled) => Installed(new[] { kind }, step.Key).Except(disabled ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase).ToArray();
            entry = new TypeOptions
            {
                Type = step.Key!,
                MetadataFetchers = On(MetadataPluginType.MetadataFetcher, server?.DisabledMetadataFetchers),
                MetadataFetcherOrder = server?.MetadataFetcherOrder ?? Array.Empty<string>(),
                ImageFetchers = On(MetadataPluginType.ImageFetcher, server?.DisabledImageFetchers),
                ImageFetcherOrder = server?.ImageFetcherOrder ?? Array.Empty<string>(),
            };
        }
        else if (step.EntryType == typeof(ImageOption))
        {
            var type = Enum.Parse<ImageType>(step.Key!);
            var itemType = found.Steps[0].Key!;
            var defaults = new TypeOptions { Type = itemType }.GetImageOptions(type);
            entry = new ImageOption { Type = type, Limit = defaults.Limit, MinWidth = defaults.MinWidth };
        }
        else
        {
            entry = new MetadataOptions { ItemType = step.Key! };
        }

        return (JsonObject)JsonSerializer.SerializeToNode(entry, step.EntryType!, SettingsCatalog.Json)!;
    }

    // ---------------- Making the change ----------------

    /// <summary>Old and new values of everything a proposal changed, kept so it can be undone. Holds real values, so it is private.</summary>
    private sealed class UndoFile
    {
        public List<UndoEntry> Entries { get; set; } = new();
    }

    private sealed class UndoEntry
    {
        public string Area { get; set; } = string.Empty;

        public Guid? Id { get; set; }

        /// <summary>The setting, or the whole list or group it is in.</summary>
        public string Property { get; set; } = string.Empty;

        public JsonNode? Old { get; set; }

        public JsonNode? New { get; set; }
    }

    /// <summary>Runs an approved change. Returns null when another one is running, and otherwise the finished proposal.</summary>
    public async Task<Proposal?> Run(Guid id, Uri address)
    {
        if (!await _one.WaitAsync(0).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var (ok, result, detail, checks) = await Change_(id, address).ConfigureAwait(false);
            if (ok && WaitForKeep(id, checks, detail) is { } waiting)
            {
                return waiting;
            }

            var p = _store.Transition(id, ProposalStatus.Running, x =>
            {
                x.Status = ok ? ProposalStatus.Done : ProposalStatus.Failed;
                x.FinishedUtc = DateTime.UtcNow;
                x.Result = result;
                x.Settings!.Checks = checks;
                x.Settings.AdminDetail = detail;
                x.Settings.RestartNeeded = ok && _host.HasPendingRestart;
                x.Settings.UndoUntilUtc = File.Exists(UndoPath(id)) ? DateTime.UtcNow.AddDays(UndoDays) : null;
            });
            _audit.Add("settings change", p?.TokenId, ok ? "done" : "failed", result, ok ? "allowed" : "error", null);
            return p ?? _store.Proposal(id);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<(bool Ok, string Result, string? Detail, List<CheckLine> Checks)> Change_(Guid id, Uri address)
    {
        var checks = new List<CheckLine>();
        var touched = new List<(Section Section, JsonObject Before, HashSet<string> Asked)>();
        var details = new List<string>();
        var undoPath = UndoPath(id);
        try
        {
            var plan = Plan(_store.Proposal(id)!.Settings!.Items).ToList();
            var blockers = plan.Select(x => x.Error).OfType<string>().ToList();
            blockers.AddRange(plan.Where(x => x.Section is not null).SelectMany(x => ToJson(x.Section!) is var now ? Problems(x.Section!, now, Apply(x.Section!, now, x.Changes), x.Changes) : new()));
            if (blockers.Count > 0)
            {
                return (false, "Nothing was changed: the server isn't ready for these values. The administrator can see why.", string.Join("\n", blockers), checks);
            }

            var encoding = plan.FirstOrDefault(x => x.Section!.Area == "encoding");
            var before = await _health.Take(address).ConfigureAwait(false);
            var couldEncode = encoding.Section is not null && await _health.CanEncode((EncodingOptions)encoding.Section.Load()).ConfigureAwait(false);
            var log = LogPosition.Now(_config.CommonApplicationPaths.LogDirectoryPath);

            var work = plan.Select(x => (Section: x.Section!, x.Changes, Before: ToJson(x.Section!))).Select(x => (x.Section, x.Changes, x.Before, After: Apply(x.Section, x.Before, x.Changes))).ToList();
            Directory.CreateDirectory(_undoFolder);
            var undo = new UndoFile
            {
                Entries = work.SelectMany(w => w.Changes.Select(c => c.Found.Steps[0].JsonName).Distinct().Select(name => new UndoEntry
                {
                    Area = w.Section.Area,
                    Id = w.Section.Id,
                    Property = name,
                    Old = w.Before[name]?.DeepClone(),
                    New = w.After[name]?.DeepClone(),
                })).ToList(),
            };
            Write(undoPath, undo);
            var networkFile = work.FirstOrDefault(w => w.Section.Area == Network).Section?.File;
            _oldNetwork = networkFile is not null && File.Exists(networkFile) ? File.ReadAllText(networkFile) : null;

            foreach (var w in work)
            {
                // Added first: a save that fails halfway has to be put back too.
                touched.Add((w.Section, w.Before, w.Changes.Select(c => c.Found.Steps[0].JsonName).ToHashSet()));
                Save(w.Section, w.After);
            }

            // Jellyfin and plugins act on a change in the background.
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var saved = true;
            var others = new List<string>();
            foreach (var w in work)
            {
                var now = ToJson(w.Section);
                var file = FromFile(w.Section);
                foreach (var c in w.Changes)
                {
                    var live = SettingsCatalog.Same(SettingsCatalog.Get(now, c.Found), c.Value);
                    if (!live || (file is not null && !SettingsCatalog.Same(SettingsCatalog.Get(file, c.Found), c.Value)))
                    {
                        saved = false;
                        details.Add($"{w.Section.Label}: {c.Found.Name} {(live ? "wasn't written to the settings file" : "didn't keep the new value")}.");
                    }
                }

                var asked = w.Changes.Select(c => c.Found.Steps[0].JsonName).ToHashSet();
                foreach (var name in now.Select(x => x.Key).Where(x => !asked.Contains(x) && !SettingsCatalog.Same(now[x], w.Before[x])))
                {
                    // A plugin may tidy up its own settings when they're saved. Jellyfin doesn't.
                    details.Add($"{w.Section.Label}: {name} changed too{(w.Section.Area == PluginArea ? ", by the plugin itself" : string.Empty)}.");
                    if (w.Section.Area != PluginArea)
                    {
                        others.Add(name);
                    }
                }
            }

            checks.Add(new CheckLine { Name = Saved, Passed = saved });
            checks.Add(new CheckLine { Name = NothingElse, Passed = others.Count == 0 });
            checks.AddRange(ServerHealth.Compare(before, await _health.Take(address).ConfigureAwait(false)));
            if (encoding.Section is not null)
            {
                var can = await _health.CanEncode((EncodingOptions)encoding.Section.Load()).ConfigureAwait(false);
                var must = couldEncode || encoding.Changes.Any(c => HardwareSettings.Contains(c.Found.Leaf));
                checks.Add(new CheckLine { Name = ServerHealth.Encoder, Passed = must ? can : null });
            }

            var errors = log.Errors();
            if (errors.Count > 0)
            {
                details.Add($"{errors.Count} new error line(s) in Jellyfin's log meanwhile, which may have nothing to do with this:\n" + string.Join("\n", errors.Take(5).Select(x => x.Length > 300 ? x[..300] + "…" : x)));
            }

            var failed = checks.Where(x => x.Passed == false).Select(x => x.Name).ToList();
            if (failed.Count == 0)
            {
                // A plugin may have tidied up what it was given. Undo looks for what is really there.
                foreach (var entry in undo.Entries)
                {
                    entry.New = ToJson(work.First(w => w.Section.Area == entry.Area && w.Section.Id == entry.Id).Section)[entry.Property]?.DeepClone();
                }

                Write(undoPath, undo);
                // The number asked for, not the number of people it was done for: that would tell the agent how many there are.
                var n = _store.Proposal(id)!.Settings!.Items.Count;
                return (true, $"Done. {n} setting{(n == 1 ? " has" : "s have")} the new value{(n == 1 ? string.Empty : "s")} and the server passed its checks.", Joined(details), checks);
            }

            var back = PutBack(touched, details);
            RemoveUndo(undoPath, back);
            return (false, $"Not kept. These checks failed: {string.Join("; ", failed)}. {After(back)}", Joined(details), checks);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A settings change failed");
            details.Insert(0, ex.GetBaseException().Message);
            if (touched.Count == 0)
            {
                RemoveUndo(undoPath, true);
                return (false, "Nothing was changed: the server reported an error before it started.", Joined(details), checks);
            }

            var back = PutBack(touched, details);
            RemoveUndo(undoPath, back);
            return (false, "Not kept: the new values were refused while saving. " + After(back), Joined(details), checks);
        }
    }

    private static string? Joined(List<string> details) => details.Count == 0 ? null : string.Join("\n", details);

    private static string After(bool back) => back ? "Everything was put back as it was." : "Some settings could NOT be put back. The administrator can see which ones.";

    private bool PutBack(List<(Section Section, JsonObject Before, HashSet<string> Asked)> touched, List<string> details)
    {
        var all = true;
        foreach (var (section, before, asked) in Enumerable.Reverse(touched))
        {
            try
            {
                if (!SettingsCatalog.Same(ToJson(section), before) || !SettingsCatalog.Same(FromFile(section) ?? before, before))
                {
                    Save(section, before);
                }
            }
            catch (Exception ex)
            {
                // Some plugins save first and complain afterwards, so what counts is what's there now.
                _logger.LogError(ex, "Settings reported an error while being put back");
            }

            // A plugin may count its saves or tidy other settings each time, so for a plugin only the asked ones have to match.
            var now = ToJson(section);
            var left = before.Select(x => x.Key).Where(x => (section.Area != PluginArea || asked.Contains(x)) && !SettingsCatalog.Same(now[x], before[x])).ToList();
            if (left.Count > 0)
            {
                all = false;
                details.Add($"{section.Label}: {string.Join(", ", left)} could not be put back. Check this yourself. The old values are kept for {UndoDays} days in {_undoFolder}.");
            }
        }

        return all;
    }

    // ---------------- Undo ----------------

    /// <summary>Puts the old values back. Returns why it can't, or null when it did.</summary>
    public async Task<string?> Undo(Guid id, string by, Uri address)
    {
        if (!await _one.WaitAsync(0).ConfigureAwait(false))
        {
            return "Another settings change is running. Try again in a moment.";
        }

        try
        {
            var p = _store.Proposal(id);
            if (p?.Settings is null || p.Status != ProposalStatus.Done || p.Settings.UndoneUtc is not null)
            {
                return "There is nothing to undo here.";
            }

            if (p.Settings.UndoUntilUtc < DateTime.UtcNow || Read(UndoPath(id)) is not { } undo)
            {
                return $"The old values are kept for {UndoDays} days and are gone now.";
            }

            var work = new List<(Section Section, JsonObject Now, JsonObject Back)>();
            foreach (var group in undo.Entries.GroupBy(x => (x.Area, x.Id)))
            {
                var (section, error) = Open(group.Key.Area, group.Key.Id?.ToString("N"));
                if (section is null)
                {
                    return "It can't be undone: " + error;
                }

                var now = ToJson(section);
                if (group.FirstOrDefault(x => !SettingsCatalog.Same(now[x.Property], x.New)) is { } other)
                {
                    return $"{section.Label}: {other.Property} was changed again after this. Undoing would lose that newer change, so nothing was done.";
                }

                var back = (JsonObject)now.DeepClone();
                foreach (var x in group)
                {
                    back[x.Property] = x.Old?.DeepClone();
                }

                work.Add((section, now, back));
            }

            var before = await _health.Take(address).ConfigureAwait(false);
            var touched = new List<(Section Section, JsonObject Before, HashSet<string> Asked)>();
            try
            {
                foreach (var w in work)
                {
                    touched.Add((w.Section, w.Now, undo.Entries.Where(x => x.Area == w.Section.Area && x.Id == w.Section.Id).Select(x => x.Property).ToHashSet()));
                    Save(w.Section, w.Back);
                    if (!undo.Entries.Where(x => x.Area == w.Section.Area && x.Id == w.Section.Id).All(x => SettingsCatalog.Same(ToJson(w.Section)[x.Property], x.Old)))
                    {
                        throw new InvalidOperationException(w.Section.Label + " didn't take the old values.");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Undoing a settings change failed");
                var details = new List<string>();
                return $"Undo failed: {ex.GetBaseException().Message} " + (PutBack(touched, details) ? "Nothing was changed." : string.Join(" ", details));
            }

            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            var checks = ServerHealth.Compare(before, await _health.Take(address).ConfigureAwait(false));
            var bad = checks.Where(x => x.Passed == false).Select(x => x.Name).ToList();
            _store.Transition(id, ProposalStatus.Done, x =>
            {
                x.Settings!.UndoneUtc = DateTime.UtcNow;
                x.Settings.UndoneBy = by;
                x.Settings.RestartNeeded = undo.Entries.Any(e => e.Area == Network && NetworkSettings.NeedsRestart(e.Property) && !SettingsCatalog.Same(e.Old, e.New));
                x.Result += " Undone later by the administrator.";
            });
            RemoveUndo(UndoPath(id), true);
            return bad.Count == 0 ? null : $"The old values are back, but these checks now fail: {string.Join("; ", bad)}.";
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Runs once when Jellyfin starts. A change that was cut off by a crash or a restart was never checked, so its old
    /// values are put back.
    /// </summary>
    public async Task RecoverOnce()
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            Recover();
        }
        finally
        {
            _one.Release();
        }
    }

    private void Recover()
    {
        foreach (var p in _store.Proposals().Where(x => x.Settings is not null && x.Status == ProposalStatus.Running))
        {
            if (p.Settings!.Keep is not null)
            {
                KeepAfterStart(p);
                continue;
            }

            var path = UndoPath(p.Id);
            var details = new List<string>();
            var back = true;
            foreach (var group in (Read(path)?.Entries ?? new List<UndoEntry>()).GroupBy(x => (x.Area, x.Id)))
            {
                try
                {
                    var (section, error) = Open(group.Key.Area, group.Key.Id?.ToString("N"));
                    if (section is null)
                    {
                        throw new InvalidOperationException(error);
                    }

                    var now = ToJson(section);
                    foreach (var x in group)
                    {
                        now[x.Property] = x.Old?.DeepClone();
                    }

                    Save(section, now);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "A settings change that was cut off could not be put back");
                    back = false;
                    details.Add($"{group.Key.Area}: {ex.GetBaseException().Message}");
                }
            }

            RemoveUndo(path, back);
            var result = "Not kept: Jellyfin stopped before the change could be checked. " + After(back);
            _store.Transition(p.Id, ProposalStatus.Running, x =>
            {
                x.Status = ProposalStatus.Failed;
                x.FinishedUtc = DateTime.UtcNow;
                x.Result = result;
                x.Settings!.AdminDetail = Joined(details);
                x.Settings.UndoUntilUtc = back ? null : DateTime.UtcNow.AddDays(UndoDays);
            });
            _audit.Add("settings change", p.TokenId, "failed", result, "error", null);
        }

        Tidy();
    }

    /// <summary>Removes old values that can no longer be used: past their time, undone, or cleared from History.</summary>
    public void Tidy()
    {
        if (!Directory.Exists(_undoFolder))
        {
            return;
        }

        var keep = _store.Proposals().Where(x => x.Status == ProposalStatus.Running || x.Settings?.UndoUntilUtc > DateTime.UtcNow).Select(x => UndoPath(x.Id)).ToHashSet();
        foreach (var file in Directory.EnumerateFiles(_undoFolder).Where(x => !keep.Contains(x)).ToList())
        {
            File.Delete(file);
        }
    }

    private string UndoPath(Guid id) => Path.Combine(_undoFolder, id.ToString("N") + ".json");

    private static void Write(string path, UndoFile undo) => PrivateFile.Write(path, JsonSerializer.Serialize(undo));

    private static UndoFile? Read(string path) => File.Exists(path) ? JsonSerializer.Deserialize<UndoFile>(File.ReadAllText(path)) : null;

    private static void RemoveUndo(string path, bool putBack)
    {
        // Kept when something couldn't be put back: it's the only copy of the old values.
        if (putBack && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    // ---------------- Reading and saving ----------------

    private static JsonObject ToJson(Section s)
    {
        var json = (JsonObject)JsonSerializer.SerializeToNode(s.Load(), s.Type, SettingsCatalog.Json)!;
        if (s.Area == Users)
        {
            // Changes by itself, whenever someone mistypes a password or the user is saved.
            json.Remove(nameof(UserPolicy.InvalidLoginAttemptCount));
            foreach (var x in (json[nameof(UserPolicy.AccessSchedules)] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
            {
                x.Remove("Id");
            }
        }

        return json;
    }

    /// <summary>What Jellyfin would read after a restart, or null when there is no such file.</summary>
    private JsonObject? FromFile(Section s) => s.File is not null && File.Exists(s.File)
        ? JsonSerializer.SerializeToNode(_xml.DeserializeFromFile(s.Type, s.File), s.Type, SettingsCatalog.Json) as JsonObject
        : null;

    /// <summary>Always saves a new object: the one that is loaded is in use.</summary>
    private static void Save(Section s, JsonObject values) => s.Save(values.Deserialize(s.Type, SettingsCatalog.Json) ?? throw new InvalidOperationException("The settings couldn't be read back."));

    /// <summary>Whether reading these settings and saving them unchanged keeps all of them.</summary>
    private bool SurvivesSaving(Section s)
    {
        // These live in Jellyfin's database, not in a file, and are its own types. What they lose is not saved by Jellyfin either.
        if (IsUserArea(s.Area) || s.Area == Tasks)
        {
            return true;
        }

        try
        {
            var now = s.Load();
            return Compared(now) == Compared(ToJson(s).Deserialize(s.Type, SettingsCatalog.Json)!);

            // Jellyfin's JSON marks every time as UTC. The time itself is unchanged, so only the added "Z" is ignored.
            string Compared(object o) => UtcMark().Replace(Xml(o), "$1");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException or InvalidCastException)
        {
            _logger.LogInformation(ex, "{Section} can't be changed one setting at a time", s.Label);
            return false;
        }
    }

    /// <summary>Tries the value on a copy: a plugin can have its own rules for how a value is written.</summary>
    private bool Accepts(Section s, SettingsCatalog.Found found, JsonNode? value)
    {
        try
        {
            var copy = ToJson(s);
            SettingsCatalog.Set(copy, found, value, step => NewEntry(step, found));
            var read = JsonSerializer.SerializeToNode(copy.Deserialize(s.Type, SettingsCatalog.Json), s.Type, SettingsCatalog.Json) as JsonObject;
            return read is not null && SettingsCatalog.Same(SettingsCatalog.Get(read, found), value);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException or System.Reflection.TargetInvocationException)
        {
            return false;
        }
    }

    private string Xml(object o)
    {
        using var stream = new MemoryStream();
        _xml.SerializeToStream(o, stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [GeneratedRegex(@"(>\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?)Z(?=<)")]
    private static partial Regex UtcMark();

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})?$")]
    private static partial Regex LanguageCode();

    [GeneratedRegex(@"^(/dev/dri/(by-path/)?[A-Za-z0-9:.\-]{1,60}|[0-9]{0,2})$")]
    internal static partial Regex DeviceName();

    [GeneratedRegex(@"(Path|PathDisplay|Folder|Directory)$")]
    private static partial Regex FolderName();

    [GeneratedRegex(@"(?i)(host|url|uri|server|address|endpoint|port|domain)$")]
    private static partial Regex MovesTo();
}

/// <summary>Holds up settings changes at startup until one that was cut off has been put back.</summary>
public class SettingsRecovery : BackgroundService
{
    private readonly SettingsRunner _runner;
    private readonly IServerApplicationHost _host;
    private readonly ILogger<SettingsRecovery> _logger;

    public SettingsRecovery(SettingsRunner runner, IServerApplicationHost host, ILogger<SettingsRecovery> logger)
    {
        _runner = runner;
        _host = host;
        _logger = logger;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await _runner.CheckBeforeRestart().ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!_host.CoreStartupHasCompleted)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }

            await _runner.RecoverOnce().ConfigureAwait(false);
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ConfigureAwait(false);
                await _runner.UndoIfNotKept().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // An error thrown here would stop Jellyfin.
            _logger.LogError(ex, "Checking for unfinished settings changes failed");
        }
    }
}
