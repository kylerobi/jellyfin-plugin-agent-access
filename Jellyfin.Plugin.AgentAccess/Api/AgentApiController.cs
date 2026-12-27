using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Jellyfin.Plugin.AgentAccess.Configuration;
using Jellyfin.Plugin.AgentAccess.Data;
using Jellyfin.Plugin.AgentAccess.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AgentAccess.Api;

/// <summary>
/// What an assistant or script calls, with its token in the X-Agent-Token header. Jellyfin's own sign-in isn't used:
/// every action checks the agent token, its scopes and limits first (see <see cref="AgentAuthFilter"/>).
/// </summary>
[ApiController]
[Route("AgentAccess/Api")]
[AllowAnonymous]
[ServiceFilter(typeof(AgentAuthFilter), Order = -3000)]
[Produces("application/json")]
[RequestSizeLimit(AgentApiController.MaxRequestBytes)]
public class AgentApiController : ControllerBase
{
    /// <summary>Largest request an agent may send (a proposal's steps together).</summary>
    public const long MaxRequestBytes = 1024 * 1024;

    private readonly ServerReader _reader;
    private readonly AccessStore _store;
    private readonly AuditLog _audit;
    private readonly TitleRefresher _refresher;
    /// <summary>Longest an agent can wait for a result in one request, in seconds. Reverse proxies often give up after 60.</summary>
    private const int MostWait = 50;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> Waiting = new();

    private readonly SettingsRunner _settings;
    private readonly JobRunner _jobs;
    private readonly CheckRunner _checks;

    public AgentApiController(ServerReader reader, AccessStore store, AuditLog audit, TitleRefresher refresher, SettingsRunner settings, JobRunner jobs, CheckRunner checks)
    {
        _jobs = jobs;
        _checks = checks;
        _settings = settings;
        _refresher = refresher;
        _reader = reader;
        _store = store;
        _audit = audit;
    }

    private AgentToken Token => AgentAuthFilter.CurrentToken(HttpContext);

    /// <summary>This token: its name, expiry, what it may read and whether it may propose changes.</summary>
    [HttpGet("Me")]
    [AgentScope]
    public object Me()
    {
        var t = Token;
        if (t.HideAll)
        {
            return new { t.Name, t.ExpiresUtc, t.CanPropose, t.HideAll, PendingProposals = _store.PendingCount(t.Id), Next = "GET /AgentAccess/Api/Help" };
        }

        return new
        {
            t.Name,
            t.ExpiresUtc,
            t.HideAll,
            t.CanPropose,
            Scopes = Scopes.All.Select(s => new
            {
                s.Key,
                s.Label,
                s.Sensitive,
                Allowed = t.HasScope(s.Key),
                Until = t.HasScope(s.Key) ? t.Scopes[s.Key] : null,
            }),
            PendingProposals = _store.PendingCount(t.Id),
            OpenThreads = _store.OpenThreadCount(t.Id),
            PluginSettings = _reader.PluginAccess(t).Where(a => a.HasSettings).Select(a => new
            {
                Id = a.Id.ToString("D"),
                a.Name,
                Readable = a.SettingsReadable,
                a.Code,
                a.Reason,
                a.AdminSetting,
                ContactFieldsHidden = ChangePolicy.IsPersonalDataPlugin(a.Id),
                CanPropose = a.Id != Guid.Parse(Plugin.PluginGuid),
            }),
        };
    }

    /// <summary>How to use this API.</summary>
    [HttpGet("Help")]
    [AgentScope]
    public object Help() => Token.HideAll ? ShortHelp() : FullHelp();

    /// <summary>For a token that hides everything: only what works for it, in as few words as possible.</summary>
    private static object ShortHelp() => new
    {
        About = "You see nothing of this server. Name what should change or be checked; an administrator approves changes, and the server does the work, checks it and undoes it if something broke. You get the outcome. Don't try to read or verify anything yourself.",
        Propose = "POST /AgentAccess/Api/Proposals { title, description, reason, sensitiveInfo: [], and one of the following }. Description and reason: one sentence each, for the administrator.",
        ChangeSettings = "changeSettings: [ { area, target?, setting, value } ]. area: server, encoding, network, ... or library, plugin, user, userpreferences, task (these need target, a name; user also takes \"everyone\" = all who aren't administrators). Example: { area: \"library\", target: \"Movies\", setting: \"PreferredMetadataLanguage\", value: \"en\" }. Task times: { area: \"task\", target: \"Scan Media Library\", setting: \"Schedule\", value: [\"daily 03:00\"] }.",
        FindSettings = "GET /AgentAccess/Api/Settings?search=language, ?area=user, or ?area=plugin&target=<name>: names, types and choices, never current values.",
        RunJob = JobHelp,
        RefreshTitles = "refreshTitles: { library, stopAt } replaces titles written in Japanese, Chinese or Korean characters after the library's language changed.",
        ApiCalls = "method, path and body, or steps: [ ... ], for anything else in Jellyfin's API. You get success or failure only.",
        Result = $"GET /AgentAccess/Api/Proposals/{{id}}?wait={MostWait} answers as soon as it's decided and finished, or after {MostWait} seconds. Note and Shared are messages from the administrator.",
        Checks = "GET /AgentAccess/Api/Checks/all, or one of: " + string.Join(", ", CheckRunner.Names.Keys) + ". No approval needed. The administrator sees the details.",
        AskForDetails = "POST /AgentAccess/Api/Proposals/{id}/ShareRequest { reason } asks for the details of a finished check or proposal. The administrator reads and edits the text first; it is then in Shared.",
        TellThem = LinkHelp,
        Threads = "POST /AgentAccess/Api/Threads { title, goal } groups longer work; GET /Threads/{id} shows replies.",
    };

    private const string LinkHelp = "Whenever you tell the administrator that something waits for approval, include the direct link: the server address you use, then /web/#/configurationpage?name=Agent%20Access";

    private const string JobHelp = "runJob: { \"job\": \"scanLibrary\" | \"fillInLibrary\" | \"runTask\", \"target\": \"<library or task name>\", \"maxHours\": 6, \"ignoreErrorsFrom\": [] }. scanLibrary finds new and removed files, fillInLibrary looks up missing metadata and images without replacing any, runTask runs a scheduled task. It runs on the server with a stop time, and stops when a metadata site keeps failing.";

