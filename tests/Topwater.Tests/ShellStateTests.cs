// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Every piece of the shell's state is classified: a flow's own (ShellState), which a pipeline stage or a subshell copies and
/// a snapshot keeps unless it says why not, or shared by all flows on purpose (a field of Shell listed here).
/// </summary>
public class ShellStateTests
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary>
    /// The fields of Shell that are not a flow's own: every flow (pipeline stage, subshell) sees the same one.
    /// </summary>
    private static readonly Dictionary<string, string> s_sharedByShell = new()
    {
        ["_state"] = "the running flow's state itself",
        ["_commands"] = "the registered commands belong to the machine",
        ["_builtinNames"] = "fixed when the shell is made",
        ["_history"] = "the session's history, which every flow adds to",
        ["_historyChars"] = "counts _history",
        ["_nextPid"] = "pids are unique across the machine",
        ["_secondsBase"] = "the machine's clock",
        ["_virtualNow"] = "the machine's clock",
        ["_random"] = "one random sequence, so a run is the same every time",
        ["_procSubCount"] = "names of process substitution files are unique across the machine",
        ["_gate"] = "one call at a time on the machine",
        ["_running"] = "which flow holds the baton",
        ["_budget"] = "the call's budget, which all stages share (CallBudget)",
        ["_totalIterations"] = "the call's loop limit, which all stages share",
        ["_deadlineReads"] = "the call's deadline, which all stages share",
        ["_callDeadline"] = "the call's deadline, which all stages share",
        ["_callBudget"] = "the call's cancellation, which all stages share",
        ["_callActivity"] = "the call's telemetry span",
        ["_callLimit"] = "the limit that stopped the call",
        ["_callFault"] = "the fault that stopped the call",
        ["_overflowRing"] = "the output overflow files, which belong to the machine",
        ["_overflowNumber"] = "the output overflow files, which belong to the machine",
        ["_overflowThisCall"] = "the output overflow files, which belong to the machine",
        ["_paramWords"] = "a parse cache",
        ["_mounts"] = "the mounts belong to the machine",
        ["<Options>k__BackingField"] = "fixed when the shell is made",
        ["<Fs>k__BackingField"] = "the machine's files",
        ["<Effects>k__BackingField"] = "the host's approvals",
        ["<Labels>k__BackingField"] = "the session label; a flow's running labels are ShellState.Labels",
        ["<AuditTrail>k__BackingField"] = "one audit chain per shell",
        ["<Recorder>k__BackingField"] = "the recording, which every call is added to",
        ["<Web>k__BackingField"] = "the web session, which belongs to the machine",
    };

    [Fact]
    public void EveryFieldOfShellIsStateOrSharedOnPurpose()
    {
        var fields = typeof(Shell).GetFields(Fields).Select(f => f.Name).Order(StringComparer.Ordinal).ToList();
        var unlisted = fields.Except(s_sharedByShell.Keys).ToList();
        Assert.True(unlisted.Count == 0, $"Shell has fields that are neither in ShellState nor listed here as shared on purpose: {string.Join(", ", unlisted)}. Move a flow's own state into ShellState (src/Topwater/Shell/State.cs), or list the field with why every flow shares it.");
        Assert.Empty(s_sharedByShell.Keys.Except(fields));
    }

    [Fact]
    public void ForkCopiesEveryCollectionUnlessItIsSharedOnPurpose()
    {
        var state = new ShellState();
        state.Locals.Push(new() { ["x"] = ("1", null) });
        state.LocalArrays.Push(new() { ["a"] = null });
        SetValues(state);
        SetValues(state.Vars);
        var fork = state.Fork();
        CheckCopied(state, fork);
        CheckCopied(state.Vars, fork.Vars);
        Assert.NotSame(state.Locals.Peek(), fork.Locals.Peek());
        Assert.NotSame(state.LocalArrays.Peek(), fork.LocalArrays.Peek());
        Assert.Equal(state.Subshell + 1, fork.Subshell);
        Assert.NotEqual(state.Epoch, fork.Epoch);

        var copy = state.Vars.Copy();
        CheckCopied(state.Vars, copy);

        // Fork copies a stack a level at a time: every frame of the copy is its own.
        foreach (var f in typeof(ShellState).GetFields(Fields).Where(f => IsGeneric(f.FieldType, typeof(Stack<>))))
        {
            var (a, b) = (((IEnumerable)f.GetValue(state)!).Cast<object>().ToList(), ((IEnumerable)f.GetValue(fork)!).Cast<object>().ToList());
            Assert.True(a.Count > 0 && a.Zip(b).All(p => !ReferenceEquals(p.First, p.Second)), $"ShellState.{f.Name}: a frame is shared with the fork");
        }
    }

    // What a forked collection may hold without a copy of its own: values that never change, and these.
    private static readonly Dictionary<Type, string> s_sharedElements = new()
    {
        [typeof(ShellArray)] = "copied on its first write, by epoch (Shell.Writable)",
        [typeof(Topwater.Parsing.FunctionDef)] = "a parsed definition, never changed",
        [typeof(object)] = "Fds: an open file (writer or buffer), which a forked process shares too",
    };

    /// <summary>
    /// Fork copies a collection one level deep, so a collection of mutable collections (a Dictionary of Lists) would still be
    /// shared underneath. Every element type must be immutable or listed above with why sharing it is safe.
    /// </summary>
    [Fact]
    public void NoForkedCollectionHoldsMutableValues()
    {
        var bad = new List<string>();
        foreach (var t in new[] { typeof(ShellState), typeof(VarState) })
        {
            foreach (var f in t.GetFields(Fields).Where(f => !f.FieldType.IsValueType && f.FieldType != typeof(string) && f.FieldType != typeof(VarState)))
            {
                // A stack's frames are copied one by one (checked above), so it is their contents that count.
                var type = IsGeneric(f.FieldType, typeof(Stack<>)) ? f.FieldType.GetGenericArguments()[0] : f.FieldType;
                var elements = type.IsArray ? [type.GetElementType()!] : type.IsGenericType ? type.GetGenericArguments() : [];
                Assert.True(type.IsArray || type.IsGenericType, $"{t.Name}.{f.Name}: Fork can't see inside a {type.Name}");
                bad.AddRange(elements.Where(e => !Immutable(e)).Select(e => $"{t.Name}.{f.Name} holds {e.Name}"));
            }
        }

        Assert.True(bad.Count == 0, "forked collections hold values a fork would share: " + string.Join(", ", bad));
    }

    private static bool IsGeneric(Type t, Type definition) => t.IsGenericType && t.GetGenericTypeDefinition() == definition;

    private static bool Immutable(Type t) =>
        s_sharedElements.ContainsKey(t) || t == typeof(string) || t.IsPrimitive || t.IsEnum
        || (t.IsValueType && (!t.IsGenericType || t.GetGenericArguments().All(Immutable)) && t.GetFields(Fields).All(f => Immutable(f.FieldType)));

    /// <summary>
    /// The scripts that change each [SharedOnFork] field; sharing one is only safe if they replace it rather than write into it.
    /// </summary>
    private static readonly Dictionary<string, string> s_sharedOnForkChanges = new()
    {
        [nameof(VarState.Positional)] = "set -- x y z; shift; set -- \"$@\" w",
        [nameof(ShellState.PipeStatus)] = "true | false; false | true | false",
    };

    /// <summary>
    /// A [SharedOnFork] field is shared because it is only ever replaced whole. Run what changes it, at the top, in a subshell
    /// and in a pipeline stage, and the object the parent held before must still hold what it did.
    /// </summary>
    [Fact]
    public async Task SharedOnForkFieldsAreNeverWrittenInPlaceAsync()
    {
        var marked = new[] { typeof(ShellState), typeof(VarState) }.SelectMany(t => t.GetFields(Fields))
            .Where(f => f.GetCustomAttribute<SharedOnForkAttribute>() != null).ToList();
        var untested = marked.Select(f => f.Name).Except(s_sharedOnForkChanges.Keys).ToList();
        Assert.True(untested.Count == 0, $"add a script that changes {string.Join(", ", untested)} to s_sharedOnForkChanges");
        var field = typeof(Shell).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var f in marked)
        {
            var change = s_sharedOnForkChanges[f.Name];
            foreach (var script in new[] { change, $"( {change} )", $"{{ {change}; }} | cat" })
            {
                var sh = new Shell();
                await sh.RunAsync($"set -- a b c; true & false | true; {change}");
                var state = (ShellState)field.GetValue(sh)!;
                var held = f.GetValue(f.DeclaringType == typeof(VarState) ? state.Vars : state)!;
                var before = Dump(held);
                await sh.RunAsync(script);
                Assert.True(before == Dump(held), $"{f.DeclaringType!.Name}.{f.Name} is marked [SharedOnFork] but `{script}` wrote into it: copy it in Fork instead");
            }
        }
    }

    private static string Dump(object? o) => o is IEnumerable e and not string ? "[" + string.Join(",", e.Cast<object>().Select(Dump)) + "]" : $"{o}";

    /// <summary>
    /// Per-flow state can also hide in statics and in the objects a flow uses outside Shell: the labels (LabelFlow) and the
    /// file system's umask and user. Each field there is a flow's own (kept in ShellState while the flow waits) or listed
    /// with why every flow may share it.
    /// </summary>
    private static readonly Dictionary<string, string> s_outsideShell = new()
    {
        ["Shell.s_epochs"] = "the counter that makes epochs unique across shells",
        ["Shell.s_commandDepth"] = "an AsyncLocal: a stage's async flow starts at its parent's depth and keeps its own changes",
        ["Shell.s_gateHolds"] = "an AsyncLocal: the call gates this async flow holds; a stage runs inside its pipeline's call",
        ["LabelFlow.Options"] = "fixed when the shell is made",
        ["LabelFlow.<shell>P"] = "the shell it belongs to",
        ["LabelFlow.Current"] = "a flow's own: kept in ShellState.Labels (LabelFlow.Part) while the flow waits",
        ["LabelFlow.LastCommand"] = "a flow's own: kept in ShellState.Labels (LabelFlow.Part) while the flow waits",
        ["LabelFlow.Status"] = "a flow's own: kept in ShellState.Labels (LabelFlow.Part) while the flow waits",
        ["LabelFlow._pipelines"] = "a flow's own: kept in ShellState.Labels (LabelFlow.Part) while the flow waits",
        ["LabelFlow.Session"] = "the session label, which every call raises",
        ["LabelFlow.Floor"] = "the call's floor, which only rises: a stage that raises it raises it for the whole call, which is stricter, never weaker",
        ["LabelFlow.Active"] = "whether a call is running, true for all of it; As() sets it only for the host's writes between calls",
        ["LabelFlow.Blocked"] = "the call's first block, for the call's trailer",
        ["LabelFlow._calls"] = "how deeply calls nest; a stage runs inside its pipeline's call",
        ["VirtualFileSystem.<Umask>k__BackingField"] = "a flow's own: kept in VarState.Umask while the flow waits",
        ["VirtualFileSystem._runAs"] = "an AsyncLocal: the call's user, the same for every stage",
        ["VirtualFileSystem._root"] = "the machine's files",
        ["VirtualFileSystem.<Clock>k__BackingField"] = "the machine's clock",
        ["VirtualFileSystem._entries"] = "counts the machine's files",
        ["VirtualFileSystem.<UsedBytes>k__BackingField"] = "counts the machine's files",
        ["VirtualFileSystem.<Capacity>k__BackingField"] = "the machine's disk size",
        ["VirtualFileSystem.Flow"] = "the shell's LabelFlow, classified above",
        ["VirtualFileSystem.MountOf"] = "the machine's mounts",
        ["VirtualFileSystem.Owner"] = "the shell that owns the files",
    };

    [Fact]
    public void StaticsAndPerFlowHelpersAreClassifiedToo()
    {
        const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var names = typeof(Shell).GetFields(Statics)
            .Where(f => !f.IsLiteral && (!f.IsInitOnly || IsGeneric(f.FieldType, typeof(AsyncLocal<>))))
            .Select(f => "Shell." + f.Name)
            .Concat(typeof(LabelFlow).GetFields(Fields).Select(f => "LabelFlow." + f.Name))
            .Concat(typeof(VirtualFileSystem).GetFields(Fields).Select(f => "VirtualFileSystem." + f.Name))
            .Order(StringComparer.Ordinal).ToList();
        var unlisted = names.Except(s_outsideShell.Keys).ToList();
        Assert.True(unlisted.Count == 0, $"not classified as a flow's own or shared: {string.Join(", ", unlisted)}. Keep a flow's own state in ShellState, or list the field here with why every flow may share it.");
        Assert.Empty(s_outsideShell.Keys.Except(names));
    }

    // Gives every value field a value that isn't its default, so a copy that dropped one shows.
    private static void SetValues(object state)
    {
        foreach (var f in state.GetType().GetFields(Fields))
        {
            object? value = f.FieldType == typeof(int) ? 7 : f.FieldType == typeof(long) ? 7L : f.FieldType == typeof(bool) ? true
                : f.FieldType == typeof(string) ? "seven" : f.FieldType == typeof(DateTime?) ? (DateTime?)DateTime.UnixEpoch : null;
            if (value != null)
            {
                f.SetValue(state, value);
            }
        }
    }

    private static void CheckCopied(object from, object to)
    {
        foreach (var f in from.GetType().GetFields(Fields))
        {
            object? a = f.GetValue(from), b = f.GetValue(to);
            if (f.FieldType.IsValueType || f.FieldType == typeof(string))
            {
                if (f.Name is not (nameof(ShellState.Subshell) or nameof(ShellState.Epoch)))
                {
                    Assert.True(Equals(a, b), $"{f.DeclaringType!.Name}.{f.Name} changed in the copy");
                }
            }
            else if (f.GetCustomAttribute<SharedOnForkAttribute>() != null)
            {
                Assert.True(ReferenceEquals(a, b), $"{f.DeclaringType!.Name}.{f.Name} is marked SharedOnFork but the copy has its own");
            }
            else
            {
                Assert.True(a != null && !ReferenceEquals(a, b), $"{f.DeclaringType!.Name}.{f.Name} is shared with the copy: copy it in Fork (or VarState.Copy), or mark it [SharedOnFork] with why that is safe");
            }
        }
    }

    [Fact]
    public async Task ASnapshotKeepsEveryFieldNotMarkedNotSavedAsync()
    {
        var sh = new Shell();
        var r = await sh.RunAsync("""
            cd /tmp; pushd /var >/dev/null; alias ll='ls -l'; f() { :; }; export -f f; mine=1; declare -i n=2; a=(x y)
            shopt -s nullglob; trap 'echo hi' USR1; set -- one two; true & getopts ab o -a; unset IFS
            echo last | cat; (exit 3)
            """);
        Assert.Equal(3, r.ExitCode);
        var field = typeof(Shell).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = (ShellState)field.GetValue(sh)!;
        var v = before.Vars;
        (v.Errexit, v.Pipefail, v.Nounset, v.Noglob, v.Xtrace, v.Noclobber) = (true, true, true, true, true, true); // A call ends with them off.

        var restored = new Shell();
        restored.Restore(sh.Snapshot());
        var after = (ShellState)field.GetValue(restored)!;
        CheckSaved(before, after, new ShellState());
        CheckSaved(before.Vars, after.Vars, new VarState());
    }

    private static void CheckSaved(object before, object after, object fresh)
    {
        foreach (var f in before.GetType().GetFields(Fields))
        {
            if (f.GetCustomAttribute<NotSavedAttribute>() != null || f.FieldType == typeof(VarState))
            {
                continue;
            }

            object? a = f.GetValue(before), b = f.GetValue(after);
            Assert.False(Same(a, f.GetValue(fresh)), $"the test doesn't set {f.DeclaringType!.Name}.{f.Name}: make the script above change it");
            Assert.True(Same(a, b), $"{f.DeclaringType!.Name}.{f.Name} doesn't survive a snapshot: save it (Shell.CaptureState, ApplyState, SavedState), or mark it [NotSaved] with why");
        }
    }

    // Deep equality, ignoring the order of dictionaries and sets.
    private static bool Same(object? a, object? b)
    {
        switch (a, b)
        {
            case (null, null):
                return true;
            case (null, _) or (_, null):
                return false;
            case (string x, string y):
                return x == y;
            case (ShellArray x, ShellArray y):
                return x.Assoc == y.Assoc && x.Next == y.Next && Same(x.Items, y.Items);
            case (IDictionary x, IDictionary y):
                return x.Count == y.Count && x.Keys.Cast<object>().All(k => y.Contains(k) && Same(x[k], y[k]));
            case (IEnumerable x, IEnumerable y) when a.GetType().IsGenericType && a.GetType().GetGenericTypeDefinition() == typeof(HashSet<>):
                var ys = y.Cast<object>().ToList();
                return x.Cast<object>().Count() == ys.Count && x.Cast<object>().All(ys.Contains);
            case (IEnumerable x, IEnumerable y):
                var (xl, yl) = (x.Cast<object>().ToList(), y.Cast<object>().ToList());
                return xl.Count == yl.Count && xl.Zip(yl).All(p => Same(p.First, p.Second));
            default:
                return Equals(a, b);
        }
    }
}
