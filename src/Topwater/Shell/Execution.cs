// Copyright (c) Grant Miller. Licensed under the MIT License.

// The shell's execution of scripts, lists, jobs, pipelines, compound commands and [[ ]]. See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Parsing;

namespace Topwater;

public sealed partial class Shell
{
    // ---------- scripts ----------

    /// <summary>
    /// Parses and runs the text of a script.
    /// </summary>
    /// <param name="process">Set for a new bash process, which sees only exported variables and functions.</param>
    /// <param name="sourced">The file that <c>source</c> is running, for <c>BASH_SOURCE</c>.</param>
    internal async Task<int> RunScriptTextAsync(string text, Io io, bool subshell, CancellationToken ct, List<string>? positional = null,
        NewProcess? process = null, string? sourced = null, bool eval = false, bool substitution = false)
    {
        Script script;
        try { script = Parser.Parse(text, eval || substitution ? Math.Max(this._lineno, 1) : 1); }
        catch (ParseException e) when (eval)
        {
            var at = $"{(this._errWhere.Count > 0 ? this._errWhere[^1].Name : "bash")}: eval: line {e.Line}: ";
            io.Err.WriteLine(at + (e.AtEof ? CommandSpec.Diagnostics.UnexpectedEof : e.Message));
            if (e.SourceLine != null)
            {
                io.Err.WriteLine(at + CommandSpec.Format(CommandSpec.Diagnostics.SourceLine, ("line", e.SourceLine)));
            }

            return 2;
        }
        catch (ParseException e) { io.Err.WriteLine($"bash: {e.Message}"); return 2; }
        if (++this._scriptDepth > 100)
        {
            throw new LimitExceeded("maximum script nesting level exceeded (100)", "nesting");
        }

        var savedArg0 = this._arg0;
        int sources = this._sources.Count, where = this._errWhere.Count, line = this._lineno;
        if ((process?.File ?? sourced) is { } file)
        {
            this._sources.Add(file);
        }

        if (process != null)
        {
            this._errWhere.Add((process.File ?? process.Arg0, process.File != null));
        }
        else if (sourced != null)
        {
            this._errWhere.Add((sourced, true));
        }

        try
        {
            if (!subshell)
            {
                var savedPos = this.Positional;
                if (positional != null)
                {
                    this.Positional = positional;
                }

                try { return await this.ExecScriptAsync(script, io, ct).ConfigureAwait(false); }
                finally
                {
                    if (positional != null)
                    {
                        this.Positional = savedPos;
                    }
                }
            }
            var saved = this.SaveState();
            this.Traps = [];
            io = io with { Out = new SwitchWriter(io.Out), Err = new SwitchWriter(io.Err) }; // An `exec >file` in a script ends with the script.
            if (process != null)
            {
                this.BecomeNewProcess(process);
            }

            if (positional != null)
            {
                this.Positional = positional;
            }

            int outerSubshell = this._subshell;
            if (process != null)
            {
                this._subshell = 0; // A new bash ends with its own status (127 for set -u), not a subshell's 1.
            }

            try
            {
                if (process?.Login == true)
                {
                    await this.SourceLoginFilesAsync(io, ct).ConfigureAwait(false);
                }

                try { return process != null ? await this.ExecTopLevelAsync(script, io, ct).ConfigureAwait(false) : await this.ExecScriptAsync(script, io, ct).ConfigureAwait(false); }
                finally { await this.RunExitTrapAsync(io, ct).ConfigureAwait(false); }
            }
            catch (ExitSignal e) { return e.Code; }
            catch (LineAbort) { return 1; } // $(...) ends with the bad substitution.
            finally { this._subshell = outerSubshell; this.RestoreState(saved); }
        }
        finally
        {
            this._scriptDepth--;
            this._arg0 = savedArg0;
            this._sources.RemoveRange(sources, this._sources.Count - sources);
            this._errWhere.RemoveRange(where, this._errWhere.Count - where);
            this._lineno = line;
        }
    }

    /// <summary>
    /// Runs the login files. A child bash inherits exported variables (but not their other attributes) and exported functions;
    /// it gets no arrays, aliases or options.
    /// </summary>
    private async Task SourceLoginFilesAsync(Io io, CancellationToken ct)
    {
        var home = this.Environment.GetValueOrDefault("HOME", "");
        var personal = new[] { "/.bash_profile", "/.bash_login", "/.profile" }.Select(f => home + f).FirstOrDefault(f => this.Fs.IsFile(f) && this.Fs.CanRead(f));
        foreach (var file in new[] { "/etc/profile", personal })
        {
            if (file == null || !this.Fs.IsFile(file) || !this.Fs.CanRead(file))
            {
                continue;
            }

            this.SourceDepth++;
            try { await this.RunScriptTextAsync(this.Fs.ReadAllText(file), io, subshell: false, ct, sourced: file).ConfigureAwait(false); }
            catch (ReturnSignal) { }
            finally { this.SourceDepth--; }
        }
    }

    private void BecomeNewProcess(NewProcess process)
    {
        this.Environment = this.Environment.Where(e => this.IsExported(e.Key)).ToDictionary(StringComparer.Ordinal);
        this.VarAttrs = this.Environment.Keys.ToDictionary(k => k, _ => "x", StringComparer.Ordinal);
        this.Arrays = new(StringComparer.Ordinal);
        this.Aliases = new(StringComparer.Ordinal);
        this.Functions = this.Functions.Where(f => this.ExportedFunctions.Contains(f.Key)).ToDictionary(StringComparer.Ordinal);
        this.Errexit = this.Pipefail = this.Nounset = this.Xtrace = this.Noglob = this.Noclobber = false;
        this.Hashed = new(StringComparer.Ordinal);
        this._arg0 = process.Arg0;
        if (process.Login)
        {
            this.Shopts.Add("login_shell");
        }
        else
        {
            this.Shopts.Remove("login_shell");
        }

        process.Setup?.Invoke();
    }

    private async Task RunExitTrapAsync(Io io, CancellationToken ct)
    {
        if (!this.Traps.Remove("EXIT", out var action) || action.Length == 0)
        {
            return;
        }

        var savedCode = this.LastExitCode;
        var savedStatus = this.Labels?.Status ?? default;
        try { await this.RunScriptTextAsync(action, io, subshell: false, ct).ConfigureAwait(false); }
        catch (ControlFlow) { }
        this.LastExitCode = savedCode;
        this.RestoreStatusLabel(savedStatus);
    }

    internal sealed record State(string Cwd, Dictionary<string, string> Env, Dictionary<string, string> Aliases,
        Dictionary<string, FunctionDef> Functions, List<string> Positional, bool Errexit, bool Pipefail, bool Nounset,
        HashSet<string> Shopts, Dictionary<string, string> Traps, Dictionary<string, ShellArray> Arrays)
    {
        public required Dictionary<string, (string Path, int Hits)> Hashed { get; init; }
        public required (bool Noglob, bool Xtrace, bool Noclobber, bool IfsUnset) Flags { get; init; }
        public required Dictionary<string, string> Attrs { get; init; }
        public long VariableChars { get; init; }
        public int Umask { get; init; }
    }

