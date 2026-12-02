#!/usr/bin/env bash

set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
PROJECT="$SCRIPT_DIR/src/NoteManager.Desktop/NoteManager.Desktop.csproj"
CONFIGURATION="${NOTEMANAGER_CONFIGURATION:-Debug}"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "Error: the .NET SDK is not installed or 'dotnet' is not on PATH." >&2
  exit 1
fi

if [[ "$(uname -s)" == "Darwin" ]]; then
  source "$SCRIPT_DIR/installer/macos/stage-bundle-metadata.sh"
  app_dir="$SCRIPT_DIR/artifacts/local-app/$CONFIGURATION/NoteManager.app"
  version="$(dotnet msbuild "$PROJECT" -nologo -getProperty:VersionPrefix "-p:Configuration=$CONFIGURATION")"
  stage_macos_bundle_metadata "$app_dir" "$version"

  echo "Building and starting NoteManager ($CONFIGURATION)..."
  exec dotnet run \
    --project "$PROJECT" \
    --configuration "$CONFIGURATION" \
    "-p:OutDir=$app_dir/Contents/MacOS/" \
    -p:UseAppHost=true \
    -- "$@"
fi

echo "Building NoteManager ($CONFIGURATION)..."
dotnet build "$PROJECT" --configuration "$CONFIGURATION"

echo "Starting NoteManager..."
exec dotnet run \
  --project "$PROJECT" \
  --configuration "$CONFIGURATION" \
  --no-build \
  -- "$@"
