#!/usr/bin/env bash
# Fails when the checkout differs from the upstream tag in a file that allowed-paths.txt does not list.
# Committed, uncommitted, and untracked changes all count.
# usage: immy/check-allowed-paths.sh [<upstream tag>]        default: the nearest annotated upstream tag
set -euo pipefail
immy=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
cd "$immy/.."
# The base: the argument, immy/BASE on a line branch, or the nearest annotated upstream tag (the bridge).
tag=${1:-$(cat immy/BASE 2>/dev/null || git describe --match 'v[0-9]*' --abbrev=0)}

exclude=()
while IFS= read -r line; do
  line=${line%%#*}
  line=${line%"${line##*[![:space:]]}"}
  [ -n "$line" ] && exclude+=(":(top,exclude,glob)$line")
done < "$immy/allowed-paths.txt"

outside=$( { git diff --name-only "$tag" -- . "${exclude[@]}"; git ls-files --others --exclude-standard -- . "${exclude[@]}"; } | sort -u)
if [ -n "$outside" ]; then
  echo "Changed against $tag but not listed in immy/allowed-paths.txt:" >&2
  echo "$outside" | sed 's/^/  /' >&2
  exit 1
fi
echo "Every difference from $tag is in a file that immy/allowed-paths.txt lists."
