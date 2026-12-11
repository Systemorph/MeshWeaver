#!/usr/bin/env python3
"""Executable transport contract: real archives and real directories, no GitHub service."""
import concurrent.futures
import contextlib
import importlib.util
import io
import json
import multiprocessing
import os
from pathlib import Path
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

SPEC = importlib.util.spec_from_file_location(
    "ci_run_artifacts", Path(__file__).with_name("ci-run-artifacts.py"))
ART = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(ART)
LEDGER_SPEC = importlib.util.spec_from_file_location(
    "ci_failure_ledger", Path(__file__).with_name("ci-failure-ledger.py"))
LEDGER = importlib.util.module_from_spec(LEDGER_SPEC)
# Registered BEFORE it executes: its dataclasses resolve postponed (`from __future__`) annotations
# through sys.modules, and an unregistered module raises AttributeError on Python 3.12/3.14.
sys.modules[LEDGER_SPEC.name] = LEDGER
LEDGER_SPEC.loader.exec_module(LEDGER)


def contend_for_attempt(folder, connection):
    """A separate publisher/pruner process must observe the parent's lock, then acquire it."""
    try:
        with ART.attempt_lock(Path(folder), 1, blocking=False):
            connection.send("unexpected-acquisition")
            return
    except BlockingIOError:
        connection.send("blocked")
    if connection.recv() != "parent-released":
        return
    with ART.attempt_lock(Path(folder), 1, blocking=False):
        connection.send("acquired")


