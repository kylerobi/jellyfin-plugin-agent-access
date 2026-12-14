# Agent Access for Jellyfin

Gives AI assistants and scripts their own low-power, revocable access to a Jellyfin server, so they can help diagnose and
manage it without an administrator API key.

- **Reads are scoped.** Each token reads only what you allow. Basic server, plugin, scheduled-task and library information
  is allowed by default. Library contents, logs, the activity log, sessions, users, settings, file paths and real user names
  are each off until you allow them, for the token's lifetime or for a limited time (1 hour, 24 hours, 7 days).
- **Secrets are always blanked out.** Passwords, API keys, tokens, emails and IP addresses are redacted in everything a token
  reads, whatever its scopes. Without the user-names scope, user names and device names (such as "Living Room TV") are replaced by
  stand-ins such as `user-3f9a` and `device-0b12`. Hidden settings show what kind of value they hide and whether it looks
  right, never the value.
- **Changes need your approval.** A token can't change anything. It can only propose Jellyfin API calls (one, or up to 10
  steps run in order). Every proposal must say what it runs, why, and which sensitive information it needs; the card shows
  those, plus anything sensitive the plugin notices itself (hidden values reused, user accounts, what the token can
  currently read). The proposal waits on the plugin's Dashboard page, with a before/after view for settings, and runs only when you
  press **Approve and run**. It runs from your browser with your own sign-in, so the plugin never holds an administrator key.
- **Email addresses stay private.** Email addresses are blanked out in everything a token reads, including logs and the
  results of approved changes. Plugin settings are readable only for plugins you tick on the **Plugin settings** tab (with **Allow all** / **Clear all**), and only by tokens with the Settings scope. For plugins that
  keep people's email addresses (Account Requests, Password Reset), every address, user name and sender or recipient
  field is hidden as well, their stored sign-ups and addresses are never reachable, and a token can never change or call
  them.
- **Some things can never be proposed:** sign-in, passwords, API keys, first-run setup, backups, the plugin itself, and
  plugins that keep email addresses.
  Risky calls (users, restarts, deletes, network settings) carry a warning.
- **Code changes are off by default.** Proposals that would install plugins, add plugin repositories, change scripts, CSS or
  HTML that the web client loads (Branding, JavaScript Injector, Custom Tabs and similar plugins), or make someone an
  administrator are refused unless you allow them in **Settings**. When allowed, they carry a red warning and show the whole
  body, because approving one by mistake would run code on the server or in every user's browser.

- **Pause one token or all.** **Pause** on a token refuses it until you press **Resume**, keeping its scopes, threads and waiting proposals (which can't be approved while it's paused). **Pause all access** at the top does the same for every token.
- **Destructive changes are off by default.** Deleting anything (media, libraries, users, devices, plugins), shutting the
  server down or disabling a user is refused unless you allow it in **Settings**, and then carries a red warning.
- **Requests are checked before they're read.** The token, address, rate limit and scope are checked before the request
  body is parsed, requests are limited to 1 MB, and invisible or direction-changing characters are stripped from
  everything an agent writes, so an approval card can't be made to read differently from what it does (the card says
  when this happened).

## Threads

A token is like a project; threads are the pieces of work in it. An agent starts a thread with a title and a goal, posts
progress updates to it, and links its proposals and scope requests to it. The **Threads** tab shows each open thread as a
timeline of the agent's updates, your replies and its proposals, with a box to reply and a **Close thread** button.

Closing a thread (you or the agent) cancels anything still waiting in it and ends any read access that was granted for
that thread only, so access asked for one task doesn't outlive it.

An open thread can be moved to another active token from its card, for example after its token was revoked or
replaced. The thread keeps its goal, updates and history; read access granted for it stays with the old token, so the
new token has only what you gave it.

## Waiting badge

Administrators see how many proposals are waiting as a small numbered badge on their avatar, and as an
**Agent Access (N waiting)** entry in the profile menu that opens the approval page. It takes the avatar's bottom-right
corner and uses its own class names, so it sits alongside other plugins that badge the avatar or add menu entries (such as
Plugin Update Notifier). Turn it off in **Settings**.