    private object FullHelp() => new
    {
        About = "Read-mostly access to this Jellyfin server. Reads are limited to the scopes the administrator allowed for your token; secrets, emails and IP addresses are always blanked out. You can't change anything directly: propose a change and the administrator approves or rejects it in the Dashboard.",
        Auth = "Send the token in the X-Agent-Token header on every request. Never put it in a URL, a file you share, or a message.",
        Read = new[]
        {
            "GET /AgentAccess/Api/Me",
            "GET /AgentAccess/Api/System                         (system)",
            "GET /AgentAccess/Api/Plugins                        (plugins)",
            "GET /AgentAccess/Api/Repositories                   (plugins) — the plugin repository list, in the form POST /Repositories takes back",
            "GET /AgentAccess/Api/Packages?search=               (plugins) — plugins offered by those repositories, with installed version, update flag and the ready-made install call",
            "GET /AgentAccess/Api/Tasks                          (tasks)",
            "GET /AgentAccess/Api/Libraries                      (libraries)",
            "GET /AgentAccess/Api/Items?search=&type=&libraryId=&missingPrimary=true&start=0&limit=50   (items)",
            "GET /AgentAccess/Api/Logs                           (logs)",
            "GET /AgentAccess/Api/Logs/{fileName}?tail=500&contains=error   (logs) — contains matches the text as you see it, after hiding",
            "GET /AgentAccess/Api/Activity?start=0&limit=100&since=2026-01-01T00:00:00Z   (activity)",
            "GET /AgentAccess/Api/Sessions                       (sessions)",
            "GET /AgentAccess/Api/Users                          (users)",
            "GET /AgentAccess/Api/Config/Server                  (config)",
            "GET /AgentAccess/Api/Config/Server/Keys             (config)",
            "GET /AgentAccess/Api/Config/Server/{key}            (config, e.g. encoding, network, branding)",
            "GET /AgentAccess/Api/Config/Plugins/{pluginId}      (config) — pluginId may be 7b04564c-354b-4c2b-b0f6-e496908cb81a, 7b04564c354b4c2bb0f6e496908cb81a, {7B04564C-...} or the exact plugin name. GET /Me → PluginSettings shows which plugins are readable and why not.",
        },
        Propose = new[]
        {
            "POST /AgentAccess/Api/Proposals  { \"title\": \"...\", \"description\": \"what this runs\", \"reason\": \"why\", \"sensitiveInfo\": [\"...\"] or [], \"method\": \"POST\", \"path\": \"/ScheduledTasks/Running/{taskId}\", \"body\": { ... } }",
            "Several calls in one proposal: replace method/path/body with \"steps\": [ { \"description\": \"...\", \"method\": \"POST\", \"path\": \"...\", \"body\": { ... } }, ... ] (at most " + Plugin.Instance!.Configuration.StepLimit() + "; the administrator sets this). They run in order and stop at the first failure.",
            "POST /AgentAccess/Api/ScopeRequests  { \"scope\": \"logs\", \"reason\": \"...\", \"hours\": 1 }",
            "POST /AgentAccess/Api/ScopeRequests  { \"pluginId\": \"<id or name>\", \"reason\": \"...\" }  — asks the administrator to tick one plugin as readable (applies to every token with the config scope; takes effect at once, no restart or new token).",
            "To test something without exposing the answers: POST /AgentAccess/Api/Proposals { \"test\": true, \"title\", \"description\", \"reason\", \"sensitiveInfo\": [...], \"receives\": [\"what you will get back, in plain words\"], \"steps\": [ { \"description\": \"...\", \"method\": \"GET\", \"path\": \"/Plugins\", \"checks\": [ { \"path\": \"length\", \"op\": \"min\", \"value\": \"1\" } ], \"returns\": [ \"[0].Version\" ] } ] }. GET steps only. Checks: exists, missing, equals, notEquals, min, max, contains, notContains on a path into the JSON answer (Items[0].Name, Plugins.length; empty path = HTTP status). Steps run even if an earlier one answers with an error. Hidden values can't be checked, only whether they exist. You get only PASS/FAIL/NOT CHECKED lines and the returned values (redacted), read with GET /Proposals/{id}.",
            "To change settings, prefer changeSettings: POST /AgentAccess/Api/Proposals { \"title\", \"description\", \"reason\", \"sensitiveInfo\": [], \"changeSettings\": [ { \"area\": \"server\", \"setting\": \"MaxResumePct\", \"value\": 95 }, { \"area\": \"library\", \"target\": \"Movies\", \"setting\": \"TypeOptions.Movie.MetadataFetchers\", \"value\": [\"TheMovieDb\"] }, { \"area\": \"plugin\", \"target\": \"<name>\", \"setting\": \"...\", \"value\": ... } ] }. Send only what should change: you don't need to read the settings first, and everything else is kept. When approved, the server makes the change, checks that the values were saved, nothing else changed and Jellyfin still works, and puts everything back by itself if a check fails. Read the outcome and the PASS/FAIL checks in Settings in GET /Proposals/{id}; there's no need to check anything yourself. Not for lists of entries such as repositories.",
            "changeSettings also takes: { \"area\": \"user\", \"target\": \"<name>\" or \"everyone\" (all who aren't administrators), \"setting\": \"EnableRemoteAccess\", ... } for permissions, area userpreferences for a person's playback and display choices, { \"area\": \"task\", \"target\": \"<task name>\", \"setting\": \"Schedule\", \"value\": [\"daily 03:00\"] } and area network. Network changes are undone after 5 minutes unless the administrator presses Keep.",
            "To run something long: POST /AgentAccess/Api/Proposals { \"title\", \"description\", \"reason\", \"sensitiveInfo\": [], " + JobHelp + " }",
            "Ready-made checks, without approval: GET /AgentAccess/Api/Checks lists them, GET /AgentAccess/Api/Checks/all (or one name) runs them. You get an outcome and counts; the administrator sees the details. To ask for them, or for the details of any finished proposal: POST /AgentAccess/Api/Proposals/{id}/ShareRequest { \"reason\": \"...\" }. The administrator reads and edits the text before you get it, in Shared in GET /Proposals/{id}.",
            "GET /AgentAccess/Api/Proposals/{id}?wait=50 answers as soon as the proposal is decided and finished, or after that many seconds. Use it instead of asking repeatedly.",
            "GET /AgentAccess/Api/Settings lists the areas; ?area=encoding, ?area=plugin&target=<name> and ?search=language list setting names, types and choices (never the current values). No scope needed, except plugins for plugin settings and tasks for task names.",
            "To change a library's options (such as its metadata language), propose POST /Library/VirtualFolders/LibraryOptions with body { \"Id\": \"<ItemId from GET /Libraries>\", \"LibraryOptions\": { \"PreferredMetadataLanguage\": \"en\" } }. Send only the options to change: everything else, folder paths included, is kept as it is when the administrator approves. PathInfos is refused.",
            "To fix shows whose titles are in Japanese, Chinese or Korean characters (after changing the library's metadata language): POST /AgentAccess/Api/Proposals { \"title\", \"description\", \"reason\", \"sensitiveInfo\": [], \"refreshTitles\": { \"library\": \"<name or ItemId>\", \"stopAt\": \"2026-01-31T01:30:00-05:00\", \"batchSize\": 5, \"pauseSeconds\": 30, \"ignoreErrorsFrom\": [] } }. The server finds the shows and the administrator sees them; you never get titles or ids. It replaces all metadata, a few shows at a time, puts back descriptions that come back empty, and stops at stopAt (with a time zone, required) or when a metadata site answers with an error, unless that site's name (such as The Open Movie Database) is in ignoreErrorsFrom. Counts are in Refresh in GET /Proposals/{id}, also while it runs.",
            "GET /AgentAccess/Api/Proposals, GET /AgentAccess/Api/Proposals/{id}, DELETE /AgentAccess/Api/Proposals/{id} (cancel while pending)",
            "Threads group one piece of work: POST /AgentAccess/Api/Threads { \"title\": \"...\", \"goal\": \"...\" }; then pass \"threadId\" in proposals and scope requests; POST /Threads/{id}/Updates { \"text\": \"...\" } to keep the administrator informed (their replies show in GET /Threads/{id}); POST /Threads/{id}/Close { \"text\": \"summary\" } when done. A scope granted for a thread ends when the thread closes.",
        },
        Rules = new[]
        {
            "To restart Jellyfin (for example after a plugin install), propose POST /System/Restart, or add it as the last step of a multi-step proposal. When approved, everyone signed in is warned on screen first (30 seconds by default), then Jellyfin restarts; read the result with GET /Proposals/{id} once the server is back.",
            "Paths may use percent-encoding for spaces and other ordinary characters, e.g. POST /Packages/Installed/Custom%20Tabs?assemblyGuid=<guid>&version=<version> installs or updates a catalog plugin; GET /Packages gives the exact call. To add a repository, POST /Repositories with the whole list from GET /Repositories plus the new entry (sending only the new one removes the others). Both need the administrator to allow plugin installs in Settings, and a plugin install needs a Jellyfin restart afterwards.",
            "A proposal is a Jellyfin API call (POST, PUT, DELETE or PATCH, path relative to the server root). It runs only after the administrator approves it, with their sign-in, and you can read its result afterwards.",
            "To change settings, send the whole settings object you read from Config, with your edits. Hidden values read as __REDACTED:kind, notes__ (for example __REDACTED:email, valid__ or __REDACTED:secret, set, 35 chars, SPACES at start or end__): they describe the value without showing it, and are not the real value. Sending any __REDACTED...__ value back keeps the value on the server as it is.",
            "Sign-in, passwords, API keys, first-run setup (including turning IsStartupWizardCompleted off), new accounts, password reset addresses, backups and Agent Access itself can never be proposed. Code-running changes (plugin installs, repositories, CSS/HTML/scripts the web client loads, plugin settings that hold CSS/HTML/scripts, the ffmpeg path, recording post-processors, making administrators) and destructive changes (deletes, shutdown, disabling users) are refused unless the administrator turned them on.",
            "Plugin settings can be read only for plugins the administrator allowed. For plugins that keep email addresses (Account Requests, Password Reset, Email Hub), user names, sender names and mail servers are blanked too. Email addresses, passwords, keys and tokens are blanked out everywhere; private server addresses are hidden unless the token has the hosts scope.",
            "Every refusal is JSON: { code, error, adminSetting?, received?, next? }. code is stable (missing_token, token_in_address, invalid_token, token_paused, token_revoked, token_expired, access_paused, address_not_allowed, rate_limited, locked_out, scope_missing, everything_hidden, read_only_token, too_large, plugin_not_found, plugin_not_loaded, plugin_settings_not_ticked, plugin_settings_this_plugin, plugin_has_no_settings, plugin_settings_unavailable, plugin_settings_unreadable, unknown_scope, unknown_endpoint, proposal_blocked, code_changes_disabled, plugin_installs_disabled, destructive_changes_disabled, invalid_request, not_found, conflict, too_many); adminSetting names the exact place the administrator changes it; received shows what the plugin understood from your request.",
            LinkHelp,
            "Every proposal needs, in plain words: a title; a description of what it runs; the reason it is needed; and sensitiveInfo, listing any sensitive information it needs or touches (user accounts, hidden settings, file paths, logs, personal data), or [] if none. That is what the administrator reads before approving.",
        },
        Scopes = Scopes.All.Select(s => new { s.Key, s.Label, s.Description, s.Sensitive }),
    };

    [HttpGet("System")]
    [AgentScope(Scopes.System)]
    public object SystemInfo() => _reader.System(Token);

    [HttpGet("Plugins")]
    [AgentScope(Scopes.Plugins)]
    public object Plugins() => _reader.Plugins(Token);

    [HttpGet("Repositories")]
    [AgentScope(Scopes.Plugins)]
    public IActionResult Repositories() => Json(_reader.Repositories(Token));

    [HttpGet("Packages")]
    [AgentScope(Scopes.Plugins)]
    public async Task<IActionResult> Packages([FromQuery] string? search = null, CancellationToken ct = default) =>
        Ok(await _reader.Packages(Token, search, ct).ConfigureAwait(false));

    [HttpGet("Tasks")]
    [AgentScope(Scopes.Tasks)]
    public object Tasks() => _reader.Tasks(Token);

    [HttpGet("Libraries")]
    [AgentScope(Scopes.Libraries)]
    public object Libraries() => _reader.Libraries(Token);

    [HttpGet("Items")]
    [AgentScope(Scopes.Items)]
    public IActionResult Items([FromQuery] string? search, [FromQuery] string? type, [FromQuery] Guid? libraryId, [FromQuery] bool? missingPrimary, [FromQuery] int start = 0, [FromQuery] int limit = 50)
    {
        try
        {
            return Ok(_reader.Items(Token, search, type, libraryId, missingPrimary, start, limit));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(AgentError.Make("invalid_request", ex.Message));
        }
    }

    [HttpGet("Logs")]
    [AgentScope(Scopes.Logs)]
    public object Logs() => _reader.LogFiles();

    [HttpGet("Logs/{name}")]
    [AgentScope(Scopes.Logs)]
    public async Task<IActionResult> Log([FromRoute] string name, [FromQuery] int tail = 500, [FromQuery] string? contains = null, CancellationToken ct = default)
    {
        var r = await _reader.ReadLog(Token, name, tail, contains, ct).ConfigureAwait(false);
        return r is null ? NotFound(AgentError.Make("not_found", "No log file with that name. GET /AgentAccess/Api/Logs lists them.")) : Ok(r);
    }

    [HttpGet("Activity")]
    [AgentScope(Scopes.Activity)]
    public Task<object> Activity([FromQuery] int start = 0, [FromQuery] int limit = 100, [FromQuery] DateTime? since = null) =>
        _reader.Activity(Token, start, limit, since?.ToUniversalTime());

