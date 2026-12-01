// Copyright (c) Grant Miller. Licensed under the MIT License.

// The types that the shell and its commands share. See docs/architecture.md.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Represents the settings for a <see cref="Shell"/>: who and where the agent is, and the limits on what one call may do.
/// </summary>
public sealed class ShellOptions
{
    /// <summary>
    /// Gets the agent's user name, as <c>whoami</c>, <c>$USER</c> and the home directory's name show it.
    /// </summary>
    public string User { get; init; } = "agent";
    /// <summary>
    /// Gets the machine's host name, as <c>hostname</c> and <c>$HOSTNAME</c> show it.
    /// </summary>
    public string Hostname { get; init; } = "topwater";
    /// <summary>
    /// Gets the file system to start from.
    /// </summary>
    /// <remarks>
    /// When this is <see langword="null"/> (the default), the shell starts with a fresh standard Linux tree.
    /// </remarks>
    public VirtualFileSystem? FileSystem { get; init; }
    /// <summary>
    /// Gets the most iterations any single loop may run, so that a runaway <c>while true</c> cannot hang the agent.
    /// </summary>
    public int MaxLoopIterations { get; init; } = 100_000;
    /// <summary>
    /// Gets the most commands one pipeline may have. Each stage holds a copy of the shell's state and up to a pipe's worth of
    /// text while it waits, so a pipeline of thousands of stages ends with an error instead of using up memory.
    /// </summary>
    public int MaxPipelineStages { get; init; } = 256;
    /// <summary>
    /// Gets the most bytes one tar or unzip extraction or gzip decompression may produce, so that an archive bomb ends with
    /// an error instead of filling memory.
    /// </summary>
    public long MaxExtractBytes { get; init; } = 64L << 20;
    /// <summary>
    /// Gets the most entries one tar or unzip run may extract or list.
    /// </summary>
    public int MaxExtractEntries { get; init; } = 100_000;
    /// <summary>
    /// Gets the longest time one tool call may run.
    /// </summary>
    /// <remarks>
    /// Past this limit the call stops with exit code 124 and a note in the tool output. Files and variables changed so far
    /// are kept.
    /// </remarks>
    public TimeSpan MaxCallDuration { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Gets a test seam: when set, the call's deadline passes at the first read of the deadline clock after this many reads
    /// (and the call's token is cancelled then), whatever the real time. Null in production.
    /// </summary>
    internal int? DeadlineReadsBeforeTrip { get; init; }
    /// <summary>
    /// Gets the most bytes all files may hold together.
    /// </summary>
    /// <remarks>
    /// The agent's writes past this limit fail with "No space left on device", and the call goes on. Your app's own writes
    /// are counted but never refused. <c>df</c> shows the limit as the disk size.
    /// </remarks>
    public long MaxFileSystemBytes { get; init; } = 128L << 20;
    /// <summary>
    /// Gets the longest one string may be (a command's buffered output, a variable, an expansion, or an awk, sed or jq
    /// value), and the most all variables may hold together, counted in characters.
    /// </summary>
    /// <remarks>
    /// Past this limit the call stops with exit code 1 and a note in the tool output.
    /// </remarks>
    public long MaxStringBytes { get; init; } = 32L << 20;
    /// <summary>
    /// Gets the start of a virtual clock for repeatable runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When this is set, the machine's time starts here and stands still, except that <c>sleep</c> (and a <c>timeout</c>
    /// that expires) moves it forward instantly instead of waiting. <c>date</c>, file times, <c>SECONDS</c>,
    /// <c>EPOCHSECONDS</c>, <c>uptime</c>, <c>time</c>, <c>find -mmin</c>, jq's <c>now</c> and printf's <c>%(fmt)T</c> all
    /// read it.
    /// </para>
    /// <para>
    /// When this is <see langword="null"/> (the default), the machine uses the host's clock.
    /// </para>
    /// </remarks>
    public DateTimeOffset? StartTime { get; init; }
    /// <summary>
    /// Gets the seed for every random choice the machine makes (<c>$RANDOM</c>, mktemp names), so that a run repeats exactly.
    /// </summary>
    /// <remarks>
    /// When this is <see langword="null"/> (the default), the choices are unpredictable. Assigning <c>RANDOM=n</c> in the
    /// shell reseeds the generator either way, as in bash.
    /// </remarks>
    public int? RandomSeed { get; init; }
    /// <summary>
    /// Gets a value indicating whether the command text and the tool output go on the telemetry span
    /// (<c>gen_ai.tool.call.arguments</c> and <c>gen_ai.tool.call.result</c>).
    /// </summary>
    /// <remarks>
    /// This is off by default, because both may hold whatever the agent read or wrote. Either way, credentials given to
    /// <c>RegisterApi</c> or the web policy are scrubbed from the output before it reaches the span.
    /// </remarks>
    public bool EnableSensitiveTelemetryData { get; init; }
    /// <summary>
    /// Gets a callback that receives the details of errors the model is only told about in general terms: an exception from
    /// your credential callback or a mount's source, a failed API request, a command handler that threw, or an interpreter bug.
    /// </summary>
    /// <remarks>
    /// The callback is called on the thread running the call, and an exception it throws is ignored. When this is
    /// <see langword="null"/> (the default), the details are dropped.
    /// </remarks>
    public Action<Exception>? OnHostError { get => this._onHostError; init => this._onHostError = value; }

    /// <summary>
    /// Gets the approver asked before each effect that needs approval: a request under <see cref="WebPolicy.ApprovalMethods"/>
    /// or <see cref="ApiEndpoint.ApprovalMethods"/>, or a call to a tool with <see cref="ToolSpec.RequiresApproval"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The call waits for the answer, holding the shell, and nothing is sent before a yes. A no is final for the rest of the
    /// call: the same effect is refused again without asking. See docs/web.md.
    /// </para>
    /// <para>
    /// When this is <see langword="null"/> (the default), setting an approval list fails with an <see cref="ArgumentException"/>.
    /// </para>
    /// </remarks>
    [Experimental("TW005")]
    public EffectApprover? EffectApprover { get => this._effectApprover; init => this._effectApprover = value; }

    /// <summary>
    /// Gets the longest time the approver may take for one effect; past it, the answer is no. The default is 5 minutes.
    /// </summary>
    /// <remarks>
    /// The call's own limit (<see cref="MaxCallDuration"/>) is paused during the wait and goes on afterwards with the time
    /// that was left.
    /// </remarks>
    public TimeSpan MaxApprovalWait { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets the information-flow label settings: whether the shell tracks where data came from and keeps it from sinks that
    /// don't accept it. Labels are off by default.
    /// </summary>
    /// <remarks>
    /// See docs/labels.md for what labels follow and what they can't see.
    /// </remarks>
    [Experimental("TW006")]
    public LabelOptions Labels { get; init; } = new();

    /// <summary>
    /// Gets the audit trail settings: when set, every call writes one tamper-evident record to <see cref="AuditOptions.Sink"/>.
    /// The default is <see langword="null"/> (no records).
    /// </summary>
    /// <remarks>
    /// See docs/audit.md for what a record holds and how <see cref="AuditLog.Verify"/> checks a log.
    /// </remarks>
    [Experimental("TW007")]
    public AuditOptions? Audit { get; init; }

    /// <summary>
    /// Gets the output overflow settings: when set, a standard output or error that the bash tool's text cuts is saved in
    /// full to a file under <c>/tmp/.output</c>, and the cut note names the file. The default is <see langword="null"/> (off).
    /// </summary>
    /// <remarks>
    /// See docs/output-overflow.md for the ring of files, its limits, and what snapshots, forks and recordings leave out.
    /// </remarks>
    [Experimental("TW010")]
    public OutputOverflowOptions? OutputOverflow { get; init; }

    private Action<Exception>? _onHostError;
    private EffectApprover? _effectApprover;

    /// <summary>
    /// Copies these options with <paramref name="onHostError"/> as the <see cref="OnHostError"/> callback.
    /// </summary>
    internal ShellOptions WithHostError(Action<Exception> onHostError)
    {
        var copy = (ShellOptions)this.MemberwiseClone();
        copy._onHostError = onHostError;
        return copy;
    }

    /// <summary>
    /// Copies these options with <paramref name="approver"/> as the <see cref="EffectApprover"/>.
    /// </summary>
    internal ShellOptions WithApprover(EffectApprover approver)
    {
        var copy = (ShellOptions)this.MemberwiseClone();
        copy._effectApprover = approver;
        return copy;
    }
}

/// <summary>
/// Represents the settings for <see cref="ShellOptions.OutputOverflow"/>: how many saved outputs the machine keeps, and how
/// large each may be.
/// </summary>
/// <remarks>
/// The saved files count against <see cref="ShellOptions.MaxFileSystemBytes"/>, so the ring takes at most <see cref="Keep"/>
/// times <see cref="MaxBytes"/> of it. See docs/output-overflow.md.
/// </remarks>
[Experimental("TW010")]
public sealed class OutputOverflowOptions
{
    /// <summary>
    /// Gets how many saved outputs (one file per stream) the ring keeps; saving one more deletes the oldest. The default is 10.
    /// </summary>
    public int Keep { get; init; } = 10;

    /// <summary>
    /// Gets the most bytes saved from one stream; a longer stream is saved up to this size, and the note says so. The default
    /// is 1 MB.
    /// </summary>
    public long MaxBytes { get; init; } = 1L << 20;
}

/// <summary>
/// Represents what one command line returned.
/// </summary>
/// <param name="Stdout">Everything the command line wrote to standard output.</param>
/// <param name="Stderr">Everything the command line wrote to standard error.</param>
/// <param name="ExitCode">The exit status of the command line's last command, as <c>$?</c> holds it.</param>
public sealed record ShellResult(string Stdout, string Stderr, int ExitCode)
{
    /// <summary>
    /// Gets the bracketed note that says a safety limit ended the call, or <see langword="null"/> when none did.
    /// </summary>
    /// <remarks>
    /// <see cref="ToToolOutput"/> always shows this note last and never cuts it.
    /// </remarks>
    public string? Trailer { get; init; }

    internal const int DefaultMaxChars = 30_000;

    /// <summary>
    /// Formats the result as the text that the bash tool returns to the model.
    /// </summary>
    /// <param name="maxChars">
    /// The most characters of standard output to keep; standard error keeps a sixth of it. Longer output is cut with a note.
    /// </param>
    /// <returns>The formatted tool output, or <c>(no output)</c> when there is nothing to show.</returns>
    public string ToToolOutput(int maxChars = DefaultMaxChars) => this.Format(maxChars, null, null);

    /// <summary>
    /// Gets the notes that replace the cut notes of standard output and error when output overflow saved the stream to a
    /// file (<see cref="ShellOptions.OutputOverflow"/>); each is <see langword="null"/> when that stream wasn't saved.
    /// </summary>
    internal (string? Stdout, string? Stderr) OverflowNotes { get; init; }

    /// <summary>
    /// Gets the text the bash tool shows the model: <see cref="ToToolOutput"/>, with the overflow notes when there are any.
    /// </summary>
    internal string ToShownText() => this.Format(DefaultMaxChars, this.OverflowNotes.Stdout, this.OverflowNotes.Stderr);

    /// <summary>
    /// Gets the most characters of standard error the tool output keeps when standard output keeps <paramref name="maxChars"/>.
    /// </summary>
    internal static int StderrChars(int maxChars) => Math.Max(1, maxChars / 6);

    private string Format(int maxChars, string? stdoutNote, string? stderrNote)
    {
        // Each stream is cut on its own, so a long stdout can't push the error message and exit code out of view.
        static string Clip(string s, int max, string? note) =>
            s.Length <= max ? s : s[..max] + "\n... [" + (note ?? $"output truncated, {s.Length - max} more characters") + "]\n";
        var text = Clip(this.Stdout, maxChars, stdoutNote) + Clip(this.Stderr, StderrChars(maxChars), stderrNote);
        if (this.ExitCode != 0)
        {
            text += (text.Length == 0 || text.EndsWith('\n') ? "" : "\n") + $"[exit code {this.ExitCode}]";
        }

        if (this.Trailer != null)
        {
            text += (text.Length == 0 || text.EndsWith('\n') ? "" : "\n") + this.Trailer;
        }

        return text.Length == 0 ? "(no output)" : text;
    }
}

/// <summary>
/// Runs an app command: reads its arguments and stdin from the context, writes to its stdout and stderr, and returns the
/// exit code.
/// </summary>
/// <param name="context">The command's arguments, standard streams and shell.</param>
/// <returns>The command's exit code.</returns>
public delegate Task<int> CommandHandler(CommandContext context);

/// <summary>
/// Represents a command the shell can run, as <see cref="Shell.Commands"/> lists it.
/// </summary>
/// <param name="Name">The name the command is called by.</param>
/// <param name="Description">The command's one-line summary.</param>
/// <param name="Usage">The text <c>--help</c> shows, or <see langword="null"/>.</param>
/// <param name="Handler">The code that runs the command.</param>
public sealed record RegisteredCommand(string Name, string Description, string? Usage, CommandHandler Handler);

/// <summary>
/// Holds what one tool call may still use of memory, steps and nesting, for the shell and every engine it runs (jq, sed,
/// awk, pwsh, python). A call inside a call shares its caller's budget. Time stays with the call's token and deadline, and
/// output with its writers (docs/limits.md).
/// </summary>
internal sealed class CallBudget(Shell shell)
{
    private const int DeadlineShift = 10; // Looks at the clock every 2^10 steps; at the token on every step.

    /// <summary>
    /// Gets the limit for what the call holds at once (<see cref="ShellOptions.MaxStringBytes"/>).
    /// </summary>
    public long MaxBytes => shell.Options.MaxStringBytes;

    /// <summary>
    /// Gets what pipes, and commands that keep what they read, hold now (see <see cref="Retain"/>).
    /// </summary>
    public long Held { get; private set; }

    /// <summary>
    /// What the waiting stages of the call's pipelines hold (see Shell.Suspend), which variables share the limit with.
    /// </summary>
    public long Parked;

    /// <summary>
    /// Gets the steps the call's engines have taken (<see cref="Step"/>), which pace the looks at the clock. Each engine
    /// counts its own steps for its own limit, so one stage's work never uses up another's.
    /// </summary>
    public long Steps { get; private set; }

    /// <summary>
    /// Counts what the running pwsh script, with the pwsh scripts it runs, made: pwsh bounds it at eight times
    /// <see cref="MaxBytes"/>.
    /// </summary>
    public long Made;

    /// <summary>
    /// Counts <paramref name="chars"/> more held against <see cref="MaxBytes"/>; a negative amount gives some back.
    /// </summary>
    /// <param name="chars">What is now held.</param>
    /// <param name="what">What is too large, for the message: "output", "sort: input".</param>
    /// <param name="instead">What to do instead, for the message.</param>
    /// <exception cref="LimitExceeded">The call would hold more than <see cref="MaxBytes"/>; nothing is counted.</exception>
    public void Retain(long chars, string what, string instead)
    {
        this.Held += chars;
        if (chars > 0 && this.Held > this.MaxBytes)
        {
            this.Held -= chars;
            throw shell.TooLarge(what, instead);
        }
    }

    /// <summary>
    /// Gives back what <see cref="Retain"/> counted, once it is no longer held.
    /// </summary>
    public void Release(long chars) => this.Held -= chars;

    /// <summary>
    /// Counts <paramref name="n"/> steps of work and stops the call when its token was canceled or its time is up.
    /// </summary>
    /// <param name="token">The running command's token, which <c>timeout</c> may cancel before the call's.</param>
    /// <param name="n">The steps taken.</param>
    public void Step(CancellationToken token, long n = 1)
    {
        token.ThrowIfCancellationRequested();
        long before = this.Steps;
        this.Steps += n;
        if (before >> DeadlineShift != this.Steps >> DeadlineShift)
        {
            shell.CheckDeadline();
        }
    }

    /// <summary>
    /// Stops the call when <paramref name="token"/> was canceled or the call's time is up, without counting a step.
    /// </summary>
    public void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        shell.CheckDeadline();
    }

    /// <summary>
    /// Throws what <paramref name="tooDeep"/> makes when the stack is about to run out: an overflow can't be caught in .NET
    /// and would take the host process down.
    /// </summary>
    public static void CheckStack(Func<Exception> tooDeep)
    {
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw tooDeep();
        }
    }

