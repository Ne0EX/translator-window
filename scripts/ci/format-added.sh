#!/usr/bin/env bash
# `dotnet format whitespace` over the C# files a pull request ADDS (needs the .NET 8 SDK and the base branch fetched).
# Existing files are not checked: 150 of 312 files fail it today (6,852 findings), so a full-tree or touched-file gate
# would reject nearly every pull request. New files start clean; reformatting old ones is a separate, deliberate change.
# .editorconfig sets end_of_line = crlf for C#, but git stores LF and only a Windows checkout (autocrlf) restores CRLF.
# So the added files are copied to a scratch folder as CRLF, the way a Windows working tree has them, and checked there.
# Usage: scripts/ci/format-added.sh <base-ref>     e.g. origin/local-translator
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
base=${1:?usage: format-added.sh <base-ref>}

# Assigned on its own line so a failing git (missing base ref, shallow clone) fails the script instead of passing vacuously.
diff=$(git diff --name-only --diff-filter=A "$base...HEAD" -- '*.cs')
if [ -z "$diff" ]; then
  echo "format-added: no C# files added"
  exit 0
fi
mapfile -t added <<<"$diff"

scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
cp .editorconfig "$scratch/"
for file in "${added[@]}"; do
  echo "format-added: checking $file"
  mkdir -p "$scratch/$(dirname "$file")"
  sed 's/\r*$/\r/' "$file" > "$scratch/$file"
done
dotnet format whitespace --folder "$scratch" --verify-no-changes
