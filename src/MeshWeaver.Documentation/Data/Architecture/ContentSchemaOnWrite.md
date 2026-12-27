---
Name: Content Is Validated Against Its Declared Shape On Write
Category: Architecture
Description: >-
  Typed node content that cannot bind to the content type its NodeType declares was stored verbatim
  and then read as absent on every consumer. The two shapes the write boundary now refuses, the
  narrow rule that keeps legitimate writers landing, and the three places this guard deliberately
  says nothing.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z"/><path d="M12 8v4"/><path d="M12 16h.01"/></svg>
---

# Content Is Validated Against Its Declared Shape On Write

**A write whose `MeshNode.Content` cannot bind to the content type its NodeType declares is refused
at the write boundary, naming the member and the type that member was declared as.** Storing it and
letting the failure surface at read time converts a caller's mistake into durable corruption that
nobody can attribute.

## What was measured

The control instance, 2026-09-17 ([#4601](https://github.com/Systemorph/MeshWeaver/issues/4601)).
A `patch` that put a JSON object into a member declared `public string?`:

```json
{"content": {"country": {"$type": "CountryReference", "id": "CH"},
             "industry": {"$type": "IndustryReference", "id": "MedicalTechnology"}}}
```

returned `Patched: … (v2 → v3)` and read back at v3 with both objects stored **verbatim**. Neither
`CountryReference` nor `IndustryReference` exists in any model — both names were invented for the
probe. The record then no longer deserialised as its declared type, so every reader's
`ContentAs<T>` answered `null`.

The same silence accepted a `Markdown` **create** whose text sat under a member named `markdown`,
which `MarkdownContent` does not declare. That node rendered as *"No content yet. Use the menu to
start editing."* over a full document from v1 — the read-side half is
[#4600](https://github.com/Systemorph/MeshWeaver/issues/4600).

## Why the write boundary, and not tolerance at the reader

The read seams are already as tolerant as they can be, and that is the right posture there:
[`ContentAs<T>`](/Doc/Architecture/CqrsAndContentAccess) recovers a degraded `JsonElement`, and
`IMeshContentTypeRegistry.TryRecoverForNodeType` resolves a content type the reading hub never
registered ([Content-Type Registration](/Doc/Architecture/ContentTypeRegistration)). Neither can
invent data that was never stored in a shape anything can read.

Tolerance is the wrong posture for a NEW write. The caller who sent the payload is the one who can
fix it, in one retry, right now. Discovering it months later means finding the producer from a page
that renders empty — which is what the read-side placeholder made impossible to even notice.

## The two shapes that are refused

`ContentSchemaValidator` (`src/MeshWeaver.Graph/Security/`) runs in the Create and Update validation
chains, beside [`ContentDiscriminatorValidator`](/Doc/Architecture/ContentTypeRegistration).

| Shape | Why it cannot be caught any other way |
|---|---|
| A member whose value contradicts its declared type — an object into a `string?`, a string into an `int` | `System.Text.Json` throws, but the wire converter deliberately **preserves the raw JSON** rather than faulting the read (a throw wedges the grain), so the payload reaches the store intact |
| Content **none** of whose members the declared type knows | `UnmappedMemberHandling.Skip` makes this bind *cleanly* to an instance carrying none of the authored data — no exception exists to catch |

The refusal names the member and the declared type, and is worded in the caller's language
(`content.schema.memberTypeMismatch`, `content.schema.noDeclaredMember` — see
[Localization](/Doc/Architecture/Localization)).

## 🚨 The narrow rule, and why it is narrow

Two deliberate limits keep this from becoming a schema-strictness change that breaks writers who
were never the problem:

- **A bind failure is refused only when `JsonException.Path` names a MEMBER** (`$.country`), never
  when it blames the document as a whole (`$`). A missing `required` member is the ordinary
  partial-content shape a legitimate writer produces; refusing it is a different decision, and not
  this one. 🚨 "Not refused" is not the same as "not caught" — see below.
- **Unmapped members are refused only in the TOTAL case** — at least one member present and not one
  of them declared. Content carrying an extra member *alongside* real ones is what an older or newer
  writer of the same record produces all the time, and the read path's `WarnIfLossy` already reports
  what it drops. Measured over this repository's 544 seeded node-content objects: exactly one shape
  carries no `$type` at all (`Systemorph/Marketing/Post`), and every one of its members is declared.

## 🚨 A `when` filter on a catch does not mean "say nothing" — it means "escape"

**A guard that declines to judge a case must still CATCH it.**
[#4648](https://github.com/Systemorph/MeshWeaver/issues/4648): the whole-document exemption above was
written as an exception filter —

```csharp
catch (JsonException ex) when (MemberOf(ex.Path) is { } member)   // ❌
```

— so a `$`-path `JsonException`, which is exactly what a missing `required` member raises, matched no
`catch` in the method and left the validator. The write it documents as *not judged* failed with the
serializer's own English text (`JSON deserialization for type 'MeshWeaver.Markdown.MarkdownContent'
was missing required properties including: 'content'`) reported as the reason. That is strictly worse
than refusing it: no localized message, no named member, no log line from this guard, and the reader
of the error has no way to tell which component decided anything. It red core's Continuous Delivery
inside three hours of the guard being registered — `MeshPluginTest.FullCrudWorkflow_CreateGetUpdateDelete`
and `Update_ExistingNode_UpdatesSuccessfully`, both on a `Markdown` node.

The catch is now unconditional and the judgement happens inside it. A member-path failure is refused;
a whole-document failure **falls through to the declared-member rule** rather than returning Valid.
That last part matters: a content type with a `required` member throws before
`UnmappedMemberHandling.Skip` can apply, so returning Valid on `$` would exempt every such type from
the rule that catches the `{"markdown": "…"}` shape — including `MarkdownContent`, the type the
original defect was measured on.

The general form, and the reason it is worth a section: **a validator's "I have no opinion" and a
validator's "this write is bad" are two different answers, and an escaping exception is neither.**
Whenever a guard has a documented case it declines to judge, the test for that case asserts the write
LANDS — an assertion that the caller sees no error is the only one that can tell "said nothing" from
"threw".

**What the exemption costs, stated plainly.** Content that omits a `required` member is stored, and a
reader's `ContentAs<T>` cannot materialise it — the same silent-empty outcome
[#4600](https://github.com/Systemorph/MeshWeaver/issues/4600) describes, reached by a different road.
That is a deliberate trade, not an oversight: refusing it would make every partial write to a type
with a `required` member fail, across every writer in the fleet, which is the schema-strictness change
this guard was explicitly scoped away from. Narrowing it later is a decision about which writers may
send partial content — not a bug fix — and it needs the producer side enumerated first.

**When `MarkdownContent` binds without `content`, and when it refuses.** Rows exist that carry
`$type: MarkdownContent` and no `content`
([#6639](https://github.com/Systemorph/MeshWeaver/issues/6639),
[#5736](https://github.com/Systemorph/MeshWeaver/issues/5736)). They come in two kinds, and the
record tells them apart when it is read (`IJsonOnDeserialized`):

| Payload without `content` | Binds as | Why |
|---|---|---|
| only members `MarkdownContent` declares (`{"$type":"MarkdownContent"}`, `{"tags":[…]}`) | an **empty** `MarkdownContent`, other members kept | a document with no body yet. Nothing else could be the body |
| any member it does NOT declare (`{"body": …}`, `{"markdown": …}`, `{"text": …}`) | **refused** (`JsonException` naming the stray members, never their values) | the body is probably under that key, and an empty document would put the "No content yet" placeholder over it (#4600) |
| a stored `prerenderedHtml` | **refused** | the source is MISSING, not empty: `MarkdownBody.Render` must fall back to the stored HTML. An explicit `"content": ""` is a deliberate clear and still binds and renders empty |

The overview's raw-JSON reader (`ReadMarkdownContent`) asks the record's own contract the same
question, so a declared member holding a value of the wrong shape (`"tags": "# text"`, an object
under `abstract`) stays **Unreadable** and is named, rather than reading as empty because its name
is declared.

`Content` is therefore no longer `required`. Its getter never returns null, but the record keeps a
MISSING source apart from an EMPTY one (`HasSource`). A missing source is omitted again on
write-back, and `MarkdownBody.Render` falls back to the node's cached `PreRenderedHtml` for it. The
overview shows it as Unreadable when such a rendering exists, and as Absent otherwise. An explicit
`"content": ""` is a deliberate clear: it renders empty and never revives the cached HTML. The refused kind is still a DATA defect. Raw, it
reads as **Unreadable** and names the stray member (`MarkdownOverviewLayoutArea.ReadMarkdownContent`,
which counts only undeclared members as unreadable). An update over it still logs
`As<MarkdownContent> for <path> …` at Error, because the content claims the record and does not bind
(`NodeUpdateContentTypeChangeTest`). The repair is to rewrite the body under `content`.

When content of a KNOWN type fails to bind, the read seam that holds the node
(`MeshNodeStreamCache`, both the `GetStream` and `GetQuery` paths) names the node's path and says that
the type is registered but the stored JSON does not bind to it. The serializer's own
`could not be deserialized` warning names the type and the failing member but cannot name the node: a
JSON converter has no view of the record it is nested in. Read the two together. Before #6639 the
path-bearing line blamed a missing registration for this case too, which sent the reader to fix the
wrong thing. Since #6674 the same cause also survives the boot registration window, the attached
`MeshNodeContentDegradedException` names the same cause as the line, and a present `$type` decides
the classification over the NodeType mapping. See
[Dynamic Content Type Registration](../DynamicContentTypeRegistration), section "The boot registration window".

## Where it deliberately says nothing

Each of these answers Valid, and each is a decision rather than an omission:

1. **No entry for the NodeType in `IMeshContentTypeRegistry`.** A type nothing declares a content
   type for legitimately stores free-form JSON, and an in-mesh type whose first instance has not
   activated yet must not have its writes refused for a fact this process has not learned. Static
   definitions are covered from boot by `ContentTypeRegistrationSweep`; a compiled one registers at
   its first instance activation.
2. **Typed (in-process) CLR content.** It already bound. See the blind spot below.
3. **Content whose own `$type` names a different record than the declared one, when that record
   EXISTS** — the same `DiscriminatorAdmits` short-name rule the recovery path applies. Judging such
   content by the declared type would be reshaping it; the discriminator guard owns that case. A
   `$type` that resolves to **no type at all** is not this case and IS refused — see
   "A `$type` that names nothing" below.
4. **An Update whose content is byte-identical to what is stored.** Re-asserting a row already on
   disk is not a new write of bad content, and refusing it would make an existing broken node
   impossible to move or repair.
5. **A relocation create carrying the source's stored content.** The copy leg of a move re-creates
   the source at its new path through a CREATE that names the stored source
   (`CreateNodeRequest.AuthorshipFrom`). When the content it carries is the source's stored content —
   compared as JSON against a STORAGE read of the source, never against the message — it is the
   source being carried, not new content, and is admitted. Rule 4 never reached this create, so a
   record stored before this guard existed could be repaired in place but never relocated: measured
   (Systemorph/MeshWeaver#6951) as feedback records in the pre-hardening `"$type":"Feedback"` shape
   whose hand-over move into the Inbox was refused on every activation — hundreds of times. Content
   a relocation carries that differs from the stored source is judged like any other create. Pinned
   by `MoveRelocatesLegacyContentTest`.

## The blind spot this does NOT close

**A payload whose `$type` resolves on the WRITING hub binds at the wire, and its unmapped members are
dropped there — before any validator sees the node.** `ObjectPolymorphicConverter.Read`
deserialises to the resolved type, `UnmappedMemberHandling.Skip` discards what that type does not
declare, and the validator is then handed a well-formed CLR instance of an impoverished record.

In practice the shapes that matter reach the boundary as raw JSON — an in-mesh compiled content type
is never on the writing hub's `$type` registry, and a member-level mismatch makes the converter
preserve the raw JSON on purpose — which is why both measured cases are covered. The residue is a
payload that both resolves *and* carries extra members, on a hub that knows the type. Closing it
means judging the RAW bytes at the API boundary, before deserialisation, and that is a separate
change with its own cost.

### The MCP `patch` and `update` verbs close it for the keys the caller NAMED

The blind spot bit an agent on 2026-09-29, on the control instance: a `patch` of a Crm/Counterparty
node carrying `aliases`, `domains` and `matchCaseSensitive` — members the NodeType had gained minutes
earlier, while the portal still had the type compiled BEFORE them bound — answered
`Patched: <path>` twice (once after a recycle), with the node still at version 7 and none of the keys
on read-back. The typed deserialisation dropped the three keys, and the landed-write check
(`ProjectTouched`) read a key the serializer does not write as "expect it absent", which the live node
satisfied on its first emission. (That read-back check is gone since #6635 — the verbs now confirm
on the owner's commit verdict, see [Reading a Write Verdict](../ReadingAWriteVerdict) — which makes
refusing the dropped keys up front the only guard, not one of two.)

The verbs hold the one thing the validator never sees — the caller's RAW keys — so they judge there
(`MeshOperations.UnknownContentMembers`):

- **A top-level content key the bound type does not declare is REFUSED**, naming every such key, the
  type and the NodeType, and nothing is written — not even the declared keys beside it. The message
  names the remedy for the stale-type case: recompile the NodeType and recycle it, then retry. It
  judges only typed content: untyped content (`JsonElement`) keeps every key, `$`-prefixed wire
  metadata is never a member, and nested objects are not descended into.
- 🚨 **A `[JsonExtensionData]` round-trip buffer does NOT exempt `create` or `patch`**
  ([#9406](https://github.com/Systemorph/MeshWeaver/issues/9406)). Every such buffer in the fleet
  keeps members a NEWER build wrote, and nothing reads it. A key the caller typed lands there and is
  never shown: an agent created Markdown pages as `{"$type":"MarkdownContent","body":"…"}` (the page
  could not be displayed) and patched one with `{"content":{"body":"…"}}` (the new text was stored
  beside the old and never rendered), and both verbs answered success. `update` keeps the
  exemption: it sends back a whole record, whose buffered members it did not author and must be able
  to round-trip. Pinned by `MarkdownUnknownContentMemberVerbTest`.
- **`edit_content` repairs a Markdown page stored before that refusal**
  ([#9331](https://github.com/Systemorph/MeshWeaver/issues/9331)). A page written without `$type`
  and with its text under `body` (or `markdown`, `text`) never binds to `MarkdownContent`, so it stays
  an untyped `JsonElement`, and `edit_content` used to refuse it as "not editable text". It now reads
  the text from the declared `content` member or from exactly one of those keys (two candidates are
  refused rather than guessed), applies the anchored edit, and writes the page back TYPED — the text
  under `content`, the declared members it carried kept — so one edit also makes the page displayable
  again. Only `Markdown` nodes are read this way. Pinned by `UntypedMarkdownEditContentTest`.
- **`edit_content` also edits the page of a Space**, the `body` of its content (same issue). Only the
  body counts as the text, not the description, and a Space without a body of its own is refused:
  the welcome text it shows is not stored. Pinned by `SpaceBodyEditContentTest`.
- **A `patch` that changes nothing answers `No change: <path> (vN)`**, never `Patched:` — the stored
  node and the node the merge would write serialise identically, so nothing is written and the
  version stays. `Patched:` is therefore always a write that landed, with its version delta.

This is narrower than the write boundary on purpose, and consistent with the "extra member alongside
real ones" rule above: that rule protects a WRITER round-tripping a whole record it did not author;
these verbs refuse a key a caller typed and asked to be stored, which is the one case where dropping
it is always a lie. Pinned by `PatchUnknownContentMembersTest`.

## A `$type` that names nothing

Measured on memex.systemorph.com (Systemorph/MeshWeaver.Plugins#3042): an agent created
`Feedback/Feedback` nodes with content `{"$type":"Feedback","status":…,"category":…,"description":…}`.
No type named `Feedback` exists — the NodeType binds `FeedbackContent`. Every layer said yes:

- `ContentDiscriminatorValidator` exempts every runtime-compiled NodeType (its content types live on
  its own hub, so an unresolvable name there proves nothing);
- this guard answered Valid on rule 3 above, because the `$type` named "a different record";
- the MCP `create` verb's schema probe looked the content type up by the NodeType PATH as a `$type`
  name (`typeRegistry.TryGetType(nodeType)`), which hits only when the record is named like the
  NodeType (`Story` → `Story`) — `WithContentType` registers the CLR name, never the path — so for
  `Feedback/Feedback` the probe answered nothing and the verb checked nothing.

The node was stored, every reader's `ContentAs<FeedbackContent>` answered null, and the owning hub's
hand-over watcher skipped it without a word: three filings were dead letters for 1.5 h. The reverse
shape — the right `$type` plus `description` — had its extra member silently dropped by `create`,
which `patch` and `update` already refuse.

What now refuses, and where:

| Layer | Refuses | Instrument |
|---|---|---|
| `ContentSchemaValidator` (every Create/Update) | a `$type` that contradicts the declared type AND resolves on none of: this hub's `$type` registry (full, then short name), the mesh-wide content-type map, the declared type's own assembly | `content.schema.unknownDiscriminator`, naming the discriminator, the declared type and its members |
| MCP `create` (`MeshOperations.ValidateCreatedContent`) | the same unresolvable `$type`, judged on the NodeType's own probe hub; and any top-level content key the bound type does not declare (the `patch`/`update` rule) — except when the `$type` resolves to a DIFFERENT real type, whose members are that type's and which the write boundary admits | the probe now resolves the bound type through `IMeshContentTypeRegistry.TryResolveByNodeType` when the name lookup misses |

One resolving `$type` IS refused, on MCP `create` only: `MarkdownContent` on a NodeType whose content
type is another record (Skill and Agent excepted — they are markdown files by design). It is what a
prose-shaped writer produces when it could not produce the record; admitted, agent-filed
`Feedback/Feedback` nodes were stored as `MarkdownContent` and read as no feedback record, so their
hand-over never ran. An Update of an already-affected node stays admitted so it can be repaired.

Deliberately unchanged: any other `$type` that resolves to a REAL type is still admitted (the declared
type's assembly is searched so a polymorphic subtype compiled beside an in-mesh content type stays
legal); an Update keeping the discriminator the stored node already carries is Valid, so an existing
dead letter can still be repaired; and the historical `ValidateAgainst` bind check keeps its old
reach (only a type registered under the NodeType's name), so Update and Patch do not start refusing
the partial-content shapes rule 1 admits. Pinned by `ContentSchemaValidationTest`
(`*TypeDiscriminatorNamesNoType*`, `McpCreate_*`, `Update_*TypeDiscriminator*`), with the existing-type and declared-shape cases
as controls.

## A record sent as a JSON string

Measured on a client test instance (Systemorph/MeshWeaver#9514, #9515, #9488): the in-product
assistant created a typed node with `"content": "{\"$type\":\"…\",…}"`, the record serialised a
second time into a string. The create answered `Created:`, the node stored a string where a record
belonged, and every reader saw an empty record. Every rule above reads the content as an OBJECT, so a
string skipped all of them ("non-object JSON carries no members to judge").

A content is a **stringified record** when it is a string (a .NET `string`, a string `JsonElement`
or `JsonValue`) whose trimmed text parses as a JSON object, or as an array holding at least one
object (`StringifiedContent`). Prose, code and a bare list of numbers are not, so markdown and code
bodies stay legal.

| Layer | Refuses | When |
|---|---|---|
| `ContentSchemaValidator` (every Create/Update, every ingress) | a stringified record, with `content.schema.stringifiedRecord` | the NodeType's content type resolves through `IMeshContentTypeRegistry` and has a contract a string cannot bind to — an object, a collection or a dictionary (a record, a `List<T>`, a `Dictionary<K,V>`; #9712). Only a converter-typed contract (a string, a type with its own converter) reads from a string; a type the hub's serializer options cannot describe is unresolved, logged, and not judged here |
| MCP / REST / agent `create`, `update`, `patch` (`MeshOperations`) | a top-level `content` member that is a stringified record, naming the node and the remedy | unless the item's NodeType (for `patch`, the patched `nodeType` or else the stored node's) resolves to a content type that reads from a STRING — the same `StringifiedContent.ContractOf` rule as the boundary. An unresolved type is refused, so a type that is not yet activated is covered too |

Both layers judge by ONE rule, `StringifiedContent.ContractOf`, so a NodeType whose content is a
string (a code cell whose source happens to be a JSON object) stays writable through every ingress.
The verbs judge the DOM they already parsed from the repaired input, so the argument is parsed once
and a payload only the JSON repair makes readable is judged too. A record nested deeper than the
default 64 levels is still recognised (`MaxDepth` 1024).

An Update that re-asserts the SAME string a node already stores is admitted, so a node written before
this guard can still be moved and repaired. Pinned by `ContentSchemaValidationTest`
(`*StringifiedRecord*`, with `Create_WithAPlainString_StillLands` and
`McpCreate_WithTheSameRecordAsAnObject_IsCreated` as controls).

## Related

- [Update Validators See Typed Content](/Doc/Architecture/UpdateValidatorsSeeTypedContent) — what the
  update pipeline owes a validator, and the retype case where it must not.
- [Content-Type Registration](/Doc/Architecture/ContentTypeRegistration) — how a NodeType's content
  type becomes known, which is the precondition for judging anything here.
- [CQRS and Content Access](/Doc/Architecture/CqrsAndContentAccess) — why `ContentAs<T>` and never a
  cast, and what a silent null looks like from outside.