    /// <summary>
    /// Makes a nesting counter for one engine: each level enters it with a <c>using</c>, and it also stops the call before
    /// the stack would overflow, which no catch survives and which would end the host process.
    /// </summary>
    /// <param name="max">The levels allowed.</param>
    /// <param name="tooDeep">Makes the error for one level more than <paramref name="max"/>, or for a stack about to run out.</param>
    public static Nesting Depth(int max, Func<Exception> tooDeep) => new(max, tooDeep);

    /// <summary>
    /// Counts the levels of one recursion (see <see cref="Depth"/>).
    /// </summary>
    internal sealed class Nesting(int max, Func<Exception> tooDeep)
    {
        /// <summary>
        /// Gets the levels entered now.
        /// </summary>
        public int Level { get; private set; }

        /// <summary>
        /// Enters one level; the returned scope leaves it.
        /// </summary>
        public Scope Enter()
        {
            if (this.Level >= max)
            {
                throw tooDeep();
            }

            CheckStack(tooDeep);
            this.Level++;
            return new Scope(this);
        }

        /// <summary>
        /// Leaves the level <see cref="Enter"/> entered.
        /// </summary>
        internal readonly struct Scope(Nesting nesting) : IDisposable
        {
            public void Dispose() => nesting.Level--;
        }
    }
}