    [HttpGet("Sessions")]
    [AgentScope(Scopes.Sessions)]
    public object Sessions() => _reader.Sessions(Token);

    [HttpGet("Users")]
    [AgentScope(Scopes.Users)]
    public object Users() => _reader.Users(Token);

    /// <summary>
    /// What can be changed with changeSettings: names, types and choices. Never the current values, so no scope is needed
    /// for Jellyfin's own settings, which are the same on every server. Installed plugins need the plugins scope.
    /// </summary>
    [HttpGet("Settings")]
    [AgentScope]
    public IActionResult Settings([FromQuery] string? area = null, [FromQuery] string? target = null, [FromQuery] string? search = null)
    {
        const int Most = 150;
        var plugins = Token.HasScope(Scopes.Plugins);
        var isPlugin = string.Equals(area?.Trim(), SettingsRunner.PluginArea, StringComparison.OrdinalIgnoreCase);
        if (isPlugin && Token.HideAll && string.IsNullOrWhiteSpace(target))
        {
            return BadRequest(AgentError.Make("everything_hidden", "This token hides everything, so it can't list the plugins.", next: "Add &target=<plugin name>."));
        }

        if (isPlugin && !plugins && !(Token.HideAll && !string.IsNullOrWhiteSpace(target)))
        {
            return StatusCode(403, AgentError.Make("scope_missing", "Plugin settings need the plugins scope.", next: "Ask with POST /AgentAccess/Api/ScopeRequests {\"scope\":\"plugins\",\"reason\":\"...\"}"));
        }

        if (string.IsNullOrWhiteSpace(area) && string.IsNullOrWhiteSpace(search))
        {
            return Ok(new { Areas = _settings.Areas().Append(SettingsRunner.PluginArea), Plugins = plugins ? _settings.PluginNames() : null, Tasks = Token.HasScope(Scopes.Tasks) ? _settings.TaskNames() : null, Next = "Add ?area=server (or another area), ?area=plugin&target=<plugin name>, or ?search=<part of a name>." });
        }

        var found = new List<object>();
        var total = 0;
        foreach (var name in string.IsNullOrWhiteSpace(area) ? _settings.Areas() : new[] { area.Trim() })
        {
            var (list, error) = _settings.Describe(name, isPlugin ? target : null, plugins);
            if (list is null)
            {
                return BadRequest(AgentError.Make("invalid_request", error!));
            }

            foreach (var e in list.Where(e => string.IsNullOrWhiteSpace(search) || e.Setting.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                if (++total <= Most)
                {
                    // Kept short: the agent pays for every word.
                    found.Add(new { Area = string.IsNullOrWhiteSpace(area) ? name : null, e.Setting, e.Type, e.Choices, e.Limits, CanChange = e.CanChange ? (bool?)null : false, e.Note });
                }
            }
        }

        return Ok(new { Total = total, Settings = found, Note = total > Most ? $"Only the first {Most} are shown. Narrow it with search." : null });
    }

    [HttpGet("Config/Server")]
    [AgentScope(Scopes.Config)]
    public IActionResult ServerConfig() => Json(_reader.ServerConfig(Token, null));

    [HttpGet("Config/Server/Keys")]
    [AgentScope(Scopes.Config)]
    public object ServerConfigKeys() => _reader.ConfigKeys();

    [HttpGet("Config/Server/{key}")]
    [AgentScope(Scopes.Config)]
    public IActionResult ServerConfigSection([FromRoute] string key)
    {
        var node = _reader.ServerConfig(Token, key);
        return node is null ? NotFound(AgentError.Make("not_found", "No settings section with that name. GET /AgentAccess/Api/Config/Server/Keys lists them.")) : Json(node);
    }

    [HttpGet("Config/Plugins/{id}")]
    [AgentScope(Scopes.Config)]
    public IActionResult PluginConfig([FromRoute] string id)
    {
        // Accepts the id with or without dashes or braces, in any case, or the plugin's exact name.
        var match = _reader.FindPlugin(id);
        if (match is null)
        {
            return NotFound(AgentError.Make(
                "plugin_not_found",
                "No installed plugin has that id or name.",
                received: new { raw = id, parsedId = Guid.TryParse(id.Trim().Trim('{', '}'), out var g) ? g.ToString("D") : null },
                next: "GET /AgentAccess/Api/Plugins lists every plugin with its id, and /Me lists the ones whose settings this token can read."));
        }

        var access = _reader.PluginAccess(Token).First(a => a.Id == match.Value.Id);
        if (!access.SettingsReadable)
        {
            return StatusCode(access.Code is "plugin_not_loaded" or "plugin_has_no_settings" ? 404 : 403, AgentError.Make(
                access.Code,
                access.Reason,
                access.AdminSetting,
                next: access.Code switch
                {
                    "plugin_settings_this_plugin" => "Not readable by design. Use /Me for this token's own settings and access.",
                    "plugin_settings_not_ticked" => "Ask with POST /AgentAccess/Api/ScopeRequests {\"pluginId\":\"" + match.Value.Id.ToString("D") + "\",\"reason\":\"...\"}",
                    "scope_missing" => "Ask with POST /AgentAccess/Api/ScopeRequests {\"scope\":\"config\",\"reason\":\"...\"}",
                    _ => null,
                },
                received:
                new { raw = id, matchedId = match.Value.Id.ToString("D"), matchedName = match.Value.Name },
                extra: new Dictionary<string, object?> { ["readablePlugins"] = _reader.PluginAccess(Token).Where(a => a.SettingsReadable).Select(a => new { id = a.Id.ToString("D"), name = a.Name }) }));
        }

        System.Text.Json.Nodes.JsonNode? node;
        try
        {
            node = _reader.PluginConfig(Token, match.Value.Id);
        }
        catch (PluginSettingsUnreadableException ex)
        {
            return StatusCode(500, AgentError.Make("plugin_settings_unreadable", "This plugin's settings couldn't be converted to JSON (" + ex.Message + "). It's a limit of how that plugin stores them, not a permission.", received: new { matchedId = match.Value.Id.ToString("D"), matchedName = match.Value.Name }));
        }

        return node is null
            ? NotFound(AgentError.Make("plugin_settings_unavailable", "That plugin isn't loaded, so its settings can't be read.", received: new { matchedId = match.Value.Id.ToString("D"), matchedName = match.Value.Name }))
            : Json(node);
    }

    // ---------------- Proposals ----------------

    [HttpGet("Proposals")]
    [AgentScope]
    public object MyProposals() => _store.Proposals(Token.Id).Take(Token.HideAll ? 20 : 100).Select(ForAgent);

    [HttpGet("Proposals/{id}")]
    [AgentScope]
    public async Task<IActionResult> MyProposal([FromRoute] Guid id, [FromQuery] int wait = 0, CancellationToken ct = default)
    {
        var p = _store.Proposal(id);
        if (p?.TokenId == Token.Id && wait > 0)
        {
            p = await Finished(p, TimeSpan.FromSeconds(Math.Min(wait, MostWait)), ct).ConfigureAwait(false);
        }

        return p is null || p.TokenId != Token.Id ? NotFound(AgentError.Make("not_found", "No such proposal.")) : Ok(ForAgent(p));
    }

    /// <summary>Holds the request until the proposal is finished or the time is up, so the agent doesn't have to keep asking.</summary>
    private async Task<Proposal?> Finished(Proposal p, TimeSpan most, CancellationToken ct)
    {
        const int AtOnce = 3;
        var id = p.Id;
        var token = p.TokenId;
        try
        {
            if (Waiting.AddOrUpdate(token, 1, (_, n) => n + 1) > AtOnce)
            {
                return p;
            }

            var until = DateTime.UtcNow + most;
            Proposal? now = p;
            while (now?.Status is ProposalStatus.Pending or ProposalStatus.Running && DateTime.UtcNow < until)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                // Whoever loses access meanwhile gets nothing newer than when they asked.
                if (Plugin.Instance!.Configuration.Paused || _store.Token(token) is not { RevokedUtc: null, PausedUtc: null } t || t.ExpiresUtc <= DateTime.UtcNow)
                {
                    return p;
                }

                now = _store.Proposal(id);
            }

            return now;
        }
        finally
        {
            Waiting.AddOrUpdate(token, 0, (_, n) => n - 1);
        }
    }

    // ---------------- Checks ----------------

    [HttpGet("Checks")]
    [AgentScope]
    public object Checks() => new { Checks = CheckRunner.Names, Next = "GET /AgentAccess/Api/Checks/<name>, or /Checks/all" };

    /// <summary>
    /// Runs a ready-made check. It needs no scope or approval because it only reads and answers with an outcome and counts;
    /// what it found by name goes to History, for the administrator.
    /// </summary>
    [HttpGet("Checks/{name}")]
    [AgentScope]
    public async Task<IActionResult> RunCheck([FromRoute] string name)
    {
        name = name.Trim().ToLowerInvariant();
        if (name != CheckRunner.All && !CheckRunner.Names.ContainsKey(name))
        {
            return NotFound(AgentError.Make("not_found", "There's no check with that name.", next: "Use all, or one of: " + string.Join(", ", CheckRunner.Names.Keys)));
        }

        var t = Token;
        var found = await _checks.Run(name, ServerHealth.OwnAddress(HttpContext)).ConfigureAwait(false);
        var p = new Proposal
        {
            Kind = ProposalKind.Check,
            TokenId = t.Id,
            TokenName = t.Name,
            Title = "Check: " + name,
            Status = ProposalStatus.Done,
            FinishedUtc = DateTime.UtcNow,
            Result = string.Join("\n", found.Select(x => $"{(x.Ok ? "OK" : "ATTENTION")} {x.Name}: {x.Summary}")),
            AdminDetail = string.Join("\n\n", found.Where(x => x.Detail is not null).Select(x => $"{x.Name}\n{x.Detail}")) is { Length: > 0 } d ? d : null,
        };
        _store.AddCheck(p);
        return Ok(new { p.Id, Results = found.Select(x => new { Check = x.Name, Result = x.Ok ? "OK" : "ATTENTION", x.Summary }), Next = found.All(x => x.Ok) ? null : "Only the administrator sees the details. To ask for them: POST /AgentAccess/Api/Proposals/{Id}/ShareRequest { \"reason\": \"...\" }. If they agree, the text is in Shared in GET /AgentAccess/Api/Proposals/{Id}." });
    }

