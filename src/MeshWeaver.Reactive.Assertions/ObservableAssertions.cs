using System.Diagnostics;
using System.Reactive.Linq;

namespace MeshWeaver.Reactive.Assertions;

/// <summary>
/// Entry points for fluent assertions on <see cref="IObservable{T}"/>.
/// <para>
/// Reactive code is best tested reactively. Instead of hand-rolling a blocking wait, the terminal
/// assertions subscribe, wait for the relevant emission through
/// <see cref="ReactiveWait"/> (never an Rx-to-Task bridge — see that type), and you
/// <c>await</c> them:
/// </para>
/// <example>
/// <code>
/// // Wait for the first snapshot that has two rows:
/// await meshQuery.Query(request).Should().Match(rows =&gt; rows.Count == 2);
///
/// // Equality on the first emission:
/// await hub.GetEffectivePermissions(path).Should().Be(Permission.Read);
///
/// // Negative — nothing should arrive:
/// await stream.Should().NotEmit(within: TimeSpan.FromMilliseconds(200));
/// </code>
/// </example>
/// </summary>
public static class ObservableAssertionExtensions
{
    /// <summary>Default wait timeout for stream assertions (10 seconds).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Begins a fluent assertion on <paramref name="instance"/>, using the default timeout.</summary>
    public static ObservableAssertions<T> Should<T>(this IObservable<T> instance)
        => new(instance, DefaultTimeout);

    /// <summary>Begins a fluent assertion on <paramref name="instance"/> with an explicit wait timeout.</summary>
    public static ObservableAssertions<T> Should<T>(this IObservable<T> instance, TimeSpan timeout)
        => new(instance, timeout);
}

/// <summary>
/// Fluent assertions over a reactive stream. Each terminal method subscribes, waits (up to the
/// timeout) for the relevant emission, and asserts — so test bodies stay declarative.
/// <para>
/// The source is subscribed synchronously off the ambient sync-context, filtered, <c>Take(1)</c>'d,
/// bounded with <c>Timeout</c>, and awaited through <see cref="ReactiveWait"/> — never a
/// thread-blocking <see cref="System.Threading.ManualResetEventSlim"/> + <c>Wait</c>, and never
/// Rx's own observable-to-Task bridge (maintainer, 2026-08-30: <i>"no ToTask ever"</i>), which
/// resumes the awaiting test INLINE on the signalling thread. Each terminal assertion returns a
/// <see cref="System.Threading.Tasks.Task"/> the test body <c>await</c>s; the wait lives in the
/// assertion, never the test body. <c>Within(...)</c> stays synchronous — it only configures the
/// timeout for the rest of the chain.
/// </para>
/// <para>
/// 🚨 The subscribe happens SYNCHRONOUSLY, on the calling thread, before the returned
/// <see cref="System.Threading.Tasks.Task"/> is handed back — see
/// <c>SubscribeHereOffSyncContext</c> below. A test that arms an assertion and then makes the thing
/// happen is the normal shape, and half of what it observes is a HOT source (a bare
/// <c>Subject&lt;T&gt;</c> such as <c>MessageStormBreaker.AggregateSheds</c>) whose emission is simply
/// GONE if no observer is attached yet. This used to be <c>SubscribeOn(TaskPoolScheduler.Default)</c>,
/// which deferred the subscribe to the thread pool: the test thread raced ahead, the source emitted into
/// a subject with no observer, and the assertion then waited out its full timeout against a stream that
/// would never emit again (#2243 — <c>ManyDistinctMissingSubscribes_DoNotWedge</c>, intermittently, only
/// under full-suite ThreadPool pressure).
/// </para>
/// <para>
/// 🚨 What the pool hop was actually FOR is preserved, and preserved is the operative word. xUnit runs
/// <c>async Task</c> tests under a single-threaded <c>MaxConcurrencySyncContext</c>
/// (<c>maxParallelThreads: 1</c>). If a cold mesh observable is subscribed with that context ambient, the
/// mesh's async continuations get captured and funnelled back onto the one sync-context thread, where they
/// serialise and starve — a path that profiled at 8 s versus 3 ms when the same subscribe ran off the
/// context (AddressResolutionTest, 2026-06-15). It was never the pool THREAD that fixed that; it was the
/// absence of the ambient context on it. So the subscribe now runs here with
/// <see cref="System.Threading.SynchronizationContext"/> suppressed and restored around it: continuations
/// created during the subscribe capture <c>null</c> and land on the pool exactly as before, while the
/// observer is attached in time to see a synchronous emission. Do NOT reintroduce <c>SubscribeOn</c>, and
/// do NOT drop the suppression.
/// </para>
/// </summary>
/// <typeparam name="T">The element type of the observed stream.</typeparam>
public class ObservableAssertions<T>
{
    private readonly IObservable<T> _subject;
    private TimeSpan _timeout;

