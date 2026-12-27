using System.Security.Claims;
using Jellyfin.Plugin.AgentAccess.Data;
using Jellyfin.Plugin.AgentAccess.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AgentAccess.Api;

/// <summary>The Dashboard page's API. Administrators only (Jellyfin's own sign-in); agent tokens can't reach it.</summary>
[ApiController]
[Route("AgentAccess/Admin")]
[Authorize(Policy = "RequiresElevation")]
[Produces("application/json")]
public class AdminController : ControllerBase
{
    private readonly AccessStore _store;
    private readonly AuditLog _audit;
    private readonly Redactor _redact;
    private readonly ServerReader _reader;
    private readonly TitleRefresher _refresher;
    private readonly SettingsRunner _settings;
    private readonly JobRunner _jobs;

    public AdminController(AccessStore store, AuditLog audit, Redactor redact, ServerReader reader, TitleRefresher refresher, SettingsRunner settings, JobRunner jobs)
    {
        _jobs = jobs;
        _settings = settings;
        _refresher = refresher;
        _reader = reader;
        _store = store;
        _audit = audit;
        _redact = redact;
    }

    private string AdminName => User.FindFirst(ClaimTypes.Name)?.Value ?? User.Identity?.Name ?? "admin";

    private string Actor => "admin:" + AdminName;

    private string From => AgentAuthFilter.ClientAddress(HttpContext);

    private static Configuration.PluginConfiguration Config => Plugin.Instance!.Configuration;

    [HttpGet("Overview")]
    public object Overview() => new
    {
        Config.Paused,
        Config.DefaultTokenDays,
        Config.MaxTokenDays,
        Scopes = Scopes.All,
        Pending = _store.PendingCount(),
        Tokens = _store.Tokens().Select(ForAdmin),
        Marker = Redactor.Marker,
        PersonalDataPlugins = ChangePolicy.PersonalDataPlugins.Select(p => new { p.Id, p.Name }),
    };

    /// <summary>For the avatar badge: how many proposals are waiting.</summary>
    [HttpGet("Waiting")]
    public object Waiting()
    {
        Response.Headers.CacheControl = "no-store";
        return new { Count = _store.PendingCount(), Config.Paused };
    }

    // ---------------- Kill switch ----------------

    [HttpPost("Pause")]
    public object Pause([FromBody] PauseBody body)
    {
        Config.Paused = body.Paused;
        Plugin.Instance!.SaveConfiguration();
        _audit.Add(Actor, null, body.Paused ? "pause" : "resume", body.Paused ? "All tokens paused" : "Tokens resumed", "info", From);
        return new { Config.Paused };
    }

    [HttpPost("RevokeAll")]
    public object RevokeAll()
    {
        var n = 0;
        foreach (var t in _store.Tokens().Where(t => t.RevokedUtc is null))
        {
            _store.UpdateToken(t.Id, x => x.RevokedUtc = DateTime.UtcNow);
            n++;
        }

        foreach (var p in _store.Proposals().Where(p => p.Status == ProposalStatus.Pending))
        {
            _store.Transition(p.Id, ProposalStatus.Pending, x => Reject(x, "All tokens were revoked."));
        }

        _audit.Add(Actor, null, "revoke-all", $"{n} token(s) revoked", "info", From);
        return new { Revoked = n };
    }

    // ---------------- Tokens ----------------

    [HttpPost("Tokens")]
    public IActionResult CreateToken([FromBody] TokenBody body)
    {
        var error = Validate(body, out var networks);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        var days = Math.Clamp(body.Days ?? Config.DefaultTokenDays, 1, Math.Max(1, Config.MaxTokenDays));
        var token = new AgentToken
        {
            Name = body.Name!.Trim(),
            CanPropose = body.CanPropose ?? true,
            // Left out, a token without any scope hides everything.
            HideAll = body.HideAll ?? body.Scopes is not { Count: > 0 },
            AllowedNetworks = networks,
            RequestsPerMinute = Math.Max(0, body.RequestsPerMinute ?? 0),
            CreatedBy = AdminName,
            ExpiresUtc = DateTime.UtcNow.AddDays(days),
        };
        token.Scopes = Grants(body.Scopes, token.ExpiresUtc, null);
        var secret = _store.AddToken(token);
        _audit.Add(Actor, token.Id, "create-token", $"{token.Name}: {days} day(s), {Reads(token)}", "info", From);
        return Ok(new { Token = ForAdmin(_store.Token(token.Id)!), Secret = secret });
    }

