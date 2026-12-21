#!/usr/bin/env bash
set -euo pipefail
prefix=$(sed -n 's/.*<VersionPrefix>\(.*\)<\/VersionPrefix>.*/\1/p' PowerShellEditorServices.Common.props)
revision=$(cat immy/REVISION)
[[ $prefix =~ ^[0-9]+\.[0-9]+\.[0-9]+$ && v$prefix == "$(cat immy/BASE)" && $revision =~ ^[1-9][0-9]*$ ]] || exit 1
version=$prefix.$revision
if [[ ${GITHUB_REF:-} == refs/tags/* ]]; then
    [[ $GITHUB_REF == "refs/tags/immy/v$version" && $(git cat-file -t "$GITHUB_REF") == commit ]] || {
        echo "Expected lightweight tag immy/v$version" >&2
        exit 1
    }
elif [[ ${GITHUB_ACTIONS:-} == true ]]; then
    version+=-ci.$(git rev-parse --short HEAD)
else
    version+=-local.$(git rev-parse --short HEAD)
fi
echo "$version"