    /// <summary>Creates assertions over <paramref name="subject"/> with the given wait timeout.</summary>
    public ObservableAssertions(IObservable<T> subject, TimeSpan timeout)
    {
        _subject = subject ?? throw new ArgumentNullException(nameof(subject));
        _timeout = timeout;
    }

    /// <summary>Overrides the wait timeout for the rest of this chain. Synchronous — returns this.</summary>
    public ObservableAssertions<T> Within(TimeSpan timeout)
    {
        _timeout = timeout;
        return this;
    }

    /// <summary>
    /// Awaits (up to the timeout) the first emission and returns it for further inspection.
    /// Fails if the stream times out or completes without emitting.
    /// </summary>
    /// <param name="because">Why the emission is expected; appended to the failure message.</param>
    /// <param name="cancellationToken">Cancels the WAIT (not the stream). A test with a <c>Timeout</c>
    /// passes <c>TestContext.Current.CancellationToken</c> so the wait ends when the test does.</param>
    public Task<T> Emit(string because = "", CancellationToken cancellationToken = default)
        => WaitForFirst(null, "emit a value", because, cancellationToken);

    /// <summary>
    /// Awaits the first emission satisfying <paramref name="predicate"/> and returns it. This is
    /// the workhorse — fold the assertion into the predicate, e.g.
    /// <c>await obs.Should().Match(x =&gt; x.Count == 2)</c>. Fails on timeout, or if the stream
    /// completes without ever producing a matching value.
    /// </summary>
    /// <param name="predicate">The condition the awaited emission must satisfy.</param>
    /// <param name="because">Why the emission is expected; appended to the failure message.</param>
    /// <param name="cancellationToken">Cancels the WAIT (not the stream); see <see cref="Emit"/>.</param>
    public Task<T> Match(Func<T, bool> predicate, string because = "", CancellationToken cancellationToken = default)
        => WaitForFirst(predicate ?? throw new ArgumentNullException(nameof(predicate)),
            "emit a value matching the predicate", because, cancellationToken);

    /// <summary>Awaits the first emission and asserts it equals <paramref name="expected"/>.</summary>
    /// <param name="expected">The value the first emission must equal.</param>
    /// <param name="because">Why the emission is expected; appended to the failure message.</param>
    /// <param name="cancellationToken">Cancels the WAIT (not the stream); see <see cref="Emit"/>.</param>
    public async Task<ObservableAssertions<T>> Be(T expected, string because = "", CancellationToken cancellationToken = default)
    {
        var actual = await Emit(because, cancellationToken);
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new ObservableAssertionException(
                $"Expected the observable's first emission to be {Format(expected)}{Reason(because)}, but found {Format(actual)}.");
        return this;
    }

