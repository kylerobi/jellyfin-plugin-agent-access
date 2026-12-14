using System.ComponentModel.DataAnnotations;
using System.Text.Json;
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

    public AgentApiController(ServerReader reader, AccessStore store, AuditLog audit)
    {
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
        return new
        {
            t.Name,
            t.ExpiresUtc,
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
        };
    }

    /// <summary>How to use this API.</summary>
    [HttpGet("Help")]
    [AgentScope]
    public object Help() => new
    {
        About = "Read-mostly access to this Jellyfin server. Reads are limited to the scopes the administrator allowed for your token; secrets, emails and IP addresses are always blanked out. You can't change anything directly: propose a change and the administrator approves or rejects it in the Dashboard.",
        Auth = "Send the token in the X-Agent-Token header on every request. Never put it in a URL, a file you share, or a message.",
        Read = new[]
        {
            "GET /AgentAccess/Api/Me",
            "GET /AgentAccess/Api/System                         (system)",
            "GET /AgentAccess/Api/Plugins                        (plugins)",
            "GET /AgentAccess/Api/Tasks                          (tasks)",
            "GET /AgentAccess/Api/Libraries                      (libraries)",
            "GET /AgentAccess/Api/Items?search=&type=&libraryId=&missingPrimary=true&start=0&limit=50   (items)",
            "GET /AgentAccess/Api/Logs                           (logs)",
            "GET /AgentAccess/Api/Logs/{fileName}?tail=500&contains=error   (logs)",
            "GET /AgentAccess/Api/Activity?start=0&limit=100&since=2026-01-01T00:00:00Z   (activity)",
            "GET /AgentAccess/Api/Sessions                       (sessions)",
            "GET /AgentAccess/Api/Users                          (users)",
            "GET /AgentAccess/Api/Config/Server                  (config)",
            "GET /AgentAccess/Api/Config/Server/Keys             (config)",
            "GET /AgentAccess/Api/Config/Server/{key}            (config, e.g. encoding, network, branding)",
            "GET /AgentAccess/Api/Config/Plugins/{pluginId}      (config)",
        },
        Propose = new[]
        {
            "POST /AgentAccess/Api/Proposals  { \"title\": \"...\", \"description\": \"what this runs\", \"reason\": \"why\", \"sensitiveInfo\": [\"...\"] or [], \"method\": \"POST\", \"path\": \"/ScheduledTasks/Running/{taskId}\", \"body\": { ... } }",
            "Several calls in one proposal: replace method/path/body with \"steps\": [ { \"description\": \"...\", \"method\": \"POST\", \"path\": \"...\", \"body\": { ... } }, ... ] (at most 10). They run in order and stop at the first failure.",
            "POST /AgentAccess/Api/ScopeRequests  { \"scope\": \"logs\", \"reason\": \"...\", \"hours\": 1 }",
            "GET /AgentAccess/Api/Proposals, GET /AgentAccess/Api/Proposals/{id}, DELETE /AgentAccess/Api/Proposals/{id} (cancel while pending)",
            "Threads group one piece of work: POST /AgentAccess/Api/Threads { \"title\": \"...\", \"goal\": \"...\" }; then pass \"threadId\" in proposals and scope requests; POST /Threads/{id}/Updates { \"text\": \"...\" } to keep the administrator informed (their replies show in GET /Threads/{id}); POST /Threads/{id}/Close { \"text\": \"summary\" } when done. A scope granted for a thread ends when the thread closes.",
        },
        Rules = new[]
        {
            "A proposal is a Jellyfin API call (POST, PUT, DELETE or PATCH, path relative to the server root). It runs only after the administrator approves it, with their sign-in, and you can read its result afterwards.",
            "To change settings, send the whole settings object you read from Config, with your edits. Hidden values read as __REDACTED:kind, notes__ (for example __REDACTED:email, valid__ or __REDACTED:secret, set, 35 chars, SPACES at start or end__): they describe the value without showing it, and are not the real value. Sending any __REDACTED...__ value back keeps the value on the server as it is.",
            "Sign-in, passwords, API keys, first-run setup, backups, Agent Access itself and plugins that keep email addresses (Account Requests, Password Reset) can never be proposed.",
            "Plugin settings can be read only for plugins the administrator allowed. For plugins that keep email addresses, every address, user name and sender/recipient field is blanked too. Email addresses are blanked out everywhere.",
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
            return BadRequest(new { error = ex.Message });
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
        return r is null ? NotFound(new { error = "No log file with that name. GET /AgentAccess/Api/Logs lists them." }) : Ok(r);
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
        return node is null ? NotFound(new { error = "No settings section with that name. GET /AgentAccess/Api/Config/Server/Keys lists them." }) : Json(node);
    }

    [HttpGet("Config/Plugins/{id}")]
    [AgentScope(Scopes.Config)]
    public IActionResult PluginConfig([FromRoute] Guid id)
    {
        if (!ServerReader.PluginSettingsReadable(id))
        {
            return StatusCode(403, new { error = "The administrator hasn't allowed reading this plugin's settings (Agent Access → Settings)." });
        }

        var node = _reader.PluginConfig(Token, id);
        return node is null ? NotFound(new { error = "No plugin with settings has that id." }) : Json(node);
    }

    // ---------------- Proposals ----------------

    [HttpGet("Proposals")]
    [AgentScope]
    public object MyProposals() => _store.Proposals(Token.Id).Take(100).Select(ForAgent);

    [HttpGet("Proposals/{id}")]
    [AgentScope]
    public IActionResult MyProposal([FromRoute] Guid id)
    {
        var p = _store.Proposal(id);
        return p is null || p.TokenId != Token.Id ? NotFound(new { error = "No such proposal." }) : Ok(ForAgent(p));
    }

    [HttpDelete("Proposals/{id}")]
    [AgentScope(Proposes = true)]
    public IActionResult Cancel([FromRoute] Guid id)
    {
        var p = _store.Proposal(id);
        if (p is null || p.TokenId != Token.Id)
        {
            return NotFound(new { error = "No such proposal." });
        }

        var done = _store.Transition(id, ProposalStatus.Pending, x =>
        {
            x.Status = ProposalStatus.Cancelled;
            x.DecidedUtc = DateTime.UtcNow;
        });
        return done is null ? Conflict(new { error = "Only a pending proposal can be cancelled." }) : Ok(ForAgent(done));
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
            return BadRequest(new { error = "Give the proposal a title: one line saying what it changes." });
        }

        if (Clip(body.Description, 4000).Length < 20)
        {
            return BadRequest(new { error = "Give a description: in plain words, what this runs and what it will change (at least a sentence)." });
        }

        if (Clip(body.Reason, 4000).Length < 20)
        {
            return BadRequest(new { error = "Give a reason: why this is needed, what problem it fixes or what task it is part of (at least a sentence)." });
        }

        var (thread, threadError) = OpenThread(t, body.ThreadId);
        if (threadError is not null)
        {
            return threadError;
        }

        if (body.SensitiveInfo is null)
        {
            return BadRequest(new { error = "List the sensitive information this needs or touches in sensitiveInfo (user accounts, hidden settings, file paths, logs, personal data...), or send [] if there is none. The administrator sees it on the card." });
        }

        var asked = body.Steps is { Count: > 0 }
            ? body.Steps
            : new List<StepBody> { new() { Description = body.Description, Method = body.Method, Path = body.Path, Body = body.Body } };
        if (asked.Count > 10)
        {
            return BadRequest(new { error = "At most 10 steps in one proposal." });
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
                return BadRequest(new { error = $"{label}give each step a description of what it does." });
            }

            var refusal = ChangePolicy.Refuse(method, path, json, config.ExtraBlockedPaths);
            var codeRisk = refusal is null ? _reader.CodeRisk(method, path, json) : null;
            if (refusal is null && codeRisk is not null && !config.AllowCodeChanges)
            {
                refusal = codeRisk + " Proposals like this are turned off (Agent Access → Settings).";
            }

            var harm = refusal is null ? ChangePolicy.Destructive(method, path, json) : null;
            if (refusal is null && harm is not null && !config.AllowDestructiveChanges)
            {
                refusal = harm + " Destructive proposals are turned off (Agent Access → Settings).";
            }

            if (refusal is not null)
            {
                _audit.Add(t.Name, t.Id, "propose", $"{method} {path}: refused ({refusal})", "denied", from);
                return BadRequest(new { error = label + refusal });
            }

            if (codeRisk is not null)
            {
                noticed.Add(label + codeRisk);
            }

            if (json.Contains("__REDACTED", StringComparison.Ordinal))
            {
                noticed.Add(label + "Reuses saved values that are hidden from the agent (passwords, keys, addresses). Your browser fills them in from the current settings; the agent never sees them.");
            }

            var normal = ChangePolicy.Split(path).Path;
            if (normal.StartsWith("/Users", StringComparison.OrdinalIgnoreCase))
            {
                noticed.Add(label + "Changes a user account or its permissions.");
            }

            steps.Add(new ProposalStep
            {
                Description = Clip(asked.Count > 1 ? a.Description : body.Description, 2000),
                Method = method,
                Path = path,
                Body = json,
                Warning = codeRisk is not null ? "Runs new code or grants full control: " + codeRisk + " Read the whole body below before approving."
                    : harm is not null ? "Destructive: " + harm
                    : ChangePolicy.Warn(method, path),
            });
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, new { error = "Too many proposals are waiting. Wait for the administrator, or cancel some." });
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

    // ---------------- Threads ----------------

    [HttpGet("Threads")]
    [AgentScope]
    public object MyThreads() => _store.Threads(Token.Id).Take(100).Select(x => ThreadForAgent(x, false));

    [HttpGet("Threads/{id}")]
    [AgentScope]
    public IActionResult MyThread([FromRoute] Guid id)
    {
        var x = _store.Thread(id);
        return x is null || x.TokenId != Token.Id ? NotFound(new { error = "No such thread." }) : Ok(ThreadForAgent(x, true));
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
            return BadRequest(new { error = "Give the thread a short title, such as \"Fix slow HEVC transcoding\"." });
        }

        if (goal.Length < 20)
        {
            return BadRequest(new { error = "Give the goal: what this piece of work is for, in at least a sentence." });
        }

        if (_store.OpenThreadCount(t.Id) >= 20)
        {
            return StatusCode(429, new { error = "20 threads are already open. Close finished ones first." });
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
            return BadRequest(new { error = "Write the update in text." });
        }

        var x = _store.Thread(id);
        if (x is null || x.TokenId != t.Id)
        {
            return NotFound(new { error = "No such thread." });
        }

        if (x.Status != ThreadStatus.Open)
        {
            return Conflict(new { error = "This thread is closed. Start a new one." });
        }

        // Keeps a flood of updates from burying the administrator's view.
        if (x.Updates.Count(u => u.From == "agent" && u.Utc > DateTime.UtcNow.AddHours(-1)) >= 30)
        {
            return StatusCode(429, new { error = "At most 30 updates an hour per thread." });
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
            return NotFound(new { error = "No such thread." });
        }

        var removed = _store.CloseThread(id, "agent", Clip(body?.Text, 4000));
        if (removed is null)
        {
            return Conflict(new { error = "This thread is already closed." });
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
            return (null, NotFound(new { error = "No such thread." }));
        }

        return x.Status == ThreadStatus.Open ? (x, null) : (null, Conflict(new { error = "That thread is closed. Start a new one." }));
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
        var scope = Scopes.Find(body.Scope ?? string.Empty);
        if (scope is null)
        {
            return BadRequest(new { error = "Unknown scope. GET /AgentAccess/Api/Help lists them." });
        }

        if (t.HasScope(scope.Key))
        {
            return BadRequest(new { error = "This token already has that scope." });
        }

        if (Clip(body.Reason, 4000).Length < 20)
        {
            return BadRequest(new { error = "Give a reason: what you need to read and why, in at least a sentence. The administrator sees it on the card." });
        }

        var (thread, threadError) = OpenThread(t, body.ThreadId);
        if (threadError is not null)
        {
            return threadError;
        }

        if (_store.Proposals(t.Id).Any(p => p.Kind == ProposalKind.Scope && p.Status == ProposalStatus.Pending && p.Scope == scope.Key))
        {
            return Conflict(new { error = "That scope has already been asked for and is waiting." });
        }

        if (_store.PendingCount(t.Id) >= Math.Max(1, config.MaxPendingPerToken))
        {
            return StatusCode(429, new { error = "Too many requests are waiting. Wait for the administrator, or cancel some." });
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

    private static object ForAgent(Proposal p) => new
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
        Steps = p.Kind == ProposalKind.Change ? p.AllSteps().Select(x => new { x.Description, x.Method, x.Path, x.ResultStatus, x.Result }) : null,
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

    public class ProposalBody
    {
        [Required]
        public string? Title { get; set; }

        public string? Reason { get; set; }

        public string? Description { get; set; }

        public List<string>? SensitiveInfo { get; set; }

        public List<StepBody>? Steps { get; set; }

        public Guid? ThreadId { get; set; }

        public string? Method { get; set; }

        public string? Path { get; set; }

        public JsonElement? Body { get; set; }
    }

    public class StepBody
    {
        public string? Description { get; set; }

        public string? Method { get; set; }

        public string? Path { get; set; }

        public JsonElement? Body { get; set; }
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

    public class ScopeRequestBody
    {
        [Required]
        public string? Scope { get; set; }

        public string? Reason { get; set; }

        /// <summary>How long, in hours. 0 = until the token expires. Default 1.</summary>
        public int? Hours { get; set; }

        /// <summary>Ask for it for one thread only: it ends when the thread is closed.</summary>
        public Guid? ThreadId { get; set; }
    }
}
