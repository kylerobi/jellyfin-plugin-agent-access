using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AgentAccess.Data;

/// <summary>
/// Tokens and proposals, kept in access.json in the plugin's data folder. Small and rarely written, so a lock and a
/// whole-file rewrite is enough. Token secrets are never stored, only their SHA-256.
/// </summary>
public class AccessStore
{
    public const string SecretPrefix = "jfaa_";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string _path;
    private readonly ILogger<AccessStore> _logger;
    private State _state;

    public AccessStore(IApplicationPaths paths, ILogger<AccessStore> logger)
    {
        _logger = logger;
        DataFolder = Path.Combine(paths.PluginConfigurationsPath, "AgentAccess");
        Directory.CreateDirectory(DataFolder);
        _path = Path.Combine(DataFolder, "access.json");
        _state = Load();
        // A title refresh runs inside Jellyfin, so one that was still running ended with the last shutdown.
        foreach (var p in _state.Proposals.Where(p => p.Refresh is not null && p.Status == ProposalStatus.Running))
        {
            p.Status = ProposalStatus.Failed;
            p.FinishedUtc = DateTime.UtcNow;
            p.Result = "Stopped: Jellyfin was restarted. " + Services.TitleRefresher.Summary(p.Refresh!);
        }

        foreach (var p in _state.Proposals.Where(p => p.Job is not null && p.Status == ProposalStatus.Running))
        {
            p.Status = ProposalStatus.Failed;
            p.FinishedUtc = DateTime.UtcNow;
            p.Result = "Stopped: Jellyfin was restarted." + Services.JobRunner.Counts(p.Job!);
        }
    }

    public string DataFolder { get; }

    // ---------------- Tokens ----------------

    public List<AgentToken> Tokens()
    {
        lock (_lock)
        {
            return _state.Tokens.Select(Clone).OrderByDescending(t => t.CreatedUtc).ToList();
        }
    }

    public AgentToken? Token(Guid id)
    {
        lock (_lock)
        {
            var t = _state.Tokens.FirstOrDefault(x => x.Id == id);
            return t is null ? null : Clone(t);
        }
    }

    /// <summary>Adds a token and returns its secret. The secret is shown once and can't be recovered.</summary>
    public string AddToken(AgentToken token)
    {
        var secret = NewSecret();
        token.Hash = HashOf(secret);
        token.Hint = secret[..(SecretPrefix.Length + 4)];
        lock (_lock)
        {
            _state.Tokens.Add(Clone(token));
            Save();
        }

        return secret;
    }

    /// <summary>Changes a token under the lock and saves. Returns null when there's no such token.</summary>
    public AgentToken? UpdateToken(Guid id, Action<AgentToken> change)
    {
        lock (_lock)
        {
            var t = _state.Tokens.FirstOrDefault(x => x.Id == id);
            if (t is null)
            {
                return null;
            }

            change(t);
            Save();
            return Clone(t);
        }
    }

    /// <summary>Gives a token a new secret. The old one stops working at once. An expired token gets <paramref name="renewedExpiry"/> so it works again.</summary>
    public string? Rotate(Guid id, DateTime? renewedExpiry = null)
    {
        var secret = NewSecret();
        var t = UpdateToken(id, t =>
        {
            t.Hash = HashOf(secret);
            t.Hint = secret[..(SecretPrefix.Length + 4)];
            if (renewedExpiry is { } until && t.ExpiresUtc <= DateTime.UtcNow)
            {
                t.ExpiresUtc = until;
            }
        });
        return t is null ? null : secret;
    }

    public bool DeleteToken(Guid id)
    {
        lock (_lock)
        {
            var removed = _state.Tokens.RemoveAll(x => x.Id == id) > 0;
            if (removed)
            {
                Save();
            }

            return removed;
        }
    }

