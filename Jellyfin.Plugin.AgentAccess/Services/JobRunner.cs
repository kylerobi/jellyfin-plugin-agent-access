using Jellyfin.Plugin.AgentAccess.Data;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Long work the agent can name but not follow in detail: scanning a library, filling in missing metadata, or running a
/// scheduled task. It has a progress bar, a Stop button and a stop time, and the agent gets counts only.
/// </summary>
public class JobRunner
{
    public const string Scan = "scanLibrary";
    public const string FillIn = "fillInLibrary";
    public const string RunTask = "runTask";
    public const int DefaultHours = 6;
    public const int MostHours = 48;

    private readonly AccessStore _store;
    private readonly AuditLog _audit;
    private readonly ILibraryManager _library;
    private readonly IProviderManager _providers;
    private readonly ITaskManager _tasks;
    private readonly IFileSystem _files;
    private readonly IApplicationPaths _paths;
    private readonly ServerHealth _health;
    private readonly ILogger<JobRunner> _logger;
    private readonly object _lock = new();
    private Guid? _running;
    private CancellationTokenSource? _stop;

    public JobRunner(AccessStore store, AuditLog audit, ILibraryManager library, IProviderManager providers, ITaskManager tasks, IFileSystem files, IApplicationPaths paths, ServerHealth health, ILogger<JobRunner> logger)
    {
        _store = store;
        _audit = audit;
        _library = library;
        _providers = providers;
        _tasks = tasks;
        _files = files;
        _paths = paths;
        _health = health;
        _logger = logger;
    }

    /// <summary>Checks what the agent asked for and fills in the target. Returns what is wrong, or null.</summary>
    public string? Prepare(LongJob job, string blockedPaths)
    {
        var target = job.Target;
        string path;
        if (job.Kind == RunTask)
        {
            if (FindTask(target) is not { } worker)
            {
                return "No scheduled task has that name.";
            }

            job.Target = worker.Name;
            job.TargetId = worker.Id;
            job.Caution = ServerReader.TaskCaution(worker.ScheduledTask.Key);
            path = "/ScheduledTasks/Running/" + worker.Id;
        }
        else if (job.Kind is Scan or FillIn)
        {
            var found = _library.GetVirtualFolders().Where(f => Guid.TryParse(f.ItemId, out var id) && (string.Equals(f.Name, target, StringComparison.OrdinalIgnoreCase) || (Guid.TryParse(target, out var asked) && asked == id))).ToList();
            if (found.Count != 1)
            {
                return "No library has that name.";
            }

            job.Target = found[0].Name;
            job.TargetId = found[0].ItemId;
            job.Caution = job.Kind == Scan ? "Items whose files are gone disappear from the library." : null;
            path = $"/Items/{job.TargetId}/Refresh";
        }
        else
        {
            return $"job must be {Scan}, {FillIn} or {RunTask}.";
        }

        return ChangePolicy.Refuse("POST", path, string.Empty, blockedPaths);
    }

    /// <summary>Starts an approved job. Returns why not, or null when it started.</summary>
    public string? Start(Guid id, Uri address)
    {
        lock (_lock)
        {
            if (_running is not null)
            {
                return "Another job is still running. Wait for it to finish, or stop it first.";
            }

            _running = id;
            _stop = new CancellationTokenSource();
        }

        var stop = _stop.Token;
        _ = Task.Run(() => RunAndRelease(id, address, stop), CancellationToken.None);
        return null;
    }

    public bool Stop(Guid id)
    {
        lock (_lock)
        {
            if (_running != id)
            {
                return false;
            }

            _stop!.Cancel();
            return true;
        }
    }