    // Arrays are shared with the saved state and copied on first write (see Writable), so a subshell or a
    // pipeline stage doesn't copy every element just to start.
    private State SaveState()
    {
        this._epoch = NextEpoch();
        this._subshell++;
        return this.CopyVars();
    }

    private State CopyVars() =>
        new(this._cwd, new(this.Environment), new(this.Aliases), new(this.Functions), this.Positional, this.Errexit, this.Pipefail, this.Nounset, [.. this.Shopts], new(this.Traps), new(this.Arrays))
        { Flags = (this.Noglob, this.Xtrace, this.Noclobber, this._ifsUnset), Attrs = new(this.VarAttrs), VariableChars = this._variableChars, Hashed = new(this.Hashed), Umask = this.Fs.Umask };

    private void RestoreState(State s)
    {
        this._epoch = NextEpoch();
        this._subshell--;
        this.ApplyVars(s);
        this._cwd = this.Fs.IsDirectory(s.Cwd) ? s.Cwd : "/";
    }

    private void ApplyVars(State s)
    {
        this.Fs.Umask = s.Umask;
        (this.Noglob, this.Xtrace, this.Noclobber, this._ifsUnset) = s.Flags;
        this._variableChars = s.VariableChars; // This was a bound for the state coming back.
        this.VarAttrs = s.Attrs;
        this.Arrays = s.Arrays;
        this.Environment = s.Env;
        this.Aliases = s.Aliases;
        this.Functions = s.Functions;
        this.Positional = s.Positional;
        this.Errexit = s.Errexit;
        this.Pipefail = s.Pipefail;
        this.Nounset = s.Nounset;
        this.Shopts = s.Shopts;
        this.Traps = s.Traps;
        this.Hashed = s.Hashed;
    }

    // ---------- lists ----------

    /// <summary>
    /// Runs a script's top level (a call, <c>bash -c</c>, a script file), where a bad substitution drops only the rest of its line.
    /// </summary>
    private async Task<int> ExecTopLevelAsync(Script script, Io io, CancellationToken ct)
    {
        int code = 0, skip = 0;
        static int LineOf(AndOr item) => item.First.Commands.FirstOrDefault()?.Line ?? 0;
        foreach (var item in script.Items)
        {
            if (skip > 0 && LineOf(item) == skip)
            {
                continue;
            }

            skip = 0;
            try { code = await this.ExecScriptAsync(new Script([item]), io, ct).ConfigureAwait(false); }
            catch (LineAbort) { code = this.LastExitCode = 1; skip = LineOf(item); }
        }
        return code;
    }

    private async Task<int> ExecScriptAsync(Script script, Io io, CancellationToken ct)
    {
        int code = 0;
        foreach (var item in script.Items)
        {
            if (item.Background) { code = await this.ExecBackgroundAsync(item with { Background = false }, io, ct).ConfigureAwait(false); continue; }
            // Every command but the last of an && or || list is a condition, which set -e and the ERR trap ignore.
            code = await this.ExecListPipelineAsync(item.First, item.Rest.Count > 0, io, ct).ConfigureAwait(false);
            int lastRun = 0;
            bool negated = item.First.Negate;
            for (int k = 0; k < item.Rest.Count; k++)
            {
                var (op, next) = item.Rest[k];
                this.TestedStatus();
                if ((op == "&&") != (code == 0))
                {
                    continue;
                }

                code = await this.ExecListPipelineAsync(next, k < item.Rest.Count - 1, io, ct).ConfigureAwait(false);
                lastRun = k + 1;
                negated = next.Negate;
            }
            if (this.Errexit || this.Traps.ContainsKey("ERR"))
            {
                this.TestedStatus(); // Whether the script goes on depends on the status.
            }

            if (code != 0 && this._condDepth == 0 && lastRun == item.Rest.Count && !negated)
            {
                if (this.Traps.TryGetValue("ERR", out var onError) && onError.Length > 0 && !this._inErrTrap)
                {
                    this._inErrTrap = true;
                    var savedStatus = this.Labels?.Status ?? default;
                    try { await this.RunScriptTextAsync(onError, io, subshell: false, ct).ConfigureAwait(false); }
                    finally { this._inErrTrap = false; this.LastExitCode = code; this.RestoreStatusLabel(savedStatus); }
                }
                if (this.Errexit)
                {
                    throw new ExitSignal(code); // set -e never applies inside if or while conditions.
                }
            }
        }
        return code;
    }

    private async Task<int> ExecListPipelineAsync(Pipeline p, bool condition, Io io, CancellationToken ct)
    {
        if (!condition)
        {
            return await this.ExecPipelineAsync(p, io, ct).ConfigureAwait(false);
        }

        this._condDepth++;
        try { return await this.ExecPipelineAsync(p, io, ct).ConfigureAwait(false); }
        finally { this._condDepth--; }
    }

    // ---------- jobs ----------

    /// <summary>
    /// Runs <c>cmd &amp;</c> now, to completion, in a subshell. <c>$!</c> gets a job id whose status <c>wait</c> reports.
    /// </summary>
    /// <remarks>
    /// shortcut: Jobs run in order, not concurrently; run them truly in parallel if agents start relying on overlap.
    /// </remarks>
    private async Task<int> ExecBackgroundAsync(AndOr item, Io io, CancellationToken ct)
    {
        var saved = this.SaveState();
        int code;
        try { code = await this.ExecScriptAsync(new Script([item]), io with { Stdin = new StdinBuffer("") }, ct).ConfigureAwait(false); }
        catch (ExitSignal e) { code = e.Code; }
        catch (LineAbort) { code = 1; }
        finally { this.RestoreState(saved); }
        this.TestedStatus(); // `wait` hands its status on.
        this._lastBg = ++this._nextPid;
        this._jobs[this._lastBg] = code;
        this.LastExitCode = 0;
        return 0;
    }

    /// <summary>
    /// Gets the result of <c>wait [id]</c>: the job's exit status (the job has already finished), or 127 for an unknown id.
    /// </summary>
    internal int WaitFor(int pid) => this._jobs.Remove(pid, out var code) ? code : 127;

    /// <summary>
    /// Gets the result of <c>wait -n</c>: the status of the next finished job (the oldest), or 127 when there are none.
    /// </summary>
    internal int WaitNext() => this._jobs.Count == 0 ? 127 : this.WaitFor(this._jobs.Keys.Min());
    internal bool IsJob(int pid) => this._jobs.ContainsKey(pid);

    /// <summary>
    /// Handles <c>wait</c> with no arguments: every job has finished, so they are all forgotten.
    /// </summary>
    internal void ForgetJobs() => this._jobs.Clear();

    // ---------- pipelines ----------

    private async Task<int> ExecPipelineAsync(Pipeline p, Io io, CancellationToken ct)
    {
        if (p.Timed)
        {
            var elapsed = this.StartTimer();
            int status = p.Commands.Count == 0 ? 0 : await this.ExecPipelineAsync(p with { Timed = false }, io, ct).ConfigureAwait(false);
            var t = elapsed();
            io.Err.Write(p.PosixTime ? FormattableString.Invariant($"real {t.TotalSeconds:0.00}\nuser 0.00\nsys 0.00\n")
                : FormattableString.Invariant($"\nreal\t{(int)t.TotalMinutes}m{t.TotalSeconds % 60:0.000}s\nuser\t0m0.000s\nsys\t0m0.000s\n"));
            return this.LastExitCode = status;
        }
        if (!p.Negate)
        {
            return await this.RunPipelineAsync(p, io, ct).ConfigureAwait(false);
        }

        this._condDepth++; // Like a condition, a negated pipeline is exempt from set -e.
        int code;
        try { code = await this.RunPipelineAsync(p, io, ct).ConfigureAwait(false); }
        finally { this._condDepth--; }
        return this.LastExitCode = code == 0 ? 1 : 0;
    }

