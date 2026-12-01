// Copyright (c) Grant Miller. Licensed under the MIT License.

// The shell's state that belongs to one flow of execution, and how a subshell or a pipeline stage gets its own. See
// docs/architecture.md.

using System;
using System.Collections.Generic;
using System.Linq;
using Topwater.Parsing;

namespace Topwater;

/// <summary>
/// The shell's state that belongs to one flow of execution: what a pipeline stage has of its own, and where it is in its script.
/// </summary>
/// <remarks>
/// <para>
/// The running flow's state is <c>Shell._state</c>; handing the baton to another flow swaps it (see <c>Shell.Enter</c>).
/// <see cref="Fork"/> gives a new stage its own copy: value fields by the clone, collections by a copy, and the few collections
/// that are only ever replaced whole are shared and say so with <see cref="SharedOnForkAttribute"/>. A field that is not in a
/// snapshot says so with <see cref="NotSavedAttribute"/>. ShellStateTests checks both for every field (a shared one by running
/// what changes it in a stage), and that a forked collection holds nothing mutable, so a new field can't be shared or dropped
/// by accident.
/// </para>
/// <para>
/// What all flows share stays on <see cref="Shell"/>: the history, the pid counter, the clock, the random state, the call's
/// budget and deadline, the loop count, the mounts, web access and the labels' session label and floor. ShellStateTests lists
/// those fields with the reason each is shared, and likewise Shell's statics and the fields of LabelFlow and VirtualFileSystem,
/// where the running labels and the umask live while a flow runs.
/// </para>
/// </remarks>
internal sealed class ShellState
{
    private const string Running = "where the running script is, which is back at its start between calls";

    /// <summary>
    /// What a subshell keeps to itself and gives back when it ends (see <see cref="VarState"/>).
    /// </summary>
    public VarState Vars = new();

    /// <summary>
    /// The file descriptors 3 and up opened by <c>exec 3&gt;file</c> or <c>exec 3&lt;file</c>: each a TextWriter or a StdinBuffer.
    /// The table is the flow's own; the files in it are shared, as a forked process shares open files.
    /// </summary>
    [NotSaved("open files end with the call")]
    public Dictionary<int, object> Fds = [];

    public List<string> DirStack = [];

    [NotSaved(Running)]
    public List<string> FuncNames = [];

    [NotSaved(Running)]
    public List<string> Sources = [];

    /// <summary>
    /// Whose name starts bash's own errors: a script file, bash -c, or a function's origin.
    /// </summary>
    [NotSaved(Running)]
    public List<(string Name, bool File)> ErrWhere = [];

    [NotSaved("where each function was defined, for its error messages; a snapshot keeps only the definitions")]
    public Dictionary<string, string> FuncWhere = [];

    public Dictionary<int, int> Jobs = [];

    /// <summary>
    /// The functions marked with <c>export -f name</c>, which a child bash (bash -c, a script) also gets.
    /// </summary>
    public HashSet<string> ExportedFunctions = [];

    /// <summary>
    /// The variables the shell itself created. Anything else in the environment came from the host and is exported.
    /// </summary>
    public HashSet<string> Unexported = new(StringComparer.Ordinal);

    [NotSaved(Running)]
    public Stack<Dictionary<string, (string? Value, string? Attrs)>> Locals = new();

    [NotSaved(Running)]
    public Stack<Dictionary<string, ShellArray?>> LocalArrays = new();

    public int LastExitCode;

    [NotSaved(Running)]
    public int Lineno;

    [NotSaved(Running)]
    public int Subshell;

    /// <summary>
    /// The flow's epoch: an array whose epoch differs is shared with another flow or a snapshot, so it is copied before it is
    /// written (see <c>Shell.Writable</c>).
    /// </summary>
    [NotSaved("a restored shell starts a new epoch")]
    public int Epoch;

    [NotSaved(Running)]
    public int LoopDepth;

    [NotSaved(Running)]
    public int CondDepth;

    [NotSaved(Running)]
    public int ScriptDepth;

    [NotSaved(Running)]
    public int SourceDepth;

    [NotSaved(Running)]
    public int ArithDepth;

    [NotSaved(Running)]
    public int ParamDepth;

    public int LastBg;

    /// <summary>
    /// What the parameter expansions running in this flow hold, counted against the call's string limit.
    /// </summary>
    [NotSaved(Running)]
    public long ParamChars;

    /// <summary>
    /// The arguments of the programs this flow is running, which a waiting stage holds.
    /// </summary>
    [NotSaved(Running)]
    public long HeldArgs;

    public string LastArg = "";

    [NotSaved("every call starts as bash")]
    public string Arg0 = "bash";

    /// <summary>
    /// The PATH the hash table was filled from; any change to PATH empties the table.
    /// </summary>
    [NotSaved("a restored shell empties its hash table")]
    public string? HashedFor;

    [SharedOnFork("replaced whole, never written in place")]
    public int[] PipeStatus = [];

    [NotSaved(Running)]
    public bool InErrTrap;

    [NotSaved(Running)]
    public bool InDebugTrap;

    public (int Optind, int Pos) Getopts;

    /// <summary>
    /// The deadline of the <c>timeout</c> the flow runs in, on the virtual clock.
    /// </summary>
    [NotSaved(Running)]
    public DateTime? VirtualDeadline;

