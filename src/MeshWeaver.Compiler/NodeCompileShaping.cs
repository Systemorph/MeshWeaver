using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.Logging;
using MeshWeaver.Messaging;

namespace MeshWeaver.Compiler;

/// <summary>
/// The pure source-shaping half of a dynamic NodeType compile — everything between "the mesh
/// answered these Code nodes" and "this is the text handed to Roslyn". Extracted from
/// <c>MeshNodeCompilationService</c> (#1707) so that every rule that shapes the GENERATED INPUT
/// of a compile lives inside the full-MVID identity boundary: the include pattern and rebasing,
/// the query-result fold, the snapshot race semantics, the executable filter, the dedup, and the
/// join order. The mesh-actor half (which hub reads a node, under which identity, with which
/// timeout) stays in MeshWeaver.Graph and is threaded in as delegates.
/// </summary>
public static class NodeCompileShaping
{
    /// <summary>
    /// Regex matching @@path references in code files. The capture must LOOK LIKE A NODE PATH —
    /// it starts with a word character and continues with path characters only — because this
    /// pattern runs over RAW C# SOURCE, where <c>@@</c> also appears in prose: XML doc comments
    /// citing the markdown embed idiom (<c>@@("area/Search")</c>) and string literals in tests
    /// asserting exactly that idiom.
    ///
    /// <para>🚨 The permissive predecessor (<c>@@([^\s#\]]+)</c>, shared with the AI
    /// InlineReferenceResolver, which reads PROSE where that is correct) scraped those fragments
    /// as include paths — <c>("area/CoverCta")&lt;/c&gt;</c>, <c>("Install/area/CoverCta")"),</c> —
    /// and each garbage match cost a SERIAL 15s GetMeshNode timeout on the resolving hub. On memex
    /// 2026-07-29 that stall starved the Store root's activation reads (its subtree holds ~44 Code
    /// nodes): SubscribeRequest hit its 60s ceiling and the page died with "activation faulted".
    /// A scanner over source code must reject anything a node path cannot begin with — quotes,
    /// parentheses, XML markup.</para>
    /// </summary>
    internal static readonly Regex CodeIncludePattern = new(@"@@([\w][\w\-./]*)", RegexOptions.Compiled);

    /// <summary>
    /// The <c>@@</c> include DIRECTIVES in <paramref name="code"/>: the <see cref="CodeIncludePattern"/>
    /// matches that sit in CODE — never inside a <c>//</c> or <c>///</c> comment, a <c>/* */</c>
    /// comment, or a string or character literal (regular, verbatim, raw). An interpolated string is
    /// scanned as a plain one: a string literal NESTED in an interpolation hole is not parsed.
    ///
    /// <para>🚨 The pattern alone cannot tell a directive from prose that cites one: a doc comment
    /// such as <c>/// … (&lt;c&gt;@@path/area/Scenarios&lt;/c&gt;)</c> matched, was read from the mesh
    /// (a read that cannot succeed), warned, and stayed verbatim — and the same text, replaced by value,
    /// would also have been rewritten wherever else it occurred. The resolver and the fingerprint both
    /// scan through THIS method, so what resolves and what is hashed cannot fork on which text counts.</para>
    /// </summary>
    internal static IReadOnlyList<Match> FindCodeIncludes(string code)
    {
        var matches = CodeIncludePattern.Matches(code);
        if (matches.Count == 0)
            return [];
        var skipped = NonCodeRanges(code);
        var result = new List<Match>(matches.Count);
        var r = 0;
        foreach (Match match in matches)
        {
            while (r < skipped.Count && skipped[r].End <= match.Index)
                r++;
            if (r < skipped.Count && skipped[r].Start <= match.Index)
                continue;
            result.Add(match);
        }
        return result;
    }

