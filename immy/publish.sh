#!/usr/bin/env bash
set -euo pipefail
die() { echo "$*" >&2; exit 1; }
sha() { sha256sum "$1" | cut -d' ' -f1; }
tag=${GITHUB_REF_NAME:?}
version=$(immy/version.sh)
[[ $GITHUB_REF == "refs/tags/immy/v$version" ]] || die "Expected a release tag"
FEED_URL="https://nuget.pkg.github.com/$GITHUB_REPOSITORY_OWNER/index.json"
packages=nupkgs
name="Microsoft.PowerShell.EditorServices.Host.$version.nupkg"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/assets"
cp "$packages/$name" "$work/assets/"
(cd "$work/assets" && sha256sum -- *) > "$work/SHA256SUMS"
dotnet nuget push "$packages/$name" --source "$FEED_URL" --api-key "$FEED_TOKEN" --skip-duplicate
attempts=6
nupkgs=("$name")
index=$(curl -fsSL -u "immy:$FEED_TOKEN" "$FEED_URL") || die "cannot read the service index $FEED_URL."
base=$(jq -r '[.resources[] | select(."@type" | startswith("PackageBaseAddress/3.0.0")) | ."@id"][0] // empty' <<< "$index")
[ -n "$base" ] || die "the service index names no PackageBaseAddress/3.0.0."
for name in "${nupkgs[@]}"; do
  id=${name%".$version.nupkg"}
  url="${base%/}/${id,,}/${version,,}/${id,,}.${version,,}.nupkg"
  for ((try = 1; ; try++)); do
    if curl -fsSL -u "immy:$FEED_TOKEN" -o "$work/feed.nupkg" "$url"; then break; fi
    [ "$try" -lt "$attempts" ] || die "the feed does not serve $id $version at $url."
    sleep 20
  done
  if [ "$(sha "$work/feed.nupkg")" != "$(sha "$packages/$name")" ]; then
    die "the feed holds a different $id $version. This version is used up: tag the next revision."
  fi
  echo "$id $version: the feed serves this run's bytes"
done

echo "== Release $tag"
if ! release=$(gh release view "$tag" --repo "$GITHUB_REPOSITORY" --json assets 2>&1); then
  grep -q 'release not found' <<< "$release" || die "cannot read the release $tag: $release"
  {
    echo "Package built from commit ${GITHUB_SHA}. SHA-256:"
    echo
    echo '```'
    cat "$work/SHA256SUMS"
    echo '```'
  } > "$work/notes.md"
  gh release create "$tag" --repo "$GITHUB_REPOSITORY" --verify-tag --title "$tag" --notes-file "$work/notes.md"
  release=$(gh release view "$tag" --repo "$GITHUB_REPOSITORY" --json assets)
fi
mkdir "$work/download"
for file in "$work"/assets/*; do
  name=${file##*/}
  if jq -e --arg n "$name" 'any(.assets[]; .name == $n)' <<< "$release" > /dev/null; then
    gh release download "$tag" --repo "$GITHUB_REPOSITORY" --pattern "$name" --dir "$work/download" --clobber
    [ "$(sha "$work/download/$name")" = "$(sha "$file")" ] ||
      die "the release $tag holds a different $name. This version is used up: tag the next revision."
    echo "$name: already on the release, same bytes"
  else
    gh release upload "$tag" --repo "$GITHUB_REPOSITORY" "$file"
    echo "$name: uploaded"
  fi
done
echo "Published $tag: 1 package on the feed, $(ls "$work/assets" | wc -l) files on the release."
