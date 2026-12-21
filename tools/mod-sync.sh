#!/usr/bin/env bash
# Copy the MMusicSpeaker mod from this repo (the source of truth) to its publish repo, and check it compiles.
#
# The publish repo (default ~/SpaceEngineers/Mods/MMusicSpeaker, override with MOD_PUBLISH_DIR) is a git repo
# that semod publishes from; the game also loads it as the "local" mod copy. This script never commits or
# publishes: it prints the commands for that.
#
# Usage: tools/mod-sync.sh [--no-check]
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
src="$repo/mod/MMusicSpeaker"
dst="${MOD_PUBLISH_DIR:-$HOME/SpaceEngineers/Mods/MMusicSpeaker}"

[[ -d "$dst/.git" ]] || { echo "No publish repo at $dst (set MOD_PUBLISH_DIR)" >&2; exit 1; }

# Mirror Data/ (so deleted or renamed scripts go away too). deploy.json and modinfo.sbmi hold the Workshop
# owner's Steam ID, so they live only in the publish repo; metadata.mod is the same in both.
rsync -a --delete "$src/Data/" "$dst/Data/"
cp "$src/metadata.mod" "$dst/"

echo "Synced $src -> $dst"
git -C "$dst" status --short

if [[ "${1:-}" != "--no-check" ]]; then
  semod check -C "$dst" main
fi

cat <<EOF

To publish (only when the user says so):
  git -C "$dst" add -A && git -C "$dst" commit -m "..."
  semod publish main -C "$dst" -y --no-tag -m "..."
EOF