    /// <summary>Asserts the observable completes within the timeout (a value is not required).</summary>
    /// <param name="because">Why completion is expected; appended to the failure message.</param>
    /// <param name="cancellationToken">Cancels the WAIT (not the stream); see <see cref="Emit"/>.</param>
    public async Task<ObservableAssertions<T>> Complete(string because = "", CancellationToken cancellationToken = default)
    {
        try
        {
            // Same sentinel discipline as WaitForFirst: only the WAIT's own timeout maps
            // to "did not"; a source-thrown TimeoutException surfaces via "errored:".
            // 🚨 No .FirstAsync() here: IgnoreElements() completes EMPTY on success, and an empty
            // completion is exactly what this assertion is waiting for. ReactiveWait settles on
            // the completion itself (with default), so the success path no longer has to travel
            // as an exception — which is what Rx's own bridge did, reporting a healthy completed
            // stream as "it errored: Sequence contains no elements".
            await ReactiveWait.First(
                SubscribeHereOffSyncContext(_subject)
                    .IgnoreElements()
                    .Timeout(_timeout, Observable.Defer(() =>
                        Observable.Throw<T>(new AssertionWaitTimeoutException()))),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AssertionWaitTimeoutException)
        {
            throw new ObservableAssertionException(
                $"Expected the observable to complete within {Describe(_timeout)}{Reason(because)}, but it did not.");
        }
        catch (Exception ex)
        {
            throw new ObservableAssertionException(
                $"Expected the observable to complete within {Describe(_timeout)}{Reason(because)}, but it errored: {ex.Message}.");
        }
        return this;
    }

    /// <summary>
    /// Negative assertion: no value is emitted within <paramref name="within"/>. This is the one
    /// place a fixed wait is correct — a "nothing should happen" test has no positive signal to
    /// await. Keep <paramref name="within"/> short.
    /// </summary>
    /// <param name="within">The window in which nothing may be emitted.</param>
    /// <param name="because">Why silence is expected; appended to the failure message.</param>
    /// <param name="cancellationToken">Cancels the WAIT. 🚨 A cancelled wait is NOT "nothing was
    /// emitted": cancellation propagates as <see cref="OperationCanceledException"/> rather than
    /// being folded into the passing branch, so a test cut off by its <c>Timeout</c> fails as
    /// cancelled instead of passing a negative assertion it never finished.</param>
    public async Task<ObservableAssertions<T>> NotEmit(TimeSpan within, string because = "", CancellationToken cancellationToken = default)
    {
        T observed = default!;
        var emitted = false;
        try
        {
            // Wait for the first emission, bounded by `within`. If something arrives, that's a
            // failure; if the window elapses with nothing (Timeout), the source completes empty,
            // or the source errors before emitting, the assertion holds — mirroring the original
            // "no positive signal => pass" semantics.
            // 🚨 FirstAsync(), not Take(1): the catch below treats ANY exception as "nothing was
            // emitted", so an empty completion must keep FAULTING rather than settling with
            // default — otherwise `emitted` would be set for a stream that emitted nothing and
            // this negative assertion would invert.
            observed = (await ReactiveWait.First(
                SubscribeHereOffSyncContext(_subject).FirstAsync().Timeout(within),
                cancellationToken))!;
            emitted = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Timeout / empty-completion / pre-emission error — nothing was emitted, assertion holds.
        }
        if (emitted)
            throw new ObservableAssertionException(
                $"Expected the observable not to emit within {Describe(within)}{Reason(because)}, but it emitted {Format(observed)}.");
        return this;
    }

    /// <summary>
    /// Negative assertion bounded by a POSITIVE signal: nothing is emitted before
    /// <paramref name="settled"/> emits. This is the shape to reach for whenever the system offers
    /// any later, observable fact that can only exist once the guarded step has been processed — the
    /// owner's turn completed, a response to a request posted after it, a sentinel write that went
    /// through the same pipeline. It costs as long as the system takes to settle, not a fixed window.
    ///
    /// <para>🚨 <see cref="NotEmit"/> must spend its WHOLE window to pass, so a window sized to be safe
    /// on a slow runner is paid in full by every passing test: sixteen of them at
    /// <c>TestTimeouts.Quick</c> (36 s on CI) were most of one CI part's 480 s budget (#6817).
    /// Shortening the window instead weakens the guard on exactly the slow runner it was sized for.</para>
    ///
    /// <para>The wait for <paramref name="settled"/> is bounded by the chain's timeout
    /// (<see cref="Within"/>), and running out of it FAILS — silence without a settled signal proves
    /// nothing, so it is never folded into a pass. An error or completion of the SUBJECT before the
    /// signal counts as "nothing emitted", as it does for <see cref="NotEmit"/>; an error of the
    /// signal fails. Both are subscribed synchronously, subject first, before this returns, so the
    /// assertion is armed before the test triggers the step it guards.</para>
    /// </summary>
    /// <typeparam name="TSettled">The settled signal's element type; only its first emission counts.</typeparam>
    /// <param name="settled">Emits once the step under test has demonstrably been processed. It must
    /// not be satisfiable by the very emission the assertion forbids.</param>
    /// <param name="because">Why silence is expected; appended to the failure message.</param>
    /// <param name="cancellationToken">Cancels the WAIT; see <see cref="NotEmit"/>.</param>
    public async Task<ObservableAssertions<T>> NotEmitBefore<TSettled>(IObservable<TSettled> settled,
        string because = "", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settled);
        // Merge subscribes the subject first, then the signal — so an emission of the subject that
        // the step caused is seen even when the signal is produced on the same thread right after.
        // Return(..).Concat(Return(..)).Merge() is Merge(a, b) without Rx's process-wide SystemClock lock
        // (MeshWeaver#9589; BannedSymbols.RxProcessWideLock.txt) — same order: the subject first.
        var subjectSide = _subject
            .Select(value => (Emitted: true, Value: value))
            // The subject ending without a value is "nothing was emitted" (NotEmit's semantics), so
            // it must neither end the race nor fault it: the verdict is still owed by the signal.
            .Materialize()
            .Where(n => n.Kind == System.Reactive.NotificationKind.OnNext)
            .Dematerialize();
        var firstOfEither = Observable.Return(subjectSide)
            .Concat(Observable.Return(settled.Select(_ => (Emitted: false, Value: default(T)!))))
            .Merge()
            .FirstAsync()
            .Timeout(_timeout, Observable.Defer(() =>
                Observable.Throw<(bool Emitted, T Value)>(new AssertionWaitTimeoutException())));
        (bool Emitted, T Value) outcome;
        try
        {
            outcome = await ReactiveWait.First(SubscribeHereOffSyncContext(firstOfEither), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AssertionWaitTimeoutException)
        {
            throw new ObservableAssertionException(
                $"Expected the observable not to emit before its settled signal{Reason(because)}, but the settled signal "
                + $"did not arrive within {Describe(_timeout)} — silence without a settled signal proves nothing.");
        }
        catch (Exception ex)
        {
            throw new ObservableAssertionException(
                $"Expected the observable not to emit before its settled signal{Reason(because)}, but the settled signal errored: {ex.Message}.");
        }
        if (outcome.Emitted)
            throw new ObservableAssertionException(
                $"Expected the observable not to emit before its settled signal{Reason(because)}, but it emitted {Format(outcome.Value)}.");
        return this;
    }

    private async Task<T> WaitForFirst(Func<T, bool>? predicate, string expectation, string because,
        CancellationToken cancellationToken)
    {
        // 🚨 Record what the stream ACTUALLY emitted, so a timeout can say why it failed.
        // `.Where(predicate)` discards every non-matching value, so without this tap the
        // message is only "it did not" — which cannot distinguish the two failures that
        // need opposite fixes:
        //   * emitted NOTHING            → something upstream is wedged / never subscribed;
        //   * emitted, never MATCHED     → the expectation is wrong (or state converged
        //                                  somewhere else), and the fix is in the predicate.
        // MenuAccessControlTest burned a CI triage on exactly that ambiguity: green in 2 s
        // locally, a bare 20 s "did not" on the runner, and no way to tell which shape it was.
        var seen = new LastSeen();
        var tapped = _subject.Do(v => seen.Record(v));
        var source = predicate is null ? tapped : tapped.Where(predicate);
        IList<T> matched;
        try
        {
            // 🚨 The assertion's OWN timeout throws the private sentinel below, so it is
            // distinguishable from a TimeoutException raised by the SOURCE (e.g. the hub's
            // RequestTimeout: "No response received in hub X within 30s for request Y →
            // target Z"). The old plain .Timeout(_timeout) folded both into the same catch
            // and reported "did not emit within 90s" for a source that ERRORED at 60s —
            // masking the diagnostic that names the timed-out request and target hub
            // (FrameworkStaleInstanceRenderTest CI triage, run 29749071939).
            //
            // 🚨 .ToList() (not bare Take(1).ToTask()) is the same discipline for the
            // empty-completion case. Take(1).ToTask() reports an empty source by THROWING
            // InvalidOperationException("Sequence contains no elements") — the same exception
            // type a SOURCE fault can carry, e.g. the classic test-accumulator race
            // List<T> throws from a predicate ("Collection was modified; enumeration operation
            // may not execute"). A type-based catch folded both into "completed without one",
            // reporting a hard OnError as a quiet empty completion and hiding the only
            // diagnostic that names the real bug (FileSystemObservableQueryTests CI triage,
            // run 31407254207: an Interval-based poll "completed" — Interval never completes).
            // ToList reports empty completion as DATA (an empty list), so the only exceptions
            // left in flight are the sentinel and genuine source errors.
            matched = (await ReactiveWait.First(
                SubscribeHereOffSyncContext(source)
                    .Take(1)
                    .ToList()
                    .Timeout(_timeout, Observable.Defer(() =>
                        Observable.Throw<IList<T>>(new AssertionWaitTimeoutException()))),
                cancellationToken))!;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The TEST was cancelled (its Timeout fired, or the run was stopped): that is the
            // verdict, not an assertion failure to re-describe.
            throw;
        }
        catch (AssertionWaitTimeoutException)
        {
            throw new ObservableAssertionException(
                $"Expected the observable to {expectation} within {Describe(_timeout)}{Reason(because)}, but it did not. {seen.Describe(predicate is not null)}");
        }
        catch (Exception ex)
        {
            throw new ObservableAssertionException(
                $"Expected the observable to {expectation} within {Describe(_timeout)}{Reason(because)}, but it errored: {ex.Message}.");
        }
        if (matched.Count == 0)
            throw new ObservableAssertionException(
                $"Expected the observable to {expectation} within {Describe(_timeout)}{Reason(because)}, but it completed without one. {seen.Describe(predicate is not null)}");
        return matched[0];
    }

    /// <summary>
    /// Subscribes to <paramref name="source"/> on the CALLING thread — synchronously, so the observer
    /// is attached before the terminal assertion returns its <see cref="System.Threading.Tasks.Task"/> — with the ambient
    /// <see cref="SynchronizationContext"/> suppressed for the duration of the subscribe.
    /// <para>
    /// Both halves are load-bearing and neither can be dropped for the other; see the class remarks.
    /// Synchronous attach is what makes an assertion armed BEFORE the trigger able to observe a hot,
    /// non-replaying <c>Subject&lt;T&gt;</c> (#2243). Suppressing the context is what keeps a cold mesh
    /// observable's async continuations off xUnit's single-threaded <c>MaxConcurrencySyncContext</c>,
    /// which is the property the old <c>SubscribeOn(TaskPoolScheduler.Default)</c> was really buying
    /// (AddressResolutionTest, 2026-06-15). The context is restored in a <c>finally</c>, so a throwing
    /// subscribe cannot leave the test thread contextless.
    /// </para>
    /// </summary>
    private static IObservable<TSource> SubscribeHereOffSyncContext<TSource>(IObservable<TSource> source)
        => Observable.Create<TSource>(observer =>
        {
            var ambient = SynchronizationContext.Current;
            if (ambient is null)
                return source.Subscribe(observer);

            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                return source.Subscribe(observer);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(ambient);
            }
        });

