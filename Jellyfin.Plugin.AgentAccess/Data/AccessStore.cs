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

    /// <summary>Gives a token a new secret. The old one stops working at once.</summary>
    public string? Rotate(Guid id)
    {
        var secret = NewSecret();
        var t = UpdateToken(id, t =>
        {
            t.Hash = HashOf(secret);
            t.Hint = secret[..(SecretPrefix.Length + 4)];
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
        File.WriteAllText(tmp, JsonSerializer.Serialize(_state, JsonOptions));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tmp, _path, true);
    }

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    private sealed class State
    {
        public List<AgentToken> Tokens { get; set; } = new();

        public List<Proposal> Proposals { get; set; } = new();
    }
}
