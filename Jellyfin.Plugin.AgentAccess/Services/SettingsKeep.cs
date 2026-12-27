using System.Text.Json;
using MediaBrowser.Common.Net;
using Jellyfin.Plugin.AgentAccess.Data;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// The Keep button. A wrong network setting can cut the administrator off, so pressing nothing has to be enough to get back
/// in: the old values return by themselves unless Keep is pressed, which only works while the Dashboard can be reached.
/// </summary>
public partial class SettingsRunner
{
    public const int KeepMinutes = 5;

    /// <summary>The proposal waiting for Keep, and until when (null while it waits for a restart).</summary>
    private (Guid Id, DateTime? Until)? _keep;

    /// <summary>The network settings file as it was before the change that is running.</summary>
    private string? _oldNetwork;

    /// <summary>After a network change that passed its checks. Null when the proposal doesn't change network settings.</summary>
    private Proposal? WaitForKeep(Guid id, List<CheckLine> checks, string? detail)
    {
        var p = _store.Proposal(id)!;
        var items = p.Settings!.Items.Where(x => x.Area == Network).ToList();
        if (items.Count == 0)
        {
            return null;
        }

        var undo = Read(UndoPath(id))!;
        var changed = undo.Entries.Where(x => x.Area == Network && !SettingsCatalog.Same(x.Old, x.New)).Select(x => x.Property).ToList();
        if (changed.Count == 0)
        {
            return null;
        }

        var restarts = changed.Any(NetworkSettings.NeedsRestart);
        DateTime? until = restarts ? null : DateTime.UtcNow.AddMinutes(KeepMinutes);
        if (restarts && _oldNetwork is { } old && Open(Network, null).Section?.File is { } file)
        {
            NetworkRescue.Prepare(_store.DataFolder, id, file, old);
        }

        _keep = (id, until);
        _audit.Add("settings change", p.TokenId, "waiting for Keep", p.Title, "info", null);
        return _store.Transition(id, ProposalStatus.Running, x =>
        {
            x.Settings!.Checks = checks;
            x.Settings.AdminDetail = detail;
            x.Settings.Keep = restarts ? SettingsChange.KeepAfterRestart : SettingsChange.KeepNow;
            x.Settings.KeepRestarts = restarts;
            x.Settings.KeepUntilUtc = until;
            x.Result = restarts
                ? $"Saved and checked. It takes effect after a restart, and is then undone after {KeepMinutes} minutes unless the administrator presses Keep."
                : $"Saved and checked. It is undone after {KeepMinutes} minutes unless the administrator presses Keep.";
        });
    }

    /// <summary>Called when Jellyfin has started while a change was waiting for Keep. The minutes count from now.</summary>
    private void KeepAfterStart(Proposal p)
    {
        var rescued = NetworkRescue.Current(_store.DataFolder) is { Restored: true } copy && copy.Proposal == p.Id;
        NetworkRescue.Clear(_store.DataFolder);
        if (rescued)
        {
            PutBackNetwork(p.Id, "Jellyfin didn't start properly with the new network settings.", null, true);
            return;
        }

        var until = DateTime.UtcNow.AddMinutes(KeepMinutes);
        _keep = (p.Id, until);
        _store.Transition(p.Id, ProposalStatus.Running, x =>
        {
            x.Settings!.Keep = SettingsChange.KeepNow;
            x.Settings.KeepUntilUtc = until;
            x.Result = $"In effect. It is undone after {KeepMinutes} minutes unless the administrator presses Keep.";
        });
    }