    /// <summary>The sorted, non-overlapping [Start, End) ranges of comments and literals in C# source.</summary>
    private static List<(int Start, int End)> NonCodeRanges(string code)
    {
        var ranges = new List<(int Start, int End)>();
        var n = code.Length;
        var i = 0;
        while (i < n)
        {
            var c = code[i];
            var next = i + 1 < n ? code[i + 1] : '\0';
            int end;
            if (c == '/' && next == '/')
            {
                end = code.IndexOf('\n', i);
                end = end < 0 ? n : end;
            }
            else if (c == '/' && next == '*')
            {
                end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? n : end + 2;
            }
            else if (c == '"')
            {
                var quotes = 1;
                while (i + quotes < n && code[i + quotes] == '"')
                    quotes++;
                if (quotes >= 3)
                {
                    // Raw string literal: ends at a run of at least as many quotes.
                    end = code.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                    end = end < 0 ? n : end + quotes;
                }
                else if (quotes == 2)
                    end = i + 2; // the empty string
                else
                {
                    // An @ prefix (verbatim) changes the escape rule; a $ does not matter here.
                    var verbatim = i > 0 && (code[i - 1] == '@' || (i > 1 && code[i - 1] == '$' && code[i - 2] == '@'));
                    end = i + 1;
                    while (end < n)
                    {
                        if (verbatim && code[end] == '"')
                        {
                            if (end + 1 < n && code[end + 1] == '"') { end += 2; continue; }
                            end++;
                            break;
                        }
                        if (!verbatim && code[end] == '\\') { end += 2; continue; }
                        if (!verbatim && code[end] == '"') { end++; break; }
                        if (!verbatim && code[end] == '\n') break;
                        end++;
                    }
                    end = Math.Min(end, n);
                }
            }
            else if (c == '\'' && CharLiteralEnd(code, i) is var charEnd and > 0)
                end = charEnd;
            else
            {
                i++;
                continue;
            }
            ranges.Add((i, end));
            i = Math.Max(end, i + 1);
        }
        return ranges;
    }

    /// <summary>The exclusive end of a character literal starting at <paramref name="i"/>, or -1 when it is no literal.</summary>
    private static int CharLiteralEnd(string code, int i)
    {
        // 'x', '\n', '\'', 'A' — closes within a handful of characters on the same line.
        var limit = Math.Min(code.Length, i + 10);
        var j = i + 1;
        if (j < limit && code[j] == '\\')
            j += 2;
        else
            j++;
        for (; j < limit; j++)
        {
            if (code[j] == '\'')
                return j + 1;
            if (code[j] == '\n')
                return -1;
        }
        return -1;
    }

    /// <summary>
    /// Rebases a mount-relative <c>@@</c> include path onto the prefix the INCLUDING node lives
    /// under, so the same content resolves from whichever mount point it is served.
    ///
    /// <para>🚨 Why this exists: include paths are authored mount-relative. A sample tree that sits
    /// at the mesh root in the Monolith (<c>FutuRe/GroupAnalysis/Source/…</c>, which is what
    /// <c>FutuReAnalysisTest</c> exercises) is served from a PREFIX in a statically-imported
    /// partition (<c>MeshWeaver/samples/Graph/Data/FutuRe/…</c>). Resolving the authored path
    /// verbatim there finds nothing, and an unresolved include is left VERBATIM in the source —
    /// so Roslyn parses the <c>@@</c> line itself and reports CS9008 / CS8803 / CS0103 on symbol
    /// names that are really path segments. On memex-cloud 2026-08-12 that parked 15 NodeTypes
    /// (FutuRe, Cession, SocialMedia, Northwind/AnalyticsCatalog) and cost a serial
    /// 15s read per unresolved include on the ACTIVATION path — the "waiting for code" stall.</para>
    ///
    /// <para>The anchor is the DEEPEST occurrence of the include's first segment in the including
    /// node's path — the most local reading. An already-absolute include anchors at index 0 and is
    /// returned unchanged, so a root mount keeps behaving exactly as before.</para>
    /// </summary>
    internal static string AnchorIncludePath(string includePath, string? anchorPath)
    {
        if (string.IsNullOrEmpty(anchorPath) || string.IsNullOrEmpty(includePath))
            return includePath;

        var slash = includePath.IndexOf('/');
        var first = slash < 0 ? includePath : includePath[..slash];
        var segments = anchorPath.Split('/');
        for (var i = segments.Length - 1; i > 0; i--)
        {
            if (string.Equals(segments[i], first, StringComparison.Ordinal))
                return string.Join('/', segments, 0, i) + '/' + includePath;
        }
        return includePath;
    }

