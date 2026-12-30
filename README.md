# Agent Access for Jellyfin

Gives AI assistants and scripts their own low-power, revocable access to a Jellyfin server, so they can help
diagnose and manage it without an administrator API key, a password, or the ability to change anything on their own.

- **An agent reads only what you allow.** Each token has scopes. Basic server, plugin, task and library information is
  on by default. Logs, the activity log, sessions, users, settings and library contents are off until you allow them,
  for the token's lifetime or for a set time.
- **Secrets never leave the server.** Passwords, API keys, tokens, email addresses and private network addresses are
  replaced in everything an agent reads, whatever its scopes. User and device names become stand-ins (`user-3f9a`,
  `device-0b12`) unless you allow real names.
- **Every change needs your approval.** An agent can't change anything itself. It sends a *proposal*: one Jellyfin API call, or
  several in order (20 at most, unless you change the limit). The proposal must say what it runs, why, and which sensitive information it touches. It waits
  in the Dashboard until you press **Approve and run**, and then runs from your browser with your own sign-in. The plugin never holds an
  administrator key.

- **It can hide everything.** A token set to **Hide everything** reads nothing about your server. The agent names what to
  change or check, the server does the work and checks it, and the agent gets back whether it worked. New tokens start
  this way.
- **It undoes what breaks.** Settings changed by name are checked afterwards and put back by themselves when something
  stopped working. Network changes come back after 5 minutes unless you press **Keep**.

![The "Waiting for you" tab with four requests from an agent](docs/screenshots/waiting.png)

## Contents

