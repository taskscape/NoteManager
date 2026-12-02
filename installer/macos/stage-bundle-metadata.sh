#!/usr/bin/env bash

stage_macos_bundle_metadata() {
  local app_dir="$1"
  local version="$2"
  local metadata_dir
  metadata_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

  mkdir -p "$app_dir/Contents/Resources"
  cp "$metadata_dir/NoteManager.icns" "$app_dir/Contents/Resources/"
  sed "s/__VERSION__/$version/g" \
    "$metadata_dir/Info.plist" > "$app_dir/Contents/Info.plist"
}
