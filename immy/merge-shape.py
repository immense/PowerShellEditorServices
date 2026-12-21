#!/usr/bin/env python3
"""immy-merge-shape: checks the shape of a pull request into a line, bridge or hotfix branch.

For each merge M in base..head:
  - every file whose resolution differs from git's own merge (git show --remerge-diff) must be one git reports in
    conflict (git merge-tree): a merge may resolve conflicts, never carry another edit;
  - an adoption merge is one whose second parent is the commit of an upstream tag v<x.y.z> that the base does not
    contain. A pull request has at most one, and its tag is the head's immy/BASE. Any other merge (an "Update branch")
    must have an empty remerge-diff.
A metadata commit changes only immy/BASE and immy/REVISION: BASE is the adoption merge's tag (or, without one,
unchanged, except that a branch without immy/BASE may gain one naming an upstream tag its base contains); REVISION is 1 after an adoption merge, otherwise unchanged, except in a pull request into immy/hotfix/*
or one whose only change is immy/REVISION, where it must exceed the base's.
Every other commit is listed; one that changes a file outside immy/ and .github/ needs a PATCHES.md row with its
subject. The full remerge-diff and a deletion report (lines removed from upstream files, not removed before) are
written for the reviewer; they do not decide pass or fail.

usage: immy/merge-shape.py --base <sha> --head <sha> --target <branch> [--report <folder>]
Git runs with rerere off and the plain conflict style, ort with default rename detection, built-in drivers only.
"""

import argparse
import os
import re
import subprocess
import sys

METADATA = {"immy/BASE", "immy/REVISION"}


def git(*args, check=True):
    env = {k: v for k, v in os.environ.items() if not k.startswith(("GIT_CONFIG", "GIT_DIR", "GIT_INDEX"))}
    env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull, LC_ALL="C")
    p = subprocess.run(["git", "-c", "rerere.enabled=false", "-c", "merge.conflictStyle=merge",
                        "-c", "core.hooksPath=/dev/null", "-c", "diff.external=", "-c", "core.pager=cat", *args],
                       capture_output=True, env=env)
    if check and p.returncode not in (0,):
        raise RuntimeError(f"git {' '.join(args[:3])}: {p.stderr.decode(errors='replace')[:300]}")
    return p.stdout.decode("utf-8", errors="replace"), p.returncode


def out(*args):
    return git(*args)[0]


def lines(*args):
    return [l for l in out(*args).split("\n") if l]


def file_at(rev, path):
    text, rc = git("show", f"{rev}:{path}", check=False)
    return text.strip() if rc == 0 else None


def upstream_tag_commits(pattern=r"v\d+\.\d+\.\d+"):
    tags = {}
    for t in lines("tag", "--list", "v[0-9]*"):
        if re.fullmatch(pattern, t):
            tags[out("rev-parse", f"{t}^{{commit}}").strip()] = t
    return tags


def conflicted(m1, m2):
    text, rc = git("merge-tree", "--write-tree", "--name-only", "--no-messages", m1, m2, check=False)
    if rc not in (0, 1):
        raise RuntimeError("git merge-tree failed")
    return set(l for l in text.split("\n")[1:] if l)


def introduces_base(base, base_base, new_base, tags):
    """A branch without immy/BASE may gain one that names an upstream tag the base already contains."""
    return (base_base is None and new_base in tags.values()
            and git("merge-base", "--is-ancestor", f"{new_base}^{{commit}}", base, check=False)[1] == 0)


