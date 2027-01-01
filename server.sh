#!/usr/bin/env bash
# Makes vendor/parcel-room-*.gz: the room server for Linux, which the app carries and puts on the user's server.
set -euo pipefail
cd "$(dirname "$0")"
[ -f ~/.cliproom-sdk/env.sh ] && . ~/.cliproom-sdk/env.sh
for to in x64 arm64; do
  dotnet publish src/Parcel.Server -c Release -r linux-$to -o "$PWD/vendor/room-$to"
  gzip -9nc "vendor/room-$to/parcel-room" > "vendor/parcel-room-$to.gz"
done
ls -lh vendor/parcel-room-*.gz
