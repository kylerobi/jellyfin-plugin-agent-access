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
using MediaBrowser.Common.Updates;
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
    private readonly IInstallationManager _installs;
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
        IInstallationManager installs,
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
        _installs = installs;
        _logger = logger;
    }

    /// <summary>The plugin repositories, as POST /Repositories expects them back (private hosts hidden unless the hosts scope).</summary>
    public JsonNode? Repositories(AgentToken t)
    {
        var node = JsonSerializer.SerializeToNode(_config.Configuration.PluginRepositories);
        return _redact.Settings(node, t, "repositories");
    }

    /// <summary>Plugins offered by the server's repositories, newest compatible versions first, with the install call for each.</summary>
    public async Task<object> Packages(AgentToken t, string? search, CancellationToken ct)
    {
        var server = _host.ApplicationVersion;
        var installed = _plugins.Plugins.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.Max(p => p.Version));
        var all = await _installs.GetAvailablePackages(ct).ConfigureAwait(false);
        return all
            .Where(p => string.IsNullOrWhiteSpace(search) || p.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p =>
            {
                var versions = p.Versions
                    .Where(v => !global::System.Version.TryParse(v.TargetAbi, out var abi) || abi <= server)
                    .OrderByDescending(v => global::System.Version.TryParse(v.Version, out var x) ? x : new global::System.Version(0, 0))
                    .ToList();
                installed.TryGetValue(p.Id, out var have);
                var newest = versions.FirstOrDefault();
                global::System.Version.TryParse(newest?.Version, out var newestV);
                var self = p.Id == Guid.Parse(Plugin.PluginGuid);
                return new
                {
                    p.Name,
                    Id = p.Id.ToString("D"),
                    p.Category,
                    Overview = _redact.Text(p.Overview, t),
                    InstalledVersion = have?.ToString(),
                    UpdateAvailable = have is not null && newestV is not null && newestV > have,
                    Versions = versions.Take(3).Select(v => new
                    {
                        v.Version,
                        v.TargetAbi,
                        v.RepositoryName,
                        Changelog = Clip(_redact.Text(v.Changelog, t), 400),
                    }),
                    Install = self || newest is null ? null
                        : $"POST /Packages/Installed/{Uri.EscapeDataString(p.Name)}?assemblyGuid={p.Id:N}&version={newest.Version}",
                    Note = self ? "Agent Access can't be installed or updated by a proposal; the administrator updates it from the Dashboard."
                        : newest is null ? "No version for this server's Jellyfin version." : null,
                };
            })
            .ToList();
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// True for calls that only install or update a catalog plugin, or change the plugin repository list. These can be
    /// allowed on their own (AllowPluginInstalls) without allowing script/CSS changes.
    /// </summary>
    public static bool IsPluginInstall(string method, string path)
    {
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var p = ChangePolicy.Normalise(ChangePolicy.Split(path).Path);
        return (p.StartsWith("/Packages/Installed/", StringComparison.OrdinalIgnoreCase) && p.IndexOf('/', "/Packages/Installed/".Length) < 0)
            || p.Equals("/Repositories", StringComparison.OrdinalIgnoreCase)
            || p.Equals("/System/Configuration", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the settings let this code-running call be proposed and approved.</summary>
    /// <param name="risk">What <see cref="CodeRisk"/> said about the call. "Allow plugin installs" covers only the
    /// install and repository risks, not, say, an ffmpeg path sent in the same /System/Configuration body.</param>
    public static bool CodeChangeAllowed(Configuration.PluginConfiguration c, string method, string path, string? risk) =>
        c.AllowCodeChanges || (c.AllowPluginInstalls && (risk == UpdateRisk || (IsPluginInstall(method, path) && (risk is null || IsInstallRisk(risk)))));

    public const string InstallRisk = "Installs plugins or changes where plugins are downloaded from. A plugin runs with full control of the server.";
    public const string RepositoryRisk = "Adds or changes a plugin repository. Plugins installed from it run with full control of the server.";

    /// <summary>Running Jellyfin's own "Update Plugins" task, by its call or as a job.</summary>
    public const string UpdateRisk = "Updates every plugin that has a newer version. Plugins run with full control of the server.";

    public static bool IsInstallRisk(string risk) => risk == InstallRisk || risk == RepositoryRisk;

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
                w.Description,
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
                Caution = TaskCaution(w.ScheduledTask.Key),
                Run = $"POST /ScheduledTasks/Running/{w.Id}  (as a proposal)",
                Stop = $"DELETE /ScheduledTasks/Running/{w.Id}  (as a proposal, while it runs)",
            })
            .ToList();

    /// <summary>For POST /Repositories: names the repositories a proposal adds and removes, or null when the path isn't that.</summary>
    public string? RepositoryChanges(string method, string path, string body)
    {
        var p = ChangePolicy.Normalise(ChangePolicy.Split(path).Path);
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) || !p.Equals("/Repositories", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var now = _config.Configuration.PluginRepositories.ToList();
        var sent = new List<(string Name, string Url)>();
        try
        {
            if (JsonNode.Parse(body) is JsonArray arr)
            {
                foreach (var o in arr.OfType<JsonObject>())
                {
                    string Get(string k) => o.FirstOrDefault(kv => kv.Key.Equals(k, StringComparison.OrdinalIgnoreCase)).Value?.ToString() ?? string.Empty;
                    sent.Add((Get("Name"), Get("Url")));
                }
            }
        }
        catch (JsonException)
        {
            return "The body isn't a list of repositories.";
        }

        var added = sent.Where(x => !Redactor.IsMarker(x.Url) && !now.Any(r => string.Equals(r.Url, x.Url, StringComparison.OrdinalIgnoreCase))).ToList();
        var kept = sent.Count - added.Count;
        var removed = now.Count - kept;
        var parts = new List<string>();
        if (added.Count > 0)
        {
            parts.Add("Adds plugin source " + string.Join(", ", added.Select(a => $"\"{Text.Clean(a.Name, 80)}\" ({DescribeSource(a.Url)})")) + ". Plugins installed from it run with full control of the server; only approve sources you trust.");
        }

        if (removed > 0)
        {
            parts.Add($"Removes {removed} of the {now.Count} current repositories (the body must list every repository to keep).");
        }

        return parts.Count == 0 ? "Keeps the same repositories." : string.Join(" ", parts);
    }

    /// <summary>A repository address for the approval card: cleaned, capped, and flagged when it isn't plain public https.</summary>
    private static string DescribeSource(string url)
    {
        var shown = Text.Clean(url, 300);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
        {
            return shown + "; NOT an http(s) address";
        }

        var notes = new List<string>();
        if (u.Scheme != Uri.UriSchemeHttps)
        {
            notes.Add("not https, so anyone on the way can swap the plugins");
        }

        if (global::System.Net.IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) && (global::System.Net.IPAddress.IsLoopback(ip) || IsPrivate(ip)))
        {
            notes.Add("a private or local address: the server would fetch it from inside your network");
        }
        else if (u.IsLoopback || u.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || !u.Host.Contains('.', StringComparison.Ordinal))
        {
            notes.Add("a local name: the server would fetch it from inside your network");
        }

        return notes.Count == 0 ? shown : shown + "; " + string.Join("; ", notes);
    }

    private static bool IsPrivate(global::System.Net.IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var b = ip.GetAddressBytes();
        return ip.AddressFamily == global::System.Net.Sockets.AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || b[0] == 0 || (b[0] == 100 && b[1] >= 64 && b[1] < 128)
            : ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
    }

    /// <summary>Why running a task deserves a second look, or null for routine ones.</summary>
    public static string? TaskCaution(string? key) => key switch
    {
        "RefreshLibrary" => "Scans every library. It can take a long time and load the server and disks.",
        "PluginUpdates" => "Installs updates for every plugin that has one. Plugins run with full control of the server; Jellyfin needs a restart afterwards.",
        "DeleteCacheFiles" or "CleanCollectionsAndPlaylists" or "CleanActivityLogTask" or "CleanupUserDataTask" or "DeleteTranscodeFiles" or "CleanDatabase" or "MediaSegmentExtractionTask" =>
            "Deletes files or records that Jellyfin considers no longer needed. This can't be undone.",
        "CleanLogFiles" => "Deletes old log files. This can't be undone.",
        "RefreshPeople" or "RefreshChapterImages" or "KeyframeExtraction" or "TrickplayImageGeneration" or "AudioNormalization" =>
            "Heavy: works through the whole library and can load the server for a long time.",
        _ => null,
    };

    /// <summary>Describes a run/stop call on a scheduled task for the approval card, or null when the path isn't one.</summary>
    public string? TaskCall(string method, string path)
    {
        var p = ChangePolicy.Normalise(ChangePolicy.Split(path).Path);
        var m = global::System.Text.RegularExpressions.Regex.Match(p, @"(?i)^/ScheduledTasks/Running/([0-9a-f\-]{32,36})$");
        if (!m.Success)
        {
            return null;
        }

        var w = _tasks.ScheduledTasks.FirstOrDefault(x => string.Equals(x.Id, m.Groups[1].Value.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase));
        if (w is null)
        {
            return "Scheduled task " + m.Groups[1].Value + " isn't on this server.";
        }

        var last = w.LastExecutionResult is { } r ? $" Last run {r.EndTimeUtc:u}: {r.Status}." : " It hasn't run yet.";
        var verb = string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase) ? "Stops the running scheduled task" : "Runs the scheduled task";
        var caution = TaskCaution(w.ScheduledTask.Key);
        return $"{verb} \"{w.Name}\" ({w.Category}): {w.Description}{last}" + (caution is null ? string.Empty : " Caution: " + caution);
    }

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
                f.LibraryOptions?.PreferredMetadataLanguage,
                f.LibraryOptions?.MetadataCountryCode,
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
                // The search runs on the line as the agent will see it (redacted): searching the raw text would let the
                // agent guess hidden values a letter at a time from the match counts.
                var shown = line;
                if (!string.IsNullOrEmpty(contains))
                {
                    if (!line.Contains(contains, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    shown = _redact.Text(line, t);
                    if (!shown.Contains(contains, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                matched++;
                if (lines.Count == tail)
                {
                    lines.Dequeue();
                }

                lines.Enqueue(shown);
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

    /// <summary>What <see cref="CodeRisk"/> says about a job that runs a scheduled task, or null.</summary>
    public string? JobRisk(LongJob job) => job.Kind == JobRunner.RunTask ? CodeRisk("POST", "/ScheduledTasks/Running/" + job.TargetId, string.Empty) : null;

    /// <summary>
    /// <see cref="ChangePolicy.Sensitive"/>, except when a user's policy only repeats the sign-in providers that are set now.
    /// Jellyfin requires both in every policy, so warning each time would teach people to ignore it.
    /// </summary>
    public string? SensitiveRisk(string method, string path, string body)
    {
        var said = ChangePolicy.Sensitive(method, path, body);
        var m = global::System.Text.RegularExpressions.Regex.Match(ChangePolicy.Normalise(ChangePolicy.Split(path).Path), @"(?i)^/Users/([0-9a-f\-]{32,36})/Policy$");
        if (said is null || !m.Success || !Guid.TryParse(m.Groups[1].Value, out var id) || _users.GetUserById(id) is not { } user)
        {
            return said;
        }

        var now = _users.GetUserDto(user, string.Empty).Policy;
        var node = ChangePolicy.Parse(body);
        bool Same(string key, string? current) => ChangePolicy.ValuesOf(node, key).All(v => v?.ToString() is { } s && (s == current || s.StartsWith("__REDACTED", StringComparison.Ordinal)));
        return Same("AuthenticationProviderId", now?.AuthenticationProviderId) && Same("PasswordResetProviderId", now?.PasswordResetProviderId) ? null : said;
    }

    /// <summary>
    /// Says why a call could run new code on the server or in people's browsers, or make someone an administrator.
    /// These are refused unless the administrator allowed them in Settings, and always carry a warning.
    /// </summary>
    public string? CodeRisk(string method, string path, string body)
    {
        var p = ChangePolicy.Normalise(ChangePolicy.Split(path).Path);
        if (p.StartsWith("/packages", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/repositories", StringComparison.OrdinalIgnoreCase))
        {
            return InstallRisk;
        }

        if (p.StartsWith("/system/configuration/branding", StringComparison.OrdinalIgnoreCase))
        {
            return "Changes the custom CSS or sign-in page text that every user's browser loads.";
        }

        if (CodeApiPath.IsMatch(p))
        {
            return "Calls a plugin that adds scripts, styles or pages to the web client. What it saves runs in every user's browser.";
        }

        // Running "Update plugins" installs whatever is newer in the plugin repositories, so it counts as a code change.
        var run = global::System.Text.RegularExpressions.Regex.Match(p, @"(?i)^/ScheduledTasks/Running/([0-9a-f\-]{32,36})$");
        if (run.Success && method == "POST"
            && _tasks.ScheduledTasks.FirstOrDefault(x => string.Equals(x.Id, run.Groups[1].Value.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))?.ScheduledTask.Key == "PluginUpdates")
        {
            return UpdateRisk;
        }

        var node = ChangePolicy.Parse(body);
        var m = PluginPath.Match(p);
        if (m.Success && Guid.TryParse(m.Groups[1].Value, out var id) && method != "DELETE")
        {
            var plugin = _plugins.Plugins.FirstOrDefault(x => x.Id == id);
            if (plugin is not null && CodePluginName.IsMatch(plugin.Name))
            {
                return $"Changes {plugin.Name}, which adds scripts, styles or pages to the web client. What it saves runs in every user's browser.";
            }

            // Any plugin's CSS, HTML or script settings (for example a sign-up page's custom CSS) end up in browsers too.
            if (plugin?.Instance is MediaBrowser.Common.Plugins.IHasPluginConfiguration hc && node is not null && ChangedMarkup(hc.Configuration, node) is { } field)
            {
                return $"Changes {plugin.Name}'s {field}, which is CSS, HTML or script that people's browsers load.";
            }
        }

        if (p.Equals("/system/configuration", StringComparison.OrdinalIgnoreCase) && node is JsonObject)
        {
            // Every key spelled PluginRepositories in any letter case: Jellyfin may read any of them.
            var now = _config.Configuration.PluginRepositories.Select(r => r.Url ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var urls = ChangePolicy.ValuesOf(node, "PluginRepositories").OfType<JsonArray>().SelectMany(a => a)
                .Select(r => ChangePolicy.ValuesOf(r, "Url").FirstOrDefault()?.ToString() ?? string.Empty);
            if (urls.Any(u => !now.Contains(u)))
            {
                return RepositoryRisk;
            }
        }

        // Settings that make Jellyfin run a program of the agent's choosing.
        if (p.Equals("/system/configuration/livetv", StringComparison.OrdinalIgnoreCase) || p.Equals("/system/configuration", StringComparison.OrdinalIgnoreCase))
        {
            var current = _config.GetConfiguration("livetv");
            var was = current?.GetType().GetProperty("RecordingPostProcessor")?.GetValue(current) as string ?? string.Empty;
            var wasArgs = current?.GetType().GetProperty("RecordingPostProcessorArguments")?.GetValue(current) as string ?? string.Empty;
            if (ChangePolicy.ValuesOf(node, "RecordingPostProcessor").Any(v => (v?.ToString() ?? string.Empty) != was)
                || ChangePolicy.ValuesOf(node, "RecordingPostProcessorArguments").Any(v => (v?.ToString() ?? string.Empty) != wasArgs))
            {
                return "Sets the program Jellyfin runs after every recording. It runs on the server with Jellyfin's rights.";
            }
        }

        if (p.Equals("/system/mediaencoder/path", StringComparison.OrdinalIgnoreCase)
            || (p.StartsWith("/system/configuration", StringComparison.OrdinalIgnoreCase)
                && (ChangePolicy.ValuesOf(node, "EncoderAppPath").Any(v => (v?.ToString() ?? string.Empty) != CurrentEncoding("EncoderAppPath"))
                    || ChangePolicy.ValuesOf(node, "EncoderAppPathDisplay").Any(v => (v?.ToString() ?? string.Empty) != CurrentEncoding("EncoderAppPathDisplay")))))
        {
            return "Changes which ffmpeg program Jellyfin runs. Jellyfin runs it for every transcode, with Jellyfin's rights.";
        }

        // Jellyfin puts these on ffmpeg's command line without quotes, so anything but a device name could add its own options.
        if (p.StartsWith("/system/configuration", StringComparison.OrdinalIgnoreCase)
            && ChangePolicy.ValuesOf(node, "VaapiDevice").Concat(ChangePolicy.ValuesOf(node, "QsvDevice")).Any(v => v is not null && !SettingsRunner.DeviceName().IsMatch(v.ToString())))
        {
            return "Adds options to the ffmpeg command Jellyfin runs for every transcode, through the graphics device setting.";
        }

        // Read from the parsed JSON (so escapes such as \u0049sAdministrator count), any letter case, anywhere, and any
        // value but false/null: the approving browser re-serialises the body, so Jellyfin sees it the same way.
        if (p.StartsWith("/users", StringComparison.OrdinalIgnoreCase) && ChangePolicy.ValuesOf(node, "IsAdministrator").Any(ChangePolicy.MaybeTrue))
        {
            return "Makes a user an administrator.";
        }

        return null;
    }

    /// <summary>
    /// Password Reset settings that decide where reset links go or who can see them on the way. Whoever controls one of
    /// them could reset someone's password.
    /// </summary>
    private static readonly HashSet<string> ResetLinkSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "PublicUrl", "SmtpHost", "SmtpPort", "SmtpUseTls", "SeerrUrl", "SeerrSync", "UseSeerrEmail", "ResetBody", "AdminResetToLog", "AllowAdmins", "UseEmailHub"
    };

    /// <summary>The same for Email Hub, whose mail server Password Reset can send through.</summary>
    private static readonly HashSet<string> EmailHubLinkSettings = new(StringComparer.OrdinalIgnoreCase) { "SmtpHost", "SmtpPort", "SmtpUseTls" };

    /// <summary>A warning when a proposal changes one of those settings, or null.</summary>
    public string? ResetLinkRisk(string method, string path, string body)
    {
        var m = PluginPath.Match(ChangePolicy.Normalise(ChangePolicy.Split(path).Path));
        if (!m.Success || method == "DELETE" || !Guid.TryParse(m.Groups[1].Value, out var id) || (id != ChangePolicy.PasswordResetId && id != ChangePolicy.EmailHubId)
            || ChangePolicy.Parse(body) is not JsonObject proposed)
        {
            return null;
        }

        var watched = id == ChangePolicy.EmailHubId ? EmailHubLinkSettings : ResetLinkSettings;
        var config = (_plugins.Plugins.FirstOrDefault(x => x.Id == id)?.Instance as MediaBrowser.Common.Plugins.IHasPluginConfiguration)?.Configuration;
        var current = config is null ? null : JsonSerializer.SerializeToNode(config, config.GetType(), SettingsJson) as JsonObject;
        var changed = proposed
            .Where(kv => watched.Contains(kv.Key) && !Redactor.IsMarker(kv.Value?.ToString()))
            .Where(kv => !string.Equals(kv.Value?.ToString() ?? string.Empty, current?.FirstOrDefault(x => x.Key.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)).Value?.ToString() ?? string.Empty, StringComparison.Ordinal))
            .Select(kv => watched.First(k => k.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)))
            .Distinct().ToList();
        return changed.Count == 0
            ? null
            : "Changes where password reset links go or who can see them (" + string.Join(", ", changed) + "). A wrong value here could let someone else reset passwords, so check each one.";
    }

    /// <summary>
    /// The same question as <see cref="CodeRisk"/> for one setting changed by name. It goes by the setting's name only, never
    /// by what it is now, so a refusal can't be used to find out the current value.
    /// </summary>
    public string? SettingRisk(string area, Guid? pluginId, string setting, bool isText)
    {
        var leaf = setting[(setting.LastIndexOf('.') + 1)..];
        if (pluginId is { } id)
        {
            var name = _plugins.Plugins.FirstOrDefault(x => x.Id == id)?.Name ?? string.Empty;
            return CodePluginName.IsMatch(name) ? $"Changes {name}, which adds scripts, styles or pages to the web client. What it saves runs in every user's browser."
                : isText && MarkupKey.IsMatch(leaf) ? $"Changes {name}'s {setting}, which can hold CSS, HTML or script that people's browsers load."
                : null;
        }

        return (area, leaf) switch
        {
            ("branding", _) when leaf != "SplashscreenEnabled" => "Changes the custom CSS or sign-in page text that every user's browser loads.",
            ("encoding", "EncoderAppPath" or "EncoderAppPathDisplay") => "Changes which ffmpeg program Jellyfin runs. Jellyfin runs it for every transcode, with Jellyfin's rights.",
            ("livetv", "RecordingPostProcessor" or "RecordingPostProcessorArguments") => "Sets the program Jellyfin runs after every recording. It runs on the server with Jellyfin's rights.",
            _ => null,
        };
    }

    /// <summary>
    /// Jellyfin's clean-up tasks delete every old file inside these two folders, subfolders included. Pointing one at a
    /// folder with media in it would delete the media, so a normal proposal that changes one gets a warning.
    /// </summary>
    public string? CleanedFolderRisk(string method, string path, string body)
    {
        var p = ChangePolicy.Normalise(ChangePolicy.Split(path).Path);
        if (method == "DELETE" || !p.StartsWith("/system/configuration", StringComparison.OrdinalIgnoreCase) || ChangePolicy.Parse(body) is not { } node)
        {
            return null;
        }

        bool Changes(string key, string? now) => ChangePolicy.ValuesOf(node, key).Any(v => (v?.ToString() ?? string.Empty) is var x && x.Length > 0 && x != (now ?? string.Empty) && !Redactor.IsMarker(x));
        return Changes("TranscodingTempPath", CurrentEncoding("TranscodingTempPath")) || Changes("CachePath", _config.Configuration.CachePath)
            ? "Moves a folder that Jellyfin cleans up by itself. Jellyfin deletes every old file inside it, subfolders included, so it must be an empty folder used for nothing else. Never approve a folder that holds media."
            : null;
    }

    private string CurrentEncoding(string setting)
    {
        var enc = _config.GetConfiguration("encoding");
        return enc?.GetType().GetProperty(setting)?.GetValue(enc) as string ?? string.Empty;
    }

    private static readonly System.Text.RegularExpressions.Regex MarkupKey = new(@"(?i)(css|html|script|javascript|js|style|stylesheet|template|footer|header)$");

    /// <summary>The first CSS/HTML/script setting the proposed body changes compared with the plugin's current settings, or null.</summary>
    private static string? ChangedMarkup(object currentConfig, JsonNode proposed)
    {
        JsonNode? current;
        try
        {
            current = JsonSerializer.SerializeToNode(currentConfig, currentConfig.GetType(), SettingsJson);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException or ArgumentException)
        {
            current = null;
        }

        return ChangedMarkupIn(current, proposed, null);
    }

    private static string? ChangedMarkupIn(JsonNode? current, JsonNode? proposed, string? key)
    {
        switch (proposed)
        {
            case JsonObject o:
                foreach (var kv in o)
                {
                    var cur = current is JsonObject co ? co.FirstOrDefault(x => x.Key.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)).Value : null;
                    if (ChangedMarkupIn(cur, kv.Value, kv.Key) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    var cur = current is JsonArray ca && i < ca.Count ? ca[i] : null;
                    if (ChangedMarkupIn(cur, a[i], key) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            case JsonValue v when key is not null && MarkupKey.IsMatch(key) && v.TryGetValue<string>(out var str):
                var was = current is JsonValue cv && cv.TryGetValue<string>(out var c) ? c : string.Empty;
                return string.Equals(str, was, StringComparison.Ordinal) || Redactor.IsMarker(str) ? null : key;
            default:
                return null;
        }
    }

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
