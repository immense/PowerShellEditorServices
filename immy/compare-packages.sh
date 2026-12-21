#!/usr/bin/env bash
# Compare every uncompressed entry, including NuGet metadata and symbols.
set -eu
python3 - "$1" "$2" <<'PY'
import hashlib, sys, zipfile

def hashes(path):
    with zipfile.ZipFile(path) as archive:
        return {name: hashlib.sha256(archive.read(name)).hexdigest()
                for name in archive.namelist()}

old, new = map(hashes, sys.argv[1:])
print(f"{len(old)} old entries, {len(new)} new entries")
for name in sorted(old.keys() | new.keys()):
    if old.get(name) != new.get(name):
        print("added" if name not in old else "removed" if name not in new else "changed", name)
PY
