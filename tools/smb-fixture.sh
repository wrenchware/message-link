#!/bin/sh
# Isolated Samba fixture. No system service or real share is used. Run as root inside a disposable Linux/WSL environment.
set -eu
root=/tmp/message-link-smb-fixture
case "${1:-start}" in
  stop)
    if [ -f "$root/pid/smbd.pid" ]; then kill "$(cat "$root/pid/smbd.pid")"; fi
    exit 0 ;;
  start) ;;
  *) exit 2 ;;
esac
mkdir -p "$root" "$root/private" "$root/state" "$root/cache" "$root/lock" "$root/pid" "$root/share/backups" "$root/readonly"
chmod 700 "$root/private"
chmod 755 "$root" "$root/share" "$root/readonly"
chown nobody:nobody "$root/share/backups"
cat > "$root/smb.conf" <<EOF
[global]
workgroup = WORKGROUP
server role = standalone server
security = user
map to guest = Never
interfaces = 127.0.0.1
bind interfaces only = yes
smb ports = 14459
server min protocol = SMB3_00
server signing = mandatory
smb encrypt = required
private dir = $root/private
state directory = $root/state
cache directory = $root/cache
lock directory = $root/lock
pid directory = $root/pid
log file = $root/samba.log
log level = 0
passdb backend = tdbsam:$root/private/passdb.tdb
load printers = no
disable spoolss = yes
[fixture]
path = $root/share
read only = no
valid users = nobody
wide links = no
[readonly]
path = $root/readonly
read only = yes
valid users = nobody
EOF
# Public synthetic fixture credential; never use for a real share.
printf 'fixture-only\nfixture-only\n' | smbpasswd -s -a nobody -c "$root/smb.conf" > /dev/null
smbd -D -s "$root/smb.conf"
echo 'Isolated SMB fixture listening on loopback port 14459.'