    private async Task RunAndRelease(Guid id, Uri address, CancellationToken stop)
    {
        var ok = false;
        string why;
        string? detail = null;
        var checks = new List<CheckLine>();
        try
        {
            var before = await _health.Take(address, CancellationToken.None).ConfigureAwait(false);
            var log = LogPosition.Now(_paths.LogDirectoryPath);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var job = _store.Proposal(id)!.Job!;
            var left = job.StopAtUtc - DateTime.UtcNow;
            limit.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            using var watch = Watch(id, limit);
            (ok, why, detail) = job.Kind == RunTask ? await DoTask(id, job, limit.Token).ConfigureAwait(false) : await DoLibrary(id, job, log, limit.Token).ConfigureAwait(false);
            if (limit.IsCancellationRequested && !ok)
            {
                why = NotAllowed(id) ?? (stop.IsCancellationRequested ? "Stopped by the administrator." : "Reached the stop time.");
            }

            checks = ServerHealth.Compare(before, await _health.Take(address, CancellationToken.None).ConfigureAwait(false));
            if (checks.Any(x => x.Passed == false))
            {
                ok = false;
                why += " A check of the server failed afterwards.";
            }

            var errors = log.Errors();
            if (errors.Count > 0)
            {
                detail = $"{detail}\n{errors.Count} new error line(s) in Jellyfin's log meanwhile, which may have nothing to do with this:\n{string.Join("\n", errors.Take(10).Select(x => x.Length > 300 ? x[..300] + "…" : x))}".Trim();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A job stopped");
            why = "Stopped: Jellyfin reported an error.";
            detail = ex.GetBaseException().Message;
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
            x.Job!.Checks = checks;
            x.Job.Percent = ok ? 100 : x.Job.Percent;
            x.AdminDetail = detail;
            x.Result = why + Counts(x.Job);
        });
        _audit.Add("job", p?.TokenId, ok ? "done" : "failed", p?.Result ?? why, ok ? "allowed" : "error", null);
    }