    /// <summary>
    /// Resolves every <c>@@</c> include in <paramref name="code"/> recursively, left-to-right,
    /// substituting the included node's code (or leaving the directive VERBATIM when the read
    /// finds nothing — the caller's compiler then reports on the <c>@@</c> line itself).
    /// The mesh read is the caller's business: <paramref name="readInclude"/> receives the
    /// ANCHORED path plus the authored path as fallback (null when identical) and reports the
    /// node together with the path that actually produced it, so nested includes anchor there —
    /// MeshWeaver.Compiler.Pipeline supplies the System-impersonated, bounded read.
    ///
    /// <para>🚨 <paramref name="closure"/> is how the STALENESS half of the mechanism sees what the
    /// bytes see (#2948). An <c>@@</c> target is a Code node that no source query matches, so it
    /// reaches the emitted assembly but is absent from <c>CollectCompileSources</c> — and therefore
    /// from <see cref="NodeTypeSourceFingerprint"/> and <c>NodeTypeDefinition.CompiledSources</c>.
    /// Passing a dictionary here records <c>resolved path → code text</c> for every include this
    /// walk actually consumed, so the fingerprint can cover exactly the set the substitution used.
    /// It is recorded HERE, inside the one walk, rather than by a second traversal, because a
    /// second traversal is a second set of rules — and the whole point of the fingerprint is that
    /// producer and consumer cannot fork on which files count.</para>
    /// </summary>
    /// <param name="code">The source text to resolve includes in.</param>
    /// <param name="resolved">Visited set for THIS root file — the cycle brake. A path already in
    /// it is substituted with the empty string and neither read nor walked again.</param>
    /// <param name="anchorPath">The path mount-relative includes rebase onto.</param>
    /// <param name="readInclude">The caller's include read.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="closure">Optional accumulator: resolved include path → its code text. May be
    /// shared across several root files (the entries are keyed by path, so a snippet included by
    /// two files contributes once).</param>
    internal static IObservable<string> ResolveCodeIncludes(
        string code,
        HashSet<string> resolved,
        string? anchorPath,
        Func<string, string?, IObservable<(MeshNode? Node, string Path)>> readInclude,
        ILogger logger,
        IDictionary<string, string>? closure = null)
    {
        if (string.IsNullOrWhiteSpace(code) || !code.Contains("@@"))
            return Observable.Return(code);

        var matches = FindCodeIncludes(code);
        if (matches.Count == 0)
            return Observable.Return(code);

        // For each @@ DIRECTIVE, fetch the referenced node via the caller's reader (NEVER await —
        // that's a 100% deadlock). Each result feeds the recursive resolution, serially and
        // left-to-right. The substitution is POSITIONAL (the match's own span), never a replace by
        // value: the same text can occur in a comment or literal that must stay as it is.
        // `substitutions` maps an authored path to the text its FIRST directive resolved to, so a
        // repeated directive of one path takes the same text (as the by-value replace did) while the
        // cycle brake still empties a path another visit already consumed.
        var substitutions = new Dictionary<string, string>(StringComparer.Ordinal);
        IObservable<ImmutableList<(Match Match, string Text)>> chain =
            Observable.Return(ImmutableList<(Match Match, string Text)>.Empty);
        foreach (var match in matches)
        {
            var authored = match.Groups[1].Value;
            var anchored = AnchorIncludePath(authored, anchorPath);
            var directive = match;
            chain = chain.SelectMany(done =>
            {
                if (substitutions.TryGetValue(authored, out var already))
                    return Observable.Return(done.Add((directive, already)));
                if (!resolved.Add(anchored))
                    return Observable.Return(done.Add((directive, string.Empty)));

                // The anchored candidate is tried FIRST and the authored path only as a fallback:
                // on a root mount the two are identical (one read, unchanged behaviour), and the
                // second read is reached only where today's single read already failed.
                return readInclude(anchored, anchored == authored ? null : authored)
                    .SelectMany(hit =>
                    {
                        if (hit.Node?.Content is CodeConfiguration cf
                            && !string.IsNullOrWhiteSpace(cf.Code))
                        {
                            logger.LogDebug("Resolved code include @@{Path}", hit.Path);
                            // #2948 — record the RAW code, keyed by the path that actually produced
                            // the node, BEFORE recursing: the fingerprint hashes each included
                            // node's own text, not the substituted result, so a nested include
                            // contributes exactly once no matter how many parents pull it in.
                            if (closure is not null)
                                closure[hit.Path] = cf.Code;
                            // Nested includes anchor from where THIS one was found, so a chain of
                            // mount-relative includes stays inside the same mount.
                            return ResolveCodeIncludes(
                                    cf.Code, resolved, hit.Path, readInclude, logger, closure)
                                .Select(resolvedInner =>
                                {
                                    substitutions[authored] = resolvedInner;
                                    return done.Add((directive, resolvedInner));
                                });
                        }
                        logger.LogWarning(
                            "Could not resolve code include @@{Path} referenced from {Anchor} "
                            + "— it stays VERBATIM in the source, so the compiler will report "
                            + "errors on the @@ line itself",
                            authored, anchorPath ?? "(no anchor)");
                        return Observable.Return(done.Add((directive, directive.Value)));
                    });
            });
        }

        return chain.Select(done =>
        {
            var sb = new System.Text.StringBuilder(code.Length);
            var cursor = 0;
            foreach (var (m, text) in done)
            {
                sb.Append(code, cursor, m.Index - cursor).Append(text);
                cursor = m.Index + m.Length;
            }
            return sb.Append(code, cursor, code.Length - cursor).ToString();
        });
    }

