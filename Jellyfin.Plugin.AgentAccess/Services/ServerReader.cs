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
                SettingsReadable = p.Instance is IHasPluginConfiguration && PluginSettingsReadable(p.Id),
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
                DeviceName = _redact.Text(s.DeviceName, t),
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

    /// <summary>Only plugins the administrator ticked in Settings (never this one).</summary>
    public static bool PluginSettingsReadable(Guid id)
    {
        if (id == Guid.Parse(Plugin.PluginGuid))
        {
            return false;
        }

        var allowed = (Plugin.Instance?.Configuration.ReadablePluginSettings ?? string.Empty)
            .Split(new[] { '\n', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return allowed.Any(a => Guid.TryParse(a, out var g) && g == id);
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
        var node = JsonSerializer.SerializeToNode(cfg, cfg.GetType(), SettingsJson);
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
