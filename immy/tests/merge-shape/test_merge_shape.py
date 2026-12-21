"""immy-merge-shape on small synthetic repositories."""

import os
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..")))
import importlib.util  # noqa: E402

spec = importlib.util.spec_from_file_location("merge_shape", os.path.join(os.path.dirname(__file__), "..", "..",
                                                                          "merge-shape.py"))
MS = importlib.util.module_from_spec(spec)
spec.loader.exec_module(MS)

ENV = dict(os.environ, GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull, GIT_AUTHOR_NAME="t",
           GIT_AUTHOR_EMAIL="t@t", GIT_COMMITTER_NAME="t", GIT_COMMITTER_EMAIL="t@t")


def g(*args, check=True):
    p = subprocess.run(["git", "-c", "rerere.enabled=false", "-c", "merge.conflictStyle=merge", *args],
                       capture_output=True, text=True, env=ENV)
    if check and p.returncode:
        raise AssertionError(p.stderr)
    return p.stdout.strip()


def write(path, text):
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    with open(path, "w") as f:
        f.write(text)


def commit(msg, **files):
    for p, t in files.items():
        write(p.replace("__", "/"), t)
    g("add", "-A")
    g("commit", "-q", "-m", msg)
    return g("rev-parse", "HEAD")


class MergeShape(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.old = os.getcwd()
        os.chdir(self.tmp.name)
        g("init", "-q", "-b", "upstream")
        commit("upstream 1.0.0", **{"src__a.cs": "a1\na2\na3\n", "src__b.cs": "b1\nb2\n", "src__c.cs": "c1\n"})
        g("tag", "-a", "-m", "v1.0.0", "v1.0.0")
        commit("upstream 1.0.1", **{"src__b.cs": "b1\nb2 fixed\n", "src__c.cs": "c1 changed\n"})
        g("tag", "-a", "-m", "v1.0.1", "v1.0.1")
        g("switch", "-q", "-c", "line", "v1.0.0")
        commit("immy: tooling", **{"immy__BASE": "v1.0.0\n", "immy__REVISION": "3\n",
                                   "immy__PATCHES.md": "| Patch a | x | seam | none |\n| Patch c | x | seam | none |\n"})
        commit("Patch a", **{"src__a.cs": "a1\na2 patched\na3\n"})
        commit("Patch c", **{"src__c.cs": "c1 patched\n"})
        self.base = g("rev-parse", "HEAD")
        g("switch", "-q", "-c", "candidate")

    def tearDown(self):
        os.chdir(self.old)
        self.tmp.cleanup()

    def adopt(self, resolve_c="c1 patched and changed\n"):
        p = subprocess.run(["git", "-c", "rerere.enabled=false", "merge", "--no-ff", "--no-edit", "v1.0.1"],
                           capture_output=True, text=True, env=ENV)
        if p.returncode:
            write("src/c.cs", resolve_c)
            g("add", "-A")
            g("commit", "-q", "--no-edit")
        return g("rev-parse", "HEAD")

    def metadata(self, base="v1.0.1", revision="1"):
        return commit("immy: base and revision", **{"immy__BASE": base + "\n", "immy__REVISION": revision + "\n"})

    def problems(self, target="line"):
        return MS.check(self.base, g("rev-parse", "HEAD"), target)[0]

    def test_an_adoption_with_a_resolved_conflict_passes(self):
        self.adopt()
        self.metadata()
        self.assertEqual(self.problems(), [])

    def test_an_extra_edit_inside_the_adoption_merge_fails(self):
        self.adopt()
        write("src/a.cs", "a1\na2 patched\na3 sneaked in\n")
        g("add", "-A")
        g("commit", "-q", "--amend", "--no-edit")
        self.metadata()
        self.assertTrue(any("did not report in conflict" in p and "src/a.cs" in p for p in self.problems()))

    def test_an_update_branch_merge_must_be_empty(self):
        self.adopt()
        self.metadata()
        g("switch", "-q", "line")
        commit("immy: unrelated", **{"immy__notes.txt": "x\n"})
        g("switch", "-q", "candidate")
        g("merge", "--no-ff", "--no-edit", "line")
        self.assertEqual(self.problems(), [])
        write("src/b.cs", "b1\nb2 fixed\nhidden\n")
        g("add", "-A")
        g("commit", "-q", "--amend", "--no-edit")
        self.assertTrue(any("not an adoption merge" in p for p in self.problems()))

    def test_base_and_revision_must_follow_the_adoption(self):
        self.adopt()
        self.metadata(base="v1.0.0")
        self.assertTrue(any("immy/BASE" in p for p in self.problems()))
        self.metadata(base="v1.0.1", revision="4")
        self.assertTrue(any("REVISION" in p for p in self.problems()))

    def test_a_patch_without_a_patches_row_fails(self):
        commit("Patch b, unlisted", **{"src__b.cs": "b1\nb2 ours\n"})
        self.assertTrue(any("PATCHES.md has no row" in p for p in self.problems()))

    def test_base_cannot_change_without_an_adoption(self):
        self.metadata(base="v1.0.1", revision="3")
        self.assertTrue(any("immy/BASE" in p for p in self.problems()))

    def test_a_line_without_a_base_may_name_one_it_contains(self):
        g("switch", "-q", "-c", "bare", "v1.0.0")
        commit("immy: tooling without a base", **{"immy__REVISION": "1\n", "immy__PATCHES.md": ""})
        self.base = g("rev-parse", "HEAD")
        commit("immy: name the base", **{"immy__BASE": "v1.0.0\n", "immy__tool.sh": "x\n"})
        self.assertEqual(self.problems(), [])
        commit("immy: name a base it does not contain", **{"immy__BASE": "v1.0.1\n"})
        self.assertTrue(any("immy/BASE" in p for p in self.problems()))

    def test_a_revision_only_pull_request_must_raise_it(self):
        commit("immy: revision 4", **{"immy__REVISION": "4\n"})
        self.assertEqual(self.problems(), [])
        commit("immy: revision 2", **{"immy__REVISION": "2\n"})
        self.assertTrue(any("raise immy/REVISION" in p for p in self.problems()))

    def test_a_revision_change_mixed_with_other_files_is_checked(self):
        commit("immy: tooling and a lower revision", **{"immy__REVISION": "2\n", "immy__tool.sh": "x\n"})
        self.assertTrue(any("immy/REVISION" in p for p in self.problems()))

    def test_microsofts_own_merges_are_not_checked_as_ours(self):
        g("switch", "-q", "-c", "side", "v1.0.1")
        commit("upstream side", **{"src__b.cs": "b1\nb2 side\n"})
        g("switch", "-q", "upstream")
        commit("upstream main", **{"src__b.cs": "b1\nb2 main\n"})
        p = subprocess.run(["git", "merge", "--no-ff", "--no-edit", "side"], capture_output=True, text=True, env=ENV)
        self.assertNotEqual(p.returncode, 0)
        write("src/b.cs", "b1\nb2 resolved\n")
        g("add", "-A")
        g("commit", "-q", "--no-edit")
        g("tag", "-a", "-m", "v1.0.2", "v1.0.2")
        g("switch", "-q", "candidate")
        p = subprocess.run(["git", "-c", "rerere.enabled=false", "merge", "--no-ff", "--no-edit", "v1.0.2"],
                           capture_output=True, text=True, env=ENV)
        if p.returncode:
            write("src/c.cs", "c1 patched and changed\n")
            g("add", "-A")
            g("commit", "-q", "--no-edit")
        self.metadata(base="v1.0.2")
        self.assertEqual(self.problems(), [])

    def test_two_adoption_merges_fail(self):
        g("switch", "-q", "upstream")
        commit("upstream 1.0.2", **{"src__b.cs": "b1\nb2 fixed again\n"})
        g("tag", "-a", "-m", "v1.0.2", "v1.0.2")
        g("switch", "-q", "candidate")
        self.adopt()
        g("merge", "--no-ff", "--no-edit", "v1.0.2")
        self.metadata(base="v1.0.2")
        self.assertTrue(any("more than one adoption merge" in p for p in self.problems()))


if __name__ == "__main__":
    unittest.main()
