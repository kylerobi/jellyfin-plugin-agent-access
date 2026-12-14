#!/usr/bin/env bash
# Sets up Agent Access so an AI assistant can use the token but never read it.
#
#   sudo bash install-locked.sh <assistant-account> <jellyfin-address>
#   e.g. sudo bash install-locked.sh claude http://192.168.1.10:8096
#
# What it does:
#   - creates the system account "agent-access" (no login, no home)
#   - asks for the token without showing it and saves it as /etc/agent-access/token, readable only by agent-access
#   - installs agent-access.sh as /usr/local/bin/agent-access (owned by root, so nobody else can change it)
#   - lets <assistant-account> run exactly that command as agent-access through sudo, and nothing else
# Run it again to replace the token or the address. Remove everything with: sudo bash install-locked.sh --remove
set -euo pipefail

dir=/etc/agent-access
user=agent-access
bin=/usr/local/bin/agent-access
rule=/etc/sudoers.d/agent-access
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

[[ $EUID -eq 0 ]] || { echo "Run this with sudo." >&2; exit 1; }

if [[ "${1:-}" == "--remove" ]]; then
  rm -f "$rule" "$bin"
  rm -rf "$dir"
  id "$user" >/dev/null 2>&1 && userdel "$user"
  echo "Removed. Revoke the token on the Agent Access page too."
  exit 0
fi

caller="${1:?Give the account the assistant runs as, e.g. claude}"
address="${2:?Give the Jellyfin address, e.g. http://192.168.1.10:8096}"
id "$caller" >/dev/null 2>&1 || { echo "No account named $caller." >&2; exit 1; }
[[ "$caller" != root && "$caller" != "$user" ]] || { echo "Pick the assistant's own account, not $caller." >&2; exit 1; }
address_shape='^https?://[][A-Za-z0-9.:_-]+(/[A-Za-z0-9._~/-]*)?$'
[[ "$address" =~ $address_shape ]] || { echo "That doesn't look like a Jellyfin address." >&2; exit 1; }

id "$user" >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin "$user"

install -d -o root -g root -m 755 "$dir"
install -o root -g root -m 755 "$here/agent-access.sh" "$bin"
printf 'AGENT_ACCESS_URL=%s\n' "$address" > "$dir/env"
chown root:root "$dir/env"; chmod 644 "$dir/env"

read -r -s -p "Paste the token (it won't be shown): " token; echo
token="$(printf '%s' "$token" | tr -d '[:space:]')"
[[ "$token" == jfaa_* ]] || { echo "That isn't an Agent Access token (they start with jfaa_)." >&2; exit 1; }
umask 077
printf '%s\n' "$token" > "$dir/token"
chown "$user:$user" "$dir/token"; chmod 600 "$dir/token"
unset token

printf '%s ALL=(%s) NOPASSWD: %s\n' "$caller" "$user" "$bin" > "$rule.tmp"
chmod 440 "$rule.tmp"
visudo -cf "$rule.tmp" >/dev/null && mv "$rule.tmp" "$rule"

echo "Done. $caller can now run: agent-access GET /Me"
if sudo -u "$caller" test -r "$dir/token"; then
  echo "WARNING: $caller can still read the token file." >&2
  exit 1
fi
echo "Checked: $caller can't read the token."