def check(base, head, target, report=None):
    problems, notes = [], []
    tags = upstream_tag_commits()
    # Merges inside Microsoft's history arrive with its tags and are Microsoft's, like its other commits.
    merges = lines("rev-list", "--merges", "--reverse", f"{base}..{head}", *[f"^{c}" for c in tags])
    adoption = []
    remerge_all = []
    for m in merges:
        parents = out("rev-list", "--parents", "-n", "1", m).split()[1:]
        if len(parents) != 2:
            problems.append(f"{m[:12]}: a merge with {len(parents)} parents")
            continue
        m1, m2 = parents
        r = set(lines("show", "--remerge-diff", "--no-renames", "--format=", "--name-only", m))
        c = conflicted(m1, m2)
        remerge_all.append((m, out("show", "--remerge-diff", "--no-renames", "--format=%H %s", m)))
        is_adoption = m2 in tags and git("merge-base", "--is-ancestor", m2, base, check=False)[1] != 0
        if is_adoption:
            adoption.append((m, tags[m2], m2))
            extra = sorted(r - c)
            if extra:
                problems.append(f"{m[:12]} merges {tags[m2]} and also changes files git did not report in conflict: "
                                + ", ".join(extra))
        elif r:
            problems.append(f"{m[:12]} is not an adoption merge and its result differs from git's own merge in: "
                            + ", ".join(sorted(r)))
    if len(adoption) > 1:
        problems.append("more than one adoption merge: " + ", ".join(t for _, t, _ in adoption))
    head_base = file_at(head, "immy/BASE")
    base_base = file_at(base, "immy/BASE")
    if adoption:
        m, tag, m2 = adoption[0]
        if head_base != tag:
            problems.append(f"immy/BASE at the head is {head_base!r}, the adoption merge brings {tag}")
        elif out("rev-parse", f"{head_base}^{{commit}}").strip() != m2:
            problems.append(f"the adoption merge's second parent is not {head_base}'s commit")
    # Our commits: Microsoft's arrive through the adoption merge and are counted, not listed.
    non_merges = lines("rev-list", "--no-merges", "--reverse", f"{base}..{head}", *[f"^{c}" for c in tags])
    upstream_count = len(lines("rev-list", "--no-merges", f"{base}..{head}")) - len(non_merges)
    if upstream_count:
        notes.append(f"({upstream_count} of Microsoft's commits arrive through the merge)")
    patches = file_at(head, "immy/PATCHES.md") or ""
    only_revision = True
    for c in non_merges:
        files = set(lines("diff-tree", "--no-commit-id", "-r", "--no-renames", "--name-only", c))
        subject = out("log", "-1", "--format=%s", c).strip()
        if files - {"immy/REVISION"}:
            only_revision = False
        notes.append(f"{c[:12]} {subject}")
        if files and files <= METADATA:
            b = file_at(c, "immy/BASE")
            r = file_at(c, "immy/REVISION")
            pb, pr = file_at(c + "^", "immy/BASE"), file_at(c + "^", "immy/REVISION")
            if "immy/BASE" in files:
                if not (adoption and b == adoption[0][1]) and not introduces_base(base, base_base, b, tags):
                    problems.append(f"{c[:12]} sets immy/BASE to {b!r} without an adoption merge of that tag")
            if "immy/REVISION" in files and not adoption:
                hotfix = target.startswith("immy/hotfix/")
                if not (hotfix or set(lines("diff", "--name-only", base, head)) == {"immy/REVISION"}):
                    problems.append(f"{c[:12]} changes immy/REVISION outside a hotfix or revision-only pull request")
                elif not (r and pr and r.isdigit() and pr.isdigit() and int(r) > int(file_at(base, "immy/REVISION") or 0)):
                    problems.append(f"{c[:12]} must raise immy/REVISION above the base's")
            continue
        outside = sorted(f for f in files if not f.startswith(("immy/", ".github/")))
        if outside and f"| {subject} |" not in patches:
            problems.append(f"{c[:12]} changes {', '.join(outside[:3])} but immy/PATCHES.md has no row '{subject}'")
    head_rev, base_rev = file_at(head, "immy/REVISION"), file_at(base, "immy/REVISION")
    if adoption:
        if head_rev != "1":
            problems.append(f"immy/REVISION at the head is {head_rev!r}; after an adoption merge it is 1")
    elif head_rev != base_rev:
        # Whatever commit changes it, and with whatever else.
        if not (target.startswith("immy/hotfix/") or set(lines("diff", "--name-only", base, head)) == {"immy/REVISION"}):
            problems.append(f"immy/REVISION changes from {base_rev!r} to {head_rev!r} outside a hotfix or "
                            "revision-only pull request")
        elif not (head_rev and head_rev.isdigit() and int(head_rev) > (int(base_rev) if base_rev and base_rev.isdigit() else 0)):
            problems.append(f"immy/REVISION must rise above the base's {base_rev!r}, not become {head_rev!r}")
    elif head_base != base_base and not introduces_base(base, base_base, head_base, tags):
        problems.append(f"immy/BASE changes from {base_base!r} to {head_base!r} without an adoption merge")
    if report:
        os.makedirs(report, exist_ok=True)
        with open(os.path.join(report, "remerge-diff.txt"), "w", encoding="utf-8") as f:
            for m, d in remerge_all:
                f.write(d + "\n")
        with open(os.path.join(report, "deletion-report.txt"), "w", encoding="utf-8") as f:
            f.write(deletion_report(base, head, head_base, base_base))
    return problems, notes, adoption


def removed_lines(a, b):
    rem = {}
    current = None
    for l in out("diff", "--no-renames", "--no-ext-diff", "-U0", a, b, "--", ".", ":(exclude)immy/",
                 ":(exclude).github/").split("\n"):
        if l.startswith("--- a/"):
            current = l[6:]
        elif l.startswith("-") and not l.startswith("---") and current:
            rem.setdefault(current, []).append(l[1:])
    return rem


def deletion_report(base, head, head_base, base_base):
    if not head_base or not base_base:
        return "No immy/BASE on both sides: no deletion report.\n"
    now = removed_lines(head_base, head)
    before = removed_lines(base_base, base)
    outp = []
    for path in sorted(now):
        new = [l for l in now[path] if l not in set(before.get(path, []))]
        if new:
            outp.append(f"== {path}")
            outp += ["- " + l for l in new]
    return "\n".join(outp) + "\n" if outp else "No upstream line is newly removed.\n"


def main(argv=None):
    ap = argparse.ArgumentParser(description="Check the shape of a pull request into an immy/ branch.")
    ap.add_argument("--base", required=True)
    ap.add_argument("--head", required=True)
    ap.add_argument("--target", required=True)
    ap.add_argument("--report")
    a = ap.parse_args(argv)
    problems, notes, adoption = check(a.base, a.head, a.target, a.report)
    print("Commits:")
    for n in notes:
        print("  " + n)
    print("Adoption merge: " + (", ".join(f"{m[:12]} ({t})" for m, t, _ in adoption) if adoption else "none"))
    for p in problems:
        print("PROBLEM: " + p)
    print("merge shape: " + ("ok" if not problems else f"{len(problems)} problems"))
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