    /// <summary>
    /// <see cref="ResolveCodeIncludes"/> for a caller whose include read is SYNCHRONOUS — an
    /// in-memory node set (the tree bake, <see cref="NodeSetCompiler.ResolveInputs"/>) — returning
    /// the substituted text directly.
    ///
    /// <para>🚨 <b>It runs the SAME walk, and it cannot block.</b> The reader's TYPE is a plain
    /// function returning the hit, not an <see cref="IObservable{T}"/>, so an asynchronous reader
    /// cannot be handed in: each hit is lifted with <see cref="Observable.Return{TResult}(TResult)"/>
    /// (the immediate scheduler) and the whole chain therefore completes INSIDE
    /// <c>Subscribe</c>. The value is taken from the subscription — never through
    /// <c>.Wait()</c>, which is what this replaced: a blocking bridge that was correct only while
    /// the reader happened to be synchronous, and would have parked the calling thread the moment
    /// anyone changed that. If the chain ever did NOT complete during <c>Subscribe</c>, this throws
    /// naming the broken invariant rather than waiting — a named failure, never a park.</para>
    /// </summary>
    /// <param name="code">The source text to resolve includes in.</param>
    /// <param name="anchorPath">The path mount-relative includes rebase onto.</param>
    /// <param name="readInclude">The synchronous include read: anchored path, authored fallback
    /// (null when identical) → the node found (or null) and the path that produced it.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <param name="closure">Optional accumulator: resolved include path → its code text.</param>
    internal static string ResolveCodeIncludesInMemory(
        string code,
        string? anchorPath,
        Func<string, string?, (MeshNode? Node, string Path)> readInclude,
        ILogger logger,
        IDictionary<string, string>? closure = null)
    {
        string? result = null;
        Exception? fault = null;
        var completed = false;
        // Disposed on every exit, so the failure path below tears down a walk that did NOT finish
        // inside Subscribe instead of leaving it running with callbacks nobody reads.
        using var subscription = ResolveCodeIncludes(
                code, new HashSet<string>(StringComparer.Ordinal), anchorPath,
                (anchored, authored) => Observable.Return(readInclude(anchored, authored)),
                logger, closure)
            .Subscribe(value => result = value, ex => fault = ex, () => completed = true);

        if (fault is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fault);
        if (!completed || result is null)
            throw new InvalidOperationException(
                $"The @@-include walk for '{anchorPath}' did not complete during Subscribe although "
                + "every read was synchronous. The walk must stay a pure composition of the "
                + "caller's reads; something in it now schedules asynchronously.");
        return result;
    }

