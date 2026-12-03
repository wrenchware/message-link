#!/bin/sh
# Runs only the installer's network-choice preflight in scratch folders. No install, systemd or providers.
set -eu
repo=$(cd "$(dirname "$0")/.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT HUP INT TERM
mkdir -p "$scratch/settings" "$scratch/units/messages-server.service.d"
# Exercise the actual preflight, before any package install or service shutdown.
sed -n '/^# A bare host has/,/^# .NET is in the package/{ /^# .NET is in the package/!p; }' \
    "$repo/docker/messages-server/systemd/install.sh" > "$scratch/choice.sh"
test -s "$scratch/choice.sh"
cat > "$scratch/run.sh" <<'EOF'
set -eu
settings=$1/settings
units=$1/units
google=$2
host_sign_in=$3
google_choice=$4
fail() { echo "$*" >&2; exit 1; }
. "$1/choice.sh"
printf '%s\n' "$save_host_sign_in"
EOF
run() { sh "$scratch/run.sh" "$scratch" "$1" "$2" "${3:-on}" </dev/null > "$scratch/result" 2>&1; }
expect() { run "$1" "$2" "${4:-on}"; test "$(cat "$scratch/result")" = "$3"; }
refused() { if run on no; then echo 'unapproved host accepted' >&2; exit 1; fi; grep -q 'Nothing was changed' "$scratch/result"; }

refused                         # fresh bare host, unattended
expect on no no keep            # an existing unapproved install still updates; sign-in stays off
expect on yes yes keep          # explicit host approval still works on an existing install
expect on yes yes               # explicit approval must be saved
expect off no no                # no browser: no new permission
printf 'MESSAGES_REMOTE_SIGNIN_HOST_NETWORK=1\n' > "$scratch/settings/environment"
expect on no no                 # an update keeps approval without asking again
printf 'MESSAGES_NETWORK_ISOLATED="1"\n' > "$scratch/settings/environment"
expect on no no                 # explicit isolated deployment
printf '# no environment override\n' > "$scratch/settings/environment"
printf '[Service]\nEnvironment=MESSAGES_NETWORK_ISOLATED=1\n' > "$scratch/units/messages-server.service.d/proxmox.conf"
expect on no no                 # a script-made Proxmox install remains unattended
printf 'MESSAGES_NETWORK_ISOLATED=0\n' > "$scratch/settings/environment"
refused                         # EnvironmentFile overrides the drop-in
printf 'MESSAGES_REMOTE_SIGNIN_HOST_NETWORK=1\nMESSAGES_REMOTE_SIGNIN_HOST_NETWORK=0\nMESSAGES_NETWORK_ISOLATED=0\n' > "$scratch/settings/environment"
refused                         # a later withdrawal must win
expect on no no keep            # withdrawal must not prevent unattended updates
expect on yes yes
printf 'PASS Linux sign-in install choices: fresh host, approval, update, isolated deployment, Proxmox and withdrawal\n'
