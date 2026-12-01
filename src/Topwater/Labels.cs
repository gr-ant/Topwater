// Copyright (c) Grant Miller. Licensed under the MIT License.

// Information-flow labels, step 1: where data came from decides where it may go. See docs/labels.md.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Says whether data can be relied on: written by the host, or from an outside party such as a web page.
/// </summary>
[Experimental("TW006")]
public enum Integrity
{
    /// <summary>
    /// The data comes from the host or from the agent's own command text.
    /// </summary>
    Trusted,

    /// <summary>
    /// The data comes, at least in part, from an outside party (a web response, by default).
    /// </summary>
    Untrusted,
}

/// <summary>
/// Says whether data may leave the machine.
/// </summary>
[Experimental("TW006")]
public enum Confidentiality
{
    /// <summary>
    /// The data may go anywhere.
    /// </summary>
    Public,

    /// <summary>
    /// The data must stay away from sinks that accept only public data.
    /// </summary>
    Private,
}

/// <summary>
/// Represents what is known about a piece of data: whether it can be trusted and whether it may leave the machine.
/// </summary>
/// <remarks>
/// <para>
/// Labels only rise as data is combined: <see cref="Join"/> keeps the stricter value on each axis. The default label,
/// <c>new DataLabel()</c>, is trusted and public, which is what the host's own data and the agent's command text get.
/// </para>
/// <para>
/// See docs/labels.md.
/// </para>
/// </remarks>
/// <param name="Integrity">Whether the data can be trusted.</param>
/// <param name="Confidentiality">Whether the data may leave the machine.</param>
[Experimental("TW006")]
public readonly record struct DataLabel(Integrity Integrity, Confidentiality Confidentiality)
{
    /// <summary>
    /// Gets the label of trusted, private data, such as a host's private mount.
    /// </summary>
    public static DataLabel Private => new(Integrity.Trusted, Confidentiality.Private);

    /// <summary>
    /// Gets the label of untrusted, public data, such as a web page.
    /// </summary>
    public static DataLabel Untrusted => new(Integrity.Untrusted, Confidentiality.Public);

    /// <summary>
    /// Combines two labels, as data made from both of them gets: untrusted if either is, private if either is.
    /// </summary>
    /// <param name="other">The other label.</param>
    /// <returns>The combined label.</returns>
    public DataLabel Join(DataLabel other) => FromBits(this.Bits | other.Bits);

    /// <summary>
    /// Returns whether data with this label may reach a sink that accepts <paramref name="accepts"/>.
    /// </summary>
    /// <param name="accepts">The most the sink accepts.</param>
    /// <returns><see langword="true"/> when this label is no stricter than <paramref name="accepts"/> on either axis.</returns>
    public bool CanFlowTo(DataLabel accepts) => (this.Bits & ~accepts.Bits) == 0;

    /// <summary>
    /// Returns the label as two words, such as <c>trusted public</c> or <c>untrusted private</c>.
    /// </summary>
    /// <returns>The label's text.</returns>
    public override string ToString() => Text(this.Bits);

    // Any value but the lowest counts as the higher one, so an out-of-range enum value can't lower a label.
    internal byte Bits => (byte)((this.Integrity != Integrity.Trusted ? LabelFlow.UntrustedBit : 0) | (this.Confidentiality != Confidentiality.Public ? LabelFlow.PrivateBit : 0));

    internal static DataLabel FromBits(int bits) =>
        new((bits & LabelFlow.UntrustedBit) != 0 ? Integrity.Untrusted : Integrity.Trusted, (bits & LabelFlow.PrivateBit) != 0 ? Confidentiality.Private : Confidentiality.Public);

    internal static string Text(int bits) => ((bits & LabelFlow.UntrustedBit) != 0 ? "untrusted " : "trusted ") + ((bits & LabelFlow.PrivateBit) != 0 ? "private" : "public");

    /// <summary>
    /// Reads the text <see cref="ToString"/> writes; returns <see langword="null"/> for anything else.
    /// </summary>
    internal static byte? Parse(string? text) => text switch
    {
        "trusted public" => 0,
        "untrusted public" => LabelFlow.UntrustedBit,
        "trusted private" => LabelFlow.PrivateBit,
        "untrusted private" => LabelFlow.UntrustedBit | LabelFlow.PrivateBit,
        _ => null,
    };
}

