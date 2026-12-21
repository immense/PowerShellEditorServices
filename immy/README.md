# Editor Services 3.18

Merge reviewed changes into `immy/3.18` with merge commits. Never rebase the
published line. Keep one commit per patch. Add the exact subject to PATCHES.md
and list any new paths in allowed-paths.txt, each in its own commit. Run
`immy/check-allowed-paths.sh` and `python3 immy/merge-shape.py --base origin/immy/3.18 --head HEAD --target immy/3.18`
before opening a PR. Merge an upstream release as the second parent, resolving
only conflicts. Update BASE and reset REVISION to 1 in a metadata commit.

## Local verification

Use the SDK from global.json, .NET 8 runtime, PowerShell 7, InvokeBuild and platyPS.
Run from the repository root in bash.

```bash
pwsh -NoProfile -Command 'Invoke-Build -File ./PowerShellEditorServices.build.ps1 -Configuration Release Build,LayoutModule,TestPS74'
dotnet pack packaging/*/*.csproj -c Release -p:PackageVersion="$(immy/version.sh)" -o nupkgs
immy/compare-packages.sh old.nupkg nupkgs/*.nupkg
```

The comparison prints SHA-256 differences by entry. Expect generated build dates,
commit IDs, symbols and NuGet metadata to vary between builds.

## Release

| Build | Version example |
| --- | --- |
| Local | 3.18.1.2-local.abcdef0 |
| Branch push | 3.18.1.2-ci.abcdef0 |
| Lightweight release tag | 3.18.1.2 |

Reserve unsuffixed versions for tag builds. Revision 1 was used locally.
Before releasing, configure the immy-editor-feed environment with required
reviewers and an immy/v* tag restriction. Self-approval is allowed.
Protect line branches against force pushes and release tags against changes.

1. For subsequent releases raise REVISION in a revision-only PR.
2. After checks pass, create a lightweight tag such as `immy/v3.18.1.2` on
   the reviewed line commit and push just that tag.
3. Review the package and approve deployment. The job pushes to GitHub Packages,
   checks the downloaded SHA-256 and attaches the package to the GitHub release.
   Retry the publish job with the original artifact. If bytes differ, use a new revision.
4. Update the host dependency in immybot and run editor integration tests there.
