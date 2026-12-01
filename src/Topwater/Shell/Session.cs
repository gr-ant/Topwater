// Copyright (c) Grant Miller. Licensed under the MIT License.

// The Shell members for snapshot, restore, fork, save, load and recording. See docs/architecture.md.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Topwater;

public sealed partial class Shell
{
    /// <summary>
    /// Captures the machine, its files and its session, as an immutable <see cref="ShellSnapshot"/>.
    /// </summary>
    /// <returns>The snapshot of the machine as it is now.</returns>
    /// <remarks>
    /// Taking a snapshot is cheap: file contents and arrays are shared, not copied. Call it between calls, not from inside a
    /// running command.
    /// </remarks>
    public ShellSnapshot Snapshot() => new(this.WithoutOverflow(this._mounts.Outside(this.Fs.Clone())), this.CaptureState(), this.Options.User, this.Options.Hostname, this.Now);

    /// <summary>
    /// Puts the machine back as <paramref name="snapshot"/> captured it.
    /// </summary>
    /// <param name="snapshot">The snapshot to restore.</param>
    /// <remarks>
    /// This shell keeps its own registered commands and the /usr/bin entries that list them. The snapshot is unchanged and can
    /// be restored again.
    /// </remarks>
    /// <exception cref="InvalidDataException">
    /// The snapshot attaches a source that you mounted at a different path from the one it names; nothing changes.
    /// </exception>
    public void Restore(ShellSnapshot snapshot)
    {
        this._mounts.Check(snapshot.State.Mounts);
        this.Fs.ReplaceWith(snapshot.Fs);
        this.WithoutOverflow(this.Fs); // The ring's notes were about calls this machine no longer remembers.
        this._overflowRing.Clear();
        this._mounts.Restore(snapshot.State.Mounts);
        this.ApplyState(snapshot.State);
        this.SyncProgramFiles();
        this.Hashed.Clear(); // The restored machine's programs may be somewhere else.
    }

    /// <summary>
    /// Creates a new shell with a copy of this machine that shares nothing mutable with it.
    /// </summary>
    /// <returns>The new shell.</returns>
    /// <remarks>
    /// The fork shares the registered command handlers, so a stateful one, such as an MCP mount's connection, is then used by
    /// both shells. Host programs (<see cref="HostCommandExtensions.RegisterHostCommand"/>) are the exception: they are bound to
    /// this shell's files, so register them again on the fork.
    /// </remarks>
    public Shell Fork()
    {
        var fork = new Shell(this.Options, this.WithoutOverflow(this._mounts.Outside(this.Fs.Clone())));
        fork._overflowNumber = this._overflowNumber; // The fork's model may hold notes naming the parent's files: no name is reused.
        foreach (var (name, command) in this._commands)
        {
            if (command.Handler.Target is not HostCommand)
            {
                fork._commands[name] = command;
            }
        }

        fork._builtinNames = this._builtinNames == null ? null : new(this._builtinNames);
        var state = this.CaptureState();
        fork._mounts.Sources = this._mounts.Sources.ToDictionary(kv => kv.Key, kv => (kv.Value.Source, kv.Value.Mode, new HashSet<string>(kv.Value.Paths))); // The fork's mounts use the same sources (for a replay, its recorded answers).
        fork._mounts.ReplayAnswers = this._mounts.ReplayAnswers;
        fork._mounts.LabelsBySource = new(this._mounts.LabelsBySource);
        fork._mounts.Restore(state.Mounts);
        fork.ApplyState(state);
        fork.SyncProgramFiles();
        return fork;
    }

    /// <summary>
    /// Saves the machine to a stream; the same as <c>Snapshot().Save(stream)</c>.
    /// </summary>
    /// <param name="stream">The stream to write the snapshot to.</param>
    public void Save(Stream stream) => this.Snapshot().Save(stream);

    /// <summary>
    /// Creates a new shell from a saved snapshot.
    /// </summary>
    /// <param name="stream">The stream to read the snapshot from.</param>
    /// <param name="options">
    /// The options for the new shell. When <see langword="null"/>, the snapshot's user and host name are used with the default
    /// limits.
    /// </param>
    /// <returns>The new shell, with the saved machine restored.</returns>
    /// <remarks>
    /// <para>
    /// <see cref="ShellSnapshot.Load(Stream, ShellOptions)"/> describes the checks made on the snapshot.
    /// </para>
    /// <para>
    /// The new shell has the built-ins but none of your registered commands. Register them again, or configure a shell first and
    /// call <c>shell.Restore(ShellSnapshot.Load(stream, shell.Options))</c>.
    /// </para>
    /// </remarks>
    public static Shell Load(Stream stream, ShellOptions? options = null)
    {
        var snapshot = ShellSnapshot.Load(stream, options);
        var shell = new Shell(options ?? new ShellOptions { User = snapshot.User, Hostname = snapshot.Hostname });
        shell.Restore(snapshot);
        return shell;
    }

    /// <summary>
    /// Starts recording this shell's calls.
    /// </summary>
    /// <param name="options">The recording options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The recorder, which is stopped with <see cref="ShellRecorder.Stop"/>.</returns>
    /// <remarks>
    /// <para>
    /// The machine as it is now becomes the start of the recording, and every <see cref="RunAsync(string, System.Threading.CancellationToken)"/> call until
    /// <see cref="ShellRecorder.Stop"/> is added to it.
    /// </para>
    /// <para>
    /// For a recording that replays exactly, create the shell with <see cref="ShellOptions.StartTime"/> and
    /// <see cref="ShellOptions.RandomSeed"/>. Stop the recording before running your own checks, since they also go through
    /// <see cref="RunAsync(string, System.Threading.CancellationToken)"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">This shell is already recording.</exception>
    public ShellRecorder StartRecording(RecordingOptions? options = null)
    {
        if (this.Recorder != null)
        {
            throw new InvalidOperationException("this shell is already recording; stop that recording first");
        }

        return this.Recorder = new ShellRecorder(this, options ?? new RecordingOptions());
    }