    [HttpPut("Tokens/{id}")]
    public IActionResult UpdateToken([FromRoute] Guid id, [FromBody] TokenBody body)
    {
        var error = Validate(body, out var networks);
        if (error is not null)
        {
            return BadRequest(new { error });
        }

        var updated = _store.UpdateToken(id, t =>
        {
            t.Name = body.Name!.Trim();
            t.CanPropose = body.CanPropose ?? t.CanPropose;
            t.HideAll = body.HideAll ?? t.HideAll;
            t.AllowedNetworks = networks;
            t.RequestsPerMinute = Math.Max(0, body.RequestsPerMinute ?? t.RequestsPerMinute);
            if (body.Days is { } days)
            {
                // Counted from now: "extend by N days" can never go past the maximum.
                t.ExpiresUtc = DateTime.UtcNow.AddDays(Math.Clamp(days, 1, Math.Max(1, Config.MaxTokenDays)));
            }

            t.Scopes = Grants(body.Scopes, t.ExpiresUtc, t.Scopes);
            foreach (var k in t.ScopeThreads.Keys.Where(k => !t.Scopes.ContainsKey(k)).ToList())
            {
                t.ScopeThreads.Remove(k);
            }
        });
        if (updated is null)
        {
            return NotFound(new { error = "No such token." });
        }

        _audit.Add(Actor, id, "update-token", $"{updated.Name}: expires {updated.ExpiresUtc:u}, {Reads(updated)}", "info", From);
        return Ok(ForAdmin(updated));
    }

    [HttpPost("Tokens/{id}/Rotate")]
    public IActionResult Rotate([FromRoute] Guid id)
    {
        // An expired token comes back to life with a fresh default lifetime; revoked ones stay revoked.
        var renewed = DateTime.UtcNow.AddDays(Math.Clamp(Config.DefaultTokenDays, 1, Math.Max(1, Config.MaxTokenDays)));
        var wasExpired = _store.Token(id) is { } before && before.ExpiresUtc <= DateTime.UtcNow;
        var secret = _store.Rotate(id, renewed);
        if (secret is null)
        {
            return NotFound(new { error = "No such token." });
        }

        var t = _store.Token(id)!;
        _audit.Add(Actor, id, "rotate-token", wasExpired ? $"{t.Name} (was expired; now expires {t.ExpiresUtc:u})" : t.Name, "info", From);
        return Ok(new { Token = ForAdmin(t), Secret = secret });
    }

    [HttpPost("Tokens/{id}/Pause")]
    public IActionResult PauseToken([FromRoute] Guid id, [FromBody] PauseBody body)
    {
        var t = _store.UpdateToken(id, x => x.PausedUtc = body.Paused ? x.PausedUtc ?? DateTime.UtcNow : null);
        if (t is null)
        {
            return NotFound(new { error = "No such token." });
        }

        _audit.Add(Actor, id, body.Paused ? "pause-token" : "resume-token", t.Name, "info", From);
        return Ok(ForAdmin(t));
    }

    [HttpPost("Tokens/{id}/Revoke")]
    public IActionResult Revoke([FromRoute] Guid id)
    {
        var t = _store.UpdateToken(id, x => x.RevokedUtc ??= DateTime.UtcNow);
        if (t is null)
        {
            return NotFound(new { error = "No such token." });
        }

        foreach (var p in _store.Proposals(id).Where(p => p.Status == ProposalStatus.Pending))
        {
            _store.Transition(p.Id, ProposalStatus.Pending, x => Reject(x, "The token was revoked."));
        }

        _audit.Add(Actor, id, "revoke-token", t.Name, "info", From);
        return Ok(ForAdmin(t));
    }

    [HttpDelete("Tokens/{id}")]
    public IActionResult DeleteToken([FromRoute] Guid id)
    {
        var t = _store.Token(id);
        if (t is null)
        {
            return NotFound(new { error = "No such token." });
        }

        if (t.Active)
        {
            return BadRequest(new { error = "Revoke the token before deleting it." });
        }

        _store.DeleteToken(id);
        _audit.Add(Actor, id, "delete-token", t.Name, "info", From);
        return NoContent();
    }

    // ---------------- Proposals ----------------

    [HttpGet("Proposals")]
    public object Proposals() => _store.Proposals().Take(300);

