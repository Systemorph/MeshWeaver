#!/usr/bin/env python3
"""cd-failure-filer.py — main-cd's `alert-on-failure`: ONE open issue per CAUSE, never one per run.

    python3 .github/scripts/cd-failure-filer.py --run-id ID --failed-needs a,b --body-file F   # in Actions
    python3 .github/scripts/cd-failure-filer.py --self-test
    python3 .github/scripts/cd-failure-filer.py --self-test --legacy   # the SAME cases against the old rule

WHY
---
`alert-on-failure` used to comment on whichever `ci-failure` issue was open (`--limit 1`) and file
`CD failed on main: run <id>` when none was. `verify-images` CLOSES every open `ci-failure` issue on
a successful heal (#3176), because that label means "a delivery hole is open". Those two rules turn
a cause that does NOT close on a heal into one fresh sev:H issue per CD run: measured 2026-12-16 …
12-20, 40 `CD failed on main` issues, almost all the `arm` job's `FLEET DELIVERY FROZEN ON CONTROL`
— every image was published and healed, so each issue was closed by the heal ~20 min after it opened
and the next run's red filed the next one, while the freeze itself was already tracked on the open
`control-lag` / `fleet-unarmed` issues (written by `control-always-latest` and the `arm` job). Each
of the 40 was then closed by hand as a duplicate.

THE RULE (each covered by --self-test, and each run against the old rule by --legacy)
--------------------------------------------------------------------------------------
A CAUSE is one failed DIRECT need of `alert-on-failure` (its job id in main-cd.yml) plus the
normalized signature of its `::error` annotations (shas, numbers, versions, timestamps and URLs
masked; the generic "Process completed with exit code N" dropped when a specific error exists).

  * the `arm` job red with `FLEET DELIVERY FROZEN ON …` → COMMENT the run on the open `control-lag`
    issue (frozen on control) or the open `fleet-unarmed` issue of this major (frozen on a line's
    own first instance; also the fallback for control). Never a `ci-failure` issue: an image heal
    does not end a freeze, so a `ci-failure` issue for it is closed under it and re-filed per run.
  * every other cause, with an OPEN `ci-failure` issue carrying that cause's mark → COMMENT there.
  * every other cause with none → CREATE ONE issue for the causes left, carrying their marks.
    A different failing job, or the same job with a different signature, is a new cause and opens
    an issue even while another `ci-failure` issue is open — that is the positive control.
  * a freeze with neither alert issue open is filed like any other cause (never dropped).
  * a failed need main-cd's run holds no failed job record for (unreadable jobs list, a job renamed
    away from its template) is still a cause, with an empty signature — it is never silently skipped.

Only issues authored by the Actions bot are trusted as targets: label, title and the hidden mark are
public fields anyone with triage can set, the author is not (the same rule as ci-failure-ledger.py).

Pacing: one jobs listing (≤ 5 pages), one annotations read per failed need, one issue listing per
label, one write per target — a handful of REST calls per red run, no GraphQL.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass, field

API = "https://api.github.com"
CI_LABEL = "ci-failure"
CONTROL_LAG_LABEL = "control-lag"
UNARMED_LABEL = "fleet-unarmed"
BOT = "github-actions[bot]"
MARK = "<!-- cd-failure-cause:{key} -->"
MARK_RE = re.compile(r"<!-- cd-failure-cause:([0-9a-f]{16}) -->")
FREEZE_RE = re.compile(r"FLEET DELIVERY FROZEN ON (\S+)")
GENERIC_RE = re.compile(r"^Process completed with exit code \d+\.?$")
HEX_RE = re.compile(r"\b(?=[0-9a-fA-F]*\d)[0-9a-fA-F]{7,64}\b")


# ── normalization ───────────────────────────────────────────────────────────────────────────
def normalize(message: str) -> str:
    """The stable part of one ::error line: the first line, every run-specific token masked."""
    first = next((ln for ln in (message or "").splitlines() if ln.strip()), "")
    s = re.sub(r"https?://\S+", "<url>", first)
    s = re.sub(r"\b\d{4}-\d{2}-\d{2}[T ][\d:.]+Z?", "<ts>", s)
    s = HEX_RE.sub("<sha>", s)
    s = re.sub(r"\d+(?:[.,]\d+)*", "<n>", s)
    s = re.sub(r"\s+", " ", s).strip()
    return s[:160]


@dataclass(frozen=True)
class Annotation:
    level: str
    title: str
    message: str


@dataclass(frozen=True)
class Cause:
    need: str            # the job id in main-cd.yml — stable, unlike the display name
    signature: str       # normalized ::error lines, " | "-joined, sorted
    excerpt: str         # the first specific error, raw, for the comment (never part of the key)
    freeze_on: str = ""  # "CONTROL" / an instance name when the error is an arm freeze

    @property
    def key(self) -> str:
        return hashlib.sha256(f"{self.need}\t{self.signature}".encode()).hexdigest()[:16]


def cause_of(need: str, annotations: list[Annotation]) -> Cause:
    errors = [a for a in annotations if a.level == "failure"]
    specific = [a for a in errors if not GENERIC_RE.match((a.message or "").strip())]
    chosen = specific or errors
    sigs = sorted({normalize(f"{a.title}: {a.message}" if a.title else a.message) for a in chosen})
    excerpt = (chosen[0].message.strip().splitlines() or [""])[0][:400] if chosen else ""
    freeze = ""
    if specific and all(FREEZE_RE.search(a.message or "") for a in specific):
        freeze = FREEZE_RE.search(specific[0].message).group(1).upper()
    return Cause(need, " | ".join(sigs), excerpt, freeze)


# ── job id ↔ display name (main-cd.yml) ─────────────────────────────────────────────────────
def job_name_patterns(workflow_text: str) -> dict[str, re.Pattern]:
    """`<id>:` at two spaces, its `name:` at four — a `${{ … }}` in the name matches anything."""
    out: dict[str, re.Pattern] = {}
    current = None
    for line in workflow_text.splitlines():
        m = re.match(r"^  ([A-Za-z0-9_-]+):\s*$", line)
        if m:
            current = m.group(1)
            continue
        if current and re.match(r"^  \S", line):
            current = None
        m = re.match(r"^    name:\s*(.+?)\s*$", line)
        if current and m and current not in out:
            raw = m.group(1)
            if len(raw) >= 2 and raw[0] == raw[-1] and raw[0] in "\"'":
                raw = raw[1:-1]
            parts = re.split(r"\$\{\{.*?\}\}", raw)
            out[current] = re.compile("^" + ".+?".join(re.escape(p) for p in parts) + r"( / .*)?$")
    return out


@dataclass
class Job:
    id: int
    name: str
    conclusion: str


def jobs_for_need(need: str, jobs: list[Job], patterns: dict[str, re.Pattern]) -> list[Job]:
    pat = patterns.get(need)
    hits = [j for j in jobs if j.conclusion == "failure" and (
        (pat and pat.match(j.name)) or j.name == need)]
    return hits


# ── the decision ────────────────────────────────────────────────────────────────────────────
@dataclass
class Issue:
    number: int
    title: str
    labels: tuple[str, ...]
    author: str
    body: str = ""

    def bot(self) -> bool:
        return self.author == BOT

    def marks(self) -> set[str]:
        return set(MARK_RE.findall(self.body or ""))


@dataclass
class Plan:
    comments: list[tuple[int, list[Cause]]] = field(default_factory=list)
    create: list[Cause] = field(default_factory=list)


def _freeze_target(c: Cause, open_issues: list[Issue], major: str) -> Issue | None:
    lag = sorted((i for i in open_issues if i.bot() and CONTROL_LAG_LABEL in i.labels), key=lambda i: i.number)
    unarmed = sorted((i for i in open_issues if i.bot() and UNARMED_LABEL in i.labels), key=lambda i: i.number)
    if major:
        mine = [i for i in unarmed if f"fleet-unarmed alert major={major} " in (i.body or "")]
        unarmed = mine or unarmed
    order = (lag + unarmed) if c.freeze_on == "CONTROL" else unarmed
    return order[0] if order else None


def plan(causes: list[Cause], open_issues: list[Issue], major: str = "") -> Plan:
    p = Plan()
    targets: dict[int, list[Cause]] = {}
    left: list[Cause] = []
    ci = sorted((i for i in open_issues if i.bot() and CI_LABEL in i.labels), key=lambda i: i.number)
    for c in causes:
        t = _freeze_target(c, open_issues, major) if (c.need == "arm" and c.freeze_on) else None
        if t is None:
            t = next((i for i in ci if c.key in i.marks()), None)
        if t is None:
            left.append(c)
        else:
            targets.setdefault(t.number, []).append(c)
    p.comments = sorted(targets.items())
    p.create = left
    return p


def legacy_plan(causes: list[Cause], open_issues: list[Issue], major: str = "") -> Plan:
    """The rule this script replaced, verbatim in effect: `gh issue list --label ci-failure --state
    open --limit 1` (newest first) → comment on it; none → create. Kept ONLY so --self-test --legacy
    can show which cases the old rule fails."""
    ci = sorted((i for i in open_issues if CI_LABEL in i.labels), key=lambda i: -i.number)
    p = Plan()
    if ci:
        p.comments = [(ci[0].number, list(causes))]
    else:
        p.create = list(causes)
    return p


def cause_lines(causes: list[Cause]) -> str:
    bt = "`"
    lines = []
    for c in causes:
        what = f"{bt}{c.need}{bt}"
        if c.excerpt:
            what += f" — {c.excerpt}"
        else:
            what += " — (no ::error annotation could be read for this job)"
        lines.append(f"* {what}")
    return "\n".join(lines)


def marks_of(causes: list[Cause]) -> str:
    return "\n".join(MARK.format(key=c.key) for c in causes)


# ── GitHub (REST only) ──────────────────────────────────────────────────────────────────────
class GitHub:
    def __init__(self, repo: str, token: str):
        self.repo, self.token = repo, token

    def call(self, method: str, path: str, params: dict | None = None, body: dict | None = None):
        url = f"{API}/{path}" if path.startswith("repos/") else f"{API}/repos/{self.repo}/{path}"
        if params:
            url += "?" + urllib.parse.urlencode(params)
        data = json.dumps(body).encode() if body is not None else None
        req = urllib.request.Request(url, data=data, method=method, headers={
            "Authorization": f"Bearer {self.token}", "Accept": "application/vnd.github+json",
            "X-GitHub-Api-Version": "2022-11-28", "User-Agent": "cd-failure-filer"})
        try:
            with urllib.request.urlopen(req, timeout=30) as resp:
                raw = resp.read()
                return json.loads(raw) if raw else None
        except urllib.error.HTTPError as e:
            raise RuntimeError(f"{method} {path} → HTTP {e.code}: {e.read()[:300]!r}") from None
        except urllib.error.URLError as e:
            raise RuntimeError(f"{method} {path} → {e.reason}") from None

    def jobs(self, run_id: str) -> list[Job]:
        out: list[Job] = []
        for page in range(1, 6):
            r = self.call("GET", f"actions/runs/{run_id}/jobs", {"filter": "latest", "per_page": 100, "page": page})
            batch = r.get("jobs", [])
            out += [Job(j["id"], j.get("name", ""), j.get("conclusion") or "") for j in batch]
            if len(batch) < 100:
                break
        return out

    def annotations(self, job_id: int) -> list[Annotation]:
        r = self.call("GET", f"check-runs/{job_id}/annotations", {"per_page": 50}) or []
        return [Annotation(a.get("annotation_level", ""), a.get("title") or "", a.get("message") or "") for a in r]

    def open_issues(self, label: str) -> list[Issue]:
        r = self.call("GET", "issues", {"labels": label, "state": "open", "per_page": 100}) or []
        return [Issue(i["number"], i.get("title", ""), tuple(l["name"] for l in i.get("labels", [])),
                      (i.get("user") or {}).get("login", ""), i.get("body") or "")
                for i in r if "pull_request" not in i]

    def comment(self, number: int, body: str) -> None:
        self.call("POST", f"issues/{number}/comments", body={"body": body})

    def create(self, title: str, body: str, labels: list[str]) -> int:
        return self.call("POST", "issues", body={"title": title, "body": body, "labels": labels})["number"]

    def add_labels(self, number: int, labels: list[str]) -> None:
        self.call("POST", f"issues/{number}/labels", body={"labels": labels})


def collect_causes(gh, run_id: str, failed_needs: list[str], patterns: dict[str, re.Pattern]) -> list[Cause]:
    try:
        jobs = gh.jobs(run_id)
    except RuntimeError as e:
        print(f"::warning::could not list the jobs of run {run_id} ({e}) — every failed need is filed "
              "with an EMPTY signature rather than not at all")
        jobs = []
    causes = []
    for need in failed_needs:
        anns: list[Annotation] = []
        for j in jobs_for_need(need, jobs, patterns):
            try:
                anns += gh.annotations(j.id)
            except RuntimeError as e:
                print(f"::warning::could not read the annotations of job {j.name!r} ({e})")
        causes.append(cause_of(need, anns))
    return causes


def apply(gh, p: Plan, *, run_id: str, run_url: str, head_sha: str, body: str) -> list[str]:
    done = []
    for number, causes in p.comments:
        text = (f"Same cause again: CD [run {run_id}]({run_url}) on commit `{head_sha}` went red on\n\n"
                f"{cause_lines(causes)}\n\nCommented here instead of opening a new `CD failed on main` "
                f"issue — this issue already tracks that cause (cd-failure-filer.py).\n\n{marks_of(causes)}")
        gh.comment(number, text)
        done.append(f"commented #{number}: {', '.join(c.need for c in causes)}")
    if p.create:
        needs = ", ".join(c.need for c in p.create)
        full = (f"{body}\n\n**Cause** (a later red with the same failing job and error signature is "
                f"commented here instead of opening another issue):\n\n{cause_lines(p.create)}\n\n{marks_of(p.create)}")
        number = gh.create(f"CD failed on main: run {run_id} ({needs})", full, [CI_LABEL])
        try:
            gh.add_labels(number, ["bug", "sev:H"])
        except RuntimeError as e:
            print(f"::warning::could not stamp bug + sev:H on #{number} ({e}) — the issue-taxonomy lane will name it")
        done.append(f"created #{number}: {needs}")
    return done


def main(argv: list[str]) -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--self-test", action="store_true")
    ap.add_argument("--legacy", action="store_true", help="with --self-test: run the cases against the OLD rule")
    ap.add_argument("--run-id")
    ap.add_argument("--run-url", default="")
    ap.add_argument("--head-sha", default="")
    ap.add_argument("--failed-needs", default="")
    ap.add_argument("--major", default="")
    ap.add_argument("--body-file")
    ap.add_argument("--workflow", default=".github/workflows/main-cd.yml")
    a = ap.parse_args(argv)
    if a.self_test:
        return self_test(legacy=a.legacy)
    needs = [n for n in (x.strip() for x in a.failed_needs.split(",")) if n]
    if not a.run_id or not a.body_file or not needs:
        print("::error::--run-id, --body-file and a non-empty --failed-needs are required "
              f"(got run-id={a.run_id!r} failed-needs={a.failed_needs!r}) — a red with no named need cannot be filed")
        return 2
    token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN") or ""
    repo = os.environ.get("GITHUB_REPOSITORY", "")
    gh = GitHub(repo, token)
    with open(a.workflow, encoding="utf-8") as f:
        patterns = job_name_patterns(f.read())
    with open(a.body_file, encoding="utf-8") as f:
        body = f.read()
    causes = collect_causes(gh, a.run_id, needs, patterns)
    open_issues = gh.open_issues(CI_LABEL) + gh.open_issues(CONTROL_LAG_LABEL) + gh.open_issues(UNARMED_LABEL)
    p = plan(causes, open_issues, a.major)
    for c in causes:
        print(f"cause {c.need} key={c.key} freeze={c.freeze_on or '-'} sig={c.signature!r}")
    for line in apply(gh, p, run_id=a.run_id, run_url=a.run_url, head_sha=a.head_sha, body=body):
        print(line)
    return 0


# ── self-test ───────────────────────────────────────────────────────────────────────────────
FREEZE_MSG = ("FLEET DELIVERY FROZEN ON CONTROL — nothing can be armed: control runs c5f65ab9b, which does NOT "
              "contain the newest platform build 4.0.{n} (0cd1365a8); it has been behind since 4.0.16120 "
              "(29fe64fab), the first build it was given and did not take, at least {m} min ago")


def _arm_freeze(n=16238, m=1223, on="CONTROL") -> list[Annotation]:
    msg = FREEZE_MSG.format(n=n, m=m).replace("ON CONTROL", f"ON {on}")
    return [Annotation("warning", "Fleet unarmed for 20.6 h", "37 promoted sets"),
            Annotation("failure", "", "Process completed with exit code 1."),
            Annotation("failure", "Fleet delivery frozen on control (line main)", msg)]


class FakeGitHub:
    def __init__(self, jobs, annotations, issues):
        self._jobs, self._ann, self.issues = jobs, annotations, list(issues)
        self.writes: list[tuple] = []
        self.next = 9900

    def jobs(self, run_id):
        if self._jobs is None:
            raise RuntimeError("HTTP 502")
        return self._jobs

    def annotations(self, job_id):
        return self._ann.get(job_id, [])

    def open_issues(self, label):
        return [i for i in self.issues if label in i.labels]

    def comment(self, number, body):
        self.writes.append(("comment", number, body))

    def create(self, title, body, labels):
        self.next += 1
        self.writes.append(("create", self.next, title, body))
        return self.next

    def add_labels(self, number, labels):
        self.writes.append(("labels", number, tuple(labels)))


def self_test(legacy: bool = False) -> int:
    decide = legacy_plan if legacy else plan
    fails: list[str] = []
    ran = 0

    def check(name: str, ok: bool, detail: str = "") -> None:
        nonlocal ran
        ran += 1
        print(f"  {'ok  ' if ok else 'FAIL'} {name}" + ("" if ok else f" — {detail}"))
        if not ok:
            fails.append(name)

    here = os.path.dirname(os.path.abspath(__file__))
    wf_path = os.path.join(here, "..", "workflows", "main-cd.yml")
    patterns = job_name_patterns(open(wf_path, encoding="utf-8").read()) if os.path.exists(wf_path) else {}
    arm_name = "Arm the fleet: the newest promoted set the line's first instance runs and whose ladder passed"
    jobs = [Job(1, arm_name, "failure"), Job(2, "Build + push portal-ai image", "failure"),
            Job(3, "Verify every image shipped", "failure"),
            Job(4, "Compatibility: Reinsurance's NodeTypes compile against this set", "failure"),
            Job(5, "Deploy control first", "failure"), Job(6, "Notify platform-update registry", "success")]

    def run(failed_needs, ann, issues, job_list=jobs, major="4"):
        gh = FakeGitHub(job_list, ann, issues)
        causes = collect_causes(gh, "777", failed_needs, patterns)
        p = decide(causes, gh.open_issues(CI_LABEL) + gh.open_issues(CONTROL_LAG_LABEL)
                   + gh.open_issues(UNARMED_LABEL), major)
        apply(gh, p, run_id="777", run_url="https://example.invalid/r/777", head_sha="abc1234", body="BODY")
        return gh.writes, causes

    lag = Issue(9729, "control-always-latest: control is behind the newest platform build",
                ("bug", "sev:M", CONTROL_LAG_LABEL), BOT, "control runs c5f65ab9b")
    unarmed4 = Issue(9742, "fleet-unarmed: the promotion gate has left the 4.x fleet unarmed",
                     ("bug", "sev:H", UNARMED_LABEL), BOT, "<!-- fleet-unarmed alert major=4 -->\nbody")
    unarmed3 = Issue(9700, "fleet-unarmed: the promotion gate has left the 3.x fleet unarmed",
                     ("bug", "sev:H", UNARMED_LABEL), BOT, "<!-- fleet-unarmed alert major=3 -->\nbody")
    verify_err = [Annotation("failure", "", "memex-portal-ai:4.0.16238 is missing from fleetacr (digest sha256:0a1b2c3d4e5f6a7b)")]

    def ci_issue(number, causes, author=BOT, extra_labels=()):
        return Issue(number, f"CD failed on main: run {number}", (CI_LABEL, "bug", "sev:H", *extra_labels), author,
                     "BODY\n" + marks_of(causes))

    print("cd-failure-filer self-test" + (" — against the LEGACY rule (cases are expected to FAIL)" if legacy else ""))

    # 0. the job-name map reads the real workflow, so a renamed job cannot silently stop matching
    check("every direct need of alert-on-failure maps to a job name in main-cd.yml",
          all(n in patterns for n in ("gate", "portal-image", "promote", "verify-images", "arm",
                                      "satellite-compat", "delivery-verdict")), f"have {sorted(patterns)[:8]}…")
    check("a matrix name template matches its legs, and only them",
          bool(patterns.get("satellite-compat") and patterns["satellite-compat"].match(jobs[3].name))
          and not patterns["satellite-compat"].match("Compatibility: this run's tester on GHCR, and the baseline set"))

    # 1. THE INCIDENT: an arm freeze while control-lag is open, the ci-failure issue healed away
    w, _ = run(["arm"], {1: _arm_freeze()}, [lag, unarmed4])
    check("an arm freeze is commented on the open control-lag issue",
          [x[:2] for x in w] == [("comment", 9729)], f"writes={[x[:3] for x in w]}")

    # 2. forty runs in a row: still ONE issue (the control-lag one), zero creates
    issues = [lag, unarmed4]
    creates = 0
    for k in range(40):
        w, _ = run(["arm"], {1: _arm_freeze(n=16200 + k, m=1000 + 7 * k)}, issues)
        creates += sum(1 for x in w if x[0] == "create")
    check("40 consecutive freeze reds open no issue at all", creates == 0, f"creates={creates}")

    # 3. a freeze on a line's own first instance goes to that major's fleet-unarmed issue
    w, _ = run(["arm"], {1: _arm_freeze(on="memex")}, [lag, unarmed3, unarmed4])
    check("a freeze on a first instance (not control) is commented on THIS major's fleet-unarmed issue",
          [x[:2] for x in w] == [("comment", 9742)], f"writes={[x[:3] for x in w]}")

    # 4. no control-lag open → fleet-unarmed is the fallback for a control freeze
    w, _ = run(["arm"], {1: _arm_freeze()}, [unarmed4])
    check("with no control-lag issue a control freeze goes to fleet-unarmed",
          [x[:2] for x in w] == [("comment", 9742)], f"writes={[x[:3] for x in w]}")

    # 5. neither open → filed (never dropped), with its mark
    w, causes = run(["arm"], {1: _arm_freeze()}, [])
    check("a freeze with no alert issue open is still FILED, carrying its cause mark",
          len(w) >= 1 and w[0][0] == "create" and MARK.format(key=causes[0].key) in w[0][3],
          f"writes={[x[:3] for x in w]}")

    # 6. same non-freeze cause, open issue with its mark → comment; run-specific tokens do not split it
    first = cause_of("verify-images", verify_err)
    again = [Annotation("failure", "", "memex-portal-ai:4.0.16301 is missing from fleetacr (digest sha256:9f8e7d6c5b4a3921)")]
    w, _ = run(["verify-images"], {3: again}, [ci_issue(9800, [first])])
    check("the same job + the same signature (other sha/version) is commented on its open issue",
          [x[:2] for x in w] == [("comment", 9800)], f"writes={[x[:3] for x in w]}")

    # 7. POSITIVE CONTROL: a different failing job opens an issue although a ci-failure issue is open
    w, _ = run(["portal-image"], {2: [Annotation("failure", "", "docker build failed: COPY failed: no source files")]},
               [ci_issue(9800, [first]), lag])
    check("POSITIVE CONTROL — a different failing job opens a NEW issue beside an open one",
          [x[0] for x in w if x[0] != "labels"] == ["create"], f"writes={[x[:3] for x in w]}")

    # 8. POSITIVE CONTROL: same job, a different ::error signature opens an issue
    w, _ = run(["verify-images"], {3: [Annotation("failure", "", "the migration image has no version tag")]},
               [ci_issue(9800, [first])])
    check("POSITIVE CONTROL — the same job with a different ::error signature opens a NEW issue",
          [x[0] for x in w if x[0] != "labels"] == ["create"], f"writes={[x[:3] for x in w]}")

    # 9. a mixed run: the freeze goes to control-lag, the other cause is filed on its own
    w, _ = run(["arm", "portal-image"], {1: _arm_freeze(), 2: [Annotation("failure", "", "docker push denied")]}, [lag])
    kinds = sorted((x[0], x[1]) for x in w if x[0] != "labels")
    check("a mixed red splits: freeze → control-lag, the other job → a new issue naming only it",
          kinds == [("comment", 9729), ("create", 9901)] and "portal-image" in next(x[2] for x in w if x[0] == "create")
          and "arm" not in next(x[2] for x in w if x[0] == "create").split("(")[1],
          f"writes={[x[:3] for x in w]}")

    # 10. a red job outside alert-on-failure's needs (control-first) never joins the cause
    w, causes = run(["verify-images"], {3: verify_err, 5: [Annotation("failure", "", "tag failed")]}, [ci_issue(9800, [first])])
    check("a red job that is not a failed need (control-first) is not part of the cause",
          [c.need for c in causes] == ["verify-images"] and [x[:2] for x in w] == [("comment", 9800)],
          f"causes={[c.need for c in causes]} writes={[x[:3] for x in w]}")

    # 11. a forged mark on a human-authored issue is not a target
    w, _ = run(["verify-images"], {3: verify_err}, [ci_issue(9800, [first], author="someone")])
    check("a cause mark on an issue the Actions bot did not open is ignored (→ a new issue)",
          [x[0] for x in w if x[0] != "labels"] == ["create"], f"writes={[x[:3] for x in w]}")
    human_lag = Issue(9729, lag.title, lag.labels, "someone", lag.body)
    w, _ = run(["arm"], {1: _arm_freeze()}, [human_lag])
    check("…and so is a control-lag label on a human-authored issue",
          [x[0] for x in w if x[0] != "labels"] == ["create"], f"writes={[x[:3] for x in w]}")

    # 12. unreadable jobs: still filed, with an empty signature, never skipped
    w, causes = run(["promote"], {}, [], job_list=None)
    check("an unreadable jobs list still files the failed need (empty signature)",
          [c.need for c in causes] == ["promote"] and causes[0].signature == ""
          and [x[0] for x in w if x[0] != "labels"] == ["create"], f"writes={[x[:3] for x in w]}")

    # 13. normalization: the generic exit-code line is dropped when a specific error exists
    c1 = cause_of("arm", _arm_freeze(n=16100, m=200))
    c2 = cause_of("arm", _arm_freeze(n=16300, m=2000))
    check("the generic 'Process completed with exit code' line is not part of a specific signature",
          "Process completed" not in c1.signature and c1.key == c2.key and c1.freeze_on == "CONTROL",
          f"sig={c1.signature!r}")
    only_generic = cause_of("promote", [Annotation("failure", "", "Process completed with exit code 1.")])
    check("…but it is the signature when it is the only error",
          only_generic.signature.startswith("Process completed with exit code"), only_generic.signature)

    print(f"{ran - len(fails)}/{ran} passed")
    if fails:
        print(("legacy rule fails: " if legacy else "::error::cd-failure-filer self-test failed: ") + "; ".join(fails))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
