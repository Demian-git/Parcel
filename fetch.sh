#!/usr/bin/env bash
# Gets the rclone that goes into Parcel.exe, unchanged, and checks that it is the one meant here.
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p vendor && cd vendor
get() {
  echo "$2  $1" | sha256sum -c --status 2>/dev/null && return
  curl -fsSL --retry 3 -o "$1.part" "$3" && echo "$2  $1.part" | sha256sum -c --quiet && mv "$1.part" "$1" && echo "$1"
}
rclone=https://github.com/rclone/rclone/releases/download/v1.76.1/rclone-v1.76.1
get rclone-windows.zip dd427474e0cdb8bf1461c742340c893f153ec7bede92e5c1c80659248ec1dfa8 $rclone-windows-amd64.zip
# Only for tests on Linux.
get rclone-linux.zip 76e009a1d5d9325eeec3f9e0f6140c48f7b06a8cc66cec4d8ce8f1024ffa6c31 $rclone-linux-amd64.zip