    /// <summary>
    /// Asks the administrator for the details of something finished. They see the text, can edit it, and decide. It works for a
    /// token that hides everything too, because nothing is sent that the administrator hasn't read.
    /// </summary>
    [HttpPost("Proposals/{id}/ShareRequest")]
    [AgentScope]
    public IActionResult AskForDetails([FromRoute] Guid id, [FromBody] ShareRequestBody body)
    {
        var t = Token;
        var config = Plugin.Instance!.Configuration;
        var about = _store.Proposal(id);
        if (about is null || about.TokenId != t.Id)
        {
            return NotFound(AgentError.Make("not_found", "No such proposal."));
        }

        if (about.Kind is ProposalKind.Scope or ProposalKind.Share || about.Status is not (ProposalStatus.Done or ProposalStatus.Failed))
        {
            return Conflict(AgentError.Make("conflict", "Details can only be asked for once a check or proposal has finished."));
        }

        if (about.Shared is not null)
        {
            return Conflict(AgentError.Make("conflict", "The administrator already shared details of this.", next: $"Read Shared in GET /AgentAccess/Api/Proposals/{id}."));
        }

        var reason = Clip(body.Reason, 4000);
        if (reason.Length < 20)
        {
            return BadRequest(AgentError.Make("invalid_request", "Give a reason: what you want to know and why, in at least a sentence. The administrator sees it on the card."));
        }

        if (_store.Proposals(t.Id).Any(p => p.Kind == ProposalKind.Share && p.Status == ProposalStatus.Pending && p.ShareOf == id))
        {
            return Conflict(AgentError.Make("conflict", "These details have already been asked for and the request is waiting."));
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, AgentError.Make("too_many", "Too many requests are waiting. Wait for the administrator, or cancel some."));
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Share,
            ShareOf = id,
            ThreadId = about.ThreadId,
            TokenId = t.Id,
            TokenName = t.Name,
            Title = Clip("Share details: " + about.Title, 200),
            Reason = reason,
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        _audit.Add(t.Name, t.Id, "ask-details", about.Title, "info", AgentAuthFilter.ClientAddress(HttpContext));
        return Ok(ForAgent(p));
    }

    // For a request to share details, the text is kept with what it is about, so taking it back works for both.
    private string? SharedWith(Proposal p) => p.Kind == ProposalKind.Share
        ? p.Status == ProposalStatus.Done && p.ShareOf is { } about ? _store.Proposal(about)?.Shared : null
        : p.Shared;

    [HttpDelete("Proposals/{id}")]
    [AgentScope(Proposes = true)]
    public IActionResult Cancel([FromRoute] Guid id)
    {
        var p = _store.Proposal(id);
        if (p is null || p.TokenId != Token.Id)
        {
            return NotFound(AgentError.Make("not_found", "No such proposal."));
        }

        var done = _store.Transition(id, ProposalStatus.Pending, x =>
        {
            x.Status = ProposalStatus.Cancelled;
            x.DecidedUtc = DateTime.UtcNow;
        });
        return done is null ? Conflict(AgentError.Make("conflict", "Only a pending proposal can be cancelled.")) : Ok(ForAgent(done));
    }