    /// <summary>Finds the token for a secret, active or not. Compares hashes in constant time.</summary>
    public AgentToken? FindBySecret(string secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > 200 || !secret.StartsWith(SecretPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var hash = Convert.FromHexString(HashOf(secret));
        lock (_lock)
        {
            AgentToken? match = null;
            foreach (var t in _state.Tokens)
            {
                byte[] stored;
                try
                {
                    stored = Convert.FromHexString(t.Hash);
                }
                catch (FormatException)
                {
                    continue;
                }

                if (CryptographicOperations.FixedTimeEquals(stored, hash))
                {
                    match = t;
                }
            }

            return match is null ? null : Clone(match);
        }
    }

    public void Touch(Guid id, string? from)
    {
        lock (_lock)
        {
            var t = _state.Tokens.FirstOrDefault(x => x.Id == id);
            if (t is null)
            {
                return;
            }

            var now = DateTime.UtcNow;
            // Saving on every request would be wasteful; a minute's precision is plenty.
            var changed = t.LastUsedFrom != from || t.LastUsedUtc is null || now - t.LastUsedUtc > TimeSpan.FromMinutes(1);
            t.LastUsedUtc = now;
            t.LastUsedFrom = from;
            if (changed)
            {
                Save();
            }
        }
    }

    // ---------------- Proposals ----------------

    public List<Proposal> Proposals(Guid? tokenId = null)
    {
        lock (_lock)
        {
            ExpireOld();
            return _state.Proposals
                .Where(p => tokenId is null || p.TokenId == tokenId)
                .Select(Clone)
                .OrderByDescending(p => p.CreatedUtc)
                .ToList();
        }
    }

    public Proposal? Proposal(Guid id)
    {
        lock (_lock)
        {
            ExpireOld();
            var p = _state.Proposals.FirstOrDefault(x => x.Id == id);
            return p is null ? null : Clone(p);
        }
    }

    public int PendingCount(Guid? tokenId = null)
    {
        lock (_lock)
        {
            ExpireOld();
            return _state.Proposals.Count(p => p.Status == ProposalStatus.Pending && (tokenId is null || p.TokenId == tokenId));
        }
    }

    public void AddProposal(Proposal p)
    {
        lock (_lock)
        {
            _state.Proposals.Add(Clone(p));
            // Keep the file small: decided proposals beyond the newest 500 are dropped.
            var old = _state.Proposals
                .Where(x => x.Status is not (ProposalStatus.Pending or ProposalStatus.Running))
                .OrderByDescending(x => x.CreatedUtc)
                .Skip(500)
                .Select(x => x.Id)
                .ToHashSet();
            _state.Proposals.RemoveAll(x => old.Contains(x.Id));
            Save();
        }
    }

    /// <summary>Keeps a check's outcome, in place of the same token's last one of that kind, unless that one was shared.</summary>
    public void AddCheck(Proposal p)
    {
        lock (_lock)
        {
            var last = _state.Proposals.FirstOrDefault(x => x.Kind == ProposalKind.Check && x.TokenId == p.TokenId && x.Title == p.Title && x.Shared is null);
            if (last is not null)
            {
                // The same id, so that one the agent already has keeps working.
                p.Id = last.Id;
                _state.Proposals.Remove(last);
            }
        }

        AddProposal(p);
    }

    /// <summary>Changes a finished proposal without changing its state. Null when there is no such one.</summary>
    public Proposal? Annotate(Guid id, Action<Proposal> change)
    {
        lock (_lock)
        {
            var p = _state.Proposals.FirstOrDefault(x => x.Id == id && x.Status is not (ProposalStatus.Pending or ProposalStatus.Running));
            if (p is null)
            {
                return null;
            }

            change(p);
            Save();
            return Clone(p);
        }
    }

    /// <summary>
    /// Changes a proposal under the lock, but only if it's in the expected state, so two clicks can't both approve it.
    /// Returns the updated proposal, or null when it isn't in that state (or doesn't exist).
    /// </summary>
    public Proposal? Transition(Guid id, ProposalStatus expected, Action<Proposal> change)
    {
        lock (_lock)
        {
            ExpireOld();
            var p = _state.Proposals.FirstOrDefault(x => x.Id == id);
            if (p is null || p.Status != expected)
            {
                return null;
            }

            change(p);
            Save();
            return Clone(p);
        }
    }

    public int ClearHistory()
    {
        lock (_lock)
        {
            var n = _state.Proposals.RemoveAll(x => x.Status is not (ProposalStatus.Pending or ProposalStatus.Running));
            Save();
            return n;
        }
    }

    // ---------------- Threads ----------------

    public const int MaxUpdatesPerThread = 300;

    public List<AgentThread> Threads(Guid? tokenId = null)
    {
        lock (_lock)
        {
            return _state.Threads.Where(t => tokenId is null || t.TokenId == tokenId).OrderByDescending(t => t.UpdatedUtc).Select(Clone).ToList();
        }
    }

    public AgentThread? Thread(Guid id)
    {
        lock (_lock)
        {
            var t = _state.Threads.FirstOrDefault(x => x.Id == id);
            return t is null ? null : Clone(t);
        }
    }

    public int OpenThreadCount(Guid tokenId)
    {
        lock (_lock)
        {
            return _state.Threads.Count(t => t.TokenId == tokenId && t.Status == ThreadStatus.Open);
        }
    }

    public void AddThread(AgentThread t)
    {
        lock (_lock)
        {
            _state.Threads.Add(Clone(t));
            // Keep the newest 300 closed threads.
            var old = _state.Threads.Where(x => x.Status == ThreadStatus.Closed).OrderByDescending(x => x.UpdatedUtc).Skip(300).Select(x => x.Id).ToHashSet();
            _state.Threads.RemoveAll(x => old.Contains(x.Id));
            Save();
        }
    }

    /// <summary>Changes a thread under the lock. The change returns false to leave it untouched.</summary>
    public AgentThread? UpdateThread(Guid id, Func<AgentThread, bool> change)
    {
        lock (_lock)
        {
            var t = _state.Threads.FirstOrDefault(x => x.Id == id);
            if (t is null || !change(t))
            {
                return null;
            }

            t.UpdatedUtc = DateTime.UtcNow;
            if (t.Updates.Count > MaxUpdatesPerThread)
            {
                t.Updates.RemoveRange(0, t.Updates.Count - MaxUpdatesPerThread);
            }

            Save();
            return Clone(t);
        }
    }

    /// <summary>
    /// Hands an open thread to another token (for example after its token was revoked). Scopes granted for the thread
    /// stay with the old token and end there; the new token has only what it was given.
    /// </summary>
    public AgentThread? MoveThread(Guid id, AgentToken to, string by)
    {
        lock (_lock)
        {
            var t = _state.Threads.FirstOrDefault(x => x.Id == id);
            if (t is null || t.Status != ThreadStatus.Open || t.TokenId == to.Id)
            {
                return null;
            }

            var old = _state.Tokens.FirstOrDefault(x => x.Id == t.TokenId);
            if (old is not null)
            {
                foreach (var (scope, thread) in old.ScopeThreads.ToList())
                {
                    if (thread == id)
                    {
                        old.ScopeThreads.Remove(scope);
                        old.Scopes.Remove(scope);
                    }
                }
            }

            t.Updates.Add(new ThreadUpdate { From = by, Text = $"Moved from token \"{t.TokenName}\" to \"{to.Name}\"." });
            t.TokenId = to.Id;
            t.TokenName = to.Name;
            t.UpdatedUtc = DateTime.UtcNow;
            Save();
            return Clone(t);
        }
    }

    /// <summary>Closes a thread and ends the scopes granted for it. Returns the scopes removed, or null if it wasn't open.</summary>
    public List<string>? CloseThread(Guid id, string by, string? note)
    {
        lock (_lock)
        {
            var t = _state.Threads.FirstOrDefault(x => x.Id == id);
            if (t is null || t.Status != ThreadStatus.Open)
            {
                return null;
            }

            t.Status = ThreadStatus.Closed;
            t.ClosedUtc = t.UpdatedUtc = DateTime.UtcNow;
            t.ClosedBy = by;
            if (!string.IsNullOrWhiteSpace(note))
            {
                t.Updates.Add(new ThreadUpdate { From = by, Text = note });
            }

            var removed = new List<string>();
            var token = _state.Tokens.FirstOrDefault(x => x.Id == t.TokenId);
            if (token is not null)
            {
                foreach (var (scope, thread) in token.ScopeThreads.ToList())
                {
                    if (thread == id)
                    {
                        token.ScopeThreads.Remove(scope);
                        if (token.Scopes.Remove(scope))
                        {
                            removed.Add(scope);
                        }
                    }
                }
            }

            // Anything still waiting in the thread is cancelled.
            foreach (var p in _state.Proposals.Where(p => p.ThreadId == id && p.Status == ProposalStatus.Pending))
            {
                p.Status = ProposalStatus.Cancelled;
                p.DecidedUtc = DateTime.UtcNow;
                p.Note = "The thread was closed.";
            }

            Save();
            return removed;
        }
    }

    // ---------------- Helpers ----------------

    public static string HashOf(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string NewSecret() =>
        SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private void ExpireOld()
    {
        var now = DateTime.UtcNow;
        var changed = false;
        foreach (var p in _state.Proposals)
        {
            if (p.Status == ProposalStatus.Pending && p.ExpiresUtc <= now)
            {
                p.Status = ProposalStatus.Expired;
                p.DecidedUtc = now;
                changed = true;
            }
        }

        if (changed)
        {
            Save();
        }
    }

    private State Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                return JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) ?? new State();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Couldn't read {Path}; starting with no tokens", _path);
            try
            {
                File.Copy(_path, _path + ".broken-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture), true);
            }
            catch (IOException)
            {
            }
        }

        return new State();
    }

    private void Save()
    {
        var tmp = _path + ".tmp";
        PrivateFile.Write(tmp, JsonSerializer.Serialize(_state, JsonOptions));

        File.Move(tmp, _path, true);
    }

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    private sealed class State
    {
        public List<AgentToken> Tokens { get; set; } = new();

        public List<Proposal> Proposals { get; set; } = new();

        public List<AgentThread> Threads { get; set; } = new();
    }
}