    /// <summary>
    /// The <c>@@</c>-include CLOSURE of a compile's source set — <c>resolved path → code text</c>
    /// for every Code node the substitution would pull in, transitively (#2948).
    ///
    /// <para><b>Why it exists.</b> An include target is by definition a node NO source query
    /// matches, so it is invisible to <see cref="CollectCompileSources"/> — yet it is inside the
    /// emitted bytes. Without this, editing an included-only snippet moved neither
    /// <c>NodeTypeDefinition.CurrentSourceFingerprint</c> nor <c>AdoptedSourceFingerprint</c>, so a
    /// prebuilt assembly baked BEFORE that edit still adopted as
    /// <c>BuildProvenance.AdoptedVerified</c> — a verified claim over source that was never
    /// hashed, which is worse than no claim at all.</para>
    ///
    /// <para><b>It is the SAME walk.</b> This runs <see cref="ResolveCodeIncludes"/> — the exact
    /// call the emit path makes — with a collector, and throws the substituted text away. There is
    /// no second implementation of the include rules to drift: the anchoring, the
    /// anchored-then-authored fallback order, the executable/blank filters upstream and the cycle
    /// brake are all the compile's own.</para>
    ///
    /// <para>🚨 <b>Deterministic, and cycle-safe.</b> Three properties, because a fingerprint that
    /// moves when nothing changed is phantom staleness — endless recompiles, or a false refusal:
    /// <list type="number">
    ///   <item><b>Order cannot reach the result.</b> The output is keyed by resolved path and
    ///     handed back SORTED (ordinal), and <c>PartitionSourceFingerprint.Compute</c> sorts
    ///     again before hashing. The roots are walked in the order
    ///     <see cref="CollectCompileSources"/> produced them — itself ordinal by node path — and
    ///     SERIALLY (one <c>SelectMany</c> chain, never a <c>Merge</c>), so there is no read
    ///     interleaving to observe either.</item>
    ///   <item><b>Suppression is result-preserving.</b> The per-root <c>resolved</c> set skips a
    ///     path this root already walked; skipping a re-read of the SAME anchored path can only
    ///     re-derive the entry that is already present, so which parent reached it first cannot
    ///     change the closure.</item>
    ///   <item><b>A cycle terminates.</b> <c>A → B → A</c> adds each path to <c>resolved</c> once;
    ///     the second visit takes the already-added branch, reads nothing and recurses no further.
    ///     A self-include is the same case with one hop.</item>
    /// </list></para>
    ///
    /// <para>An include that does NOT resolve contributes nothing — exactly as it contributes
    /// nothing to the bytes (it stays VERBATIM). A read that could not be COMPLETED is a different
    /// thing entirely and must not be confused with it: the caller's <paramref name="readInclude"/>
    /// is expected to fault, and this chain propagates that fault rather than silently returning a
    /// short closure, because a short closure is a fingerprint mismatch and therefore a FALSE
    /// REFUSAL — an outage strictly worse than the staleness it is guarding against.</para>
    /// </summary>
    /// <param name="sources">The compile's shaped source set (<see cref="CollectCompileSources"/>
    /// output, in its order).</param>
    /// <param name="anchorPath">The anchor the emit path uses for root files — the NodeType's own
    /// path, matching <c>MeshNodeCompilationService.ResolveIncludesForCodeFiles</c> and
    /// <see cref="NodeSetCompiler.ResolveInputs"/>.</param>
    /// <param name="readInclude">The caller's include read.</param>
    /// <param name="logger">Diagnostics.</param>
    internal static IObservable<ImmutableSortedDictionary<string, string>> CollectIncludeClosure(
        IReadOnlyList<CodeConfiguration> sources,
        string? anchorPath,
        Func<string, string?, IObservable<(MeshNode? Node, string Path)>> readInclude,
        ILogger logger)
    {
        // The overwhelmingly common case: no `@@` anywhere in the set. Costs one substring scan
        // per file and NOT ONE mesh read — which is what keeps this affordable on a path that runs
        // at every hub activation and every source edit.
        var roots = sources
            .Where(s => !string.IsNullOrWhiteSpace(s.Code) && s.Code!.Contains("@@"))
            .ToList();
        if (roots.Count == 0)
            return Observable.Return(ImmutableSortedDictionary<string, string>.Empty);

        var closure = new Dictionary<string, string>(StringComparer.Ordinal);
        var chain = Observable.Return(Unit.Default);
        foreach (var root in roots)
        {
            var code = root.Code!;
            chain = chain.SelectMany(_ => ResolveCodeIncludes(
                    code,
                    // A visited set PER ROOT FILE — the emit path's own semantics, because that is
                    // what decides the substituted text. Sharing one across files would make the
                    // second file's `@@S` expand to nothing.
                    new HashSet<string>(StringComparer.Ordinal),
                    anchorPath, readInclude, logger, closure)
                .Select(_ => Unit.Default));
        }
        return chain.Select(_ =>
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, closure));
    }

    /// <summary>
    /// Fold one <see cref="QueryResultChange{T}"/> into the accumulating path→node map — pure, so
    /// the chunk-accumulation contract is unit-testable. Initial/Reset/Added/Updated set; Removed
    /// deletes. Keyed by path, so a re-delivered chunk is idempotent rather than a duplicate.
    /// </summary>
    internal static ImmutableDictionary<string, MeshNode> ApplyQueryChange(
        ImmutableDictionary<string, MeshNode> acc, QueryResultChange<MeshNode> change)
    {
        if (change?.Items is not { Count: > 0 } items)
            return acc;
        foreach (var node in items)
        {
            if (string.IsNullOrEmpty(node?.Path))
                continue;
            acc = change.ChangeType == QueryChangeType.Removed
                ? acc.Remove(node.Path)
                : acc.SetItem(node.Path, node);
        }
        return acc;
    }

    /// <summary>
    /// The snapshot race between the authoritative direct mesh read (<paramref name="directProbe"/> —
    /// emits at most one NON-EMPTY source set, stays silent and completes when it finds nothing) and
    /// the cached synced query's first emission (<paramref name="cachedFirst"/>). A pure combinator
    /// so the race's correctness semantics are deterministically unit-testable
    /// (CodeEditRecompileTest.SourceSnapshot_*).
    ///
    /// <para>🚨 An EMPTY cached answer must never WIN the race (issue #612, CI run 30004790036
    /// "sub-case b"). The cached synced query replays its latest set SYNCHRONOUSLY on subscribe,
    /// while the probe cannot answer before its chunk quiet window — so under the old
    /// <c>Merge(...).FirstAsync()</c> shape a cached query that had latched EMPTY (a missed
    /// source-create update under load — the stale-synced-query class) ALWAYS beat the probe, the
    /// compile consumed ZERO sources, the configuration lambda's CS0103 parked the type, and every
    /// retry — including the explicit un-parking RequestedReleaseAt re-trigger — re-failed
    /// identically: a permanent wedge at Status=Error with no release. The probe leg already
    /// refuses to emit empty for exactly this reason ("compiling the type against NOTHING [is]
    /// strictly worse than the stall"); this applies the same rule to the cached leg.</para>
    ///
    /// <para>Semantics: the first ESTABLISHED NON-EMPTY answer from either side wins immediately (a
    /// healthy cached query still settles the snapshot with zero probe latency — the #690 regression
    /// guard). EMPTY settles only by CONSENSUS: both legs completed without producing a source —
    /// then a source-less, configuration-only NodeType still compiles. A cached leg that never
    /// emits at all leaves the race to the probe / the caller's outer <c>Timeout</c>, unchanged.</para>
    ///
    /// <para>🚨 An UNESTABLISHED report (a leg whose queries errored — issue #1218) never WINS the
    /// race, and never loses it silently either. It is held back until the merged stream completes,
    /// so a probe with one dead query cannot veto a perfectly healthy cached answer; but if no leg
    /// ever produces a real source set, the unestablished report is what settles the race — and the
    /// caller then refuses to compile rather than handing Roslyn a set it knows to be short. The
    /// old shape simply dropped the failed leg's contribution (<c>.Catch(_ =&gt; empty)</c>) and let
    /// the PARTIAL remainder win, which is precisely how a starved cross-silo read became a
    /// phantom <c>CS0246</c> on 14 of 56 types during a memex-cloud rollout.</para>
    /// </summary>
    internal static IObservable<SourceSnapshot> RaceSourceSnapshot(
        IObservable<SourceSnapshot> directProbe,
        IObservable<SourceSnapshot> cachedFirst)
        => directProbe
            .MergeInline(cachedFirst)
            .Publish(shared => InlineRxOperators.MergeInline(
                // A real set — wins the instant it arrives, from either leg.
                shared.Where(static s => s.IsEstablished && s.Sources.Count > 0),
                // "I could not read the sources" — consulted only once BOTH legs have had
                // their say (TakeLast emits on completion), so it can never pre-empt a
                // healthy answer that is merely slower.
                shared.Where(static s => !s.IsEstablished).TakeLast(1)))
            .Take(1)
            // Both legs completed, neither found anything, neither reported a failure: the
            // sources genuinely do not exist. That is a CONTENT fact and the compile proceeds.
            .DefaultIfEmpty(SourceSnapshot.Empty);

    /// <summary>
    /// The emit path's source-set fold: dedup by path (case-insensitive), keep only
    /// non-executable Code nodes with non-blank code, ORDERED BY PATH (ordinal).
    /// Executable scripts run via the kernel (ExecuteScriptRequest), never folded into the parent
    /// NodeType's Roslyn unit — top-level statements would collide with class declarations from
    /// Source/ siblings; Test/ commonly mixes both shapes, and this filter lets them coexist.
    /// Returns the matched configurations together with the matched paths (activity-log
    /// material for the caller).
    ///
    /// <para>🚨 <b>The order is a function of the SOURCE SET, never of how it was delivered</b>
    /// (#1707 slice 4). It used to be "the order the snapshot delivered them", and on the mesh path
    /// that delivery is <c>ImmutableDictionary.Values</c> — hash-bucket order over string hashes
    /// that .NET RANDOMISES PER PROCESS. The join order is part of the emitted bytes, so the mesh
    /// compile emitted a different assembly for identical content on every process: not
    /// reproducible against another producer, and not reproducible against ITSELF. That is why the
    /// assembly store's digest-of-the-emitted-bytes could never dedupe, and it made the
    /// generated-input CONTENT KEY move on every compile — an identity that invalidates everything
    /// on every build, which is strictly worse than the proxy it replaces.</para>
    ///
    /// <para>Measured on <c>BakeEquivalenceTest</c> before the sort: the compiler-driven bake
    /// produced <c>i3494e62e…</c> on three consecutive runs while the mesh-driven bake produced
    /// <c>ic920384a…</c>, <c>iead1b585…</c>, <c>i70db762d…</c>. Ordinal path order is what the
    /// tree bake already effectively had, it is stable across processes, hosts and architectures,
    /// and C# does not care: top-level declarations in a concatenated unit are order-independent,
    /// which is exactly what that test's type-and-member SURFACE comparison proves.</para>
    /// </summary>
    internal static (List<CodeConfiguration> Sources, List<string> MatchedPaths)
        CollectCompileSources(IEnumerable<MeshNode> matches, string nodePath, ILogger logger)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var acc = new List<CodeConfiguration>();
        var matchedPaths = new List<string>();
        foreach (var n in matches.OrderBy(n => n.Path, StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(n.Path) || !seen.Add(n.Path))
                continue;
            if (n.Content is CodeConfiguration cf
                && !string.IsNullOrWhiteSpace(cf.Code))
            {
                if (cf.IsExecutable)
                {
                    logger.LogDebug(
                        "Source discovery for {NodePath}: skipping executable Code {CodePath} — runs via kernel only",
                        nodePath, n.Path);
                    continue;
                }
                acc.Add(cf);
                matchedPaths.Add(n.Path);
            }
        }
        return (acc, matchedPaths);
    }

    /// <summary>
    /// The LSP path's variant of <see cref="CollectCompileSources"/>: the same dedup +
    /// executable filter, but retaining paths and versions alongside configurations so language
    /// services can address each file.
    /// </summary>
    internal static List<(string Path, CodeConfiguration Config, long LastModifiedTicks)>
        CollectSourcePairs(IEnumerable<MeshNode> matches)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pairs = new List<(string, CodeConfiguration, long)>();
        foreach (var n in matches)
        {
            if (string.IsNullOrEmpty(n.Path) || !seen.Add(n.Path)) continue;
            if (n.Content is CodeConfiguration cf
                && !string.IsNullOrWhiteSpace(cf.Code)
                && !cf.IsExecutable)
            {
                pairs.Add((n.Path, cf, n.LastModified.UtcTicks));
            }
        }
        return pairs;
    }

    /// <summary>
    /// Combines the discovered source files into the one compile unit the emit path hands to the
    /// skeleton generator: none → null, one → as-is, several → joined with <c>"\n\n"</c> in
    /// snapshot order. The join order and separator are part of the emitted bytes, which is why
    /// this lives inside the identity boundary.
    /// </summary>
    internal static CodeConfiguration? CombineSources(IReadOnlyList<CodeConfiguration> codeFiles)
        => codeFiles.Count switch
        {
            0 => null,
            1 => codeFiles[0],
            _ => new CodeConfiguration { Code = string.Join("\n\n", codeFiles.Select(cf => cf.Code)) }
        };
}
