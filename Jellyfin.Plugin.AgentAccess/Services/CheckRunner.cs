using System.Globalization;
using System.Text;
using Jellyfin.Plugin.AgentAccess.Data;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.System;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Ready-made checks. They only read, and the agent gets an outcome and counts. What was found, by name, is kept for the
/// administrator, who can share it.
/// </summary>
public class CheckRunner
{
    public const string All = "all";

    private const long LowSpace = 5L * 1024 * 1024 * 1024;

    /// <summary>One failed lookup or stopped video is normal. This many in a day isn't.</summary>
    private const int Several = 3;

    /// <summary>An answer is reused for this long, so asking again and again costs the server nothing.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);

    private readonly IServerApplicationHost _host;
    private readonly IServerConfigurationManager _config;
    private readonly ILibraryManager _library;
    private readonly IPluginManager _plugins;
    private readonly ITaskManager _tasks;
    private readonly ISystemManager _system;
    private readonly ServerHealth _health;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Dictionary<string, (DateTime Utc, Outcome Outcome)> _last = new(StringComparer.Ordinal);

    public CheckRunner(IServerApplicationHost host, IServerConfigurationManager config, ILibraryManager library, IPluginManager plugins, ITaskManager tasks, ISystemManager system, ServerHealth health)
    {
        _host = host;
        _config = config;
        _library = library;
        _plugins = plugins;
        _tasks = tasks;
        _system = system;
        _health = health;
    }