    /// <summary>
    /// Private sentinel thrown by the assertion's own <c>Timeout</c> operator so a
    /// timeout of the WAIT is distinguishable from a <see cref="TimeoutException"/>
    /// raised by the observed source itself (which carries the real diagnostic and
    /// must surface via the "errored:" message).
    /// </summary>
    private sealed class AssertionWaitTimeoutException : Exception;

    private static string Describe(TimeSpan t)
        => t.TotalSeconds >= 1 ? $"{t.TotalSeconds:0.##}s" : $"{t.TotalMilliseconds:0}ms";

    /// <summary>
    /// Renders a value for a failure message. Collections are enumerated rather than
    /// <c>ToString()</c>'d — the default would print "System.Collections.Generic.List`1[…]",
    /// which is exactly the value you need to see when a set-equality predicate never matched.
    /// Capped so a large stream payload cannot swamp the test log.
    /// </summary>
    private static string Format(T actual) => Render(actual);

    private const int MaxRenderedItems = 40;

    private static string Render(object? value) => value switch
    {
        null => "<null>",
        string s => s,
        System.Collections.IEnumerable seq => RenderSequence(seq),
        _ => value.ToString() ?? "<null>"
    };

    private static string RenderSequence(System.Collections.IEnumerable seq)
    {
        var items = new List<string>();
        var truncated = false;
        foreach (var item in seq)
        {
            if (items.Count == MaxRenderedItems) { truncated = true; break; }
            items.Add(item?.ToString() ?? "<null>");
        }
        return $"[{string.Join(", ", items)}{(truncated ? ", …" : "")}] ({items.Count}{(truncated ? "+" : "")} item(s))";
    }

