// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