class ArtifactTests(unittest.TestCase):
    def setUp(self):
        # The one mechanical re-read on an exact-name miss waits in production; not in a unit test.
        patcher = patch.object(ART, "MISS_RECHECK_SECONDS", 0)
        patcher.start()
        self.addCleanup(patcher.stop)
        # Outside a trusted event unless a case says otherwise: CI runs this suite on push too, and
        # `--seals auto` would hold every unsealed fixture read below to seals it never wrote.
        environment = patch.dict(os.environ)
        environment.start()
        self.addCleanup(environment.stop)
        for variable in ("GITHUB_EVENT_NAME", "CI_ARTIFACT_SEALS", "CI_ARTIFACT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"):
            os.environ.pop(variable, None)
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.share = self.root / "share"
        self.share.mkdir()
        self.source = self.root / "input"
        self.source.mkdir()
        self.store = f"file:{self.share}"
        self.art = self.client()

    def client(self, attempt=1, run="12", repo="Systemorph/Plugins"):
        return ART.Artifacts(self.store, repo, run, attempt)

    def file(self, relative, content="data", mode=0o644):
        path = self.source / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content)
        path.chmod(mode)
        return path

    def publish(self, name="build", content="data", client=None):
        path = self.file(name + ".txt", content)
        return (client or self.art).upload(name, {"payload.txt": path})

    def test_directory_and_glob_roots_exclusions_hidden_and_executable(self):
        self.file("build/bin/run", "#!/bin/sh", 0o755)
        self.file("build/bin/skip.txt")
        self.file("build/.secret")
        files = ART.collect(["build", "!build/**/skip.txt"], [], False, self.source)
        self.assertEqual(["bin/run"], list(files))
        self.art.upload("tool", files)
        out = self.root / "out"
        self.art.download(out, name="tool")
        self.assertEqual(0o755, (out / "bin/run").stat().st_mode & 0o777)
        files = ART.collect(["build/*/run"], [], False, self.source)
        self.assertEqual(["bin/run"], list(files))
        files = ART.collect(["build"], [], True, self.source)
        self.assertIn(".secret", files)

    def test_multiple_roots_and_exclusions_do_not_move_common_root(self):
        self.file("one/a.txt")
        self.file("two/b.txt")
        files = ART.collect(["one/a.txt\ntwo/b.txt\n!two/b.txt"], [], False, self.source)
        self.assertEqual(["one/a.txt"], list(files))
        self.assertEqual(["a.txt"], list(ART.collect(["one/a.txt"], [], False, self.source)))

    def test_partial_rerun_uses_previous_successful_producer_but_never_future_or_other_run(self):
        self.publish("old", "attempt 1")
        self.publish("new", "attempt 2", self.client(2))
        current = self.client(2)
        self.assertEqual(["new", "old"], [d["name"] for d in current.list()])
        self.assertEqual(["old"], [d["name"] for d in self.art.list()])
        self.assertEqual([], self.client(2, run="13").list())
        self.assertEqual([], self.client(2, repo="Systemorph/Other").list())
        self.publish("old", "new bytes", self.client(2))
        out = self.root / "out"
        current.download(out, name="old")
        self.assertEqual("new bytes", (out / "payload.txt").read_text())

    def test_same_attempt_is_immutable_unless_overwrite_is_explicit(self):
        original = self.publish()
        self.assertEqual(original, self.publish())
        with self.assertRaises(ART.Red):
            self.publish(content="different")
        self.art.upload("build", {"payload.txt": self.file("replacement", "different")}, overwrite=True)
        self.art.download(self.root / "out", name="build")
        self.assertEqual("different", (self.root / "out/payload.txt").read_text())

    def test_concurrent_names_do_not_share_a_mutable_index(self):
        path = self.file("payload")
        with concurrent.futures.ThreadPoolExecutor(max_workers=4) as executor:
            futures = [executor.submit(self.art.upload, f"artifact-{i}", {"payload": path}) for i in range(12)]
            for future in futures:
                future.result()
        self.assertEqual(12, len(self.art.list()))

    def test_inflight_stage_precedes_archiving_and_failed_upload_cleans_it(self):
        archive_files = ART.archive_files
        folder = self.art.root / self.art.name_prefix("building")
        def observe_stage(*args):
            self.assertEqual(1, len(list(folder.glob(".publish-*"))))
            return archive_files(*args)
        with patch.object(ART, "archive_files", side_effect=observe_stage):
            with self.assertRaises(FileNotFoundError):
                self.art.upload("building", {"missing": self.source / "missing"})
        self.assertEqual([], list(folder.glob(".publish-*")))
        self.assertEqual([], self.art.list())

    def test_retention_bound_matches_pruner_contract(self):
        path = self.file("payload")
        for retention in (0, -1, 91):
            with self.assertRaises(ART.Red):
                self.art.upload("invalid", {"payload": path}, retention=retention)
        self.assertEqual([], self.art.list())
        self.art.upload("long-lived", {"payload": path}, retention=90)
        self.assertEqual(90, self.art.list("long-lived")[0]["retentionDays"])

    def test_attempt_lock_contends_between_processes_and_keeps_its_inode(self):
        folder = self.art.root / self.art.name_prefix("lock")
        folder.mkdir(parents=True)
        context = multiprocessing.get_context("spawn")
        parent, child = context.Pipe()
        process = context.Process(target=contend_for_attempt, args=(str(folder), child))
        try:
            with ART.attempt_lock(folder, 1):
                lock = folder / ".locks/1.lock"
                inode = lock.stat().st_ino
                process.start()
                self.assertTrue(parent.poll(5), "child must report its nonblocking lock verdict")
                self.assertEqual("blocked", parent.recv())
            parent.send("parent-released")
            self.assertTrue(parent.poll(5), "child must acquire after parent releases")
            self.assertEqual("acquired", parent.recv())
            process.join(5)
            self.assertEqual(0, process.exitcode)
            self.assertEqual(inode, lock.stat().st_ino)
        finally:
            if process.is_alive():
                process.terminate()
                process.join(5)
            parent.close()
            child.close()

    def test_pattern_braces_directory_layout_and_merge(self):
        self.art.upload("module-AI", {"AI.dll": self.file("a")})
        self.art.upload("module-Maps", {"Maps.dll": self.file("b")})
        out = self.root / "out"
        self.art.download(out, pattern="module-{AI,Maps}")
        self.assertTrue((out / "module-AI/AI.dll").is_file())
        merged = self.root / "merged"
        self.art.download(merged, pattern="module-*", merge_multiple=True)
        self.assertEqual(["AI.dll", "Maps.dll"], sorted(p.name for p in merged.iterdir()))

    def test_corrupt_archive_is_red_before_any_output_written(self):
        self.publish("first")
        bad = self.publish("second")
        key, _ = ART.STORE.split_locator(bad["locator"], self.art.store.spec)
        (self.share / key).write_bytes(b"damaged")
        out = self.root / "out"
        with self.assertRaises(ART.Red):
            self.art.download(out)
        self.assertFalse(out.exists())

    def test_manifest_tampering_is_red(self):
        self.publish()
        manifest = self.share / self.art.name_prefix("build") / "1/manifest.json"
        doc = json.loads(manifest.read_text())
        doc["runId"] = "999"
        manifest.write_text(json.dumps(doc))
        with self.assertRaises(ART.Red):
            self.art.list("build")

    def test_archive_traversal_links_and_duplicate_paths_are_refused(self):
        for name, kind in (("../escape", tarfile.REGTYPE), ("/escape", tarfile.REGTYPE),
                           ("link", tarfile.SYMTYPE), ("hard", tarfile.LNKTYPE)):
            archive = self.root / "hostile.tar.gz"
            with tarfile.open(archive, "w:gz") as tar:
                member = tarfile.TarInfo(name)
                member.type = kind
                tar.addfile(member)
            doc = self.publish("hostile")
            digest = ART.STORE.sha256_file(archive)
            key = f"{self.art.name_prefix('hostile')}/objects/1/{digest}.tar.gz"
            doc["locator"] = self.art.store.put(key, archive)
            doc["archiveSha256"] = digest
            doc["archiveBytes"] = archive.stat().st_size
            with self.assertRaises(ART.Red):
                self.art.verified_archive(doc, self.root / "check.tar.gz")
        archive = self.root / "duplicates.tar.gz"
        with tarfile.open(archive, "w:gz") as tar:
            tar.addfile(tarfile.TarInfo("duplicate"))
            tar.addfile(tarfile.TarInfo("duplicate"))
        doc["archiveSha256"] = ART.STORE.sha256_file(archive)
        key = f"{self.art.name_prefix('hostile')}/objects/1/{doc['archiveSha256']}.tar.gz"
        doc["locator"] = self.art.store.put(key, archive)
        doc["archiveBytes"] = archive.stat().st_size
        with self.assertRaises(ART.Red):
            self.art.verified_archive(doc, self.root / "check.tar.gz")

    def test_upload_and_download_refuse_symlinks(self):
        target = self.file("real")
        (self.source / "link").symlink_to(target)
        with self.assertRaises(ART.Red):
            ART.collect(["link"], [], True, self.source)
        (self.source / "linked-directory").symlink_to(self.source, target_is_directory=True)
        with self.assertRaises(ART.Red):
            ART.collect(["linked-directory"], [], False, self.source)
        self.publish()
        out = self.root / "out"
        out.mkdir()
        (out / "payload.txt").symlink_to(target)
        with self.assertRaises(ART.Red):
            self.art.download(out, name="build")
        self.assertEqual("data", target.read_text())

    def test_invalid_namespace_and_unmounted_store_are_refused(self):
        for repo in ("../Plugins", "Systemorph/../Plugins", "/Systemorph/Plugins"):
            with self.assertRaises(ART.Red):
                self.client(repo=repo)
        for name in ("../escape", "a/b", "a\\b", "bad\nname"):
            with self.assertRaises(ART.Red):
                self.art.name_prefix(name)
        for store in ("gha", "", "azblob:account/container", f"file:{self.root}/not-mounted"):
            with self.assertRaises(ART.Red):
                ART.Artifacts(store, "Systemorph/Plugins", "12", 1)
        self.assertFalse((self.root / "not-mounted").exists())

    def test_store_failure_preserves_the_underlying_reason(self):
        with patch.object(ART.STORE.FileStore, "reachable", return_value="share write refused: disk full"):
            with self.assertRaisesRegex(ART.Red, "share write refused: disk full"):
                self.client()

    def test_store_identity_is_checked_before_probe_or_any_artifact_selection(self):
        other = self.root / "other-share"
        other.mkdir()
        expected = ART.STORE.make_store(f"file:{other}").store_id()
        for identity in (expected, "", "   "):
            with self.subTest(identity=identity), patch.object(
                    ART.STORE.FileStore, "reachable") as reachable:
                with self.assertRaises(ART.Red):
                    ART.Artifacts(self.store, "Systemorph/Plugins", "12", 1,
                                  expect_store_id=identity)
                reachable.assert_not_called()
        self.assertEqual([], list(self.share.iterdir()))

    def test_matching_identity_preserves_empty_collections_and_alias_paths(self):
        expected = self.art.store.store_id()
        alias = self.root / "alias"
        alias.symlink_to(self.share, target_is_directory=True)
        client = ART.Artifacts(f"file:{alias}", "Systemorph/Plugins", "12", 1,
                               expect_store_id=expected)
        self.assertEqual(0, client.download(self.root / "out", pattern="receipt-*"))
        self.assertEqual([], client.list())

    def test_cli_rejects_wrong_store_before_empty_upload_download_list_or_probe(self):
        other = self.root / "other-share"
        other.mkdir()
        expected = ART.STORE.make_store(f"file:{other}").store_id()
        context = ["--store", self.store, "--repository", "Systemorph/Plugins",
                   "--run-id", "12", "--expect-store-id", expected]
        selections = (("upload", ["--name", "absent", "--path", str(self.root / "absent"),
                                  "--if-no-files-found", "ignore"]),
                      ("download", ["--pattern", "receipt-*", "--path", str(self.root / "out")]),
                      ("download", ["--path", str(self.root / "out")]),
                      ("list", []), ("probe", ["--name", "absent"]))
        for verb, selection in selections:
            output, error = io.StringIO(), io.StringIO()
            with self.subTest(verb=verb, selection=selection), contextlib.redirect_stdout(output), \
                    contextlib.redirect_stderr(error):
                self.assertEqual(1, ART.main([verb, *context, *selection]))
            self.assertEqual("", output.getvalue())
            self.assertIn("NOT on the store this run resolved", error.getvalue())
        self.assertFalse((self.root / "out").exists())
        self.assertEqual([], list(self.share.iterdir()))

    def test_missing_and_no_file_policies_have_distinct_verdicts(self):
        with self.assertRaises(ART.Red):
            self.art.download(self.root / "out", name="absent")
        args = ["upload", "--store", self.store, "--repository", "Systemorph/Plugins",
                "--run-id", "12", "--name", "empty", "--path", str(self.source / "absent")]
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(1, ART.main(args + ["--if-no-files-found", "error"]))
            self.assertEqual(0, ART.main(args + ["--if-no-files-found", "warn"]))
            self.assertEqual(0, ART.main(args + ["--if-no-files-found", "ignore"]))
        self.assertEqual([], self.art.list())

    def test_empty_pattern_and_all_downloads_succeed_but_exact_name_is_required(self):
        out = self.root / "out"
        self.assertEqual(0, self.art.download(out))
        self.assertEqual(0, self.art.download(out, pattern="compile-receipt-*"))
        self.publish("unrelated")
        self.assertEqual(0, self.art.download(out, pattern="compile-receipt-*"))
        self.assertFalse(out.exists())
        args = ["download", "--store", self.store, "--repository", "Systemorph/Plugins",
                "--run-id", "12", "--path", str(out), "--pattern", "compile-receipt-*"]
        output = io.StringIO()
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(0, ART.main(args))
            self.assertEqual(1, ART.main(args[:-2] + ["--name", "compile-receipt-required"]))
        self.assertIn(f"download-path={out.resolve()}", output.getvalue())
        self.assertIn("file-count=0", output.getvalue())

    def test_empty_pattern_does_not_hide_manifest_corruption_or_unmounted_store(self):
        self.publish("unrelated")
        manifest = self.share / self.art.name_prefix("unrelated") / "1/manifest.json"
        manifest.write_text("not JSON")
        with self.assertRaises(ART.Red):
            self.art.download(self.root / "out", pattern="compile-receipt-*")
        args = ["download", "--store", f"file:{self.root}/unmounted",
                "--repository", "Systemorph/Plugins", "--run-id", "12",
                "--path", str(self.root / "out"), "--pattern", "compile-receipt-*"]
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(1, ART.main(args))
        self.assertFalse((self.root / "unmounted").exists())

    def test_expiry_is_visible_for_metadata_but_not_download(self):
        self.publish()
        manifest = self.share / self.art.name_prefix("build") / "1/manifest.json"
        doc = json.loads(manifest.read_text())
        doc["expiresAt"] = 1
        manifest.write_text(json.dumps(doc))
        self.assertEqual([], self.art.list())
        self.assertTrue(self.art.list(include_expired=True)[0]["expired"])
        with self.assertRaises(ART.Red):
            self.art.download(self.root / "out", name="build")

    def test_unbounded_cross_run_list_reads_latest_attempt(self):
        self.publish(client=self.client(3))
        args = ["list", "--store", self.store, "--repository", "Systemorph/Plugins", "--run-id", "12"]
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, ART.main(args))
        self.assertEqual(3, json.loads(output.getvalue())[0]["attempt"])

    def test_boolean_action_inputs_and_cli_outputs(self):
        path = self.file("payload")
        args = ["upload", "--store", self.store, "--repository", "Systemorph/Plugins",
                "--run-id", "12", "--attempt", "1", "--name", "cli", "--path", str(path),
                "--include-hidden-files", "false", "--overwrite", "false",
                "--compression-level", "0", "--retention-days", "0"]
        output = io.StringIO()
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(0, ART.main(args))
        self.assertIn("artifact-id=\n", output.getvalue())
        self.assertIn("artifact-digest=", output.getvalue())
        self.assertIn("artifact-url=\n", output.getvalue())
        self.assertIn("artifact-locator=file:", output.getvalue())
        self.assertIn(f"store-id={self.art.store.store_id()}\n", output.getvalue())
        self.assertEqual(7, self.art.list("cli")[0]["retentionDays"])
        args = ["download", "--store", self.store, "--repository", "Systemorph/Plugins",
                "--run-id", "12", "--name", "cli", "--path", str(self.root / "cli"),
                "--merge-multiple", "true"]
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(0, ART.main(args))
        self.assertIn(f"download-path={(self.root / 'cli').resolve()}", output.getvalue())

    # ── 🔏 Seals (Systemorph/Memex#1287): a trusted read takes only what the source run sealed ──
    def sealed_upload(self, name, content, seals_dir, attempt=1, run="12"):
        """Upload through the CLI exactly as the action does on a trusted event, seal file included."""
        path = self.file(f"{name}-{attempt}-{len(content)}.txt", content)
        output = io.StringIO()
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(0, ART.main(["upload", "--store", self.store, "--repository", "Systemorph/Plugins",
                                          "--run-id", run, "--attempt", str(attempt), "--name", name,
                                          "--path", str(path), "--seal-out", str(seals_dir)]))
        values = dict(line.split("=", 1) for line in output.getvalue().splitlines() if "=" in line and not line.startswith("store:"))
        return values

    def trusted_download(self, seals_dir, out, *selection, attempt="1"):
        err = io.StringIO()
        with patch.dict(os.environ, GITHUB_EVENT_NAME="push"), \
                contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(err):
            rc = ART.main(["download", "--store", self.store, "--repository", "Systemorph/Plugins",
                           "--run-id", "12", "--attempt", attempt, "--seals-dir", str(seals_dir),
                           "--path", str(out), *selection])
        return rc, err.getvalue()

    def test_a_trusted_upload_writes_a_seal_naming_name_attempt_and_its_own_digest(self):
        seals = self.root / "seals"
        values = self.sealed_upload("bundle", "trunk bytes", seals)
        digest = values["artifact-digest"]
        self.assertEqual(f"ci-seal-bundle@a1@{digest}", values["seal-name"])
        self.assertEqual(("bundle", 1, digest), ART.parse_seal_name(values["seal-name"]))
        doc = json.loads(Path(values["seal-path"]).read_text())
        self.assertEqual({"schema": ART.SEAL_SCHEMA, "repository": "Systemorph/Plugins", "runId": "12",
                          "attempt": 1, "name": "bundle", "archiveSha256": digest}, doc)

    def test_a_trusted_read_takes_what_was_sealed(self):
        seals = self.root / "seals"
        self.sealed_upload("bundle", "trunk bytes", seals)
        rc, err = self.trusted_download(seals, self.root / "out", "--name", "bundle")
        self.assertEqual(0, rc, err)
        self.assertEqual("trunk bytes", next((self.root / "out").glob("*.txt")).read_text())

    def test_a_planted_later_attempt_is_never_chosen_by_a_trusted_read(self):
        seals = self.root / "seals"
        self.sealed_upload("bundle", "trunk bytes", seals)
        # A pull-request job writes attempt 2 under the trunk run's name: a complete, self-consistent
        # manifest and archive on the share — but no seal, because it cannot add to run 12's artifacts.
        self.publish("bundle", "planted", self.client(2))
        rc, err = self.trusted_download(seals, self.root / "out", "--name", "bundle", attempt="2")
        self.assertEqual(0, rc, err)
        self.assertEqual("trunk bytes", next((self.root / "out").glob("*.txt")).read_text())
        # …while an unsealed reader (a pull request's own read) still sees the newest attempt.
        self.assertEqual(2, self.client(2).list("bundle")[0]["attempt"])

    def test_a_planted_extra_name_never_joins_a_trusted_pattern(self):
        seals = self.root / "seals"
        self.sealed_upload("module-bundle-A", "trunk A", seals)
        self.publish("module-bundle-Evil", "planted")
        rc, err = self.trusted_download(seals, self.root / "out", "--pattern", "module-bundle-*")
        self.assertEqual(0, rc, err)
        self.assertEqual(["module-bundle-A"], sorted(p.name for p in (self.root / "out").iterdir()))

    def test_bytes_replaced_under_a_sealed_attempt_are_red_not_a_fallback(self):
        seals = self.root / "seals"
        self.sealed_upload("bundle", "trunk bytes", seals)
        # Overwrite the sealed attempt's manifest with a self-consistent forgery (a planted archive).
        forged = self.client(1)
        with self.assertRaises(ART.Red):
            self.publish("bundle", "forged", forged)  # an honest writer cannot silently replace it…
        forged.upload("bundle", {"payload.txt": self.file("forged.txt", "forged")}, overwrite=True)  # …an attacker can
        rc, err = self.trusted_download(seals, self.root / "out", "--name", "bundle")
        self.assertEqual(1, rc)
        self.assertIn("Unsealed CI artifact", err)
        self.assertFalse((self.root / "out").exists())

    def test_an_unsealed_exact_name_is_refused_on_a_trusted_read(self):
        self.publish("bundle", "planted or pre-seal")
        rc, err = self.trusted_download(self.root / "no-seals", self.root / "out", "--name", "bundle")
        self.assertEqual(1, rc)
        self.assertIn("sealed no attempt", err)
        self.assertNotIn("NOT MEASURED", err)

    def test_seals_of_another_run_or_repository_vouch_for_nothing(self):
        seals = self.root / "seals"
        self.sealed_upload("bundle", "other run's", seals, run="13")
        self.publish("bundle", "planted")
        rc, _ = self.trusted_download(seals, self.root / "out", "--name", "bundle")
        self.assertEqual(1, rc)

    def test_the_event_decides_whether_a_read_is_sealed(self):
        self.assertTrue(ART.seals_required("auto", "push"))
        self.assertTrue(ART.seals_required("auto", "schedule"))
        self.assertTrue(ART.seals_required("auto", "merge_group"))
        self.assertFalse(ART.seals_required("auto", "pull_request"))
        self.assertFalse(ART.seals_required("auto", "pull_request_target"))  # may run PR code: never trusted
        self.assertFalse(ART.seals_required("auto", ""))
        self.assertTrue(ART.seals_required("required", "pull_request"))
        self.assertFalse(ART.seals_required("off", "push"))

    def test_a_trusted_read_without_seals_or_a_token_is_red_never_unchecked(self):
        self.publish("bundle")
        err = io.StringIO()
        with patch.dict(os.environ, GITHUB_EVENT_NAME="push"), contextlib.redirect_stderr(err):
            rc = ART.main(["download", "--store", self.store, "--repository", "Systemorph/Plugins",
                           "--run-id", "12", "--name", "bundle", "--path", str(self.root / "out")])
        self.assertEqual(1, rc)
        self.assertIn("no GitHub token", err.getvalue())

    def test_seal_globs_fetch_only_the_seals_a_read_needs(self):
        self.assertEqual("ci-seal-bundle@*", ART.seal_glob(name="bundle"))
        self.assertEqual("ci-seal-x \\(1\\)@*", ART.seal_glob(name="x (1)"))
        self.assertEqual("ci-seal-module-bundle-*@*", ART.seal_glob(pattern="module-bundle-*"))
        self.assertEqual("ci-seal-*", ART.seal_glob())
        self.assertIsNone(ART.parse_seal_name("ci-seal-bundle@a0@" + "a" * 64))
        self.assertIsNone(ART.parse_seal_name("ci-seal-../x@a1@" + "a" * 64))
        self.assertIsNone(ART.parse_seal_name("ci-seal-a@b@a2@" + "f" * 64))  # `@` is never in a name

    class FakeRest:
        """GitHub's REST answers for one run: its created_at and its artifact list, paged."""

        def __init__(self, created, names, run="12", event="push"):
            self.created, self.names, self.run, self.event = created, names, run, event

        def get(self, path, token):
            return {"id": int(self.run), "created_at": self.created, "event": self.event}

        def request(self, url, token):
            items = [{"name": n, "expired": False, "workflow_run": {"id": int(self.run)}} for n in self.names]
            body = json.dumps({"total_count": len(items), "artifacts": items}).encode()

            class Response(io.BytesIO):
                headers = {}

                def __enter__(self):
                    return self

                def __exit__(self, *exc):
                    return False
            return Response(body)

        @staticmethod
        def next_link(header):
            return None

    def args_for(self, run="12"):
        return ART.parser().parse_args(["download", "--store", self.store, "--repository", "Systemorph/Plugins",
                                        "--run-id", run, "--seals", "required"])

    def test_a_cross_run_read_takes_seals_from_the_source_runs_artifact_list(self):
        seals = self.root / "seals"
        digest = self.sealed_upload("bundle", "trunk bytes", seals)["artifact-digest"]
        self.publish("bundle", "planted", self.client(2))
        rest = self.FakeRest("2027-01-01T00:00:00Z", [f"ci-seal-bundle@a1@{digest}", "module-bundle-x"])
        with patch.dict(os.environ, GH_TOKEN="t"):
            resolved = ART.resolve_seals(self.args_for(), rest=rest)
        reader = ART.Artifacts(self.store, "Systemorph/Plugins", "12", 2**31, seals=resolved)
        self.assertEqual([1], [d["attempt"] for d in reader.list("bundle")])

    def test_a_run_created_before_sealing_is_read_unsealed_once_and_said(self):
        self.publish("bundle")
        out, err = io.StringIO(), io.StringIO()
        with patch.dict(os.environ, GH_TOKEN="t"), contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            self.assertIsNone(ART.resolve_seals(self.args_for(), rest=self.FakeRest("2026-12-01T00:00:00Z", [])))
        self.assertIn("Unsealed source run", err.getvalue())
        # Said on STDERR: stdout carries `list`'s JSON answer, which a caller parses whole — a warning
        # there made every main run's publication-base listing "invalid" (2026-12-11).
        self.assertEqual("", out.getvalue())
        # A PULL REQUEST's run never seals, so a trusted read of one gets no allowance, however old.
        with patch.dict(os.environ, GH_TOKEN="t"):
            pr = ART.resolve_seals(self.args_for(), rest=self.FakeRest("2026-12-01T00:00:00Z", [], event="pull_request"))
        self.assertEqual({}, pr.entries)
        # A run created AFTER sealing existed that sealed nothing is not given that allowance.
        with patch.dict(os.environ, GH_TOKEN="t"):
            late = ART.resolve_seals(self.args_for(), rest=self.FakeRest("2027-01-01T00:00:00Z", []))
        self.assertEqual({}, late.entries)
        with self.assertRaises(ART.Unsealed):
            ART.Artifacts(self.store, "Systemorph/Plugins", "12", 1, seals=late).download(self.root / "o", name="bundle")

    # ── An exact-name miss is INFRA (NOT MEASURED), says what the store holds, and re-reads ONCE ──
    def miss(self, name="build", client=None):
        with self.assertRaises(ART.StoreMiss) as caught:
            (client or self.art).download(self.root / "out", name=name)
        return str(caught.exception)

    def test_a_miss_is_a_store_miss_naming_the_ledger(self):
        message = self.miss("absent")
        self.assertIsInstance(ART.StoreMiss("x"), ART.Red)   # still red to every existing caller
        self.assertIn("holds NOTHING under this name", message)
        self.assertIn("INFRA, not a code finding", message)
        self.assertIn(ART.MISS_LEDGER, message)
        self.assertNotIn("/issues/", message)                 # no hand-maintained tracker any more
        # The ledger the message names is the one ci-failure-ledger.py files on.
        self.assertEqual(LEDGER.MISS_LABEL, ART.MISS_LEDGER_LABEL)

    def test_a_miss_names_a_later_attempt_as_the_wrong_attempt(self):
        self.publish(client=self.client(attempt=2))
        self.assertIn("LATER attempt(s) [2]", self.miss(client=self.client(attempt=1)))

    def test_a_miss_names_an_expired_publication(self):
        self.publish()
        manifest = self.share / self.art.name_prefix("build") / "1/manifest.json"
        doc = json.loads(manifest.read_text())
        doc["expiresAt"] = 1
        manifest.write_text(json.dumps(doc))
        self.assertIn("EXPIRED", self.miss())

    def test_a_miss_names_an_upload_still_in_flight(self):
        folder = self.share / self.art.name_prefix("build")
        (folder / ".publish-abc").mkdir(parents=True)
        self.assertIn("IN FLIGHT", self.miss())

    def test_the_one_re_read_finds_a_publication_the_first_read_missed(self):
        published = []

        def publish_between_reads(_seconds):
            published.append(self.publish())

        with patch.object(ART.time, "sleep", side_effect=publish_between_reads) as sleep:
            self.assertEqual(1, self.art.download(self.root / "out", name="build"))
        self.assertEqual(1, sleep.call_count)          # exactly one re-read, never a loop
        self.assertEqual("data", (self.root / "out/payload.txt").read_text())

    def test_the_re_read_happens_once_and_then_the_miss_is_final(self):
        with patch.object(ART.time, "sleep") as sleep:
            self.miss("absent")
        self.assertEqual(1, sleep.call_count)

    def test_a_pattern_download_never_waits_and_an_empty_collection_stays_valid(self):
        with patch.object(ART.time, "sleep") as sleep:
            self.assertEqual(0, self.art.download(self.root / "out", pattern="none-*"))
        sleep.assert_not_called()

    def test_cli_prints_the_miss_as_NOT_MEASURED_infra_and_stays_red(self):
        err = io.StringIO()
        args = ["download", "--store", self.store, "--repository", "Systemorph/Plugins",
                "--run-id", "12", "--path", str(self.root / "out"), "--name", "absent"]
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(err):
            self.assertEqual(1, ART.main(args))
        self.assertIn(f"::error title={ART.MISS_TITLE}::", err.getvalue())
        self.assertIn("(infra)", err.getvalue())
        # The runner renders `::error title=T::msg` as `##[error]msg` in the job log; the miss ledger
        # (ci-failure-ledger.py --artifact-misses) recognises a miss by exactly that rendered line.
        rendered = "2026-11-01T10:00:00.0000000Z ##[error]" + err.getvalue().split("::", 2)[2]
        self.assertTrue(LEDGER.printed_a_store_miss(rendered), rendered[:200])
        self.assertFalse(LEDGER.printed_a_store_miss(err.getvalue()))  # the raw workflow command is not the log line


if __name__ == "__main__":
    unittest.main(verbosity=2, buffer=True)
