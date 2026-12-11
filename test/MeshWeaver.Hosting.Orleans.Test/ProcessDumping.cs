using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using MeshWeaver.Connection.Orleans;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 Tests that write a dump of THIS test process run ALONE.
///
/// <para>Writing a dump of a process suspends every thread in it until the writer is done (createdump
/// attaches to each thread with ptrace). In this assembly that writer has taken 149 s for a 15.7 GB
/// dump (core PR run 48686235435, shard 2) and 63 s for a 12.5 GB one (main run 48647709753, shard 2).
/// Every test running in parallel in the same process was frozen for that long, and its 60 s
/// request timeouts fired on a clock that kept running while no thread could answer: the durable
/// stream consumer, the unresolvable-area and the stream re-attach tests went red at the end of the
/// freeze, with "Thread Pool execution stalled for 149 s" in the silo's own health log. The failure
/// was the parallel schedule, not the code those tests cover.</para>
///
/// <para>So every class whose tests can dump the process belongs to this collection, which xunit
/// runs after the parallel collections and with nothing else alongside it.
/// <see cref="ProcessDumpingTestsRunAlone"/> finds those classes from the test assembly's IL — following
/// calls through any helper, base class or closure inside this assembly — and reds one left outside the
/// collection. What it cannot see is a writer reached only through an object handed in from outside the
/// test's own call graph (a DI-resolved service, a fixture's injected instance).</para>
///
/// <para><b>The DI-resolved writers, and why a fixture's silo stop does not dump.</b> Every Orleans
/// fixture's silo resolves two product types that hold the dump writer:
/// <see cref="IoPoolSiloTeardown"/>, which dumps only when its join EXPIRED over a synchronous leaf (a leaf
/// that ignored its token — a defect, and its stack is that defect's attribution), never on an orderly
/// stop (pinned by <c>IoPoolSiloTeardownTest.AnOrderlyStop_WritesNoDumpOfTheProcess</c> and its positive
/// control); and <see cref="ThreadPoolWorkerStacks"/>, read only by the process-liveness heartbeat, which
/// the HOST arms and no test host does. <see cref="ProcessDumpingTestsRunAlone.EveryProductHolderOfTheDumpWriter_IsAccountedFor"/>
/// reds a third holder until its shutdown behaviour is pinned the same way. Measured before this
/// collection existed (core runs 47903177969, 48647709753, 48686235435): every one of the 13–15
/// <c>mw-stacks-*</c> dumps per Orleans shard fell inside a test of a class now in this collection, none
/// inside a fixture's teardown; after it (#8837's run 48724832960, shard 0): 14 dumps, all inside this
/// collection, with no parallel test running.</para>
/// </summary>
[CollectionDefinition(nameof(ProcessDumping), DisableParallelization = true)]
public sealed class ProcessDumping;

/// <summary>
/// Pins <see cref="ProcessDumping"/>: every test class that reaches a dump writer of this process is in
/// the non-parallel collection, and the collection really is non-parallel.
/// </summary>
public class ProcessDumpingTestsRunAlone
{
    /// <summary>
    /// The members through which a test can write a dump of its own process: the dump writer itself,
    /// and the constructors of every type whose default configuration takes one.
    /// </summary>
    private static readonly Type[] DumpingTypes =
    [
        typeof(BlockedThreadStacks),
        typeof(ThreadPoolWorkerStacks),
        typeof(IoPoolSiloTeardown),
    ];

    [Fact]
    public void TheCollection_DisablesParallelization()
    {
        var disabled = typeof(ProcessDumping).GetCustomAttribute<CollectionDefinitionAttribute>()
            is { DisableParallelization: true };
        disabled.Should().BeTrue(
            "the collection must be declared here and must disable parallelization: a dump suspends every "
            + "thread of the process, so nothing may run beside the test that takes it");
    }

    [Fact]
    public void EveryTestClassThatCanDumpTheProcess_IsInTheCollection()
    {
        var dumping = DumpingTestClasses().ToArray();

        dumping.Should().Contain(typeof(ThreadPoolWorkerStacksTest),
            "the scan must find a class known to dump the process, or it proves nothing about the others");

        var outside = dumping
            .Where(type => type.GetCustomAttribute<CollectionAttribute>()?.Name != nameof(ProcessDumping))
            .Select(type => type.Name)
            .ToArray();
        outside.Should().BeEmpty(
            "a class that can dump this process freezes every test running beside it for as long as the dump takes; "
            + "mark it [Collection(nameof(ProcessDumping))]: {0}", string.Join(", ", outside));
    }

    [Fact]
    public void ATestClassThatDumpsNothing_IsNotFlagged()
    {
        var dumping = DumpingTestClasses().ToArray();
        dumping.Should().NotContain(typeof(ProcessDumpingTestsRunAlone),
            "this guard names the dumping types only by typeof/nameof and constructs none of them");
        dumping.Should().NotContain(typeof(StreamReattachHoldsAChangeMidAttachTest),
            "a class whose call graph reaches no dump writer must not be flagged, or the scan flags everything");
    }

