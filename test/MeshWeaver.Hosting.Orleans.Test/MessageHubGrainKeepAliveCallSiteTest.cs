using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// #9566 (review on #9241): the keep-alive timer must hand the run's DECLARED bound to the cap decision. The
/// decision itself (<c>MessageHubGrain.KeepAliveCapExceeded</c>) is driven by <c>MessageHubGrainKeepAliveBoundTest</c>;
/// what no behavioural test reaches is the CALL inside the grain-timer lambda in <c>OnActivateAsync</c> - it fires
/// once a minute on a live Orleans activation and reads the wall clock directly, so a test cannot advance it. A
/// call site that went back to passing the 30-minute constant would therefore leave every pure-rule test green and
/// make the declared bound inert, which is exactly what the review asked to have confirmed.
///
/// <para>So the call site is pinned the way this project already pins call sites it cannot drive
/// (<c>GrainActivationSiteRatchetGuard</c>): the source of the grain is read with comments and string literals
/// masked, the keep-alive timer registration is cut out, and its call to the decision must pass the RAW run-bound
/// field. The detector is itself proven against sources that regress the call (the constant, a literal, an inline
/// re-implementation, a mention in a comment), so it cannot pass on no evidence.</para>
/// </summary>
public class MessageHubGrainKeepAliveCallSiteTest
{
    private const string TimerAnchor = "_keepAliveTimer = this.RegisterGrainTimer(";

    // The shape the timer has on main: the field is read once, raw, and handed to the decision.
    private const string Correct = @"
        _keepAliveTimer = this.RegisterGrainTimer(
            _ =>
            {
                if (Volatile.Read(ref _activeOperations) > 0)
                {
                    var runBoundTicks = Volatile.Read(ref _runBoundTicks);
                    if (KeepAliveCapExceeded(Volatile.Read(ref _longRunningStartedTicks), DateTime.UtcNow.Ticks, runBoundTicks))
                    {
                        TryDeactivateOnIdle();
                    }
                    else
                        TryDelayDeactivation(TimeSpan.FromMinutes(10));
                }
                return Task.CompletedTask;
            },
            new GrainTimerCreationOptions { Period = TimeSpan.FromMinutes(1) });";

    [Fact]
    public void TheRealKeepAliveTimer_HandsTheRawRunBoundFieldToTheCapDecision()
    {
        var file = Path.Combine(RepoPaths.Root, "src", "MeshWeaver.Hosting.Orleans", "MessageHubGrain.cs");
        Assert.True(File.Exists(file), $"the grain must exist for this pin to mean anything: {file}");

        var ok = TimerPassesTheRunBound(File.ReadAllText(file), out var why);

        Assert.True(ok,
            "The keep-alive timer in MessageHubGrain.OnActivateAsync no longer hands the run's declared bound "
            + "(the raw _runBoundTicks field) to KeepAliveCapExceeded - a hold that declared more than 30 minutes "
            + "would be torn down at the default cap again (#9159, #9566). " + why);
    }

    [Fact]
    public void TheDetector_AcceptsTheShapeTheTimerHasOnMain()
    {
        var ok = TimerPassesTheRunBound(Correct, out var why);
        Assert.True(ok, why);
    }

