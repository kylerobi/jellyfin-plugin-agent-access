#!/usr/bin/env bash
# Calls the Agent Access API without the token ever appearing in a command line, shell history or output.
#
#   agent-access.sh GET /Me
#   agent-access.sh GET '/Logs/log_20260101.log?tail=200&contains=error'
#   agent-access.sh POST /Proposals '{"title":"Run the library scan","reason":"...","method":"POST","path":"/Library/Refresh"}'
#
# Two ways to set it up:
#   Locked (recommended for AI assistants): run install-locked.sh once as root. The token then belongs to a separate
#     system account, and the assistant's account can run this script through sudo but can't read the token.
#   Simple: set AGENT_ACCESS_URL and keep the token in AGENT_ACCESS_TOKEN_FILE
#     (default ~/.config/agent-access/token, chmod 600).
set -euo pipefail

locked_dir=/etc/agent-access
locked_user=agent-access
installed=/usr/local/bin/agent-access

if [[ -f "$locked_dir/env" ]]; then
  if [[ "$(id -un)" != "$locked_user" ]]; then
    exec sudo -n -u "$locked_user" "$installed" "$@"
  fi
  # Settings come only from the root-owned file, never from the caller's environment.
  AGENT_ACCESS_URL="$(sed -n 's/^AGENT_ACCESS_URL=//p' "$locked_dir/env" | head -n1)"
  AGENT_ACCESS_TOKEN_FILE="$locked_dir/token"
fi

base="${AGENT_ACCESS_URL:?Set AGENT_ACCESS_URL to the Jellyfin address, e.g. http://192.168.1.10:8096}"
file="${AGENT_ACCESS_TOKEN_FILE:-$HOME/.config/agent-access/token}"

if [[ $# -lt 2 || $# -gt 3 ]]; then
  echo "Usage: $0 METHOD /Path [json-body]" >&2
  exit 2
fi

method="${1^^}"
path="$2"
body="${3:-}"

case "$method" in GET|POST|DELETE) ;; *) echo "Method must be GET, POST or DELETE." >&2; exit 2 ;; esac
if [[ ! "$path" =~ ^/[A-Za-z0-9/_.~?=\&%+,:-]*$ || "$path" == *..* ]]; then
  echo "Path has characters that aren't allowed." >&2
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

url="${base%/}/AgentAccess/Api/${path#/}"

# The header is built inside the curl command itself (a process substitution made earlier would already be closed).
# The body goes in on standard input, so a body starting with @ can't make curl read a local file.
args=(-sS --proto =http,https -X "$method" -H "Accept: application/json" -w '\nHTTP %{http_code}\n')
if [[ -n "$body" ]]; then
  printf '%s' "$body" | curl "${args[@]}" -H @<(printf 'X-Agent-Token: %s\n' "$(tr -d '[:space:]' < "$file")") \
    -H "Content-Type: application/json" --data-binary @- "$url"
else
  curl "${args[@]}" -H @<(printf 'X-Agent-Token: %s\n' "$(tr -d '[:space:]' < "$file")") "$url"
fi
