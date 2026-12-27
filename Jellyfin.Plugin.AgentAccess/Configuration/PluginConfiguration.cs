using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.AgentAccess.Configuration;

/// <summary>
/// Settings from the Settings tab. Tokens, proposals and the audit log are kept in their own files in the plugin's data
/// folder, not here.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public const int DefaultMaxSteps = 20;

    /// <summary>Upper end for <see cref="MaxStepsPerProposal"/>, whatever is saved.</summary>
    public const int HighestMaxSteps = 100;

    /// <summary>Kill switch: while on, every token is refused and no proposal can be approved.</summary>
    public bool Paused { get; set; }

    /// <summary>Show administrators how many proposals are waiting, on their avatar and in the profile menu.</summary>
    public bool ShowWaitingBadge { get; set; } = true;

    /// <summary>Expiry offered for new tokens.</summary>
    public int DefaultTokenDays { get; set; } = 7;

    /// <summary>Longest a token can live before it must be extended or rotated.</summary>
    public int MaxTokenDays { get; set; } = 30;

    /// <summary>Requests a token may make per minute unless the token sets its own lower limit.</summary>
    public int RequestsPerMinute { get; set; } = 60;

    /// <summary>Pending proposals are dropped after this long.</summary>
    public int ProposalExpiryHours { get; set; } = 72;

    /// <summary>Most proposals one token may have waiting at once.</summary>
    public int MaxPendingPerToken { get; set; } = 20;

    /// <summary>Most steps in one proposal or test. Only an administrator can change it, on the Settings tab.</summary>
    public int MaxStepsPerProposal { get; set; } = DefaultMaxSteps;

    /// <summary>Audit log entries older than this are deleted.</summary>
    public int AuditRetentionDays { get; set; } = 30;

    /// <summary>Wrong tokens from one address before it's locked out for 15 minutes.</summary>
    public int FailedAttemptsBeforeLockout { get; set; } = 10;

    /// <summary>
    /// Plugins whose settings tokens with the Settings scope may read, by plugin id, one per line. Others stay hidden.
    /// Plugins that keep email addresses (see ChangePolicy.PersonalDataPlugins) also have every address and user name hidden.
    /// Those two are allowed by default.
    /// </summary>
    public string ReadablePluginSettings { get; set; } = "e7320961a3314df783c5419a2475020b\n74fd02ade01a4833b88bd85d8cf59157";

    /// <summary>
    /// Allow proposals that install plugins, add plugin repositories, change scripts/CSS/HTML that the web client loads,
    /// or make someone an administrator (see ServerReader.CodeRisk). Off by default; they always carry a warning.
    /// </summary>
    public bool AllowCodeChanges { get; set; }

    /// <summary>
    /// Allow proposals that only install or update catalog plugins or change the plugin repository list, without
    /// allowing the other code-running changes. Off by default; they always carry a warning.
    /// </summary>
    public bool AllowPluginInstalls { get; set; }

    /// <summary>Seconds of on-screen warning everyone signed in gets before an approved restart runs (0 = none).</summary>
    public int RestartWarningSeconds { get; set; } = 30;

    /// <summary>Allow proposals that delete things, shut the server down or disable a user (ChangePolicy.Destructive). Off by default.</summary>
    public bool AllowDestructiveChanges { get; set; }

    /// <summary>Extra API paths that can never be proposed, one per line (prefix match, case-insensitive). Built-in blocks always apply.</summary>
    public string ExtraBlockedPaths { get; set; } = string.Empty;

    public int StepLimit() => Math.Clamp(MaxStepsPerProposal, 1, HighestMaxSteps);
}