    /// <summary>
    /// Approves a proposal. A scope request is granted here. A change moves to Running and comes back to the page, which runs
    /// it with the administrator's own sign-in and then reports the result. Each proposal can only be approved once.
    /// </summary>
    [HttpPost("Proposals/{id}/Approve")]
    public async Task<IActionResult> Approve([FromRoute] Guid id, [FromBody] ApproveBody? body)
    {
        if (Config.Paused)
        {
            return Conflict(new { error = "Access is paused. Resume it before approving anything." });
        }

        var p = _store.Proposal(id);
        if (p is null)
        {
            return NotFound(new { error = "No such proposal." });
        }

        var token = _store.Token(p.TokenId);
        if (token is null || !token.Active)
        {
            _store.Transition(id, ProposalStatus.Pending, x => Reject(x, "The token is no longer active."));
            return Conflict(new { error = "The token that proposed this is revoked or expired." });
        }

        if (token.PausedUtc is not null)
        {
            return Conflict(new { error = "The token that proposed this is paused. Resume it before approving." });
        }

        if (p.Kind == ProposalKind.Share)
        {
            var text = Text.Clean(body?.Text, 8000);
            if (text.Length == 0)
            {
                return Conflict(new { error = "There is no text to share. Write something, or press Reject." });
            }

            if (p.ShareOf is not { } about || _store.Proposal(about) is not { } source || source.TokenId != p.TokenId)
            {
                return Conflict(new { error = "What this asks about is no longer in History. Reject this request." });
            }

            var shared = _store.Transition(id, ProposalStatus.Pending, x =>
            {
                x.Status = ProposalStatus.Done;
                x.DecidedUtc = DateTime.UtcNow;
                x.FinishedUtc = x.DecidedUtc;
                x.DecidedBy = AdminName;
                x.Note = string.IsNullOrWhiteSpace(body?.Note) ? null : body!.Note!.Trim();
                x.Result = "Shared.";
            });
            if (shared is null)
            {
                return Conflict(new { error = "This request was already decided." });
            }

            _store.Annotate(about, x => x.Shared = text);
            _audit.Add(Actor, p.TokenId, "share", source.Title, "info", From);
            return Ok(shared);
        }

        if (p.Kind == ProposalKind.Scope && p.Scope.StartsWith("plugin-settings:", StringComparison.Ordinal))
        {
            var pid = Guid.Parse(p.Scope["plugin-settings:".Length..]);
            var done = _store.Transition(id, ProposalStatus.Pending, x =>
            {
                x.Status = ProposalStatus.Done;
                x.DecidedUtc = x.FinishedUtc = DateTime.UtcNow;
                x.DecidedBy = AdminName;
                x.Note = string.IsNullOrWhiteSpace(body?.Note) ? null : body!.Note!.Trim();
            });
            if (done is null)
            {
                return Conflict(new { error = "This proposal was already decided." });
            }

            if (!ServerReader.AllowedPluginIds().Contains(pid))
            {
                var current = Config.ReadablePluginSettings ?? string.Empty;
                Config.ReadablePluginSettings = (current.TrimEnd() + "\n" + pid.ToString("N")).Trim();
                Plugin.Instance!.SaveConfiguration();
            }

            _audit.Add(Actor, token.Id, "allow-plugin-settings", p.Title, "info", From);
            return Ok(done);
        }

        if (p.Kind == ProposalKind.Scope)
        {
            var hours = body?.Hours ?? p.Hours;
            DateTime? until = hours > 0 ? DateTime.UtcNow.AddHours(hours) : null;
            if (until >= token.ExpiresUtc)
            {
                until = null;
            }

            var done = _store.Transition(id, ProposalStatus.Pending, x =>
            {
                x.Status = ProposalStatus.Done;
                x.DecidedUtc = x.FinishedUtc = DateTime.UtcNow;
                x.DecidedBy = AdminName;
                x.Hours = hours;
                x.Note = string.IsNullOrWhiteSpace(body?.Note) ? null : body!.Note!.Trim();
            });
            if (done is null)
            {
                return Conflict(new { error = "This proposal was already decided." });
            }

            var thread = p.ThreadId is { } tid ? _store.Thread(tid) : null;
            _store.UpdateToken(token.Id, t =>
            {
                t.Scopes[p.Scope] = until;
                if (thread is { Status: ThreadStatus.Open })
                {
                    t.ScopeThreads[p.Scope] = thread.Id; // ends when the thread is closed
                }
                else
                {
                    t.ScopeThreads.Remove(p.Scope);
                }
            });
            _audit.Add(Actor, token.Id, "grant-scope", $"{p.Scope} for {token.Name} {(until is null ? "until the token expires" : "until " + until.Value.ToString("u", System.Globalization.CultureInfo.InvariantCulture))}", "info", From);
            return Ok(done);
        }

        if (p.Refresh is not null)
        {
            return StartRefresh(p, token, body);
        }

        if (p.Job is not null)
        {
            return StartJob(p, token, body);
        }

        if (p.Settings is not null)
        {
            return await ChangeSettings(p, token, body).ConfigureAwait(false);
        }

        var running = _store.Transition(id, ProposalStatus.Pending, x =>
        {
            x.Status = ProposalStatus.Running;
            x.DecidedUtc = DateTime.UtcNow;
            x.DecidedBy = AdminName;
            x.Note = string.IsNullOrWhiteSpace(body?.Note) ? null : body!.Note!.Trim();
        });
        if (running is null)
        {
            return Conflict(new { error = "This proposal was already decided." });
        }

        // Checked again at approval in case the block list or settings changed since it was proposed.
        string? refusal = null;
        foreach (var step in running.AllSteps())
        {
            if (running.IsTest)
            {
                refusal = TestRunner.RefuseStep(step.Method, step.Path, Config.ExtraBlockedPaths);
                if (refusal is not null)
                {
                    break;
                }

                continue;
            }

            refusal = ChangePolicy.Refuse(step.Method, step.Path, step.Body, Config.ExtraBlockedPaths);
            if (refusal is null && _reader.CodeRisk(step.Method, step.Path, step.Body) is { } risk && !ServerReader.CodeChangeAllowed(Config, step.Method, step.Path, risk))
            {
                refusal = risk + " Proposals like this are turned off in Settings.";
            }

            if (refusal is null && !Config.AllowDestructiveChanges && ChangePolicy.Destructive(step.Method, step.Path, step.Body) is { } harm)
            {
                refusal = harm + " Destructive proposals are turned off in Settings.";
            }

            if (refusal is not null)
            {
                break;
            }
        }

        if (refusal is not null)
        {
            _store.Transition(id, ProposalStatus.Running, x => Finish(x, false, null, refusal));
            return BadRequest(new { error = refusal });
        }

        var what = running.Steps.Count > 1 ? $"{running.Steps.Count} steps" : $"{running.Method} {ChangePolicy.Split(running.Path).Path}";
        _audit.Add(Actor, token.Id, "approve", $"{what}: {running.Title}", "info", From);
        return Ok(running);
    }