    /// <summary>
    /// The labels of the running command and pipeline (<see cref="LabelFlow.Part"/>), which live in the shell's
    /// <see cref="LabelFlow"/> while the flow runs and are kept here while it waits.
    /// </summary>
    [NotSaved(Running)]
    public (Taint Current, Taint LastCommand, Taint Status, int Pipelines) Labels;

    /// <summary>
    /// Makes the state of a new pipeline stage: a subshell, with copies of everything it could change.
    /// </summary>
    /// <remarks>
    /// The caller has written the parts kept outside (<see cref="Labels"/>, <see cref="VarState.Umask"/>) into this state.
    /// </remarks>
    /// <returns>The stage's state.</returns>
    public ShellState Fork()
    {
        var f = (ShellState)this.MemberwiseClone();
        f.Vars = this.Vars.Copy();
        f.Fds = new(this.Fds);
        (f.DirStack, f.FuncNames, f.Sources, f.ErrWhere) = ([.. this.DirStack], [.. this.FuncNames], [.. this.Sources], [.. this.ErrWhere]);
        (f.FuncWhere, f.Jobs) = (new(this.FuncWhere), new(this.Jobs));
        (f.ExportedFunctions, f.Unexported) = ([.. this.ExportedFunctions], new(this.Unexported, StringComparer.Ordinal));
        f.Locals = new(this.Locals.Reverse().Select(d => new Dictionary<string, (string? Value, string? Attrs)>(d)));
        f.LocalArrays = new(this.LocalArrays.Reverse().Select(d => new Dictionary<string, ShellArray?>(d)));
        f.Subshell++;
        f.Epoch = Shell.NextEpoch(); // The stage shares the arrays: either side copies one before writing it (see Writable).
        return f;
    }
}

/// <summary>
/// The part of a flow's state that a subshell (<c>( )</c>, a script, <c>cmd &amp;</c>) keeps to itself: its variables,
/// options, functions, aliases, traps and directory. The rest of <see cref="ShellState"/> a subshell shares with its parent.
/// </summary>
internal sealed class VarState
{
    public string Cwd = "/";
    public Dictionary<string, string> Environment = new(StringComparer.Ordinal);
    public Dictionary<string, string> Aliases = new(StringComparer.Ordinal);

    /// <summary>
    /// The functions by name. The definitions are shared with a copy: they never change.
    /// </summary>
    public Dictionary<string, FunctionDef> Functions = new(StringComparer.Ordinal);

    [SharedOnFork("replaced whole, never written in place; a stage compares it by reference (Flow.ForkedPositional)")]
    public List<string> Positional = [];

    public bool Errexit, Pipefail, Nounset, Noglob, Xtrace, Noclobber, IfsUnset;

    public HashSet<string> Shopts =
        ["cmdhist", "complete_fullquote", "extquote", "force_fignore", "globasciiranges", "globskipdots", "hostcomplete", "interactive_comments", "patsub_replacement", "progcomp", "promptvars", "sourcepath"];

    public Dictionary<string, string> Traps = [];

    /// <summary>
    /// The arrays by name. The arrays themselves are shared with a copy and copied on their first write (see
    /// <c>Shell.Writable</c>), so a subshell or a pipeline stage doesn't copy every element just to start.
    /// </summary>
    public Dictionary<string, ShellArray> Arrays = new(StringComparer.Ordinal);

    /// <summary>
    /// The <c>declare</c> attributes by variable name: i integer, r readonly, l/u lower/upper case, n nameref, x exported.
    /// </summary>
    public Dictionary<string, string> VarAttrs = new(StringComparer.Ordinal);

    /// <summary>
    /// Bash's hash table: where each command name was found on PATH, and how often it was looked up since.
    /// </summary>
    [NotSaved("a restored shell empties its hash table")]
    public Dictionary<string, (string Path, int Hits)> Hashed = new(StringComparer.Ordinal);

    /// <summary>
    /// An upper bound on the characters that variables, aliases and traps hold, recounted exactly whenever it passes the limit.
    /// </summary>
    [NotSaved("recounted when a snapshot is restored")]
    public long VariableChars;

    /// <summary>
    /// The file mode mask, which lives in <see cref="VirtualFileSystem.Umask"/> while the flow runs and is kept here while it
    /// waits or its subshell runs.
    /// </summary>
    [NotSaved("the file system keeps it")]
    public int Umask;

    /// <summary>
    /// Copies everything a subshell could change.
    /// </summary>
    /// <returns>The copy.</returns>
    public VarState Copy()
    {
        var v = (VarState)this.MemberwiseClone();
        (v.Environment, v.Aliases, v.Functions, v.Traps, v.Arrays) = (new(this.Environment), new(this.Aliases), new(this.Functions), new(this.Traps), new(this.Arrays));
        (v.Shopts, v.VarAttrs, v.Hashed) = ([.. this.Shopts], new(this.VarAttrs), new(this.Hashed));
        return v;
    }
}

/// <summary>
/// Marks a collection in <see cref="ShellState"/> that a fork shares with the flow it came from, and why that is safe.
/// </summary>
[AttributeUsage(AttributeTargets.Field)]
internal sealed class SharedOnForkAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;
}

/// <summary>
/// Marks a field of <see cref="ShellState"/> that a snapshot does not keep, and why.
/// </summary>
[AttributeUsage(AttributeTargets.Field)]
internal sealed class NotSavedAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;
}
