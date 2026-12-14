#!/usr/bin/env bash
# Calls the Agent Access API without the token ever appearing in a command line, shell history or output.
#
#   agent-access.sh GET /Me
#   agent-access.sh GET '/Logs/log_20260101.log?tail=200&contains=error'
#   agent-access.sh POST /Proposals '{"title":"Run the library scan","reason":"...","method":"POST","path":"/Library/Refresh"}'
#
# Settings (environment):
#   AGENT_ACCESS_URL         Jellyfin address, e.g. http://192.168.1.10:8096 (required)
#   AGENT_ACCESS_TOKEN_FILE  file holding the token (default ~/.config/agent-access/token); must not be readable by others
set -euo pipefail

base="${AGENT_ACCESS_URL:?Set AGENT_ACCESS_URL to the Jellyfin address, e.g. http://192.168.1.10:8096}"
file="${AGENT_ACCESS_TOKEN_FILE:-$HOME/.config/agent-access/token}"

if [[ $# -lt 2 ]]; then
  echo "Usage: $0 METHOD /Path [json-body]" >&2
  exit 2
fi

if [[ ! -r "$file" ]]; then
  echo "No token file at $file. Save the token there and run: chmod 600 '$file'" >&2
  exit 2
fi

mode="$(stat -c %a "$file" 2>/dev/null || stat -f %Lp "$file")"
if [[ "${mode: -2}" != "00" ]]; then
  echo "$file can be read by other accounts. Run: chmod 600 '$file'" >&2
  exit 2
fi

method="$1"
path="$2"
body="${3:-}"
url="${base%/}/AgentAccess/Api/${path#/}"

args=(-sS -X "$method" -H "Accept: application/json" -H @<(printf 'X-Agent-Token: %s\n' "$(tr -d '[:space:]' < "$file")") -w '\nHTTP %{http_code}\n')
if [[ -n "$body" ]]; then
  args+=(-H "Content-Type: application/json" --data-binary "$body")
fi

curl "${args[@]}" "$url"