    /// <summary>
    /// Thread-safe holder for the most recent value the subject emitted. Written on whatever
    /// scheduler the source runs on and read from the asserting thread, so both go under a lock.
    /// </summary>
    private sealed class LastSeen
    {
        private readonly Lock gate = new();
        private object? last;
        private int count;

        public void Record(T value)
        {
            lock (gate) { last = value; count++; }
        }

        /// <param name="hasPredicate">
        /// Whether the assertion itself was given the predicate (<c>Match</c>) or is just waiting
        /// for any value (<c>Emit</c>). It changes what "nothing was emitted" can mean, and so what
        /// the reader should do next.
        /// </param>
        public string Describe(bool hasPredicate)
        {
            lock (gate)
            {
                if (count > 0)
                    return $"Last of {count} emission(s) was: {Render(last)}.";

                // 🚨 With no predicate here, "nothing emitted" is ambiguous, because the caller may
                // have filtered UPSTREAM: `src.Where(p).Should().Emit()` hands us the already-
                // filtered stream, so a source emitting a steady stream of non-matching values is
                // indistinguishable from one that is wedged. Those have completely different causes
                // and fixes, so say so rather than let the reader assume a wedge — that ambiguity
                // sent several CI investigations (PaywallRealGateShapeTests) back to zero.
                return hasPredicate
                    ? "The observable emitted nothing at all."
                    : "The observable emitted nothing at all. NOTE: if you filtered upstream "
                      + "(.Where(...).Should().Emit()), this counts only values that PASSED the "
                      + "filter — switch to .Should().Match(predicate) to report what the source "
                      + "actually produced.";
            }
        }
    }

    private static string Reason(string because)
    {
        if (string.IsNullOrWhiteSpace(because)) return "";
        var trimmed = because.Trim();
        return trimmed.StartsWith("because", StringComparison.OrdinalIgnoreCase)
            ? " " + trimmed
            : " because " + trimmed;
    }
}

/// <summary>Thrown when an <see cref="ObservableAssertions{T}"/> stream expectation is not met.</summary>
public sealed class ObservableAssertionException(string message) : AssertionException(message);