/// <summary>
/// Holds a command's stdin. Every command in a loop body shares it, so that <c>while read</c> consumes it line by line.
/// </summary>
/// <remarks>
/// It holds either a whole text or the read end of a pipe (<see cref="Shell.Pipe"/>), whose text arrives as the writer
/// produces it. A reader asks for more only when what it holds runs out, so a command that stops early never waits for the rest.
/// </remarks>
internal sealed class StdinBuffer(string text)
{
    private int _pos;
    private readonly Shell.Pipe? _source;
    private Shell.Pipe? _pipe;
    private long _charged; // What this buffer holds from its pipe, counted against the call's limit (CallBudget.Retain).

    public StdinBuffer(Shell.Pipe pipe)
        : this("")
    {
        this._pipe = this._source = pipe;
    }

    /// <summary>
    /// The label of what the buffer holds (Labels.cs).
    /// </summary>
    public Taint Label;
    /// <summary>
    /// The file a <c>&lt;</c> read, so that a later <c>&gt;</c> to it in the same command empties it.
    /// </summary>
    public string? Path;
    /// <summary>
    /// Implements <c>exec &lt;file</c>: the shell's stdin becomes the file's contents.
    /// </summary>
    public void Reset(string newText, Taint label = default) { text = newText; this._pos = 0; this.Label = label; this._pipe = null; }
    /// <summary>
    /// Gets a value that is <see langword="false"/> when the last <see cref="ReadLine"/> hit the end of input before the delimiter.
    /// </summary>
    public bool LastTerminated { get; private set; } = true;