/// <summary>
/// Specifies whether a shell tracks labels, and whether it blocks what breaks them.
/// </summary>
[Experimental("TW006")]
public enum LabelMode
{
    /// <summary>
    /// Labels are not tracked. This is the default.
    /// </summary>
    Off,

    /// <summary>
    /// Labels are tracked and each violation is logged on the call's telemetry span, but nothing is blocked and no output
    /// changes.
    /// </summary>
    DryRun,

    /// <summary>
    /// Labels are tracked, and data is kept from every sink that does not accept its label.
    /// </summary>
    Enforce,
}

/// <summary>
/// Specifies what happens, under <see cref="LabelMode.Enforce"/>, when data would reach a sink that does not accept it.
/// </summary>
[Experimental("TW006")]
public enum LabelViolationAction
{
    /// <summary>
    /// The effect is refused, as a policy block.
    /// </summary>
    Refuse,

    /// <summary>
    /// A web or API request asks <see cref="ShellOptions.EffectApprover"/>, which may let it through. A write into a mount is
    /// still refused, since it can't wait.
    /// </summary>
    Ask,
}

/// <summary>
/// Represents a shell's label settings (<see cref="ShellOptions.Labels"/>).
/// </summary>
/// <remarks>
/// See docs/labels.md for what labels follow, what they can't see, and how to set up sources and sinks.
/// </remarks>
[Experimental("TW006")]
public sealed class LabelOptions
{
    /// <summary>
    /// Gets whether labels are tracked and enforced. The default is <see cref="LabelMode.Off"/>.
    /// </summary>
    public LabelMode Mode { get; init; }

    /// <summary>
    /// Gets the label every file and the session get when a snapshot without labels is restored into a shell that tracks
    /// them. The default is <see cref="DataLabel.Private"/>.
    /// </summary>
    public DataLabel DefaultLabel { get; init; } = DataLabel.Private;

    /// <summary>
    /// Gets what a violation does under <see cref="LabelMode.Enforce"/>. The default is <see cref="LabelViolationAction.Refuse"/>.
    /// </summary>
    public LabelViolationAction OnViolation { get; init; }

    /// <summary>
    /// Gets the labels of registered programs' output, by program name; a program not listed adds nothing.
    /// </summary>
    public IReadOnlyDictionary<string, DataLabel> Programs { get; init; } = new Dictionary<string, DataLabel>(StringComparer.Ordinal);
}

/// <summary>
/// Represents how a source is mounted, with its labels (<see cref="Shell.MountAsync(string, IMountSource, MountOptions, System.Threading.CancellationToken)"/>).
/// </summary>
[Experimental("TW006")]
public sealed class MountOptions
{
    /// <summary>
    /// Gets the mount's mode. The default is <see cref="MountMode.ReadOnly"/>.
    /// </summary>
    public MountMode Mode { get; init; }

    /// <summary>
    /// Gets the label of everything the source lists and holds. The default is trusted and public.
    /// </summary>
    public DataLabel Label { get; init; }

    /// <summary>
    /// Gets the most the agent may write into the mount, or <see langword="null"/> (the default) for <see cref="Label"/>: the
    /// mount then holds only data as trusted and as public as its label says.
    /// </summary>
    /// <remarks>
    /// A value above <see cref="Label"/> raises the label of what the mount lists and holds to it as well, since what the
    /// agent writes there comes back from the source.
    /// </remarks>
    public DataLabel? Accepts { get; init; }