    /// <summary>What a settings change would do: the current values next to the new ones. The agent never gets these.</summary>
    [HttpGet("Proposals/{id}/Settings")]
    public IActionResult PreviewSettings([FromRoute] Guid id)
    {
        Response.Headers.CacheControl = "no-store";
        return _store.Proposal(id) is { Settings: not null } p ? Ok(_settings.Show(p)) : NotFound(new { error = "No such settings change." });
    }

    /// <summary>Puts back the values a settings change replaced.</summary>
    [HttpPost("Proposals/{id}/Undo")]
    public async Task<IActionResult> UndoSettings([FromRoute] Guid id)
    {
        var problem = _store.Proposal(id) is { Status: ProposalStatus.Running, Settings.Keep: not null }
            ? await _settings.DontKeep(id, AdminName).ConfigureAwait(false)
            : await _settings.Undo(id, AdminName, OwnAddress()).ConfigureAwait(false);
        var p = _store.Proposal(id);
        _audit.Add(Actor, p?.TokenId, "undo-settings", problem ?? p!.Title, problem is null ? "info" : "error", From);
        return problem is null ? Ok(p) : Conflict(new { error = problem });
    }

    /// <summary>Keeps a network change. Getting here at all shows that the Dashboard can still be reached.</summary>
    [HttpPost("Proposals/{id}/Keep")]
    public async Task<IActionResult> KeepSettings([FromRoute] Guid id)
    {
        var problem = await _settings.Keep(id).ConfigureAwait(false);
        var p = _store.Proposal(id);
        _audit.Add(Actor, p?.TokenId, "keep-settings", problem ?? p!.Title, problem is null ? "info" : "error", From);
        return problem is null ? Ok(p) : Conflict(new { error = problem });
    }

    /// <summary>A first draft of what could be shared about a finished proposal, with secrets, names and addresses hidden.</summary>
    [HttpGet("Proposals/{id}/Share")]
    public IActionResult ShareDraft([FromRoute] Guid id)
    {
        Response.Headers.CacheControl = "no-store";
        if (_store.Proposal(id) is not { } p)
        {
            return NotFound(new { error = "No such proposal." });
        }

        var steps = p.Settings is null && p.Refresh is null && p.Job is null && p.Kind == ProposalKind.Change
            ? string.Join("\n", p.AllSteps().Select((x, i) => $"Step {i + 1}: {x.ResultStatus} {x.Result}".Trim()))
            : null;
        return Ok(new { Text = _redact.Text(p.Shared ?? p.Settings?.AdminDetail ?? p.AdminDetail ?? steps ?? p.Result ?? string.Empty, new AgentToken()) });
    }