    /// <summary>The administrator could still reach the Dashboard, so the new values stay. Returns why not, or null.</summary>
    public async Task<string?> Keep(Guid id)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_keep?.Id != id || _keep?.Until is null)
            {
                return _keep?.Id == id ? "Restart Jellyfin first: the new values aren't in use yet." : "This change isn't waiting for Keep.";
            }

            _keep = null;
            var p = _store.Transition(id, ProposalStatus.Running, x =>
            {
                x.Status = ProposalStatus.Done;
                x.FinishedUtc = DateTime.UtcNow;
                x.Result = "Done. The settings have the new values, the server passed its checks and the administrator kept them.";
                x.Settings!.Keep = null;
                x.Settings.KeepUntilUtc = null;
                x.Settings.UndoUntilUtc = DateTime.UtcNow.AddDays(UndoDays);
            });
            _audit.Add("settings change", p?.TokenId, "done", "Kept", "allowed", null);
            return null;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>The administrator pressed Undo instead of Keep.</summary>
    public async Task<string?> DontKeep(Guid id, string by)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_keep?.Id != id)
            {
                return "This change isn't waiting for Keep.";
            }

            return PutBackNetwork(id, "Undone by the administrator.", by) ? null : "Some settings could not be put back. See History.";
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Runs while Jellyfin stops. It opens its ports before any plugin loads, so a port that was taken since the approval would
    /// keep it from starting, and nothing here could help then.
    /// </summary>
    public async Task CheckBeforeRestart()
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_keep is not { Until: null } keep || Read(UndoPath(keep.Id)) is not { } undo || Open(Network, null).Section is not { } section)
            {
                return;
            }

            var before = ToJson(section);
            foreach (var x in undo.Entries.Where(x => x.Area == Network))
            {
                before[x.Property] = x.Old?.DeepClone();
            }

            var problems = NetworkSettings.Problems(before.Deserialize<NetworkConfiguration>(SettingsCatalog.Json)!, (NetworkConfiguration)section.Load()).ToList();
            if (problems.Count > 0)
            {
                PutBackNetwork(keep.Id, "Jellyfin couldn't have started with the new network settings any more.", null);
                _store.Annotate(keep.Id, x => x.Settings!.AdminDetail = string.Join("\n", problems));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The new network settings could not be checked before the restart");
        }
        finally
        {
            _one.Release();
        }
    }

    public async Task UndoIfNotKept()
    {
        if (_keep is not { Until: { } until } || until > DateTime.UtcNow)
        {
            return;
        }

        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_keep is { Until: { } still } keep && still <= DateTime.UtcNow)
            {
                PutBackNetwork(keep.Id, $"Nobody pressed Keep within {KeepMinutes} minutes.", null);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Undoing a network change failed");
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Jellyfin's own system manager. The Restart When Idle plugin puts itself in its place so that restarts wait for streams to
    /// end, a paused video included, and keeps the original under this key.
    /// </summary>
    private ISystemManager Unheld() => _services.GetKeyedService<ISystemManager>("RestartWhenIdle.Original") ?? _system;

    /// <summary>Puts back everything the proposal changed, and restarts Jellyfin when the new values were already in use.</summary>
    private bool PutBackNetwork(Guid id, string why, string? by, bool rescued = false)
    {
        _keep = null;
        NetworkRescue.Clear(_store.DataFolder);
        var p = _store.Proposal(id)!;
        var details = new List<string>();
        var differed = false;
        var back = Read(UndoPath(id)) is not null;
        foreach (var group in (Read(UndoPath(id))?.Entries ?? new List<UndoEntry>()).GroupBy(x => (x.Area, x.Id)))
        {
            try
            {
                var (section, error) = Open(group.Key.Area, group.Key.Id?.ToString("N"));
                if (section is null)
                {
                    throw new InvalidOperationException(error);
                }

                var now = ToJson(section);
                differed |= group.Any(x => !SettingsCatalog.Same(now[x.Property], x.Old));
                foreach (var x in group)
                {
                    now[x.Property] = x.Old?.DeepClone();
                }

                Save(section, now);
                now = ToJson(section);
                if (group.FirstOrDefault(x => !SettingsCatalog.Same(now[x.Property], x.Old)) is { } left)
                {
                    throw new InvalidOperationException(left.Property + " kept its new value.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A network change could not be put back");
                back = false;
                details.Add($"{group.Key.Area}: {ex.GetBaseException().Message}");
            }
        }

        var restart = p.Settings!.KeepRestarts && (rescued || p.Settings.Keep == SettingsChange.KeepNow) && differed && back;
        RemoveUndo(UndoPath(id), back);
        var result = $"Not kept. {why} {After(back)}{(restart ? " Jellyfin restarts to use the old values." : string.Empty)}";
        _store.Transition(id, ProposalStatus.Running, x =>
        {
            x.Status = ProposalStatus.Failed;
            x.FinishedUtc = DateTime.UtcNow;
            x.Result = result;
            x.Settings!.Keep = null;
            x.Settings.KeepUntilUtc = null;
            x.Settings.UndoneUtc = back ? DateTime.UtcNow : null;
            x.Settings.UndoneBy = back ? by ?? "Agent Access" : null;
            x.Settings.AdminDetail = Joined(details) ?? x.Settings.AdminDetail;
        });
        _audit.Add("settings change", p.TokenId, "not kept", result, "error", null);
        if (restart)
        {
            _logger.LogWarning("Restarting Jellyfin to use the old network settings again");
            // The administrator may be locked out, so nothing may hold this one up. Pressing Undo shows that they aren't.
            (by is null ? Unheld() : _system).Restart();
        }

        return back;
    }
}
