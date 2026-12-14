using System.Text.Json;
using Jellyfin.Plugin.AgentAccess.Data;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Every token request, proposal and decision. Kept in memory and written to audit.json a few seconds after a change,
/// trimmed to the retention period and at most 20,000 entries.
/// </summary>
public sealed class AuditLog : IDisposable
{
    private const int MaxEntries = 20000;
    private const int TrimSlack = 1000;
    private static readonly JsonSerializerOptions JsonOptions = new();

    private readonly object _lock = new();
    private readonly string _path;
    private readonly ILogger<AuditLog> _logger;
    private readonly Timer _timer;
    private readonly List<AuditEntry> _entries;
    private bool _dirty;

    public AuditLog(IApplicationPaths paths, ILogger<AuditLog> logger)
    {
        _logger = logger;
        var dir = Path.Combine(paths.PluginConfigurationsPath, "AgentAccess");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "audit.json");
        _entries = Load();
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Add(AuditEntry entry)
    {
        lock (_lock)
        {
            _entries.Add(entry);
            if (_entries.Count > MaxEntries + TrimSlack)
            {
                Trim();
            }

            if (!_dirty)
            {
                _dirty = true;
                _timer.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>
    /// Over the limit, the oldest routine reads ("allowed") go first, so a busy token can't push out refusals, wrong
    /// tokens, proposals and administrators' decisions. Only if there still are too many does the oldest of anything go.
    /// Trimming in steps of <see cref="TrimSlack"/> keeps this from running on every request.
    /// </summary>
    private void Trim()
    {
        var over = _entries.Count - MaxEntries;
        var removed = 0;
        var kept = new List<AuditEntry>(MaxEntries);
        foreach (var e in _entries)
        {
            if (removed < over && string.Equals(e.Outcome, "allowed", StringComparison.OrdinalIgnoreCase))
            {
                removed++;
                continue;
            }

            kept.Add(e);
        }

        if (kept.Count > MaxEntries)
        {
            kept.RemoveRange(0, kept.Count - MaxEntries);
        }

        _entries.Clear();
        _entries.AddRange(kept);
    }

    public void Add(string actor, Guid? tokenId, string action, string detail, string outcome, string? from) =>
        Add(new AuditEntry { Actor = Text.Clean(actor, 200), TokenId = tokenId, Action = Text.Clean(action, 500), Detail = Text.Clean(detail, 2000), Outcome = outcome, From = from });

    /// <summary>Newest first.</summary>
    public List<AuditEntry> Query(Guid? tokenId, string? outcome, int skip, int take, out int total)
    {
        lock (_lock)
        {
            Prune();
            var q = _entries.AsEnumerable().Reverse();
            if (tokenId is not null)
            {
                q = q.Where(e => e.TokenId == tokenId);
            }

            if (!string.IsNullOrEmpty(outcome))
            {
                q = q.Where(e => string.Equals(e.Outcome, outcome, StringComparison.OrdinalIgnoreCase));
            }

            var list = q.ToList();
            total = list.Count;
            return list.Skip(skip).Take(take).ToList();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _dirty = true;
        }

        Flush();
    }

    public void Flush()
    {
        string json;
        lock (_lock)
        {
            if (!_dirty)
            {
                return;
            }

            Prune();
            json = JsonSerializer.Serialize(_entries, JsonOptions);
            _dirty = false;
        }

        try
        {
            var tmp = _path + ".tmp";
            Data.PrivateFile.Write(tmp, json);

            File.Move(tmp, _path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Couldn't write the Agent Access audit log");
        }
    }

    public void Dispose()
    {
        Flush();
        _timer.Dispose();
    }

    private void Prune()
    {
        var days = Math.Clamp(Plugin.Instance?.Configuration.AuditRetentionDays ?? 30, 1, 3650);
        var cutoff = DateTime.UtcNow.AddDays(-days);
        var n = _entries.FindIndex(e => e.Utc >= cutoff);
        if (n < 0)
        {
            n = _entries.Count;
        }

        if (n > 0)
        {
            _entries.RemoveRange(0, n);
            _dirty = true;
        }
    }

    private List<AuditEntry> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                return JsonSerializer.Deserialize<List<AuditEntry>>(File.ReadAllText(_path)) ?? new();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Couldn't read the Agent Access audit log; starting a new one");
        }

        return new();
    }
}