- [How it works](#how-it-works)
- [Install](#install)
- [Set up a token](#set-up-a-token)
- [The Dashboard page](#the-dashboard-page)
- [What an agent can read](#what-an-agent-can-read)
- [What is always hidden](#what-is-always-hidden)
- [How an agent proposes changes](#how-an-agent-proposes-changes)
- [Hide everything](#hide-everything)
- [Ready-made checks](#ready-made-checks)
- [Long jobs](#long-jobs)
- [Threads](#threads)
- [API reference with real responses](#api-reference-with-real-responses)
- [Errors](#errors)
- [Instructions to give an AI assistant](#instructions-to-give-an-ai-assistant)
- [Compatibility](#compatibility)
- [Security measures](#security-measures)
- [Build](#build)

## How it works

```
 Agent (AI assistant or script)                      Jellyfin + Agent Access                      You (administrator)
 ───────────────────────────────                     ─────────────────────────                     ───────────────────
 GET  /AgentAccess/Api/...    ── X-Agent-Token ──▶   checks token, address, rate, scope
                              ◀── redacted JSON ──   reads Jellyfin directly, hides secrets
 POST /AgentAccess/Api/Proposals ───────────────▶   checks the call against the rules  ──▶   card on "Waiting for you"
                                                                                                  Approve and run
                                                     result stored (redacted)            ◀──   runs in your browser,
 GET  /AgentAccess/Api/Proposals/{id} ◀──────────                                                 with your sign-in
```

- Agents only ever talk to `/AgentAccess/Api/*`, with the token in the `X-Agent-Token` header. The token isn't a
  Jellyfin sign-in and doesn't work anywhere else in Jellyfin.
- Reads come straight from Jellyfin's own services and pass through a redaction step. No scope can turn that step off.
- Changes are stored as proposals. When you approve one, the Dashboard page makes the Jellyfin API call from your
  browser with your session, then reports the result back to the plugin. A copied agent token can't do that.
- Settings changed by name (`changeSettings`), long jobs (`runJob`) and title refreshes run on the server instead, and only after you approve
  them. The server checks a settings change afterwards and puts the old values back by itself if something broke.

## Install

1. In Jellyfin, go to **Dashboard → Plugins → Repositories** and add the KyleRobi catalog:
   `https://raw.githubusercontent.com/kylerobi/jellyfin-plugin-repo/main/manifest.json`
2. Install **Agent Access** from the catalog and restart Jellyfin.
3. Open **Dashboard → Plugins → Agent Access**.

Requires Jellyfin 12.

**Tabs and Menus:** Agent Access is meant to run together with [Tabs and Menus](https://github.com/kylerobi/jellyfin-plugin-tabs-and-menus). If that plugin is missing, the settings page offers to install it; if you still have Custom Tabs, it offers to replace it and keeps your tabs and settings. Agent Access works without it too.

## Set up a token

1. On the **Tokens** tab, press **New token**. Give it a name, an expiry, the scopes it needs and, ideally, the one IP
   address it will be used from. Untick **Can propose changes** for a read-only token.

   ![New token form with name, expiry, scopes, allowed addresses and rate limit](docs/screenshots/new-token.png)

2. Copy the secret. It's shown once; only a SHA-256 fingerprint of it is stored.

   ![The secret shown once after creating a token (blurred here)](docs/screenshots/token-secret.png)

3. Don't paste the secret into a chat or a prompt. Save it on the machine that will use it instead.

### For an AI assistant: locked install (recommended)

[`client/install-locked.sh`](client/install-locked.sh) gives the token to a separate system account. The assistant's
own account can make calls with it but can't read it, so the secret never shows up in the assistant's output or
logs:

```sh
git clone https://github.com/kylerobi/jellyfin-plugin-agent-access
sudo bash jellyfin-plugin-agent-access/client/install-locked.sh <assistant-account> http://<jellyfin-address>:8096
# asks for the token at a hidden prompt
```

This sets up:

| Item | Owner and mode | Purpose |
| --- | --- | --- |
| system user `agent-access` | no login shell | owns the token |
| `/etc/agent-access/token` | `agent-access`, 600 | the secret |
| `/etc/agent-access/env` | root, 644 | the Jellyfin address (the caller can't change it) |
| `/usr/local/bin/agent-access` | root, 755 | the client |
| `/etc/sudoers.d/agent-access` | root, 440 | lets `<assistant-account>` run only that client as `agent-access` |

The assistant then runs, from its own account:

```sh
agent-access GET /Me
agent-access GET '/Logs/log_20261214.log?tail=200&contains=error'
agent-access POST /Proposals '{"title":"...","description":"...","reason":"...","sensitiveInfo":[],"method":"POST","path":"/Library/Refresh"}'
```

The client accepts only GET, POST and DELETE and a path made of safe characters (no `..`). It sends the body as text on standard input, so a
body can't make it upload a local file. This protects the token only if the assistant's account can't become root.
To remove everything, run `sudo bash client/install-locked.sh --remove`.

### For your own scripts

Keep the token in a file only your account can read and use [`client/agent-access.sh`](client/agent-access.sh). It
reads the file, so the token never appears in a command line, shell history or output:

```sh
mkdir -p ~/.config/agent-access
nano ~/.config/agent-access/token      # paste the secret, save
chmod 600 ~/.config/agent-access/token
export AGENT_ACCESS_URL=http://<jellyfin-address>:8096
./agent-access.sh GET /Help
```

With plain curl, send the header and nothing else:

```sh
curl -H "X-Agent-Token: $(cat ~/.config/agent-access/token)" http://<jellyfin-address>:8096/AgentAccess/Api/Me
```

## The Dashboard page

The page has seven tabs. The top bar shows how many tokens are active and has two emergency buttons. **Pause all access** refuses every token and blocks approvals until you resume. **Revoke all tokens** ends every token for good.

### Waiting for you

Each card shows something a token asked for. Every change card has these parts:

- **What it runs**: the agent's own description.
- **Why**: the agent's reason.
- **Sensitive information it needs**: what the agent says it needs or touches. Below it, **Also noticed by Agent
  Access** lists things the plugin found itself: hidden values reused, user accounts touched, invisible characters
  removed from the text, and which sensitive scopes the token holds right now.
- Each call's method and path, with a **Now / After** table for settings changes. The plugin compares against the
  current settings when you open the page, so you see exactly what will change. The full body is under **Body sent**.
- A red box for risky calls: network settings, users, restarts, code-running changes and destructive changes.

A settings change:

![Card for a settings change with a Now/After table](docs/screenshots/card-settings-change.png)

Settings changed by name come as one table with the current and new values, which only you see. If a value can't work, such
as a folder that doesn't exist, the card says so and can't be approved. See
[Changing settings by name](#changing-settings-by-name).

A network change can lock you out, so approving it isn't the end. It then shows **Keep** and **Undo now** at the top of this tab,
with a countdown of 5 minutes. Check that you still reach Jellyfin the way you need to, then press **Keep**. If you do nothing,
the old settings come back by themselves. A change that needs a restart (ports, HTTPS, addresses to listen on, known
proxies) shows **Restart Jellyfin now** first, and the 5 minutes start after the restart. Just before the restart, Agent Access checks
once more that the port is free and the certificate opens, and puts the old settings back if not. If Jellyfin stops while it starts with the
new settings, start it again: the old ones are then put back. See
[Getting back in by hand](#getting-back-in-by-hand) if even that doesn't help.

With [Restart When Idle](https://github.com/kylerobi/jellyfin-plugin-restart-when-idle) installed, **Restart Jellyfin now** waits until nobody
is streaming, and the 5 minutes start after that restart. The restart that undoes a change nobody kept never waits, because
you may be locked out: it cuts off anyone who is streaming.

A long job, such as a library scan, shows a progress bar and a **Stop** button here while it runs. You can close the page.

A multi-step proposal. The steps run in order and stop at the first failure:

![Card for a two-step proposal](docs/screenshots/card-multi-step.png)

Installing or updating a plugin. The card names the plugin, the version and where it comes from, and reminds you that Jellyfin needs a restart:

![Card for installing a plugin](docs/screenshots/card-install-plugin.png)

Adding a plugin repository. The card names the new source; the body keeps every existing repository:

![Card for adding a plugin repository](docs/screenshots/card-add-repository.png)

Running a scheduled task. The card says what the task does, when it last ran, and adds a caution for heavy or deleting tasks:

![Card for running a scheduled task](docs/screenshots/card-run-task.png)

Restarting Jellyfin. The card says so in red, shows how many people are watching right now, and the button reads
**Approve and restart Jellyfin**:

![Card for restarting Jellyfin](docs/screenshots/card-restart.png)

When you approve it, everyone signed in sees a warning first (30 seconds by default), then a reminder 10 seconds
before, and then Jellyfin restarts. The result is recorded once the server is back.

![The warning people see before a restart](docs/screenshots/restart-warning-viewer.png)

A code-running change. These appear only if you allow them in **Settings**, and they always show the whole body:

![Card for a CSS change with a red warning](docs/screenshots/card-code-change.png)

A request to read more. A scope can be allowed for a set time (1 hour, 24 hours, 7 days or the token's lifetime). A scope asked
for inside a thread ends when that thread closes.

![Card asking to read the activity log for one hour](docs/screenshots/card-scope-request.png)

A request to read one plugin's settings. **Allow** ticks that plugin on the **Plugin settings** tab:

![Card asking to read the TMDb plugin's settings](docs/screenshots/card-plugin-settings-request.png)

You can add a note for the agent with **Approve and run**, **Allow** or **Reject**. The agent sees the note when it reads the proposal.
Proposals expire if nobody decides (after 72 hours by default).

### Threads

A thread groups one piece of work: the agent's goal, its progress updates, your replies, and the proposals and requests
filed under it. You can reply, close the thread, or move it to another active token (for example, after the
first token was revoked or replaced).

![A thread with an agent update, a granted scope and a finished proposal](docs/screenshots/thread.png)

### Tokens

**Hide everything** is ticked for a new token. Untick it to choose what the token can read. Tokens made before this option
existed keep their scopes. See [Hide everything](#hide-everything).

Each token shows its scopes, with time-limited ones in amber, plus where it may be used from and when and where it
was last used. The buttons:

- **Pause** refuses the token until you press **Resume**. Its scopes, threads and waiting proposals are kept, but you
  can't approve its proposals while it's paused.
- **Edit** changes the token's scopes, addresses or rate, or extends it.
- **New secret** replaces the secret. The old one stops working at once.
- **Revoke** ends the token for good and rejects its waiting proposals.

![Tokens tab](docs/screenshots/tokens.png)

### Plugin settings

Choose which plugins' settings tokens can read. A token needs two things: the **Settings** scope, and the plugin
ticked here. Changes save at once. **Allow all** and **Clear all** do what they say. Plugins that keep people's email
addresses (Account Requests, Password Reset, Email Hub) are marked *addresses hidden* and get extra hiding (see
[What is always hidden](#what-is-always-hidden)). They are ticked by default. Agent Access's own settings can never be
read.

![Plugin settings tab](docs/screenshots/plugin-settings.png)

### History and Audit log

**History** keeps every decided proposal and request, with who decided it, when, and the HTTP status and start of the
response (redacted). A multi-step proposal shows each step's result. A settings change shows its checks and has an
**Undo this change** button for 30 days. **Clear history** also removes the old values kept for it.

![A finished proposal in History](docs/screenshots/history-result.png)

The **Audit log** records every request, refusal, proposal and decision, with the time, the token and the address.

![Audit log](docs/screenshots/audit.png)

### Settings

![Settings tab](docs/screenshots/settings.png)

| Setting | Default | What it does |
| --- | --- | --- |
| Show waiting count on avatar | on | Badge on administrators' avatars and an **Agent Access (N waiting)** entry in the profile menu. |
| New tokens expire after | 7 days | Default expiry for new tokens. |
| Longest a token can last | 30 days | Upper limit for any token, including when you extend one. |
| Requests per minute per token | 60 | Rate limit. A token can have its own lower limit. |
| Proposals expire after | 72 hours | Undecided proposals and requests expire after this. |
| Most steps in one proposal | 20 | From 1 to 100. Also counts for tests. Only an administrator can change it. |
| Most waiting proposals per token | 20 | Above this, new proposals are refused. |
| Keep the audit log for | 30 days | |
| Warn people before a restart | 30 seconds | On-screen warning to everyone signed in before an approved restart. 0 restarts at once. |
| Wrong tokens before an address is locked out | 10 | Counted over 10 minutes; the lockout lasts 15 minutes. Revoked tokens count too. Expired tokens count only past the requests-per-minute limit. |
| Allow plugin installs and repositories | off | Installing or updating catalog plugins and changing the plugin repository list, without allowing the other code-running changes. |
| Allow code-running proposals | off | Plugin installs, plugin repositories, Branding CSS and login text, script/CSS/HTML plugins (JavaScript Injector, Tabs and Menus and similar), making a user an administrator. |
| Allow destructive proposals | off | Any DELETE, shutdown, `/delete`, `/remove`, `/uninstall`, disabling a user. |
| Also never allow proposals to these API paths | empty | Extra blocked path prefixes, one per line. |

### Badge

When proposals are waiting, administrators see a count on their avatar and an entry in the profile menu that opens
the page. The badge sits in the avatar's bottom-right corner and uses its own class names, so it works alongside other
plugins that badge the avatar or add menu entries (such as Plugin Update Notifier).

![Avatar badge](docs/screenshots/badge.png)

![Profile menu entry](docs/screenshots/badge-menu.png)

## What an agent can read

| Scope | Key | Default | What it reads |
| --- | --- | --- | --- |
| Server status | `system` | on | Jellyfin version, operating system, whether a restart is pending. |
| Plugins | `plugins` | on | Installed plugins, versions, status, and whether their settings are readable. |
| Scheduled tasks | `tasks` | on | Tasks, their state and last result. |
| Library overview | `libraries` | on | Library names, types and item counts. |
| Library contents | `items` | off | Search titles, metadata and image status. |
| Server logs | `logs` | off | Jellyfin's log files (tail and search). |
| Activity log | `activity` | off | Sign-ins, playback, errors. |
| Active sessions | `sessions` | off | What is playing, on which device, and how. |
| Users | `users` | off | Accounts and permissions (never passwords). |
| Settings | `config` | off | Server settings and the settings of plugins ticked on **Plugin settings**. |
| File paths | `paths` | off | Real file and folder paths instead of labels. |
| Server addresses | `hosts` | off | Host names and private addresses in service URLs and mail and directory server settings. |
| Real user and device names | `usernames` | off | Real names instead of `user-xxxx` / `device-xxxx`. |

## What is always hidden

These are replaced in **everything** a token reads: settings, logs, the activity log, sessions and the results of approved
changes. No scope turns this off.

| What | Shown as |
| --- | --- |
| Passwords, PINs, API keys, tokens, client secrets, private and license keys, JWTs, cookies, `Authorization` headers, `user:pass@` and `token@` in URLs, one-time link secrets (after `#`, or `token=`/`code=` in a query) | `__REDACTED:secret, set, 35 chars__` in settings, `[redacted]` in text |
| Sign-ins in IPTV and other stream addresses: the whole address of a saved playlist, feed or TV guide, the path of a stream or playlist file, and `username=` or `mac=` in a query | `__REDACTED:stream address, set__` in settings, `http://host/[redacted]` in text |
| Email addresses (also written as `%40`, `%2540`, `&#64;`, `&#x40;` or `\u0040`) | `__REDACTED:email, valid__` in settings, `[redacted-email]` in text |
| IP addresses (except loopback and the standard private ranges such as `192.168.0.0/16`) | `__REDACTED:ip, valid__` in settings, `[redacted-ip]` in text |

And unless the token has the matching scope:

| What | Without the scope | Scope |
| --- | --- | --- |
| User names, user ids, device names | `user-3f9a`, `__REDACTED:user id, user-3f9a__`, `device-0b12` | `usernames` / `users` |
| Service URLs on private hosts | `__REDACTED:url, http, port 5055, path /seerr, host is an IP__` (long parts, and all but the first in a deeper path, show as `…`) | `hosts` |
| Mail, directory and other server host names | `__REDACTED:host, set__` | `hosts` |
| File and folder paths | `[data-folder]`, `[log-folder]`, `[library:Movies]/…` in text; `__REDACTED:path, set__` in settings | `paths` |

Plugins that keep people's email addresses (Account Requests, Password Reset, Email Hub) also hide user names, sender names,
recipients and mail servers in their settings. Emails written inside their templates and CSS are hidden, and the
rest of the text is left as it is.

### Stand-in values

A hidden setting isn't blanked. It reads as a marker that says what kind of value it was and whether the value looks
right, so an agent can still spot mistakes without seeing the value:

| Marker | Meaning |
| --- | --- |
| `__REDACTED:email, valid__` | One well-formed address. |
| `__REDACTED:email, INVALID__` | Something that isn't an address (a typo, a missing domain). |
| `__REDACTED:email, 2 addresses, 1 INVALID__` | A list where one entry is wrong. |
| `__REDACTED:secret, set__` | A password is set (its length is never given). |
| `__REDACTED:secret, set, 42 chars__` | A key of that length. |
| `__REDACTED:secret, set, 33 chars, SPACES at start or end__` | A key pasted with stray spaces, a common cause of failures. |
| `__REDACTED:ip, valid__` / `__REDACTED:ip, INVALID__` | An address or range. |
| `__REDACTED:url, https, port 443, path /api, host is a name__` | A URL, with only its non-identifying parts. |
| `__REDACTED:name, set__` | A person's or sender's name. |
| `__REDACTED:text, set__` | Other hidden text. |

Empty settings stay empty, so "not set" is always visible.

When an agent sends a marker back in a proposal, it means "keep the current value". When you approve, the
Dashboard page fills in the real value from the current settings, so the agent never needs to know it.

Real example: Account Requests settings as an agent reads them.

```json
{
  "CaptchaEnabled": true,
  "TurnstileSiteKey": "0x4AAAAAAAexample00000",
  "TurnstileSecretKey": "__REDACTED:secret, set, 33 chars, SPACES at start or end__",
  "SeerrEnabled": true,
  "SeerrUrl": "__REDACTED:url, http, port 5055, host is an IP__",
  "SeerrApiKey": "__REDACTED:secret, set, 42 chars__",
  "SmtpHost": "__REDACTED:text, set__",
  "SmtpPort": 587,
  "SmtpUsername": "__REDACTED:email, valid__",
  "SmtpPassword": "__REDACTED:secret, set__",
  "SmtpFromAddress": "__REDACTED:email, valid__",
  "SmtpFromName": "__REDACTED:name, set__",
  "AdminNotifyEmail": "__REDACTED:email, 2 addresses, 2 INVALID__",
  "EmailOnApprove": false
}
```

A log line read without the `paths` scope:

```
[INF] MediaBrowser.Providers.Movies.MovieMetadataService: Error in "The Open Movie Database" for "[library:Movies]/Signal Lost (2017)/Signal Lost (2017).mkv"
```

## Hide everything

A token with **Hide everything** ticked reads nothing about your server, whatever its scopes are. It still gets work done,
because it only has to name things:

- It can propose anything that any other token can. You see the current values, the lists and the details; the agent doesn't.
- It gets back the state, whether each check passed, and counts. It never gets what Jellyfin answered.
- `GET /Settings` still lists the names, types and choices of settings, but not their values, and not which plugins,
  libraries or tasks you have.
- It can't ask for scopes. If it is stuck, it asks for the details of one check or proposal, and you decide what to share.

When an agent needs to know more, it can ask. A **Share details** request then shows under **Waiting for you**, with the reason and
a text box with what was found. Passwords, keys, addresses and user names are already hidden. Edit the text, then press
**Approve and share**, or **Reject**. The agent gets exactly that text and nothing else. You can also share without being asked:
press **Share details with the agent** in History. To change or take back what you shared, use the same place.

What it can still find out: whether a library, plugin or task that it names exists, because a wrong name is refused right
away so that it can correct it. Whether a user exists is never told. A check's counts and the outcome of a change also say a
little about your server, such as "1 of 3 disks has less than 5 GB free". Anything written in the chat with the agent is
outside this plugin's control.

It also saves the agent work: one short proposal, one request that waits for the result, and no settings to read or
compare.

## Ready-made checks

`GET /Checks/all`, or one of these by name. They only read, so they need no scope and no approval:

| Check | What it looks at |
| --- | --- |
| `server` | Jellyfin and its web client answer, no restart is pending, and library folders can be reached. |
| `plugins` | Plugins that failed to load or don't support this Jellyfin version. |
| `metadata` | Metadata sites that kept answering with errors in the last 24 hours. |
| `playback` | A one-second test video can be encoded with the saved settings, and videos that failed in the last 24 hours. |
| `tasks` | Scheduled tasks whose last run failed. |
| `disk` | Disks with less than 5 GB free. |

The agent gets `OK` or `ATTENTION` and a count:

```json
{
  "Id": "5cfc0e0e6f0c4e4bb2c7ac5f5cf1ae0a",
  "Results": [
    { "Check": "plugins", "Result": "ATTENTION", "Summary": "2 plugins need attention." }
  ],
  "Next": "Only the administrator sees the details. To ask for them: POST /AgentAccess/Api/Proposals/{Id}/ShareRequest { \"reason\": \"...\" }. If they agree, the text is in Shared in GET /AgentAccess/Api/Proposals/{Id}."
}
```

Which plugins, and why, is in History, only for you. The agent can ask for it. An answer is reused for a minute.

## Long jobs

```json
{
  "title": "...", "description": "...", "reason": "...", "sensitiveInfo": [],
  "runJob": { "job": "scanLibrary", "target": "Movies", "maxHours": 6 }
}
```

| Job | What it does |
| --- | --- |
| `scanLibrary` | Finds new, changed and removed files in one library. |
| `fillInLibrary` | Looks up missing details and images in one library. Nothing that is already there is replaced. |
| `runTask` | Runs a scheduled task by its name. |

- `target` is the library's or task's name. Libraries need the `libraries` scope and tasks the `tasks` scope, unless the
  token hides everything.
- It runs on the server, one job at a time, and ends after `maxHours` (1 to 48, normally 6), when you press **Stop**, or
  when access is paused or the token is revoked. A job that a restart cuts off is marked as failed and isn't started again.
- `fillInLibrary` stops when a metadata site answers with 5 errors. `ignoreErrorsFrom` names sites to leave out of that.
- The server is checked afterwards, as it is after a settings change. The agent gets the percentage, counts and the names
  of metadata sites that answered with errors, so it can suggest leaving one out.

## How an agent proposes changes

A proposal is one Jellyfin API call (POST, PUT, DELETE or PATCH, with a path relative to the server root), or `steps`
with several calls. Four fields are required, because they are what you read before approving:

| Field | Required | What it is for |
| --- | --- | --- |
| `title` | yes | One line naming the change. |
| `description` | yes | What it runs and what will change, in plain words. |
| `reason` | yes | Why it's needed. |
| `sensitiveInfo` | yes | A list of sensitive information it needs or touches (user accounts, hidden settings, paths, logs, personal data), or `[]` for none. |
| `method`, `path`, `body` | one call | The Jellyfin API call. |
| `steps` | several calls | `[{ "description", "method", "path", "body" }, …]`, run in order, stopping at the first failure. At most 20, or what the administrator set under **Settings → Most steps in one proposal** (up to 100). |
| `changeSettings` | instead of a call | See [Changing settings by name](#changing-settings-by-name). The easiest way to change settings. |
| `runJob` | instead of a call | See [Long jobs](#long-jobs). |
| `refreshTitles` | instead of a call | See [Refreshing shows with untranslated titles](#refreshing-shows-with-untranslated-titles). |
| `threadId` | no | Files the proposal under a thread. |

To change settings, use `changeSettings` where you can. Otherwise read the whole object from `Config`, change what's needed, and send the whole object back,
markers included.

### What is refused

| Rule | Code | Can you change it? |
| --- | --- | --- |
| Sign-in, passwords, API keys (`/Auth`), first-run setup, backups, Agent Access itself | `proposal_blocked` | No |
| Paths you list under **Also never allow proposals to these API paths** | `proposal_blocked` | Yes |
| Plugin installs and updates, plugin repository changes | `plugin_installs_disabled` | Settings → allow plugin installs and repositories (or allow code-running proposals) |
| Other code-running changes (Branding CSS, script/CSS plugins, making administrators) | `code_changes_disabled` | Settings → allow code-running proposals |
| Installing or updating Agent Access itself | `proposal_blocked` | No; update it from the Dashboard |
| Destructive changes (DELETE, shutdown, `/delete`, `/remove`, `/uninstall`, disabling a user) | `destructive_changes_disabled` | Settings → allow destructive proposals |

All of these are checked when the proposal arrives and again when you approve it. Invisible and text-direction
characters are removed from everything an agent writes, so a card can't be made to read differently from what it does.
The card says when this happened.

## Plugins, repositories, scheduled tasks and restarts

These are ordinary proposals with extra help on both sides.

**Installing or updating a plugin.** `GET /Packages` lists what the server's repositories offer, with the installed
version, whether an update is available, and the exact call to propose. Plugin names with spaces are sent
percent-encoded (`Custom%20Tabs`). Turn on **Allow plugin installs and repositories** in Settings first. Each install
still needs your approval and a Jellyfin restart. Agent Access can't install or update itself; update it from the
Dashboard.

**Adding a repository.** `POST /Repositories` replaces the whole list, so the agent reads `GET /Repositories`, adds the
new entry and sends the whole list back. The card names each added source, and says how many would be removed if any are missing.

**Running or stopping a scheduled task.** `GET /Tasks` gives each task's description, last result, a caution for
heavy or deleting tasks, and the calls to propose: `POST /ScheduledTasks/Running/{id}` to run it,
`DELETE /ScheduledTasks/Running/{id}` to stop it while it runs (stopping isn't treated as destructive).

**Restarting Jellyfin.** Propose `POST /System/Restart` on its own, or as the last step of a multi-step proposal (for
example, after a plugin install). A restart anywhere but last is refused, because later steps would run while the
server is down. After approval, read `GET /Proposals/{id}` once the server is back.

## Threads

A token is like a project, and threads are the pieces of work in it. An agent starts a thread with a title and goal,
posts updates while it works, and adds `threadId` to its proposals and scope requests. You reply on the **Threads** tab,
and the agent reads your replies with `GET /Threads/{id}`.

Closing a thread (you or the agent) cancels anything still waiting in it and ends read access granted for that thread
only, so access asked for one task doesn't outlive it. A token can have up to 20 open threads, and each thread accepts up to 30 updates an hour.

## API reference with real responses

All paths are under `/AgentAccess/Api`. Every request needs the `X-Agent-Token` header. Requests are limited to 1 MB.
`GET /Help` returns the whole reference as JSON, including every scope and error code.

| Request | Scope |
| --- | --- |
| `GET /Help`, `GET /Me` | any token |
| `GET /Checks`, `GET /Checks/{name}`, `GET /Checks/all` | any token |
| `GET /Settings?area=&target=&search=` | any token; `plugins` for plugin settings |
| `GET /System` | `system` |
| `GET /Plugins` | `plugins` |
| `GET /Tasks` | `tasks` |
| `GET /Packages?search=` | `plugins` |
| `GET /Repositories` | `plugins` |
| `GET /Libraries` | `libraries` |
| `GET /Items?search=&type=&libraryId=&missingPrimary=true&start=0&limit=50` | `items` |
| `GET /Logs`, `GET /Logs/{file}?tail=500&contains=error` | `logs` |
| `GET /Activity?start=0&limit=100&since=2026-01-01T00:00:00Z` | `activity` |
| `GET /Sessions` | `sessions` |
| `GET /Users` | `users` |
| `GET /Config/Server`, `GET /Config/Server/Keys`, `GET /Config/Server/{key}` | `config` |
| `GET /Config/Plugins/{idOrName}` | `config` + plugin ticked |
| `POST /Proposals`, `GET /Proposals`, `GET /Proposals/{id}?wait=50`, `DELETE /Proposals/{id}` | can propose |
| `POST /ScopeRequests` | any token |
| `GET /Threads`, `GET /Threads/{id}`, `POST /Threads`, `POST /Threads/{id}/Updates`, `POST /Threads/{id}/Close` | any token |

Proposal paths may use percent-encoding for spaces and other ordinary characters (`%20`); encoded slashes, dot-segments
and control characters are refused. Plugin ids are accepted with or without dashes or braces, in any case, or as the exact plugin name.

The responses below come from a test server. Long ones are shortened with `…`.

### `GET /Me`: who am I and what can I do

```json
{
  "Name": "Server helper",
  "ExpiresUtc": "2026-12-21T16:29:30Z",
  "CanPropose": true,
  "Scopes": [
    { "Key": "system", "Label": "Server status", "Sensitive": false, "Allowed": true },
    { "Key": "logs", "Label": "Server logs", "Sensitive": true, "Allowed": true },
    { "Key": "items", "Label": "Library contents", "Sensitive": true, "Allowed": false },
    …
  ],
  "PendingProposals": 0,
  "OpenThreads": 0,
  "PluginSettings": [
    {
      "Id": "e7320961-a331-4df7-83c5-419a2475020b",
      "Name": "Account Requests",
      "Readable": true,
      "Code": "readable",
      "Reason": "Readable; addresses, user names and secrets are hidden.",
      "ContactFieldsHidden": true,
      "CanPropose": true
    },
    {
      "Id": "a629c0da-fac5-4c7e-931a-7174223f14c8",
      "Name": "AudioDB",
      "Readable": false,
      "Code": "plugin_settings_not_ticked",
      "Reason": "The administrator hasn't ticked AudioDB as readable.",
      "AdminSetting": "Dashboard → Plugins → Agent Access → Plugin settings tab → tick the plugin (or Allow all); it saves at once",
      "ContactFieldsHidden": false,
      "CanPropose": true
    },
    …
  ]
}
```

### `GET /System`

```json
{
  "ServerName": "Media Server",
  "Version": "12.4.0",
  "OperatingSystem": "Ubuntu 24.04.5 LTS",
  "Architecture": "X64",
  "DotNet": ".NET 10.0.14",
  "InContainer": false,
  "HasPendingRestart": false,
  "StartedUtc": "2026-12-14T16:30:25Z",
  "Plugins": 9,
  "Libraries": 1
}
```

### `GET /Plugins`

```json
[
  {
    "Name": "Account Requests",
    "Id": "e7320961a3314df783c5419a2475020b",
    "Version": "1.0.0.0",
    "Status": "Active",
    "IsEnabledAndSupported": true,
    "RestartRequired": false,
    "HasSettings": true,
    "SettingsReadable": true,
    "SettingsAccess": "readable"
  },
  …
]
```

### `GET /Libraries`

```json
{
  "Libraries": [ { "Name": "Movies", "ItemId": "f137a2dd21bbc1b99aa5c0f6bf02a805", "CollectionType": "movies", "Items": 5 } ],
  "Totals": { "Movie": 5, "Series": 0, "Episode": 0, "MusicAlbum": 0, "Audio": 0, "Book": 0 }
}
```

### `GET /Tasks`

```json
[
  {
    "Id": "7738148ffcd07979c7ceb148e06b3aed",
    "Key": "RefreshLibrary",
    "Name": "Scan Media Library",
    "Category": "Library",
    "Description": "Scans your media library for new files and refreshes metadata.",
    "State": "Idle",
    "LastResult": { "Status": "Completed", "StartTimeUtc": "2026-12-14T16:29:30Z", "EndTimeUtc": "2026-12-14T16:29:33Z", "ErrorMessage": "", "LongErrorMessage": "" },
    "Caution": "Scans every library. It can take a long time and load the server and disks.",
    "Run": "POST /ScheduledTasks/Running/7738148ffcd07979c7ceb148e06b3aed  (as a proposal)",
    "Stop": "DELETE /ScheduledTasks/Running/7738148ffcd07979c7ceb148e06b3aed  (as a proposal, while it runs)"
  },
  …
]
```

### `GET /Packages?search=Custom`

```json
[
  {
    "Name": "Tabs and Menus",
    "Id": "fbacd0b6-fd46-4a05-b0a4-2045d6a135b0",
    "Category": "General",
    "Overview": "Add, reorder and restyle tabs in the Jellyfin web client.",
    "UpdateAvailable": false,
    "Versions": [
      { "Version": "1.0.2.0", "TargetAbi": "12.0.0.0", "RepositoryName": "KyleRobi", "Changelog": "- Fixes tabs being saved twice (and shown twice in the header) after the settings page was opened again. …" },
      …
    ],
    "Install": "POST /Packages/Installed/Custom%20Tabs?assemblyGuid=fbacd0b6fd464a05b0a42045d6a135b0&version=1.0.2.0"
  }
]
```

`InstalledVersion` appears when the plugin is installed, and `UpdateAvailable` is true when a newer compatible version exists. Only versions that fit the server's Jellyfin version are listed. `Install` is empty (with a `Note`) for Agent Access
itself and for plugins with no compatible version.

### `GET /Repositories`

```json
[
  { "Name": "Jellyfin Stable", "Url": "https://repo.jellyfin.org/files/plugin/manifest.json", "Enabled": true },
  { "Name": "KyleRobi", "Url": "https://raw.githubusercontent.com/kylerobi/jellyfin-plugin-repo/main/manifest.json", "Enabled": true }
]
```

Repositories on private hosts read as `__REDACTED:url, …__` without the `hosts` scope; send them back as they are.

### `GET /Logs` and `GET /Logs/{file}`

```json
[ { "Name": "log_20261214.log", "Size": 102539, "ModifiedUtc": "2026-12-14T16:30:31Z" } ]
```

```json
{
  "Name": "log_20261214.log",
  "MatchingLines": 25,
  "Returned": 3,
  "Text": "[2026-12-14 16:29:33.327 +00:00] [ERR] [22] MediaBrowser.Providers.Movies.MovieMetadataService: Error in \"The Open Movie Database\" for \"[library:Movies]/Signal Lost (2017)/Signal Lost (2017).mkv\"\n…"
}
```

### `GET /Config/Server/Keys` and `GET /Config/Server/network`

```json
[ "branding", "database", "encoding", "livetv", "metadata", "network", "xbmcmetadata" ]
```

```json
{
  "BaseUrl": "",
  "EnableHttps": false,
  "CertificatePassword": "",
  "InternalHttpPort": 8096,
  "AutoDiscovery": true,
  "EnableRemoteAccess": true,
  "LocalNetworkSubnets": [ "__REDACTED:ip, valid__" ],
  "KnownProxies": [ "__REDACTED:ip, valid__" ],
  …
}
```

### `POST /Threads`, `POST /Threads/{id}/Updates`, `GET /Threads/{id}`

```json
POST /Threads
{ "title": "Tidy up sign-up emails", "goal": "Account approval emails are not arriving. Find out why and fix the mail settings." }
```

```json
POST /Threads/{id}/Updates
{ "text": "Reading the Account Requests settings. The sender address looks fine; the admin notification address is marked INVALID." }
```

`GET /Threads/{id}` after the administrator replied and approved two requests:

```json
{
  "Id": "6223b3bda1c5475c938d20ac0b72acf4",
  "Title": "Tidy up sign-up emails",
  "Goal": "Account approval emails are not arriving. Find out why and fix the mail settings.",
  "Status": "Open",
  "Updates": [
    { "Utc": "2026-12-14T16:31:27Z", "From": "agent", "Text": "Reading the Account Requests settings. The sender address looks fine; the admin notification address is marked INVALID." },
    { "Utc": "2026-12-14T16:34:34Z", "From": "administrator", "Text": "Thanks. The notification address has a typo; I will fix that one myself." }
  ],
  "Proposals": [
    { "Id": "04d045c5eb49493eb5259b2943078656", "Kind": "Change", "Title": "Turn on approval emails in Account Requests", "Status": "Done" },
    { "Id": "086e7dbe8bb1468c8dac97e60fc7bb83", "Kind": "Scope", "Title": "Allow reading: Activity log", "Status": "Done" }
  ],
  "ScopesForThread": [ "activity" ]
}
```

`POST /Threads/{id}/Close` with `{ "text": "summary" }` closes it.

### `POST /ScopeRequests`

Ask for a scope (optionally for a set number of hours, and for one thread):

```json
{ "scope": "activity", "reason": "To see whether Jellyfin logged an error when the last approval email was sent.", "hours": 1, "threadId": "6223b3bd…" }
```

```json
{
  "Id": "086e7dbe8bb1468c8dac97e60fc7bb83",
  "ThreadId": "6223b3bda1c5475c938d20ac0b72acf4",
  "Kind": "Scope",
  "Status": "Pending",
  "Title": "Allow reading: Activity log",
  "Reason": "To see whether Jellyfin logged an error when the last approval email was sent.",
  "Scope": "activity",
  "Hours": 1,
  "CreatedUtc": "2026-12-14T16:31:27Z",
  "ExpiresUtc": "2026-12-17T16:31:27Z"
}
```

Ask for one plugin's settings to become readable:

```json
{ "pluginId": "TMDb", "reason": "To check why movie posters are fetched in the wrong language." }
```

```json
{ "Id": "10278c09c97f4eb78e796188929eecd8", "Kind": "Scope", "Status": "Pending", "Title": "Allow reading settings: TMDb", "Scope": "plugin-settings:b8715ed16c4745289ad3f72deb539cd4", … }
```

### `POST /Proposals`

One call, filed under a thread:

```json
{
  "threadId": "6223b3bda1c5475c938d20ac0b72acf4",
  "title": "Turn on approval emails in Account Requests",
  "description": "Saves the Account Requests settings with \"Email on approve\" turned on. Every other setting is sent back unchanged; hidden values (mail password, API keys, addresses) keep their current values.",
  "reason": "Approval emails never arrive because sending them is turned off; the mail server settings themselves look complete.",
  "sensitiveInfo": [
    "Account Requests mail settings (hidden values are kept as they are, not read)",
    "People who are approved from now on get an email at the address they signed up with"
  ],
  "method": "POST",
  "path": "/Plugins/e7320961-a331-4df7-83c5-419a2475020b/Configuration",
  "body": { "…": "the whole object from GET /Config/Plugins/Account Requests, markers included", "EmailOnApprove": true }
}
```

Several calls:

```json
{
  "title": "Turn off auto discovery, then clean the cache",
  "description": "Two steps: saves the network settings with Auto discovery turned off, then runs the Clean Cache Directory task.",
  "reason": "Auto discovery isn't used on this network, and the cache folder has grown large.",
  "sensitiveInfo": [ "Network settings, including the hidden local subnet and known proxy (kept as they are)" ],
  "steps": [
    { "description": "Save the network settings with Auto discovery off. Everything else stays the same.", "method": "POST", "path": "/System/Configuration/network", "body": { "…": "…" } },
    { "description": "Run the Clean Cache Directory scheduled task.", "method": "POST", "path": "/ScheduledTasks/Running/241d4fcb19a1d557ee62428e411da609" }
  ]
}
```

The response is the stored proposal:

```json
{
  "Id": "9fb05863854a4e018eb39645a0cb0bf8",
  "Kind": "Change",
  "Status": "Pending",
  "Title": "Turn off auto discovery, then clean the cache",
  "Description": "Two steps: …",
  "Reason": "…",
  "SensitiveInfo": [ "…" ],
  "Method": "POST",
  "Path": "/System/Configuration/network",
  "Steps": [
    { "Description": "Save the network settings with Auto discovery off. Everything else stays the same.", "Method": "POST", "Path": "/System/Configuration/network" },
    { "Description": "Run the Clean Cache Directory scheduled task.", "Method": "POST", "Path": "/ScheduledTasks/Running/241d4fcb19a1d557ee62428e411da609" }
  ],
  "CreatedUtc": "2026-12-14T16:31:40Z",
  "ExpiresUtc": "2026-12-17T16:31:40Z"
}
```

### Changing settings by name

The agent sends only the settings it wants to change. It doesn't need to read anything first, and it never gets the
current values:

```json
{
  "title": "...", "description": "...", "reason": "...", "sensitiveInfo": [],
  "changeSettings": [
    { "area": "server", "setting": "MaxResumePct", "value": 95 },
    { "area": "encoding", "setting": "H264Crf", "value": 22 },
    { "area": "library", "target": "Movies", "setting": "TypeOptions.Movie.MetadataFetchers", "value": ["TheMovieDb"] },
    { "area": "plugin", "target": "TMDb Box Sets", "setting": "MinimumNumberOfMovies", "value": 3 },
    { "area": "user", "target": "everyone", "setting": "EnableContentDownloading", "value": false },
    { "area": "userpreferences", "target": "Alice", "setting": "SubtitleMode", "value": "Always" },
    { "area": "task", "target": "Scan Media Library", "setting": "Schedule", "value": ["daily 03:00, at most 4 hours"] },
    { "area": "network", "setting": "EnableRemoteAccess", "value": false }
  ]
}
```

`GET /Settings` lists the areas. `?area=encoding`, `?area=plugin&target=<name>` and `?search=language` list names, types,
limits and choices, never the current values. Plugin settings need the `plugins` scope and
task schedules the `tasks` scope; nothing else is needed.

- **Users:** `user` holds permissions and `userpreferences` a person's language, subtitle and home screen choices.
  `everyone` means everyone who isn't an administrator. Libraries go by name, for example `EnableAllFolders` false together
  with `EnabledFolders` `["Movies"]`. Making someone an administrator and the sign-in method can't be changed. Disabling
  an account counts as a destructive change, and an administrator's account is never disabled this way. An agent without the
  `users` scope isn't told whether a user exists; you see it on the card.
- **Task schedules:** `daily 03:00`, `weekly sunday 03:00`, `every 6 hours`, `every 30 minutes` or `at startup`, each with
  `, at most 4 hours` if you like. `[]` means that the task never runs by itself.
- **Network:** ports that are in use, a certificate that can't be opened and addresses the server doesn't have can't be
  approved. The base address and the certificate password can't be changed this way. The change is undone after 5 minutes
  unless you press **Keep**; see [Waiting for you](#waiting-for-you).

What happens:

1. The proposal is checked when it arrives: names, types, limits, language codes and names of installed metadata sites. The
   answer never depends on what is set now.
2. You see the current and new values. If one of them changes before you approve, you're asked to look again.
3. The server changes only those settings, then checks that they were saved (also in the settings file), that no other
   setting changed, that Jellyfin and its web client still answer, that plugins and library folders are still there, and,
   for transcoding settings, that a one-second test video can be encoded.
4. If a check that worked before fails now, everything is put back. The same happens at the next start if Jellyfin stopped
   halfway.
5. The agent reads PASS or FAIL for each check in `Settings.Checks` in `GET /Proposals/{id}`. Details that say something
   about your server are only in History.

Not covered: database settings, library folders, and lists of
entries such as plugin repositories. Use a normal proposal for those. A plugin that adjusts its own settings when they're
saved can do so; History says which ones changed. The checks can't tell whether a plugin does what you want with a new
value.

### Getting back in by hand

If a network change leaves Jellyfin unreachable and the old settings didn't come back:

1. Stop Jellyfin.
2. In Jellyfin's `plugins/configurations/AgentAccess/` folder, look for `network-before.xml`. If it's there, copy it over
   `network.xml` in Jellyfin's configuration folder (`config/` in Docker).
3. If it isn't there, open that `network.xml` and correct the setting, for example
   `<InternalHttpPort>8096</InternalHttpPort>` or `<EnableRemoteAccess>true</EnableRemoteAccess>`.
4. Start Jellyfin.

### Changing one library option

Jellyfin replaces a library's whole options block, folder paths included. Send only what should change:

```json
{
  "method": "POST",
  "path": "/Library/VirtualFolders/LibraryOptions",
  "body": { "Id": "<ItemId from GET /Libraries>", "LibraryOptions": { "PreferredMetadataLanguage": "en", "MetadataCountryCode": "US" } }
}
```

On approval the administrator's browser reads the library as it is, changes only those options and sends the full block
back, so the folders and every other option stay the same and the agent never sees the paths. `PathInfos` and unknown
options are refused, and nothing is sent when the library or its folders can't be read. Turning a library off
(`Enabled: false`) counts as a destructive change.

### Refreshing shows with untranslated titles

After a library's metadata language changes, shows keep their old titles until their metadata is replaced. An agent can
ask for that without seeing a single title or id:

```json
{
  "title": "...", "description": "...", "reason": "...", "sensitiveInfo": [],
  "refreshTitles": { "library": "Anime", "stopAt": "2026-01-31T01:30:00-05:00", "batchSize": 5, "pauseSeconds": 30 }
}
```

- The server finds the shows whose title, or a season's or episode's, has Japanese, Chinese or Korean characters. You see
  the list on the card and can untick shows. The agent gets counts only (`Refresh` in `GET /Proposals/{id}`).
- It runs on the server, a few shows at a time, so you can close the page. The Waiting tab shows progress and a Stop button.
- All metadata of those shows is replaced: tags and hand edits that the metadata sites don't supply are removed. Images are
  kept, locked shows are skipped, and descriptions that come back empty are put back.
- It ends at `stopAt` (a time zone is required), when a metadata site answers with an error, when AniDB refuses the server,
  when access is paused or the token is revoked, or when Jellyfin restarts. To only count errors from one site, name it in
  `ignoreErrorsFrom`, for example `["The Open Movie Database"]`.
- Titles without a translation get whatever the metadata site offers, often the title in Latin letters.

### Tests: checking something without seeing the answer

A test is a proposal that only reads. You approve it like any other, your browser makes the GET calls, and the answers
stay in your browser and on the server for a moment: they are never stored and never sent to the agent. The agent gets
back one PASS, FAIL or NOT CHECKED line per check and the values it asked for (still redacted), nothing else.

```json
{
  "test": true,
  "title": "Check that Email Hub is active",
  "description": "Reads the plugin list and checks that Email Hub is installed and active.",
  "reason": "Approval emails fail; I need to know whether the plugin that sends them is running.",
  "sensitiveInfo": [ "Plugin names and versions" ],
  "receives": [ "Whether the first plugin in the list is active, and its version" ],
  "steps": [
    {
      "description": "Reads the installed plugins.",
      "method": "GET",
      "path": "/Plugins",
      "checks": [ { "path": "length", "op": "min", "value": "1" }, { "path": "[0].Status", "op": "equals", "value": "Active" } ],
      "returns": [ "[0].Version" ]
    }
  ]
}
```

- Every step must be a GET, and every step needs at least one check or returned value. At most 10 of each per step.
- Checks: `exists`, `missing`, `equals`, `notEquals`, `min`, `max`, `contains`, `notContains`. Paths look like
  `Items[0].Name` or `Plugins.length`; an empty path checks the HTTP status.
- Returned values go through the same hiding rules as settings: passwords, keys, addresses, server names and user names
  come back as markers. A check on a hidden value answers NOT CHECKED, so it can't be guessed piece by piece; `exists`
  and `missing` still work.
- Paths that look like passwords, keys or tokens are refused, and so are log contents, media streams and downloads, and
  anything under `/Auth`, sign-in or setup.
- A check whose path isn't in the answer fails, also for `notEquals` and `notContains`. When Jellyfin answers with an
  error, the test goes on to the next step; only checks on the status (empty path) are answered for that step.
- The card lists the checks and values in words, and `receives` says in plain words what comes back. After the run,
  History shows exactly what was sent back.

### `GET /Proposals/{id}` after approval

`Status` is `Pending`, `Running` (approved, no result reported yet), `Done`, `Failed`, `Rejected`, `Cancelled` or
`Expired`. `Result` holds the start of the response, redacted. `Note` holds the administrator's note, if any.

```json
{
  "Id": "04d045c5eb49493eb5259b2943078656",
  "ThreadId": "6223b3bda1c5475c938d20ac0b72acf4",
  "Kind": "Change",
  "Status": "Done",
  "Title": "Turn on approval emails in Account Requests",
  …
  "DecidedUtc": "2026-12-14T16:32:14Z",
  "ResultStatus": 204,
  "Result": "",
  "FinishedUtc": "2026-12-14T16:32:14Z"
}
```

Add `?wait=50` to let the server answer as soon as the proposal is decided and finished, or after that many seconds (50 at most).
One such request replaces many. `Shared` holds what the administrator shared.

A token that hides everything gets a short answer:

```json
{
  "Id": "2b1c5b7a0d7c4d4b9b7e8d0f0a6f1c33",
  "Status": "Done",
  "Title": "Set the metadata language",
  "Result": "Done. 1 setting has the new value and the server passed its checks.",
  "Checks": [ "PASS The new values were saved", "PASS No other setting changed", "PASS Jellyfin still answers", … ]
}
```

`DELETE /Proposals/{id}` cancels a proposal that is still pending.

## Errors

Every refusal is JSON with the same shape:

| Field | Always | Meaning |
| --- | --- | --- |
| `code` | yes | Stable, machine-readable reason. |
| `error` | yes | Plain-words explanation. |
| `adminSetting` | when an administrator can change it | The exact place in the Dashboard. |
| `received` | when it helps | What the plugin understood from the request (path, matched plugin, step number). |
| `next` | when there is one | What the agent can do next, often a ready-to-send request. |

| Code | HTTP | When |
| --- | --- | --- |
| `missing_token` | 401 | No `X-Agent-Token` header. |
| `token_in_address` | 400 | The token was put in the URL. Treat it as leaked. |
| `invalid_token` | 401 | Wrong, replaced or deleted secret. |
| `token_revoked` / `token_expired` | 401 | The token was revoked, or has expired. |
| `token_paused` / `access_paused` | 503 | This token, or all access, is paused. |
| `address_not_allowed` | 403 | Used from an address the token doesn't allow. |
| `rate_limited` | 429 | Too many requests per minute. |
| `locked_out` | 429 | Too many wrong tokens from this address; 15-minute lockout. |
| `too_large` | 413 | Request over 1 MB. |
| `scope_missing` | 403 | The token lacks the scope; `next` is the scope request to send. |
| `everything_hidden` | 403 | The token hides everything, so it can't read this or ask for a scope. |
| `read_only_token` | 403 | The token can't propose changes. |
| `unknown_endpoint` | 404 | No such endpoint. |
| `unknown_scope` | 400 | Scope request for a scope that doesn't exist. |
| `plugin_not_found` | 404 | No installed plugin with that id or name. |
| `plugin_not_loaded` / `plugin_settings_unavailable` | 404 | The plugin isn't loaded. |
| `plugin_has_no_settings` | 404 | The plugin has no settings. |
| `plugin_settings_not_ticked` | 403 | The plugin isn't ticked on **Plugin settings**; `next` is the request to send. |
| `plugin_settings_this_plugin` | 403 | Agent Access's own settings are never readable. |
| `plugin_settings_unreadable` | 500 | The plugin stores settings in a form that can't be turned into JSON. |
| `invalid_request` | 400 | A required field is missing or too short. |
| `proposal_blocked` | 400 | The call is never allowed (see [What is refused](#what-is-refused)). |
| `code_changes_disabled` | 400 | Code-running proposals are turned off. |
| `plugin_installs_disabled` | 400 | Plugin install and repository proposals are turned off. |
| `destructive_changes_disabled` | 400 | Destructive proposals are turned off. |
| `not_found` | 404 | No such proposal, thread, log file or settings section. |
| `conflict` | 409 | The thread is closed, the proposal isn't pending, or the request is already waiting. |
| `too_many` | 429 | Too many waiting proposals, open threads or thread updates. |

Real examples:

```json
401 { "code": "missing_token", "error": "Send your token in the X-Agent-Token header." }
```

```json
401 {
  "code": "invalid_token",
  "error": "That token isn't valid.",
  "adminSetting": "Dashboard → Plugins → Agent Access → Tokens",
  "next": "The secret is wrong, was replaced (New secret) or the token was deleted. Ask the administrator for the current secret."
}
```

```json
400 {
  "code": "token_in_address",
  "error": "Send the token in the X-Agent-Token header, never in the address.",
  "next": "Remove it from the URL and send the header instead. Treat a token sent in an address as leaked: ask for a new secret."
}
```

```json
403 { "code": "address_not_allowed", "error": "This token can't be used from this address.", "adminSetting": "Dashboard → Plugins → Agent Access → Tokens → Edit → Allowed addresses" }
```

```json
403 {
  "code": "scope_missing",
  "error": "This token isn't allowed to read \"items\". Ask for it with POST /AgentAccess/Api/ScopeRequests; the administrator decides in the Dashboard.",
  "adminSetting": "Dashboard → Plugins → Agent Access → Tokens → Edit → scopes, or approve a scope request on Waiting for you",
  "next": "POST /AgentAccess/Api/ScopeRequests {\"scope\":\"items\",\"reason\":\"...\",\"hours\":1}"
}
```

```json
404 {
  "code": "unknown_endpoint",
  "error": "There's no such endpoint.",
  "received": { "method": "GET", "path": "/AgentAccess/Api/Config" },
  "next": "GET /AgentAccess/Api/Help lists every endpoint, the scope it needs and the id formats it accepts."
}
```

```json
403 {
  "code": "plugin_settings_not_ticked",
  "error": "The administrator hasn't ticked TMDb as readable.",
  "adminSetting": "Dashboard → Plugins → Agent Access → Plugin settings tab → tick the plugin (or Allow all); it saves at once",
  "received": { "raw": "TMDb", "matchedId": "b8715ed1-6c47-4528-9ad3-f72deb539cd4", "matchedName": "TMDb" },
  "next": "Ask with POST /AgentAccess/Api/ScopeRequests {\"pluginId\":\"b8715ed1-6c47-4528-9ad3-f72deb539cd4\",\"reason\":\"...\"}",
  "readablePlugins": [
    { "id": "e7320961-a331-4df7-83c5-419a2475020b", "name": "Account Requests" },
    { "id": "74fd02ad-e01a-4833-b88b-d85d8cf59157", "name": "Password Reset" }
  ]
}
```

```json
404 {
  "code": "plugin_not_found",
  "error": "No installed plugin has that id or name.",
  "received": { "raw": "Fancy Plugin" },
  "next": "GET /AgentAccess/Api/Plugins lists every plugin with its id, and /Me lists the ones whose settings this token can read."
}
```

```json
400 { "code": "invalid_request", "error": "Give a description: in plain words, what this runs and what it will change (at least a sentence)." }
```

```json
400 {
  "code": "proposal_blocked",
  "error": "Changes under /Auth can never be proposed.",
  "adminSetting": "Dashboard → Plugins → Agent Access → Settings → Also never allow proposals to these API paths (built-in blocks can't be removed)",
  "received": { "step": 1, "method": "POST", "path": "/Auth/Keys?app=helper" }
}
```

```json
400 {
  "code": "code_changes_disabled",
  "error": "Installs plugins or changes where plugins are downloaded from. A plugin runs with full control of the server. Proposals like this are turned off (Agent Access → Settings).",
  "adminSetting": "Dashboard → Plugins → Agent Access → Settings → Allow proposals that install plugins, add plugin repositories, change scripts, CSS or HTML…",
  "received": { "step": 1, "method": "POST", "path": "/Packages/Installed/Fanart" }
}
```

```json
400 {
  "code": "destructive_changes_disabled",
  "error": "Deletes something (media, a library, a user, a device, a plugin or similar). This may not be undoable. Destructive proposals are turned off (Agent Access → Settings).",
  "adminSetting": "Dashboard → Plugins → Agent Access → Settings → Allow proposals that delete things…",
  "received": { "step": 1, "method": "DELETE", "path": "/Items/f137a2dd21bbc1b99aa5c0f6bf02a805" }
}
```

## Instructions to give an AI assistant

Paste something like this into the assistant's instructions. Adjust the command to match how the client is installed:

```text
You can reach the Jellyfin server only through the `agent-access` command (Agent Access plugin).
- Start with `agent-access GET /Help` and `agent-access GET /Me`. Never ask for, print or look for the token.
- Values like __REDACTED:kind, notes__ are stand-ins, not real values. Use the notes (valid/INVALID, length,
  SPACES at start or end) to spot problems. Send them back unchanged when you resend settings.
- For work that takes more than one step, open a thread (POST /Threads) and post short updates as you go.
- To change anything, send a proposal with a clear title, description (what it runs), reason (why) and sensitiveInfo
  (what sensitive information it touches, or []).
- To change settings, use changeSettings with only the settings to change. Find names with GET /Settings?search=...
  Don't read the settings first, and don't check the result yourself: the server reports PASS or FAIL for each check.
- If a request is refused, read `code`, `adminSetting` and `next`, and tell the administrator exactly what to change
  instead of trying another way around it.
- To see whether something is wrong, run GET /Checks/all instead of reading logs and settings.
- After sending a proposal, use GET /Proposals/{id}?wait=50 to wait for the result.
```

For a token that hides everything, this is enough:

```text
You can reach the Jellyfin server only through the `agent-access` command. You can't see anything on it, on purpose.
Run `agent-access GET /Help` once and follow it. Name what to change or check, and trust the result you get back.
If you need a detail, ask the administrator to share it.
```

## Compatibility

- **Required:** Jellyfin 12 or newer. No other plugin is needed.
- **Optional plugins:** none are needed, but it can read and propose changes to other plugins' settings. Each plugin's settings are listed on the **Plugin settings** tab and are readable only when ticked. Plugins that store email addresses ([Account Requests](https://github.com/kylerobi/jellyfin-plugin-account-requests), [Password Reset](https://github.com/kylerobi/jellyfin-plugin-password-reset), [Email Hub](https://github.com/kylerobi/jellyfin-plugin-email-hub)) have their contact fields hidden as well.
- **Works with:** any AI assistant or script that can send an HTTP request with a header. The optional locked install is for Linux hosts.
- **Tested with:** Jellyfin 12.4 in Docker with a demo server, token creation, every read scope, proposals (single and multi-step), threads, tests, plugin installs, scheduled tasks and the restart warning; user permissions and preferences, task schedules, library scans and jobs that stop by themselves, network changes with Keep, undo after 5 minutes and a failed start; settings by name on nearly every server, library and transcoding setting, and on 44 plugins with 46 installed together (among them Intro Skipper, Jellyfin Enhanced, JavaScript Injector, File Transformation, Streamyfin, Webhook, TheTVDB, TMDb Box Sets, AniDB, LDAP and Open Subtitles). Plugins that keep only lists of entries, such as SSO, Trakt and Simkl, run alongside it but have nothing to change by name; and on a real server in daily use. The screenshots here come from a demo server with made-up data. Tested next to Restart When Idle with a paused video open. Not tested: Jellyfin before 12, turning on HTTPS by proposal, real graphics cards, a reverse proxy that doesn't pass the client's address on (see "Behind a reverse proxy" below).

## Security measures

| Measure | What it does |
| --- | --- |
| Hashed tokens | Only a SHA-256 fingerprint is stored. The secret is shown once. |
| Header only | Tokens are accepted only in `X-Agent-Token`. A token in a URL is refused and reported as leaked. |
| Expiry | Every token expires (7 days by default, 30 at most). Extending starts again from today. |
| Rotate, pause, revoke | Each in one click per token, plus **Pause all access** and **Revoke all tokens**. |
| Allowed addresses | Limit a token to IP addresses or ranges, so a copied token is useless elsewhere. |
| Rate limits and lockout | Requests per minute per token. An address that sends wrong tokens is locked out for 15 minutes. |
| Checked before reading | Token, address, rate and scope are checked before the request body is read. Bodies over 1 MB are refused. |
| Scopes | Sensitive reads are off by default and can be granted for a limited time or for one thread. |
| Hide everything | On for new tokens. The agent reads nothing, whatever its scopes, and gets outcomes and counts. You share a detail by sending the exact text you see. |
| Keep | Network changes come back after 5 minutes unless you press **Keep**, also when Jellyfin didn't start with them. |
| Users | Administrator rights and the sign-in method can't be changed by name. An agent without the `users` scope can't find out who has an account by guessing. |
| Redaction | Secrets, emails and private addresses are hidden everywhere. Names and paths are hidden unless allowed. |
| No admin key | Approved API calls run from the administrator's browser with their own sign-in. Settings changed by name, long jobs and title refreshes run inside the plugin after approval. |
| Checked and undoable | Settings changed by name are checked afterwards, put back if something broke, and can be undone for 30 days. The old values are in a file only Jellyfin can read. |
| Folders Jellyfin empties | Jellyfin deletes old files in its transcoding and cache folders. Settings changed by name accept only an empty folder there, and other proposals carry a warning. |
| Graphics device names | Only a device name is accepted, because Jellyfin puts it on ffmpeg's command line. |
| Fixed blocks | Sign-in, passwords, API keys, setup (including switching first-run setup back on), new accounts, password reset addresses, backups and Agent Access itself can never be proposed. |
| Code guard | Plugin installs, repositories, CSS/HTML/scripts (in branding or any plugin's settings), the ffmpeg path, recording post-processors and making administrators count as code changes. Flags such as `IsAdministrator` and `IsDisabled` are read from the parsed JSON, in any letter case or escape. |
| Log search | `contains=` matches the redacted text, so it can't be used to guess hidden values. |
| Code and destructive guards | Off by default; when on, these proposals carry a red warning and show the full body. |
| Clean text | Control, zero-width and text-direction characters are stripped from agent text. In paths and bodies they're shown as `\u` escapes, and the card says so. |
| Secrets kept, address changed | A card warns when a settings change keeps a hidden password or key but points the setting at a different host, URL or port. |
| Reset links and passwords | One-time links (`#token` or `%23token`), long random tokens on their own, and passwords or codes written out in a sentence ("temporary password for X is ...") are hidden in logs, activity, task results and proposal results. |
| Hosts and addresses | In logs and activity, addresses and host names of people and services are hidden. Standard private ranges (`192.168.0.0/16`, `10.0.0.0/8` and so on) and plugin version numbers stay readable. In server settings the `hosts` scope shows them. |
| Audit log size | The log keeps about 20,000 entries. When it is full, routine allowed reads are dropped first so denied, admin and info entries last longer. |
| Very short names | User names of one or two letters are replaced only where they are clearly a name (quoted, or after "user", "for", "by", "logged in as"). |
| Behind a reverse proxy | The allowed-networks list and rate limit see the address Jellyfin reports. Behind a proxy, set Jellyfin's "Known proxies" so that is the agent's real address, not the proxy's. |
| Checked twice | The rules are checked when a proposal arrives and again when it is approved. |
| One approval | A proposal runs once. Undecided proposals expire. |
| Audit log | Every request, refusal, proposal and decision, with time, token and address. |
| Locked client | The optional install keeps the token in a separate account that the assistant's account can't read. |

## Build

```sh
./build.sh            # uses the .NET 10 SDK container; output in dist/
```

Or with the .NET 10 SDK installed:

```sh
dotnet publish Jellyfin.Plugin.AgentAccess/Jellyfin.Plugin.AgentAccess.csproj -c Release -o dist
```

## Licence

GPL-3.0