    [Theory]
    [InlineData("MaxLongRunningOperationDuration.Ticks")]
    [InlineData("TimeSpan.FromMinutes(30).Ticks")]
    [InlineData("0")]
    public void TheDetector_RejectsATimerThatPassesAnythingButTheField(string third)
    {
        // The regression the review of #9241 asked about: the call site hands the default cap, not the bound.
        var regressed = Mutate(Correct, "DateTime.UtcNow.Ticks, runBoundTicks", "DateTime.UtcNow.Ticks, " + third);

        var ok = TimerPassesTheRunBound(regressed, out var why);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(why));
    }

    [Fact]
    public void TheDetector_RejectsATimerThatReimplementsTheFallBackInlineInsteadOfUsingTheDecision()
    {
        // Behaviourally the old inline expression - but it is no longer the decision the other tests drive, so a
        // change to it could slip past them. The timer must go through KeepAliveCapExceeded.
        var regressed = Mutate(Correct,
            "KeepAliveCapExceeded(Volatile.Read(ref _longRunningStartedTicks), DateTime.UtcNow.Ticks, runBoundTicks)",
            "LongRunningOperationCapExceeded(Volatile.Read(ref _longRunningStartedTicks), DateTime.UtcNow.Ticks, "
            + "runBoundTicks == 0 ? MaxLongRunningOperationDuration.Ticks : runBoundTicks)");

        var ok = TimerPassesTheRunBound(regressed, out var why);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(why));
    }

    [Fact]
    public void TheDetector_IsNotSatisfiedByAMentionInAComment()
    {
        var regressed = Mutate(Correct,
            "if (KeepAliveCapExceeded(Volatile.Read(ref _longRunningStartedTicks), DateTime.UtcNow.Ticks, runBoundTicks))",
            "// KeepAliveCapExceeded(x, y, runBoundTicks)\n"
            + "                    if (LongRunningOperationCapExceeded(Volatile.Read(ref _longRunningStartedTicks), "
            + "DateTime.UtcNow.Ticks, MaxLongRunningOperationDuration.Ticks))");

        var ok = TimerPassesTheRunBound(regressed, out var why);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(why));
    }

    [Fact]
    public void TheDetector_RejectsASourceWithNoKeepAliveTimer()
    {
        var ok = TimerPassesTheRunBound("public class SomethingElse { }", out var why);

        Assert.False(ok);
        Assert.Contains(TimerAnchor, why);
    }

    private static string Mutate(string source, string from, string to)
    {
        Assert.Contains(from, source);
        return source.Replace(from, to);
    }

    /// <summary>
    /// True when, in the keep-alive timer registration of <paramref name="source"/>, the call to
    /// <c>KeepAliveCapExceeded</c> receives the raw <c>_runBoundTicks</c> field (directly, or through the local it
    /// was read into) as its third argument, and nothing in the timer calls the plain cap rule around it.
    /// </summary>
    private static bool TimerPassesTheRunBound(string source, out string why)
    {
        var code = Mask(source);
        var anchor = code.IndexOf(TimerAnchor, StringComparison.Ordinal);
        if (anchor < 0)
        {
            why = $"No '{TimerAnchor}' registration was found in the grain source - the keep-alive timer moved or "
                + "was renamed; move this pin with it.";
            return false;
        }

        if (!TryBalanced(code, anchor + TimerAnchor.Length - 1, out var timer))
        {
            why = "The keep-alive timer registration has no closing parenthesis in the masked source.";
            return false;
        }

        var call = Regex.Match(timer, @"\bKeepAliveCapExceeded\s*\(");
        if (!call.Success)
        {
            why = "The keep-alive timer does not call KeepAliveCapExceeded - the decision the tests drive is not "
                + "the one the timer takes.";
            return false;
        }

        if (!TryBalanced(timer, call.Index + call.Length - 1, out var args))
        {
            why = "The call to KeepAliveCapExceeded has no closing parenthesis.";
            return false;
        }

        var parts = SplitArguments(args);
        if (parts.Count != 3)
        {
            why = $"KeepAliveCapExceeded takes (startedTicks, nowTicks, runBoundTicks); the timer passes {parts.Count} arguments.";
            return false;
        }

        var third = Squash(parts[2]);
        var read = Regex.Match(timer,
            @"\b(?:var|long)\s+(?<local>[A-Za-z_]\w*)\s*=\s*Volatile\s*\.\s*Read\s*\(\s*ref\s+_runBoundTicks\s*\)\s*;");
        var passesTheField = third == Squash("Volatile.Read(ref _runBoundTicks)")
            || (read.Success && third == read.Groups["local"].Value);
        if (!passesTheField)
        {
            why = $"The timer passes '{parts[2]}' as the run bound; it must pass Volatile.Read(ref _runBoundTicks), "
                + "raw - the fall-back to the default cap for 0 lives inside KeepAliveCapExceeded.";
            return false;
        }

        if (Regex.IsMatch(timer, @"\bLongRunningOperationCapExceeded\s*\("))
        {
            why = "The keep-alive timer also calls LongRunningOperationCapExceeded directly - a second, untested "
                + "decision beside the one the tests drive.";
            return false;
        }

        why = "";
        return true;
    }

    private static string Squash(string text) => Regex.Replace(text, @"\s+", "");

    // The text between the '(' at <open> and its matching ')'.
    private static bool TryBalanced(string code, int open, out string span)
    {
        span = "";
        if (open < 0 || open >= code.Length || code[open] != '(')
            return false;
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            if (code[i] == '(')
                depth++;
            else if (code[i] == ')' && --depth == 0)
            {
                span = code.Substring(open + 1, i - open - 1);
                return true;
            }
        }
        return false;
    }

    // Top-level comma split of an argument list.
    private static List<string> SplitArguments(string args)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case '(':
                case '[':
                case '{':
                    depth++;
                    break;
                case ')':
                case ']':
                case '}':
                    depth--;
                    break;
                case ',' when depth == 0:
                    parts.Add(args.Substring(start, i - start).Trim());
                    start = i + 1;
                    break;
            }
        }
        parts.Add(args.Substring(start).Trim());
        return parts;
    }

    /// <summary>Blanks comments and string/char literals so prose and quoted code are not read as code.</summary>
    private static string Mask(string text)
    {
        var sb = new StringBuilder(text);
        var i = 0;
        while (i < text.Length)
        {
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                    sb[i++] = ' ';
            }
            else if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                while (i < text.Length && !(i + 1 < text.Length && text[i] == '*' && text[i + 1] == '/'))
                    sb[i++] = ' ';
                if (i + 1 < text.Length)
                {
                    sb[i++] = ' ';
                    sb[i++] = ' ';
                }
            }
            else if (text[i] == '"' || text[i] == '\'')
            {
                var quote = text[i];
                sb[i++] = ' ';
                while (i < text.Length && text[i] != quote)
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                        sb[i++] = ' ';
                    if (i < text.Length)
                        sb[i++] = ' ';
                }
                if (i < text.Length)
                    sb[i++] = ' ';
            }
            else
                i++;
        }
        return sb.ToString();
    }
}