    /// <summary>
    /// Gets one line that says what the mount holds, such as "Open support tickets, one Markdown file each", or
    /// <see langword="null"/> (the default) for the source's own description, if it has one.
    /// </summary>
    /// <remarks>
    /// It appears in the bash tool's description (<see cref="BashTool.DescriptionFor"/>) and in <c>VFS.md</c>, cleaned and cut
    /// to 150 characters. It is not saved in snapshots.
    /// </remarks>
    [Experimental("TW009")]
    public string? Description { get; init; }
}

/// <summary>
/// Represents a mount source that can give each file a label of its own, on top of the mount's
/// (<see cref="MountOptions.Label"/>).
/// </summary>
/// <remarks>
/// <para>
/// When the shell tracks labels, the mount asks for a file's label each time it fetches the file's content, after reading it
/// from the source and before it reaches the machine, and the file gets the mount's label joined with this one: a source can raise a file's label, never
/// lower it. Names, sizes and times keep the mount's label. With labels off, the mount never asks.
/// </para>
/// <para>
/// When the label can't be known, throw: the file then gets <see cref="LabelOptions.DefaultLabel"/> (private by default) and
/// the exception goes to <see cref="ShellOptions.OnHostError"/>, never to the agent. See docs/labels.md.
/// </para>
/// </remarks>
[Experimental("TW015")]
public interface ILabeledSource : IMountSource
{
    /// <summary>
    /// Gets the label of a file's content.
    /// </summary>
    /// <param name="path">The file's canonical path within the source.</param>
    /// <param name="entry">The file's entry as the source listed it.</param>
    /// <param name="content">The content just read, which the label is for; it may be newer than <paramref name="entry"/>.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests; it is canceled at the call's time limit.</param>
    /// <returns>The file's own label; <c>default</c> (trusted, public) adds nothing to the mount's.</returns>
    Task<DataLabel> LabelAsync(string path, MountEntry entry, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);
}

/// <summary>
/// A label with the names of where its untrusted and private parts came from, so that a block can say.
/// </summary>
internal readonly record struct Taint(byte Bits, string? UntrustedFrom = null, string? PrivateFrom = null)
{
    public static Taint Of(byte bits, string? from) =>
        new(bits, (bits & LabelFlow.UntrustedBit) != 0 ? from : null, (bits & LabelFlow.PrivateBit) != 0 ? from : null);

    public Taint Join(Taint other) => (other.Bits & ~this.Bits) == 0 ? this
        : new((byte)(this.Bits | other.Bits), this.UntrustedFrom ?? other.UntrustedFrom, this.PrivateFrom ?? other.PrivateFrom);
}

/// <summary>
/// One shell's labels: the label of the command running now, the call floor, the session label, and the checks at the sinks.
/// </summary>
/// <remarks>
/// <para>
/// A command starts with the floor, its stdin's label and its caller's label, and every file it reads joins in. What it
/// writes is stamped with that label (a file in the file system, a pipe's or a substitution's buffer). The floor rises when
/// data enters shell state or control flow (<c>$(...)</c>, <c>read</c>, <c>$?</c>, a tested exit status, a glob), and
/// every later command in the call gets at least the floor. At the end of the call, the session label rises by what
/// reached the tool output; the next call's floor starts there, since the model may retype what it was shown.
/// </para>
/// <para>
/// The shell runs one command at a time, so plain fields are enough.
/// </para>
/// </remarks>
internal sealed class LabelFlow(Shell shell, LabelOptions options)
{
    public const byte UntrustedBit = 1;
    public const byte PrivateBit = 2;
    private const int MaxSourceChars = 200;

    public readonly LabelOptions Options = options;
    public bool Enforce => this.Options.Mode == LabelMode.Enforce;

