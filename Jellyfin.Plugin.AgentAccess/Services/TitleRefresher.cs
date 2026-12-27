using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AgentAccess.Data;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Refreshes the shows in one library whose titles are written in Japanese, Chinese or Korean characters. The agent names
/// only the library: the shows are found here, the administrator picks from them on the card, and the agent gets counts.
/// It runs on the server because it can take hours, which is longer than a browser tab can be relied on.
/// </summary>
public partial class TitleRefresher
{
    public const int MaxBatch = 20;

    public const int MaxPauseSeconds = 600;

    private static readonly Guid AniDbPlugin = Guid.Parse("a2b2a7ed-aa28-4521-a64a-63d86901f246");

    private readonly AccessStore _store;
    private readonly AuditLog _audit;
    private readonly ILibraryManager _library;
    private readonly IProviderManager _providers;
    private readonly IPluginManager _plugins;
    private readonly IFileSystem _files;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<TitleRefresher> _logger;
    private readonly object _lock = new();
    private Guid? _running;
    private CancellationTokenSource? _stop;

    public TitleRefresher(AccessStore store, AuditLog audit, ILibraryManager library, IProviderManager providers, IPluginManager plugins, IFileSystem files, IApplicationPaths paths, ILogger<TitleRefresher> logger)
    {
        _store = store;
        _audit = audit;
        _library = library;
        _providers = providers;
        _plugins = plugins;
        _files = files;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>A show as the administrator sees it on the card. Never sent to the agent.</summary>
    public sealed record Match(Guid Id, string Name, int Episodes, bool Locked);

    /// <summary>Finds a library by its name or id.</summary>
    public (Guid Id, string Name)? FindLibrary(string nameOrId)
    {
        var wanted = nameOrId.Trim();
        var asId = Guid.TryParse(wanted, out var g) ? g : (Guid?)null;
        var found = _library.GetVirtualFolders()
            .Where(f => Guid.TryParse(f.ItemId, out var id) && (id == asId || string.Equals(f.Name, wanted, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return found.Count == 1 ? (Guid.Parse(found[0].ItemId), found[0].Name) : null;
    }

    /// <summary>Shows whose own title, or a season's or episode's, has Japanese, Chinese or Korean characters.</summary>
    public List<Match> Matches(Guid libraryId)
    {
        var children = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Season, BaseItemKind.Episode },
            AncestorIds = new[] { libraryId },
            Recursive = true,
            IsVirtualItem = false,
        });
        var bySeries = children.GroupBy(SeriesIdOf).ToDictionary(x => x.Key, x => x.ToList());
        return _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Series },
            AncestorIds = new[] { libraryId },
            Recursive = true,
        })
            .Select(s => (Series: s, Children: bySeries.GetValueOrDefault(s.Id) ?? new List<BaseItem>()))
            .Where(x => HasEastAsian(x.Series.Name) || x.Children.Any(c => HasEastAsian(c.Name)))
            .Select(x => new Match(x.Series.Id, x.Series.Name, x.Children.OfType<Episode>().Count(), x.Series.IsLocked))
            .OrderBy(x => x.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>Starts an approved refresh. Returns why not, or null when it started.</summary>
    public string? Start(Guid proposalId, IReadOnlyCollection<Guid> chosen)
    {
        lock (_lock)
        {
            if (_running is not null)
            {
                return "Another title refresh is still running. Wait for it to finish, or stop it first.";
            }

            _running = proposalId;
            _stop = new CancellationTokenSource();
        }

        var stop = _stop.Token;
        _ = Task.Run(() => RunAndRelease(proposalId, chosen, stop), CancellationToken.None);
        return null;
    }

    public bool Stop(Guid proposalId)
    {
        lock (_lock)
        {
            if (_running != proposalId)
            {
                return false;
            }

            _stop!.Cancel();
            return true;
        }
    }

    private async Task RunAndRelease(Guid id, IReadOnlyCollection<Guid> chosen, CancellationToken stop)
    {
        var ok = false;
        string why;
        try
        {
            (ok, why) = await Run(id, chosen, stop).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A title refresh stopped");
            why = "Stopped: Jellyfin reported an error. The details are in the server log.";
        }

        lock (_lock)
        {
            _running = null;
            _stop?.Dispose();
            _stop = null;
        }

        var p = _store.Transition(id, ProposalStatus.Running, x =>
        {
            x.Status = ok ? ProposalStatus.Done : ProposalStatus.Failed;
            x.FinishedUtc = DateTime.UtcNow;
            x.Result = why + " " + Summary(x.Refresh!);
        });
        if (p is not null)
        {
            _audit.Add("title refresh", p.TokenId, ok ? "done" : "failed", p.Result!, ok ? "allowed" : "error", null);
        }
    }

    private async Task<(bool Ok, string Why)> Run(Guid id, IReadOnlyCollection<Guid> chosen, CancellationToken stop)
    {
        var job = _store.Proposal(id)!.Refresh!;
        // Only shows that still match: one that was fixed or removed since the card was shown is left alone.
        var all = Matches(job.LibraryId);
        var todo = all.Where(m => chosen.Contains(m.Id) && !m.Locked).ToList();
        Update(id, r =>
        {
            r.Matched = all.Count;
            r.Locked = all.Count(m => m.Locked);
            r.Chosen = todo.Count;
        });

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var left = job.StopAtUtc - DateTime.UtcNow;
        deadline.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        var longest = TimeSpan.Zero;
        for (var i = 0; i < todo.Count; i++)
        {
            if (i > 0 && i % job.BatchSize == 0)
            {
                await Pause(TimeSpan.FromSeconds(job.PauseSeconds), deadline.Token).ConfigureAwait(false);
            }

            if (stop.IsCancellationRequested)
            {
                return (false, "Stopped by the administrator.");
            }

            // The next show is only started if it is likely to finish in time.
            if (deadline.IsCancellationRequested || DateTime.UtcNow + longest >= job.StopAtUtc)
            {
                return (true, "Reached the stop time.");
            }

            if (NotAllowed(id) is { } reason)
            {
                return (false, reason);
            }

            if (AniDbBanned())
            {
                return (false, "Stopped: AniDB is refusing this server for now.");
            }

            var started = DateTime.UtcNow;
            var stopped = await RefreshOne(id, todo[i].Id, job, deadline.Token).ConfigureAwait(false);
            if (stopped is not null)
            {
                return (false, stopped);
            }

            var took = DateTime.UtcNow - started;
            longest = took > longest ? took : longest;
        }

        return (true, "Finished.");
    }

    /// <summary>Refreshes one show, puts back descriptions that came back empty, and counts. Returns why to stop, or null.</summary>
    private async Task<string?> RefreshOne(Guid proposalId, Guid seriesId, TitleRefresh job, CancellationToken ct)
    {
        if (_library.GetItemById(seriesId) is not Series series)
        {
            return null;
        }

        var before = Tree(series).Where(x => !string.IsNullOrWhiteSpace(x.Overview)).ToDictionary(x => x.Id, x => x.Overview);
        var log = LogPosition.Now(_paths.LogDirectoryPath);
        var cancelled = false;
        try
        {
            await _providers.RefreshFullItem(
                series,
                new MetadataRefreshOptions(new DirectoryService(_files))
                {
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    ImageRefreshMode = MetadataRefreshMode.Default,
                    // Without replacing, Jellyfin reads the old titles back from the NFO files.
                    ReplaceAllMetadata = true,
                    RemoveOldMetadata = true,
                    ReplaceAllImages = false,
                    ForceSave = true,
                    IsAutomated = false,
                },
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }

        // Even after a stop: a show must not be left with descriptions missing.
        var after = Tree(_library.GetItemById(seriesId) ?? series);
        var putBack = 0;
        foreach (var item in after.Where(x => string.IsNullOrWhiteSpace(x.Overview) && before.ContainsKey(x.Id)))
        {
            item.Overview = before[item.Id];
            await _library.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
            putBack++;
        }

        // The server's log is written in the background, a moment behind.
        await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
        var errors = log.SiteErrors();
        Update(proposalId, r =>
        {
            r.Refreshed += cancelled ? 0 : 1;
            r.SeriesStillEastAsian += HasEastAsian(after[0].Name) ? 1 : 0;
            r.EpisodesStillEastAsian += after.OfType<Episode>().Count(x => HasEastAsian(x.Name));
            r.EpisodesWithoutDescription += after.OfType<Episode>().Count(x => string.IsNullOrWhiteSpace(x.Overview));
            r.DescriptionsPutBack += putBack;
            foreach (var (site, n) in errors)
            {
                r.SiteErrors[site] = r.SiteErrors.GetValueOrDefault(site) + n;
            }
        });

        if (cancelled)
        {
            return null; // The loop says whether it was the administrator or the clock.
        }

        var serious = errors.Keys.Where(k => !job.IgnoreErrorsFrom.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        if (serious.Count > 0)
        {
            return $"Stopped: {string.Join(" and ", serious)} answered with an error.";
        }

        return putBack > 0 && putBack * 2 >= before.Count
            ? "Stopped: most descriptions of a show came back empty, so a metadata site is probably not working. They were put back."
            : null;
    }

    private List<BaseItem> Tree(BaseItem series)
    {
        var list = new List<BaseItem> { series };
        list.AddRange(_library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Season, BaseItemKind.Episode },
            AncestorIds = new[] { series.Id },
            Recursive = true,
            IsVirtualItem = false,
        }));
        return list;
    }

    private static Guid SeriesIdOf(BaseItem item) => item switch
    {
        Episode e => e.SeriesId,
        Season s => s.SeriesId,
        _ => Guid.Empty,
    };

    private void Update(Guid id, Action<TitleRefresh> change) => _store.Transition(id, ProposalStatus.Running, x => change(x.Refresh!));

    private static async Task Pause(TimeSpan time, CancellationToken ct)
    {
        try
        {
            await Task.Delay(time, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Pausing access or the token, or revoking the token, also ends its running refresh.</summary>
    private string? NotAllowed(Guid id)
    {
        var token = _store.Proposal(id) is { } p ? _store.Token(p.TokenId) : null;
        return Plugin.Instance!.Configuration.Paused || token is null || token.RevokedUtc is not null || token.PausedUtc is not null
            ? "Stopped: access was paused or the token was revoked."
            : null;
    }

    /// <summary>The AniDB plugin notes in its own settings until when AniDB refuses it.</summary>
    private bool AniDbBanned()
    {
        var config = (_plugins.GetPlugin(AniDbPlugin)?.Instance as IHasPluginConfiguration)?.Configuration;
        return config?.GetType().GetProperty("AniDbBannedUntilUtc")?.GetValue(config) is DateTime until && until > DateTime.UtcNow;
    }

    public static string Summary(TitleRefresh r)
    {
        var s = new StringBuilder();
        s.Append(CultureInfo.InvariantCulture, $"{r.Refreshed} of {r.Chosen} shows refreshed. Titles still in Japanese, Chinese or Korean characters: {r.SeriesStillEastAsian} shows, {r.EpisodesStillEastAsian} episodes. ");
        s.Append(CultureInfo.InvariantCulture, $"Episodes without a description: {r.EpisodesWithoutDescription}. Descriptions put back: {r.DescriptionsPutBack}. ");
        s.Append(CultureInfo.InvariantCulture, $"{r.Matched} shows matched, {r.Locked} of them locked and skipped.");
        if (r.SiteErrors.Count > 0)
        {
            s.Append(" Site errors: ").Append(string.Join(", ", r.SiteErrors.Select(kv => kv.Key + " " + kv.Value.ToString(CultureInfo.InvariantCulture)))).Append('.');
        }

        return s.ToString();
    }

    public static bool HasEastAsian(string? s) => !string.IsNullOrEmpty(s) && EastAsian().IsMatch(s);

    // Kana, Chinese characters and Korean letters, half width kana included. Punctuation such as ・ doesn't count.
    [GeneratedRegex(@"[\u3005-\u3007\u3041-\u3096\u30A1-\u30FA\u3100-\u312F\u3130-\u318F\u3400-\u4DBF\u4E00-\u9FFF\uAC00-\uD7AF\u1100-\u11FF\uF900-\uFAFF\uFF66-\uFF6F\uFF71-\uFF9D]|[\uD840-\uD88D][\uDC00-\uDFFF]")]
    private static partial Regex EastAsian();

    /// <summary>
    /// Jellyfin doesn't tell a refresh's caller that a metadata site failed; it only writes it to its log. This reads
    /// what was added to the log since a moment, and keeps the site's name only.
    /// </summary>
    private sealed partial class LogPosition
    {
        private readonly string _folder;
        private readonly Dictionary<string, long> _sizes;

        private LogPosition(string folder, Dictionary<string, long> sizes)
        {
            _folder = folder;
            _sizes = sizes;
        }

        public static LogPosition Now(string folder) => new(folder, Files(folder).ToDictionary(f => f.FullName, f => f.Length));

        public Dictionary<string, int> SiteErrors()
        {
            var found = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Files(_folder))
            {
                var from = _sizes.GetValueOrDefault(file.FullName);
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length <= from)
                {
                    continue;
                }

                stream.Seek(from, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                {
                    if (SiteError().Match(line) is { Success: true } m)
                    {
                        var site = m.Groups[1].Value;
                        found[site] = found.GetValueOrDefault(site) + 1;
                    }
                }
            }

            return found;
        }

        private static IEnumerable<FileInfo> Files(string folder) => new DirectoryInfo(folder).EnumerateFiles("log_*.log");

        [GeneratedRegex(@"MetadataService: Error in ""?([^/\\""]{1,60}?)""? for ")]
        private static partial Regex SiteError();
    }
}
