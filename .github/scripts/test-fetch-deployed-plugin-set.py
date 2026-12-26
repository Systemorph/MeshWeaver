#!/usr/bin/env python3
"""Self-test for fetch-deployed-plugin-set.sh and github-api-get.py against a FAKE GitHub API.

Negative controls for the 2026-10-27 shape: a rate-limited lookup must end RED as NO VERDICT
(exit 3) and never as "the deployed plugin set is not available"; only a genuine 404 skips a
candidate; a 200 path still chooses and downloads the newest promoted complete set. The fake API is
a local HTTP server (GITHUB_API_URL) — the artifact downloads included: each `…/artifacts/<id>/zip`
answers a 302 to the server's own `/blob/<id>`, as GitHub's does to signed storage. A `gh` on PATH
fails loudly if anything still calls it (#7448: `gh run download` left a rate limit unclassified).
Nothing reaches GitHub.
"""

import http.server
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import time
import unittest
import zipfile

HERE = Path(__file__).resolve().parent
SCRIPT = HERE / "fetch-deployed-plugin-set.sh"
HELPER = HERE / "github-api-get.py"
REPO = "Systemorph/MeshWeaver"
MODULES = ["MeshWeaver.AI", "MeshWeaver.Markdown.Collaboration", "MeshWeaver.Maps",
           "MeshWeaver.Payments.Stripe"]
# The sealed `plugins` publication carries far more than the four legacy modules (#7409) — the
# full set the ladder must link, as `published-module-set` hands it on (bundle file names).
PUBLICATION = ["AI.module.nupkg", "Essentials.module.nupkg", "Maps.module.nupkg", "Stripe.module.nupkg",
               "Mail.MicrosoftGraph.module.nupkg", "Teams.module.nupkg", "Mcp.module.nupkg"]
FULL_SET = "published-module-set"
# The default line's re-handed-on copy of a line's promoted set (main-cd.yml `ladder-input`).
def refresh_set(line):
    return f"ladder-input-{line}"
RATE_LIMITED = (403, {"x-ratelimit-remaining": "0",
                      "x-ratelimit-reset": str(int(time.time()) + 3600)},
                {"message": "API rate limit exceeded for installation ID 1."})


def ok(body):
    return 200, {}, body


def not_found():
    return 404, {}, {"message": "Not Found"}


def run_json(run_id, path=".github/workflows/main-cd.yml"):
    return ok({"id": run_id, "path": path, "status": "completed", "head_sha": f"{run_id:040d}"})


def artifact_id(run_id, name):
    """A stable id per (run, artifact name) — what the download route is keyed on."""
    names = [f"module-bundle-{m}" for m in MODULES] + [FULL_SET]
    return run_id * 100 + names.index(name)


def complete_artifacts(run_id, full=True):
    names = [f"module-bundle-{m}" for m in MODULES] + ([FULL_SET] if full else [])
    return ok({"artifacts": [{"id": artifact_id(run_id, n), "name": n, "expired": False} for n in names]})


def zip_of(files):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        for name, data in files.items():
            z.writestr(name, data)
    return buf.getvalue()


def download_routes(run_id, publication, delivered):
    """`…/artifacts/<id>/zip` → 302 → `/blob/<id>` carrying the artifact's files, per artifact."""
    routes = {}
    contents = {FULL_SET: {f"{FULL_SET}.index": "\n".join(publication) + "\n",
                           **{b: "" for b in delivered}}}
    for m in MODULES:
        contents[f"module-bundle-{m}"] = {f"{m}.1.0.0.module.nupkg": ""}
    for name, files in contents.items():
        aid = artifact_id(run_id, name)
        routes[f"/repos/{REPO}/actions/artifacts/{aid}/zip"] = (302, {"Location": f"/blob/{aid}"}, None)
        routes[f"/blob/{aid}"] = (200, {}, zip_of(files))
    return routes


def promoted():
    return ok({"jobs": [{"name": "Promote: the set", "conclusion": "success"}]})


def created(rid):
    """A creation time that orders like the run id (a later run uploaded later)."""
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(1_700_000_000 + rid * 60))