    /// <summary>Gives the agent the exact text the administrator wrote or left in the box. Empty takes it back.</summary>
    [HttpPost("Proposals/{id}/Share")]
    public IActionResult Share([FromRoute] Guid id, [FromBody] RejectBody? body)
    {
        var text = Text.Clean(body?.Note, 8000);
        var p = _store.Annotate(id, x => x.Shared = text.Length == 0 ? null : text);
        if (p is null)
        {
            return Conflict(new { error = "Only something that has finished can be shared." });
        }

        _audit.Add(Actor, p.TokenId, "share", text.Length == 0 ? "Nothing any more: " + p.Title : p.Title, "info", From);
        return Ok(p);
    }

    private Uri OwnAddress() => ServerHealth.OwnAddress(HttpContext);

    private async Task<IActionResult> ChangeSettings(Proposal p, AgentToken token, ApproveBody? body)
    {
        var asked = p.Settings!.Items.Select(x => ((string?)x.Area, x.TargetId?.ToString("N") ?? x.Target, (string?)x.Setting, System.Text.Json.JsonDocument.Parse(x.Value).RootElement)).ToList();
        // Checked again at approval in case the block list, settings or plugins changed since it was proposed.
        if (_settings.Check(asked, Config).Error is { } refusal)
        {
            return Conflict(new { error = refusal });
        }

        var now = _settings.Show(p);
        if (now.Problems.Count > 0)
        {
            return Conflict(new { error = string.Join(" ", now.Problems) });
        }

        if (body?.Mark != now.Mark)
        {
            return Conflict(new { error = "One of these settings changed after this card was shown. Look at the new values and approve again." });
        }

        var running = _store.Transition(p.Id, ProposalStatus.Pending, x =>
        {
            x.Status = ProposalStatus.Running;
            x.DecidedUtc = DateTime.UtcNow;
            x.DecidedBy = AdminName;
            x.Note = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim();
        });
        if (running is null)
        {
            return Conflict(new { error = "This proposal was already decided." });
        }

        _audit.Add(Actor, token.Id, "approve", $"{p.Settings.Items.Count} setting(s): {p.Title}", "info", From);
        // Not tied to this request: closing the page must not leave a change half checked.
        var done = await _settings.Run(p.Id, OwnAddress()).ConfigureAwait(false);
        if (done is null)
        {
            _store.Transition(p.Id, ProposalStatus.Running, x =>
            {
                x.Status = ProposalStatus.Pending;
                x.DecidedUtc = null;
                x.DecidedBy = null;
            });
            return Conflict(new { error = "Another settings change is running. Try again in a moment." });
        }

        return Ok(done);
    }

    /// <summary>The shows a title refresh would change, for the administrator to look through. The agent never gets these.</summary>
    [HttpGet("Proposals/{id}/Shows")]
    public IActionResult RefreshShows([FromRoute] Guid id)
    {
        Response.Headers.CacheControl = "no-store";
        return _store.Proposal(id)?.Refresh is { } r ? Ok(_refresher.Matches(r.LibraryId)) : NotFound(new { error = "No such title refresh." });
    }

    /// <summary>Ends a running title refresh. The show it is working on is stopped too.</summary>
    [HttpPost("Proposals/{id}/Stop")]
    public IActionResult StopRefresh([FromRoute] Guid id)
    {
        if (!_refresher.Stop(id) && !_jobs.Stop(id))
        {
            return Conflict(new { error = "This isn't running." });
        }

        _audit.Add(Actor, _store.Proposal(id)?.TokenId, "stop", _store.Proposal(id)?.Title ?? string.Empty, "info", From);
        return NoContent();
    }

    private IActionResult StartJob(Proposal p, AgentToken token, ApproveBody? body)
    {
        // Checked again: the library or task can be gone, or the block list changed.
        if (_jobs.Prepare(p.Job!, Config.ExtraBlockedPaths) is { } refusal)
        {
            return Conflict(new { error = refusal });
        }

        if (_reader.JobRisk(p.Job!) is { } risk && !ServerReader.CodeChangeAllowed(Config, "POST", string.Empty, risk))
        {
            return Conflict(new { error = risk + " Proposals like this are turned off in Settings." });
        }

        var running = _store.Transition(p.Id, ProposalStatus.Pending, x =>
        {
            x.Status = ProposalStatus.Running;
            x.DecidedUtc = DateTime.UtcNow;
            x.DecidedBy = AdminName;
            x.Note = string.IsNullOrWhiteSpace(body?.Note) ? null : body!.Note!.Trim();
            x.Job!.StopAtUtc = DateTime.UtcNow.AddHours(x.Job.MaxHours);
        });
        if (running is null)
        {
            return Conflict(new { error = "This proposal was already decided." });
        }

        if (_jobs.Start(p.Id, OwnAddress()) is { } busy)
        {
            _store.Transition(p.Id, ProposalStatus.Running, x =>
            {
                x.Status = ProposalStatus.Pending;
                x.DecidedUtc = null;
                x.DecidedBy = null;
            });
            return Conflict(new { error = busy });
        }

        _audit.Add(Actor, token.Id, "approve", $"{p.Job!.Kind} {p.Job.Target}: {p.Title}", "info", From);
        return Ok(running);
    }