    /// <summary>
    /// Gets the registered commands that are not built-ins, which a replay target must register again.
    /// </summary>
    internal IEnumerable<string> AppCommandNames() => this._commands.Keys.Where(k => this._builtinNames?.Contains(k) != true).Order(StringComparer.Ordinal);
    private SavedState CaptureState()
    {
        this._state.Epoch = NextEpoch(); // The arrays are now shared with the snapshot, so each is copied before its next write.
        return new()
        {
            Cwd = this._state.Vars.Cwd, Variables = new(this.Environment, StringComparer.Ordinal), Attributes = new(this.VarAttrs, StringComparer.Ordinal),
            Unexported = new(this._state.Unexported, StringComparer.Ordinal), Arrays = new(this.Arrays, StringComparer.Ordinal),
            Functions = new(this.Functions, StringComparer.Ordinal), ExportedFunctions = new(this.ExportedFunctions, StringComparer.Ordinal),
            Aliases = new(this.Aliases, StringComparer.Ordinal), Traps = new(this.Traps, StringComparer.Ordinal),
            SetOptions = [.. this.OptionList.Where(o => o.On && SnapshotSetOptions.Contains(o.Name)).Select(o => o.Name)], IfsUnset = this._state.Vars.IfsUnset, Shopts = [.. this.Shopts],
            Positional = [.. this.Positional], DirStack = [.. this.DirStack], History = [.. this._history], LastExitCode = this.LastExitCode,
            SecondsBase = this._secondsBase, LastArg = this._state.LastArg, PipeStatus = [.. this._state.PipeStatus], Getopts = this.GetoptsState, Jobs = new(this._state.Jobs),
            LastBackgroundPid = this._state.LastBg, NextPid = this._nextPid, Clock = this._virtualNow, Random = this._random, Mounts = this._mounts.Capture(),
            SessionLabel = this.Labels?.Session.Bits,
        };
    }

    /// <summary>
    /// The <c>set -o</c> options a shell can change; the others in <see cref="OptionList"/> are fixed.
    /// </summary>
    internal static readonly HashSet<string> SnapshotSetOptions = ["errexit", "pipefail", "nounset", "noglob", "xtrace", "noclobber"];

    /// <summary>
    /// Copies <paramref name="s"/> into this shell, so that the snapshot it belongs to stays as it was.
    /// </summary>
    private void ApplyState(SavedState s)
    {
        this._state.Epoch = NextEpoch();
        this.Environment = new(s.Variables, StringComparer.Ordinal);
        this.VarAttrs = new(s.Attributes, StringComparer.Ordinal);
        this._state.Unexported.Clear(); this._state.Unexported.UnionWith(s.Unexported);
        this.Arrays = new(s.Arrays, StringComparer.Ordinal);
        this.Functions = new(s.Functions, StringComparer.Ordinal);
        this.ExportedFunctions.Clear(); this.ExportedFunctions.UnionWith(s.ExportedFunctions);
        this.Aliases = new(s.Aliases, StringComparer.Ordinal);
        this.Traps = new(s.Traps, StringComparer.Ordinal);
        (this.Errexit, this.Pipefail, this.Nounset, this.Noglob, this.Xtrace, this.Noclobber) = (On("errexit"), On("pipefail"), On("nounset"), On("noglob"), On("xtrace"), On("noclobber"));
        bool On(string name) => s.SetOptions.Contains(name);
        this._state.Vars.IfsUnset = s.IfsUnset;
        this.Shopts = [.. s.Shopts];
        this.Positional = [.. s.Positional];
        this.DirStack.Clear(); this.DirStack.AddRange(s.DirStack);
        this._history.Clear(); this._history.AddRange(s.History);
        this._historyChars = this._history.Sum(h => (long)h.Length);
        this.LastExitCode = s.LastExitCode;
        this._secondsBase = s.SecondsBase;
        this._state.LastArg = s.LastArg;
        this._state.PipeStatus = [.. s.PipeStatus];
        this.GetoptsState = s.Getopts;
        this._state.Jobs.Clear(); foreach (var (pid, code) in s.Jobs)
        {
            this._state.Jobs[pid] = code;
        }

        this._state.LastBg = s.LastBackgroundPid;
        this._nextPid = s.NextPid;
        // A deterministic shell picks up the time and random state where the snapshot left them; any other shell keeps its own.
        if (this._virtualNow != null && s.Clock is { } clock)
        {
            this._virtualNow = clock;
        }

        if (this._random != null && s.Random is { } random)
        {
            this._random = random;
        }

        if (this.Labels is { } labels)
        {
            // A machine saved without labels may hold anything the model saw, so everything in it gets the default label.
            var unlabeled = s.SessionLabel is null;
            labels.Session = Taint.Of(s.SessionLabel ?? labels.Options.DefaultLabel.Bits, unlabeled ? "a snapshot saved without labels" : null);
            if (unlabeled)
            {
                this.Fs.RaiseAll(labels.Options.DefaultLabel.Bits);
            }
        }

        this._state.Vars.VariableChars = this.StoredChars();
        this._state.Vars.Cwd = this.Fs.IsDirectory(s.Cwd) || this._mounts.Find(s.Cwd) != null ? s.Cwd : "/"; // A mount is listed at the next call.
    }
}
