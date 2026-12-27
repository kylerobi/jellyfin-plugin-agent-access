using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AgentAccess.Data;

/// <summary>A token an assistant or script uses. Only a hash of the secret is kept.</summary>
public class AgentToken
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    /// <summary>SHA-256 of the secret, hex.</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>First characters of the secret, so an administrator can tell tokens apart.</summary>
    public string Hint { get; set; } = string.Empty;

    /// <summary>Scope key -> when the grant ends (null = when the token ends).</summary>
    public Dictionary<string, DateTime?> Scopes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool CanPropose { get; set; } = true;

    /// <summary>
    /// The agent reads nothing about the server, whatever scopes are set: it can name what to change and gets outcomes and
    /// counts back.
    /// </summary>
    public bool HideAll { get; set; }

    /// <summary>Scope key -> thread it was granted for. Closing that thread ends the grant.</summary>
    public Dictionary<string, Guid> ScopeThreads { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Addresses or CIDR ranges the token may be used from. Empty = anywhere.</summary>
    public List<string> AllowedNetworks { get; set; } = new();

    /// <summary>0 = the server-wide limit.</summary>
    public int RequestsPerMinute { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public string CreatedBy { get; set; } = string.Empty;

    public DateTime ExpiresUtc { get; set; }

    public DateTime? RevokedUtc { get; set; }

    /// <summary>Set while the administrator has paused this token. A paused token is refused, but can be resumed.</summary>
    public DateTime? PausedUtc { get; set; }

    public DateTime? LastUsedUtc { get; set; }

    public string? LastUsedFrom { get; set; }

    [JsonIgnore]
    public bool Active => RevokedUtc is null && ExpiresUtc > DateTime.UtcNow;

    public bool HasScope(string scope)
    {
        if (HideAll || !Scopes.TryGetValue(scope, out var until))
        {
            return false;
        }

        return until is null || until > DateTime.UtcNow;
    }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProposalKind
{
    /// <summary>A Jellyfin API call to run with the approving administrator's sign-in.</summary>
    Change,

    /// <summary>A request to be allowed a read scope.</summary>
    Scope,

    /// <summary>The outcome of a ready-made check. It only read, so it was never waiting for approval.</summary>
    Check,

    /// <summary>A request to be given the details of something finished. The administrator reads and edits the text first.</summary>
    Share,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProposalStatus
{
    Pending,

    /// <summary>Approved; the administrator's browser is running it.</summary>
    Running,

    Done,
    Failed,
    Rejected,
    Cancelled,
    Expired,
}

public class Proposal
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public ProposalKind Kind { get; set; }

    /// <summary>The thread this belongs to, if any.</summary>
    public Guid? ThreadId { get; set; }

    public Guid TokenId { get; set; }

    public string TokenName { get; set; } = string.Empty;

    /// <summary>One-line summary, written by the assistant.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Why, written by the assistant.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>What it runs, in plain words, written by the assistant.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Sensitive information the assistant says it needs or touches (empty = it says none).</summary>
    public List<string> SensitiveInfo { get; set; } = new();

    /// <summary>Sensitive things the plugin noticed itself (hidden values reused, user accounts, code changes).</summary>
    public List<string> Noticed { get; set; } = new();

    /// <summary>Calls run in order, stopping at the first failure. Empty for older proposals: then Method/Path/Body is the only step.</summary>
    public List<ProposalStep> Steps { get; set; } = new();

    /// <summary>True for a test: read-only steps whose answers are reduced to the checks and values the agent asked for.</summary>
    public bool IsTest { get; set; }

    /// <summary>For a test: in plain words, what will be sent back to the agent.</summary>
    public List<string> Receives { get; set; } = new();

    /// <summary>Set for a title refresh, which has no API calls: the server finds the shows and refreshes them.</summary>
    public TitleRefresh? Refresh { get; set; }

    /// <summary>Set for a settings change, which has no API calls: the server changes the settings, checks them and can undo it.</summary>
    public SettingsChange? Settings { get; set; }

    /// <summary>Set for a scan, a metadata fill-in or a scheduled task, which the server runs.</summary>
    public LongJob? Job { get; set; }

    /// <summary>What was found or went wrong, by name. Only the administrator sees this.</summary>
    public string? AdminDetail { get; set; }

    /// <summary>What the administrator chose to share with the agent.</summary>
    public string? Shared { get; set; }

    /// <summary>For a request to share details: the finished proposal or check it is about.</summary>
    public Guid? ShareOf { get; set; }

    public IReadOnlyList<ProposalStep> AllSteps() =>
        Steps.Count > 0 ? Steps : new[] { new ProposalStep { Description = Description, Method = Method, Path = Path, Body = Body, Warning = Warning, ResultStatus = ResultStatus, Result = Result } };

    // ---- Change ----
    public string Method { get; set; } = string.Empty;

    /// <summary>Jellyfin API path, such as /Plugins/{id}/Configuration, with an optional ?query.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>JSON body, or empty.</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>Built-in warning shown to the administrator, if the call is risky.</summary>
    public string? Warning { get; set; }

    // ---- Scope ----
    public string Scope { get; set; } = string.Empty;

    /// <summary>How long the scope is asked for, in hours (0 = until the token expires).</summary>
    public int Hours { get; set; }

    public ProposalStatus Status { get; set; } = ProposalStatus.Pending;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresUtc { get; set; }

    public DateTime? DecidedUtc { get; set; }

    public string? DecidedBy { get; set; }

    /// <summary>Administrator's note, shown to the assistant.</summary>
    public string? Note { get; set; }

    public int? ResultStatus { get; set; }

    /// <summary>Start of the response, redacted.</summary>
    public string? Result { get; set; }

    public DateTime? FinishedUtc { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ThreadStatus
{
    Open,
    Closed,
}

/// <summary>
/// One piece of work under a token, like a thread in a project: a title and goal, progress updates both ways, and the
/// proposals and scope requests made for it. Closing it ends any scope that was granted for it.
/// </summary>
public class AgentThread
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TokenId { get; set; }

    public string TokenName { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary>What the work is for, written by the agent.</summary>
    public string Goal { get; set; } = string.Empty;

    public ThreadStatus Status { get; set; } = ThreadStatus.Open;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime? ClosedUtc { get; set; }

    public string? ClosedBy { get; set; }

    public List<ThreadUpdate> Updates { get; set; } = new();
}

public class ThreadUpdate
{
    public DateTime Utc { get; set; } = DateTime.UtcNow;

    /// <summary>"agent" or "admin:&lt;name&gt;".</summary>
    public string From { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// A refresh of the shows in one library whose titles are in Japanese, Chinese or Korean characters. The agent reads all of
/// this, so it holds counts only: no titles, item ids or paths.
/// </summary>
public class TitleRefresh
{
    public Guid LibraryId { get; set; }

    public string Library { get; set; } = string.Empty;

    /// <summary>No show is started after this, and one that is still being refreshed is stopped.</summary>
    public DateTime StopAtUtc { get; set; }

    public int BatchSize { get; set; }

    public int PauseSeconds { get; set; }

    /// <summary>Metadata sites whose errors are only counted. An error from any other site ends the run.</summary>
    public List<string> IgnoreErrorsFrom { get; set; } = new();

    // ---- Counts, filled in while it runs ----
    public int Matched { get; set; }

    public int Locked { get; set; }

    public int Chosen { get; set; }

    public int Refreshed { get; set; }

    public int SeriesStillEastAsian { get; set; }

    public int EpisodesStillEastAsian { get; set; }

    public int EpisodesWithoutDescription { get; set; }

    public int DescriptionsPutBack { get; set; }

    public Dictionary<string, int> SiteErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Settings to change by name. The agent wrote these values; the current ones are never kept here.</summary>
public class SettingsChange
{
    public List<SettingItem> Items { get; set; } = new();

    /// <summary>What was checked after the change. The agent gets these.</summary>
    public List<CheckLine> Checks { get; set; } = new();

    /// <summary>What went wrong, in detail. Only the administrator sees this.</summary>
    public string? AdminDetail { get; set; }

    public bool RestartNeeded { get; set; }

    /// <summary>The Undo button works until then. Null when there is nothing to undo.</summary>
    public DateTime? UndoUntilUtc { get; set; }

    public DateTime? UndoneUtc { get; set; }

    public string? UndoneBy { get; set; }

    // ---- Network changes, which are undone unless the administrator presses Keep ----

    /// <summary>Null when Keep isn't needed or was decided. Otherwise <see cref="KeepAfterRestart"/> or <see cref="KeepNow"/>.</summary>
    public string? Keep { get; set; }

    public DateTime? KeepUntilUtc { get; set; }

    /// <summary>The new values only count after a restart, so putting the old ones back takes one too.</summary>
    public bool KeepRestarts { get; set; }

    public const string KeepAfterRestart = "restart";

    public const string KeepNow = "now";
}

public class SettingItem
{
    /// <summary>server, a section such as encoding, library or plugin.</summary>
    public string Area { get; set; } = string.Empty;

    /// <summary>The library's or plugin's name.</summary>
    public string? Target { get; set; }

    public Guid? TargetId { get; set; }

    public string Setting { get; set; } = string.Empty;

    /// <summary>The new value, as JSON.</summary>
    public string Value { get; set; } = "null";

    public string? Warning { get; set; }
}

/// <summary>Long work on the server. The agent reads this, so it holds what it asked for and counts only.</summary>
public class LongJob
{
    /// <summary>One of the names in <see cref="Services.JobRunner"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The library's or task's name.</summary>
    public string Target { get; set; } = string.Empty;

    public string TargetId { get; set; } = string.Empty;

    public string? Caution { get; set; }

    public DateTime StopAtUtc { get; set; }

    public int MaxHours { get; set; }

    public List<string> IgnoreErrorsFrom { get; set; } = new();

    public double Percent { get; set; }

    public int Done { get; set; }

    public int Total { get; set; }

    public Dictionary<string, int> SiteErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<CheckLine> Checks { get; set; } = new();
}

public class CheckLine
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Null when it couldn't be checked.</summary>
    public bool? Passed { get; set; }
}

public class ProposalStep
{
    public string Description { get; set; } = string.Empty;

    public string Method { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string Body { get; set; } = string.Empty;

    public string? Warning { get; set; }

    /// <summary>Null until the step has run (or if it never ran because an earlier one failed).</summary>
    public int? ResultStatus { get; set; }

    public string? Result { get; set; }

    // ---- Test steps ----
    public List<TestCheck> Checks { get; set; } = new();

    /// <summary>Values to send back: JSON paths into the answer.</summary>
    public List<string> Returns { get; set; } = new();

    /// <summary>Filled in after the run: one line per check.</summary>
    public List<string>? CheckResults { get; set; }

    /// <summary>Filled in after the run: the requested values, redacted. This is all the agent gets of the answer.</summary>
    public Dictionary<string, string>? Returned { get; set; }
}

/// <summary>One yes/no question about a test step's answer.</summary>
public class TestCheck
{
    /// <summary>A path into the JSON answer, such as Version, Items[0].Name or Plugins.length. Empty = the answer's status.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>exists, missing, equals, notEquals, min, max, contains, notContains.</summary>
    public string Op { get; set; } = string.Empty;

    public string? Value { get; set; }
}

public class AuditEntry
{
    public DateTime Utc { get; set; } = DateTime.UtcNow;

    /// <summary>Token name, "admin:&lt;name&gt;", or "unknown".</summary>
    public string Actor { get; set; } = string.Empty;

    public Guid? TokenId { get; set; }

    public string Action { get; set; } = string.Empty;

    public string Detail { get; set; } = string.Empty;

    /// <summary>allowed, denied, error, info.</summary>
    public string Outcome { get; set; } = "info";

    public string? From { get; set; }
}
