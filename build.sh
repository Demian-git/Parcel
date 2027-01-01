#!/usr/bin/env bash
# Builds dist/Parcel.exe and the room server for Linux, and signs the list of files the installed app checks before it updates.
set -euo pipefail
cd "$(dirname "$0")"
[ -f ~/.cliproom-sdk/env.sh ] && . ~/.cliproom-sdk/env.sh
./fetch.sh
rm -rf dist && mkdir dist
dotnet publish src/Parcel.Desktop -c Release -r win-x64 -o "$PWD/dist/.win"
mv dist/.win/Parcel.exe dist/ && rm -r dist/.win
for to in x64 arm64; do
  dotnet publish src/Parcel.Server -c Release -r linux-$to -o "$PWD/dist/.linux"
  mv dist/.linux/parcel-room dist/parcel-room-linux-$to && rm -r dist/.linux
done
cp THIRD-PARTY-NOTICES.txt dist/

# The key never goes to GitHub: its public half is in Updater.cs, and installed apps take nothing else.
key=~/.config/parcel/update-key.pem
if [ ! -f "$key" ]; then
  echo "No $key: this build cannot be released as an update." >&2
else
  version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' Directory.Build.props)
  (cd dist && { echo "$version"; sha256sum Parcel.exe; } > update.txt)
  openssl dgst -sha256 -sign "$key" -out dist/update.txt.sig dist/update.txt
  grep -q "$(openssl pkey -in "$key" -pubout -outform DER | base64 -w0)" src/Parcel.Core/Updater.cs || { echo "The key does not belong to Updater.cs." >&2; exit 1; }
fi
ls -lh dist