    // Takes the next piece of the pipe's text; false at its end.
    private bool Fill()
    {
        if (this._pipe is not { } pipe || pipe.Read() is not { } chunk)
        {
            this._pipe = null;
            return false;
        }

        text = this._pos < text.Length ? string.Concat(text.AsSpan(this._pos), chunk) : chunk;
        this._pos = 0;
        this.Hold(Math.Max(0, text.Length - Shell.Pipe.Capacity)); // A piece is bounded; a line that runs on past one is not.
        this.Label = this.Label.Join(pipe.Label);
        return true;
    }

    private void Hold(long chars)
    {
        this._source?.Charge(chars - this._charged);
        this._charged = chars;
    }

    /// <summary>
    /// Stops counting what this buffer took from its pipe, when the command that read it has ended.
    /// </summary>
    public void Release() => this.Hold(0);

    public string ReadAll()
    {
        if (this._pipe is null)
        {
            var r = text[this._pos..];
            this._pos = text.Length;
            return r;
        }

        var all = new StringBuilder().Append(text, this._pos, text.Length - this._pos);
        (text, this._pos) = ("", 0);
        while (this._pipe is { } pipe && pipe.Read() is { } chunk)
        {
            this.Hold(all.Length + chunk.Length); // The command keeps all of it.
            all.Append(chunk);
            this.Label = this.Label.Join(pipe.Label);
        }

        this._pipe = null;
        return all.ToString();
    }