    /// <summary>
    /// Gets or sets whether a call is running; outside one, the host's reads and writes are not tracked.
    /// </summary>
    public bool Active;
    public Taint Current, Floor, Session;
    /// <summary>
    /// The label of <c>$?</c>: the join of the last pipeline's commands.
    /// </summary>
    public Taint Status;
    /// <summary>
    /// The label of the command that just finished, for its pipeline's <see cref="Status"/>.
    /// </summary>
    public Taint LastCommand;
    private int _pipelines;
    private int _calls;
    /// <summary>
    /// The first block of the call, for the tool output's trailer.
    /// </summary>
    public string? Blocked;

    public byte Stamp => this.Active ? this.Current.Bits : (byte)0;

    /// <summary>
    /// Gets or sets what belongs to one flow of a pipeline (Shell.Flow): the running command's label and the last statuses'.
    /// </summary>
    public (Taint Current, Taint LastCommand, Taint Status, int Pipelines) Part
    {
        get => (this.Current, this.LastCommand, this.Status, this._pipelines);
        set => (this.Current, this.LastCommand, this.Status, this._pipelines) = value;
    }

    public void Read(byte bits, string from)
    {
        if (this.Active && (bits & ~this.Current.Bits) != 0)
        {
            this.Current = this.Current.Join(Taint.Of(bits, Show(from)));
        }
    }

    public void Read(DataLabel label, string from) => this.Read(label.Bits, from);

    public void RaiseFloor(Taint t)
    {
        this.Floor = this.Floor.Join(t);
        this.Current = this.Current.Join(t);
    }

    /// <summary>
    /// Starts a call: the command text comes from the model, so the floor starts at the session label.
    /// </summary>
    public void BeginCall()
    {
        if (this._calls++ > 0)
        {
            return; // A command's handler running a call of its own: it goes on under the outer call's labels.
        }

        var s = this.Session;
        this.Floor = new(s.Bits, Earlier(s.Bits, UntrustedBit, s.UntrustedFrom), Earlier(s.Bits, PrivateBit, s.PrivateFrom));
        this.Current = this.Status = this.LastCommand = this.Floor;
        this.Blocked = null;
        this.Active = true;
    }

    private const string Shown = "what an earlier call showed the model";

    private static string? Earlier(byte bits, byte bit, string? from) =>
        (bits & bit) == 0 ? null : from is null ? Shown : from.StartsWith(Shown, StringComparison.Ordinal) ? from : $"{Shown} ({from})";

    /// <summary>
    /// Ends the call: the session label rises by the tool output's label, the floor and the exit status's label.
    /// </summary>
    public void EndCall(Taint stdout, Taint stderr)
    {
        if (--this._calls > 0)
        {
            // The nested call's result goes back to the handler, not to the model: the handler's command carries its label.
            this.Current = this.Current.Join(stdout).Join(stderr).Join(this.Status);
            return;
        }

        this.Session = this.Session.Join(stdout).Join(stderr).Join(this.Floor).Join(this.Status);
        this.Active = false;
        this.Current = default;
    }

    /// <summary>
    /// Starts a command: it gets the floor and the labels of its inputs on top of its caller's.
    /// </summary>
    public (Taint Outer, int Pipelines) Enter(Shell.Io io)
    {
        var saved = (this.Current, this._pipelines);
        var now = this.Current.Join(this.Floor).Join(io.Stdin.Label);
        if (io.Fds is { } fds)
        {
            foreach (var fd in fds.Values)
            {
                if (fd is StdinBuffer b)
                {
                    now = now.Join(b.Label);
                }
            }
        }

        this.Current = now;
        return saved;
    }

    /// <summary>
    /// Ends a command: its exit status carries its label, and the label of the last pipeline it ran.
    /// </summary>
    public void Leave((Taint Outer, int Pipelines) saved)
    {
        this.LastCommand = this._pipelines != saved.Pipelines ? this.Current.Join(this.Status) : this.Current;
        this.Current = saved.Outer;
    }

    public void EndPipeline(Taint stages)
    {
        this.Status = stages;
        this._pipelines++;
    }