    [HttpPost("Proposals")]
    [AgentScope(Proposes = true)]
    public IActionResult Propose([FromBody] ProposalBody body)
    {
        var t = Token;
        var config = Plugin.Instance!.Configuration;
        var from = AgentAuthFilter.ClientAddress(HttpContext);

        if (string.IsNullOrWhiteSpace(body.Title))
        {
            return BadRequest(AgentError.Make("invalid_request", "Give the proposal a title: one line saying what it changes."));
        }

        if (Clip(body.Description, 4000).Length < 20)
        {
            return BadRequest(AgentError.Make("invalid_request", "Give a description: in plain words, what this runs and what it will change (at least a sentence)."));
        }

        if (Clip(body.Reason, 4000).Length < 20)
        {
            return BadRequest(AgentError.Make("invalid_request", "Give a reason: why this is needed, what problem it fixes or what task it is part of (at least a sentence)."));
        }

        var (thread, threadError) = OpenThread(t, body.ThreadId);
        if (threadError is not null)
        {
            return threadError;
        }

        if (body.SensitiveInfo is null)
        {
            return BadRequest(AgentError.Make("invalid_request", "List the sensitive information this needs or touches in sensitiveInfo (user accounts, hidden settings, file paths, logs, personal data...), or send [] if there is none. The administrator sees it on the card."));
        }

        if (body.RefreshTitles is not null)
        {
            return ProposeRefresh(t, config, from, body, thread);
        }

        if (body.RunJob is not null)
        {
            return ProposeJob(t, config, from, body, thread);
        }

        if (body.ChangeSettings is not null)
        {
            return ProposeSettings(t, config, from, body, thread);
        }

        var asked = body.Steps is { Count: > 0 }
            ? body.Steps
            : new List<StepBody> { new() { Description = body.Description, Method = body.Method, Path = body.Path, Body = body.Body } };
        var limit = config.StepLimit();
        if (asked.Count > limit)
        {
            return BadRequest(AgentError.Make("invalid_request", $"At most {limit} steps in one proposal.", AgentError.SettingsPage + " → Settings → Most steps in one proposal", new { steps = asked.Count }));
        }

        if (body.Test == true)
        {
            return ProposeTest(t, config, from, body, asked, thread);
        }

        if (asked.Any(x => (x.Checks?.Count ?? 0) > 0 || (x.Returns?.Count ?? 0) > 0) || body.Receives is { Count: > 0 })
        {
            return BadRequest(AgentError.Make("invalid_request", "checks, returns and receives only belong in a test. Add \"test\": true to make this a read-only test, or remove them."));
        }

        var restartAt = asked.FindIndex(x => ChangePolicy.IsRestart((x.Method ?? string.Empty).Trim().ToUpperInvariant(), (x.Path ?? string.Empty).Trim()));
        if (restartAt >= 0 && restartAt != asked.Count - 1)
        {
            return BadRequest(AgentError.Make("invalid_request", "Put the restart (POST /System/Restart) as the last step: steps after it would run while Jellyfin is down.", received: new { restartStep = restartAt + 1, steps = asked.Count }));
        }

        var steps = new List<ProposalStep>();
        var noticed = new List<string>();
        for (var i = 0; i < asked.Count; i++)
        {
            var a = asked[i];
            var label = asked.Count > 1 ? $"Step {i + 1}: " : string.Empty;
            var method = (a.Method ?? string.Empty).Trim().ToUpperInvariant();
            var path = (a.Path ?? string.Empty).Trim();
            var json = a.Body is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } b ? b.GetRawText() : string.Empty;
            if (asked.Count > 1 && string.IsNullOrWhiteSpace(a.Description))
            {
                return BadRequest(AgentError.Make("invalid_request", $"{label}give each step a description of what it does."));
            }

            var refusal = ChangePolicy.Refuse(method, path, json, config.ExtraBlockedPaths);
            if (refusal is null && ChangePolicy.IsLibraryOptions(path))
            {
                (refusal, json) = ChangePolicy.LibraryOptions(method, path, json);
                path = refusal is null ? ChangePolicy.LibraryOptionsPath : path;
            }

            var refusalCode = "proposal_blocked";
            string? refusalSetting = refusal is not null && refusal.Contains("Changes under", StringComparison.Ordinal)
                ? AgentError.SettingsPage + " → Settings → Also never allow proposals to these API paths (built-in blocks can't be removed)"
                : null;
            var codeRisk = refusal is null ? _reader.CodeRisk(method, path, json) : null;
            if (refusal is null && codeRisk is not null && !ServerReader.CodeChangeAllowed(config, method, path, codeRisk))
            {
                var install = codeRisk == ServerReader.UpdateRisk || (ServerReader.IsPluginInstall(method, path) && ServerReader.IsInstallRisk(codeRisk));
                refusal = codeRisk + " Proposals like this are turned off (Agent Access → Settings).";
                refusalCode = install ? "plugin_installs_disabled" : "code_changes_disabled";
                refusalSetting = install
                    ? AgentError.SettingsPage + " → Settings → Allow proposals that install or update plugins and change plugin repositories"
                    : AgentError.SettingsPage + " → Settings → Allow proposals that install plugins, add plugin repositories, change scripts, CSS or HTML…";
            }

            var harm = refusal is null ? ChangePolicy.Destructive(method, path, json) : null;
            if (refusal is null && harm is not null && !config.AllowDestructiveChanges)
            {
                refusal = harm + " Destructive proposals are turned off (Agent Access → Settings).";
                refusalCode = "destructive_changes_disabled";
                refusalSetting = AgentError.SettingsPage + " → Settings → Allow proposals that delete things…";
            }

            if (refusal is not null)
            {
                _audit.Add(t.Name, t.Id, "propose", $"{method} {path}: refused ({refusal})", "denied", from);
                return BadRequest(AgentError.Make(refusalCode, label + refusal, refusalSetting, new { step = i + 1, method, path }));
            }

            // Installs and repository changes get their own, more specific line below.
            if (codeRisk is not null && !(ServerReader.IsPluginInstall(method, path) && !ChangePolicy.Normalise(ChangePolicy.Split(path).Path).Equals("/System/Configuration", StringComparison.OrdinalIgnoreCase)))
            {
                noticed.Add(label + codeRisk);
            }

            var resetRisk = _reader.ResetLinkRisk(method, path, json);
            var folderRisk = _reader.CleanedFolderRisk(method, path, json);

            if (json.Contains("__REDACTED", StringComparison.Ordinal))
            {
                noticed.Add(label + "Reuses saved values that are hidden from the agent (passwords, keys, addresses). Your browser fills them in from the current settings; the agent never sees them.");
            }
            else if (json.Contains("[redacted", StringComparison.Ordinal))
            {
                noticed.Add(label + "Keeps a text with a hidden part, such as a server address in a link. Your browser puts the saved text back when you approve; the agent never sees it.");
            }

            var normal = ChangePolicy.Split(path).Path;
            if (normal.StartsWith("/Users", StringComparison.OrdinalIgnoreCase))
            {
                noticed.Add(label + "Changes a user account or its permissions.");
            }

            if (_reader.RepositoryChanges(method, path, json) is { } repoNote)
            {
                noticed.Add(label + repoNote);
            }

            if (_reader.TaskCall(method, path) is { } taskNote)
            {
                noticed.Add(label + taskNote);
            }

            if (ChangePolicy.Normalise(normal).StartsWith("/Packages/Installed/", StringComparison.OrdinalIgnoreCase))
            {
                var q = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(ChangePolicy.Split(path).Query is { Length: > 0 } qs ? "?" + qs.TrimStart('?') : string.Empty);
                // This line shows in the "noticed by Agent Access" box, so nothing the agent wrote goes in unchecked.
                if (q.TryGetValue("version", out var vv) && !System.Text.RegularExpressions.Regex.IsMatch(vv.ToString(), @"^[0-9A-Za-z.+\-]{1,40}$"))
                {
                    return BadRequest(AgentError.Make("invalid_request", label + "version must be a version number such as 1.2.3.0.", received: new { step = i + 1 }));
                }

                if (q.TryGetValue("repositoryUrl", out var rv) && !(Uri.TryCreate(rv.ToString(), UriKind.Absolute, out var ru) && (ru.Scheme == Uri.UriSchemeHttps || ru.Scheme == Uri.UriSchemeHttp) && rv.ToString().Length <= 500))
                {
                    return BadRequest(AgentError.Make("invalid_request", label + "repositoryUrl must be an http(s) address.", received: new { step = i + 1 }));
                }

                var version = q.ContainsKey("version") ? " version " + vv.ToString() : " (newest compatible version)";
                var repo = q.ContainsKey("repositoryUrl") ? " from " + rv.ToString() : " from the repositories already on the server";
                noticed.Add(label + "Installs or updates the plugin " + ChangePolicy.Normalise(normal)["/Packages/Installed/".Length..] + version + repo + ". It runs with full control of the server. Jellyfin must restart before it is used (Dashboard → Restart).");
            }

            steps.Add(new ProposalStep
            {
                Description = Clip(asked.Count > 1 ? a.Description : body.Description, 2000),
                Method = method,
                Path = path,
                Body = json,
                Warning = folderRisk is not null ? (codeRisk is not null ? "Runs new code or grants full control: " + codeRisk + " " : string.Empty) + folderRisk
                    : codeRisk is not null ? "Runs new code or grants full control: " + codeRisk + " Read the whole body below before approving."
                    : harm is not null ? "Destructive: " + harm
                    : resetRisk is not null ? resetRisk
                    : _reader.SensitiveRisk(method, path, json) is { } sensitive ? sensitive
                    : ChangePolicy.Warn(method, path),
            });
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, AgentError.Make("too_many", "Too many proposals are waiting. Wait for the administrator, or cancel some."));
        }

        if (steps.Any(x => Text.HadHidden(Uri.UnescapeDataString(x.Path)) || BodyHasHidden(ChangePolicy.Parse(x.Body))))
        {
            noticed.Add("A path or body contains invisible or direction-changing characters (shown as \\u escapes in the body below). They would be saved as they are, so check what the text really says.");
        }

        if (new[] { body.Title, body.Description, body.Reason }.Concat(body.SensitiveInfo).Concat(asked.Select(x => x.Description)).Any(Text.HadHidden))
        {
            noticed.Add("The agent's text contained invisible or direction-changing characters. They were removed, so what you see is what it says.");
        }

        var granted = t.Scopes.Where(kv => kv.Value is null || kv.Value > DateTime.UtcNow).Select(kv => kv.Key)
            .Where(k => Scopes.All.Any(s => s.Key == k && s.Sensitive)).ToList();
        if (granted.Count > 0)
        {
            noticed.Add("This token can currently read: " + string.Join(", ", granted.Select(k => Scopes.All.First(s => s.Key == k).Label.ToLowerInvariant())) + ".");
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Change,
            ThreadId = thread?.Id,
            TokenId = t.Id,
            TokenName = t.Name,
            Title = Clip(body.Title, 200),
            Description = Clip(body.Description, 4000),
            Reason = Clip(body.Reason, 4000),
            SensitiveInfo = body.SensitiveInfo.Select(x => Clip(x, 300)).Where(x => x.Length > 0).Take(20).ToList(),
            Noticed = noticed.Distinct().ToList(),
            Steps = steps,
            Method = steps[0].Method,
            Path = steps[0].Path,
            Body = steps[0].Body,
            Warning = steps.Select(x => x.Warning).FirstOrDefault(w => w is not null && w.StartsWith("Runs new code", StringComparison.Ordinal))
                ?? steps.Select(x => x.Warning).FirstOrDefault(w => w is not null),
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        var what = steps.Count > 1 ? $"{steps.Count} steps" : $"{p.Method} {ChangePolicy.Split(p.Path).Path}";
        _audit.Add(t.Name, t.Id, "propose", $"{what}: {p.Title}", "info", from);
        return Ok(ForAgent(p));
    }

    /// <summary>
    /// A test: read-only steps (GET) that the administrator approves like any proposal. The answers never reach the agent;
    /// only the outcome of each check and the values it asked for come back, redacted.
    /// </summary>
    private IActionResult ProposeTest(AgentToken t, PluginConfiguration config, string? from, ProposalBody body, List<StepBody> asked, AgentThread? thread)
    {
        var receives = (body.Receives ?? new List<string>()).Select(x => Clip(x, 300)).Where(x => x.Length > 0).Take(20).ToList();
        if (receives.Count == 0)
        {
            return BadRequest(AgentError.Make("invalid_request", "A test needs \"receives\": a list, in plain words, of what you will get back (for example \"whether the Account Requests plugin is active\" or \"how many errors are in today's log\"). The administrator sees it on the card."));
        }

        var steps = new List<ProposalStep>();
        for (var i = 0; i < asked.Count; i++)
        {
            var a = asked[i];
            var label = asked.Count > 1 ? $"Step {i + 1}: " : string.Empty;
            var path = (a.Path ?? string.Empty).Trim();
            if (asked.Count > 1 && string.IsNullOrWhiteSpace(a.Description))
            {
                return BadRequest(AgentError.Make("invalid_request", $"{label}give each step a description of what it asks Jellyfin and why."));
            }

            if (a.Body is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null })
            {
                return BadRequest(AgentError.Make("invalid_request", label + "a test step is a GET and has no body."));
            }

            var refusal = t.HideAll && a.Returns is { Count: > 0 } ? "This token hides everything, so a test can only have checks, not returns." : TestRunner.RefuseStep((a.Method ?? string.Empty).Trim(), path, config.ExtraBlockedPaths);
            if (refusal is null)
            {
                var checks = (a.Checks ?? new List<CheckBody>()).Where(c => c is not null).Select(c => new TestCheck { Path = (c.Path ?? string.Empty).Trim(), Op = (c.Op ?? string.Empty).Trim(), Value = CheckValue(c.Value) }).ToList();
                var returns = (a.Returns ?? new List<string>()).Select(x => (x ?? string.Empty).Trim()).ToList();
                refusal = TestRunner.RefuseQuestions(checks, returns);
                if (refusal is null)
                {
                    steps.Add(new ProposalStep
                    {
                        Description = Clip(string.IsNullOrWhiteSpace(a.Description) ? body.Description : a.Description, 2000),
                        Method = "GET",
                        Path = path,
                        Checks = checks,
                        Returns = returns,
                    });
                    continue;
                }
            }

            _audit.Add(t.Name, t.Id, "propose", $"test GET {path}: refused ({refusal})", "denied", from);
            return BadRequest(AgentError.Make("test_refused", label + refusal, null, new { step = i + 1, path }));
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, AgentError.Make("too_many", "Too many proposals are waiting. Wait for the administrator, or cancel some."));
        }

        var noticed = new List<string> { "Test: only reads. Nothing on the server is changed, and the full answers are not sent to the agent." };
        if (new[] { body.Title, body.Description, body.Reason }.Concat(body.SensitiveInfo ?? new List<string>()).Concat(body.Receives ?? new List<string>()).Concat(asked.Select(x => x.Description)).Any(Text.HadHidden))
        {
            noticed.Add("The agent's text contained invisible or direction-changing characters. They were removed, so what you see is what it says.");
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Change,
            IsTest = true,
            ThreadId = thread?.Id,
            TokenId = t.Id,
            TokenName = t.Name,
            Title = Clip(body.Title, 200),
            Description = Clip(body.Description, 4000),
            Reason = Clip(body.Reason, 4000),
            SensitiveInfo = (body.SensitiveInfo ?? new List<string>()).Select(x => Clip(x, 300)).Where(x => x.Length > 0).Take(20).ToList(),
            Receives = receives,
            Noticed = noticed,
            Steps = steps,
            Method = "GET",
            Path = steps[0].Path,
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        _audit.Add(t.Name, t.Id, "propose", $"test, GET {string.Join(", GET ", steps.Select(x => ChangePolicy.Split(x.Path).Path))}: {p.Title}", "info", from);
        return Ok(ForAgent(p));
    }

    /// <summary>
    /// A title refresh: the agent names a library, the server finds the shows. Nothing about them is in the answer, not even
    /// how many there are until the administrator approves.
    /// </summary>
    private IActionResult ProposeRefresh(AgentToken t, PluginConfiguration config, string? from, ProposalBody body, AgentThread? thread)
    {
        IActionResult Bad(string error, object? received = null) => BadRequest(AgentError.Make("invalid_request", error, received: received));

        if (body.Test == true || body.Steps is { Count: > 0 } || !string.IsNullOrWhiteSpace(body.Method) || !string.IsNullOrWhiteSpace(body.Path) || body.Receives is { Count: > 0 })
        {
            return Bad("refreshTitles is a proposal of its own: leave out test, steps, method, path and receives.");
        }

        var r = body.RefreshTitles!;
        if (_refresher.FindLibrary(r.Library ?? string.Empty) is not { } library)
        {
            return Bad("No library has that name or id. GET /AgentAccess/Api/Libraries lists them.", new { library = Clip(r.Library, 100) });
        }

        // A time without a zone could be hours off, so it isn't guessed.
        if (!System.Text.RegularExpressions.Regex.IsMatch(r.StopAt ?? string.Empty, @"^\d{4}-\d\d-\d\dT\d\d:\d\d(:\d\d(\.\d+)?)?(Z|[+\-]\d\d:\d\d)$")
            || !DateTimeOffset.TryParse(r.StopAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var stopAt)
            || stopAt <= DateTimeOffset.UtcNow || stopAt > DateTimeOffset.UtcNow.AddDays(7))
        {
            return Bad("Give stopAt: a time within the next 7 days, with its time zone, such as 2026-01-31T01:30:00-05:00.", new { stopAt = Clip(r.StopAt, 60) });
        }

        if (r.BatchSize is < 1 or > TitleRefresher.MaxBatch || r.PauseSeconds is < 0 or > TitleRefresher.MaxPauseSeconds)
        {
            return Bad($"batchSize must be 1 to {TitleRefresher.MaxBatch} and pauseSeconds 0 to {TitleRefresher.MaxPauseSeconds}.");
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, AgentError.Make("too_many", "Too many proposals are waiting. Wait for the administrator, or cancel some."));
        }

        var ignore = (r.IgnoreErrorsFrom ?? new List<string>()).Select(x => Clip(x, 60)).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
        var noticed = new List<string> { "The agent gets counts only: no titles, ids or paths." };
        if (new[] { body.Title, body.Description, body.Reason }.Concat(body.SensitiveInfo!).Concat(r.IgnoreErrorsFrom ?? new List<string>()).Any(Text.HadHidden))
        {
            noticed.Add("The agent's text contained invisible or direction-changing characters. They were removed, so what you see is what it says.");
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Change,
            ThreadId = thread?.Id,
            TokenId = t.Id,
            TokenName = t.Name,
            Title = Clip(body.Title, 200),
            Description = Clip(body.Description, 4000),
            Reason = Clip(body.Reason, 4000),
            SensitiveInfo = body.SensitiveInfo!.Select(x => Clip(x, 300)).Where(x => x.Length > 0).Take(20).ToList(),
            Noticed = noticed,
            Warning = "Replaces all metadata of the shows you tick: tags, titles and other details you edited by hand are removed unless the metadata sites supply them. Descriptions that come back empty are put back. This can't be undone.",
            Refresh = new TitleRefresh
            {
                LibraryId = library.Id,
                Library = library.Name,
                StopAtUtc = stopAt.UtcDateTime,
                BatchSize = r.BatchSize ?? 5,
                PauseSeconds = r.PauseSeconds ?? 30,
                IgnoreErrorsFrom = ignore,
            },
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        _audit.Add(t.Name, t.Id, "propose", $"title refresh in {library.Name}: {p.Title}", "info", from);
        return Ok(ForAgent(p));
    }

    /// <summary>
    /// Settings to change by name. Every refusal here depends only on what the agent sent and what is installed, never on the
    /// current values; those are only on the administrator's card.
    /// </summary>
    private IActionResult ProposeSettings(AgentToken t, PluginConfiguration config, string? from, ProposalBody body, AgentThread? thread)
    {
        var asked = body.ChangeSettings!;
        if (body.Test == true || body.RefreshTitles is not null || body.Steps is { Count: > 0 } || !string.IsNullOrWhiteSpace(body.Method) || !string.IsNullOrWhiteSpace(body.Path) || body.Receives is { Count: > 0 })
        {
            return BadRequest(AgentError.Make("invalid_request", "changeSettings is a proposal of its own: leave out test, steps, method, path, receives and refreshTitles."));
        }

        var limit = config.StepLimit();
        if (asked.Count == 0 || asked.Count > limit || asked.Any(x => x is null))
        {
            return BadRequest(AgentError.Make("invalid_request", $"Send 1 to {limit} settings in one proposal.", AgentError.SettingsPage + " → Settings → Most steps in one proposal", new { settings = asked.Count }));
        }

        if (!t.HideAll && !t.HasScope(Scopes.Tasks) && asked.Any(x => string.Equals(x.Area?.Trim(), SettingsRunner.Tasks, StringComparison.OrdinalIgnoreCase)))
        {
            return StatusCode(403, AgentError.Make("scope_missing", "Changing when a task runs needs the tasks scope.", next: "Ask with POST /AgentAccess/Api/ScopeRequests {\"scope\":\"tasks\",\"reason\":\"...\"}"));
        }

        if (!t.HideAll && !t.HasScope(Scopes.Plugins) && asked.Any(x => string.Equals(x.Area?.Trim(), SettingsRunner.PluginArea, StringComparison.OrdinalIgnoreCase)))
        {
            return StatusCode(403, AgentError.Make("scope_missing", "Changing plugin settings needs the plugins scope.", next: "Ask with POST /AgentAccess/Api/ScopeRequests {\"scope\":\"plugins\",\"reason\":\"...\"}"));
        }

        var (items, code, error) = _settings.Check(asked.Select(x => (x.Area, x.Target, x.Setting, x.Value)).ToList(), config, t.HasScope(Scopes.Users));
        if (items is null)
        {
            _audit.Add(t.Name, t.Id, "propose", $"settings: refused ({error})", "denied", from);
            return BadRequest(AgentError.Make(code!, error!, code switch
            {
                "code_changes_disabled" => AgentError.SettingsPage + " → Settings → Allow proposals that install plugins, add plugin repositories, change scripts, CSS or HTML…",
                "destructive_changes_disabled" => AgentError.SettingsPage + " → Settings → Allow proposals that delete things…",
                _ => null,
            }));
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, AgentError.Make("too_many", "Too many proposals are waiting. Wait for the administrator, or cancel some."));
        }

        var noticed = new List<string> { "The agent doesn't get the current values, only whether the change and the checks worked." };
        if (new[] { body.Title, body.Description, body.Reason }.Concat(body.SensitiveInfo!).Any(Text.HadHidden))
        {
            noticed.Add("The agent's text contained invisible or direction-changing characters. They were removed, so what you see is what it says.");
        }

        if (items.Any(x => BodyHasHidden(System.Text.Json.Nodes.JsonNode.Parse(x.Value))))
        {
            noticed.Add("A new value contains invisible or direction-changing characters. They're shown as codes on the card.");
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Change,
            ThreadId = thread?.Id,
            TokenId = t.Id,
            TokenName = t.Name,
            Title = Clip(body.Title, 200),
            Description = Clip(body.Description, 4000),
            Reason = Clip(body.Reason, 4000),
            SensitiveInfo = body.SensitiveInfo!.Select(x => Clip(x, 300)).Where(x => x.Length > 0).Take(20).ToList(),
            Noticed = noticed,
            Settings = new SettingsChange { Items = items },
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        _audit.Add(t.Name, t.Id, "propose", $"settings {string.Join(", ", items.Select(x => (x.Target ?? x.Area) + ": " + x.Setting))}: {p.Title}", "info", from);
        return Ok(ForAgent(p));
    }

    /// <summary>A scan, a metadata fill-in or a scheduled task, which the server runs after approval.</summary>
    private IActionResult ProposeJob(AgentToken t, PluginConfiguration config, string? from, ProposalBody body, AgentThread? thread)
    {
        IActionResult Bad(string error, string code = "invalid_request") => BadRequest(AgentError.Make(code, error));

        if (body.Test == true || body.ChangeSettings is not null || body.Steps is { Count: > 0 } || !string.IsNullOrWhiteSpace(body.Method) || !string.IsNullOrWhiteSpace(body.Path) || body.Receives is { Count: > 0 })
        {
            return Bad("runJob is a proposal of its own: leave out test, steps, method, path, receives and changeSettings.");
        }

        var r = body.RunJob!;
        var hours = r.MaxHours ?? JobRunner.DefaultHours;
        if (hours is < 1 or > JobRunner.MostHours)
        {
            return Bad($"maxHours must be 1 to {JobRunner.MostHours}.");
        }

        var needed = r.Job == JobRunner.RunTask ? Scopes.Tasks : Scopes.Libraries;
        if (!t.HideAll && !t.HasScope(needed))
        {
            return StatusCode(403, AgentError.Make("scope_missing", $"This job needs the {needed} scope.", next: $"Ask with POST /AgentAccess/Api/ScopeRequests {{\"scope\":\"{needed}\",\"reason\":\"...\"}}"));
        }

        var job = new LongJob
        {
            Kind = (r.Job ?? string.Empty).Trim(),
            Target = Clip(r.Target, 200),
            MaxHours = hours,
            IgnoreErrorsFrom = (r.IgnoreErrorsFrom ?? new List<string>()).Select(x => Clip(x, 60)).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList(),
        };
        if (_jobs.Prepare(job, config.ExtraBlockedPaths) is { } refusal)
        {
            _audit.Add(t.Name, t.Id, "propose", $"job: refused ({refusal})", "denied", from);
            return Bad(refusal);
        }

        if (_reader.JobRisk(job) is { } jobRisk && !ServerReader.CodeChangeAllowed(config, "POST", string.Empty, jobRisk))
        {
            _audit.Add(t.Name, t.Id, "propose", $"job: refused ({jobRisk})", "denied", from);
            return BadRequest(AgentError.Make("plugin_installs_disabled", jobRisk + " Proposals like this are turned off (Agent Access → Settings).",
                AgentError.SettingsPage + " → Settings → Allow proposals that install or update plugins and change plugin repositories"));
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, AgentError.Make("too_many", "Too many proposals are waiting. Wait for the administrator, or cancel some."));
        }

        var noticed = new List<string> { "The agent gets the outcome and counts only." };
        if (new[] { body.Title, body.Description, body.Reason }.Concat(body.SensitiveInfo!).Any(Text.HadHidden))
        {
            noticed.Add("The agent's text contained invisible or direction-changing characters. They were removed, so what you see is what it says.");
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Change,
            ThreadId = thread?.Id,
            TokenId = t.Id,
            TokenName = t.Name,
            Title = Clip(body.Title, 200),
            Description = Clip(body.Description, 4000),
            Reason = Clip(body.Reason, 4000),
            SensitiveInfo = body.SensitiveInfo!.Select(x => Clip(x, 300)).Where(x => x.Length > 0).Take(20).ToList(),
            Noticed = noticed,
            Job = job,
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        _audit.Add(t.Name, t.Id, "propose", $"{job.Kind} {job.Target}: {p.Title}", "info", from);
        return Ok(ForAgent(p));
    }

    // ---------------- Threads ----------------

    [HttpGet("Threads")]
    [AgentScope]
    public object MyThreads() => _store.Threads(Token.Id).Take(100).Select(x => ThreadForAgent(x, false));

    [HttpGet("Threads/{id}")]
    [AgentScope]
    public IActionResult MyThread([FromRoute] Guid id)
    {
        var x = _store.Thread(id);
        return x is null || x.TokenId != Token.Id ? NotFound(AgentError.Make("not_found", "No such thread.")) : Ok(ThreadForAgent(x, true));
    }

    [HttpPost("Threads")]
    [AgentScope]
    public IActionResult StartThread([FromBody] ThreadBody body)
    {
        var t = Token;
        var title = Clip(body.Title, 120);
        var goal = Clip(body.Goal, 4000);
        if (title.Length < 3)
        {
            return BadRequest(AgentError.Make("invalid_request", "Give the thread a short title, such as \"Fix slow HEVC transcoding\"."));
        }

        if (goal.Length < 20)
        {
            return BadRequest(AgentError.Make("invalid_request", "Give the goal: what this piece of work is for, in at least a sentence."));
        }

        if (_store.OpenThreadCount(t.Id) >= 20)
        {
            return StatusCode(429, AgentError.Make("too_many", "20 threads are already open. Close finished ones first."));
        }

        var thread = new AgentThread { TokenId = t.Id, TokenName = t.Name, Title = title, Goal = goal };
        _store.AddThread(thread);
        _audit.Add(t.Name, t.Id, "start-thread", title, "info", AgentAuthFilter.ClientAddress(HttpContext));
        return Ok(ThreadForAgent(thread, true));
    }

    [HttpPost("Threads/{id}/Updates")]
    [AgentScope]
    public IActionResult PostUpdate([FromRoute] Guid id, [FromBody] ThreadUpdateBody body)
    {
        var t = Token;
        var text = Clip(body.Text, 4000);
        if (text.Length == 0)
        {
            return BadRequest(AgentError.Make("invalid_request", "Write the update in text."));
        }

        var x = _store.Thread(id);
        if (x is null || x.TokenId != t.Id)
        {
            return NotFound(AgentError.Make("not_found", "No such thread."));
        }

        if (x.Status != ThreadStatus.Open)
        {
            return Conflict(AgentError.Make("conflict", "This thread is closed. Start a new one."));
        }

        // Keeps a flood of updates from burying the administrator's view.
        if (x.Updates.Count(u => u.From == "agent" && u.Utc > DateTime.UtcNow.AddHours(-1)) >= 30)
        {
            return StatusCode(429, AgentError.Make("too_many", "At most 30 updates an hour per thread."));
        }

        var updated = _store.UpdateThread(id, y =>
        {
            y.Updates.Add(new ThreadUpdate { From = "agent", Text = text });
            return true;
        });
        return Ok(ThreadForAgent(updated!, true));
    }

    [HttpPost("Threads/{id}/Close")]
    [AgentScope]
    public IActionResult CloseMyThread([FromRoute] Guid id, [FromBody] ThreadUpdateBody? body)
    {
        var t = Token;
        var x = _store.Thread(id);
        if (x is null || x.TokenId != t.Id)
        {
            return NotFound(AgentError.Make("not_found", "No such thread."));
        }

        var removed = _store.CloseThread(id, "agent", Clip(body?.Text, 4000));
        if (removed is null)
        {
            return Conflict(AgentError.Make("conflict", "This thread is already closed."));
        }

        _audit.Add(t.Name, t.Id, "close-thread", x.Title + (removed.Count > 0 ? "; ended scopes " + string.Join(", ", removed) : string.Empty), "info", AgentAuthFilter.ClientAddress(HttpContext));
        return Ok(ThreadForAgent(_store.Thread(id)!, true));
    }

    private (AgentThread? Thread, IActionResult? Error) OpenThread(AgentToken t, Guid? id)
    {
        if (id is null)
        {
            return (null, null);
        }

        var x = _store.Thread(id.Value);
        if (x is null || x.TokenId != t.Id)
        {
            return (null, NotFound(AgentError.Make("not_found", "No such thread.")));
        }

        return x.Status == ThreadStatus.Open ? (x, null) : (null, Conflict(AgentError.Make("conflict", "That thread is closed. Start a new one.")));
    }

    private object ThreadForAgent(AgentThread x, bool full) => new
    {
        x.Id,
        x.Title,
        x.Goal,
        Status = x.Status.ToString(),
        x.CreatedUtc,
        x.UpdatedUtc,
        x.ClosedUtc,
        Updates = full ? x.Updates.Select(u => new { u.Utc, From = u.From == "agent" ? "agent" : "administrator", u.Text }) : null,
        Proposals = full ? _store.Proposals(x.TokenId).Where(p => p.ThreadId == x.Id).Select(p => new { p.Id, Kind = p.Kind.ToString(), p.Title, Status = p.Status.ToString(), p.Note }) : null,
        ScopesForThread = _store.Token(x.TokenId)?.ScopeThreads.Where(kv => kv.Value == x.Id).Select(kv => kv.Key),
    };

    [HttpPost("ScopeRequests")]
    [AgentScope]
    public IActionResult AskForScope([FromBody] ScopeRequestBody body)
    {
        var t = Token;
        var config = Plugin.Instance!.Configuration;
        if (t.HideAll)
        {
            return StatusCode(403, AgentError.Make("everything_hidden", "This token is set to hide everything, so it can't be allowed to read more.", AgentError.SettingsPage + " → Tokens → Edit → Hide everything", next: "Ask for the details of a finished check or proposal with POST /AgentAccess/Api/Proposals/{id}/ShareRequest {\"reason\":\"...\"}."));
        }

        if (!string.IsNullOrWhiteSpace(body.PluginId) || string.Equals(body.Scope, "plugin-settings", StringComparison.OrdinalIgnoreCase))
        {
            return AskForPluginSettings(t, body);
        }

        var scope = Scopes.Find(body.Scope ?? string.Empty);
        if (scope is null)
        {
            return BadRequest(AgentError.Make("unknown_scope", "Unknown scope.", received: new { scope = body.Scope }, next: "Use one of: " + string.Join(", ", Scopes.All.Select(x => x.Key)) + ". To read one plugin's settings, send pluginId instead of scope."));
        }

        if (t.HasScope(scope.Key))
        {
            return BadRequest(AgentError.Make("invalid_request", "This token already has that scope."));
        }

        if (Clip(body.Reason, 4000).Length < 20)
        {
            return BadRequest(AgentError.Make("invalid_request", "Give a reason: what you need to read and why, in at least a sentence. The administrator sees it on the card."));
        }

        var (thread, threadError) = OpenThread(t, body.ThreadId);
        if (threadError is not null)
        {
            return threadError;
        }

        if (_store.Proposals(t.Id).Any(p => p.Kind == ProposalKind.Scope && p.Status == ProposalStatus.Pending && p.Scope == scope.Key))
        {
            return Conflict(AgentError.Make("conflict", "That scope has already been asked for and is waiting."));
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, AgentError.Make("too_many", "Too many requests are waiting. Wait for the administrator, or cancel some."));
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Scope,
            ThreadId = thread?.Id,
            TokenId = t.Id,
            TokenName = t.Name,
            Scope = scope.Key,
            Hours = Math.Clamp(body.Hours ?? 1, 0, 24 * 90),
            Title = "Allow reading: " + scope.Label,
            Reason = Clip(body.Reason, 4000),
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        _audit.Add(t.Name, t.Id, "ask-scope", $"{scope.Key} for {(p.Hours == 0 ? "the token's lifetime" : p.Hours + " h")}", "info", AgentAuthFilter.ClientAddress(HttpContext));
        return Ok(ForAgent(p));
    }

    /// <summary>Anything under AgentAccess/Api that isn't an endpoint.</summary>
    [AcceptVerbs("GET", "POST", "PUT", "DELETE", "PATCH", Route = "{*rest}", Order = int.MaxValue)]
    [AgentScope]
    public IActionResult Unknown([FromRoute] string? rest) =>
        NotFound(AgentError.Make(
            "unknown_endpoint",
            "There's no such endpoint.",
            received: new { method = Request.Method, path = "/AgentAccess/Api/" + rest },
            next: "GET /AgentAccess/Api/Help lists every endpoint, the scope it needs and the id formats it accepts."));

    /// <summary>Asks the administrator to tick one plugin as readable (it applies to every token with the Settings scope).</summary>
    private IActionResult AskForPluginSettings(AgentToken t, ScopeRequestBody body)
    {
        var config = Plugin.Instance!.Configuration;
        var match = _reader.FindPlugin(body.PluginId ?? string.Empty);
        if (match is null)
        {
            return NotFound(AgentError.Make("plugin_not_found", "No installed plugin has that id or name.", received: new { raw = body.PluginId }, next: "Send pluginId from GET /AgentAccess/Api/Me → PluginSettings."));
        }

        var access = _reader.PluginAccess(t).First(a => a.Id == match.Value.Id);
        if (access.Code is "plugin_settings_this_plugin" or "plugin_has_no_settings" or "readable")
        {
            return BadRequest(AgentError.Make(access.Code, access.Code == "readable" ? "That plugin's settings are already readable." : access.Reason, received: new { matchedId = match.Value.Id.ToString("D"), matchedName = match.Value.Name }));
        }

        if (Clip(body.Reason, 4000).Length < 20)
        {
            return BadRequest(AgentError.Make("invalid_request", "Give a reason: why you need this plugin's settings, in at least a sentence. The administrator sees it on the card."));
        }

        var (thread, threadError) = OpenThread(t, body.ThreadId);
        if (threadError is not null)
        {
            return threadError;
        }

        var key = "plugin-settings:" + match.Value.Id.ToString("N");
        if (_store.Proposals(t.Id).Any(p => p.Kind == ProposalKind.Scope && p.Status == ProposalStatus.Pending && p.Scope == key))
        {
            return Conflict(AgentError.Make("conflict", "That has already been asked for and is waiting."));
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, AgentError.Make("too_many", "Too many requests are waiting. Wait for the administrator, or cancel some."));
        }

        var p = new Proposal
        {
            Kind = ProposalKind.Scope,
            ThreadId = thread?.Id,
            TokenId = t.Id,
            TokenName = t.Name,
            Scope = key,
            Title = "Allow reading settings: " + match.Value.Name,
            Reason = Clip(body.Reason, 4000),
            ExpiresUtc = DateTime.UtcNow.AddHours(Math.Clamp(config.ProposalExpiryHours, 1, 24 * 30)),
        };
        _store.AddProposal(p);
        _audit.Add(t.Name, t.Id, "ask-plugin-settings", match.Value.Name, "info", AgentAuthFilter.ClientAddress(HttpContext));
        return Ok(ForAgent(p));
    }

    /// <summary>For a token that hides everything: the outcome, without anything Jellyfin answered.</summary>
    private Dictionary<string, object> Short(Proposal p)
    {
        var steps = p.Kind == ProposalKind.Change && p.Refresh is null && p.Settings is null && p.Job is null ? p.AllSteps() : null;
        var ran = steps?.Any(x => x.ResultStatus is not null) == true;
        var failed = steps?.ToList().FindIndex(x => x.ResultStatus is < 200 or >= 300) ?? -1;
        var all = new (string Name, object? Value)[]
        {
            ("Id", p.Id),
            ("Status", p.Status.ToString()),
            ("Title", p.Title),
            ("Result", p.IsTest || steps is null ? p.Result
                : !ran || p.Status is not (ProposalStatus.Done or ProposalStatus.Failed) ? null
                : p.Status == ProposalStatus.Done ? "Done." : failed >= 0 ? $"Step {failed + 1} failed (answer {steps[failed].ResultStatus})." : "Failed."),
            ("Checks", p.Settings is { Checks.Count: > 0 } s ? Lines(s.Checks) : p.Job is { Checks.Count: > 0 } j ? Lines(j.Checks) : p.IsTest ? steps!.SelectMany(x => x.CheckResults ?? new List<string>()).ToList() : null),
            ("Percent", p.Status == ProposalStatus.Running ? p.Job?.Percent : null),
            ("Progress", p.Status == ProposalStatus.Running && p.Refresh is { } r ? $"{r.Refreshed} of {r.Chosen} shows" : null),
            ("RestartNeeded", p.Settings?.RestartNeeded == true ? true : null),
            ("Undone", p.Settings?.UndoneUtc is not null ? true : null),
            ("Note", p.Note),
            ("Shared", SharedWith(p)),
        };
        return all.Where(x => x.Value is not null).ToDictionary(x => x.Name, x => x.Value!);
    }

    private static List<string> Lines(List<CheckLine> checks) => checks.Select(x => (x.Passed switch { true => "PASS ", false => "FAIL ", null => "NOT CHECKED " }) + x.Name).ToList();

    private object ForAgent(Proposal p) => Token.HideAll ? Short(p) : new
    {
        p.Id,
        p.ThreadId,
        Kind = p.Kind.ToString(),
        Status = p.Status.ToString(),
        p.Title,
        p.Description,
        p.Reason,
        p.SensitiveInfo,
        p.Method,
        p.Path,
        p.IsTest,
        Receives = p.IsTest ? p.Receives : null,
        p.Refresh,
        Settings = p.Settings is null ? null : new
        {
            Items = p.Settings.Items.Select(x => new { x.Area, x.Target, x.Setting, Value = System.Text.Json.Nodes.JsonNode.Parse(x.Value) }),
            Checks = Lines(p.Settings.Checks),
            p.Settings.KeepUntilUtc,
            p.Settings.RestartNeeded,
            Undone = p.Settings.UndoneUtc is not null,
        },
        Job = p.Job is null ? null : new { p.Job.Kind, p.Job.Target, p.Job.StopAtUtc, p.Job.Percent, p.Job.Done, p.Job.Total, p.Job.SiteErrors, Checks = Lines(p.Job.Checks) },
        p.ShareOf,
        Shared = SharedWith(p),
        Steps = p.Kind == ProposalKind.Change && p.Refresh is null && p.Settings is null && p.Job is null ? p.AllSteps().Select(x => new { x.Description, x.Method, x.Path, x.ResultStatus, x.Result, Checks = p.IsTest ? x.Checks : null, Returns = p.IsTest ? x.Returns : null, CheckResults = p.IsTest ? x.CheckResults : null, Returned = p.IsTest ? x.Returned : null }) : null,
        p.Scope,
        p.Hours,
        p.CreatedUtc,
        p.ExpiresUtc,
        p.DecidedUtc,
        p.Note,
        p.ResultStatus,
        p.Result,
        p.FinishedUtc,
    };

    private ContentResult Json(System.Text.Json.Nodes.JsonNode? node) =>
        Content(node?.ToJsonString() ?? "null", "application/json; charset=utf-8");

    private static string Clip(string? s, int max) => Text.Clean(s, max);

    // Not clipped: a shortened value would be a different question, so one that is too long is refused.
    private static string? CheckValue(JsonElement? v) => v is not { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } e
        ? null
        : Text.Clean(e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText(), 1000);

    private static bool BodyHasHidden(System.Text.Json.Nodes.JsonNode? n) => n switch
    {
        System.Text.Json.Nodes.JsonObject o => o.Any(kv => Text.HadHidden(kv.Key) || BodyHasHidden(kv.Value)),
        System.Text.Json.Nodes.JsonArray a => a.Any(BodyHasHidden),
        System.Text.Json.Nodes.JsonValue v => v.TryGetValue<string>(out var str) && Text.HadHidden(str),
        _ => false,
    };

    public class ProposalBody
    {
        public string? Title { get; set; }

        public string? Reason { get; set; }

        public string? Description { get; set; }

        public List<string>? SensitiveInfo { get; set; }

        public List<StepBody>? Steps { get; set; }

        /// <summary>True for a read-only test (GET steps with checks and returns).</summary>
        public bool? Test { get; set; }

        /// <summary>Instead of steps: refresh the shows in a library whose titles are in Japanese, Chinese or Korean characters.</summary>
        public RefreshBody? RefreshTitles { get; set; }

        /// <summary>Instead of steps: settings to change by name.</summary>
        public List<SettingBody>? ChangeSettings { get; set; }

        /// <summary>Instead of steps: long work the server runs, such as a library scan.</summary>
        public JobBody? RunJob { get; set; }

        /// <summary>For a test: what will be sent back, in plain words.</summary>
        public List<string>? Receives { get; set; }

        public Guid? ThreadId { get; set; }

        public string? Method { get; set; }

        public string? Path { get; set; }

        public JsonElement? Body { get; set; }
    }

    public class SettingBody
    {
        /// <summary>server, a section such as encoding, library or plugin.</summary>
        public string? Area { get; set; }

        /// <summary>The library's or plugin's name.</summary>
        public string? Target { get; set; }

        public string? Setting { get; set; }

        /// <summary>Undefined when it was left out, which is not the same as null.</summary>
        public JsonElement Value { get; set; }
    }

    public class JobBody
    {
        public string? Job { get; set; }

        /// <summary>The library's or task's name.</summary>
        public string? Target { get; set; }

        public int? MaxHours { get; set; }

        public List<string>? IgnoreErrorsFrom { get; set; }
    }

    public class RefreshBody
    {
        /// <summary>The library's name or id.</summary>
        public string? Library { get; set; }

        /// <summary>When to stop, with a time zone.</summary>
        public string? StopAt { get; set; }

        public int? BatchSize { get; set; }

        public int? PauseSeconds { get; set; }

        public List<string>? IgnoreErrorsFrom { get; set; }
    }

    public class StepBody
    {
        public string? Description { get; set; }

        public string? Method { get; set; }

        public string? Path { get; set; }

        public JsonElement? Body { get; set; }

        /// <summary>Test steps only: yes/no questions about the answer.</summary>
        public List<CheckBody>? Checks { get; set; }

        /// <summary>Test steps only: JSON paths whose values are sent back (redacted).</summary>
        public List<string>? Returns { get; set; }
    }

    public class CheckBody
    {
        public string? Path { get; set; }

        public string? Op { get; set; }

        /// <summary>Text, a number or true/false.</summary>
        public JsonElement? Value { get; set; }
    }

    public class ThreadBody
    {
        public string? Title { get; set; }

        public string? Goal { get; set; }
    }

    public class ThreadUpdateBody
    {
        public string? Text { get; set; }
    }

    public class ShareRequestBody
    {
        public string? Reason { get; set; }
    }

    public class ScopeRequestBody
    {
        public string? Scope { get; set; }

        public string? Reason { get; set; }

        /// <summary>How long, in hours. 0 = until the token expires. Default 1.</summary>
        public int? Hours { get; set; }

        /// <summary>Instead of a scope: ask for one plugin's settings to be readable (id in any format, or its name).</summary>
        public string? PluginId { get; set; }

        /// <summary>Ask for it for one thread only: it ends when the thread is closed.</summary>
        public Guid? ThreadId { get; set; }
    }
}
