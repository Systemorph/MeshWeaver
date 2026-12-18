#!/usr/bin/env python3
"""Refuse moving a PUBLIC type between platform assemblies without leaving a type forwarder.

WHY THIS EXISTS
---------------
A module is a plain assembly that binds platform types BY SIMPLE ASSEMBLY NAME, and the module
lane's only gate is a SEMVER FLOOR — never MVID equality — precisely so that "a landed module
keeps loading across ordinary platform updates" (Doc/Architecture/Modules -> the skip rules).
That sentence is a promise about BINARY compatibility.

A module's IL does not hold "MeshOperations". It holds

    TypeRef  MeshWeaver.AI.MeshOperations     scope: AssemblyRef MeshWeaver.AI

so the FULL TYPE NAME **and** the assembly that carries it are both part of the contract. Move
the type to another assembly, or rename its namespace, and every module compiled earlier dies
the moment the platform rolls:

    System.TypeLoadException: Could not load type 'MeshWeaver.AI.MeshOperations'
        from assembly 'MeshWeaver.AI, Version=3.0.0.0, Culture=neutral, PublicKeyToken=null'

That is #2370, and it took down the WHOLE /mcp surface of a production deployment: the MCP SDK
constructs its tool target per invocation, so every get / search / create / update / render_area
call from every external client (Claude Code, Copilot) failed identically until the platform
carried the type again.

WHY REVIEW AND THE OTHER GATES CANNOT CATCH IT
----------------------------------------------
The change that caused #2370 was verified by BUILDING the plugins repo's MeshWeaver.Mcp against
the branch, and it compiled cleanly — the module's source carries `using` directives for both
namespaces, so SOURCE compatibility survived a break that BINARY compatibility did not. The same
blind spot is structural in CI:

  * `landed-modules-gate` used to compile the plugins repo's module SOURCE against the PR. It
    answered "will the module still COMPILE", never "will the module ALREADY PUBLISHED still
    BIND" — and it is GONE besides (see the note above `clients-gate` in dotnet-test.yml: core
    builds the image and runs its own tests; plugins are built by the repo that owns them). So
    nothing in this workflow compiles a single line of module source any more.
  * `check-record-signatures.py` (#2298) covers the other half of the same class — a public
    record's primary constructor — and stops at constructors.
  * The semver floor cannot see a type at all.

WHAT IT CHECKS
--------------
Comparing the merge base against the working tree, for every `public` top-level type declared
under `src/<Assembly>/`:

    the type is no longer declared in <Assembly>, but a type of the same SIMPLE NAME is now
    declared in a DIFFERENT src/ assembly

...i.e. it MOVED. That is binary-breaking unless the old assembly leaves a forwarder, so the gate
requires `src/<OldAssembly>/**.cs` to contain

    [assembly: TypeForwardedTo(typeof(<OldNamespace>.<Name>))]

A forwarder CANNOT rename, so a move that also changes the namespace fails until the original
full name is restored in the new assembly (which is exactly the #2370 fix: the moved types keep
`namespace MeshWeaver.AI` inside MeshWeaver.Mesh.Operations, and MeshWeaver.AI forwards).

…AND THE DEPARTURES, WHICH USED TO BE A SILENT `continue` (#2398)
-----------------------------------------------------------------
A type can also leave an assembly WITHOUT landing anywhere in this repo. The original scoping
decision waved that through — "a genuine deletion reads AS a deletion in review, whereas a move
reads as a refactor" — and #2276 destroyed the premise. Since the module assemblies moved to
MeshWeaver.Plugins, a public type that moves from a core assembly INTO one of them deletes files
from core and adds none, so in core it reads EXACTLY like a deletion, to this gate and to a
reviewer alike. Measured on 2026-08-29:

    check-type-forwards.py --base v3.0.0-rc7 --head origin/main   ->  "OK"

...while that window contains the seven #2398 types (`MeshWeaver.GitSync.AiContentSyncArea` and
friends) that left GitSync/Hosting for `MeshWeaver.AI`, which is now built in MeshWeaver.Plugins.
The gate reported green on the exact class it exists for, and could not have reported anything
else: `MeshWeaver.AI` is not in this repo's `src/`, so there was no landing site to find.

So a DEPARTURE — the type is gone from `src/` while the assembly it left is STILL BUILT HERE — is
now its own reported, counted category, and it FAILS. A module holding
`OldAssembly!Namespace.Type` throws the identical `TypeLoadException` whether the type moved to a
sibling repo or was deleted outright, so failing on both is the conservative reading of the same
contract; deletions cost nothing in practice (MEASURED: zero departures across `main~5`, `~10`,
`~25`, `~50` and `~100` -> `main`, versus eight across `~400`).

If the OLD assembly itself left this repo, that is a different thing and is still skipped — there
is nowhere here to put a forwarder, the assembly keeps its name and its consumers wherever it is
built now, and 537 of its types would otherwise be reported at once.

RESOLVING A DEPARTURE: `--sibling <checkout>`
--------------------------------------------
Nothing inside this repo can tell a cross-repo move from a deletion — both are "the file is
gone". Point the gate at a sibling checkout (repeatable) and it can:

    check-type-forwards.py --base v3.0.0-rc7 --head origin/main --sibling ~/code/MeshWeaver.Plugins

A departed type found in a sibling's `src/` is named as a PROVEN CROSS-REPO MOVE, with the repo
and assembly it landed in. One found in NO sibling given is a PROVEN DELETION, reported but not
failed — which restores the original scoping decision on the one footing that can carry it,
evidence. `--sibling` therefore only ever RELAXES the verdict, so it cannot manufacture a red,
and omitting it is the conservative mode.

CI does NOT pass `--sibling`, deliberately. This repo is PUBLIC and MeshWeaver.Plugins is PRIVATE,
so the checkout would need a secret on a `pull_request` gate — in a workflow that today has no
secret and no preflight job at all (both deliberate; see the "No preflight job right now" note in
dotnet-test.yml) — and it would make a required gate's verdict depend on ANOTHER repo's moving
HEAD. A binary-compatibility gate whose answer changes without its own diff changing is one people
stop believing.

THE ESCAPE HATCH
----------------
`scripts/type-forwards.allow` takes one `Assembly:Namespace.Type` per line, then the PULL REQUEST
the entry travels with, then a reason:

    MeshWeaver.Foo:MeshWeaver.Foo.Widget  #1234 — added and moved inside one unreleased wave

An entry is a statement that no shipped module can be holding that TypeRef — not a way to make
the gate quiet — and it is TRANSITIONAL. `scripts/transitional_allow.py` scopes it to the diff
that INTRODUCES it and resolves the pull request it names, so it expires on merge by mechanism
rather than by a comment asking a future reader to delete the line (#3422: that comment was
ignored once, and for ~40 minutes every C#-touching pull request in the fleet was red on somebody
else's merge). An entry that permits nothing in the diff carrying it still FAILS; an entry the
merge base already holds is INERT — it permits nothing, so it cannot hide the next break, and it
fails nothing, so it cannot red anybody else.

THE REPORT MODE: `--surface-json <path>` (#2689)
------------------------------------------------
The set this script computes — "which public top-level types did this diff remove from `src/`" —
is also the trigger for a SECOND, unrelated question: **did the other half of a cross-repo change
land first?** MeshWeaver#2689 records five incidents where a core merge reddened a plugin repo's
trunk minutes to hours later, on unrelated pull requests, in a repository the change never
touched. `scripts/check-cross-repo-pair.py` gates that, and it consumes this report rather than
re-deriving the set — one detector, proven by one set of self-tests.

`--surface-json` writes the removals as JSON and ALWAYS exits 0: it is a report, not a verdict.
See `surface_removals` for why its set is deliberately WIDER than the forwarder verdict's, and
why the allow file is not consulted for it.

It carries the ADDITIONS too, and since #3465 one of their categories is a trigger in its own
right: `implementer-obliging-added`. Removing surface breaks a CALLER; ADDING a member to a public
interface breaks an IMPLEMENTER, which a forwarder cannot rescue — `CS0535`, in a repository core
cannot see, and only when somebody moves its platform pin. `scripts/check-interface-addition.py`
consumes that category, and the report publishes `publicInterfacesAtBase` /
`implementerObligationsAtBase` beside `publicTypesAtBase` as its control arms, because a parser
that stopped recognising the word `interface` would otherwise report a healthy tree and zero
obligations forever. See `_obliges_implementer`.
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path

import transitional_allow as ta

ALLOW_FILE = "scripts/type-forwards.allow"

# `public sealed record Foo(` / `public partial class Bar<T> :` / `public enum Baz` / `public
# delegate void Qux(`. The leading indent is CAPTURED rather than forbidden: 38 files under `src/`
# still use a block-scoped namespace, which indents every top-level type by four spaces
# (`MeshWeaver.Data/TypeDescription.cs`), and anchoring at column 0 skipped all of them — a gate
# that quietly covers less is the exact failure mode this change exists to stop. Nesting is then
# excluded by comparing that indent against the enclosing namespace's form (see TOP_LEVEL_INDENT).
TYPE_RE = re.compile(
    r"^(?P<indent>[ \t]*)public\s+"
    r"(?:(?:sealed|abstract|partial|readonly|ref|unsafe|static)\s+)*"
    r"(?:class|record|struct|interface|enum|delegate)\s+"
    r"(?:(?:class|struct)\s+)?"          # `record class` / `record struct`
    r"(?P<name>[A-Za-z_]\w*)",
    re.MULTILINE,
)

# `namespace Foo.Bar;` (file-scoped), `namespace Foo.Bar {`, or `namespace Foo.Bar` with the brace
# on the next line. The terminator is captured because it decides where a TOP-LEVEL type sits.
NAMESPACE_RE = re.compile(
    r"^namespace\s+(?P<ns>[A-Za-z_][\w.]*)[ \t]*(?P<form>[;{]|$)", re.MULTILINE
)

# Column at which a top-level type is declared, by namespace form. A DEEPER indent is a nested
# type, which no module binds by its own simple name and which is therefore out of scope.
TOP_LEVEL_INDENT = {";": 0, "{": 4, "": 4}

# 🚨 The attribute may be written BARE (with `using System.Runtime.CompilerServices;`) or FULLY
# QUALIFIED — both compile to the same ExportedType row, so both must be recognised. The optional
# `(?:[\w.]*\.)?` is what makes that true. Without it the gate refused a correct forwarder and
# demanded one that was already there, which is exactly the shape this file's own header warns
# about: "a gate that only understood one of the two spellings would demand a forwarder that is
# already there" — and a gate that rejects correct work is how people learn to allow-list past it.
# `\s*` already spans newlines, so a split declaration was never the problem.
FORWARD_RE = re.compile(
    r"\[assembly:\s*(?:[\w.]*\.)?TypeForwardedTo\s*\(\s*typeof\(\s*(?P<type>[A-Za-z_][\w.]*)\s*\)\s*\)\s*\]"
)

# Paths under src/ that are NOT compiled into their assembly. `MeshWeaver.Documentation/Data` is
# in-mesh node source shipped as content (AGENTS.md: compiled at RUNTIME, never by any build), so
# a type "moving" between two doc samples is not a binary event at all.
EXCLUDED_PREFIXES = ("src/MeshWeaver.Documentation/Data/",)


@dataclass(frozen=True)
class Decl:
    assembly: str
    namespace: str
    name: str

    @property
    def full_name(self) -> str:
        return f"{self.namespace}.{self.name}" if self.namespace else self.name

    @property
    def key(self) -> str:
        return f"{self.assembly}:{self.full_name}"


def _is_scanned(path: str) -> bool:
    if not path.startswith("src/") or not path.endswith(".cs"):
        return False
    if "/bin/" in path or "/obj/" in path:
        return False
    return not path.startswith(EXCLUDED_PREFIXES)


def _assembly_of(path: str) -> str:
    # src/<Assembly>/... — the project directory IS the assembly name throughout this repo.
    return path.split("/")[1]


def _strip_bom(text: str) -> str:
    """🚨 A UTF-8 BOM is not a line start, and `NAMESPACE_RE` anchors on one.

    Measured 2026-09-06 on `main`: 310 files under `src/` carry a BOM and in 91 of them it sits
    immediately before `namespace`, so `^namespace` never matched and the file was indexed with NO
    namespace in force. Two different failures came out of that, and neither is visible from
    outside — the report simply says nothing:

      * a BLOCK-scoped file (`namespace N {`) declares its types at column 4, which without a
        namespace reads as NESTED, so **16 public types were absent from the index entirely** —
        `ButtonControl`, `HtmlControl`, `SplitterControl`, `NamedAreaControl`, `INamed` among them.
        Deleting one triggered no pair gate at all;
      * a FILE-scoped file (`namespace N;`) still indexed its types, under the WRONG KEY — 128 of
        them, `MeshWeaver.Data:IDataStorage` where the type is `MeshWeaver.Data.IDataStorage`. An
        allow-file entry written with the real full name never matches such a key, and a namespace
        rename is invisible because both sides carry the same wrong one.

    Found by cross-checking this script's public-interface DENOMINATOR against `grep` while adding
    the implementer shape (#3465): the parser said 130 and grep said 131, and the one it could not
    see was `INamed`. A count nobody compares against anything is not a control arm.

    🚨 `\\ufeff` is written as an ESCAPE here and in the two fixtures, never as the literal
    character. A literal U+FEFF is invisible in every diff and every editor, so any tool that
    strips BOMs — or a careless edit — would silently disable both the strip and the cases that
    prove it, and the guard would then pass having checked nothing. That is the same
    can't-tell-from-clean failure this function exists to remove.
    """
    return text.lstrip("\ufeff")


def _indent_width(raw: str) -> int:
    return sum(4 if ch == "\t" else 1 for ch in raw)


def parse_declarations(path: str, text: str) -> list[Decl]:
    """Public TOP-LEVEL types declared by one file, with the namespace in force."""
    assembly = _assembly_of(path)
    text = _strip_bom(text)
    namespaces = [
        (m.start(), m.group("ns"), TOP_LEVEL_INDENT[m.group("form") or ""])
        for m in NAMESPACE_RE.finditer(text)
    ]
    out: list[Decl] = []
    for m in TYPE_RE.finditer(text):
        ns, expected = "", 0
        for start, candidate, indent in namespaces:
            if start < m.start():
                ns, expected = candidate, indent
            else:
                break
        if _indent_width(m.group("indent")) != expected:
            continue  # nested inside another type — not independently bindable by its simple name
        out.append(Decl(assembly, ns, m.group("name")))
    return out


# ─────────────── public MEMBERS of a kept public type — the sixth shape (#3103) ───────────────
#
# 🚨 MeshWeaver#3137 removed two `public static readonly TimeSpan` FIELDS from a type that stayed.
# `MeshWeaver.Plugins/src/MeshWeaver.Auth.Test/InstanceKeyUnavailableNotUnknownTest.cs` read both,
# so `Portal hosts (shard 0)` went red on EVERY Plugins pull request for three hours with
# `CS0117: 'InstanceRegistryAuthenticator' does not contain a definition for 'CacheDuration'` — and
# "the moved suites did not build — nothing was tested". The type-level detector above was working
# exactly as specified; the specification stopped one level too high. Members are keyed by NAME
# under their declaring type (`Assembly:Namespace.Type::Member`), so a rename is a removal plus an
# addition, and removing ONE overload of several is deliberately below this granularity (the name
# still binds). Nested public types count as members of their outer type.

MEMBER_MODIFIERS = frozenset({
    "public", "static", "readonly", "const", "virtual", "override", "abstract", "sealed", "new",
    "extern", "unsafe", "volatile", "async", "partial", "required", "event", "ref", "implicit",
    "explicit", "in", "out",
})
TYPE_KIND_RE = re.compile(r"\b(class|record|struct|interface|enum|delegate)\b")
NESTED_TYPE_RE = re.compile(
    r"^(?:(?:class|record|struct|interface|enum|delegate)\s+)+(?:(?:class|struct)\s+)?([A-Za-z_]\w*)"
)
NON_PUBLIC_RE = re.compile(r"^(?:private|internal|protected|file)\b")
OPERATOR_RE = re.compile(r"\boperator\s*([^\s(]+)")


def _skip_balanced(s: str, open_ch: str, close_ch: str) -> str | None:
    """`s` starts with `open_ch`; return what follows the matching `close_ch`, or None if unbalanced."""
    depth = 0
    for i, ch in enumerate(s):
        if ch == open_ch:
            depth += 1
        elif ch == close_ch:
            depth -= 1
            if depth == 0:
                return s[i + 1 :]
    return None


def _strip_leading_attributes(s: str) -> str | None:
    """`[Obsolete] public void X()` → `public void X()`. None when an attribute never closes on
    this line (a multi-line attribute is a line of its own, never a declaration)."""
    s = s.lstrip()
    while s.startswith("["):
        rest = _skip_balanced(s, "[", "]")
        if rest is None:
            return None
        s = rest.lstrip()
    return s


def member_name(declaration: str) -> str | None:
    """The NAME a member declaration line declares, or None when the line is not one.

    Approximate by design — a regex over C#, like every other check in this file — and tested
    against the shapes this repository actually writes: fields, consts, auto/expression-bodied
    properties, methods (generic too), events, indexers, operators, constructors and nested types.
    """
    text = declaration.strip()
    if not text or text.startswith(("//", "/*", "*", "#", "{", "}")):
        return None
    tokens = text.split()
    while tokens and tokens[0] in MEMBER_MODIFIERS:
        tokens.pop(0)
    if not tokens:
        return None
    rest = " ".join(tokens)
    nested = NESTED_TYPE_RE.match(rest)
    if nested:
        return nested.group(1)
    op = OPERATOR_RE.search(rest)
    if op:
        return f"operator {op.group(1)}"
    if re.search(r"\bthis\s*\[", rest):
        return "this[]"
    if rest.startswith("("):  # a tuple-typed member: `(int A, int B) Pair { get; }`
        after = _skip_balanced(rest, "(", ")")
        if after is None:
            return None
        rest = after.lstrip()
    cut = len(rest)
    for terminator in ("(", "{", "=>", "=", ";"):
        at = rest.find(terminator)
        if at != -1 and at < cut:
            cut = at
    prefix = rest[:cut].rstrip()
    if prefix.endswith(">"):  # generic arity on a method: `Get<T>`
        depth = 0
        for i in range(len(prefix) - 1, -1, -1):
            if prefix[i] == ">":
                depth += 1
            elif prefix[i] == "<":
                depth -= 1
                if depth == 0:
                    prefix = prefix[:i]
                    break
    m = re.search(r"([A-Za-z_]\w*)\s*$", prefix)
    return m.group(1) if m else None


def _positional_parameters(statement: str) -> list[str]:
    """`record Foo(int X, [Attr] string Y = "a")` → ["X", "Y"] — positional record parameters
    ARE public properties, and renaming one breaks every `with { X = … }` in a consumer."""
    at = statement.find("(")
    if at == -1:
        return []
    inner = _skip_balanced(statement[at:], "(", ")")
    if inner is None:
        return []
    params_text = statement[at + 1 : len(statement) - len(inner) - 1]
    names: list[str] = []
    depth, current, parts = 0, [], []
    for ch in params_text:
        if ch in "<([":
            depth += 1
        elif ch in ">)]":
            depth -= 1
        if ch == "," and depth == 0:
            parts.append("".join(current))
            current = []
        else:
            current.append(ch)
    parts.append("".join(current))
    for part in parts:
        part = _strip_leading_attributes(part) or ""
        part = part.split("=", 1)[0].rstrip()
        m = re.search(r"([A-Za-z_]\w*)\s*$", part)
        if m:
            names.append(m.group(1))
    return names


# ───── implementer OBLIGATIONS — the tenth shape (#3465), measured on #3446 ─────
#
# 🚨 A forwarder rescues a CALLER. It cannot rescue an IMPLEMENTER. MeshWeaver#3446 added three
# members to `IEaGraphAuth` — `GetConnection`, `GetAccessToken`, `ExchangeAndStore` — and kept
# default-implemented forwarders for the old `…Async` surface, so every CALLER kept compiling, the
# removal detector above was correctly silent (nothing left), and core merged clean. Then
# MeshWeaver.Plugins moved its platform pin onto the sealed set carrying it:
#
#   src/MeshWeaver.Mail.MicrosoftGraph.Test/ExecutiveAssistantDraftLifecycleTests.cs(438,44):
#     error CS0535: 'FakeEaGraphAuth' does not implement interface member
#                   'IEaGraphAuth.ExchangeAndStore(string, string, string)'     … and ×2 more
#
# `FakeEaGraphAuth` IMPLEMENTS the interface, so adding a member OBLIGES it to supply one. The two
# halves then deadlocked on the release critical path: the pin move could not compile without the
# adaptation, and the adaptation could not compile without the pin.
#
# A member is an OBLIGATION when an implementer OUTSIDE this repository would have to write it:
#   * on a public INTERFACE — it is public by default and carries NO body (no `=>`, no `{ … }`
#     block, an accessor list of bare `get;`/`set;`/`init;` only), and it is not `static` unless it
#     is also `abstract` (C# 11 static abstract). `virtual`, `sealed`, `const` and a plain `static`
#     member each carry a body by construction, so none of them obliges anybody;
#   * on a public ABSTRACT class that is not `sealed` — the member says `abstract` literally, which
#     is `CS0534` in an external subclass instead of `CS0535`. Same break, same declaration.
#
# 🚨 Supplying a DEFAULT IMPLEMENTATION is the automatic escape, and that is deliberate: it is the
# one change on the core side that genuinely keeps every implementer compiling, so the detector
# must be SILENT on it or it would tax the fix. #3446's `…Async` forwarders are exactly that shape
# — and their `=>` sits two lines BELOW the parameter list, which is why the classifier reads the
# whole declaration statement rather than the one line the member's name is on.

_OBLIGATION_BLOCKERS = frozenset({"virtual", "sealed", "const"})
# Everything a BARE accessor list may contain. Anything else in the braces is a body.
_ACCESSOR_TOKENS = frozenset({"get", "set", "init", "add", "remove",
                              "public", "private", "protected", "internal", "readonly"})


def _leading_modifiers(declaration: str) -> tuple[set[str], str]:
    """`static abstract T Parse(string s)` → ({"static", "abstract"}, "T Parse(string s)")."""
    tokens = declaration.split()
    modifiers: set[str] = set()
    while tokens and tokens[0] in MEMBER_MODIFIERS:
        modifiers.add(tokens.pop(0))
    return modifiers, " ".join(tokens)


def _code_without_literals(text: str) -> str:
    """`text` with COMMENT and string/char-literal content blanked out, everything else in place.

    🚨 Only braces that are CODE decide where a type's body is. Two shapes made the raw text lie
    about that, both of them valid C# a reviewer would call ordinary (#4449 review):

      * `public interface IMarker { /* marker */ }` — an empty inline body whose comment made the
        "one line WITH members" refusal fire, so a perfectly scannable type ended the whole scan.
      * a brace inside a literal on the declaration's own line (`$"{{"`, `'{'`, `@"a { b"`), which
        counts toward the brace balance and can read as a body opening where none does.

    Blanking preserves offsets, so `index`/`rindex` on the sanitized line still address the same
    columns as the raw one. It is deliberately LINE-local and used only where the type declaration's
    own body is classified: a comment or literal that runs past the line reads as "no code after
    here", which is the conservative direction — the scan then looks at the next line rather than
    inventing a body.
    """
    out: list[str] = []
    i = 0
    n = len(text)
    while i < n:
        ch = text[i]
        if ch == "/" and i + 1 < n and text[i + 1] == "/":
            break  # a line comment: nothing after it is code
        if ch == "/" and i + 1 < n and text[i + 1] == "*":
            end = text.find("*/", i + 2)
            if end == -1:
                break  # the comment runs past this line
            out.append(" " * (end + 2 - i))
            i = end + 2
            continue
        if ch in "\"'":
            # `@` makes a string VERBATIM (`""` is the escape, `\\` is not); `$` only interpolates.
            verbatim = False
            k = i - 1
            while k >= 0 and text[k] in "@$":
                verbatim = verbatim or text[k] == "@"
                k -= 1
            j = i + 1
            while j < n:
                c = text[j]
                if verbatim and ch == '"':
                    if c == '"':
                        if j + 1 < n and text[j + 1] == '"':
                            j += 2
                            continue
                        break
                    j += 1
                    continue
                if c == "\\":
                    j += 2
                    continue
                if c == ch:
                    break
                j += 1
            out.append(" " * (min(j, n - 1) - i + 1))
            i = j + 1
            continue
        out.append(ch)
        i += 1
    return "".join(out)


def _strip_comments(text: str) -> str:
    """`text` with every `//` and `/* */` comment removed — multi-line, and string/char-literal aware,
    so a `//` inside `"http://x"` is kept. Newlines are kept (a removed block comment leaves as many as
    it spanned) so line structure survives. Used for a record's positional parameter list (#8920)."""
    out: list[str] = []
    i, n = 0, len(text)
    while i < n:
        ch = text[i]
        if ch == "/" and i + 1 < n and text[i + 1] == "/":
            end = text.find("\n", i)
            i = n if end == -1 else end
            continue
        if ch == "/" and i + 1 < n and text[i + 1] == "*":
            end = text.find("*/", i + 2)
            stop = n if end == -1 else end + 2
            out.append(" " + "\n" * text.count("\n", i, stop))
            i = stop
            continue
        if ch in "\"'":
            verbatim = False
            k = i - 1
            while k >= 0 and text[k] in "@$":
                verbatim = verbatim or text[k] == "@"
                k -= 1
            j = i + 1
            while j < n:
                c = text[j]
                if verbatim and ch == '"':
                    if c == '"':
                        if j + 1 < n and text[j + 1] == '"':
                            j += 2
                            continue
                        break
                    j += 1
                    continue
                if c == "\\":
                    j += 2
                    continue
                if c == ch or c == "\n":
                    break
                j += 1
            out.append(text[i : j + 1])
            i = j + 1
            continue
        out.append(ch)
        i += 1
    return "".join(out)


def _brace_delta(text: str) -> int:
    return text.count("{") - text.count("}")


def _declaration_statement(lines: list[str], start: int, member_indent: int) -> str:
    """The member declaration at `lines[start]`, joined with its continuation lines and its body.

    Three shapes have to be visible to the classifier or it reads a default implementation as an
    obligation, which would fire the gate on the very fix it should reward:

      * a signature that WRAPS — #3446's forwarders put their `=>` two lines below the parameter
        list;
      * a block body whose `{` sits on the member's OWN column, one line down;
      * an accessor list spread over several lines, where `{ get; set; }` and `{ return …; }` are
        the difference between an obligation and an implementation and only the CONTENT says which.

    So once a brace opens the scan reads to its close, whatever the indentation; otherwise a
    continuation is a deeper-indented line, and the scan stops at the next line on the member's own
    column.
    """
    parts = [lines[start]]
    depth = _brace_delta(lines[start])
    for i in range(start + 1, min(start + 60, len(lines))):
        raw = lines[i]
        if depth > 0:  # inside a body or an accessor list — read it to its close
            parts.append(raw)
            depth += _brace_delta(raw)
            if depth <= 0:
                break
            continue
        stripped = raw.strip()
        if not stripped:
            break
        indent = _indent_width(raw[: len(raw) - len(raw.lstrip())])
        if indent > member_indent or (indent == member_indent and stripped.startswith("{")):
            parts.append(raw)
            depth += _brace_delta(raw)
            if depth > 0:
                continue
            joined = " ".join(parts)
            if stripped.endswith(";") and joined.count("(") <= joined.count(")"):
                break
            continue
        break
    return " ".join(p.strip() for p in parts)


def _has_implementation(statement: str) -> bool:
    """True when the declaration carries a body — an expression body, a block, or an accessor list
    that is more than bare `get;`/`set;`/`init;`.

    🚨 A bare accessor list is NOT a body. `int X { get; }` on an interface is abstract and obliges
    every implementer, so a naive "contains a brace" test would be wrong in the direction that
    matters: it would read an obligation as an implementation and report nothing. An EMPTY brace
    pair is the other way round — `void M() { }` is a default implementation, and an accessor list
    is never empty — so a braced section with no tokens at all counts as a body.
    """
    if "=>" in statement:
        return True
    at = statement.find("{")
    if at == -1:
        return False
    after = _skip_balanced(statement[at:], "{", "}")
    body = statement[at + 1 :] if after is None else statement[at + 1 : len(statement) - len(after) - 1]
    tokens = [t.casefold() for t in re.findall(r"[^\s;]+", body)]
    return not tokens or any(t not in _ACCESSOR_TOKENS for t in tokens)


# ─────────── (#3489a) the base list of a public interface — an obligation the member diff misses ───────────
#
# 🚨 `surface_additions` diffs member SETS per type, so `interface IFoo : IBar` gaining `IBar`
# is INVISIBLE to it — no member of IFoo changed. Every external implementer of `IFoo` must now
# supply `IBar`'s members and stops compiling with CS0535, exactly as if the members had been
# written into IFoo directly. Measured against the detector while building #3465 and found blank.
#
# The names are compared AS WRITTEN, deliberately. Resolving them would need a symbol table this
# gate does not have — and it is not needed: a base REPLACED (`: IBar` → `: IBaz`) obliges an
# implementer just as much as one added, so remove-plus-add reporting the add is correct rather
# than over-eager. Whitespace inside generic arguments is normalised so `IList<int>` and
# `IList< int >` are one name.


def _split_top_level(text: str, separator: str = ",") -> list[str]:
    """Split on `separator` at angle-bracket depth 0 — `IDict<K, V>, IFoo` is TWO items, not three."""
    out, depth, current = [], 0, []
    for ch in text:
        if ch == "<":
            depth += 1
        elif ch == ">":
            depth = max(0, depth - 1)
        if ch == separator and depth == 0:
            out.append("".join(current))
            current = []
        else:
            current.append(ch)
    out.append("".join(current))
    return [item.strip() for item in out if item.strip()]


def _base_list(statement: str, type_name: str) -> set[str]:
    """The base types written on a type declaration, as source text, normalised.

    `statement` is the declaration up to and including its `{` (or `;`). Returns an empty set when
    there is no base list — which is the common case and must not be confused with "not scanned":
    the DENOMINATOR published beside it is what tells those apart.
    """
    head = statement.split("{", 1)[0]
    at = head.find(type_name)
    if at == -1:
        return set()
    rest = head[at + len(type_name):]
    # Skip the type's own generic parameter list before looking for the `:`.
    rest = rest.lstrip()
    if rest.startswith("<"):
        depth = 0
        for i, ch in enumerate(rest):
            if ch == "<":
                depth += 1
            elif ch == ">":
                depth -= 1
                if depth == 0:
                    rest = rest[i + 1:]
                    break
        else:
            return set()
    rest = rest.lstrip()
    if not rest.startswith(":"):
        return set()
    rest = rest[1:]
    # A `where` clause introduces CONSTRAINTS, not bases. It can only follow the base list, and it
    # is a contextual keyword, so match it as a whole word at angle-depth 0.
    depth = 0
    for m in re.finditer(r"\bwhere\b", rest):
        depth = rest[: m.start()].count("<") - rest[: m.start()].count(">")
        if depth == 0:
            rest = rest[: m.start()]
            break
    return {re.sub(r"\s+", "", b) for b in _split_top_level(rest) if b}


def _strip_access_keywords(declaration: str) -> str:
    """Drop leading `protected`/`internal`/`private` so MEMBER_MODIFIERS-based helpers can read on.

    Used only by the #3489d protected-abstract scan; the public path never meets these keywords.
    """
    rest = declaration
    while True:
        head, _, tail = rest.partition(" ")
        if head in ("protected", "internal", "private"):
            rest = tail.lstrip()
            continue
        return rest


def _obliges_external_subclass(
    kind: str, type_is_abstract: bool, type_is_sealed: bool, declaration: str, statement: str
) -> bool:
    """(#3489d) A `protected abstract` member of a public abstract class — CS0534 outside, too.

    The public-member index deliberately holds only `public` members, so this shape appears in NO
    index and is therefore invisible as an addition. It is kept in its OWN index rather than folded
    into `members`, so `publicMembersAtBase` does not move and the REMOVAL half's numbers, floors
    and history stay comparable across this change.

    🚨 `private protected` is NOT this shape: it is assembly-and-derived, so nothing outside can
    subclass through it. `protected internal` IS — it is protected-OR-internal, so an external
    subclass still sees it.
    """
    if kind not in ("class", "record") or not type_is_abstract or type_is_sealed:
        return False
    # 🚨 `MEMBER_MODIFIERS` deliberately holds NO access keyword but `public` — the index it serves
    # is public-only, so `_leading_modifiers` stops dead at `protected` and answers `set()`. That
    # is correct for its own caller and useless here, and it is why the first draft of this scan
    # measured ZERO protected obligations across a tree that has six. Strip the access keywords
    # here, in this function, rather than widening a shared frozenset the public path also reads —
    # moving `publicMembersAtBase` to fix a blind spot in a separate index would be the cure
    # breaking the patient.
    access: set[str] = set()
    rest = declaration
    while True:
        head, _, tail = rest.partition(" ")
        if head in ("protected", "internal", "private"):
            access.add(head)
            rest = tail.lstrip()
            continue
        break
    if "protected" not in access:
        return False
    if "private" in access:
        return False  # `private protected` — assembly-and-derived; nothing outside can subclass it
    modifiers, after_modifiers = _leading_modifiers(rest)
    if NESTED_TYPE_RE.match(after_modifiers):
        return False
    if "abstract" not in modifiers:
        return False
    if modifiers & _OBLIGATION_BLOCKERS:
        return False
    return not _has_implementation(statement)


def _obliges_implementer(
    kind: str, type_is_abstract: bool, type_is_sealed: bool, declaration: str, statement: str
) -> bool:
    """Would an implementer OUTSIDE this repository have to write this member itself?"""
    modifiers, rest = _leading_modifiers(declaration)
    if NESTED_TYPE_RE.match(rest):
        return False  # a nested TYPE is not a member anybody has to implement
    if modifiers & _OBLIGATION_BLOCKERS:
        return False
    if kind == "interface":
        if "static" in modifiers and "abstract" not in modifiers:
            return False
        return not _has_implementation(statement)
    if kind in ("class", "record") and type_is_abstract and not type_is_sealed:
        # `CS0534` in an external subclass. The `abstract` keyword is written out, so there is
        # nothing to infer: a member without it has a body and obliges nobody.
        return "abstract" in modifiers
    return False


@dataclass
class FileSurface:
    """What ONE file contributes to the surface, bundled for the same reason `Surface` is.

    It was a 3-tuple until #3489 added two more scans; the dataclass is what stops the fourth and
    fifth from being dropped at one of the two call sites that read them.
    """

    members: Members
    obligations: Members
    interfaces: set[str]
    bases: Members
    protected_obligations: Members


def parse_members(path: str, text: str) -> FileSurface:
    """Public members per public TOP-LEVEL type in one file, keyed by the type's `Decl.key`.

    Body members sit exactly one indent level (4 columns) inside the type; a class/record/struct
    member must say `public`, an interface member is public unless it says otherwise, and every
    enum constant is public. The body ends at the closing brace on the type's own column.

    Returns five things about the same scan: the public member names; the subset of them that
    OBLIGE an outside implementer (`_obliges_implementer` — the tenth shape, #3465); the keys of
    the public interfaces found; each public interface's BASE LIST as written (#3489a — an
    obligation the member diff cannot see, because no member of the interface changed); and the
    `protected abstract` members of public abstract classes (#3489d — CS0534 in an external
    subclass, held apart from `members` so `publicMembersAtBase` does not move).

    The interface set is the DENOMINATOR: a run that reports no obligations because it located no
    interfaces has not checked, and "not checked" must never be spelled the same way as "clean".
    The two new scans get their own denominators for the same reason — see the report payload.
    """
    assembly = _assembly_of(path)
    text = _strip_bom(text)
    namespaces = [
        (m.start(), m.group("ns"), TOP_LEVEL_INDENT[m.group("form") or ""])
        for m in NAMESPACE_RE.finditer(text)
    ]
    lines = text.splitlines()
    line_starts: list[int] = []
    offset = 0
    for line in lines:
        line_starts.append(offset)
        offset += len(line) + 1
    out: dict[str, set[str]] = {}
    obligations: dict[str, set[str]] = {}
    interfaces: set[str] = set()
    bases: dict[str, set[str]] = {}
    protected_obligations: dict[str, set[str]] = {}
    for m in TYPE_RE.finditer(text):
        ns, expected = "", 0
        for start, candidate, indent in namespaces:
            if start < m.start():
                ns, expected = candidate, indent
            else:
                break
        type_indent = _indent_width(m.group("indent"))
        if type_indent != expected:
            continue
        key = Decl(assembly, ns, m.group("name")).key
        members = out.setdefault(key, set())
        declared = text[m.start() : m.end()]
        kind_match = TYPE_KIND_RE.search(declared)
        kind = kind_match.group(1) if kind_match else "class"
        type_modifiers = set(declared.split())
        type_is_abstract = "abstract" in type_modifiers
        type_is_sealed = "sealed" in type_modifiers
        if kind == "interface":
            interfaces.add(key)
        obliged = obligations.setdefault(key, set())
        # `import bisect` is not worth it for ~1500 files: locate the declaration's line linearly.
        line_no = next(i for i in range(len(lines) - 1, -1, -1) if line_starts[i] <= m.start())
        # The declaration STATEMENT runs to the body's `{` or to a `;` (positional record, delegate).
        #
        # 🚨 A body can OPEN AND CLOSE on the declaration line — `public interface IMarker { }`,
        # four of them in `src/` — and testing only for a TRAILING `{` walked straight past one.
        # The scan then kept reading forward and adopted the NEXT type's body, so every member of
        # that type was attributed to the marker: `NodeValidationContext`'s members were reported
        # as members of `IOwnerEnforcedNodeValidator`, where they are public-by-default and
        # OBLIGE an implementer — so adding one to the record fired the interface-addition gate
        # (#4449), while the record itself scanned as having no members at all, which is the same
        # mistake pointing the other way. The brace BALANCE of the line is what tells the two
        # apart: > 0 opens a body that stays open, == 0 with a brace present is a body that
        # already closed.
        statement_lines: list[str] = []
        body_open: int | None = None
        for i in range(line_no, min(line_no + 60, len(lines))):
            statement_lines.append(lines[i])
            stripped = lines[i].strip()
            # 🚨 Braces inside a COMMENT or a LITERAL are not braces (#4449 review): `{ /* marker */ }`
            # is an empty inline body, and `$"{{"` / `'{'` / `@"a { b"` open nothing at all.
            # `_code_without_literals` preserves offsets, so the column arithmetic below is unchanged.
            code = _code_without_literals(stripped)
            if _brace_delta(code) > 0:
                body_open = i
                break
            # 🚨 Only on the DECLARATION's own line. A balanced `{…}` on a CONTINUATION line is an
            # interpolated string or an attribute, never a body — `NodeTypeParkedException`'s base
            # call carries `$"NodeType '{path}' is PARKED …"` three lines below its declaration,
            # and treating that as a body would refuse a perfectly ordinary type.
            if i == line_no and "{" in code and "}" in code:
                inner = code[code.index("{") + 1 : code.rindex("}")]
                if inner.strip():
                    # 🚨 A body written entirely on one line, WITH members. Nothing here reads it,
                    # and reporting the type as memberless would spell "not checked" exactly like
                    # "clean" — the one thing this file refuses to do. Measured 2026-09-16: zero
                    # such types in core `src/`, so this refuses a shape nobody writes rather than
                    # guessing at one.
                    raise SystemExit(
                        f"{path}:{i + 1}: a public type declares its whole body on one line with "
                        f"members in it — `{stripped}`. The member scanner reads bodies line by "
                        "line, so it can neither see those members nor honestly report none. Put "
                        "the body on its own lines."
                    )
                break  # an EMPTY inline body: correctly scanned, and there is nothing to scan
            if stripped.endswith(";"):
                break
        statement = " ".join(s.strip() for s in statement_lines)
        if kind == "interface":
            # Recorded for EVERY public interface, including the ones with no base list — an empty
            # entry is "scanned and has none", which is what makes the denominator meaningful.
            bases[key] = _base_list(statement, m.group("name"))
        if kind == "record":
            # 🚨 Comments are not parameters (#8920): the lines are joined with spaces, so a `//`
            # comment between two parameters would otherwise end up inside the next one, and the
            # last word before a comma in it (`// Structured, per-source-file …`) read as a member.
            members.update(_positional_parameters(
                " ".join(s.strip() for s in _strip_comments("\n".join(statement_lines)).split("\n"))))
        if body_open is None:
            continue
        member_indent = type_indent + 4
        for i in range(body_open + 1, len(lines)):
            raw = lines[i]
            stripped = raw.strip()
            if not stripped:
                continue
            leading = raw[: len(raw) - len(raw.lstrip())]
            if _indent_width(leading) == type_indent and stripped.startswith("}"):
                break  # the type's closing brace
            if _indent_width(leading) != member_indent:
                continue
            declaration = _strip_leading_attributes(stripped)
            if declaration is None or not declaration:
                continue
            if kind == "enum":
                if declaration.startswith(("//", "/*", "*", "#", "}", "{")):
                    continue
                constant = re.match(r"([A-Za-z_]\w*)", declaration)
                if constant:
                    members.add(constant.group(1))
                continue
            if kind == "interface":
                if NON_PUBLIC_RE.match(declaration):
                    continue
            elif not re.match(r"public\b", declaration):
                # 🚨 #3489d: the public filter is where a `protected abstract` member of a public
                # abstract class disappeared. It must be classified BEFORE the `continue`, and it
                # must NOT be added to `members` — that index is public-only by contract, and the
                # removal half's floors and history are calibrated against its size.
                if _obliges_external_subclass(
                    kind, type_is_abstract, type_is_sealed, declaration,
                    _declaration_statement(lines, i, member_indent),
                ):
                    # `member_name` reads MEMBER_MODIFIERS too, so it gets the declaration with the
                    # access keywords already removed — otherwise it names the modifier, not the member.
                    protected_name = member_name(_strip_access_keywords(declaration))
                    if protected_name is not None:
                        protected_obligations.setdefault(key, set()).add(protected_name)
                continue
            name = member_name(declaration)
            if name is None:
                continue
            if name == m.group("name"):
                name = ".ctor"  # a constructor is spelled like its type; keep it distinct from a nested type
            members.add(name)
            if _obliges_implementer(
                kind, type_is_abstract, type_is_sealed, declaration,
                _declaration_statement(lines, i, member_indent),
            ):
                obliged.add(name)
    return FileSurface(out, obligations, interfaces, bases, protected_obligations)


def parse_forwards(text: str) -> set[str]:
    # 🚨 A COMMENTED-OUT forwarder must not count. FORWARD_RE is a plain regex over the file text,
    # so before this line `// [assembly: TypeForwardedTo(typeof(X))]` satisfied the gate — the exact
    # false-PASS shape this gate exists to prevent, and the likeliest way a forwarder gets disabled
    # during a refactor (comment first, delete later). Found by running the gate's own negative
    # control while fixing #2398: commenting the six new lines out left it GREEN, deleting them
    # turned it red, so "the forwarder is disabled" and "the forwarder is there" read identically.
    #
    # Line comments only. A forwarder buried in a /* ... */ block would still count; closing that
    # needs a real C# tokenizer rather than a regex, which is out of proportion for a CI script and
    # a far less likely way to disable one line. Truncating at `//` can also cut a string literal
    # containing a URL; harmless here, because the two regexes match declarations and assembly
    # attributes, neither of which lives inside a string.
    # 🚨 Strip line comments FIRST, then match over the whole text — not per line. Matching per
    # line silently defeated FORWARD_RE's `\s*`, so a forwarder wrapped across two lines did not
    # count, which is how a long type name is naturally written:
    #     [assembly: TypeForwardedTo(
    #         typeof(MeshWeaver.ContentCollections.Indexing.DocumentPaths))]
    # That is the same false-NEGATIVE class as the qualifier above: the gate demands a forwarder
    # that is already there, and the way out people find is the allow file. Comment stripping keeps
    # its own line granularity, so the #2398 negative control still holds — a commented-out
    # forwarder contributes nothing.
    stripped = "\n".join(line.split("//", 1)[0] for line in text.splitlines())
    return {m.group("type") for m in FORWARD_RE.finditer(stripped)}


# ─────────────────────────────── tree readers ───────────────────────────────


def _run(args: list[str]) -> str:
    return subprocess.run(args, check=True, capture_output=True, text=True).stdout


Members = dict[str, set[str]]


def _merge_members(into: Members, more: Members) -> None:
    for key, names in more.items():
        into.setdefault(key, set()).update(names)


@dataclass
class Surface:
    """One tree's public surface, as the three scans below produce it together.

    Bundled rather than returned as a widening tuple because every caller needs all of it and a
    positional fifth element is exactly how a new field gets dropped at one call site.
    """

    decls: dict[str, Decl]
    forwards: set[str]
    assemblies: set[str]
    members: Members
    obligations: Members
    interfaces: set[str]
    # #3489: two obligations the member diff cannot express. `bases` is per public interface and
    # is populated even when empty (an empty entry is "scanned, has none"); `protected_obligations`
    # is deliberately NOT merged into `members`.
    bases: Members
    protected_obligations: Members


def read_base_tree(base: str) -> Surface:
    # ONE `git cat-file --batch` for the whole base tree rather than a `git show` per file: the
    # scanned set is ~1500 files, and a subprocess each turns a 2-second gate into a 25-second one.
    wanted: list[tuple[str, str]] = []
    # `-z`, split on NUL: a plain listing C-quotes a non-ASCII path ("src/…\303\264….cs"), which
    # `_is_scanned` then skips — and a removal from that file would never reach the surface diff.
    for line in _run(["git", "ls-tree", "-r", "-z", base]).split("\0"):
        if not line:
            continue
        meta, _, path = line.partition("\t")
        if not _is_scanned(path):
            continue
        wanted.append((meta.split()[2], path))

    decls: dict[str, Decl] = {}
    forwards: set[str] = set()
    members: Members = {}
    obligations: Members = {}
    interfaces: set[str] = set()
    bases: Members = {}
    protected_obligations: Members = {}
    assemblies = {_assembly_of(path) for _, path in wanted}
    if not wanted:
        return Surface(decls, forwards, assemblies, members, obligations, interfaces,
                   bases, protected_obligations)

    proc = subprocess.run(
        ["git", "cat-file", "--batch"],
        input=("\n".join(oid for oid, _ in wanted) + "\n").encode(),
        check=True,
        capture_output=True,
    )
    blob = proc.stdout
    cursor = 0
    for _, path in wanted:
        header_end = blob.index(b"\n", cursor)
        size = int(blob[cursor:header_end].split()[2])
        body = blob[header_end + 1 : header_end + 1 + size]
        cursor = header_end + 1 + size + 1  # trailing newline after each object
        text = body.decode("utf-8", errors="replace")
        for d in parse_declarations(path, text):
            decls[d.key] = d
        file_surface = parse_members(path, text)
        _merge_members(members, file_surface.members)
        _merge_members(obligations, file_surface.obligations)
        interfaces |= file_surface.interfaces
        _merge_members(bases, file_surface.bases)
        _merge_members(protected_obligations, file_surface.protected_obligations)
        forwards |= {f"{_assembly_of(path)}:{t}" for t in parse_forwards(text)}
    return Surface(decls, forwards, assemblies, members, obligations, interfaces,
                   bases, protected_obligations)


def read_work_tree(root: Path) -> Surface:
    decls: dict[str, Decl] = {}
    forwards: set[str] = set()
    assemblies: set[str] = set()
    members: Members = {}
    obligations: Members = {}
    interfaces: set[str] = set()
    bases: Members = {}
    protected_obligations: Members = {}
    for file in sorted((root / "src").rglob("*.cs")):
        path = file.relative_to(root).as_posix()
        if not _is_scanned(path):
            continue
        text = file.read_text(encoding="utf-8", errors="replace")
        assemblies.add(_assembly_of(path))
        for d in parse_declarations(path, text):
            decls[d.key] = d
        file_surface = parse_members(path, text)
        _merge_members(members, file_surface.members)
        _merge_members(obligations, file_surface.obligations)
        interfaces |= file_surface.interfaces
        _merge_members(bases, file_surface.bases)
        _merge_members(protected_obligations, file_surface.protected_obligations)
        forwards |= {f"{_assembly_of(path)}:{t}" for t in parse_forwards(text)}
    return Surface(decls, forwards, assemblies, members, obligations, interfaces,
                   bases, protected_obligations)


def read_sibling_tree(path: Path) -> dict[str, list[Decl]]:
    """Public top-level types declared under `<sibling>/src/`, indexed by SIMPLE NAME.

    Matching is by simple name — never full name — for the same reason `find_moves` uses it in
    this repo: a move that also renames the namespace is precisely the case that CANNOT be
    forwarded, so keying on the full name would hide the worst one. The destination's full name is
    printed instead, which makes the rename visible."""
    by_simple_name: dict[str, list[Decl]] = {}
    src = path / "src"
    if not src.is_dir():
        return by_simple_name
    for file in sorted(src.rglob("*.cs")):
        rel = file.relative_to(path).as_posix()
        if not _is_scanned(rel):
            continue
        text = file.read_text(encoding="utf-8", errors="replace")
        for d in parse_declarations(rel, text):
            by_simple_name.setdefault(d.name, []).append(d)
    return by_simple_name


# ─────────────────────────────── the check ───────────────────────────────


def _departure(
    key: str, old: Decl, siblings: dict[str, dict[str, list[Decl]]] | None
) -> tuple[str, str, bool]:
    """One departed type, resolved against the sibling checkouts if any were given."""
    elsewhere = [
        f"{label}/src/{d.assembly} ({d.full_name})"
        for label, index in sorted((siblings or {}).items())
        for d in index.get(old.name, [])
    ]
    if elsewhere:
        return (
            key,
            f"  {old.full_name}\n"
            f"      left     {old.assembly}  (still built here — so a module binds "
            f"{old.assembly}!{old.full_name})\n"
            f"      now in   {', '.join(sorted(elsewhere))}\n"
            f"      CROSS-REPO MOVE. A forwarder is usually impossible: it would have to live in\n"
            f"      src/{old.assembly} and reference an assembly this repo does not build.",
            False,
        )
    if siblings:
        return (
            key,
            f"  {old.full_name}\n"
            f"      left     {old.assembly}  (still built here — so a module binds "
            f"{old.assembly}!{old.full_name})\n"
            f"      in none of {', '.join(sorted(siblings))} — a PROVEN DELETION.",
            True,
        )
    return (
        key,
        f"  {old.full_name}\n"
        f"      left     {old.assembly}  (still built here — so a module binds "
        f"{old.assembly}!{old.full_name})\n"
        f"      now in   nothing under this repo's src/",
        False,
    )


def find_moves(
    before: dict[str, Decl],
    after: dict[str, Decl],
    forwards: set[str],
    head_assemblies: set[str] | None = None,
    siblings: dict[str, dict[str, list[Decl]]] | None = None,
) -> tuple[list[tuple[str, str]], set[str], list[tuple[str, str, bool]]]:
    """Returns ([(key, message)] failures, keys accounted for, [(key, message, is_deletion)]).

    The third list is the DEPARTURES (#2398): the type is gone from this repo's `src/` while the
    assembly it left is still built here. `is_deletion` is True only when `siblings` was supplied
    and the type is in none of them — i.e. the deletion is PROVEN rather than merely assumed.

    `siblings` maps a checkout label to that checkout's declarations by simple name; it is the ONLY
    thing that can tell a cross-repo move from a deletion, since inside this repo both are "the
    file is gone".

    The key is what `scripts/type-forwards.allow` names, so `check` can match an allow entry
    EXACTLY — a substring match on the message would let one entry silence a same-named type in a
    different assembly."""
    by_simple_name: dict[str, list[Decl]] = {}
    for d in after.values():
        by_simple_name.setdefault(d.name, []).append(d)

    failures: list[tuple[str, str]] = []
    moved: set[str] = set()
    departed: list[tuple[str, str, bool]] = []
    for key, old in sorted(before.items()):
        if key in after:
            continue
        if head_assemblies is not None and old.assembly not in head_assemblies:
            # The WHOLE assembly left this repo (the #2276 wave moves several to MeshWeaver.Plugins).
            # There is nowhere here to put a forwarder, and the assembly keeps its name and its
            # consumers wherever it is now built — so a same-simple-named type elsewhere in src/ is a
            # coincidence, not a move. Skipping this is what keeps the gate honest: without it, the
            # Blazor exit alone produces 15 false positives that would train people to allow-list.
            continue
        landed = [d for d in by_simple_name.get(old.name, []) if d.assembly != old.assembly]
        if not landed:
            # 🚨 #2398: this used to be a silent `continue`, and that is how the gate went green on
            # the seven types that left GitSync/Hosting for MeshWeaver.AI. Post-#2276, MeshWeaver.AI
            # is built in MeshWeaver.Plugins, so the move left NO landing site here and read as a
            # deletion — the one shape the gate treated as out of scope. It is reported now.
            departed.append(_departure(key, old, siblings))
            if not departed[-1][2]:
                moved.add(key)  # allow-listable, and the entry stays honest via the stale ratchet
            continue
        moved.add(key)
        # The old assembly forwards the ORIGINAL full name: binary-compatible. Accept the
        # unqualified `typeof(Foo)` spelling too — C# resolves it against that file's usings, and a
        # gate that only understood one of the two spellings would demand a forwarder that is
        # already there.
        if key in forwards or f"{old.assembly}:{old.name}" in forwards:
            continue
        destinations = ", ".join(sorted(f"{d.assembly} ({d.full_name})" for d in landed))
        renamed = all(d.full_name != old.full_name for d in landed)
        remedy = (
            f"      A forwarder cannot rename. Restore `namespace {old.namespace};` on the type in "
            f"its new assembly, then add the forwarder."
            if renamed
            else f"      Add to src/{old.assembly}: "
            f"[assembly: TypeForwardedTo(typeof({old.full_name}))]"
        )
        failures.append((
            key,
            f"  {old.full_name}\n"
            f"      left  {old.assembly}\n"
            f"      now in {destinations}\n"
            f"      No [assembly: TypeForwardedTo(typeof({old.full_name}))] in src/{old.assembly}, so "
            f"every module compiled\n"
            f"      against the old platform binds a TypeRef that no longer resolves (#2370).\n"
            f"{remedy}",
        ))
    return failures, moved, departed


def surface_removals(
    before: dict[str, Decl],
    after: dict[str, Decl],
    head_assemblies: set[str],
    members_before: Members | None = None,
    members_after: Members | None = None,
) -> list[dict]:
    """Every public TOP-LEVEL type declared under `src/` at BASE and no longer declared at HEAD,
    plus (`member-removed`) every public MEMBER a kept type declared at BASE and no longer does.

    This is the REPORT half of this script (`--surface-json`), and it is deliberately a WIDER set
    than the verdict `find_moves` returns. `find_moves` answers ONE question — "will a module
    already compiled against the old platform still BIND?" — and it correctly stays silent on the
    two cases where the answer is yes: a move that left a forwarder, and a whole assembly that
    left the repo (no forwarder is possible, and the assembly keeps its name wherever it is now
    built).

    `scripts/check-cross-repo-pair.py` asks a DIFFERENT question of the same diff: did the OTHER
    half of this change land first? Every category below can red a consuming repo's trunk while
    the binary contract is intact:

      * `moved` — a forwarder keeps the type IDENTITY, but the consumer's compile still needs the
        DESTINATION assembly referenced (`CS0012` otherwise). A `.csproj` in another repo does
        not update itself.
      * `departed` — gone from this repo's `src/` while the assembly it left is still built here.
        Post-#2276 this is what a move INTO a plugin repo looks like from in here, and it is
        MeshWeaver#2678 exactly: nine Graph view classes, allow-listed as "proven cross-repo
        moves nothing binds" — correct about binding, and the plugin repo's trunk went red for
        two hours anyway because the module that replaces them had not merged.
      * `assembly-left` — the carve-out wave. The biggest cross-repo pair there is, and the one
        `find_moves` skips hardest (537 types at once would train people to allow-list).

    So the allow file is NOT consulted here, and must not be: an entry there is a statement about
    BINARY compatibility ("no shipped module holds this TypeRef"), which says nothing at all about
    whether the consuming repo's source still compiles.
    """
    by_simple_name: dict[str, list[Decl]] = {}
    for d in after.values():
        by_simple_name.setdefault(d.name, []).append(d)

    removed: list[dict] = []
    for key, old in sorted(before.items()):
        if key in after:
            continue
        if old.assembly not in head_assemblies:
            category, landed = "assembly-left", []
        else:
            landed = [d for d in by_simple_name.get(old.name, []) if d.assembly != old.assembly]
            category = "moved" if landed else "departed"
        removed.append({
            "key": key,
            "assembly": old.assembly,
            "fullName": old.full_name,
            "category": category,
            "landedIn": sorted(f"{d.assembly} ({d.full_name})" for d in landed),
        })

    # The SIXTH shape (#3103, fired by #3137): a public member leaving a type that STAYS. Only kept
    # types are examined — a removed type's members went with it and are covered by its own entry.
    members_before = members_before or {}
    members_after = members_after or {}
    for key in sorted(members_before):
        if key not in before or key not in after:
            continue
        for name in sorted(members_before[key] - members_after.get(key, set())):
            removed.append({
                "key": f"{key}::{name}",
                "assembly": before[key].assembly,
                "fullName": f"{before[key].full_name}.{name}",
                "category": "member-removed",
                "landedIn": [],
            })
    return removed


def surface_additions(base_surface: Surface, head_surface: Surface) -> list[dict]:
    """Public surface declared at HEAD and not at BASE.

    Most of it is not a pair trigger — nothing downstream stops compiling because core grew — but it
    is worth reporting: an ADDED overload made a dependent's `<see cref>` ambiguous (`CS0419`, an
    error under -warnaserror) in the very incident that opened #2689, and only the dependent's own
    build (in ITS repository, when its platform-ref moves) can see that.

    🚨 THREE categories ARE triggers, and all three say the same thing in different grammar: an
    outside IMPLEMENTER must now write code it did not have to write, and **no forwarder on this
    side can help**, because a forwarder rescues a CALLER.

    | category | the change | the error outside |
    |---|---|---|
    | `implementer-obliging-added` (#3465) | a member added to a public interface with no default, or an `abstract` member added to a public abstract class | `CS0535` / `CS0534` |
    | `implementer-obliging-base-added` (#3489a) | a public interface gains a BASE interface | `CS0535`, for every member the new base carries |
    | `implementer-obliging-protected-added` (#3489d) | a `protected abstract` member added to a public abstract class | `CS0534` |

    The last two were measured against the #3465 detector and found INVISIBLE, with a working
    control in the same run — so each is a real blind spot rather than a broken probe. Neither can
    be expressed as a member diff: (a) changes no member of the interface at all, and (d) changes
    only members the public index does not hold by contract.

    `scripts/check-interface-addition.py` consumes all three.

    Anything added to a type that is itself NEW at HEAD is deliberately out of scope: nothing
    outside this repository can implement an interface that did not exist at the base. The type
    itself is reported once as `type-added` and its members are not enumerated at all — every
    member loop below tests `key in before`, and the two new shapes follow the same rule.
    """
    before, after = base_surface.decls, head_surface.decls
    members_before, members_after = base_surface.members, head_surface.members
    obligations_after = head_surface.obligations
    added: list[dict] = []
    for key, new in sorted(after.items()):
        if key not in before:
            added.append({"key": key, "assembly": new.assembly, "fullName": new.full_name,
                          "category": "type-added"})
    for key in sorted(members_after):
        if key not in before or key not in after:
            continue
        for name in sorted(members_after[key] - members_before.get(key, set())):
            obliging = name in obligations_after.get(key, set())
            added.append({
                "key": f"{key}::{name}",
                "assembly": after[key].assembly,
                "fullName": f"{after[key].full_name}.{name}",
                "category": "implementer-obliging-added" if obliging else "member-added",
            })
    # (#3489a) a base interface gained by an interface that existed at BASE.
    for key in sorted(head_surface.bases):
        if key not in before or key not in after:
            continue
        for base_name in sorted(head_surface.bases[key] - base_surface.bases.get(key, set())):
            added.append({
                "key": f"{key}:>{base_name}",
                "assembly": after[key].assembly,
                "fullName": f"{after[key].full_name} : {base_name}",
                "category": "implementer-obliging-base-added",
            })
    # (#3489d) a protected abstract member gained by a public abstract class that existed at BASE.
    for key in sorted(head_surface.protected_obligations):
        if key not in before or key not in after:
            continue
        gained = head_surface.protected_obligations[key] - base_surface.protected_obligations.get(key, set())
        for name in sorted(gained):
            added.append({
                "key": f"{key}::{name}",
                "assembly": after[key].assembly,
                "fullName": f"{after[key].full_name}.{name}",
                "category": "implementer-obliging-protected-added",
            })
    return added


def _no_resolver(number: int) -> dict:
    """The default resolver REFUSES rather than answering.

    A caller that forgot to hand one in gets UNRESOLVED — a red gate — never an allowance it
    never checked. There is deliberately no shape of this function that returns a permissive
    answer on missing input.
    """
    raise ta.AllowResolutionError(
        "no reference resolver was supplied to check(), so the pull request this allow entry "
        "names was never read"
    )


def check(
    root: Path,
    base: str,
    head: str | None = None,
    sibling_paths: list[str] | None = None,
    surface_json: str | None = None,
    resolve=_no_resolver,
    this_pr: int | None = None,
) -> int:
    base_surface = read_base_tree(base)
    head_surface = read_base_tree(head) if head else read_work_tree(root)
    before, members_before = base_surface.decls, base_surface.members
    after, members_after = head_surface.decls, head_surface.members
    forwards, head_assemblies = head_surface.forwards, head_surface.assemblies

    if surface_json is not None:
        # ── REPORT MODE, not a verdict ──────────────────────────────────────────────────────
        # Writes the machine-readable surface-removal set and ALWAYS returns 0. The forwarder
        # verdict is a separate question and is already a separate step in CI: mixing them would
        # make the pair gate red on a missing `TypeForwardedTo` and the forwarder gate red on an
        # unlanded counterpart, so neither error would say what it means.
        #
        # `publicTypesAtBase` is the CONTROL ARM the consumer asserts on. Every other field can
        # legitimately be empty on an ordinary pull request, so "no removals" and "the scan read
        # nothing" would otherwise be the same JSON — the green-on-zero-evidence shape.
        #
        # 🚨 The tenth shape gets its OWN two control arms, because `publicTypesAtBase` does not
        # constrain them: a parser that located every public type but stopped recognising the word
        # `interface` would report a healthy 1900 types and zero obligations forever. So
        # `publicInterfacesAtBase` and `implementerObligationsAtBase` are published beside it, and
        # check-interface-addition.py refuses a report where either has collapsed.
        payload = {
            "base": base,
            "head": head or "<working tree>",
            "publicTypesAtBase": len(before),
            "publicTypesAtHead": len(after),
            "publicMembersAtBase": sum(len(v) for v in members_before.values()),
            "publicMembersAtHead": sum(len(v) for v in members_after.values()),
            "publicInterfacesAtBase": len(base_surface.interfaces),
            "publicInterfacesAtHead": len(head_surface.interfaces),
            "implementerObligationsAtBase": sum(len(v) for v in base_surface.obligations.values()),
            "implementerObligationsAtHead": sum(len(v) for v in head_surface.obligations.values()),
            # 🚨 #3489's two shapes get their OWN denominators for the reason the tenth shape did:
            # `implementerObligationsAtBase` does not constrain either of them. A parser that found
            # every interface but stopped recognising a base list would report a healthy obligation
            # count and ZERO base edges forever — the same green-on-no-evidence shape, one level in.
            "interfaceBaseEdgesAtBase": sum(len(v) for v in base_surface.bases.values()),
            "interfaceBaseEdgesAtHead": sum(len(v) for v in head_surface.bases.values()),
            "protectedObligationsAtBase": sum(len(v) for v in base_surface.protected_obligations.values()),
            "protectedObligationsAtHead": sum(len(v) for v in head_surface.protected_obligations.values()),
            "removed": surface_removals(before, after, head_assemblies, members_before, members_after),
            "added": surface_additions(base_surface, head_surface),
        }
        Path(surface_json).write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
        print(
            f"Surface report written to {surface_json}: {payload['publicTypesAtBase']} public "
            f"top-level type(s) / {payload['publicMembersAtBase']} public member(s) under src/ at "
            f"{base}, {payload['publicTypesAtHead']} / {payload['publicMembersAtHead']} at "
            f"{payload['head']}; {len(payload['removed'])} removed, {len(payload['added'])} added."
        )
        print(
            f"  Denominator for the implementer shape: {payload['publicInterfacesAtBase']} public "
            f"interface(s) and {payload['implementerObligationsAtBase']} implementer obligation(s) "
            f"at {base}; {payload['publicInterfacesAtHead']} / "
            f"{payload['implementerObligationsAtHead']} at {payload['head']}."
        )
        print(
            f"  …and for #3489's two: {payload['interfaceBaseEdgesAtBase']} interface base edge(s) "
            f"and {payload['protectedObligationsAtBase']} protected-abstract obligation(s) at "
            f"{base}; {payload['interfaceBaseEdgesAtHead']} / "
            f"{payload['protectedObligationsAtHead']} at {payload['head']}."
        )
        for entry in payload["removed"][:40]:
            print(f"  [{entry['category']}] {entry['assembly']} :: {entry['fullName']}")
        if len(payload["removed"]) > 40:
            print(f"  … and {len(payload['removed']) - 40} more (all of them are in the JSON).")
        for entry in payload["added"][:40]:
            print(f"  [{entry['category']}] {entry['assembly']} :: {entry['fullName']}")
        if len(payload["added"]) > 40:
            print(f"  … and {len(payload['added']) - 40} more (all of them are in the JSON).")
        return 0

    # 🚨 #3422: an allow entry is TRANSITIONAL. It is in force only in the diff that ADDS it,
    # and the pull request it names must still be open — so it expires on merge by mechanism
    # rather than by a comment asking a future reader to delete the line. An entry the merge base
    # already carries is INERT: it permits nothing (so it cannot hide the next break) and fails
    # nothing (so it cannot red every other pull request in the fleet, which is what it did).
    judgements, landed = ta.judge(root, ALLOW_FILE, base, resolve, head=head, this_pr=this_pr)
    allow = ta.in_force(judgements)
    allow_failures = ta.failures(judgements)
    for line in ta.report(ALLOW_FILE, judgements, landed):
        print(line)

    siblings = {Path(p).resolve().name: read_sibling_tree(Path(p)) for p in (sibling_paths or [])}
    for label, index in siblings.items():
        print(f"Sibling checkout {label}: {sum(len(v) for v in index.values())} public types.")

    failures, moved, departed = find_moves(
        before, after, forwards, head_assemblies, siblings or None
    )

    unmatched = [key for key in allow if key not in moved]
    remaining = [message for key, message in failures if key not in allow]
    # A PROVEN deletion is reported and passes; anything else in this category fails, and the
    # allow file is the same escape hatch it is for a move.
    departures_failing = [
        (key, message) for key, message, is_deletion in departed if not is_deletion and key not in allow
    ]
    deletions = [message for _, message, is_deletion in departed if is_deletion]

    if deletions:
        print(
            f"\n{len(deletions)} public type(s) left src/ with no forwarder and were found in NONE of "
            f"the sibling checkouts given — a proven deletion, reported but not failed:\n"
        )
        print("\n\n".join(deletions))

    if not remaining and not unmatched and not departures_failing and not allow_failures:
        print(f"OK — no unguarded public-type move against {base}.")
        return 0

    if remaining:
        print(
            "\nA PUBLIC TYPE MOVED ASSEMBLIES WITHOUT A TYPE FORWARDER — binary-breaking for every\n"
            "module compiled against an earlier platform (#2370):\n"
        )
        print("\n\n".join(remaining))
        print(
            f"\nIf no shipped module can hold this TypeRef, record that in {ALLOW_FILE} with a reason.\n"
        )
    if departures_failing:
        print(
            f"\n{len(departures_failing)} PUBLIC TYPE(S) LEFT src/ WITH NO FORWARDER AND NO LANDING SITE\n"
            f"IN THIS REPO — verify they did not move to a sibling repo (#2398). Post-#2276 the\n"
            f"module assemblies are built in MeshWeaver.Plugins, so a move into one of them deletes\n"
            f"files here and adds none: indistinguishable from a deletion, and binary-breaking\n"
            f"either way for a module compiled against an earlier platform (#2370).\n"
        )
        print("\n\n".join(message for _, message in departures_failing))
        print(
            f"\nRe-run with --sibling <checkout> (e.g. ../MeshWeaver.Plugins) to say which of these\n"
            f"moved and which were deleted — a proven deletion is reported and passes. If no shipped\n"
            f"module can hold the TypeRef, record that in {ALLOW_FILE} with a reason.\n"
        )
    for key in sorted(unmatched):
        print(
            f"ALLOW ENTRY PERMITS NOTHING: {ALLOW_FILE} entry `{key}` is added by this diff, but\n"
            f"  nothing of that name moved in it. An entry that permits nothing hides the next\n"
            f"  break — delete the line, or make the move it was written for."
        )
    if allow_failures:
        print(
            f"\n{len(allow_failures)} UNUSABLE ALLOW ENTR(IES): the pull request each names is not "
            f"open,\n  or could not be read at all. An allow entry is transitional — see the "
            f"per-entry lines above,\n  and Doc/Architecture/TransitionalAllowEntries."
        )
    return 1


# ─────────────────────────────── self-test ───────────────────────────────
#
# Every FAILING case keeps a second file in the OLD assembly ("Keep"): an assembly with no files
# left at HEAD has left the repo, and the gate skips it deliberately (see find_moves).

AI_OPS_OLD = "namespace MeshWeaver.AI;\npublic class MeshOperations\n{\n}\n"
OPS_NEW_NS = "namespace MeshWeaver.Mesh;\npublic class MeshOperations\n{\n}\n"
AI_KEEP = "namespace MeshWeaver.AI;\npublic class MeshPlugin\n{\n}\n"
FOO_N = "namespace N;\npublic sealed record Foo(int X);\n"
FOO_GENERIC = "namespace N;\npublic sealed record class Foo<T> where T : notnull\n{\n}\n"
FOO_BLOCK_NS = "namespace N\n{\n    public record Foo(int X);\n}\n"
FOO_BLOCK_NS_BRACE = "namespace N {\n    public record Foo(int X);\n}\n"
FOO_BLOCK_NS_NESTED = (
    "namespace N\n{\n    public class Foo\n    {\n        public class Inner\n        {\n"
    "        }\n    }\n}\n"
)
INNER_MOVED = "namespace M;\npublic class Inner\n{\n}\n"
KEEP_A_BLOCK = "namespace N\n{\n    public class Keep\n    {\n    }\n}\n"
KEEP_A = "namespace N;\npublic class Keep\n{\n}\n"
DOC_KEEP = "namespace MeshWeaver.Documentation;\npublic class Doc\n{\n}\n"
BLAZOR_PORTAL_APP = "namespace MeshWeaver.Blazor.Infrastructure;\npublic class PortalApplication\n{\n}\n"
ASPNET_PORTAL_APP = "namespace MeshWeaver.Hosting.AspNetCore.Portal;\npublic class PortalApplication\n{\n}\n"
ASPNET_KEEP = "namespace MeshWeaver.Hosting.AspNetCore;\npublic class Other\n{\n}\n"
ENUM_E = "namespace N;\npublic enum E\n{\n    A,\n}\n"
DELEGATE_D = "namespace N;\npublic delegate void D(int x);\n"
# The #2398 seven, in miniature: the type keeps its simple name and CHANGES namespace, which is
# why the sibling lookup keys on the simple name and prints the destination's full name.
GITSYNC_SYNC_AREA = "namespace MeshWeaver.GitSync;\npublic static class AiContentSyncArea\n{\n}\n"
GITSYNC_KEEP = "namespace MeshWeaver.GitSync;\npublic class GitSyncPlugin\n{\n}\n"
AI_SYNC_AREA = "namespace MeshWeaver.AI;\npublic static class AiContentSyncArea\n{\n}\n"

# (label, base files, head files, should_pass[, sibling checkouts][, substrings the output must
# contain]). The last two are optional so the rows that predate --sibling stay as they were.
SELF_TESTS: list[tuple] = [
    (
        "the #2370 move: assembly AND namespace changed, no forwarder",
        {
            "src/MeshWeaver.AI/MeshOperations.cs": AI_OPS_OLD,
            "src/MeshWeaver.AI/MeshPlugin.cs": AI_KEEP,
        },
        {
            "src/MeshWeaver.Mesh.Operations/MeshOperations.cs": OPS_NEW_NS,
            "src/MeshWeaver.AI/MeshPlugin.cs": AI_KEEP,
        },
        False,
    ),
    (
        "the #2370 fix: original full name kept, forwarder left behind",
        {
            "src/MeshWeaver.AI/MeshOperations.cs": AI_OPS_OLD,
            "src/MeshWeaver.AI/MeshPlugin.cs": AI_KEEP,
        },
        {
            "src/MeshWeaver.Mesh.Operations/MeshOperations.cs": AI_OPS_OLD,
            "src/MeshWeaver.AI/MeshPlugin.cs": AI_KEEP,
            "src/MeshWeaver.AI/TypeForwards.cs":
                "[assembly: TypeForwardedTo(typeof(MeshWeaver.AI.MeshOperations))]\n",
        },
        True,
    ),
    (
        "the forwarder is FULLY QUALIFIED — same ExportedType row, must be accepted",
        {
            "src/MeshWeaver.AI/MeshOperations.cs": AI_OPS_OLD,
            "src/MeshWeaver.AI/MeshPlugin.cs": AI_KEEP,
        },
        {
            "src/MeshWeaver.Mesh.Operations/MeshOperations.cs": AI_OPS_OLD,
            "src/MeshWeaver.AI/MeshPlugin.cs": AI_KEEP,
            # No `using System.Runtime.CompilerServices;` — so the attribute is written out in
            # full, which the C# compiler accepts and emits identically. The gate refused exactly
            # this shape until the qualifier was made optional, demanding a forwarder that was
            # already there. Pinned so a narrowing of FORWARD_RE cannot quietly bring that back.
            "src/MeshWeaver.AI/TypeForwards.cs":
                "[assembly: System.Runtime.CompilerServices.TypeForwardedTo(\n"
                "    typeof(MeshWeaver.AI.MeshOperations))]\n",
        },
        True,
    ),
    (
        "assembly move only (namespace unchanged), but the forwarder is missing",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {"src/B/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        False,
    ),
    (
        "assembly move only, forwarder present",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {
            "src/B/Foo.cs": FOO_N,
            "src/A/Keep.cs": KEEP_A,
            "src/A/Fwd.cs": "[assembly: TypeForwardedTo(typeof(N.Foo))]\n",
        },
        True,
    ),
    (
        "an UNQUALIFIED forwarder counts — `typeof(Foo)` resolves through the file's usings",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {
            "src/B/Foo.cs": FOO_N,
            "src/A/Keep.cs": KEEP_A,
            "src/A/Fwd.cs": "using N;\n[assembly: TypeForwardedTo(typeof(Foo))]\n",
        },
        True,
    ),
    (
        # The gate's own negative control found this hole (#2398): commenting the forwarders out
        # left the gate GREEN, so a disabled forwarder and a present one read the same.
        "a COMMENTED-OUT forwarder does not count",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {
            "src/B/Foo.cs": FOO_N,
            "src/A/Keep.cs": KEEP_A,
            "src/A/Fwd.cs": "// [assembly: TypeForwardedTo(typeof(N.Foo))]\n",
        },
        False,
    ),
    (
        "...nor one left behind mid-line in a note about its removal",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {
            "src/B/Foo.cs": FOO_N,
            "src/A/Keep.cs": KEEP_A,
            "src/A/Fwd.cs": "// dropped in #9999: [assembly: TypeForwardedTo(typeof(N.Foo))]\n",
        },
        False,
    ),
    (
        # ...but a REAL forwarder carrying a trailing comment is still a forwarder. Without this
        # row, "strip everything after //" would look correct while silencing live forwarders.
        "a forwarder followed by an explanatory comment still counts",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {
            "src/B/Foo.cs": FOO_N,
            "src/A/Keep.cs": KEEP_A,
            "src/A/Fwd.cs": "[assembly: TypeForwardedTo(typeof(N.Foo))]  // moved in #1234\n",
        },
        True,
    ),
    (
        "a forwarder in the WRONG assembly does not count",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {
            "src/B/Foo.cs": FOO_N,
            "src/A/Keep.cs": KEEP_A,
            "src/C/Fwd.cs": "[assembly: TypeForwardedTo(typeof(N.Foo))]\n",
        },
        False,
    ),
    (
        "a forwarder for a DIFFERENT full name does not count (a forwarder cannot rename)",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {
            "src/B/Foo.cs": "namespace M;\npublic class Foo\n{\n}\n",
            "src/A/Keep.cs": KEEP_A,
            "src/A/Fwd.cs": "[assembly: TypeForwardedTo(typeof(M.Foo))]\n",
        },
        False,
    ),
    (
        # 🚨 POLICY CHANGE (#2398). This row used to assert `True` — "a deletion reads AS a
        # deletion in review". Post-#2276 it does not: a type moving into an assembly built in
        # MeshWeaver.Plugins deletes files here and adds none, so a cross-repo move and a deletion
        # are the SAME diff in this repo. The gate reports both and lets --sibling separate them.
        "a type gone from src/ while its assembly is still here is a DEPARTURE, not silence",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {"src/A/Keep.cs": KEEP_A},
        False,
    ),
    (
        # THE #2398 SHAPE, exactly: MeshWeaver.GitSync stays in core, AiContentSyncArea leaves it
        # for MeshWeaver.AI — which is built in MeshWeaver.Plugins, so there is no landing site
        # here. Before this change the gate hit `if not landed: continue` and printed OK.
        "the #2398 shape: a type leaves a core assembly for one built in a SIBLING repo",
        {
            "src/MeshWeaver.GitSync/AiContentSyncArea.cs": GITSYNC_SYNC_AREA,
            "src/MeshWeaver.GitSync/Keep.cs": GITSYNC_KEEP,
        },
        {"src/MeshWeaver.GitSync/Keep.cs": GITSYNC_KEEP},
        False,
    ),
    (
        "…and with --sibling it is named as a CROSS-REPO MOVE, with repo, assembly and new name",
        {
            "src/MeshWeaver.GitSync/AiContentSyncArea.cs": GITSYNC_SYNC_AREA,
            "src/MeshWeaver.GitSync/Keep.cs": GITSYNC_KEEP,
        },
        {"src/MeshWeaver.GitSync/Keep.cs": GITSYNC_KEEP},
        False,
        {"MeshWeaver.Plugins": {"src/MeshWeaver.AI/AiContentSyncArea.cs": AI_SYNC_AREA}},
        ("CROSS-REPO MOVE", "MeshWeaver.Plugins/src/MeshWeaver.AI", "MeshWeaver.AI.AiContentSyncArea"),
    ),
    (
        # The other half, and the reason --sibling can only RELAX: with the sibling in hand the
        # deletion is PROVEN, so the original scoping decision is restored — on evidence this time.
        "…while a departed type in NO sibling given is a proven deletion and passes",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {"src/A/Keep.cs": KEEP_A},
        True,
        {"MeshWeaver.Plugins": {"src/MeshWeaver.AI/Unrelated.cs": "namespace Q;\npublic class Unrelated\n{\n}\n"}},
    ),
    (
        # A sibling can only answer for types it declares. A same-named type in a sibling's OWN
        # source is what makes the move provable; one in its bin/obj output is not source at all.
        "a sibling's bin/obj output is not a landing site",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {"src/A/Keep.cs": KEEP_A},
        True,
        {"MeshWeaver.Plugins": {"src/B/obj/Generated/Foo.cs": FOO_N}},
    ),
    (
        # The whole-assembly-left skip still wins over the departure report: the assembly is not
        # built here any more, so there is no forwarder to demand and no departure to report.
        "an assembly that LEFT the repo produces no departures either",
        {
            "src/MeshWeaver.Blazor/Infrastructure/PortalApplication.cs": BLAZOR_PORTAL_APP,
            "src/MeshWeaver.Hosting.AspNetCore/Other.cs": ASPNET_KEEP,
        },
        {"src/MeshWeaver.Hosting.AspNetCore/Other.cs": ASPNET_KEEP},
        True,
    ),
    (
        # The Blazor exit (#2276) is exactly this, 15 times over. Without the whole-assembly-left
        # rule the gate reports every one and teaches people to allow-list.
        "an assembly LEAVES the repo while a same-named type exists elsewhere — must not fire",
        {
            "src/MeshWeaver.Blazor/Infrastructure/PortalApplication.cs": BLAZOR_PORTAL_APP,
            "src/MeshWeaver.Hosting.AspNetCore/Other.cs": ASPNET_KEEP,
        },
        {
            "src/MeshWeaver.Hosting.AspNetCore/Portal/PortalApplication.cs": ASPNET_PORTAL_APP,
            # Kept at HEAD so the row tests ONLY the whole-assembly-left rule. Dropping it made
            # `Other` depart from an assembly that is still here, which the departure report
            # (#2398) correctly fires on — a second finding that has nothing to do with Blazor.
            "src/MeshWeaver.Hosting.AspNetCore/Other.cs": ASPNET_KEEP,
        },
        True,
    ),
    (
        "...but a move out of an assembly that IS still here still fires",
        {
            "src/MeshWeaver.Blazor/Infrastructure/PortalApplication.cs": BLAZOR_PORTAL_APP,
            "src/MeshWeaver.Blazor/Keep.cs": "namespace MeshWeaver.Blazor;\npublic class Keep\n{\n}\n",
        },
        {
            "src/MeshWeaver.Blazor/Keep.cs": "namespace MeshWeaver.Blazor;\npublic class Keep\n{\n}\n",
            "src/MeshWeaver.Hosting.AspNetCore/Portal/PortalApplication.cs": ASPNET_PORTAL_APP,
        },
        False,
    ),
    (
        "moving a file WITHIN one assembly is not a move at all",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {"src/A/Sub/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        True,
    ),
    (
        "an INTERNAL type moving is not a binary contract",
        {"src/A/Foo.cs": "namespace N;\ninternal class Foo\n{\n}\n", "src/A/Keep.cs": KEEP_A},
        {"src/B/Foo.cs": "namespace M;\ninternal class Foo\n{\n}\n", "src/A/Keep.cs": KEEP_A},
        True,
    ),
    (
        "a NESTED public type is not independently bindable — indented, so out of scope",
        {
            "src/A/Foo.cs": "namespace N;\npublic class Foo\n{\n    public class Inner\n    {\n    }\n}\n",
            "src/A/Keep.cs": KEEP_A,
        },
        {
            "src/A/Foo.cs": FOO_N,
            "src/A/Keep.cs": KEEP_A,
            "src/B/Inner.cs": "namespace M;\npublic class Inner\n{\n}\n",
        },
        True,
    ),
    (
        "`public record class` / generics parse (they are the shapes that make a matcher lie)",
        {"src/A/Foo.cs": FOO_GENERIC, "src/A/Keep.cs": KEEP_A},
        {"src/B/Foo.cs": FOO_GENERIC, "src/A/Keep.cs": KEEP_A},
        False,
    ),
    (
        # 38 files under src/ still declare a block-scoped namespace, which indents every top-level
        # type by four. An earlier revision anchored the matcher at column 0 and skipped all of
        # them — covering less while still reporting green.
        "a block-scoped namespace indents its TOP-LEVEL types, and they are still in scope",
        {"src/A/Foo.cs": FOO_BLOCK_NS, "src/A/Keep.cs": KEEP_A_BLOCK},
        {"src/B/Foo.cs": FOO_BLOCK_NS, "src/A/Keep.cs": KEEP_A_BLOCK},
        False,
    ),
    (
        "…with the brace on the namespace's own line, too",
        {"src/A/Foo.cs": FOO_BLOCK_NS_BRACE, "src/A/Keep.cs": KEEP_A_BLOCK},
        {"src/B/Foo.cs": FOO_BLOCK_NS_BRACE, "src/A/Keep.cs": KEEP_A_BLOCK},
        False,
    ),
    (
        "…but a type NESTED inside a block-scoped namespace's type stays out of scope",
        {"src/A/Foo.cs": FOO_BLOCK_NS_NESTED, "src/A/Keep.cs": KEEP_A_BLOCK},
        {
            "src/A/Foo.cs": "namespace N\n{\n    public class Foo\n    {\n    }\n}\n",
            "src/A/Keep.cs": KEEP_A_BLOCK,
            "src/B/Inner.cs": INNER_MOVED,
        },
        True,
    ),
    (
        "an in-mesh doc sample is not compiled, so it is not a binary move",
        {
            "src/MeshWeaver.Documentation/Data/X/Source/Foo.cs": FOO_N,
            "src/MeshWeaver.Documentation/Doc.cs": DOC_KEEP,
        },
        {
            "src/MeshWeaver.Documentation/Data/Y/Source/Foo.cs": FOO_N,
            "src/MeshWeaver.Documentation/Doc.cs": DOC_KEEP,
        },
        True,
    ),
    (
        "a public enum is a type too",
        {"src/A/E.cs": ENUM_E, "src/A/Keep.cs": KEEP_A},
        {"src/B/E.cs": ENUM_E, "src/A/Keep.cs": KEEP_A},
        False,
    ),
    (
        "a public delegate is a type too",
        {"src/A/D.cs": DELEGATE_D, "src/A/Keep.cs": KEEP_A},
        {"src/B/D.cs": DELEGATE_D, "src/A/Keep.cs": KEEP_A},
        False,
    ),
]


# ── the REPORT mode's own cases (#2689) ─────────────────────────────────────────────────────
#
# `--surface-json` feeds a REQUIRED gate, so its set has to be proven on both sides: every
# category it must report, and — just as important — the ordinary diffs it must stay SILENT on,
# because a reporter that fires on everything makes the pair gate a tax rather than a gate.
#
# (label, base files, head files, expected category per removed key)
# MeshWeaver#3137 (e4ab72222), trimmed to the lines that matter and otherwise VERBATIM: a class with
# a primary constructor (its parameters are NOT public members), XML doc comments, two public static
# readonly fields that the diff deletes, a public const and two public methods that stay, and an
# `internal` init-only property the diff adds (not public surface either).
IRA_BEFORE = '''using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Resolves an <c>Authorization: Instance &lt;key&gt;</c> header to a registered instance.
/// </summary>
public sealed class InstanceRegistryAuthenticator(IMessageHub hub, ILogger<InstanceRegistryAuthenticator> logger)
{
    /// <summary>How long a resolved instance + grant is reused before re-reading the mesh.</summary>
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a DEFINITIVE "this key is unknown" is reused — far shorter than a positive.
    /// </summary>
    public static readonly TimeSpan NegativeCacheDuration = TimeSpan.FromSeconds(5);

    /// <summary>Retry-After (seconds) an endpoint advertises when resolution was UNAVAILABLE.</summary>
    public const int RetryAfterSeconds = 5;

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, AuthenticatedInstance? Result)> cache = new();

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    public void Invalidate(string keyHash)
    {
        if (!string.IsNullOrWhiteSpace(keyHash))
            cache.TryRemove(keyHash, out _);
    }

    internal Func<string, IObservable<NodeReadOutcome>>? ReadOverride { get; init; }

    public IObservable<InstanceAuthResult> AuthenticateOutcome(string? authorizationHeader)
    {
        return Observable.Return(InstanceAuthResult.Unavailable);
    }
}
'''
IRA_AFTER = '''using System.Reactive.Linq;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Resolves an <c>Authorization: Instance &lt;key&gt;</c> header to a registered instance.
///
/// <para>Registered as a mesh-scoped singleton; it holds no state of its own.</para>
/// </summary>
public sealed class InstanceRegistryAuthenticator(IMessageHub hub, ILogger<InstanceRegistryAuthenticator> logger)
{
    /// <summary>Retry-After (seconds) an endpoint advertises when resolution was UNAVAILABLE.</summary>
    public const int RetryAfterSeconds = 5;

    /// <summary>
    /// How long one leg may wait for the FIRST frame of its live listing or mirror.
    /// </summary>
    internal TimeSpan ReadBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <param name="keyHash">Ignored.</param>
    public void Invalidate(string keyHash)
    {
        // Intentionally empty — see the summary. There is no cache behind this class any more.
    }

    internal Func<string, IObservable<NodeReadOutcome>>? ReadOverride { get; init; }

    public IObservable<InstanceAuthResult> AuthenticateOutcome(string? authorizationHeader)
    {
        return Observable.Return(InstanceAuthResult.Unavailable);
    }
}
'''
IRA_KEY = "MeshWeaver.PluginCatalog:MeshWeaver.PluginCatalog.InstanceRegistryAuthenticator"
IRA_PATH = "src/MeshWeaver.PluginCatalog/InstanceRegistryAuthenticator.cs"

# The other member shapes, each the smallest text that exercises the parser on it.
MEMBERS_A = (
    "namespace N;\n"
    "public class Svc\n"
    "{\n"
    "    [Obsolete(\"use Run\")] public void Start() { }\n"
    "    public static IObservable<T> Run<T>(\n"
    "        Func<T> body) => Observable.Return(body());\n"
    "    public Dictionary<string, int> Counts { get; } = new();\n"
    "    public event EventHandler? Changed;\n"
    "    public string this[int i] => \"\";\n"
    "    public static implicit operator string(Svc s) => \"\";\n"
    "    public Svc() { }\n"
    "    public Svc(int seed) { }\n"
    "    public enum Kind { A, B }\n"
    "    internal void Hidden() { }\n"
    "    private int state;\n"
    "    public void Body()\n"
    "    {\n"
    "        public_looking_local_text();\n"
    "    }\n"
    "}\n"
)
MEMBERS_A_RENAMED = MEMBERS_A.replace("Start()", "Begin()")
MEMBERS_A_NARROWED = MEMBERS_A.replace("public event EventHandler? Changed;", "internal event EventHandler? Changed;")
MEMBERS_A_OVERLOAD_GONE = MEMBERS_A.replace("    public Svc(int seed) { }\n", "")
MEMBERS_A_BODY_CHANGED = MEMBERS_A.replace("public_looking_local_text();", "other();")
MEMBERS_A_GROWN = MEMBERS_A.replace("    internal void Hidden() { }\n", "    internal void Hidden() { }\n    public int Extra => 1;\n")
RECORD_XY = "namespace N;\npublic sealed record Point(int X,\n    [property: JsonPropertyName(\"y\")] int Y = 0) : Base(X);\n"
RECORD_XZ = "namespace N;\npublic sealed record Point(int X,\n    [property: JsonPropertyName(\"z\")] int Z = 0) : Base(X);\n"
RECORD_WITH_BODY = "namespace N;\npublic record Envelope(string Id)\n{\n    public string Kind { get; init; } = \"\";\n}\n"
RECORD_WITH_BODY_LESS = "namespace N;\npublic record Envelope(string Id)\n{\n}\n"
ENUM_ABC = "namespace N;\npublic enum Status\n{\n    /// <summary>a</summary>\n    Active,\n    [Obsolete] Paused = 2,\n    Done,\n}\n"
ENUM_AB = "namespace N;\npublic enum Status\n{\n    /// <summary>a</summary>\n    Active,\n    [Obsolete] Paused = 2,\n}\n"
IFACE_2 = "namespace N;\npublic interface IStore\n{\n    IObservable<int> Read(string path);\n    void Write(string path);\n    internal void Plumbing();\n}\n"
IFACE_1 = "namespace N;\npublic interface IStore\n{\n    IObservable<int> Read(string path);\n    internal void Plumbing();\n}\n"
BLOCK_NS_MEMBERS = "namespace N\n{\n    public class Old\n    {\n        public int Value { get; }\n        public void Go() { }\n    }\n}\n"
BLOCK_NS_MEMBERS_LESS = "namespace N\n{\n    public class Old\n    {\n        public int Value { get; }\n    }\n}\n"

# ── the TENTH shape (#3465): an addition that obliges an outside IMPLEMENTER ──
#
# #3446's own text in miniature. `Auth` starts with a `…Async` surface; the change adds the three
# reactive members (abstract → an obligation) and turns the old three into DEFAULT-IMPLEMENTED
# forwarders (→ not an obligation), with the `=>` two lines below the parameter list, exactly as it
# is written in `src/MeshWeaver.Mesh.Contract/IEaGraphAuth.cs`.
EA_BEFORE = (
    "namespace N;\n"
    "public interface IAuth\n"
    "{\n"
    "    bool IsConfigured { get; }\n"
    "}\n"
)
EA_AFTER = (
    "namespace N;\n"
    "public interface IAuth\n"
    "{\n"
    "    bool IsConfigured { get; }\n"
    "    /// <summary>The reactive member every implementer now has to write.</summary>\n"
    "    IObservable<bool> ExchangeAndStore(string code);\n"
    "    /// <summary>Deprecated forwarder — default-implemented, so it obliges nobody.</summary>\n"
    "    Task<bool> ExchangeAndStoreAsync(\n"
    "        string code, CancellationToken ct)\n"
    "        => ExchangeAndStore(code)\n"
    "            .ObserveCompletion(LateFault(nameof(ExchangeAndStoreAsync)), ct);\n"
    "}\n"
)
# The same addition, given a default implementation. THE GATE MUST BE SILENT: a default interface
# member keeps every implementer compiling, so it is the fix, not the defect.
EA_AFTER_DEFAULTED = (
    "namespace N;\n"
    "public interface IAuth\n"
    "{\n"
    "    bool IsConfigured { get; }\n"
    "    IObservable<bool> ExchangeAndStore(string code) => Observable.Return(false);\n"
    "}\n"
)
IFACE_SHAPES = (
    "namespace N;\n"
    "public interface IStore\n"
    "{\n"
    "    int Existing { get; }\n"
    "}\n"
)
IFACE_SHAPES_GROWN = (
    "namespace N;\n"
    "public interface IStore\n"
    "{\n"
    "    int Existing { get; }\n"
    "    int Bare { get; }\n"                            # abstract accessor list -> obliges
    "    int Defaulted => 1;\n"                          # expression body        -> does not
    "    string Blocked(int i)\n"                        # block body on the next line
    "    {\n"
    "        return i.ToString();\n"
    "    }\n"
    "    static string Helper() => \"\";\n"              # static with a body     -> does not
    "    static abstract IStore Parse(string s);\n"      # static abstract        -> obliges
    "    virtual void Hook() { }\n"                      # virtual                -> does not
    "    event EventHandler? Changed;\n"                 # abstract event         -> obliges
    "    internal void Plumbing();\n"                    # not public surface at all
    "    public enum Kind { A }\n"                       # a nested TYPE          -> does not
    "}\n"
)
ABSTRACT_BASE = (
    "namespace N;\n"
    "public abstract class Handler\n"
    "{\n"
    "    public abstract void Handle();\n"
    "}\n"
)
ABSTRACT_BASE_GROWN = (
    "namespace N;\n"
    "public abstract class Handler\n"
    "{\n"
    "    public abstract void Handle();\n"
    "    public abstract void HandleTwo();\n"            # CS0534 in an outside subclass -> obliges
    "    public virtual void Hook() { }\n"               # has a body                    -> does not
    "}\n"
)
# 🚨 The pair the classifier's brace-reading exists for: `{ get; set; }` and `{ return …; }` open
# identically and differ only in their CONTENT. Reading the declaration LINE alone said "abstract"
# for both — which called a default implementation an obligation and fired the gate on the fix.
IFACE_SPREAD = (
    "namespace N;\n"
    "public interface ISpread\n"
    "{\n"
    "    int Existing { get; }\n"
    "}\n"
)
IFACE_SPREAD_GROWN = (
    "namespace N;\n"
    "public interface ISpread\n"
    "{\n"
    "    int Existing { get; }\n"
    "    int Split\n"
    "    {\n"
    "        get;\n"
    "        set;\n"
    "    }\n"
    "    int Computed\n"
    "    {\n"
    "        get { return 1; }\n"
    "    }\n"
    "}\n"
)
# 🚨 A UTF-8 BOM sits before `namespace`, and `^namespace` does not match after one. 310 files
# under src/ carry a BOM; in 91 it precedes the namespace. Both consequences are silent, and both
# are here as fixtures because the fix is one `lstrip` that nothing else would notice going away.
BOM_BLOCK_NS = "\ufeffnamespace N\n{\n    public class Btn\n    {\n        public int A { get; }\n    }\n}\n"
BOM_FILE_NS = "\ufeffnamespace N;\npublic class Cfg\n{\n    public int A { get; }\n}\n"
SEALED_CLASS = "namespace N;\npublic sealed class Box\n{\n    public int A { get; }\n}\n"
SEALED_CLASS_GROWN = (
    "namespace N;\npublic sealed class Box\n{\n    public int A { get; }\n    public int B { get; }\n}\n"
)

# ─────────────── #3489a: an interface's BASE LIST — the member diff cannot see it ───────────────
IFACE_NO_BASE = (
    "namespace N;\n"
    "public interface IStore\n"
    "{\n"
    "    int Existing { get; }\n"
    "}\n"
)
IFACE_GAINS_BASE = (
    "namespace N;\n"
    "public interface IStore : IDisposable\n"           # every implementer must now supply Dispose
    "{\n"
    "    int Existing { get; }\n"                       # …and NO member of IStore changed
    "}\n"
)
IFACE_SWAPS_BASE = (
    "namespace N;\n"
    "public interface IStore : IAsyncDisposable\n"      # a REPLACED base obliges just as much
    "{\n"
    "    int Existing { get; }\n"
    "}\n"
)
# 🚨 The three shapes that must NOT read as a base: a generic parameter list before the `:`, a
# `where` constraint after the base list, and whitespace inside a generic argument.
IFACE_GENERIC_CONSTRAINED = (
    "namespace N;\n"
    "public interface IBox<T> : IReadOnly<T> where T : class, new()\n"
    "{\n"
    "    T Value { get; }\n"
    "}\n"
)
IFACE_GENERIC_CONSTRAINED_SPACED = (
    "namespace N;\n"
    "public interface IBox<T> : IReadOnly< T > where T : class, new()\n"
    "{\n"
    "    T Value { get; }\n"
    "}\n"
)
IFACE_GENERIC_CONSTRAINED_GROWN = (
    "namespace N;\n"
    "public interface IBox<T> : IReadOnly<T>, IDisposable where T : class, new()\n"
    "{\n"
    "    T Value { get; }\n"
    "}\n"
)

# ─────────────── #3489d: `protected abstract` on a public abstract class ───────────────
PROT_BASE = (
    "namespace N;\n"
    "public abstract class Handler\n"
    "{\n"
    "    public abstract void Handle();\n"
    "}\n"
)
PROT_GROWN = (
    "namespace N;\n"
    "public abstract class Handler\n"
    "{\n"
    "    public abstract void Handle();\n"
    "    protected abstract int Slot();\n"              # CS0534 outside          -> obliges
    "    protected internal abstract int Both();\n"     # protected-OR-internal   -> obliges
    "    private protected abstract int Hidden();\n"    # assembly-and-derived    -> does NOT
    "    protected virtual int Hook() => 1;\n"          # has a body              -> does NOT
    "    protected int Field;\n"                        # not abstract            -> does NOT
    "}\n"
)
PROT_CONCRETE = (
    "namespace N;\n"
    "public class Concrete\n"                           # not abstract: `protected abstract` cannot
    "{\n"                                               # compile here, and nothing may be reported
    "    public void Handle() { }\n"
    "}\n"
)
PROT_CONCRETE_GROWN = (
    "namespace N;\n"
    "public class Concrete\n"
    "{\n"
    "    public void Handle() { }\n"
    "    protected abstract int Slot();\n"
    "}\n"
)
INTERNAL_ABSTRACT = (
    "namespace N;\n"
    "internal abstract class Plumbing\n"                # not public: out of scope entirely
    "{\n"
    "    protected abstract int Slot();\n"
    "}\n"
)
INTERNAL_ABSTRACT_GROWN = (
    "namespace N;\n"
    "internal abstract class Plumbing\n"
    "{\n"
    "    protected abstract int Slot();\n"
    "    protected abstract int Second();\n"
    "}\n"
)


SURFACE_TESTS: list[tuple] = [
    (
        # MeshWeaver#2678, in miniature: the nine Graph view classes left for a plugin module.
        "a DEPARTURE (the #2678 shape) is reported — the trigger the pair gate exists for",
        {
            "src/MeshWeaver.GitSync/AiContentSyncArea.cs": GITSYNC_SYNC_AREA,
            "src/MeshWeaver.GitSync/Keep.cs": GITSYNC_KEEP,
        },
        {"src/MeshWeaver.GitSync/Keep.cs": GITSYNC_KEEP},
        {"MeshWeaver.GitSync:MeshWeaver.GitSync.AiContentSyncArea": "departed"},
    ),
    (
        # 🚨 The forwarder gate is SILENT on this one (it is binary-safe), and the pair gate must
        # NOT be: a consumer in another repo now needs the DESTINATION assembly referenced in its
        # own .csproj or it fails CS0012. Same diff, two different questions.
        "a forwarded MOVE is still reported — a forwarder keeps identity, not the consumer's refs",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {
            "src/B/Foo.cs": FOO_N,
            "src/A/Keep.cs": KEEP_A,
            "src/A/Fwd.cs": "[assembly: TypeForwardedTo(typeof(N.Foo))]\n",
        },
        {"A:N.Foo": "moved"},
    ),
    (
        # 🚨 And so is the carve-out, which the forwarder gate skips HARDEST (537 types at once).
        # It is the largest cross-repo pair there is — #2941's Maps wave is exactly this shape.
        "a whole ASSEMBLY leaving the repo is reported — the carve-out is the biggest pair of all",
        {
            "src/MeshWeaver.Blazor/Infrastructure/PortalApplication.cs": BLAZOR_PORTAL_APP,
            "src/MeshWeaver.Hosting.AspNetCore/Other.cs": ASPNET_KEEP,
        },
        {"src/MeshWeaver.Hosting.AspNetCore/Other.cs": ASPNET_KEEP},
        {"MeshWeaver.Blazor:MeshWeaver.Blazor.Infrastructure.PortalApplication": "assembly-left"},
    ),
    (
        "moving a file WITHIN one assembly removes nothing — an ordinary PR must not be taxed",
        {"src/A/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {"src/A/Sub/Foo.cs": FOO_N, "src/A/Keep.cs": KEEP_A},
        {},
    ),
    (
        "an INTERNAL type leaving is not public surface, so it is not a pair",
        {"src/A/Foo.cs": "namespace N;\ninternal class Foo\n{\n}\n", "src/A/Keep.cs": KEEP_A},
        {"src/A/Keep.cs": KEEP_A},
        {},
    ),
    (
        "an in-mesh doc sample is content, not a compiled assembly — never a pair",
        {
            "src/MeshWeaver.Documentation/Data/X/Source/Foo.cs": FOO_N,
            "src/MeshWeaver.Documentation/Doc.cs": DOC_KEEP,
        },
        {"src/MeshWeaver.Documentation/Doc.cs": DOC_KEEP},
        {},
    ),
    (
        "adding public surface is not removing it",
        {"src/A/Keep.cs": KEEP_A},
        {"src/A/Keep.cs": KEEP_A, "src/A/Foo.cs": FOO_N},
        {},
        {"A:N.Foo": "type-added"},  # a NEW type is one addition; its members do not pile on
    ),
    # ── the SIXTH shape: a public MEMBER leaving a type that stays (#3103, fired by #3137) ──
    (
        "#3137 in its own words: two public static readonly fields deleted from a kept class are "
        "reported, the kept const/methods, the primary-constructor parameters and the new "
        "internal property are not",
        {IRA_PATH: IRA_BEFORE},
        {IRA_PATH: IRA_AFTER},
        {f"{IRA_KEY}::CacheDuration": "member-removed",
         f"{IRA_KEY}::NegativeCacheDuration": "member-removed"},
        {},
    ),
    (
        "a RENAMED public method is a removal (plus an addition) — the old name no longer binds",
        {"src/A/Svc.cs": MEMBERS_A},
        {"src/A/Svc.cs": MEMBERS_A_RENAMED},
        {"A:N.Svc::Start": "member-removed"},
        {"A:N.Svc::Begin": "member-added"},
    ),
    (
        "a public member made internal is a removal",
        {"src/A/Svc.cs": MEMBERS_A},
        {"src/A/Svc.cs": MEMBERS_A_NARROWED},
        {"A:N.Svc::Changed": "member-removed"},
        {},
    ),
    (
        "every member shape is indexed: generic method, property, event, indexer, operator, "
        "constructor, nested type — and none of them is removed by a body edit",
        {"src/A/Svc.cs": MEMBERS_A},
        {"src/A/Svc.cs": MEMBERS_A_BODY_CHANGED},
        {},
        {},
    ),
    (
        "removing ONE overload while the name still binds is below member granularity",
        {"src/A/Svc.cs": MEMBERS_A},
        {"src/A/Svc.cs": MEMBERS_A_OVERLOAD_GONE},
        {},
        {},
    ),
    (
        "adding a public member is reported as an addition, never as a removal",
        {"src/A/Svc.cs": MEMBERS_A},
        {"src/A/Svc.cs": MEMBERS_A_GROWN},
        {},
        {"A:N.Svc::Extra": "member-added"},
    ),
    (
        "a RENAMED positional record parameter is a removed public property",
        {"src/A/Point.cs": RECORD_XY},
        {"src/A/Point.cs": RECORD_XZ},
        {"A:N.Point::Y": "member-removed"},
        {"A:N.Point::Z": "member-added"},
    ),
    (
        "a record's positional parameters and its body members are both its surface",
        {"src/A/Env.cs": RECORD_WITH_BODY},
        {"src/A/Env.cs": RECORD_WITH_BODY_LESS},
        {"A:N.Envelope::Kind": "member-removed"},
        {},
    ),
    (
        "a removed ENUM constant is a removal — CS0117 exactly",
        {"src/A/Status.cs": ENUM_ABC},
        {"src/A/Status.cs": ENUM_AB},
        {"A:N.Status::Done": "member-removed"},
        {},
    ),
    (
        "an interface member is public without saying so; an `internal` one is not surface",
        {"src/A/IStore.cs": IFACE_2},
        {"src/A/IStore.cs": IFACE_1},
        {"A:N.IStore::Write": "member-removed"},
        {},
    ),
    (
        "block-scoped namespaces index members one level deeper",
        {"src/A/Old.cs": BLOCK_NS_MEMBERS},
        {"src/A/Old.cs": BLOCK_NS_MEMBERS_LESS},
        {"A:N.Old::Go": "member-removed"},
        {},
    ),
    (
        "a removed TYPE is reported once — its members do not pile on as member-removed",
        {"src/A/Svc.cs": MEMBERS_A, "src/A/Keep.cs": KEEP_A},
        {"src/A/Keep.cs": KEEP_A},
        {"A:N.Svc": "departed"},
        {},
    ),
    (
        "a member of an in-mesh doc sample is content, never surface",
        {"src/MeshWeaver.Documentation/Data/X/Source/Svc.cs": MEMBERS_A,
         "src/MeshWeaver.Documentation/Doc.cs": DOC_KEEP},
        {"src/MeshWeaver.Documentation/Data/X/Source/Svc.cs": MEMBERS_A_RENAMED,
         "src/MeshWeaver.Documentation/Doc.cs": DOC_KEEP},
        {},
        {},
    ),
    # ── the TENTH shape: an addition that obliges an outside IMPLEMENTER (#3465, from #3446) ──
    (
        "#3446 in its own words: the ABSTRACT addition obliges every implementer, and the "
        "forwarder it default-implements in the same diff — with its `=>` two lines below the "
        "parameter list — obliges nobody",
        {"src/A/IAuth.cs": EA_BEFORE},
        {"src/A/IAuth.cs": EA_AFTER},
        {},
        {"A:N.IAuth::ExchangeAndStore": "implementer-obliging-added",
         "A:N.IAuth::ExchangeAndStoreAsync": "member-added"},
    ),
    (
        "🚨 the same addition GIVEN a default implementation obliges nobody — the gate must never "
        "tax the one change that actually keeps implementers compiling",
        {"src/A/IAuth.cs": EA_BEFORE},
        {"src/A/IAuth.cs": EA_AFTER_DEFAULTED},
        {},
        {"A:N.IAuth::ExchangeAndStore": "member-added"},
    ),
    (
        "every interface member shape is classified: a bare `{ get; }` and an abstract event "
        "oblige, an expression body, a block body, a `static` helper, a `virtual` member and a "
        "nested type do not, `static abstract` does, and an `internal` one is not surface",
        {"src/A/IStore.cs": IFACE_SHAPES},
        {"src/A/IStore.cs": IFACE_SHAPES_GROWN},
        {},
        {"A:N.IStore::Bare": "implementer-obliging-added",
         "A:N.IStore::Changed": "implementer-obliging-added",
         "A:N.IStore::Parse": "implementer-obliging-added",
         "A:N.IStore::Defaulted": "member-added",
         "A:N.IStore::Blocked": "member-added",
         "A:N.IStore::Helper": "member-added",
         "A:N.IStore::Hook": "member-added",
         "A:N.IStore::Kind": "member-added"},
    ),
    (
        "an accessor list SPREAD over several lines still obliges, and one whose accessor has a "
        "body does not — the two open identically and only the content decides",
        {"src/A/ISpread.cs": IFACE_SPREAD},
        {"src/A/ISpread.cs": IFACE_SPREAD_GROWN},
        {},
        {"A:N.ISpread::Split": "implementer-obliging-added",
         "A:N.ISpread::Computed": "member-added"},
    ),
    (
        "an ABSTRACT member added to a public abstract class obliges too — CS0534 rather than "
        "CS0535, same break, same declaration; a virtual one does not",
        {"src/A/Handler.cs": ABSTRACT_BASE},
        {"src/A/Handler.cs": ABSTRACT_BASE_GROWN},
        {},
        {"A:N.Handler::HandleTwo": "implementer-obliging-added",
         "A:N.Handler::Hook": "member-added"},
    ),
    (
        "a member added to an ordinary sealed class obliges nobody — an ordinary PR is not taxed",
        {"src/A/Box.cs": SEALED_CLASS},
        {"src/A/Box.cs": SEALED_CLASS_GROWN},
        {},
        {"A:N.Box::B": "member-added"},
    ),
    (
        "a member of a BRAND-NEW interface obliges nobody: nothing outside this repo can implement "
        "a type that did not exist at the base",
        {"src/A/Keep.cs": KEEP_A},
        {"src/A/Keep.cs": KEEP_A, "src/A/IStore.cs": IFACE_SHAPES_GROWN},
        {},
        {"A:N.IStore": "type-added"},
    ),
    # ── the BOM, which hid 16 public types from this gate outright and miskeyed 128 more ──
    (
        "a BOM before a BLOCK-scoped namespace does not hide the type — without the strip its "
        "column-4 declaration reads as NESTED and the departure is reported as nothing at all",
        {"src/A/Btn.cs": BOM_BLOCK_NS, "src/A/Keep.cs": KEEP_A},
        {"src/A/Keep.cs": KEEP_A},
        {"A:N.Btn": "departed"},
        {},
    ),
    (
        "a BOM before a FILE-scoped namespace does not cost the type its NAMESPACE — the key is "
        "`A:N.Cfg`, and an allow entry written for the real full name has to match it",
        {"src/A/Cfg.cs": BOM_FILE_NS, "src/A/Keep.cs": KEEP_A},
        {"src/A/Keep.cs": KEEP_A},
        {"A:N.Cfg": "departed"},
        {},
    ),
]


def _index(files: dict[str, str]) -> Surface:
    """🚨 Returns a `Surface`, not a tuple. It WAS a 5-tuple, and #3489's two new indexes were
    silently dropped here while the production readers carried them — the harness would have
    scored a new mechanism green having never passed it in. Same reasoning as `Surface` itself."""
    decls: dict[str, Decl] = {}
    assemblies: set[str] = set()
    members: Members = {}
    obligations: Members = {}
    interfaces: set[str] = set()
    bases: Members = {}
    protected_obligations: Members = {}
    for path, text in files.items():
        if not _is_scanned(path):
            continue
        assemblies.add(_assembly_of(path))
        for d in parse_declarations(path, text):
            decls[d.key] = d
        file_surface = parse_members(path, text)
        _merge_members(members, file_surface.members)
        _merge_members(obligations, file_surface.obligations)
        interfaces |= file_surface.interfaces
        _merge_members(bases, file_surface.bases)
        _merge_members(protected_obligations, file_surface.protected_obligations)
    return Surface(decls, set(), assemblies, members, obligations, interfaces,
                   bases, protected_obligations)


# ─────── #4449: a marker interface whose body is `{ }` must not adopt the next type's ───────
#
# 🚨 The shape that produced this: `parse_members` located a type's body by testing for a TRAILING
# `{`, so `public interface IMarker { }` matched nothing and the scan kept reading forward until it
# found the NEXT type's brace. Every member of that type was then indexed under the MARKER — where
# members are public-by-default and oblige an implementer — so adding one property to
# `NodeValidationContext` reported `IOwnerEnforcedNodeValidator.PartitionOwnership` as an
# implementer-obliging addition and failed the gate on a member that is not on an interface at all.
# Measured 2026-09-16: four such empty inline bodies in core `src/`, and zero with members in them.
#
# The case below fails against the pre-fix parser with an EXTRA `A:N.IMarker::Added`
# (`implementer-obliging-added`) entry — a false positive that no author could have fixed on the
# code side, which is the direction that makes a gate untrustworthy rather than merely noisy.
MARKER_INLINE_BODY = (
    "namespace N;\n"
    "public interface IMarker { }\n"
    "\n"
    "public record Ctx\n"
    "{\n"
    "    public int Existing { get; init; }\n"
    "}\n"
)
MARKER_INLINE_BODY_NEXT_TYPE_GROWS = (
    "namespace N;\n"
    "public interface IMarker { }\n"
    "\n"
    "public record Ctx\n"
    "{\n"
    "    public int Existing { get; init; }\n"
    "    public int Added { get; init; }\n"
    "}\n"
)

# 🚨 #4449 (review): the same shape with a COMMENT in the body, and a brace inside a LITERAL on the
# declaration's own line. Both are ordinary C#; before `_code_without_literals` the first ended the
# whole scan with "declares its whole body on one line with members in it" (a false positive no
# author could fix on the code side) and the second could read a literal's brace as a body opening.
MARKER_COMMENTED_INLINE_BODY = (
    "namespace N;\n"
    "public interface IMarker { /* nothing to implement */ }\n"
    "\n"
    "public record Ctx\n"
    "{\n"
    "    public int Existing { get; init; }\n"
    "}\n"
)
MARKER_COMMENTED_INLINE_BODY_NEXT_TYPE_GROWS = MARKER_COMMENTED_INLINE_BODY.replace(
    "    public int Existing { get; init; }\n",
    "    public int Existing { get; init; }\n    public int Added { get; init; }\n",
)
BRACE_IN_LITERAL_DECLARATION = (
    "namespace N;\n"
    "public class Holder : Base($\"a {{ literal brace\")\n"
    "{\n"
    "    public int Existing { get; init; }\n"
    "}\n"
)
BRACE_IN_LITERAL_DECLARATION_GROWS = BRACE_IN_LITERAL_DECLARATION.replace(
    "    public int Existing { get; init; }\n",
    "    public int Existing { get; init; }\n    public int Added { get; init; }\n",
)

SURFACE_TESTS += [
    (
        "🚨 #4449: an EMPTY inline body (`interface IMarker { }`) does not adopt the next type's "
        "members — the addition belongs to the record, and obliges nobody",
        {"src/A/Ctx.cs": MARKER_INLINE_BODY, "src/A/Keep.cs": KEEP_A},
        {"src/A/Ctx.cs": MARKER_INLINE_BODY_NEXT_TYPE_GROWS, "src/A/Keep.cs": KEEP_A},
        {},
        {"A:N.Ctx::Added": "member-added"},
    ),
    (
        "🚨 #4449 review: an inline body holding only a COMMENT is EMPTY — the scan neither refuses "
        "the file nor adopts the next type's members",
        {"src/A/Ctx.cs": MARKER_COMMENTED_INLINE_BODY, "src/A/Keep.cs": KEEP_A},
        {"src/A/Ctx.cs": MARKER_COMMENTED_INLINE_BODY_NEXT_TYPE_GROWS, "src/A/Keep.cs": KEEP_A},
        {},
        {"A:N.Ctx::Added": "member-added"},
    ),
    (
        "🚨 #4449 review: a brace inside a LITERAL on the declaration's own line opens no body — "
        "the type's real body on the next line is still the one scanned",
        {"src/A/Holder.cs": BRACE_IN_LITERAL_DECLARATION, "src/A/Keep.cs": KEEP_A},
        {"src/A/Holder.cs": BRACE_IN_LITERAL_DECLARATION_GROWS, "src/A/Keep.cs": KEEP_A},
        {},
        {"A:N.Holder::Added": "member-added"},
    ),
]


# ─────────────── #8920: a comment inside a positional parameter list is not a parameter ───────────────
#
# 🚨 Measured on core main: `NodeCompilationResult` was indexed with the phantom members `Structured`
# and `table` — the last word before a comma in its parameter-list `//` comments — so rewording such a
# comment read as a public member leaving src/. The negative control is the base→head pair below:
# without the comment strip it reports `A:N.Res::Structured` / `::table` removed and `::Shaped` added.
RECORD_COMMENTED = (
    "namespace N;\npublic record Res(\n    string? Location,\n"
    "    // Structured, per-file diagnostics, kept in their native\n"
    "    // form (id, severity) so the GUI can mark each error at its table, row.\n"
    "    int Count = 0,\n    /* block, comment, Phantom */ string Url = \"http://x/y, z\", // tail, Trailer\n"
    "    long? Version = null);\n"
)
RECORD_COMMENTED_REWORDED = RECORD_COMMENTED.replace("// Structured,", "// Shaped,").replace("its table, row", "its spot")
SURFACE_TESTS += [
    (
        "#8920: rewording a comment inside a positional record's parameter list removes no member",
        {"src/A/Res.cs": RECORD_COMMENTED},
        {"src/A/Res.cs": RECORD_COMMENTED_REWORDED},
        {},
        {},
    ),
    (
        "#8920 control: a real positional parameter renamed beside the comments is still a removal",
        {"src/A/Res.cs": RECORD_COMMENTED},
        {"src/A/Res.cs": RECORD_COMMENTED.replace("int Count = 0", "int Total = 0")},
        {"A:N.Res::Count": "member-removed"},
        {"A:N.Res::Total": "member-added"},
    ),
]

# ─────────────── #3489: the two shapes measured blind against the #3465 detector ───────────────
#
# 🚨 Each of these was RUN against the tenth-shape detector before being written, WITH a working
# control in the same run (`public abstract void B();` reporting `implementer-obliging-added`), so
# a blank was a blind spot and not a broken probe. That is the only reason to add a mechanism.
SURFACE_TESTS += [
    (
        "🚨 #3489a: an interface GAINS A BASE — no member of it changed, and implementers break",
        {"src/A/IStore.cs": IFACE_NO_BASE, "src/A/Keep.cs": KEEP_A},
        {"src/A/IStore.cs": IFACE_GAINS_BASE, "src/A/Keep.cs": KEEP_A},
        {},
        {"A:N.IStore:>IDisposable": "implementer-obliging-base-added"},
    ),
    (
        # A base REPLACED obliges exactly as much as one added; remove-plus-add reporting the add
        # is the correct reading, not an over-report.
        "#3489a: a base REPLACED is reported through its addition",
        {"src/A/IStore.cs": IFACE_GAINS_BASE, "src/A/Keep.cs": KEEP_A},
        {"src/A/IStore.cs": IFACE_SWAPS_BASE, "src/A/Keep.cs": KEEP_A},
        {},
        {"A:N.IStore:>IAsyncDisposable": "implementer-obliging-base-added"},
    ),
    (
        "#3489a: an interface that is NEW at head obliges nobody — nothing outside implements it",
        {"src/A/Keep.cs": KEEP_A},
        {"src/A/IStore.cs": IFACE_GAINS_BASE, "src/A/Keep.cs": KEEP_A},
        {},
        # Only the type. A NEW type's members are not enumerated separately — `key not in before`
        # skips the member loop entirely — and the point of this case is the entry that is ABSENT:
        # no `implementer-obliging-base-added`, even though the new interface is written with a base.
        {"A:N.IStore": "type-added"},
    ),
    (
        # 🚨 `where T : class, new()` is a CONSTRAINT list. Read as bases it would report two
        # phantom obligations on every constrained generic interface in the tree — the shape that
        # makes a gate noisy enough to be bypassed.
        "#3489a: a `where` constraint is not a base, and a generic parameter list is not a `:`",
        {"src/A/IBox.cs": IFACE_GENERIC_CONSTRAINED, "src/A/Keep.cs": KEEP_A},
        {"src/A/IBox.cs": IFACE_GENERIC_CONSTRAINED_GROWN, "src/A/Keep.cs": KEEP_A},
        {},
        {"A:N.IBox:>IDisposable": "implementer-obliging-base-added"},
    ),
    (
        "#3489a: whitespace inside a generic argument is not a different base",
        {"src/A/IBox.cs": IFACE_GENERIC_CONSTRAINED, "src/A/Keep.cs": KEEP_A},
        {"src/A/IBox.cs": IFACE_GENERIC_CONSTRAINED_SPACED, "src/A/Keep.cs": KEEP_A},
        {},
        {},
    ),
    (
        "🚨 #3489d: `protected abstract` on a public abstract class — CS0534 outside, invisible before",
        {"src/A/Handler.cs": PROT_BASE, "src/A/Keep.cs": KEEP_A},
        {"src/A/Handler.cs": PROT_GROWN, "src/A/Keep.cs": KEEP_A},
        {},
        {
            "A:N.Handler::Slot": "implementer-obliging-protected-added",
            "A:N.Handler::Both": "implementer-obliging-protected-added",
        },
    ),
    (
        # `private protected` is assembly-and-derived: nothing outside can subclass through it.
        # It is inside PROT_GROWN above, and its absence from that case's expectation is the
        # assertion — this case exists so the boundary is also stated on its own.
        "#3489d: a non-abstract class cannot oblige anyone, whatever the diff says",
        {"src/A/Concrete.cs": PROT_CONCRETE, "src/A/Keep.cs": KEEP_A},
        {"src/A/Concrete.cs": PROT_CONCRETE_GROWN, "src/A/Keep.cs": KEEP_A},
        {},
        {},
    ),
    (
        "#3489d: an INTERNAL abstract class is out of scope — its members never reach the index",
        {"src/A/Plumbing.cs": INTERNAL_ABSTRACT, "src/A/Keep.cs": KEEP_A},
        {"src/A/Plumbing.cs": INTERNAL_ABSTRACT_GROWN, "src/A/Keep.cs": KEEP_A},
        {},
        {},
    ),
]


def surface_self_test() -> int:
    """Every case is (label, base files, head files, expected removals[, expected additions]).

    🚨 The additions arm is a DICT of key → category, not a set, because the tenth shape (#3465)
    lives entirely in the category: `implementer-obliging-added` and `member-added` are the same
    key, and a classifier that collapsed the first into the second would score identically against
    a set. That is the falsification the fixtures below are built to make possible.
    """
    failed = 0
    for entry in SURFACE_TESTS:
        label, base_files, head_files, expected = entry[:4]
        expected_added: dict[str, str] | None = entry[4] if len(entry) > 4 else None
        base_surface = _index(base_files)
        head_surface = _index(head_files)
        before, after = base_surface.decls, head_surface.decls
        got = {
            e["key"]: e["category"]
            for e in surface_removals(
                before, after, head_surface.assemblies, base_surface.members, head_surface.members
            )
        }
        got_added = {
            e["key"]: e["category"]
            for e in surface_additions(base_surface, head_surface)
        }
        if got != expected or (expected_added is not None and got_added != expected_added):
            failed += 1
            print(f"SURFACE SELF-TEST FAILED: {label}")
            print(f"  expected {expected}")
            print(f"  got      {got}")
            if expected_added is not None:
                print(f"  expected added {expected_added}")
                print(f"  got      added {got_added}")
        else:
            print(f"ok: {label}")
    return failed



# ─────────────────────── the transitional allowance, end to end ───────────────────────
#
# 🚨 These drive check() on a real repository rather than exercising the classifier in
# isolation, because the SCOPE half — "already in the merge base" — is a fact about history and
# cannot be expressed in a fixture of file contents. If check() ever stopped consulting
# transitional_allow, or went back to reading the allow file whole, the INERT case would go red
# and the LIVE case would go green: the guard cannot pass having checked nothing.

_WIDGET = "namespace N;\npublic class Widget\n{\n}\n"
_KEEP = "namespace N;\npublic class Keep\n{\n}\n"
_TF_ENTRY = "A:N.Widget  #3414 — nothing shipped can bind this TypeRef\n"


def allowance_self_test() -> tuple[int, int]:
    """Returns (failures, cases run). The COUNT is returned, never restated at the call site:
    a hard-coded total drifts the moment a case is added or removed, and a summary that
    misreports what ran is the same defect as a gate that reports on evidence it never read."""
    import contextlib
    import io
    import os
    import tempfile

    env = {**os.environ, "GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@t",
           "GIT_COMMITTER_NAME": "t", "GIT_COMMITTER_EMAIL": "t@t"}
    failed = 0
    ran = 0
    here = Path.cwd()

    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        (root / "src" / "A").mkdir(parents=True)
        (root / "scripts").mkdir()
        allow = root / ALLOW_FILE

        def g(*args: str) -> None:
            done = subprocess.run(["git", "-C", str(root), *args], capture_output=True,
                                  text=True, env=env)
            if done.returncode != 0:
                raise RuntimeError(f"git {' '.join(args)}: {done.stderr}")

        def rev() -> str:
            return subprocess.run(["git", "-C", str(root), "rev-parse", "HEAD"],
                                  capture_output=True, text=True).stdout.strip()

        def commit(message: str) -> str:
            g("add", "-A")
            g("commit", "-qm", message)
            return rev()

        def case(label: str, base: str, resolve, expected: int, this_pr: int | None = None) -> None:
            nonlocal failed, ran
            ran += 1
            buffer = io.StringIO()
            with contextlib.redirect_stdout(buffer):
                code = check(root, base, resolve=resolve, this_pr=this_pr)
            if code == expected:
                print(f"ok: {label}")
                return
            failed += 1
            print(f"SELF-TEST FAILED: {label}\n  expected exit {expected}, got {code}")
            print("  ---\n  " + buffer.getvalue().strip().replace("\n", "\n  "))

        try:
            os.chdir(root)
            g("init", "-q", "-b", "main")
            (root / "src" / "A" / "Widget.cs").write_text(_WIDGET, encoding="utf-8")
            (root / "src" / "A" / "Keep.cs").write_text(_KEEP, encoding="utf-8")
            allow.write_text("# header only\n", encoding="utf-8")
            base = commit("base")

            # The pull request moves a public type between assemblies with no forwarder.
            g("checkout", "-q", "-b", "the-move")
            (root / "src" / "B").mkdir()
            (root / "src" / "A" / "Widget.cs").unlink()
            (root / "src" / "B" / "Widget.cs").write_text(_WIDGET, encoding="utf-8")
            commit("move Widget to B")
            case("an unforwarded move with no allow entry FAILS", base,
                 ta._resolver(ta._state()), 1)

            allow.write_text("# header only\n" + _TF_ENTRY, encoding="utf-8")
            commit("declare the allowance")
            case("…with an entry naming an OPEN pull request it PASSES", base,
                 ta._resolver(ta._state()), 0)
            case("…naming a MERGED pull request it FAILS as stale", base,
                 ta._resolver(ta._state(merged=True, state="closed")), 1)
            case("…naming a CLOSED-unmerged pull request it FAILS", base,
                 ta._resolver(ta._state(state="closed")), 1)
            case("…naming an ISSUE it FAILS", base,
                 ta._resolver(ta._state(isPullRequest=False)), 1)
            case("…with an UNRESOLVABLE reference it FAILS rather than passing", base,
                 ta._raising("could not reach api.github.com"), 1)
            case("…naming a DIFFERENT pull request than the one under test it FAILS", base,
                 ta._resolver(ta._state()), 1, this_pr=3415)
            case("…and naming THIS pull request it PASSES", base,
                 ta._resolver(ta._state()), 0, this_pr=3414)

            # It merges. Every later pull request now carries the line in its merge base.
            g("checkout", "-q", "main")
            g("merge", "-q", "--no-ff", "-m", "merge the move", "the-move")
            merged = rev()

            # THE #3422 INCIDENT, in this gate's own currency.
            g("checkout", "-q", "-b", "somebody-else", merged)
            (root / "src" / "A" / "Other.cs").write_text(
                "namespace N;\npublic class Other\n{\n}\n", encoding="utf-8")
            commit("an unrelated change")
            case("a LATER pull request is NOT reddened by the landed entry", merged,
                 ta._raising("must not be called"), 0)

            # …and the landed entry allows NOTHING: the SAME key breaking again still fails.
            # Widget has to be back in A for `A:N.Widget` to be movable a second time, so that
            # restoration is committed first and becomes the merge base of the next move — the
            # landed entry sits in that base, exactly as it would on main.
            g("checkout", "-q", "-b", "restored", merged)
            (root / "src" / "B" / "Widget.cs").unlink()
            (root / "src" / "A" / "Widget.cs").write_text(_WIDGET, encoding="utf-8")
            restored = commit("Widget is back in A")
            g("checkout", "-q", "-b", "the-next-move", restored)
            (root / "src" / "A" / "Widget.cs").unlink()
            (root / "src" / "B" / "Widget.cs").write_text(_WIDGET, encoding="utf-8")
            commit("move Widget to B again")
            case("…and the landed entry does NOT hide the next unforwarded move of the SAME type",
                 restored, ta._raising("must not be called"), 1)
        finally:
            os.chdir(here)

    return failed, ran


def self_test() -> int:
    failed = 0
    for entry in SELF_TESTS:
        label, base_files, head_files, should_pass = entry[:4]
        sibling_files: dict[str, dict[str, str]] = entry[4] if len(entry) > 4 else {}
        expected_substrings: tuple[str, ...] = entry[5] if len(entry) > 5 else ()
        before: dict[str, Decl] = {}
        for path, text in base_files.items():
            if _is_scanned(path):
                for d in parse_declarations(path, text):
                    before[d.key] = d
        after: dict[str, Decl] = {}
        forwards: set[str] = set()
        head_assemblies: set[str] = set()
        for path, text in head_files.items():
            if not _is_scanned(path):
                continue
            head_assemblies.add(_assembly_of(path))
            for d in parse_declarations(path, text):
                after[d.key] = d
            forwards |= {f"{_assembly_of(path)}:{t}" for t in parse_forwards(text)}
        siblings: dict[str, dict[str, list[Decl]]] = {}
        for sibling_label, files in sibling_files.items():
            index: dict[str, list[Decl]] = {}
            for path, text in files.items():
                if not _is_scanned(path):
                    continue
                for d in parse_declarations(path, text):
                    index.setdefault(d.name, []).append(d)
            siblings[sibling_label] = index
        failures, _, departed = find_moves(
            before, after, forwards, head_assemblies, siblings or None
        )
        # A departure that is not a PROVEN deletion is a failure of the run, exactly as `check`
        # treats it — so `should_pass` means the same thing for both categories.
        reported = [m for _, m in failures] + [m for _, m, deleted in departed if not deleted]
        passed = not reported
        missing = [s for s in expected_substrings if not any(s in m for m in reported)]
        if passed != should_pass or missing:
            failed += 1
            print(f"SELF-TEST FAILED: {label}")
            if passed != should_pass:
                print(
                    f"  expected {'pass' if should_pass else 'FAIL'}, "
                    f"got {'pass' if passed else 'FAIL'}"
                )
            for s in missing:
                print(f"  output never mentioned {s!r}")
            for message in reported:
                print(message)
        else:
            print(f"ok: {label}")
    failed += surface_self_test()
    allowance_failures, allowance_cases = allowance_self_test()
    failed += allowance_failures
    if failed:
        print(f"\n{failed} self-test(s) failed — the gate cannot be trusted.")
        return 1
    print(f"\nAll {len(SELF_TESTS) + len(SURFACE_TESTS) + allowance_cases} self-tests passed "
          f"({len(SELF_TESTS)} forwarder verdict, {len(SURFACE_TESTS)} surface report, "
          f"{allowance_cases} transitional allowance).")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--base", help="commit-ish to compare against (e.g. origin/main)")
    ap.add_argument(
        "--head",
        help="commit-ish to check INSTEAD of the working tree — for replaying real history "
        "(e.g. --base b53aed0aa^1 --head b53aed0aa reproduces the #2370 break)",
    )
    ap.add_argument(
        "--sibling",
        action="append",
        default=[],
        metavar="CHECKOUT",
        help="path to a sibling repo checkout that builds platform assemblies (repeatable, e.g. "
        "../MeshWeaver.Plugins). Resolves a DEPARTED type — gone from this repo's src/ while the "
        "assembly it left is still built here — into a proven CROSS-REPO MOVE or a proven "
        "DELETION. It only ever relaxes the verdict, so omitting it is the conservative mode; CI "
        "omits it deliberately (see the module docstring).",
    )
    ap.add_argument(
        "--surface-json",
        metavar="PATH",
        help="REPORT mode (#2689): write the public top-level types this diff removed from src/ "
        "to PATH as JSON and exit 0 without judging forwarders. Consumed by "
        "scripts/check-cross-repo-pair.py, which asks a different question of the same set — "
        "did the other half of this cross-repo change land first?",
    )
    ap.add_argument(
        "--pr",
        type=int,
        default=None,
        help="the pull request under test. When given, an allow entry must name IT — an entry is "
        "transitional for ONE change, the one it travels with. A merge_group build has no single "
        "pull request, so it is omitted there and the weaker rule (the entry must name an OPEN "
        "pull request) applies; nothing reaches the queue without the pull_request run being green.",
    )
    ap.add_argument(
        "--repo",
        default=None,
        help="owner/name whose pull requests an allow entry may name "
        "(default: $GITHUB_REPOSITORY, else Systemorph/MeshWeaver)",
    )
    ap.add_argument("--self-test", action="store_true", help="prove the matcher is not vacuous")
    args = ap.parse_args()

    if args.self_test:
        return max(ta.self_test(), self_test())
    if not args.base:
        ap.error("--base is required unless --self-test is given")

    root = Path(
        subprocess.run(
            ["git", "rev-parse", "--show-toplevel"], check=True, capture_output=True, text=True
        ).stdout.strip()
    )
    for path in args.sibling:
        if not (Path(path) / "src").is_dir():
            # A typo'd sibling path would silently turn every cross-repo move into a "proven
            # deletion" — the flag's one dangerous failure mode, since it RELAXES the verdict.
            ap.error(f"--sibling {path}: no src/ directory there")
    return check(root, args.base, args.head, args.sibling, args.surface_json,
                 ta.resolver_from_env(args.repo), args.pr)


if __name__ == "__main__":
    sys.exit(main())
