#!/usr/bin/env bash
# Publishes the version in Directory.Build.props as a GitHub release. Installed apps then offer it.
# Usage: raise <Version>, commit, then ./release.sh "what is new"
set -euo pipefail
cd "$(dirname "$0")"
version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' Directory.Build.props)
repo=$(sed -n 's|.*Repository = "\(.*\)";.*|\1|p' src/Parcel.Core/Updater.cs)
[ -z "$(git status --porcelain)" ] || { echo "Commit first." >&2; exit 1; }
[ -f ~/.config/parcel/update-key.pem ] || { echo "The update key is missing." >&2; exit 1; }
./fetch.sh
dotnet test tests/Parcel.Tests
./build.sh
git push origin HEAD
gh release create "v$version" dist/Parcel.exe dist/parcel-room-linux-x64 dist/parcel-room-linux-arm64 dist/update.txt dist/update.txt.sig dist/THIRD-PARTY-NOTICES.txt \
  --repo "$repo" --target "$(git rev-parse HEAD)" --title "Parcel $version" --notes "${1:-}"