    private async Task<int> RunPipelineAsync(Pipeline p, Io io, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int n = p.Commands.Count;
        if (n > this.Options.MaxPipelineStages)
        {
            throw new LimitExceeded($"pipeline has too many commands ({n}; the limit is {this.Options.MaxPipelineStages}); split it or write to a file between parts", "pipeline_stages");
        }

        this.TruncateAhead(p.Commands);
        var labels = this.Labels;
        int code;
        if (n == 1)
        {
            code = await this.ExecCommandAsync(p.Commands[0], io, ct).ConfigureAwait(false);
            labels?.EndPipeline(labels.LastCommand);
            this._pipeStatus = [code];
            return this.LastExitCode = code;
        }

        // Every stage but the last runs in its own flow, a subshell, as a process in bash; the last runs here, so it keeps its
        // variables (bash's lastpipe) and `cmd | while read` loops can count. Only `exit` is contained.
        var me = this._running ??= new Flow();
        var run = new PipelineRun(n, ct);
        var flows = new Flow[n - 1];
        var pipes = new Pipe[n - 1];
        var input = io.Stdin;
        bool abandon = false;
        try
        {
            for (int k = 0; k < n - 1; k++)
            {
                var pipe = pipes[k] = new Pipe(this, run, me);
                var flow = flows[k] = new Flow { State = this.ForkFlow(), Output = pipe, ForkedChars = this._variableChars, ForkedPositional = this.Positional };
                pipe.Writer = flow;
                if (k > 0)
                {
                    pipes[k - 1].Reader = flow;
                }

                var stage = io with { Stdin = input, Out = new PipeWriter(pipe) };
                var turn = this.Suspend(me);
                this.Enter(flow);
                _ = this.RunStageAsync(flow, k, p.Commands[k], stage, k > 0 ? pipes[k - 1] : null, pipe, me, run); // Runs here until it first waits.
                await turn.ConfigureAwait(false);
                run.ThrowIfFailed(); // A stage that hit a limit ends the pipeline before more start.
                input = new StdinBuffer(pipe) { Label = pipe.Label }; // What the stage wrote before the next starts; more joins as it is read.
            }

            try { code = await this.ExecCommandAsync(p.Commands[n - 1], io with { Stdin = input }, ct).ConfigureAwait(false); }
            catch (ExitSignal e) { code = e.Code; }
            catch (LineAbort) { code = 1; }
            catch (Exception e) when (e is OperationCanceledException or LimitExceeded)
            {
                abandon = true;
                throw;
            }
            finally
            {
                input.Release();
            }
        }
        finally
        {
            // The last stage has ended, so its end of the pipe closes: a stage still writing gets a broken pipe, as with SIGPIPE.
            if (pipes[n - 2] is { } last)
            {
                last.ReaderClosed = true;
            }
            for (int k = n - 2; k >= 0; k--)
            {
                // A stage left waiting when the call stops is dropped where it waits: it holds no thread, and nothing it does
                // from here on would be seen.
                while (flows[k] is { Done: false } flow && (flow.Blocking || !(abandon || run.Failed)))
                {
                    await this.SwitchAsync(flow).ConfigureAwait(false);
                }
            }

            foreach (var pipe in pipes)
            {
                pipe?.Discard();
            }

            foreach (var flow in flows)
            {
                if (flow is { Done: false })
                {
                    this.Drop(flow, me);
                }
            }
        }

        run.ThrowIfFailed();
        run.Statuses[n - 1] = code;
        if (labels != null)
        {
            labels.EndPipeline(run.Labels.Aggregate(default(Taint), (all, one) => all.Join(one)).Join(labels.LastCommand));
        }

        this._pipeStatus = run.Statuses;
        if (this.Pipefail)
        {
            code = run.Statuses.LastOrDefault(c => c != 0);
        }

        this.LastExitCode = code;
        return code;
    }

    // A stage left waiting when the call stops: its programs write out their open files, under its own state, and its share of
    // the parked total goes.
    private void Drop(Flow flow, Flow me)
    {
        this._parkedChars -= flow.Parked;
        flow.Parked = 0;
        if (flow.Drops.Count == 0)
        {
            return;
        }

        me.State = this.CaptureFlow();
        this.ApplyFlow(flow.State!);
        foreach (var flush in flow.Drops.ToList())
        {
            try { flush(); }
            catch (ShellException) { } // A full disk: what could be written was.
        }

        this.ApplyFlow(me.State);
        flow.Done = true;
    }

    /// <summary>
    /// Runs one stage of a pipeline in its own flow, and hands the baton on when it ends.
    /// </summary>
    private async Task RunStageAsync(Flow flow, int index, Command command, Io stage, Pipe? input, Pipe output, Flow main, PipelineRun run)
    {
        int code;
        try { code = await this.ExecCommandAsync(command, stage, run.Token).ConfigureAwait(false); }
        catch (ExitSignal e) { code = e.Code; }
        catch (LineAbort) { code = 1; }
        catch (BrokenPipe) { code = 141; } // Killed by SIGPIPE, as bash reports it.
        catch (Exception e)
        {
            run.Error ??= e; // A limit or the call's time ran out: the pipeline ends with it.
            code = 1;
        }

        if (input != null)
        {
            stage.Stdin.Release();
        }

        run.Statuses[index] = code;
        run.Labels[index] = this.Labels?.LastCommand ?? default;
        output.WriterClosed = true;
        if (input != null)
        {
            input.ReaderClosed = true;
        }

        flow.Done = true;
        this.Hand(output.LastReader is { Done: false } reader ? reader : output.Reader.Done ? main : output.Reader);
    }

    /// <summary>
    /// What the stages of one pipeline share: their statuses and labels, the call's token, and the first error that ended a stage.
    /// </summary>
    internal sealed class PipelineRun(int stages, CancellationToken token)
    {
        public readonly int[] Statuses = new int[stages];
        public readonly Taint[] Labels = new Taint[stages - 1];
        public readonly CancellationToken Token = token;
        public Exception? Error;

        public bool Failed => this.Error != null || this.Token.IsCancellationRequested;