    private async Task<(bool Ok, string Why, string? Detail)> DoTask(Guid id, LongJob job, CancellationToken ct)
    {
        if (FindTask(job.TargetId) is not { } worker)
        {
            return (false, "Nothing was run: the task isn't there any more.", null);
        }

        if (worker.State != TaskState.Idle)
        {
            return (false, "Nothing was run: the task is already running.", null);
        }

        var began = DateTime.UtcNow;
        var run = _tasks.Execute(worker, new TaskOptions());
        using var cancel = ct.Register(() => _tasks.Cancel(worker));
        while (!run.IsCompleted)
        {
            await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None)).ConfigureAwait(false);
            Update(id, x => x.Percent = Math.Round(worker.CurrentProgress ?? x.Percent, 0));
        }

        await run.ConfigureAwait(false);
        var last = worker.LastExecutionResult;
        return last is null || last.EndTimeUtc < began ? (false, "The task ended without a result.", null)
            : last.Status == TaskCompletionStatus.Completed ? (true, "Finished.", null)
            : (false, $"The task ended as {last.Status.ToString().ToLowerInvariant()}.", last.ErrorMessage);
    }

    private async Task<(bool Ok, string Why, string? Detail)> DoLibrary(Guid id, LongJob job, LogPosition log, CancellationToken ct)
    {
        if (_library.GetItemById(Guid.Parse(job.TargetId)) is not CollectionFolder folder)
        {
            return (false, "Nothing was run: the library isn't there any more.", null);
        }

        try
        {
            if (job.Kind == Scan)
            {
                // A library is only a list of folders to Jellyfin: validating the library itself does nothing.
                var folders = folder.GetPhysicalFolders().ToList();
                var gone = folder.PhysicalLocations.Count(x => !Directory.Exists(x));
                var before = Count(folder);
                for (var i = 0; i < folders.Count; i++)
                {
                    var done = i;
                    var percent = new Percent(x => Update(id, y => y.Percent = Math.Max(y.Percent, Math.Round(((done * 100) + x) / folders.Count, 0))));
                    await folders[i].ValidateChildren(percent, new MetadataRefreshOptions(new DirectoryService(_files)), recursive: true, allowRemoveRoot: false, ct).ConfigureAwait(false);
                }

                Update(id, x => x.SiteErrors = log.SiteErrors());
                var more = Count(folder) - before;
                var change = more == 0 ? "The number of items is the same as before." : $"{Math.Abs(more)} {(more > 0 ? "more" : "fewer")} item{(Math.Abs(more) == 1 ? string.Empty : "s")} than before.";
                return gone > 0 ? (false, $"{gone} of the library's folders can't be reached, so {(gone == 1 ? "it was" : "they were")} skipped. {change}", null) : (true, "Finished. " + change, null);
            }

            var items = folder.Children.ToList();
            Update(id, x => x.Total = items.Count);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                await _providers.RefreshFullItem(
                    item,
                    new MetadataRefreshOptions(new DirectoryService(_files)) { MetadataRefreshMode = MetadataRefreshMode.FullRefresh, ImageRefreshMode = MetadataRefreshMode.FullRefresh, ReplaceAllMetadata = false, ReplaceAllImages = false, IsAutomated = false },
                    ct).ConfigureAwait(false);
                var errors = log.SiteErrors();
                Update(id, x =>
                {
                    x.Done++;
                    x.Percent = Math.Round(100.0 * x.Done / items.Count, 0);
                    x.SiteErrors = errors;
                });
                // One title a site doesn't know is normal. The same site failing again and again isn't.
                var failing = errors.Where(x => x.Value >= 5 && !job.IgnoreErrorsFrom.Contains(x.Key, StringComparer.OrdinalIgnoreCase)).Select(x => x.Key).ToList();
                if (failing.Count > 0)
                {
                    return (false, $"Stopped: {string.Join(", ", failing)} kept answering with errors.", null);
                }
            }

            return (true, "Finished.", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, "Stopped.", null);
        }
    }

    private int Count(CollectionFolder library) => _library.GetCount(new InternalItemsQuery { AncestorIds = new[] { library.Id }, IsFolder = false, IsVirtualItem = false, Recursive = true });

    /// <summary>Pausing access or the token, or revoking the token, also ends its job.</summary>
    private Timer Watch(Guid id, CancellationTokenSource limit) => new(
        _ =>
        {
            if (NotAllowed(id) is not null)
            {
                try
                {
                    limit.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        },
        null,
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(3));

    private string? NotAllowed(Guid id)
    {
        var token = _store.Proposal(id) is { } p ? _store.Token(p.TokenId) : null;
        return Plugin.Instance!.Configuration.Paused || token is null || token.RevokedUtc is not null || token.PausedUtc is not null
            ? "Stopped: access was paused or the token was revoked."
            : null;
    }

    private IScheduledTaskWorker? FindTask(string nameOrId)
    {
        var found = _tasks.ScheduledTasks.Where(w => w.Id.Equals(nameOrId, StringComparison.OrdinalIgnoreCase) || w.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase) || w.ScheduledTask.Key.Equals(nameOrId, StringComparison.OrdinalIgnoreCase)).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    private void Update(Guid id, Action<LongJob> change)
    {
        // Saved only when a number changed: every save writes the whole file.
        var job = _store.Proposal(id)?.Job;
        if (job is null)
        {
            return;
        }

        var before = (job.Percent, job.Done, job.Total, job.SiteErrors.Values.Sum());
        change(job);
        if (before != (job.Percent, job.Done, job.Total, job.SiteErrors.Values.Sum()))
        {
            _store.Transition(id, ProposalStatus.Running, x => x.Job = job);
        }
    }

    public static string Counts(LongJob job) =>
        (job.Total > 0 ? $" {job.Done} of {job.Total} items." : string.Empty)
        + (job.SiteErrors.Count > 0 ? " Site errors: " + string.Join(", ", job.SiteErrors.Select(x => $"{x.Key} {x.Value}")) + "." : string.Empty);

    /// <summary>Reports in order, unlike Progress, which can deliver an old number after a newer one.</summary>
    private sealed class Percent : IProgress<double>
    {
        private readonly Action<double> _report;
        private readonly object _lock = new();

        public Percent(Action<double> report) => _report = report;

        public void Report(double value)
        {
            lock (_lock)
            {
                _report(value);
            }
        }
    }
}