    private IActionResult StartRefresh(Proposal p, AgentToken token, ApproveBody? body)
    {
        if (p.Refresh!.StopAtUtc <= DateTime.UtcNow)
        {
            return Conflict(new { error = "Its stop time has passed. Reject it and ask for a new one." });
        }

        // The administrator approves the shows that were on the card, not whatever matches later.
        if (body?.Shows is not { Count: > 0 } shows)
        {
            return BadRequest(new { error = "Tick at least one show." });
        }

        var running = _store.Transition(p.Id, ProposalStatus.Pending, x =>
        {
            x.Status = ProposalStatus.Running;
            x.DecidedUtc = DateTime.UtcNow;
            x.DecidedBy = AdminName;
            x.Note = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim();
            x.Refresh!.Chosen = shows.Count;
        });
        if (running is null)
        {
            return Conflict(new { error = "This proposal was already decided." });
        }

        if (_refresher.Start(p.Id, shows) is { } busy)
        {
            // Nothing ran, so it can be approved again once the other one is done.
            _store.Transition(p.Id, ProposalStatus.Running, x =>
            {
                x.Status = ProposalStatus.Pending;
                x.DecidedUtc = null;
                x.DecidedBy = null;
            });
            return Conflict(new { error = busy });
        }

        _audit.Add(Actor, token.Id, "approve", $"title refresh, {shows.Count} show(s) in {p.Refresh.Library}: {p.Title}", "info", From);
        return Ok(running);
    }

    [HttpPost("Proposals/{id}/Reject")]
    public IActionResult RejectProposal([FromRoute] Guid id, [FromBody] RejectBody? body)
    {
        var p = _store.Transition(id, ProposalStatus.Pending, x => Reject(x, body?.Note));
        if (p is null)
        {
            return Conflict(new { error = "Only a pending proposal can be rejected." });
        }

        _audit.Add(Actor, p.TokenId, "reject", p.Title, "info", From);
        return Ok(p);
    }

    /// <summary>The page reports how the approved call went.</summary>
    [HttpPost("Proposals/{id}/Result")]
    public IActionResult Result([FromRoute] Guid id, [FromBody] ResultBody body)
    {
        var prop = _store.Proposal(id);
        if (prop?.Refresh is not null || prop?.Settings is not null || prop?.Job is not null)
        {
            return Conflict(new { error = "This runs on the server and reports its own result." });
        }

        var token = prop is null ? null : _store.Token(prop.TokenId);
        // The assistant can read this result, so it is redacted as if read with no extra scopes.
        var bare = new AgentToken { Id = token?.Id ?? Guid.Empty };
        // JSON answers get the settings rules too, so secret-named fields are hidden by name, not only by how they look.
        string Clean(string? s)
        {
            if (token is null || string.IsNullOrEmpty(s))
            {
                return string.Empty;
            }

            var json = ChangePolicy.Parse(s);
            return json is System.Text.Json.Nodes.JsonObject or System.Text.Json.Nodes.JsonArray
                ? _redact.Settings(json, bare)?.ToJsonString() ?? string.Empty
                : _redact.Text(s, bare);
        }
        var stepCount = prop?.Steps.Count ?? 0;
        var results = body.Steps ?? new List<ResultBody>();
        if (prop is { IsTest: true })
        {
            return TestResult(id, prop, token, bare, body, results);
        }

        var ok = stepCount > 1
            ? results.Count == stepCount && results.All(r => r.Status is >= 200 and < 300)
            : body.Status is >= 200 and < 300;
        var text = Clean(body.Body);
        var p = _store.Transition(id, ProposalStatus.Running, x =>
        {
            for (var i = 0; i < x.Steps.Count; i++)
            {
                var r = i < results.Count ? results[i] : (x.Steps.Count == 1 ? body : null);
                x.Steps[i].ResultStatus = r?.Status;
                var stepText = r is null ? null : Clean(r.Body);
                x.Steps[i].Result = stepText is { Length: > 4000 } ? stepText[..4000] + "…" : stepText;
            }

            Finish(x, ok, body.Status, text);
        });
        if (p is null)
        {
            return Conflict(new { error = "This proposal isn't running." });
        }

        var doneWhat = p.Steps.Count > 1 ? $"{results.Count(r => r.Status is >= 200 and < 300)} of {p.Steps.Count} steps" : $"{p.Method} {ChangePolicy.Split(p.Path).Path}";
        _audit.Add(Actor, p.TokenId, ok ? "done" : "failed", $"{doneWhat} -> {body.Status}", ok ? "allowed" : "error", From);
        return Ok(p);
    }