    /// <summary>
    /// Runs <paramref name="work"/> with its reads raising the floor instead of only the command's label.
    /// </summary>
    public T ToFloor<T>(Func<T> work)
    {
        var outer = this.Current;
        this.Current = default;
        try { return work(); }
        finally
        {
            var read = this.Current;
            this.Current = outer;
            this.RaiseFloor(read);
        }
    }

    /// <summary>
    /// Stamps the writes of the returned scope with <paramref name="label"/>, even outside a call (mount code that writes
    /// what it holds back into the tree).
    /// </summary>
    /// <remarks>
    /// Keep everything inside the scope synchronous, with no pipe reads: pipeline stages switch only at an await or a
    /// pipe read, and a switch inside the scope would let one stage's label leak into another (LabelAttackTests).
    /// </remarks>
    public Scope As(Taint label)
    {
        var scope = new Scope(this, this.Current, this.Active);
        this.Current = label;
        this.Active = true;
        return scope;
    }

    internal readonly struct Scope(LabelFlow flow, Taint current, bool active) : IDisposable
    {
        public void Dispose() => (flow.Current, flow.Active) = (current, active);
    }

    // ---------- sinks ----------

    /// <summary>
    /// Checks the running command's data against what <paramref name="sink"/> accepts. Returns the block message when it
    /// may not go (under <see cref="LabelMode.Enforce"/>), or <see langword="null"/> when it may; a violation under
    /// <see cref="LabelMode.DryRun"/> is only logged.
    /// </summary>
    /// <param name="message">Builds the message from the source, the data's label word and the accepted label word.</param>
    public string? Check(Taint data, DataLabel accepts, string sink, Func<string, string, string, string> message, bool asking = false)
    {
        int over = data.Bits & ~accepts.Bits;
        if (!this.Active || over == 0)
        {
            return null;
        }

        var source = (over & PrivateBit) != 0 ? data.PrivateFrom : data.UntrustedFrom;
        var text = message(source ?? "an earlier command", Words(over), (over & UntrustedBit) != 0 && (over & PrivateBit) != 0 ? "trusted, public" : (over & PrivateBit) != 0 ? "public" : "trusted");
        var action = !this.Enforce ? "logged" : asking ? "asked" : "refused";
        shell.AuditTrail?.NoteLabel(sink, Words(over), action);
        if (shell.CallActivity is { } activity)
        {
            var tags = new ActivityTagsCollection { ["topwater.label.sink"] = sink, ["topwater.label.data"] = Words(over), ["topwater.label.action"] = action };
            if (shell.Options.EnableSensitiveTelemetryData)
            {
                tags["topwater.label.source"] = source;
            }

            activity.AddEvent(new("topwater.shell.label_violation", tags: tags));
        }

        return this.Enforce ? text : null;
    }

    /// <summary>
    /// Notes a block for the tool output's trailer.
    /// </summary>
    public void NoteBlocked(string message) => this.Blocked ??= message;

    /// <summary>
    /// Checks a write into a mount (called by the file system as the agent writes); throws the block under
    /// <see cref="LabelMode.Enforce"/>.
    /// </summary>
    public void CheckWrite(string path, byte label)
    {
        if (label == 0 || shell.MountFor(path) is not { } mount || (label & ~mount.Accepts) == 0)
        {
            return;
        }

        var data = this.Current.Join(Taint.Of(label, path));
        if (this.Check(data, DataLabel.FromBits(mount.Accepts), mount.Path, (source, label, accepts) =>
            CommandSpec.Message("mount", "labelBlocked", ("source", source), ("label", label), ("mount", mount.Path), ("accepts", accepts))) is { } blocked)
        {
            this.NoteBlocked($"{path}: {blocked}");
            throw new ShellException($"{path}: {blocked}");
        }
    }

    private static string Words(int bits) => (bits & UntrustedBit) != 0 && (bits & PrivateBit) != 0 ? "untrusted and private" : (bits & PrivateBit) != 0 ? "private" : "untrusted";

    private static string Show(string from) => EffectGate.Show(from, MaxSourceChars);
}