    /// <summary>
    /// The writers this IL scan cannot see: a PRODUCT type holding the dump writer, resolved from DI inside a
    /// fixture's silo. Each one is accounted for here only once what makes it dump is pinned — so an orderly
    /// silo stop, which every fixture runs beside the parallel collections, never dumps the process.
    /// </summary>
    [Fact]
    public void EveryProductHolderOfTheDumpWriter_IsAccountedFor()
    {
        string[] accountedFor =
        [
            // Dumps only on an EXPIRED join (a defect); an orderly stop does not —
            // IoPoolSiloTeardownTest.AnOrderlyStop_WritesNoDumpOfTheProcess + its positive control.
            nameof(IoPoolSiloTeardown),
            // Read only by the process-liveness heartbeat, which the host arms (AddProcessLivenessHeartbeat)
            // and no test host does.
            nameof(ThreadPoolWorkerStacks),
        ];
        var holders = typeof(BlockedThreadStacks).Assembly.GetTypes()
            .Where(type => type != typeof(BlockedThreadStacks)
                           && type.GetFields(Declared).Any(field => field.FieldType == typeof(BlockedThreadStacks)))
            .Select(type => Outermost(type).Name)
            .Distinct()
            .ToArray();

        holders.Should().Contain(nameof(IoPoolSiloTeardown),
            "the scan must find the holder every fixture silo resolves, or it proves nothing about a new one");
        holders.Except(accountedFor).Should().BeEmpty(
            "a product type holding the dump writer is resolved inside every fixture's silo, where the IL scan "
            + "above cannot see it; pin that an orderly stop does not make it dump, then account for it here: {0}",
            string.Join(", ", holders.Except(accountedFor)));
    }

    /// <summary>
    /// The top-level test classes whose IL — their own, a nested closure's, or that of any method in this
    /// assembly they call, transitively — constructs a dumping type or calls its dump writer.
    /// </summary>
    private static IEnumerable<Type> DumpingTestClasses()
    {
        var assembly = typeof(ProcessDumpingTestsRunAlone).Assembly;
        return assembly.GetTypes()
            .Where(type => Reaches(type))
            .Select(Outermost)
            .Distinct();
    }

    private static Type Outermost(Type type)
    {
        while (type.DeclaringType is { } outer)
            type = outer;
        return type;
    }

    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                          | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static bool Reaches(Type type)
    {
        var verdicts = new Dictionary<MethodBase, bool>();
        return type.GetMethods(Declared).Cast<MethodBase>()
            .Concat(type.GetConstructors(Declared))
            .Any(method => Reaches(method, verdicts));
    }

    /// <summary>
    /// Whether <paramref name="method"/> reaches a dump writer, following calls into methods of this test
    /// assembly. A method on the current path counts as not reaching (a cycle adds nothing new).
    /// </summary>
    private static bool Reaches(MethodBase method, Dictionary<MethodBase, bool> verdicts)
    {
        if (verdicts.TryGetValue(method, out var known))
            return known;
        verdicts[method] = false;
        var testModule = typeof(ProcessDumpingTestsRunAlone).Module;
        var reaches = CalledMembers(method).Any(called =>
            IsDumpWriter(called)
            || (called.Module == testModule && Reaches(Definition(called), verdicts)));
        verdicts[method] = reaches;
        return reaches;
    }

    /// <summary>The generic definition a constructed method's IL is read from.</summary>
    private static MethodBase Definition(MethodBase method) =>
        method is MethodInfo { IsGenericMethod: true, IsGenericMethodDefinition: false } info
            ? info.GetGenericMethodDefinition()
            : method;

    private static bool IsDumpWriter(MethodBase member) =>
        member.DeclaringType is { } declaring
        && DumpingTypes.Contains(declaring)
        && (member is ConstructorInfo || member.Name == nameof(BlockedThreadStacks.WriteDumpOfThisProcess));

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => field.GetValue(null))
        .OfType<OpCode>()
        .ToDictionary(code => code.Value);

    /// <summary>Every method or constructor <paramref name="method"/>'s IL calls, constructs or loads (ldftn).</summary>
    private static IEnumerable<MethodBase> CalledMembers(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray() ?? [];
        var genericTypeArgs = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
        var genericMethodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var at = 0;
        while (at < il.Length)
        {
            short value = il[at] == 0xFE && at + 1 < il.Length ? (short)(0xFE00 | il[at + 1]) : il[at];
            if (!OpCodesByValue.TryGetValue(value, out var code))
                throw new InvalidOperationException($"unknown IL opcode 0x{value:X} at {at} in {method.DeclaringType}.{method.Name}");
            at += code.Size;
            if (code.OperandType == OperandType.InlineMethod && at + 4 <= il.Length)
            {
                var token = BitConverter.ToInt32(il, at);
                MethodBase? resolved;
                try
                {
                    resolved = method.Module.ResolveMethod(token, genericTypeArgs, genericMethodArgs);
                }
                catch (ArgumentException)
                {
                    resolved = null;
                }
                if (resolved is not null)
                    yield return resolved;
            }
            at += OperandSize(code, il, at);
        }
    }

    private static int OperandSize(OpCode code, byte[] il, int at) => code.OperandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
        _ => 4,
    };
}