    /// <summary>
    /// Reads what is there: what the buffer still holds or, once that is used up, the next piece a pipe's writer wrote.
    /// </summary>
    /// <returns>The text, or <see langword="null"/> at the end of input.</returns>
    public string? ReadSome()
    {
        if (this._pos >= text.Length && !this.Fill())
        {
            return null;
        }

        var r = text[this._pos..];
        this._pos = text.Length;
        return r;
    }

    public string? ReadLine(char delimiter = '\n')
    {
        int from = this._pos, nl;
        while ((nl = text.IndexOf(delimiter, from)) < 0)
        {
            int seen = text.Length - this._pos;
            if (!this.Fill())
            {
                break;
            }

            from = seen; // Fill moved what was left to the start.
        }

        if (this._pos >= text.Length)
        {
            return null;
        }

        var line = nl < 0 ? text[this._pos..] : text[this._pos..nl];
        this._pos = nl < 0 ? text.Length : nl + 1;
        this.LastTerminated = nl >= 0;
        return line;
    }

    /// <summary>
    /// Implements <c>read -n</c> and <c>read -N</c>: reads up to <paramref name="count"/> characters, stopping after the
    /// delimiter unless <paramref name="delimiter"/> is <see langword="null"/>.
    /// </summary>
    public string? ReadChars(int count, char? delimiter)
    {
        while (text.Length - this._pos < count && (delimiter is not { } wanted || text.IndexOf(wanted, this._pos) < 0) && this.Fill())
        {
        }

        if (this._pos >= text.Length)
        {
            return null;
        }

        int end = Math.Min(text.Length, this._pos + count);
        int stop = delimiter is { } d ? text.IndexOf(d, this._pos, end - this._pos) : -1;
        var chunk = text[this._pos..(stop >= 0 ? stop : end)];
        this._pos = stop >= 0 ? stop + 1 : end;
        this.LastTerminated = stop >= 0 || chunk.Length == count;
        return chunk;
    }
}

