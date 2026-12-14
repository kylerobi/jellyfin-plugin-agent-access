using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Jellyfin.Data.Enums;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AgentAccess.Data;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Reads server data straight from Jellyfin's services (no API key or admin sign-in is involved) and returns only what a
/// token's scopes allow, redacted.
/// </summary>
public class ServerReader
{
    public const int MaxLogLines = 5000;

    /// <summary>Same shape as Jellyfin's own API (PascalCase, enums as text), so settings can be proposed back as read.</summary>
    public static readonly JsonSerializerOptions SettingsJson = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly IServerApplicationHost _host;
    private readonly IPluginManager _plugins;
    private readonly ITaskManager _tasks;
    private readonly ILibraryManager _library;
    private readonly IActivityManager _activity;
    private readonly ISessionManager _sessions;
    private readonly IUserManager _users;
    private readonly IServerConfigurationManager _config;
    private readonly IApplicationPaths _paths;
    private readonly Redactor _redact;
    private readonly ILogger<ServerReader> _logger;

    public ServerReader(
        IServerApplicationHost host,
        IPluginManager plugins,
        ITaskManager tasks,
        ILibraryManager library,
        IActivityManager activity,
        ISessionManager sessions,
        IUserManager users,
        IServerConfigurationManager config,
        IApplicationPaths paths,
        Redactor redact,
        ILogger<ServerReader> logger)
    {
        _host = host;
        _plugins = plugins;
        _tasks = tasks;
        _library = library;
        _activity = activity;
        _sessions = sessions;
        _users = users;
        _config = config;
        _paths = paths;
        _redact = redact;
        _logger = logger;
    }

    public object System(AgentToken t)
    {
        DateTime? started = null;
        try
        {
            started = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or global::System.ComponentModel.Win32Exception)
        {
        }

        return new
        {
            ServerName = _redact.Text(_host.FriendlyName, t),
            Version = _host.ApplicationVersionString,
            OperatingSystem = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            DotNet = RuntimeInformation.FrameworkDescription,
            InContainer = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true",
            HasPendingRestart = _host.HasPendingRestart,
            StartedUtc = started,
            Plugins = _plugins.Plugins.Count,
            Libraries = _library.GetVirtualFolders().Count,
        };
    }

