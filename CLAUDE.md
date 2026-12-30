# Working on this repository

Jellyfin plugin (C#, `Jellyfin.Plugin.AgentAccess/`) that gives AI assistants and scripts a scoped, revocable token: reads limited by scopes and always redacted, and changes only as proposals that an administrator approves in the Dashboard. Targets **Jellyfin 12 / .NET 10 only**. See README.md for setup and behaviour.

## Test builds before pull requests

The maintainer tests every plugin change on their own Jellyfin server **before** a pull request is opened. Test builds go through the beta catalog, not zip files:

1. Commit the change on the working branch and push it. **Don't open a PR yet.**
2. Push the same commit to the `beta` branch (main + the change). The `beta` job publishes it to `manifest-beta.json`, and the maintainer installs it from the KyleRobi Beta catalog. Tell them the version number and what changed and what to test. Don't send zip files.
3. Open the PR only after the maintainer confirms the build works. If they report a problem, fix it on the same branch and repeat.

Changes that can't affect the DLL (docs only, for example) don't need a test build. Say so and open the PR directly.

### Version numbers

Test builds are numbered `<latest release>.<100 + commit count>`, e.g. `1.0.3.123` (`0.1.0.<n>` before the first release). CI uses the same rule, so a commit gets the same number wherever it's built.
- It's newer than the installed release, so Jellyfin loads the test build.
- It's older than the next release, which replaces it automatically.

### Building the test zip

The plugin targets .NET 10. Install the SDK with `apt-get install -y dotnet-sdk-10.0` if `dotnet --list-sdks` doesn't show 10.x.

```sh
latest=$(git describe --tags --abbrev=0 --match 'v[0-9]*' 2>/dev/null || echo v0.1.0); latest=${latest#v}
IFS=. read -r a b c _ <<< "$latest"
V="$a.$b.$c.$((100 + $(git rev-list --count HEAD)))"
dotnet publish Jellyfin.Plugin.AgentAccess/Jellyfin.Plugin.AgentAccess.csproj -c Release -o <scratch>/dist \
  -p:AssemblyVersion=$V -p:FileVersion=$V
(cd <scratch>/dist && zip -X <scratch>/agent-access_$V-test.zip Jellyfin.Plugin.AgentAccess.dll)
```

Build into a scratch folder, not the repository, and send the zip from a folder the maintainer can open.

To install a test build by hand:
1. Stop Jellyfin.
2. Unzip it so `Jellyfin.Plugin.AgentAccess.dll` sits in `plugins/Agent Access_<version>/`.
3. Start Jellyfin and check that Dashboard → Plugins shows that version.

## How it works

- Agent endpoints are `AgentAccess/Api/*` (`AgentApiController`, `[AllowAnonymous]`); `AgentAuthFilter` checks the `X-Agent-Token` header (kill switch, lockout, revoked/expired, allowed networks, rate limit, scope) and writes the audit log. Admin endpoints are `AgentAccess/Admin/*` with `RequiresElevation`.
- Reads go straight to Jellyfin's services (`ServerReader`); nothing uses an API key. Everything returned passes through `Redactor`, whose rules no scope can turn off.
- Approved changes run in the administrator's browser (configPage.html `run()`), with their own sign-in, then the page reports the result. The server never holds admin credentials. `ChangePolicy` blocks sign-in, passwords, API keys, setup, backups and this plugin, at proposal time and again at approval.
- Settings-style calls: the page GETs the current object, restores `__REDACTED__` values from it, and shows a diff. Keep that in step with `Redactor.Settings`. Placeholders inside a text (`[redacted-host]`) are matched line by line, never as one pattern (browsers refuse very long ones). Only in `CustomCss` may other lines change.
- `changeSettings`, `runJob` and `refreshTitles` run on the server after approval (`SettingsRunner`, `JobRunner`, `TitleRefresher`). Network changes wait for Keep (`SettingsKeep.cs`); ones that need a restart are also covered by `NetworkRescue` and `CheckBeforeRestart`, because Jellyfin opens its ports before plugins load.
- A token with `HideAll` has no scopes, whatever it was given, and gets `Short()` answers. Anything new sent to an agent needs a version for it, without names or values it didn't send itself.
- `CollectionFolder.ValidateChildren` does nothing: scan `GetPhysicalFolders()`.
- Tokens, proposals: `access.json`; audit: `audit.json`, both in the plugin configuration folder `AgentAccess/` (mode 600). Only SHA-256 of a secret is stored.
- Any agent-supplied text shown on the Dashboard must be escaped (`esc()` / `textContent`).
- `ChangePolicy.PersonalDataPlugins` (Account Requests, Password Reset, Email Hub) keep email addresses. They're ordinary plugins (readable when ticked in `ReadablePluginSettings`, ticked by default; proposals allowed like any plugin), except that their settings also go through `Redactor.HideContactFields`. Add any new plugin that stores emails to that list.

## Testing

- `jellyfin/jellyfin:latest` (12.x) in Docker with the DLL in `/config/plugins/AgentAccess_<v>/`. Create a token on the Dashboard page (Playwright after signing in at `/web/#/login`), then call `AgentAccess/Api/*` with curl and the `X-Agent-Token` header.
- Jellyfin 12 API calls need `Authorization: MediaBrowser Client=..., Token="..."` (X-Emby-Token returns 401).

## Releases

- Versions below 1.0.0 (v0.x) are beta releases, listed in the KyleRobi Beta catalog. v1.0.0 is the first production release.
- Beta builds: push to the `beta` branch (main + the change). The `beta` job publishes a pre-release tagged `beta-<version>` and adds it to `manifest-beta.json` on main, which the KyleRobi Beta catalog reads. Pushing `beta` is the normal way to hand the maintainer a test build.

- Releases happen after the PR is merged, from the latest `main`. Claude publishes them with the **Publish release** button, but only after asking the maintainer and getting a yes each time:
  `gh api -X POST repos/kylerobi/jellyfin-plugin-agent-access/actions/workflows/build.yml/dispatches -f ref=main -f 'inputs[release_version]=X.Y.Z' -f 'inputs[changelog]=What changed, for people updating'`
  (or Actions → Build → Run workflow on `main`). The workflow creates the `vX.Y.Z` tag and release, then updates `manifest.json`. The maintainer can still release by creating a `vX.Y.Z` tag on GitHub.
- Don't delete or recreate a release after the workflow has run: the zip is attached to the original release, so a recreated one has no download and Jellyfin fails to install it.
- The release job refuses tags that aren't the latest commit on `main`, checks the uploaded zip, then commits the new version to `manifest.json` on `main`. Never edit `manifest.json` by hand except to remove a broken entry or reword a version's `changelog`.
- A release's version can't be reused. If a release goes wrong, release the next version.

## Changelogs

Jellyfin shows each version's `changelog` in its plugin catalog, so people can see why they should update. Write it for them: what changed or got fixed, in plain words, not how the code changed.
- **Release:** pass `inputs[changelog]` to the Publish release button. Left blank, `scripts/changelog.py` lists the commits since the last release that changed the plugin's source (docs, workflow and manifest commits are left out).
- **Beta:** the commits on `beta` that aren't on `main` yet are listed the same way.
- A commit whose subject doesn't suit users can carry its own text as one or more `Changelog: ...` lines in its message; `Changelog: none` leaves it out.

## Tabs and Menus notice

The settings page starts with a notice that asks for the Tabs and Menus plugin (`needsTabsAndMenus`). Every plugin of the catalog has the same block; its source is `docs/needs-tabs-and-menus.html` in jellyfin-plugin-tabs-and-menus. Change it there first, then copy it.
