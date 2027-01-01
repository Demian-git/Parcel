#!/usr/bin/env bash
# Installs the room server as a user would, on a machine that may be thrown away: with sudo it changes the system.
set -euo pipefail
program=$(realpath "$1")
copy=$(mktemp -d)/parcel-room
cp "$program" "$copy"

sudo "$copy" install --space 5G | tee out.txt
key=$(sudo parcel-room key)
grep -q "$key" out.txt
[ "$(systemctl is-active parcel-room)" = active ] && [ "$(systemctl is-enabled parcel-room)" = enabled ]
# Whoever connects is greeted.
timeout 5 bash -c 'exec 3<>/dev/tcp/127.0.0.1/8722; head -c 40 <&3' | tr -d '\0' | grep -q '"kind":"hello"'
# The key is for root alone.
if cat /var/lib/parcel-room/key 2>/dev/null; then echo "Anybody can read the key." >&2; exit 1; fi

# Once more, as for a new version: the same key, another port.
sudo "$copy" install --port 8800 > out.txt
grep -q "$key" out.txt && grep -q ':8800' out.txt
timeout 5 bash -c 'exec 3<>/dev/tcp/127.0.0.1/8800; head -c 40 <&3' | tr -d '\0' | grep -q hello
sudo journalctl -u parcel-room --no-pager | tail -5

sudo parcel-room uninstall
[ ! -e /usr/local/bin/parcel-room ] && [ ! -e /var/lib/parcel-room ] && [ ! -e /etc/systemd/system/parcel-room.service ]
! systemctl is-active parcel-room

# For one account, without sudo.
if systemctl --user is-system-running > /dev/null 2>&1 || systemctl --user list-units > /dev/null 2>&1; then
  "$copy" install --port 8801
  [ "$(systemctl --user is-active parcel-room)" = active ]
  ~/.local/bin/parcel-room uninstall
  [ ! -e ~/.local/share/parcel-room ]
else echo "No user services here: that part was skipped."; fi
rm out.txt
echo "The server installs, runs, renews and goes."