## Security measures

| Measure | What it does |
| --- | --- |
| Hashed tokens | Only a SHA-256 fingerprint is stored. The secret is shown once. |
| Expiry | Every token expires (7 days by default, 30 at most; both adjustable). Extending starts again from today. |
| Rotate and revoke | Give a token a new secret, or revoke it, in one click. Revoking rejects its waiting proposals. |
| Kill switch | **Pause all access** refuses every token and blocks approvals until you resume. **Revoke all tokens** ends them for good. |
| Allowed addresses | Limit a token to IP addresses or ranges, so a copied token is useless elsewhere. |
| Rate limits | Requests per minute per token, and a 15-minute lockout for an address that sends wrong tokens. |
| Time-limited scopes | Sensitive scopes can be allowed for a set time. A token can ask for a scope; you decide in the Dashboard. |
| Header only | Tokens are accepted only in the `X-Agent-Token` header, never in a URL where they could end up in logs. |
| Audit log | Every request, refusal, proposal and decision, with time, token and address. |
| One approval per proposal | A proposal can be approved once; proposals expire if nobody decides (72 hours by default). |

## Install

1. In Jellyfin, go to **Dashboard → Plugins → Repositories** and add the KyleRobi catalog:
   `https://raw.githubusercontent.com/kylerobi/jellyfin-plugin-repo/main/manifest.json`
   (beta builds are in the KyleRobi Beta catalog: `https://raw.githubusercontent.com/kylerobi/jellyfin-plugin-repo/main/manifest-beta.json`).