/// <summary>
/// Provides everything a command needs: its arguments, its standard streams, and the shell it runs in.
/// </summary>
public sealed class CommandContext
{
    private readonly StdinBuffer _stdin;
    private string? _stdinText;

    internal CommandContext(Shell shell, string name, IReadOnlyList<string> args, StdinBuffer stdin, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        this.Shell = shell; this.Name = name; this.Args = args; this._stdin = stdin; this.Stdout = stdout; this.Stderr = stderr; this.CancellationToken = ct;
    }

    /// <summary>
    /// Gets the shell the command runs in.
    /// </summary>
    public Shell Shell { get; }
    /// <summary>
    /// Gets the name the command was called by.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// Gets the arguments after the command name, already expanded.
    /// </summary>
    public IReadOnlyList<string> Args { get; }
    /// <summary>
    /// Gets everything piped or redirected into the command, or an empty string when nothing was.
    /// </summary>
    /// <remarks>
    /// Reading this property consumes stdin.
    /// </remarks>
    public string StdinText => this._stdinText ??= this._stdin.ReadAll();
    /// <summary>
    /// Gets standard input as a reader over <see cref="StdinText"/>.
    /// </summary>
    /// <remarks>
    /// Reading from it consumes stdin.
    /// </remarks>
    public TextReader Stdin => new StringReader(this.StdinText);
    /// <summary>
    /// Gets the command's standard output.
    /// </summary>
    public TextWriter Stdout { get; }
    /// <summary>
    /// Gets the command's standard error.
    /// </summary>
    public TextWriter Stderr { get; }
    /// <summary>
    /// Gets a token that is canceled when the call's time limit passes or the caller cancels the call.
    /// </summary>
    public CancellationToken CancellationToken { get; }
    /// <summary>
    /// Gets the shell's file system (<see cref="Shell.Fs"/>).
    /// </summary>
    public VirtualFileSystem Fs => this.Shell.Fs;
    /// <summary>
    /// Makes a path the agent gave absolute, resolving it against the current directory.
    /// </summary>
    /// <param name="path">The path to resolve.</param>
    /// <returns>The absolute path.</returns>
    public string ResolvePath(string path) => this.Shell.ResolvePath(path);