    public object Plugins(AgentToken t) =>
        _plugins.Plugins
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new
            {
                p.Name,
                p.Id,
                Version = p.Version.ToString(),
                Status = p.Manifest.Status.ToString(),
                p.IsEnabledAndSupported,
                p.RestartRequired,
                HasSettings = p.Instance is IHasPluginConfiguration,
                SettingsReadable = p.Instance is IHasPluginConfiguration && t.HasScope(Scopes.Config) && PluginSettingsReadable(p.Id),
                SettingsAccess = p.Id == Guid.Parse(Plugin.PluginGuid) ? "plugin_settings_this_plugin"
                    : p.Instance is not IHasPluginConfiguration ? "plugin_has_no_settings"
                    : !t.HasScope(Scopes.Config) ? "scope_missing"
                    : PluginSettingsReadable(p.Id) ? "readable" : "plugin_settings_not_ticked",
                Folder = _redact.Path(p.Path, t),
            })
            .ToList();

    public object Tasks(AgentToken t) =>
        _tasks.ScheduledTasks
            .OrderBy(w => w.Category).ThenBy(w => w.Name)
            .Select(w => new
            {
                w.Id,
                w.ScheduledTask.Key,
                w.Name,
                w.Category,
                State = w.State.ToString(),
                w.CurrentProgress,
                LastResult = w.LastExecutionResult is null ? null : new
                {
                    Status = w.LastExecutionResult.Status.ToString(),
                    w.LastExecutionResult.StartTimeUtc,
                    w.LastExecutionResult.EndTimeUtc,
                    ErrorMessage = _redact.Text(w.LastExecutionResult.ErrorMessage, t),
                    LongErrorMessage = Truncate(_redact.Text(w.LastExecutionResult.LongErrorMessage, t), 4000),
                },
            })
            .ToList();

    public object Libraries(AgentToken t)
    {
        var folders = _library.GetVirtualFolders().Select(f =>
        {
            int? count = null;
            if (Guid.TryParse(f.ItemId, out var id))
            {
                try
                {
                    count = _library.GetCount(new InternalItemsQuery { AncestorIds = new[] { id }, Recursive = true, IsFolder = false, IsVirtualItem = false });
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Couldn't count items in {Library}", f.Name);
                }
            }

            return new
            {
                f.Name,
                f.ItemId,
                CollectionType = f.CollectionType?.ToString(),
                Items = count,
                f.RefreshStatus,
                Locations = t.HasScope(Scopes.Paths) ? f.Locations : null,
            };
        }).ToList();

        var totals = new Dictionary<string, int>();
        foreach (var kind in new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode, BaseItemKind.MusicAlbum, BaseItemKind.Audio, BaseItemKind.Book })
        {
            totals[kind.ToString()] = _library.GetCount(new InternalItemsQuery { IncludeItemTypes = new[] { kind }, Recursive = true, IsVirtualItem = false });
        }

        return new { Libraries = folders, Totals = totals };
    }

    public object Items(AgentToken t, string? search, string? type, Guid? libraryId, bool? missingPrimary, int start, int limit)
    {
        var q = new InternalItemsQuery
        {
            Recursive = true,
            IsVirtualItem = false,
            StartIndex = Math.Max(0, start),
            Limit = Math.Clamp(limit, 1, 200),
            OrderBy = new[] { (ItemSortBy.SortName, SortOrder.Ascending) },
        };
        if (!string.IsNullOrWhiteSpace(search))
        {
            q.SearchTerm = search.Trim();
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            if (!Enum.TryParse<BaseItemKind>(type, true, out var kind))
            {
                throw new ArgumentException("Unknown type. Use a Jellyfin item type such as Movie, Series, Season, Episode, MusicAlbum, Audio, BoxSet.");
            }

            q.IncludeItemTypes = new[] { kind };
        }
        else
        {
            q.IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode, BaseItemKind.MusicAlbum, BaseItemKind.MusicArtist, BaseItemKind.BoxSet, BaseItemKind.Book };
        }

        if (libraryId is { } lib)
        {
            q.AncestorIds = new[] { lib };
        }

        IEnumerable<BaseItem> items;
        int total;
        if (missingPrimary == true)
        {
            // Jellyfin can't filter on a missing image in the query, so page through and filter here (capped).
            q.StartIndex = 0;
            q.Limit = 20000;
            var all = _library.GetItemList(q).Where(i => !i.HasImage(ImageType.Primary, 0)).ToList();
            total = all.Count;
            items = all.Skip(Math.Max(0, start)).Take(Math.Clamp(limit, 1, 200));
        }
        else
        {
            var r = _library.GetItemsResult(q);
            total = r.TotalRecordCount;
            items = r.Items;
        }

        return new
        {
            Total = total,
            Items = items.Select(i => new
            {
                i.Id,
                i.Name,
                Type = i.GetBaseItemKind().ToString(),
                Year = i.ProductionYear,
                ParentId = i.ParentId,
                ProviderIds = i.ProviderIds,
                HasPrimaryImage = i.HasImage(ImageType.Primary, 0),
                HasBackdrop = i.HasImage(ImageType.Backdrop, 0),
                HasLogo = i.HasImage(ImageType.Logo, 0),
                i.DateCreated,
                Path = _redact.Path(i.Path, t),
            }).ToList(),
        };
    }

    public object LogFiles() =>
        new DirectoryInfo(_paths.LogDirectoryPath)
            .EnumerateFiles()
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new { f.Name, Size = f.Length, ModifiedUtc = f.LastWriteTimeUtc })
            .ToList();

    /// <summary>The last lines of one log file (optionally only lines containing some text), redacted.</summary>
    public async Task<object?> ReadLog(AgentToken t, string name, int tail, string? contains, CancellationToken ct)
    {
        // Only a plain file name that is really in the log folder: no paths, no "..".
        var file = new DirectoryInfo(_paths.LogDirectoryPath).EnumerateFiles().FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
        if (file is null)
        {
            return null;
        }

        tail = Math.Clamp(tail, 1, MaxLogLines);
        var lines = new Queue<string>(tail);
        var matched = 0;
        await using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs, Encoding.UTF8))
        {
            string? line;
            while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                if (!string.IsNullOrEmpty(contains) && !line.Contains(contains, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                matched++;
                if (lines.Count == tail)
                {
                    lines.Dequeue();
                }

                lines.Enqueue(line);
            }
        }

        var text = _redact.Text(string.Join('\n', lines), t);
        return new { file.Name, MatchingLines = matched, Returned = lines.Count, Text = text };
    }

    public async Task<object> Activity(AgentToken t, int start, int limit, DateTime? since)
    {
        var r = await _activity.GetPagedResultAsync(new ActivityLogQuery
        {
            Skip = Math.Max(0, start),
            Limit = Math.Clamp(limit, 1, 500),
            MinDate = since,
            OrderBy = new[] { (ActivityLogSortBy.DateCreated, SortOrder.Descending) },
        }).ConfigureAwait(false);

        return new
        {
            Total = r.TotalRecordCount,
            Items = r.Items.Select(e => new
            {
                e.Id,
                e.Date,
                e.Type,
                Severity = e.Severity.ToString(),
                Name = _redact.Text(e.Name, t),
                Overview = _redact.Text(e.Overview, t),
                ShortOverview = _redact.Text(e.ShortOverview, t),
                e.ItemId,
                User = e.UserId == Guid.Empty ? null : _redact.UserName(e.UserId, _users.GetUserById(e.UserId)?.Username, t),
            }).ToList(),
        };
    }

    public object Sessions(AgentToken t) =>
        _sessions.Sessions
            .Where(s => s.LastActivityDate > DateTime.UtcNow.AddHours(-1))
            .OrderByDescending(s => s.LastActivityDate)
            .Select(s => new
            {
                s.Id,
                User = s.UserId == Guid.Empty ? null : _redact.UserName(s.UserId, s.UserName, t),
                s.Client,
                s.ApplicationVersion,
                DeviceName = _redact.DeviceName(s.DeviceName, t),
                s.DeviceType,
                s.LastActivityDate,
                s.IsActive,
                NowPlaying = s.NowPlayingItem is null ? null : new { s.NowPlayingItem.Id, s.NowPlayingItem.Name, s.NowPlayingItem.Type, s.NowPlayingItem.SeriesName },
                PlayState = s.PlayState is null ? null : new { s.PlayState.IsPaused, PlayMethod = s.PlayState.PlayMethod?.ToString(), s.PlayState.PositionTicks },
                Transcoding = s.TranscodingInfo is null ? null : new
                {
                    s.TranscodingInfo.VideoCodec,
                    s.TranscodingInfo.AudioCodec,
                    s.TranscodingInfo.Container,
                    s.TranscodingInfo.IsVideoDirect,
                    s.TranscodingInfo.IsAudioDirect,
                    s.TranscodingInfo.Bitrate,
                    s.TranscodingInfo.Framerate,
                    s.TranscodingInfo.CompletionPercentage,
                    HardwareAcceleration = s.TranscodingInfo.HardwareAccelerationType?.ToString(),
                    TranscodeReasons = s.TranscodingInfo.TranscodeReasons.ToString(),
                },
            })
            .ToList();

    public object Users(AgentToken t) =>
        _users.GetUsers()
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(u =>
            {
                var dto = _users.GetUserDto(u, string.Empty);
                var p = dto.Policy;
                return new
                {
                    u.Id,
                    Name = _redact.UserName(u.Id, u.Username, t),
                    u.LastActivityDate,
                    u.LastLoginDate,
                    IsAdministrator = p?.IsAdministrator,
                    IsDisabled = p?.IsDisabled,
                    IsHidden = p?.IsHidden,
                    EnableRemoteAccess = p?.EnableRemoteAccess,
                    EnableAllFolders = p?.EnableAllFolders,
                    EnableContentDeletion = p?.EnableContentDeletion,
                    EnableVideoPlaybackTranscoding = p?.EnableVideoPlaybackTranscoding,
                    RemoteClientBitrateLimit = p?.RemoteClientBitrateLimit,
                    MaxActiveSessions = p?.MaxActiveSessions,
                    AuthenticationProvider = p?.AuthenticationProviderId,
                };
            })
            .ToList();

    /// <summary>Names of the server's setting sections (for Config/Server/{key}).</summary>
    public List<string> ConfigKeys() => _config.GetConfigurationStores().Select(s => s.Key).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    public JsonNode? ServerConfig(AgentToken t, string? key)
    {
        object? value;
        if (string.IsNullOrEmpty(key))
        {
            value = _config.Configuration;
        }
        else
        {
            var store = _config.GetConfigurationStores().FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
            if (store is null)
            {
                return null;
            }

            value = _config.GetConfiguration(store.Key);
        }

        return value is null ? null : _redact.Settings(JsonSerializer.SerializeToNode(value, value.GetType(), SettingsJson), t);
    }

    private static readonly System.Text.RegularExpressions.Regex CodePluginName = new(
        @"(?i)(java ?script|injector|file ?transformation|custom ?tabs|custom ?menu|kefin|enhanced|media ?bar|home ?screen|plugin ?pages|theme|skin|css|html)");

    private static readonly System.Text.RegularExpressions.Regex CodeApiPath = new(
        @"(?i)^/(javascriptinjector|jsinjector|filetransformation|customtabs|custommenulinks|kefintweaks\w*|jellyfinenhanced|mediabar|homescreen\w*|pluginpages)(/|$)");

    private static readonly System.Text.RegularExpressions.Regex PluginPath = new(@"(?i)^/plugins/([0-9a-f\-]{32,36})(/|$)");

    /// <summary>
    /// Says why a call could run new code on the server or in people's browsers, or make someone an administrator.
    /// These are refused unless the administrator allowed them in Settings, and always carry a warning.
    /// </summary>
    public string? CodeRisk(string method, string path, string body)
    {
        var p = ChangePolicy.Normalise(ChangePolicy.Split(path).Path);
        if (p.StartsWith("/packages", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/repositories", StringComparison.OrdinalIgnoreCase))
        {
            return "Installs plugins or changes where plugins are downloaded from. A plugin runs with full control of the server.";
        }

        if (p.StartsWith("/system/configuration/branding", StringComparison.OrdinalIgnoreCase))
        {
            return "Changes the custom CSS or sign-in page text that every user's browser loads.";
        }

        if (CodeApiPath.IsMatch(p))
        {
            return "Calls a plugin that adds scripts, styles or pages to the web client. What it saves runs in every user's browser.";
        }

        var m = PluginPath.Match(p);
        if (m.Success && Guid.TryParse(m.Groups[1].Value, out var id) && method != "DELETE")
        {
            var plugin = _plugins.Plugins.FirstOrDefault(x => x.Id == id);
            if (plugin is not null && CodePluginName.IsMatch(plugin.Name))
            {
                return $"Changes {plugin.Name}, which adds scripts, styles or pages to the web client. What it saves runs in every user's browser.";
            }
        }

        JsonNode? node = null;
        try
        {
            node = string.IsNullOrEmpty(body) ? null : JsonNode.Parse(body);
        }
        catch (JsonException)
        {
        }

        if (p.Equals("/system/configuration", StringComparison.OrdinalIgnoreCase) && node is JsonObject cfg)
        {
            var sent = cfg.FirstOrDefault(kv => kv.Key.Equals("PluginRepositories", StringComparison.OrdinalIgnoreCase)).Value as JsonArray;
            if (sent is not null)
            {
                var now = _config.Configuration.PluginRepositories.Select(r => r.Url ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var urls = sent.Select(r => (r as JsonObject)?.FirstOrDefault(kv => kv.Key.Equals("Url", StringComparison.OrdinalIgnoreCase)).Value?.ToString() ?? string.Empty);
                if (urls.Any(u => !now.Contains(u)))
                {
                    return "Adds or changes a plugin repository. Plugins installed from it run with full control of the server.";
                }
            }
        }

        if (p.StartsWith("/users", StringComparison.OrdinalIgnoreCase) && body.Contains("IsAdministrator", StringComparison.OrdinalIgnoreCase) && FindTrue(node, "IsAdministrator"))
        {
            return "Makes a user an administrator.";
        }

        return null;
    }

    private static bool FindTrue(JsonNode? node, string key) => node switch
    {
        JsonObject o => o.Any(kv => (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && kv.Value is JsonValue v && v.TryGetValue<bool>(out var b) && b) || FindTrue(kv.Value, key)),
        JsonArray a => a.Any(x => FindTrue(x, key)),
        _ => false,
    };

    public sealed record PluginAccessInfo(Guid Id, string Name, bool HasSettings, bool SettingsReadable, string Code, string Reason, string? AdminSetting);

    /// <summary>Finds an installed plugin by id (any GUID format) or exact name.</summary>
    public (Guid Id, string Name)? FindPlugin(string idOrName)
    {
        var raw = (idOrName ?? string.Empty).Trim();
        var plugins = _plugins.Plugins.ToList();
        if (Guid.TryParse(raw.Trim('{', '}'), out var g))
        {
            var p = plugins.FirstOrDefault(x => x.Id == g);
            return p is null ? null : (p.Id, p.Name);
        }

        var byName = plugins.FirstOrDefault(x => string.Equals(x.Name, Uri.UnescapeDataString(raw), StringComparison.OrdinalIgnoreCase));
        return byName is null ? null : (byName.Id, byName.Name);
    }

    /// <summary>For each installed plugin: can this token read its settings, and if not, exactly why.</summary>
    public List<PluginAccessInfo> PluginAccess(AgentToken t)
    {
        var self = Guid.Parse(Plugin.PluginGuid);
        var tick = AgentError.SettingsPage + " → Plugin settings tab → tick the plugin (or Allow all); it saves at once";
        return _plugins.Plugins
            .GroupBy(p => p.Id)
            .Select(grp => grp.OrderByDescending(p => p.Instance is not null).ThenByDescending(p => p.Version).First())
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p =>
            {
                var has = p.Instance is IHasPluginConfiguration;
                if (p.Id == self)
                {
                    return new PluginAccessInfo(p.Id, p.Name, has, false, "plugin_settings_this_plugin", "Agent Access's own settings can never be read by a token.", null);
                }

                if (!has)
                {
                    return p.Instance is null
                        ? new PluginAccessInfo(p.Id, p.Name, false, false, "plugin_not_loaded", "This plugin isn't loaded (disabled, failed to load, or waiting for a restart), so its settings can't be read.", "Dashboard → Plugins → " + p.Name)
                        : new PluginAccessInfo(p.Id, p.Name, false, false, "plugin_has_no_settings", "This plugin has no settings to read.", null);
                }

                if (!t.HasScope(Scopes.Config))
                {
                    return new PluginAccessInfo(p.Id, p.Name, true, false, "scope_missing", "This token doesn't have the Settings (config) scope.", AgentError.SettingsPage + " → Tokens → Edit → Settings scope");
                }

                return PluginSettingsReadable(p.Id)
                    ? new PluginAccessInfo(p.Id, p.Name, true, true, "readable", ChangePolicy.IsPersonalDataPlugin(p.Id) ? "Readable; addresses, user names and secrets are hidden." : "Readable; secrets are hidden.", null)
                    : new PluginAccessInfo(p.Id, p.Name, true, false, "plugin_settings_not_ticked", $"The administrator hasn't ticked {p.Name} as readable.", tick);
            })
            .ToList();
    }

    /// <summary>Only plugins the administrator ticked in Settings (never this one).</summary>
    public static bool PluginSettingsReadable(Guid id)
    {
        if (id == Guid.Parse(Plugin.PluginGuid))
        {
            return false;
        }

        return AllowedPluginIds().Contains(id);
    }

    /// <summary>The ids ticked in Settings, whatever separators or GUID format they were saved with.</summary>
    public static HashSet<Guid> AllowedPluginIds()
    {
        var raw = Plugin.Instance?.Configuration.ReadablePluginSettings ?? string.Empty;
        var set = new HashSet<Guid>();
        foreach (global::System.Text.RegularExpressions.Match m in global::System.Text.RegularExpressions.Regex.Matches(raw, @"\{?[0-9A-Fa-f]{8}-?[0-9A-Fa-f]{4}-?[0-9A-Fa-f]{4}-?[0-9A-Fa-f]{4}-?[0-9A-Fa-f]{12}\}?"))
        {
            if (Guid.TryParse(m.Value.Trim('{', '}'), out var g))
            {
                set.Add(g);
            }
        }

        return set;
    }

    public JsonNode? PluginConfig(AgentToken t, Guid id)
    {
        if (!PluginSettingsReadable(id))
        {
            throw new UnauthorizedAccessException();
        }

        var plugin = _plugins.Plugins.FirstOrDefault(p => p.Id == id);
        if (plugin?.Instance is not IHasPluginConfiguration hasConfig)
        {
            return null;
        }

        var cfg = hasConfig.Configuration;
        JsonNode? node;
        try
        {
            node = JsonSerializer.SerializeToNode(cfg, cfg.GetType(), SettingsJson);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException or ArgumentException)
        {
            // Some plugins keep settings that don't convert to JSON (cycles, unusual types).
            throw new PluginSettingsUnreadableException(ex.GetType().Name);
        }

        // Plugins that keep people's email addresses: first hide every field that names a person or an address
        // (described from the real value, so a mistyped address still shows as INVALID), then the usual rules.
        if (ChangePolicy.IsPersonalDataPlugin(id))
        {
            node = Redactor.HideContactFields(node);
        }

        return _redact.Settings(node, t);
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max] + "…";
}

/// <summary>A plugin's settings object couldn't be turned into JSON.</summary>
public sealed class PluginSettingsUnreadableException : Exception
{
    public PluginSettingsUnreadableException(string reason)
        : base(reason)
    {
    }
}