2. Install **Agent Access** from the catalog and restart Jellyfin.
3. Open **Dashboard → Agent Access** (also in the plugin's settings).

Requires Jellyfin 12.

## Create a token

1. On the **Tokens** tab, press **New token**. Give it a name, an expiry, the scopes it needs and, ideally, the one IP
   address it will be used from.
2. Copy the secret that appears. It's shown once.
3. Don't paste it into a chat or a prompt. Save it on the machine that will use it instead.

   **For an AI assistant (recommended):** use [`client/install-locked.sh`](client/install-locked.sh). It gives the token
   to a separate system account, so the assistant's own account can make calls with it but can never read it, even with
   `cat`:

   ```sh
   sudo bash client/install-locked.sh <assistant-account> http://192.168.1.10:8096   # asks for the token, hidden
   agent-access GET /Me                                                              # run as the assistant's account
   ```

   The assistant can only run that one command through sudo. Its address comes from a root-owned file, the method must
   be GET, POST or DELETE, and the body is sent as text, so it can't be pointed at another server or made to upload a
   local file. This only helps if the assistant's account can't become root. Remove it all with
   `sudo bash client/install-locked.sh --remove`.

   **For your own scripts:** keep the token in a file only your account can read and call
   [`client/agent-access.sh`](client/agent-access.sh), which reads it so it never shows in a command line or output:

   ```sh
   mkdir -p ~/.config/agent-access
   nano ~/.config/agent-access/token      # paste the secret, save
   chmod 600 ~/.config/agent-access/token
   export AGENT_ACCESS_URL=http://192.168.1.10:8096
   ./agent-access.sh GET /Help
   ```

## API

All paths are under `/AgentAccess/Api`, with the token in the `X-Agent-Token` header. `GET /AgentAccess/Api/Help` lists
everything.

| Request | Scope |
| --- | --- |
| `GET /Me`, `GET /Help` | any token |
| `GET /System` | Server status |
| `GET /Plugins` | Plugins |
| `GET /Tasks` | Scheduled tasks |
| `GET /Libraries` | Library overview |
| `GET /Items?search=&type=&libraryId=&missingPrimary=true&start=0&limit=50` | Library contents |
| `GET /Logs`, `GET /Logs/{file}?tail=500&contains=error` | Server logs |
| `GET /Activity?start=0&limit=100&since=` | Activity log |
| `GET /Sessions` | Active sessions |
| `GET /Users` | Users |
| `GET /Config/Server`, `GET /Config/Server/Keys`, `GET /Config/Server/{key}`, `GET /Config/Plugins/{id}` (only plugins ticked in Settings) | Settings |
| `POST /Proposals`, `GET /Proposals`, `GET /Proposals/{id}`, `DELETE /Proposals/{id}` | can propose changes |
| `POST /ScopeRequests` | any token |
| `GET /Threads`, `GET /Threads/{id}`, `POST /Threads`, `POST /Threads/{id}/Updates`, `POST /Threads/{id}/Close` | any token |

A proposal is a Jellyfin API call. `description` (what it runs), `reason` (why) and `sensitiveInfo` (sensitive
information it needs or touches, or `[]` for none) are required:

```json
{
  "title": "Turn on hardware decoding for HEVC",
  "description": "Saves the transcoding settings with HEVC hardware decoding turned on. Nothing else changes.",
  "reason": "Transcodes of HEVC files use 100% CPU; the GPU supports HEVC decoding.",
  "sensitiveInfo": ["Transcoding settings, including the hidden transcode folder path (kept as it is)"],
  "method": "POST",
  "path": "/System/Configuration/encoding",
  "body": { "...": "the whole settings object as read from /Config/Server/encoding, with the change" }
}
```

For several calls, send `steps` instead of `method`/`path`/`body` (at most 10). They run in order when approved and
stop at the first failure; each step's result is returned with the proposal:

```json
{
  "title": "Turn off auto discovery, then clean the cache",
  "description": "Turns off auto discovery in Networking, then runs the Clean Cache Directory task.",
  "reason": "Auto discovery isn't used on this network, and the cache folder has grown large.",
  "sensitiveInfo": [],
  "steps": [
    { "description": "Save network settings with Auto discovery off.", "method": "POST", "path": "/System/Configuration/network", "body": { "...": "..." } },
    { "description": "Run the Clean Cache Directory task.", "method": "POST", "path": "/ScheduledTasks/Running/{taskId}" }
  ]
}
```

Hidden setting values are never sent, not even partly. They read as a marker that says what kind of value was hidden
and whether it looks right, so mistakes can still be spotted: `__REDACTED:email, valid__`, `__REDACTED:email, INVALID__`,
`__REDACTED:secret, set, 35 chars, SPACES at start or end__`, `__REDACTED:ip, valid__`, `__REDACTED:name, set__`. Empty
settings stay empty.

To change settings, send the whole object read from `Config` with your edits. Any `__REDACTED...__` value keeps its
current value when the change runs. The result of an approved call (status and the start of the response, redacted) is
returned by `GET /Proposals/{id}`.

Threads:

```json
POST /Threads                 { "title": "Fix slow library scans", "goal": "Scans take over an hour; find out why and fix it." }
POST /Threads/{id}/Updates    { "text": "Reading the last scan in the logs to see which step is slow." }
POST /Threads/{id}/Close      { "text": "Found it: a broken folder in one library." }
GET  /Threads, GET /Threads/{id}   (updates, including the administrator's replies, and the thread's proposals)
```

Add `"threadId"` to a proposal or scope request to file it under a thread. A scope granted for a thread ends when the
thread is closed.

Every refusal is JSON with a stable `code`, a plain-words `error`, and where it helps `adminSetting` (the exact place
in the Dashboard that controls it), `received` (what the plugin understood from the request) and `next`. `GET /Me`
lists every plugin with settings, whether this token can read them, and if not, the code and setting that decide it.
Plugin ids are accepted with or without dashes or braces, in any case, or as the exact plugin name.

To ask for a scope:

```json
{ "scope": "logs", "reason": "To find why the library scan fails.", "hours": 1 }
```

To ask for one plugin's settings to be readable (the administrator gets an **Allow** card; it applies to every token with
the Settings scope and takes effect at once):

```json
{ "pluginId": "Custom Tabs", "reason": "To check why the tab spacing setting has no effect." }
```

## Build

```sh
./build.sh            # uses the .NET 10 SDK container; output in dist/
```

## Licence

GPL-3.0