    /// <summary>
    /// Reads one line of stdin, without the delimiter.
    /// </summary>
    /// <param name="delimiter">The character that ends a line.</param>
    /// <returns>The line, or <see langword="null"/> at the end of input.</returns>
    public string? ReadLine(char delimiter = '\n') => this._stdin.ReadLine(delimiter);

    internal Shell.Io Io => new(this._stdin, this.Stdout, this.Stderr, this.Fds);
    /// <summary>
    /// Gets the file descriptors 3 and up that this command was given (<c>read -u 3 x 3&lt;file</c>).
    /// </summary>
    internal Dictionary<int, object>? Fds { get; init; }
    internal bool LastLineTerminated => this._stdin.LastTerminated;
    internal StdinBuffer StdinBuffer => this._stdin;

    /// <summary>
    /// Gets the budget of the call the command runs in.
    /// </summary>
    internal CallBudget Budget => this.Shell.Budget;

    /// <summary>
    /// Counts <paramref name="n"/> steps of the command's work against the call (see <see cref="CallBudget.Step"/>), which
    /// stops it when its time is up.
    /// </summary>
    internal void Step(long n = 1) => this.Shell.Budget.Step(this.CancellationToken, n);

    private long _lastInput; // The input file the command is working on, which it may hold whole without it counting.

    /// <summary>
    /// Gets what the command holds of the input files it read before the one it is working on, counted against the call's
    /// string limit until the command ends.
    /// </summary>
    internal long HeldInput { get; private set; }

    /// <summary>
    /// Counts an input file of <paramref name="chars"/> the command is about to work on (standard input counts as 0, as its
    /// pipe counts what it holds). A file of any size can be read, as it is bounded by the disk; a command that keeps the
    /// files it read before (sort, paste) counts them, while one that is done with each (cat, grep) passes
    /// <paramref name="streams"/>.
    /// </summary>
    internal void TakeInput(long chars, bool streams)
    {
        this.CancellationToken.ThrowIfCancellationRequested();
        if (!streams && this._lastInput > 0)
        {
            this.Budget.Retain(this._lastInput, $"{this.Name}: input", "the command holds every file it reads at once; give it fewer or smaller files at a time");
            this.HeldInput += this._lastInput;
        }

        this._lastInput = streams ? 0 : chars;
    }

    /// <summary>
    /// Runs another command with this command's standard output and standard error, as xargs does.
    /// </summary>
    /// <param name="argv">The command name followed by its arguments.</param>
    /// <param name="stdin">The text the command reads as standard input.</param>
    /// <returns>The command's exit code.</returns>
    public Task<int> InvokeAsync(IReadOnlyList<string> argv, string stdin = "") =>
        this.Shell.InvokeAsync(argv, new Shell.Io(new StdinBuffer(stdin), this.Stdout, this.Stderr), this.CancellationToken);
}

/// <summary>
/// Represents a bash array. Indexed arrays keep their elements in index order, and associative ones in insertion order.
/// </summary>
internal sealed class ShellArray(bool assoc)
{
    private sealed class ByIndex : IComparer<string> { public int Compare(string? a, string? b) => long.Parse(a!).CompareTo(long.Parse(b!)); }