def listing(*run_ids, branches=None):
    """`branches` maps a run id to the branch (core delivery line) it ran on; `main` otherwise."""
    branches = branches or {}
    return ok({"artifacts": [
        {"expired": False, "created_at": created(rid),
         "workflow_run": {"id": rid, "head_branch": branches.get(rid, "main")}}
        for rid in run_ids]})


def routes_for(*run_ids, overrides=None, full=True, publication=None, delivered=None):
    """Runs that hold the full `published-module-set` (full=True, every run after #7409) or only the
    four legacy per-module artifacts (full=False, a run from before it)."""
    routes = {
        f"/repos/{REPO}/actions/artifacts": listing(*run_ids),
        f"/repos/{REPO}/actions/artifacts?name={FULL_SET}": listing(*(run_ids if full else ())),
        # No re-handed-on copy unless a test adds one (refresh_routes).
        f"/repos/{REPO}/actions/artifacts?name={refresh_set('main')}": listing(),
        f"/repos/{REPO}/actions/artifacts?name={refresh_set('main3')}": listing(),
    }
    publication = PUBLICATION if publication is None else publication
    delivered = publication if delivered is None else delivered
    for rid in run_ids:
        routes[f"/repos/{REPO}/actions/runs/{rid}"] = run_json(rid)
        routes[f"/repos/{REPO}/actions/runs/{rid}/artifacts"] = complete_artifacts(rid, full)
        routes[f"/repos/{REPO}/actions/runs/{rid}/jobs"] = promoted()
        routes.update(download_routes(rid, publication, delivered))
    routes.update(overrides or {})
    return routes


class FakeGitHub:
    def __init__(self, routes):
        self.routes = routes
        self.hits = []
        self.auth = {}      # path -> the Authorization header it was asked with ("" when none)
        fake = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):  # noqa: N802 - http.server API
                path, _, query = self.path.partition("?")
                fake.hits.append(path)
                fake.auth[path] = self.headers.get("Authorization") or ""
                # A route may name the `name=` filter of an artifact listing; otherwise path only.
                name = next((q[5:] for q in query.split("&") if q.startswith("name=")), None)
                page = next((q[5:] for q in query.split("&") if q.startswith("page=")), "1")
                status, headers, body = fake.routes.get(f"{path}?name={name}&page={page}", None) or \
                    fake.routes.get(f"{path}?name={name}", None) or \
                    fake.routes.get(path, not_found())
                is_bytes = isinstance(body, bytes)
                payload = body if is_bytes else (b"" if body is None else json.dumps(body).encode("utf-8"))
                self.send_response(status)
                for key, value in headers.items():
                    self.send_header(key, value)
                self.send_header("Content-Type", "application/zip" if is_bytes else "application/json")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)

            def log_message(self, *args):
                pass

        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def close(self):
        self.server.shutdown()
        self.server.server_close()


def run_fetch(routes, budget_seconds=20, with_fake=None, extra_env=None):
    """`routes` carry the downloads too (routes_for's `publication` is the index the full set
    carries, `delivered` the bundles its download really yields; they differ only to prove the
    ladder refuses a missing module). `with_fake` receives the fake server after the run."""
    fake = FakeGitHub(routes)
    try:
        with tempfile.TemporaryDirectory() as tmp:
            bin_dir = Path(tmp) / "bin"
            bin_dir.mkdir()
            gh = bin_dir / "gh"
            # Every read goes through github-api-get.py now; a `gh` call is a regression (#7448).
            gh.write_text("#!/usr/bin/env bash\necho \"unexpected gh $*\" >&2\nexit 9\n")
            gh.chmod(0o755)
            env = {
                "PATH": f"{bin_dir}{os.pathsep}{os.environ['PATH']}",
                "HOME": tmp,
                "GITHUB_API_URL": fake.url,
                "GH_TOKEN": "fake-token",
                "GITHUB_API_DEADLINE": str(int(time.time()) + budget_seconds),
                "NO_PROXY": "*",
                "TMPDIR": tmp,
                **(extra_env or {}),
            }
            proc = subprocess.run(["bash", str(SCRIPT), str(Path(tmp) / "out"), REPO], env=env,
                                  capture_output=True, text=True, timeout=120)
            bundles = sorted(p.name for p in (Path(tmp) / "out").rglob("*.module.nupkg"))
            if with_fake:
                with_fake(fake)
            return proc, bundles, list(fake.hits)
    finally:
        fake.close()