    /// <summary>
    /// A test's answers are reduced here: the checks run on the real answer, then only their outcomes and the values the
    /// agent asked for (redacted) are kept. The answers themselves are never stored.
    /// </summary>
    private IActionResult TestResult(Guid id, Proposal prop, AgentToken? token, AgentToken bare, ResultBody body, List<ResultBody> results)
    {
        var ran = results.Count > 0 ? results : new List<ResultBody> { body };
        // Every step got an answer. Whether the checks passed is what the test reports, not whether it ran.
        var ok = ran.Count == prop.Steps.Count && ran.All(r => r.Status > 0);
        var p = _store.Transition(id, ProposalStatus.Running, x =>
        {
            var lines = new List<string>();
            for (var i = 0; i < x.Steps.Count && i < ran.Count; i++)
            {
                var personal = ChangePolicy.TouchesPersonalDataPlugin(x.Steps[i].Path);
                TestRunner.Evaluate(x.Steps[i], ran[i].Status, ran[i].Body, ran[i].TooLarge, (node, key) => _redact.Settings(personal ? Redactor.HideContactFields(node, key) : node, bare, key));
                lines.AddRange(x.Steps[i].CheckResults!);
            }

            Finish(x, ok, ran[^1].Status, TestRunner.Summary(lines) + (ok ? string.Empty : " Not every step could be run."));
        });
        if (p is null)
        {
            return Conflict(new { error = "This proposal isn't running." });
        }

        _audit.Add(Actor, p.TokenId, ok ? "done" : "failed", $"test: {p.Result}", ok ? "allowed" : "error", From);
        return Ok(p);
    }

    [HttpDelete("Proposals")]
    public object ClearHistory()
    {
        var n = _store.ClearHistory();
        _settings.Tidy();
        _audit.Add(Actor, null, "clear-history", $"{n} decided proposal(s) removed", "info", From);
        return new { Removed = n };
    }

    // ---------------- Threads ----------------

    [HttpGet("Threads")]
    public object Threads() => _store.Threads().Take(300);

    [HttpPost("Threads/{id}/Updates")]
    public IActionResult ThreadReply([FromRoute] Guid id, [FromBody] RejectBody body)
    {
        var text = Text.Clean(body?.Note, 4000);
        if (text.Length == 0)
        {
            return BadRequest(new { error = "Write a message." });
        }

        var t = _store.UpdateThread(id, x =>
        {
            x.Updates.Add(new ThreadUpdate { From = Actor, Text = text });
            return true;
        });
        if (t is null)
        {
            return NotFound(new { error = "No such thread." });
        }

        _audit.Add(Actor, t.TokenId, "thread-reply", t.Title, "info", From);
        return Ok(t);
    }

    [HttpPost("Threads/{id}/Move")]
    public IActionResult MoveThread([FromRoute] Guid id, [FromBody] MoveBody body)
    {
        var to = _store.Token(body.TokenId);
        if (to is null || !to.Active)
        {
            return BadRequest(new { error = "Pick an active token to move the thread to." });
        }

        if (_store.OpenThreadCount(to.Id) >= 20)
        {
            return Conflict(new { error = "That token already has 20 open threads." });
        }

        var t = _store.MoveThread(id, to, Actor);
        if (t is null)
        {
            return Conflict(new { error = "Only an open thread can be moved, to a different token." });
        }

        _audit.Add(Actor, to.Id, "move-thread", $"{t.Title} -> {to.Name}", "info", From);
        return Ok(t);
    }

    [HttpPost("Threads/{id}/Close")]
    public IActionResult CloseThread([FromRoute] Guid id, [FromBody] RejectBody? body)
    {
        var removed = _store.CloseThread(id, Actor, Text.Clean(body?.Note, 4000));
        if (removed is null)
        {
            return Conflict(new { error = "This thread isn't open." });
        }

        var t = _store.Thread(id)!;
        _audit.Add(Actor, t.TokenId, "close-thread", t.Title + (removed.Count > 0 ? "; ended scopes " + string.Join(", ", removed) : string.Empty), "info", From);
        return Ok(t);
    }

    // ---------------- Audit ----------------