    public bool Assoc { get; } = assoc;
    public IDictionary<string, string> Items { get; private init; } = assoc ? new Dictionary<string, string>(StringComparer.Ordinal) : new SortedDictionary<string, string>(new ByIndex());
    /// <summary>
    /// Gets or sets the index that <c>+=(x)</c> appends at: one past the highest index ever set.
    /// </summary>
    public long Next { get; set; }
    /// <summary>
    /// Identifies the shell state that owns this object. A shell or subshell copies an array before changing one it doesn't own.
    /// </summary>
    public int Epoch;

    public string? Get(string key) => this.Items.TryGetValue(key, out var v) ? v : null;

    public void Set(string key, string value)
    {
        this.Items[key] = value;
        if (!this.Assoc)
        {
            this.Next = Math.Max(this.Next, long.Parse(key) + 1);
        }
    }

    public ShellArray Clone(int epoch) => new(this.Assoc)
    {
        Items = this.Assoc ? new Dictionary<string, string>(this.Items, StringComparer.Ordinal) : new SortedDictionary<string, string>(this.Items, new ByIndex()),
        Next = this.Next, Epoch = epoch,
    };
}

internal abstract class ControlFlow : Exception;
internal sealed class LoopControl(bool isBreak, int levels) : ControlFlow { public bool IsBreak { get; } = isBreak; public int Levels { get; } = levels; }
internal sealed class ReturnSignal(int code) : ControlFlow { public int Code { get; } = code; }
internal sealed class ExitSignal(int code) : ControlFlow { public int Code { get; } = code; }
/// <summary>
/// Signals a bad substitution (other than a bad <c>@</c> operator): bash drops the rest of the line it is on, with status 1.
/// </summary>
internal sealed class LineAbort : ControlFlow;
/// <summary>
/// Signals a write to a pipe whose reader has gone, which ends the writing stage as SIGPIPE does (status 141, no message).
/// </summary>
internal sealed class BrokenPipe : ControlFlow;
/// <summary>
/// Signals an expansion error that ends a non-interactive bash, such as an arithmetic error in a subscript or a bad substitution.
/// </summary>
internal class FatalError(string message, int code) : ShellException(message, code);
/// <summary>
/// Signals that a safety limit was hit. It ends the whole tool call, so that an outer loop or caller can't carry on.
/// </summary>
/// <param name="message">The note that says which limit stopped the call.</param>
/// <param name="kind">The limit that was hit, as the value of the <c>topwater.shell.limit</c> telemetry attribute (docs/telemetry.md).</param>
internal sealed class LimitExceeded(string message, string kind) : ControlFlow
{
    public override string Message { get; } = message;
    public string Kind { get; } = kind;
}

public sealed partial class Shell
{
    /// <summary>
    /// Holds the standard streams for one command.
    /// </summary>
    /// <param name="Stdin">The command's standard input.</param>
    /// <param name="Out">The command's standard output.</param>
    /// <param name="Err">The command's standard error.</param>
    /// <param name="Fds">The file descriptors 3 and up redirected for one command (<c>3>&amp;1</c>), or <see langword="null"/> when none are.</param>
    internal readonly record struct Io(StdinBuffer Stdin, TextWriter Out, TextWriter Err, Dictionary<int, object>? Fds = null);

    internal const string ExecutableStub = "\u007fELF\u0002\u0001\u0001\0\0\0\0\0\0\0\0\0";

    /// <summary>
    /// Describes a new bash process (<c>bash -c</c>, <c>bash file</c>, <c>./script.sh</c>): its <c>$0</c>, the file it runs
    /// (if any), and its own options (<c>bash -e</c>).
    /// </summary>
    /// <param name="Arg0">The value of <c>$0</c>.</param>
    /// <param name="File">The script file the process runs, or <see langword="null"/>.</param>
    /// <param name="Setup">An action that sets up the process's own options, or <see langword="null"/>.</param>
    /// <param name="Login">
    /// Whether this is <c>bash -l</c>, which first reads /etc/profile and then the first of ~/.bash_profile, ~/.bash_login
    /// and ~/.profile.
    /// </param>
    internal sealed record NewProcess(string Arg0, string? File = null, Action? Setup = null, bool Login = false);
}