    /// <summary>What a check found. The detail is for the administrator only.</summary>
    public sealed record Outcome(string Name, bool Ok, string Summary, string? Detail);

    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["server"] = "Jellyfin and its web client answer, no restart is pending, and library folders can be reached.",
        ["plugins"] = "Installed plugins loaded without a problem.",
        ["metadata"] = "Metadata sites that answered with errors in the last 24 hours.",
        ["playback"] = "A test video can be encoded with the saved settings, and videos that failed in the last 24 hours.",
        ["tasks"] = "Scheduled tasks whose last run failed.",
        ["disk"] = "Disks with less than 5 GB free.",
    };

    public async Task<List<Outcome>> Run(string name, Uri address)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            var result = new List<Outcome>();
            foreach (var key in name.Equals(All, StringComparison.OrdinalIgnoreCase) ? Names.Keys : new[] { Names.Keys.First(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) })
            {
                if (!_last.TryGetValue(key, out var last) || DateTime.UtcNow - last.Utc > Fresh)
                {
                    last = (DateTime.UtcNow, await One(key, address).ConfigureAwait(false));
                    _last[key] = last;
                }

                result.Add(last.Outcome);
            }

            return result;
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<Outcome> One(string name, Uri address)
    {
        try
        {
            return name switch
            {
                "server" => await Server(address).ConfigureAwait(false),
                "plugins" => Plugins(),
                "metadata" => Metadata(),
                "playback" => await Playback().ConfigureAwait(false),
                "tasks" => Tasks(),
                _ => Disk(),
            };
        }
        catch (Exception ex)
        {
            return new Outcome(name, false, "This check couldn't be run.", ex.Message);
        }
    }

    private async Task<Outcome> Server(Uri address)
    {
        var look = await _health.Take(address).ConfigureAwait(false);
        var folders = _library.GetVirtualFolders().SelectMany(f => (f.Locations ?? Array.Empty<string>()).Select(x => (f.Name, Path: x))).ToList();
        var gone = folders.Where(x => !Directory.Exists(x.Path)).ToList();
        var bad = look.Works.Where(x => !x.Value).Select(x => "FAILED: " + x.Key).ToList();
        var parts = new List<string>(bad);
        if (gone.Count > 0)
        {
            parts.Add($"{gone.Count} of {folders.Count} library folders can't be reached");
        }

        if (_host.HasPendingRestart)
        {
            parts.Add("a restart is pending");
        }

        return new Outcome("server", parts.Count == 0, parts.Count == 0 ? "Everything works." : string.Join("; ", parts) + ".", gone.Count == 0 ? null : "Can't be reached:\n" + string.Join("\n", gone.Select(x => $"{x.Name}: {x.Path}")));
    }

    private Outcome Plugins()
    {
        var all = _plugins.Plugins.ToList();
        var bad = all.Where(p => p.Manifest.Status is PluginStatus.Malfunctioned or PluginStatus.NotSupported).ToList();
        var waiting = all.Count(p => p.Manifest.Status == PluginStatus.Restart);
        var summary = (bad.Count == 0 ? "No plugin has a problem." : $"{Count(bad.Count, "plugin")} need{(bad.Count == 1 ? "s" : string.Empty)} attention.") + (waiting > 0 ? $" {waiting} wait for a restart." : string.Empty);
        return new Outcome("plugins", bad.Count == 0, summary, bad.Count == 0 ? null : string.Join("\n", bad.Select(p => $"{p.Name}: {(p.Manifest.Status == PluginStatus.NotSupported ? "doesn't support this version of Jellyfin" : "stopped with an error when Jellyfin started")}")));
    }

    private Outcome Metadata()
    {
        var sites = LogPosition.SiteErrorsLastDay(_config.CommonApplicationPaths.LogDirectoryPath);
        var bad = sites.Where(x => x.Value >= Several).OrderByDescending(x => x.Value).ToList();
        return new Outcome("metadata", bad.Count == 0, bad.Count == 0 ? "No metadata site kept failing in the last 24 hours." : $"{Count(bad.Count, "metadata site")} kept failing in the last 24 hours ({bad.Sum(x => x.Value)} errors).", sites.Count == 0 ? null : "Errors in the last 24 hours:\n" + string.Join("\n", sites.Select(x => $"{x.Key}: {x.Value}")));
    }

    private async Task<Outcome> Playback()
    {
        var options = (EncodingOptions)_config.GetConfiguration("encoding");
        var works = await _health.CanEncode(options).ConfigureAwait(false);
        var failed = LogPosition.CountLastDay(_config.CommonApplicationPaths.LogDirectoryPath, "FFmpeg exited with code ");
        var parts = new List<string>();
        if (!works)
        {
            parts.Add("a test video could not be encoded with the saved settings");
        }

        if (failed >= Several)
        {
            parts.Add($"{failed} videos failed to play in the last 24 hours");
        }

        return new Outcome("playback", parts.Count == 0, parts.Count == 0 ? "A test video was encoded with the saved settings." : string.Join("; ", parts) + ".", works ? null : $"Hardware acceleration is set to {options.HardwareAccelerationType}. The reason ffmpeg gave is in Jellyfin's log (search for \"test video\").");
    }

    private Outcome Tasks()
    {
        var bad = _tasks.ScheduledTasks.Where(w => w.LastExecutionResult?.Status == TaskCompletionStatus.Failed).ToList();
        return new Outcome("tasks", bad.Count == 0, bad.Count == 0 ? "No scheduled task failed the last time it ran." : $"{Count(bad.Count, "scheduled task")} failed the last time {(bad.Count == 1 ? "it" : "they")} ran.", bad.Count == 0 ? null : string.Join("\n", bad.Select(w => $"{w.Name} ({w.LastExecutionResult.EndTimeUtc.ToString("u", CultureInfo.InvariantCulture)}): {w.LastExecutionResult.ErrorMessage}")));
    }

    private Outcome Disk()
    {
        var s = _system.GetSystemStorageInfo();
        var folders = new List<FolderStorageInfo> { s.ProgramDataFolder, s.CacheFolder, s.LogFolder, s.InternalMetadataFolder, s.TranscodingTempFolder };
        folders.AddRange(s.Libraries.SelectMany(x => x.Folders));
        // -1 means that the folder couldn't be read. Folders on one disk count once.
        var disks = folders.Where(x => x.FreeSpace >= 0).GroupBy(x => x.DeviceId ?? x.ResolvedPath).Select(g => g.First()).ToList();
        var low = disks.Where(x => x.FreeSpace < LowSpace).ToList();
        return new Outcome("disk", low.Count == 0, low.Count == 0 ? "Every disk has at least 5 GB free." : $"{low.Count} of {Count(disks.Count, "disk")} ha{(low.Count == 1 ? "s" : "ve")} less than 5 GB free.", string.Join("\n", disks.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Path}: {x.FreeSpace / 1073741824.0:0.0} GB free"))));
    }

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? string.Empty : "s")}";
}