    [HttpGet("Audit")]
    public object Audit([FromQuery] Guid? tokenId, [FromQuery] string? outcome, [FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        var items = _audit.Query(tokenId, outcome, Math.Max(0, skip), Math.Clamp(take, 1, 500), out var total);
        return new { Total = total, Items = items };
    }

    // ---------------- Helpers ----------------

    private static void Reject(Proposal x, string? note)
    {
        x.Status = ProposalStatus.Rejected;
        x.DecidedUtc = DateTime.UtcNow;
        x.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
    }

    private static void Finish(Proposal x, bool ok, int? status, string? result)
    {
        x.Status = ok ? ProposalStatus.Done : ProposalStatus.Failed;
        x.ResultStatus = status;
        x.Result = result is { Length: > 4000 } ? result[..4000] + "…" : result;
        x.FinishedUtc = DateTime.UtcNow;
    }

    /// <summary>Scope key -> hours (0 or null = until the token expires). Unknown keys are ignored.</summary>
    private static Dictionary<string, DateTime?> Grants(Dictionary<string, int?>? asked, DateTime tokenExpires, Dictionary<string, DateTime?>? existing)
    {
        var result = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, hours) in asked ?? new Dictionary<string, int?>())
        {
            var scope = Scopes.Find(key);
            if (scope is null)
            {
                continue;
            }

            if (hours is -1 && existing is not null && existing.TryGetValue(scope.Key, out var keep))
            {
                // -1 = leave an existing grant as it is.
                result[scope.Key] = keep;
                continue;
            }

            DateTime? until = hours is > 0 ? DateTime.UtcNow.AddHours(hours.Value) : null;
            result[scope.Key] = until >= tokenExpires ? null : until;
        }

        return result;
    }

    private static string? Validate(TokenBody body, out List<string> networks)
    {
        networks = (body.AllowedNetworks ?? new List<string>())
            .SelectMany(n => n.Split(new[] { '\n', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct()
            .ToList();
        if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Length > 100)
        {
            return "Give the token a name (up to 100 characters).";
        }

        foreach (var n in networks)
        {
            if (!System.Net.IPAddress.TryParse(n, out _) && !System.Net.IPNetwork.TryParse(n, out _))
            {
                return $"\"{n}\" isn't an IP address or range such as 192.168.1.0/24.";
            }
        }

        return null;
    }

    private static string Reads(AgentToken t) => t.HideAll ? "hides everything" : "scopes " + string.Join(", ", t.Scopes.Keys);

    private static object ForAdmin(AgentToken t) => new
    {
        t.Id,
        t.Name,
        t.Hint,
        t.Scopes,
        t.CanPropose,
        t.HideAll,
        t.AllowedNetworks,
        t.RequestsPerMinute,
        t.CreatedUtc,
        t.CreatedBy,
        t.ExpiresUtc,
        t.RevokedUtc,
        t.PausedUtc,
        t.LastUsedUtc,
        t.LastUsedFrom,
        t.Active,
    };

    public class MoveBody
    {
        public Guid TokenId { get; set; }
    }

    public class PauseBody
    {
        public bool Paused { get; set; }
    }

    public class TokenBody
    {
        public string? Name { get; set; }

        /// <summary>Days from now until it expires. On update, null keeps the current expiry.</summary>
        public int? Days { get; set; }

        /// <summary>Scope key -> hours (null or 0 = until the token expires; -1 = keep the current grant).</summary>
        public Dictionary<string, int?>? Scopes { get; set; }

        public bool? CanPropose { get; set; }

        /// <summary>The agent reads nothing about the server and gets outcomes only.</summary>
        public bool? HideAll { get; set; }

        public List<string>? AllowedNetworks { get; set; }

        public int? RequestsPerMinute { get; set; }
    }

    public class ApproveBody
    {
        /// <summary>Scope requests only: hours to allow it for (0 = until the token expires).</summary>
        public int? Hours { get; set; }

        public string? Note { get; set; }

        /// <summary>Title refreshes only: the shows the administrator left ticked.</summary>
        public List<Guid>? Shows { get; set; }

        /// <summary>Settings changes only: the mark of the values the administrator was shown.</summary>
        public string? Mark { get; set; }

        /// <summary>Requests to share details only: the text the administrator read, edited and agreed to send.</summary>
        public string? Text { get; set; }
    }

    public class RejectBody
    {
        public string? Note { get; set; }
    }

    public class ResultBody
    {
        public int Status { get; set; }

        public string? Body { get; set; }

        /// <summary>Test steps: the answer was too large to send for checking, so Body is empty.</summary>
        public bool TooLarge { get; set; }

        /// <summary>One result per step that ran, in order (multi-step proposals).</summary>
        public List<ResultBody>? Steps { get; set; }
    }
}