        /// <summary>
        /// Throws in every flow of the pipeline once one of them was stopped by a limit or the call's time.
        /// </summary>
        public void ThrowIfFailed()
        {
            this.Token.ThrowIfCancellationRequested();
            if (this.Error is { } e)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e);
            }
        }
    }

    /// <summary>
    /// One flow of execution: the code that runs a pipeline (and its last stage), or one stage of it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Stages run concurrently, but only the flow that holds the baton runs: it hands it on when it has to wait on a pipe (to
    /// the other end) or ends (to whoever reads what it wrote), and every flow that wakes checks again what it was waiting for.
    /// So a run is the same every time, and no two flows ever touch the machine at once.
    /// </para>
    /// <para>
    /// A waiting flow holds no thread: it awaits its turn, and the flow that hands it the baton runs it on its own thread until
    /// it waits again. Only a command that waits for a pipe in the middle of synchronous code (a read) keeps its thread, and
    /// even then the writer usually runs on it too.
    /// </para>
    /// </remarks>
    internal sealed class Flow
    {
        private TaskCompletionSource? _turn;

        /// <summary>
        /// The shell's state as this flow left it when it handed the baton on, or, for a flow not started yet, its subshell's.
        /// </summary>
        public FlowState? State;

        /// <summary>
        /// The pipe this stage writes to, which it lets drain between commands.
        /// </summary>
        public Pipe? Output;

        public bool Done;

        /// <summary>
        /// For a stage, what its variables held when it forked (or -1 for a pipeline's own flow), and its parameters then.
        /// </summary>
        public long ForkedChars = -1;

        public List<string>? ForkedPositional;

        /// <summary>
        /// For a stage, what it holds in values it wrote itself since it forked (variables, elements, aliases, traps,
        /// functions, and the values its locals hide), the sum of <see cref="Held"/> and <see cref="Hidden"/>. The values it
        /// forked with stay with the shell that ran the pipeline, so replacing or unsetting one frees nothing.
        /// </summary>
        public long Written;

        /// <summary>
        /// What the stage holds under each name (a variable, <c>a[k]</c>, <c>alias x</c>, ...) in a value it wrote itself.
        /// </summary>
        public readonly Dictionary<string, long> Held = new(StringComparer.Ordinal);

        /// <summary>
        /// The stage's own values that a local hides, by function depth and name, given back when the function returns.
        /// </summary>
        public readonly Dictionary<(int Depth, string Name), long> Hidden = [];

        /// <summary>
        /// What this stage holds while it waits, counted in the shell's parked total (see Shell.Suspend).
        /// </summary>
        public long Parked;

        /// <summary>
        /// What its programs have to write out if the stage is dropped (see <see cref="WhenDropped"/>).
        /// </summary>
        public readonly List<Action> Drops = [];

        /// <summary>
        /// Whether the flow waits with its thread blocked (see <see cref="WaitForTurn"/>), so it can't just be dropped.
        /// </summary>
        public bool Blocking;

        // Continuations run where the baton is handed on, so a flow resumes on the thread of the one that wakes it.
        public Task Suspend() => (this._turn = new TaskCompletionSource()).Task;

        public void Wake()
        {
            var turn = this._turn!;
            this._turn = null;
            if (s_wakeDepth < MaxInlineWakes && System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                s_wakeDepth++;
                try { turn.SetResult(); }
                finally { s_wakeDepth--; }
            }
            else
            {
                ThreadPool.UnsafeQueueUserWorkItem(t => t.SetResult(), turn, preferLocal: false); // A long chain of wakes would grow the stack.
            }
        }

        private const int MaxInlineWakes = 16;
        [ThreadStatic] private static int s_wakeDepth;
    }

    // Saves the running flow's state and makes it wait for the baton; the returned task completes when it gets it back.
    private Task Suspend(Flow me)
    {
        if (me.ForkedChars >= 0)
        {
            // What a waiting stage holds beyond the state it forked with counts against the call's limit with every other's.
            long held = me.Written + this._heldArgs
                + (ReferenceEquals(this.Positional, me.ForkedPositional) ? 0 : this.Positional.Sum(a => (long)a.Length));
            if (this._parkedChars + held > this.Options.MaxStringBytes)
            {
                throw this.TooLarge("variables in total", "the stages of a pipeline hold too much at once; keep big data in files");
            }

            this._parkedChars += me.Parked = held;
        }

        var turn = me.Suspend();
        me.State = this.CaptureFlow();
        return turn;
    }

    // Makes `next` the running flow, with its state, without starting it.
    private void Enter(Flow next)
    {
        this.ApplyFlow(next.State!);
        this._running = next;
        this._parkedChars -= next.Parked;
        next.Parked = 0;
    }

    /// <summary>
    /// Has <paramref name="flush"/> run if the running stage is dropped at the end of the call (see <see cref="RunPipelineAsync"/>),
    /// so a program that keeps files open (awk's <c>print &gt; "f"</c>) leaves what it wrote, as a killed process does.
    /// </summary>
    /// <returns>A registration to dispose of once the program has written its files itself.</returns>
    internal IDisposable? WhenDropped(Action flush)
    {
        if (this._running is not { } flow)
        {
            return null;
        }

        flow.Drops.Add(flush);
        return new Undo(() => flow.Drops.Remove(flush));
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>
    /// Gives the baton to <paramref name="next"/> and waits, holding no thread, until it comes back.
    /// </summary>
    private async Task SwitchAsync(Flow next)
    {
        var turn = this.Suspend(this._running!);
        this.Hand(next);
        await turn.ConfigureAwait(false); // No token: the baton always comes back, and the flows see the call's.
    }

    /// <summary>
    /// Waits, inside synchronous code (a read), for the other end of a pipe: the other flow runs on this thread until it waits
    /// again, and only if it went off to wait for something else (a timer, the network) does this thread block.
    /// </summary>
    private void WaitForTurn(Flow next)
    {
        var me = this._running!;
        var turn = this.Suspend(me);
        me.Blocking = true; // Before the hand-off: a wake through the pool can reach the pipeline's cleanup first.
        this.Hand(next);
        turn.Wait();
        me.Blocking = false;
    }

    // Gives up the baton without waiting for it.
    private void Hand(Flow next)
    {
        this.Enter(next);
        next.Wake();
    }

    /// <summary>
    /// A pipe between two stages. Its writer waits for the reader once it holds <see cref="Capacity"/> characters (a Linux
    /// pipe's 64 KiB), at the next point where it can wait: an asynchronous write, a flush, or the end of a shell command; a
    /// reader takes one piece of at most that size at a time. What pipes hold past their 64 KiB (one big write), and what
    /// commands that read all of their input gathered, count together against <see cref="ShellOptions.MaxStringBytes"/>.
    /// </summary>
    internal sealed class Pipe
    {
        public const int Capacity = 65536;
        private readonly Shell _shell;
        private readonly PipelineRun _run;
        private readonly Queue<string> _pieces = new();
        private int _length;

        internal Pipe(Shell shell, PipelineRun run, Flow reader)
        {
            this._shell = shell;
            this._run = run;
            this.Reader = reader;
        }

        /// <summary>
        /// The flows that own each end, which close it when they end; until the reading stage starts, the pipeline's flow.
        /// </summary>
        public Flow Writer = null!, Reader;

        /// <summary>
        /// The flows that last wrote and read, which may be ones inside a stage (<c>{ a | b; } | c</c>).
        /// </summary>
        public Flow? LastWriter, LastReader;

        public bool WriterClosed, ReaderClosed;

        /// <summary>
        /// The join of the labels of what was written here (Labels.cs).
        /// </summary>
        public Taint Label;

        public bool Full => this._length >= Capacity && !this.ReaderClosed;

        public void Write(ReadOnlySpan<char> text)
        {
            if (this._shell.Labels is { Active: true } labels)
            {
                this.Label = this.Label.Join(labels.Current);
            }

            if (this.ReaderClosed)
            {
                throw new BrokenPipe();
            }

            this.LastWriter = this._shell._running;
            this.Resize(this._length + text.Length);
            for (int at = 0; at < text.Length; at += Capacity)
            {
                this._pieces.Enqueue(new string(text.Slice(at, Math.Min(Capacity, text.Length - at))));
            }
        }

        // A pipe's own 64 KiB is bounded by the number of stages; only what a writer put in past it counts against the limit.
        private void Resize(int length)
        {
            this._shell.ChargePipes(Math.Max(0, length - Capacity) - Math.Max(0, this._length - Capacity));
            this._length = length;
        }

        /// <summary>
        /// Writes <paramref name="text"/> a piece at a time, waiting for the reader whenever the pipe is full.
        /// </summary>
        public async Task WriteAsync(string text)
        {
            for (int at = 0; at < text.Length; at += Capacity)
            {
                this.Write(text.AsSpan(at, Math.Min(Capacity, text.Length - at)));
                await this.DrainAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Waits, holding no thread, while the pipe is full and its reader is still there.
        /// </summary>
        public async Task DrainAsync()
        {
            var me = this._shell._running;
            while (this.Full)
            {
                var next = this.LastReader is { Done: false } r && r != me ? r : this.Reader;
                if (next == me || next.Done)
                {
                    return; // Only this flow could read it (a stage writing to its own pipeline): keep it, as a big buffer.
                }

                await this._shell.SwitchAsync(next).ConfigureAwait(false);
                this._run.ThrowIfFailed();
            }

            if (this.ReaderClosed && this._length > 0)
            {
                throw new BrokenPipe(); // The reader went before taking what was written: the write fails, as with SIGPIPE.
            }
        }

        /// <summary>
        /// Takes the next piece written, waiting for the writer when nothing is there.
        /// </summary>
        /// <returns>The text, or <see langword="null"/> once the writer has closed its end and everything was read.</returns>
        public string? Read()
        {
            var me = this.LastReader = this._shell._running;
            while (this._length == 0 && !this.WriterClosed)
            {
                var next = this.LastWriter is { Done: false } w && w != me ? w : this.Writer;
                if (next == me || next.Done)
                {
                    break;
                }

                this._shell.WaitForTurn(next);
                this._run.ThrowIfFailed();
            }

            if (this._shell.Labels is { Active: true } labels)
            {
                labels.Current = labels.Current.Join(this.Label); // The reading command now holds what was written, or knows it ended.
            }

            if (this._length == 0)
            {
                return null;
            }

            var piece = this._pieces.Dequeue();
            this.Resize(this._length - piece.Length);
            return piece;
        }

        public void Charge(long chars) => this._shell.ChargePipes(chars);

        /// <summary>
        /// Drops what nobody will read, when the pipeline has ended.
        /// </summary>
        public void Discard()
        {
            this.Resize(0);
            this._pieces.Clear();
        }
    }

    /// <summary>
    /// Counts characters held in pipes, or gathered from them by a command that reads all of its input, against the call's
    /// string limit, which all the stages of all pipelines share.
    /// </summary>
    internal void ChargePipes(long chars)
    {
        this._pipedChars += chars;
        if (chars > 0 && this._pipedChars > this.Options.MaxStringBytes)
        {
            this._pipedChars -= chars;
            throw this.TooLarge("output", "the pipeline holds too much at once; filter earlier in the pipeline, or write the data to a file and read it from there");
        }
    }

    /// <summary>
    /// Counts the input files a command keeps while it reads more (see <see cref="CommandContext.TakeInput"/>) against the
    /// same limit as <see cref="ChargePipes"/>.
    /// </summary>
    internal void ChargeInput(string command, long chars)
    {
        this._pipedChars += chars;
        if (this._pipedChars > this.Options.MaxStringBytes)
        {
            this._pipedChars -= chars;
            throw this.TooLarge($"{command}: input", "the command holds every file it reads at once; give it fewer or smaller files at a time");
        }
    }

    /// <summary>
    /// The part of the shell's state that belongs to one flow: what a subshell has of its own, and where it is in its script.
    /// </summary>
    internal sealed class FlowState
    {
        public required State Vars;
        public required Dictionary<int, object> Fds;
        public required List<string> DirStack, FuncNames, Sources;
        public required List<(string Name, bool File)> ErrWhere;
        public required Dictionary<string, string> FuncWhere;
        public required Dictionary<int, int> Jobs;
        public required HashSet<string> ExportedFunctions, Unexported;
        public required Stack<Dictionary<string, (string? Value, string? Attrs)>> Locals;
        public required Stack<Dictionary<string, ShellArray?>> LocalArrays;
        public int LastExitCode, Lineno, Subshell, Epoch, LoopDepth, CondDepth, ScriptDepth, SourceDepth, ArithDepth, ParamDepth, LastBg;
        public long ParamChars, HeldArgs;
        public string LastArg = "", Arg0 = "";
        public string? HashedFor;
        public int[] PipeStatus = [];
        public bool InErrTrap, InDebugTrap;
        public (int Optind, int Pos) Getopts;
        public DateTime? VirtualDeadline;
        public (Taint Current, Taint LastCommand, Taint Status, int Pipelines) Labels;
    }

    // The flow's state as it is now, by reference.
    private FlowState CaptureFlow() => new()
    {
        Vars = new(this._cwd, this.Environment, this.Aliases, this.Functions, this.Positional, this.Errexit, this.Pipefail, this.Nounset, this.Shopts, this.Traps, this.Arrays)
        {
            Flags = (this.Noglob, this.Xtrace, this.Noclobber, this._ifsUnset), Attrs = this.VarAttrs, VariableChars = this._variableChars, Hashed = this.Hashed, Umask = this.Fs.Umask,
        },
        Fds = this.Fds, DirStack = this.DirStack, FuncNames = this._funcNames, Sources = this._sources, ErrWhere = this._errWhere, FuncWhere = this._funcWhere,
        Jobs = this._jobs, ExportedFunctions = this.ExportedFunctions, Unexported = this._unexported, Locals = this._locals, LocalArrays = this._localArrays,
        LastExitCode = this.LastExitCode, Lineno = this._lineno, Subshell = this._subshell, Epoch = this._epoch, LoopDepth = this.LoopDepth, CondDepth = this._condDepth,
        ScriptDepth = this._scriptDepth, SourceDepth = this.SourceDepth, ArithDepth = this._arithDepth, ParamDepth = this._paramDepth, LastBg = this._lastBg,
        ParamChars = this._paramChars, LastArg = this._lastArg, Arg0 = this._arg0, HashedFor = this._hashedFor, PipeStatus = this._pipeStatus,
        InErrTrap = this._inErrTrap, InDebugTrap = this._inDebugTrap, Getopts = this.GetoptsState, VirtualDeadline = this._virtualDeadline,
        Labels = this.Labels?.Part ?? default, HeldArgs = this._heldArgs,
    };

    private void ApplyFlow(FlowState f)
    {
        this.ApplyVars(f.Vars);
        this._cwd = f.Vars.Cwd;
        (this.Fds, this.DirStack, this._funcNames, this._sources, this._errWhere, this._funcWhere) = (f.Fds, f.DirStack, f.FuncNames, f.Sources, f.ErrWhere, f.FuncWhere);
        (this._jobs, this.ExportedFunctions, this._unexported, this._locals, this._localArrays) = (f.Jobs, f.ExportedFunctions, f.Unexported, f.Locals, f.LocalArrays);
        (this.LastExitCode, this._lineno, this._subshell, this._epoch, this.LoopDepth, this._condDepth) = (f.LastExitCode, f.Lineno, f.Subshell, f.Epoch, f.LoopDepth, f.CondDepth);
        (this._scriptDepth, this.SourceDepth, this._arithDepth, this._paramDepth, this._lastBg, this._paramChars) = (f.ScriptDepth, f.SourceDepth, f.ArithDepth, f.ParamDepth, f.LastBg, f.ParamChars);
        (this._lastArg, this._arg0, this._hashedFor, this._pipeStatus, this._inErrTrap, this._inDebugTrap) = (f.LastArg, f.Arg0, f.HashedFor, f.PipeStatus, f.InErrTrap, f.InDebugTrap);
        (this.GetoptsState, this._virtualDeadline, this._heldArgs) = (f.Getopts, f.VirtualDeadline, f.HeldArgs);
        if (this.Labels is { } labels)
        {
            labels.Part = f.Labels;
        }
    }

    /// <summary>
    /// Makes the state of a new stage: a subshell, with copies of everything it could change.
    /// </summary>
    private FlowState ForkFlow()
    {
        this._epoch = NextEpoch(); // The stage shares the arrays: either side copies one before writing it (see Writable).
        var f = this.CaptureFlow();
        f.Vars = this.CopyVars();
        f.Fds = new(this.Fds);
        (f.DirStack, f.FuncNames, f.Sources, f.ErrWhere) = ([.. this.DirStack], [.. this._funcNames], [.. this._sources], [.. this._errWhere]);
        (f.FuncWhere, f.Jobs) = (new(this._funcWhere), new(this._jobs));
        (f.ExportedFunctions, f.Unexported) = ([.. this.ExportedFunctions], new(this._unexported, StringComparer.Ordinal));
        f.Locals = new(this._locals.Reverse().Select(d => new Dictionary<string, (string? Value, string? Attrs)>(d)));
        f.LocalArrays = new(this._localArrays.Reverse().Select(d => new Dictionary<string, ShellArray?>(d)));
        f.Subshell++;
        f.Epoch = NextEpoch();
        return f;
    }

    // ---------- compound commands ----------

    private Task<int> ExecCommandAsync(Command cmd, Io io, CancellationToken ct)
    {
        // A stack overflow can't be caught in .NET and would take the host process down.
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new LimitExceeded("maximum nesting level exceeded", "nesting");
        }

        var run = this.Labels is { } labels ? this.ExecLabeledAsync(labels, cmd, io, ct) : this.ExecCommandCoreAsync(cmd, io, ct);
        return this._running?.Output is { } output ? DrainAfterAsync(run, output) : run;
    }

    // A pipeline stage lets its pipe drain after each command, so a shell loop that prints waits for its reader.
    private static async Task<int> DrainAfterAsync(Task<int> run, Pipe output)
    {
        int code = await run.ConfigureAwait(false);
        if (output.Full)
        {
            await output.DrainAsync().ConfigureAwait(false);
        }

        return code;
    }

    /// <summary>
    /// Runs a command with its caller's label, the floor and its inputs' labels; what it reads joins in until it ends.
    /// </summary>
    private async Task<int> ExecLabeledAsync(LabelFlow labels, Command cmd, Io io, CancellationToken ct)
    {
        var outer = labels.Enter(io);
        try { return await this.ExecCommandCoreAsync(cmd, io, ct).ConfigureAwait(false); }
        finally { labels.Leave(outer); }
    }

    private async Task<int> ExecCommandCoreAsync(Command cmd, Io io, CancellationToken ct)
    {
        if (cmd is SimpleCommand { Assignments.Count: 0, Words: [var only] } && only.Is("exec"))
        {
            return await this.ExecRedirectsAsync(cmd.Redirects, io, ct).ConfigureAwait(false);
        }

        if (cmd.Line > 0)
        {
            this._lineno = cmd.Line; // A failed redirection reports this line too.
        }

        var sinks = new List<FileSink>();
        var redirected = await this.ApplyRedirectsAsync(cmd.Redirects, io, sinks, ct).ConfigureAwait(false);
        if (redirected is not { } rio)
        {
            return 1;
        }

        int code;
        try
        {
            code = cmd switch
            {
                SimpleCommand s => await this.ExecSimpleAsync(s, rio, ct).ConfigureAwait(false),
                GroupCommand { Subshell: false } g => await this.ExecScriptAsync(g.Body, rio, ct).ConfigureAwait(false),
                GroupCommand g => await this.ExecSubshellAsync(g.Body, rio, ct).ConfigureAwait(false),
                IfCommand i => await this.ExecIfAsync(i, rio, ct).ConfigureAwait(false),
                LoopCommand l => await this.ExecLoopAsync(l, rio, ct).ConfigureAwait(false),
                ForCommand { Select: true } f => await this.ExecSelectAsync(f, rio, ct).ConfigureAwait(false),
                ForCommand f => await this.ExecForAsync(f, rio, ct).ConfigureAwait(false),
                ArithForCommand f => await this.ExecArithForAsync(f, rio, ct).ConfigureAwait(false),
                CaseCommand c => await this.ExecCaseAsync(c, rio, ct).ConfigureAwait(false),
                FunctionDef d => this.DefineFunction(d),
                ArithCommand a => await this.EvalArithAsync(a.Expr, rio, ct).ConfigureAwait(false) != 0 ? 0 : 1,
                CondCommand c => await new CondEvaluator(this, c.Items, rio, ct).EvaluateAsync().ConfigureAwait(false) ? 0 : 1,
                _ => throw new InvalidOperationException(cmd.GetType().Name),
            };
        }
        catch (BadSubstitution e) { throw this.BadSubstitutionStop(rio, e.Message, e.Ends); }
        catch (FatalError e) { throw this.Fatal(rio, e.Message, e.ExitCode); }
        catch (ShellException e)
        {
            rio.Err.WriteLine($"{this.ErrPrefix}{e.Message}");
            code = cmd is CondCommand ? 2 : e.ExitCode;
        }
        catch (RegexMatchTimeoutException) { throw new LimitExceeded("pattern matching took too long", "regex_timeout"); }
        finally
        {
            foreach (var sink in sinks)
            {
                try { sink.Commit(); }
                catch (ShellException e) { io.Err.WriteLine($"{this.ErrPrefix}{e.Message}"); code = 1; }
            }
            if (this._mounts.Items.Count > 0 && DateTime.UtcNow < this._callDeadline)
            {
                await this._mounts.SettleAsync(io.Err).ConfigureAwait(false); // In live mode, settle what the command and its redirections wrote.
            }
        }
        return code;
    }

    private int DefineFunction(FunctionDef d)
    {
        this.ChargeVariable("function " + d.Name, d.Source.Length, this.Functions.TryGetValue(d.Name, out var old) ? old.Source.Length : 0);
        this.Functions[d.Name] = d;
        this._funcWhere[d.Name] = this._errWhere.Count > 0 && this._errWhere[^1].File ? this._errWhere[^1].Name : "environment";
        return 0;
    }

    private async Task<int> ExecSubshellAsync(Script body, Io io, CancellationToken ct)
    {
        var saved = this.SaveState();
        try { return await this.ExecScriptAsync(body, io with { Out = new SwitchWriter(io.Out), Err = new SwitchWriter(io.Err) }, ct).ConfigureAwait(false); }
        catch (ExitSignal e) { return e.Code; }
        catch (LineAbort) { return 1; }
        finally { this.RestoreState(saved); }
    }

    private async Task<int> ConditionAsync(Script cond, Io io, CancellationToken ct)
    {
        this._condDepth++;
        try { return await this.ExecScriptAsync(cond, io, ct).ConfigureAwait(false); }
        finally { this._condDepth--; }
    }

    /// <summary>
    /// Puts back the label of <c>$?</c> after a trap, joined with what the trap left.
    /// </summary>
    private void RestoreStatusLabel(Taint saved)
    {
        // A trap hands back the exit status it found, so the status keeps its label too (joined, never lowered).
        if (this.Labels is { } labels)
        {
            labels.Status = labels.Status.Join(saved);
        }
    }

    /// <summary>
    /// Raises the call floor by the label of <c>$?</c>, since control flow is about to depend on it (docs/labels.md).
    /// </summary>
    private void TestedStatus() => this.Labels?.RaiseFloor(this.Labels.Status);

    private async Task<int> ExecIfAsync(IfCommand c, Io io, CancellationToken ct)
    {
        foreach (var (cond, body) in c.Branches)
        {
            bool taken = await this.ConditionAsync(cond, io, ct).ConfigureAwait(false) == 0;
            this.TestedStatus();
            if (taken)
            {
                return await this.ExecScriptAsync(body, io, ct).ConfigureAwait(false);
            }
        }

        return c.Else != null ? await this.ExecScriptAsync(c.Else, io, ct).ConfigureAwait(false) : 0;
    }

    /// <summary>
    /// Runs a loop body.
    /// </summary>
    /// <returns>The exit code, and whether the body ran <c>break</c>.</returns>
    private async Task<(int Code, bool Break)> LoopBodyAsync(Script body, Io io, CancellationToken ct)
    {
        this.LoopDepth++;
        try { return (await this.ExecScriptAsync(body, io, ct).ConfigureAwait(false), false); }
        catch (LoopControl lc)
        {
            if (lc.Levels > 1 && this.LoopDepth > 1)
            {
                throw new LoopControl(lc.IsBreak, lc.Levels - 1);
            }

            return (0, lc.IsBreak);
        }
        finally { this.LoopDepth--; }
    }

    private void CheckIterations(ref int n, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Nested loops multiply, so one tool call also has a total budget (10 times the single-loop cap).
        const string Instead = "process the whole input with one command (awk, sed, xargs) instead of a shell loop";
        if (++n > this.Options.MaxLoopIterations)
        {
            throw new LimitExceeded($"loop aborted after {this.Options.MaxLoopIterations} iterations (the limit for one loop); {Instead}", "loop_iterations");
        }

        if (++this._totalIterations > this.Options.MaxLoopIterations * 10L)
        {
            throw new LimitExceeded($"loop aborted after {this.Options.MaxLoopIterations * 10L} iterations in this call (the limit for all loops in one call); {Instead}", "loop_iterations");
        }
    }

    private async Task<int> ExecLoopAsync(LoopCommand l, Io io, CancellationToken ct)
    {
        int code = 0, n = 0;
        while (true)
        {
            bool stop = (await this.ConditionAsync(l.Cond, io, ct).ConfigureAwait(false) == 0) == l.Until;
            this.TestedStatus();
            if (stop)
            {
                break;
            }

            this.CheckIterations(ref n, ct); // This counts body runs, so a loop of exactly the limit still finishes.
            var (c, brk) = await this.LoopBodyAsync(l.Body, io, ct).ConfigureAwait(false);
            code = c;
            if (brk)
            {
                break;
            }
        }
        return code;
    }

    private async Task<int> ExecForAsync(ForCommand f, Io io, CancellationToken ct)
    {
        var items = f.Items == null ? this.Positional.ToList() : await this.ExpandWordsAsync(f.Items, io, ct).ConfigureAwait(false);
        int code = 0, n = 0;
        foreach (var item in items)
        {
            this.CheckIterations(ref n, ct);
            this.SetVar(f.Var, item);
            var (c, brk) = await this.LoopBodyAsync(f.Body, io, ct).ConfigureAwait(false);
            code = c;
            if (brk)
            {
                break;
            }
        }
        return code;
    }

    /// <summary>
    /// Runs <c>select</c>: the menu and the PS3 prompt go to standard error and the choices come from standard input, until
    /// <c>break</c> or the end of the input.
    /// </summary>
    private async Task<int> ExecSelectAsync(ForCommand f, Io io, CancellationToken ct)
    {
        var items = f.Items == null ? this.Positional.ToList() : await this.ExpandWordsAsync(f.Items, io, ct).ConfigureAwait(false);
        int code = 0, n = 0;
        bool menu = true;
        while (true)
        {
            if (menu)
            {
                for (int k = 0; k < items.Count; k++)
                {
                    io.Err.WriteLine($"{k + 1}) {items[k]}");
                }
            }

            io.Err.Write(this.GetVariable("PS3") is { Length: > 0 } ps3 ? ps3 : "#? ");
            if (io.Stdin.ReadLine() is not { } line) { io.Err.WriteLine(); break; }
            this.CheckIterations(ref n, ct);
            if (menu = line.Trim().Length == 0)
            {
                continue; // An empty answer shows the menu again.
            }

            this.Labels?.RaiseFloor(this.Labels.Current.Join(io.Stdin.Label)); // The answer becomes shell state.
            this.SetVar("REPLY", line);
            this.SetVar(f.Var, int.TryParse(line.Trim(), out var choice) && choice >= 1 && choice <= items.Count ? items[choice - 1] : "");
            var (c, brk) = await this.LoopBodyAsync(f.Body, io, ct).ConfigureAwait(false);
            code = c;
            if (brk)
            {
                break;
            }
        }
        return code;
    }

    private async Task<int> ExecArithForAsync(ArithForCommand f, Io io, CancellationToken ct)
    {
        int code = 0, n = 0;
        if (f.Init.Length > 0)
        {
            await this.EvalArithAsync(f.Init, io, ct).ConfigureAwait(false);
        }

        while (f.Cond.Length == 0 || await this.EvalArithAsync(f.Cond, io, ct).ConfigureAwait(false) != 0)
        {
            this.CheckIterations(ref n, ct);
            var (c, brk) = await this.LoopBodyAsync(f.Body, io, ct).ConfigureAwait(false);
            code = c;
            if (brk)
            {
                break;
            }

            if (f.Step.Length > 0)
            {
                await this.EvalArithAsync(f.Step, io, ct).ConfigureAwait(false);
            }
        }
        return code;
    }

    private async Task<int> ExecCaseAsync(CaseCommand c, Io io, CancellationToken ct)
    {
        var subject = await this.ExpandSingleAsync(c.Subject, io, ct).ConfigureAwait(false);
        int code = 0;
        bool fallThrough = false;
        foreach (var (patterns, body, terminator) in c.Clauses)
        {
            if (!fallThrough)
            {
                bool matched = false;
                foreach (var pattern in patterns)
                {
                    if (matched = Glob.ToRegex(await this.PatternAsync(pattern, io, ct).ConfigureAwait(false), this.Shopts.Contains("nocasematch"), slashes: true).IsMatch(subject))
                    {
                        break;
                    }
                }

                if (!matched)
                {
                    continue;
                }
            }
            code = await this.ExecScriptAsync(body, io, ct).ConfigureAwait(false);
            if (terminator == ";;")
            {
                return code;
            }

            fallThrough = terminator == ";&"; // A ;;& terminator goes on testing the next patterns.
        }
        return code;
    }
}

// ---------- conditional expressions ----------

/// <summary>
/// Evaluates a <c>[[ ... ]]</c> conditional expression.
/// </summary>
internal sealed class CondEvaluator(Shell shell, List<Word> items, Shell.Io io, CancellationToken ct)
{
    private static readonly HashSet<string> s_unary = ["-z", "-n", "-e", "-f", "-d", "-s", "-r", "-w", "-x", "-L", "-h", "-a", "-v", "-o", "-t", "-b", "-c", "-p", "-S", "-g", "-u", "-k", "-O", "-G", "-N"];
    private int _p, _depth;
    private const int MaxDepth = 1000;

    private bool IsOp(string s) => this._p < items.Count && items[this._p].Is(s);

    public async Task<bool> EvaluateAsync()
    {
        if (items.Count == 0)
        {
            throw new ShellException(CommandSpec.Diagnostics.ConditionalSyntax, 2);
        }

        var v = await this.OrAsync().ConfigureAwait(false);
        if (this._p < items.Count)
        {
            throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.ConditionalSyntaxNear, ("token", items[this._p].ToString())), 2);
        }

        return v;
    }

    private async Task<bool> OrAsync()
    {
        var l = await this.AndAsync().ConfigureAwait(false);
        while (this.IsOp("||")) { this._p++; var r = await this.AndAsync().ConfigureAwait(false); l = l || r; }
        return l;
    }

    private async Task<bool> AndAsync()
    {
        var l = await this.NotAsync().ConfigureAwait(false);
        while (this.IsOp("&&")) { this._p++; var r = await this.NotAsync().ConfigureAwait(false); l = l && r; }
        return l;
    }

    private async Task<bool> NotAsync()
    {
        bool negate = false;
        while (this.IsOp("!")) { this._p++; negate = !negate; } // A loop, because a limit thrown through 100,000 awaits takes minutes to unwind.
        return negate != await this.PrimaryAsync().ConfigureAwait(false);
    }

    private async Task<bool> PrimaryAsync()
    {
        if (this.IsOp("("))
        {
            // A stack overflow can't be caught, so a fixed depth stops long before it and unwinds quickly.
            if (++this._depth > MaxDepth)
            {
                throw new LimitExceeded("maximum nesting level exceeded", "nesting");
            }

            this._p++;
            var v = await this.OrAsync().ConfigureAwait(false);
            this._depth--;
            if (!this.IsOp(")"))
            {
                throw new ShellException(CommandSpec.Diagnostics.ConditionalParen, 2);
            }

            this._p++;
            return v;
        }
        if (this._p >= items.Count)
        {
            throw new ShellException(CommandSpec.Diagnostics.ConditionalEnd, 2);
        }

        if (items[this._p].UnquotedLiteral is { } u && s_unary.Contains(u) && this._p + 1 < items.Count && !(this._p + 2 < items.Count && Parser.IsCondBinary(items[this._p + 1])))
        {
            var arg = await shell.ExpandSingleAsync(items[this._p + 1], io, ct).ConfigureAwait(false);
            this._p += 2;
            return Test.Unary(shell, u == "-a" ? "-e" : u == "-h" ? "-L" : u, arg);
        }
        var left = items[this._p++];
        if (this._p < items.Count && Parser.IsCondBinary(items[this._p]))
        {
            var op = items[this._p++].UnquotedLiteral!;
            if (this._p >= items.Count)
            {
                throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.ConditionalBinaryArgument, ("op", op)), 2);
            }

            var right = items[this._p++];
            var l = await shell.ExpandSingleAsync(left, io, ct).ConfigureAwait(false);
            switch (op)
            {
                case "==" or "=" or "!=":
                    bool match = Glob.ToRegex(await shell.PatternAsync(right, io, ct).ConfigureAwait(false), shell.Shopts.Contains("nocasematch"), slashes: true).IsMatch(l);
                    return op == "!=" ? !match : match;
                case "=~":
                    // Quoted parts of the regular expression match literally.
                    var reText = new StringBuilder();
                    foreach (var part in right.Parts)
                    {
                        var t = await shell.ExpandPartAsync(part, io, ct).ConfigureAwait(false);
                        reText.Append(part.Quoted ? Regex.Escape(t) : t);
                    }
                    var re = reText.ToString();
                    try
                    {
                        var m = Glob.Cached(Builtins.PosixToNet(re, extended: true), shell.Shopts.Contains("nocasematch") ? RegexOptions.IgnoreCase : RegexOptions.None, Shell.RegexTimeout).Match(l);
                        // BASH_REMATCH holds the whole match, then each group; it is emptied when nothing matches.
                        var groups = new ShellArray(false);
                        if (m.Success)
                        {
                            for (int g = 0; g < m.Groups.Count; g++)
                            {
                                groups.Set(g.ToString(System.Globalization.CultureInfo.InvariantCulture), m.Groups[g].Value);
                            }
                        }

                        shell.Environment.Remove("BASH_REMATCH");
                        shell.Arrays["BASH_REMATCH"] = groups;
                        return m.Success;
                    }
                    catch (ArgumentException) { throw new ShellException($"invalid regular expression `{re}'", 2); }
                case "<": return string.CompareOrdinal(l, await shell.ExpandSingleAsync(right, io, ct).ConfigureAwait(false)) < 0;
                case ">": return string.CompareOrdinal(l, await shell.ExpandSingleAsync(right, io, ct).ConfigureAwait(false)) > 0;
                case "-nt": return Test.Newer(shell, l, await shell.ExpandSingleAsync(right, io, ct).ConfigureAwait(false));
                case "-ot": return Test.Newer(shell, await shell.ExpandSingleAsync(right, io, ct).ConfigureAwait(false), l);
                case "-ef": return shell.Fs.SameFile(shell.ResolvePath(l), shell.ResolvePath(await shell.ExpandSingleAsync(right, io, ct).ConfigureAwait(false)));
                default:
                    var a = Arith.Eval(shell, l);
                    var b = Arith.Eval(shell, await shell.ExpandSingleAsync(right, io, ct).ConfigureAwait(false));
                    return op switch { "-eq" => a == b, "-ne" => a != b, "-lt" => a < b, "-le" => a <= b, "-gt" => a > b, "-ge" => a >= b, _ => false };
            }
        }
        return (await shell.ExpandSingleAsync(left, io, ct).ConfigureAwait(false)).Length > 0;
    }
}