class FetchDeployedPluginSetTest(unittest.TestCase):
    def test_200_chooses_the_newest_promoted_complete_set(self):
        proc, bundles, _ = run_fetch(routes_for(101, 102))
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 102", proc.stdout)
        # The WHOLE publication, not the four legacy modules (#7409).
        self.assertEqual(bundles, sorted(PUBLICATION))
        self.assertIn(f"ladder coverage: {len(PUBLICATION)} of {len(PUBLICATION)}", proc.stdout)

    def test_a_module_in_the_publication_but_not_on_the_ladder_is_red(self):
        # #7409: the ladder linked four modules and reported green over every other one. A module
        # the publication's index lists and no bundle provides must now turn the ladder RED.
        proc, bundles, _ = run_fetch(routes_for(101, delivered=PUBLICATION[:-1]))
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn(f"'{PUBLICATION[-1]}' is in the sealed publication but NOT on the ladder",
                      proc.stdout + proc.stderr)
        self.assertNotIn("deployed plugin set: main-cd run", proc.stdout)

    def test_a_bundle_the_publication_never_sealed_is_red(self):
        proc, _, _ = run_fetch(routes_for(101, delivered=PUBLICATION + ["Stray.module.nupkg"]))
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn("'Stray.module.nupkg' is on the ladder but NOT in the sealed publication",
                      proc.stdout + proc.stderr)

    def test_an_empty_publication_index_is_red_never_a_pass_over_nothing(self):
        proc, _, _ = run_fetch(routes_for(101, publication=[], delivered=[]))
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn("lists no module", proc.stdout + proc.stderr)

    def test_before_any_full_set_exists_the_legacy_four_are_linked_and_the_gap_is_said(self):
        proc, bundles, _ = run_fetch(routes_for(101, full=False))
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertEqual(len(bundles), 4)
        self.assertIn("LADDER COVERAGE NOT MEASURED", proc.stdout + proc.stderr)

    def test_once_a_full_set_exists_a_legacy_only_run_is_never_chosen(self):
        # 102 is newer and holds only the legacy four; 101 holds the full set. The full set wins.
        routes = routes_for(101, 102)
        routes[f"/repos/{REPO}/actions/artifacts?name={FULL_SET}"] = listing(101)
        routes[f"/repos/{REPO}/actions/runs/102/artifacts"] = complete_artifacts(102, full=False)
        proc, bundles, _ = run_fetch(routes)
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101", proc.stdout)
        self.assertEqual(bundles, sorted(PUBLICATION))
        self.assertNotIn("LADDER COVERAGE NOT MEASURED", proc.stdout + proc.stderr)

    def _two_lines(self):
        # 101 ran on `main3` (the v3 line), 102 — newer — on `main` (the v4 line); both promoted.
        routes = routes_for(101, 102)
        branches = {101: "main3", 102: "main"}
        routes[f"/repos/{REPO}/actions/artifacts"] = listing(101, 102, branches=branches)
        routes[f"/repos/{REPO}/actions/artifacts?name={FULL_SET}"] = listing(101, 102, branches=branches)
        return routes

    def test_a_main3_pull_request_links_the_main3_set_never_the_newer_main_one(self):
        # The defect: `head_branch == "main"` linked the v4 set against every main3 pull request.
        proc, bundles, _ = run_fetch(self._two_lines(), extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101 on line main3", proc.stdout)
        self.assertEqual(bundles, sorted(PUBLICATION))

    def test_a_main_pull_request_links_the_main_set(self):
        # Negative control for the test above: the same listing, the other line.
        proc, _, _ = run_fetch(self._two_lines(), extra_env={"GITHUB_BASE_REF": "main"})
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 102 on line main", proc.stdout)
        self.assertNotIn("not a declared core delivery line", proc.stdout + proc.stderr)

    def test_a_push_to_main3_links_the_main3_set(self):
        proc, _, _ = run_fetch(self._two_lines(), extra_env={"GITHUB_REF_NAME": "main3"})
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101 on line main3", proc.stdout)

    def test_an_undeclared_base_reads_the_default_line_and_says_so(self):
        # A stacked pull request's base is a feature branch, not a line.
        proc, _, _ = run_fetch(self._two_lines(), extra_env={"GITHUB_BASE_REF": "feat/stacked"})
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 102 on line main", proc.stdout)
        self.assertIn("'feat/stacked' is not a declared core delivery line", proc.stdout + proc.stderr)

    def test_mw_core_line_wins_over_the_pull_request_base(self):
        proc, _, _ = run_fetch(self._two_lines(),
                               extra_env={"MW_CORE_LINE": "main3", "GITHUB_BASE_REF": "main"})
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101 on line main3", proc.stdout)

    def test_no_line_requested_reads_the_default_line_and_says_so(self):
        proc, _, _ = run_fetch(self._two_lines())
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 102 on line main", proc.stdout)
        self.assertIn("no delivery line requested", proc.stdout + proc.stderr)

    def test_a_malformed_delivery_lines_file_is_red_never_a_default(self):
        # The script reads ../delivery-lines.json beside itself, so run a COPY of the scripts
        # directory next to a broken file.
        with tempfile.TemporaryDirectory() as tmp:
            scripts = Path(tmp) / "scripts"
            scripts.mkdir()
            for name in ("fetch-deployed-plugin-set.sh", "github-api-get.py", "check-ladder-coverage.py"):
                (scripts / name).write_bytes((HERE / name).read_bytes())
            (Path(tmp) / "delivery-lines.json").write_text('{"defaultBranch": "main", "lines": null}')
            proc = subprocess.run(["bash", str(scripts / "fetch-deployed-plugin-set.sh"),
                                   str(Path(tmp) / "out"), REPO],
                                  env={"PATH": os.environ["PATH"], "GITHUB_BASE_REF": "main3"},
                                  capture_output=True, text=True, timeout=60)
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn("has no well-formed 'lines' array", proc.stderr)
        self.assertNotIn("is not a declared core delivery line", proc.stdout + proc.stderr)

    def test_404_on_a_candidate_skips_it_and_the_next_one_is_chosen(self):
        proc, bundles, _ = run_fetch(routes_for(101, 102, overrides={
            f"/repos/{REPO}/actions/runs/102": not_found()}))
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101", proc.stdout)

    def test_rate_limited_candidate_is_no_verdict_never_a_skip(self):
        # The pre-fix `|| continue` would have skipped 102 and chosen 101 — or, with every
        # candidate limited, reported "not available". Both are verdicts over evidence never read.
        for target in ("", "/artifacts", "/jobs"):
            with self.subTest(lookup=target or "run"):
                proc, bundles, _ = run_fetch(routes_for(101, 102, overrides={
                    f"/repos/{REPO}/actions/runs/102{target}": RATE_LIMITED}))
                self.assertEqual(proc.returncode, 3, proc.stderr + proc.stdout)
                self.assertIn("NO VERDICT — GitHub API rate-limited until", proc.stderr)
                self.assertNotIn("deployed plugin set is not available", proc.stderr + proc.stdout)
                self.assertEqual(bundles, [])

    def test_rate_limited_listing_is_no_verdict(self):
        proc, _, hits = run_fetch(routes_for(101, overrides={
            f"/repos/{REPO}/actions/artifacts?name={FULL_SET}": RATE_LIMITED}))
        self.assertEqual(proc.returncode, 3, proc.stderr + proc.stdout)
        self.assertIn("NO VERDICT", proc.stderr)
        # A reset an hour away is beyond the budget: it is reported at once, not slept on.
        self.assertEqual(hits, [f"/repos/{REPO}/actions/artifacts"])

    def test_5xx_past_the_budget_is_no_verdict(self):
        proc, _, _ = run_fetch(routes_for(101, overrides={
            f"/repos/{REPO}/actions/runs/101/jobs": (502, {}, {"message": "Bad Gateway"})}),
            budget_seconds=1)
        self.assertEqual(proc.returncode, 3, proc.stderr + proc.stdout)
        self.assertIn("NO VERDICT — GitHub API unavailable (HTTP 502", proc.stderr)

    def test_a_deliberate_refusal_is_red_but_not_no_verdict(self):
        proc, _, _ = run_fetch(routes_for(101, overrides={
            f"/repos/{REPO}/actions/runs/101": (401, {}, {"message": "Bad credentials"})}))
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn("HTTP 401", proc.stderr)

    def test_rate_limited_download_is_no_verdict_naming_the_reset(self):
        # #7448: `gh run download` answered a rate limit with a bare non-zero exit and the script
        # printed "could not be downloaded — if gh printed a rate limit above, this is NO VERDICT",
        # leaving the classification to the reader. Now the download says NO VERDICT, and until when.
        aid = artifact_id(102, FULL_SET)
        proc, bundles, _ = run_fetch(routes_for(101, 102, overrides={
            f"/repos/{REPO}/actions/artifacts/{aid}/zip": RATE_LIMITED}))
        self.assertEqual(proc.returncode, 3, proc.stderr + proc.stdout)
        self.assertIn("NO VERDICT — GitHub API rate-limited until", proc.stderr)
        self.assertIn("HTTP 403 rate limit", proc.stderr)
        self.assertIn(f"downloading {FULL_SET} (artifact {aid}) of run 102", proc.stderr)
        self.assertNotIn("could not be downloaded", proc.stderr + proc.stdout)
        self.assertEqual(bundles, [])

    def test_rate_limited_legacy_download_is_no_verdict(self):
        aid = artifact_id(101, f"module-bundle-{MODULES[2]}")
        proc, _, _ = run_fetch(routes_for(101, full=False, overrides={
            f"/repos/{REPO}/actions/artifacts/{aid}/zip": (429, {"retry-after": "3600"},
                                                          {"message": "secondary rate limit"})}))
        self.assertEqual(proc.returncode, 3, proc.stderr + proc.stdout)
        self.assertIn("NO VERDICT", proc.stderr)
        self.assertIn("HTTP 429", proc.stderr)

    def test_5xx_on_the_download_past_the_budget_is_no_verdict(self):
        aid = artifact_id(101, FULL_SET)
        proc, _, _ = run_fetch(routes_for(101, overrides={
            f"/blob/{aid}": (503, {}, {"message": "Service Unavailable"})}), budget_seconds=1)
        self.assertEqual(proc.returncode, 3, proc.stderr + proc.stdout)
        self.assertIn("NO VERDICT — GitHub API unavailable (HTTP 503", proc.stderr)

    def test_an_artifact_gone_at_download_is_red_but_not_no_verdict(self):
        # Negative control: a 404 is a real answer (it expired between the listing and the download).
        aid = artifact_id(101, FULL_SET)
        proc, _, _ = run_fetch(routes_for(101, overrides={
            f"/repos/{REPO}/actions/artifacts/{aid}/zip": not_found()}))
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn("answered 404 for its download", proc.stderr)
        self.assertNotIn("NO VERDICT", proc.stderr)

    def test_the_token_never_follows_the_redirect_to_storage(self):
        seen = {}
        aid = artifact_id(101, FULL_SET)
        proc, _, _ = run_fetch(routes_for(101), with_fake=lambda f: seen.update(f.auth))
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertEqual(seen.get(f"/repos/{REPO}/actions/artifacts/{aid}/zip"), "Bearer fake-token")
        self.assertEqual(seen.get(f"/blob/{aid}"), "")

    # ── 2026-12-11: a line that published less than weekly lost its input (7-day artifacts) ──
    def _refresh(self, routes, rid, line="main3", job_line=None, job_conclusion="success",
                 json_line=None, run_branch="main"):
        """Run `rid` (on `run_branch`, the default line) re-handed on `line`'s promoted set."""
        name = refresh_set(line)
        aid = rid * 100 + 50
        routes[f"/repos/{REPO}/actions/artifacts?name={name}"] = listing(rid, branches={rid: run_branch})
        routes[f"/repos/{REPO}/actions/runs/{rid}"] = run_json(rid)
        routes[f"/repos/{REPO}/actions/runs/{rid}/artifacts"] = ok({"artifacts": [
            {"id": aid, "name": name, "expired": False}]})
        routes[f"/repos/{REPO}/actions/runs/{rid}/jobs"] = ok({"jobs": [
            {"name": "Promote: tag the full set (all-or-nothing)", "conclusion": "skipped"},
            {"name": f"Ladder input: re-hand on {job_line or line}'s promoted module set",
             "conclusion": job_conclusion}]})
        files = {f"{FULL_SET}.index": "\n".join(PUBLICATION) + "\n", **{b: "" for b in PUBLICATION},
                 "ladder-input.json": json.dumps({"line": json_line or line, "label": line,
                                                  "tester": "meshweaver.azurecr.io/mw-plugin-test@sha256:ab",
                                                  "identity": "3.1-x", "handedOnBy": str(rid)})}
        routes[f"/repos/{REPO}/actions/artifacts/{aid}/zip"] = (302, {"Location": f"/blob/{aid}"}, None)
        routes[f"/blob/{aid}"] = (200, {}, zip_of(files))
        return routes

    def _main3_expired(self):
        # The measured state: `main` (v4) publishes daily, `main3` has no unexpired own set at all.
        routes = routes_for(102)
        routes[f"/repos/{REPO}/actions/artifacts?name={FULL_SET}"] = listing(102, branches={102: "main"})
        return routes

    def test_the_defect_a_quiet_line_with_no_own_set_and_no_copy_is_red(self):
        # Reproduces #8841's red: nothing on main3 within 7 days. Still RED — never a skip — and the
        # message names the lane that re-hands it on.
        proc, _, _ = run_fetch(self._main3_expired(), extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn("ladder-input-main3", proc.stdout + proc.stderr)

    def test_a_quiet_line_links_the_copy_the_default_line_re_handed_on(self):
        proc, bundles, _ = run_fetch(self._refresh(self._main3_expired(), 300),
                                     extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 300 on line main3", proc.stdout)
        self.assertIn("refresh set", proc.stdout)
        self.assertIn("mw-plugin-test@sha256:ab", proc.stdout)
        self.assertEqual(bundles, sorted(PUBLICATION))

    def test_a_newer_own_promoted_set_wins_over_an_older_copy(self):
        routes = self._refresh(self._main3_expired(), 90)
        routes[f"/repos/{REPO}/actions/artifacts?name={FULL_SET}"] = listing(101, 102, branches={101: "main3", 102: "main"})
        routes.update({k: v for k, v in routes_for(101).items() if "/runs/101" in k or "/blob/" in k or "/artifacts/101" in k})
        proc, _, _ = run_fetch(routes, extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101 on line main3", proc.stdout)
        self.assertIn("full set", proc.stdout)

    def test_the_own_promoted_set_wins_even_over_a_newer_copy(self):
        # A tick can read the label just BEFORE a promotion and upload just after it: its copy is
        # newer than the promotion's own set but names the previous set. The own set must win.
        routes = self._refresh(self._main3_expired(), 300)
        routes[f"/repos/{REPO}/actions/artifacts?name={FULL_SET}"] = listing(101, 102, branches={101: "main3", 102: "main"})
        routes.update({k: v for k, v in routes_for(101).items() if "/runs/101" in k or "/blob/" in k or "/artifacts/101" in k})
        proc, _, _ = run_fetch(routes, extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101 on line main3", proc.stdout)
        self.assertIn("full set", proc.stdout)

    def test_a_copy_from_a_run_off_the_default_line_is_never_linked(self):
        proc, _, _ = run_fetch(self._refresh(self._main3_expired(), 300, run_branch="main3"),
                               extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)

    def test_a_copy_whose_job_failed_is_never_linked(self):
        proc, _, _ = run_fetch(self._refresh(self._main3_expired(), 300, job_conclusion="failure"),
                               extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)

    def test_another_lines_refresh_job_does_not_vouch_for_this_copy(self):
        proc, _, _ = run_fetch(self._refresh(self._main3_expired(), 300, job_line="main"),
                               extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)

    def test_a_copy_that_names_another_line_is_red(self):
        proc, _, _ = run_fetch(self._refresh(self._main3_expired(), 300, json_line="main"),
                               extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn("naming line 'main', not 'main3'", proc.stderr)

    def test_no_promoted_set_is_still_red_as_before(self):
        proc, _, _ = run_fetch(routes_for(101, overrides={
            f"/repos/{REPO}/actions/runs/101/jobs": ok({"jobs": [
                {"name": "Promote: the set", "conclusion": "failure"}]})}))
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn("the deployed plugin set is not available", proc.stdout + proc.stderr)

    # ── #10227: "not available" must say, per run it looked at, what ruled that run out ──
    def _rejected(self, routes, **kw):
        proc, _, _ = run_fetch(routes, **kw)
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        self.assertIn("the deployed plugin set is not available", proc.stdout + proc.stderr)
        return proc.stdout + proc.stderr

    def test_not_available_names_the_reason_for_every_rejected_run(self):
        run = f"/repos/{REPO}/actions/runs"
        out = self._rejected(routes_for(101, 102, 103, 104, 105, 106, 107, overrides={
            f"{run}/101/jobs": ok({"jobs": [{"name": "Promote: the set", "conclusion": "failure"}]}),
            f"{run}/102/jobs": ok({"total_count": 140, "jobs": [{"name": "Build", "conclusion": "success"}]}),
            f"{run}/103": run_json(103, path=".github/workflows/other.yml"),
            f"{run}/104/artifacts": ok({"artifacts": []}),
            f"{run}/105": not_found(),
            f"{run}/106/artifacts": not_found(),
            f"{run}/107/jobs": not_found()}))
        for line in ("run 101 rejected: its 'Promote:' job concluded 'failure', not 'success'",
                     "run 102 rejected: no 'Promote:' job with a conclusion among the 1 of 140 job(s) listed",
                     "run 103 rejected: it is '.github/workflows/other.yml completed', not a completed main-cd run",
                     f"run 104 rejected: no unexpired {FULL_SET} among the 0 of 0 artifact(s) listed",
                     "run 105 rejected: GitHub answered 404 for the run",
                     "run 106 rejected: GitHub answered 404 for its artifact listing",
                     "run 107 rejected: GitHub answered 404 for its job listing"):
            self.assertIn(line, out)

    def test_a_rejected_legacy_run_names_the_missing_bundles(self):
        routes = routes_for(101, full=False)
        routes[f"/repos/{REPO}/actions/runs/101/artifacts"] = ok({"artifacts": [
            {"id": 1, "name": f"module-bundle-{MODULES[0]}", "expired": False}]})
        out = self._rejected(routes)
        self.assertIn("run 101 rejected: no unexpired " + " ".join(f"module-bundle-{m}" for m in MODULES[1:]), out)

    def test_an_empty_listing_says_what_each_listing_held(self):
        out = self._rejected(self._main3_expired(), extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertIn(f"{FULL_SET}: 1 of 1 artifact(s) read, 0 unexpired from line 'main3'", out)
        self.assertIn("ladder-input-main3: 0 of 0 artifact(s) read, 0 unexpired from line 'main'", out)

    def test_a_chosen_run_still_says_why_a_newer_one_was_passed_over(self):
        proc, _, _ = run_fetch(routes_for(101, 102, overrides={
            f"/repos/{REPO}/actions/runs/102/jobs": ok({"jobs": [
                {"name": "Promote: the set", "conclusion": "cancelled"}]})}))
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101", proc.stdout)
        self.assertIn("run 102 rejected: its 'Promote:' job concluded 'cancelled'", proc.stdout + proc.stderr)

    def _own_set_on_page_two(self):
        # `main` publishes so often that its artifacts fill page 1 of the listing every line shares.
        routes = routes_for(101, 102)
        base = f"/repos/{REPO}/actions/artifacts?name={FULL_SET}"
        for page, rid, branch in ((1, 102, "main"), (2, 101, "main3")):
            _, _, body = listing(rid, branches={rid: branch})
            routes[f"{base}&page={page}"] = ok({**body, "total_count": 2})
        return routes

    def test_a_lines_own_set_past_the_first_listing_page_is_found(self):
        proc, _, _ = run_fetch(self._own_set_on_page_two(), extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101 on line main3", proc.stdout)

    def test_a_rate_limited_second_listing_page_is_no_verdict(self):
        routes = self._own_set_on_page_two()
        routes[f"/repos/{REPO}/actions/artifacts?name={FULL_SET}&page=2"] = RATE_LIMITED
        proc, _, _ = run_fetch(routes, extra_env={"GITHUB_BASE_REF": "main3"})
        self.assertEqual(proc.returncode, 3, proc.stderr + proc.stdout)
        self.assertNotIn("the deployed plugin set is not available", proc.stdout + proc.stderr)

    def test_an_older_promoted_run_on_a_later_page_is_found_when_the_newest_is_rejected(self):
        # Page 1 holds a candidate of the line, but its promote failed; the set to link is on page 2.
        routes = routes_for(101, 102, overrides={f"/repos/{REPO}/actions/runs/102/jobs": ok({"jobs": [
            {"name": "Promote: the set", "conclusion": "failure"}]})})
        for page, rid in ((1, 102), (2, 101)):
            routes[f"/repos/{REPO}/actions/artifacts?name={FULL_SET}&page={page}"] = ok(
                {**listing(rid)[2], "total_count": 2})
        proc, _, _ = run_fetch(routes)
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("run 102 rejected", proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101", proc.stdout)

    def test_a_run_listed_on_two_pages_is_read_and_counted_once(self):
        # #10244: an artifact uploaded between two page requests pushes the last row of one page onto
        # the next.
        routes = routes_for(101, 102, overrides={f"/repos/{REPO}/actions/runs/{rid}/jobs": ok({"jobs": [
            {"name": "Promote: the set", "conclusion": "failure"}]}) for rid in (101, 102)})
        for page, rids in ((1, (102, 101)), (2, (101,))):
            routes[f"/repos/{REPO}/actions/artifacts?name={FULL_SET}&page={page}"] = ok(
                {**listing(*rids)[2], "total_count": 3})
        out = self._rejected(routes)
        self.assertEqual(out.count("run 101 rejected"), 1, out)
        self.assertIn(f"{FULL_SET}: 3 of 3 artifact(s) read, 2 unexpired from line 'main'", out)

    def test_a_404_listing_is_an_empty_answer_not_no_verdict(self):
        # #10244: 404 is the one refusal that means "absent"; every other one still stops red.
        routes = routes_for(101)
        for name in (FULL_SET, refresh_set("main"), f"module-bundle-{MODULES[0]}"):
            routes[f"/repos/{REPO}/actions/artifacts?name={name}"] = not_found()
        out = self._rejected(routes)
        self.assertIn(f"{FULL_SET}: GitHub answered 404 for the listing (page 1)", out)
        self.assertNotIn("NO VERDICT", out)

    def test_a_404_on_a_later_page_keeps_the_rows_already_read(self):
        routes = routes_for(101)
        base = f"/repos/{REPO}/actions/artifacts?name={FULL_SET}"
        routes[f"{base}&page=1"] = ok({**listing(101)[2], "total_count": 500})
        routes[f"{base}&page=2"] = not_found()
        proc, _, _ = run_fetch(routes)
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("deployed plugin set: main-cd run 101", proc.stdout)

    def test_a_page_with_nothing_unexpired_ends_the_read(self):
        # Newest first, so everything after such a page has expired too.
        routes = routes_for(101)
        base = f"/repos/{REPO}/actions/artifacts?name={FULL_SET}"
        gone = {"expired": True, "created_at": created(1), "workflow_run": {"id": 1, "head_branch": "main"}}
        routes[f"{base}&page=1"] = ok({**listing(101)[2], "total_count": 500})
        routes[f"{base}&page=2"] = ok({"artifacts": [gone], "total_count": 500})
        routes[f"{base}&page=3"] = RATE_LIMITED
        proc, _, _ = run_fetch(routes)
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)


if __name__ == "__main__":
    unittest.main()
