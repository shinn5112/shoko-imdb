#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
workspace=$PWD
stage=$(mktemp -d "${TMPDIR:-/tmp}/shoko-imdb-package.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
mkdir "$stage/plugin"

podman run --rm --userns=keep-id \
  -v "$workspace:/workspace:Z" \
  -v "$stage:/package:Z" \
  shoko-imdb-build sh -ec '
    dotnet test tests/Shoko.Plugin.Imdb.Tests.csproj -c Release
    dotnet build Shoko.Plugin.Imdb.csproj -c Release -o /package/plugin
    dotnet msbuild Shoko.Plugin.Imdb.csproj -getProperty:Version > /package/version
  '

version=$(<"$stage/version")
if [[ ! $version =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$ ]]; then
  echo "Invalid project version: $version" >&2
  exit 1
fi

test -f "$stage/plugin/Shoko.Plugin.Imdb.dll"
archive="shoko-imdb-$version.zip"
(
  cd "$stage/plugin"
  zip -q -r "$stage/$archive" .
)
unzip -tq "$stage/$archive"
mkdir -p "$workspace/dist"
mv -f "$stage/$archive" "$workspace/dist/$archive"
(
  cd "$workspace/dist"
  sha256sum "$archive" > "$archive.sha256"
)
echo "Package: $workspace/dist/$archive"
