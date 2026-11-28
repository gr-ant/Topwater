// Copyright (c) Grant Miller. Licensed under the MIT License.

// Shell: snapshot, restore, fork, save, load and recording. See docs/architecture.md.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Topwater;

public sealed partial class Shell
{
    /// <summary>Captures the machine (files and session) as an immutable <see cref="ShellSnapshot"/>. Cheap: file contents
    /// and arrays are shared, not copied. Call it between calls, not from inside a running command.</summary>
    public ShellSnapshot Snapshot() => new(this._mounts.Outside(this.Fs.Clone()), this.CaptureState(), this.Options.User, this.Options.Hostname, this.Now);

    /// <summary>Puts the machine back as <paramref name="snapshot"/> captured it. This shell keeps its own registered commands
    /// (and the /usr/bin entries that list them); the snapshot is unchanged and can be restored again. A snapshot that attaches a
    /// source you mounted at another path than yours is refused (InvalidDataException) and nothing changes.</summary>
    public void Restore(ShellSnapshot snapshot)
    {
        this._mounts.Check(snapshot.State.Mounts);
        this.Fs.ReplaceWith(snapshot.Fs);
        this._mounts.Restore(snapshot.State.Mounts);
        this.ApplyState(snapshot.State);
        this.SyncProgramFiles();
        this.Hashed.Clear(); // the restored machine's programs may be elsewhere
    }

    /// <summary>
    /// A new shell with a copy of this machine that shares nothing mutable with it. It shares the registered command handlers
    /// (a stateful one, such as an MCP mount's connection, is then used by both), except host programs
    /// (<see cref="HostCommandExtensions.RegisterHostCommand"/>), which are bound to this shell's files: register them again on the fork.
    /// </summary>
    public Shell Fork()
    {
        var fork = new Shell(this.Options, this._mounts.Outside(this.Fs.Clone()));
        foreach (var (name, command) in this._commands)
        {
            if (command.Handler.Target is not HostCommand)
            {
                fork._commands[name] = command;
            }
        }

        fork._builtinNames = this._builtinNames == null ? null : new(this._builtinNames);
        var state = this.CaptureState();
        fork._mounts.Sources = this._mounts.Sources.ToDictionary(kv => kv.Key, kv => (kv.Value.Source, kv.Value.Mode, new HashSet<string>(kv.Value.Paths))); // the fork's mounts use the same sources (a replay's: its answers)
        fork._mounts.ReplayAnswers = this._mounts.ReplayAnswers;
        fork._mounts.Restore(state.Mounts);
        fork.ApplyState(state);
        fork.SyncProgramFiles();
        return fork;
    }

    /// <summary>Saves the machine; same as <c>Snapshot().Save(stream)</c>.</summary>
    public void Save(Stream stream) => this.Snapshot().Save(stream);

    /// <summary>
    /// A new shell from a saved snapshot (see <see cref="ShellSnapshot.Load(Stream, ShellOptions)"/> for the checks). It has the built-ins but none of
    /// your registered commands: register them again, or configure a shell first and call
    /// <c>shell.Restore(ShellSnapshot.Load(stream, shell.Options))</c>. Without <paramref name="options"/>, the snapshot's user and
    /// host name are used with the default limits.
    /// </summary>
    public static Shell Load(Stream stream, ShellOptions? options = null)
    {
        var snapshot = ShellSnapshot.Load(stream, options);
        var shell = new Shell(options ?? new ShellOptions { User = snapshot.User, Hostname = snapshot.Hostname });
        shell.Restore(snapshot);
        return shell;
    }

    /// <summary>
    /// Starts recording this shell's calls: the machine now becomes the recording's start and every <see cref="RunAsync"/> call
    /// until <see cref="ShellRecorder.Stop"/> is added. For a recording that replays exactly, create the shell with
    /// <see cref="ShellOptions.StartTime"/> and <see cref="ShellOptions.RandomSeed"/>. Stop it before your own checks, which also go through RunAsync.
    /// </summary>
    public ShellRecorder StartRecording(RecordingOptions? options = null)
    {
        if (this.Recorder != null)
        {
            throw new InvalidOperationException("this shell is already recording; stop that recording first");
        }

        return this.Recorder = new ShellRecorder(this, options ?? new RecordingOptions());
    }

    /// <summary>The registered commands that aren't built-ins: what a replay target must register again.</summary>
    internal IEnumerable<string> AppCommandNames() => this._commands.Keys.Where(k => this._builtinNames?.Contains(k) != true).Order(StringComparer.Ordinal);
    private ShellState CaptureState()
    {
        this._epoch = NextEpoch(); // the arrays are now shared with the snapshot: copy each before its next write
        return new()
        {
            Cwd = this._cwd, Variables = new(this.Environment, StringComparer.Ordinal), Attributes = new(this.VarAttrs, StringComparer.Ordinal),
            Unexported = new(this._unexported, StringComparer.Ordinal), Arrays = new(this.Arrays, StringComparer.Ordinal),
            Functions = new(this.Functions, StringComparer.Ordinal), ExportedFunctions = new(this.ExportedFunctions, StringComparer.Ordinal),
            Aliases = new(this.Aliases, StringComparer.Ordinal), Traps = new(this.Traps, StringComparer.Ordinal),
            SetOptions = [.. this.OptionList.Where(o => o.On && SnapshotSetOptions.Contains(o.Name)).Select(o => o.Name)], IfsUnset = this._ifsUnset, Shopts = [.. this.Shopts],
            Positional = [.. this.Positional], DirStack = [.. this.DirStack], History = [.. this._history], LastExitCode = this.LastExitCode,
            SecondsBase = this._secondsBase, LastArg = this._lastArg, PipeStatus = [.. this._pipeStatus], Getopts = this.GetoptsState, Jobs = new(this._jobs),
            LastBackgroundPid = this._lastBg, NextPid = this._nextPid, Clock = this._virtualNow, Random = this._random, Mounts = this._mounts.Capture(),
        };
    }

    /// <summary>The set -o options a shell can change (the others in <see cref="OptionList"/> are fixed).</summary>
    internal static readonly HashSet<string> SnapshotSetOptions = ["errexit", "pipefail", "nounset", "noglob", "xtrace", "noclobber"];

    /// <summary>Copies <paramref name="s"/> in, so the snapshot it belongs to stays as it was.</summary>
    private void ApplyState(ShellState s)
    {
        this._epoch = NextEpoch();
        this.Environment = new(s.Variables, StringComparer.Ordinal);
        this.VarAttrs = new(s.Attributes, StringComparer.Ordinal);
        this._unexported.Clear(); this._unexported.UnionWith(s.Unexported);
        this.Arrays = new(s.Arrays, StringComparer.Ordinal);
        this.Functions = new(s.Functions, StringComparer.Ordinal);
        this.ExportedFunctions.Clear(); this.ExportedFunctions.UnionWith(s.ExportedFunctions);
        this.Aliases = new(s.Aliases, StringComparer.Ordinal);
        this.Traps = new(s.Traps, StringComparer.Ordinal);
        (this.Errexit, this.Pipefail, this.Nounset, this.Noglob, this.Xtrace, this.Noclobber) = (On("errexit"), On("pipefail"), On("nounset"), On("noglob"), On("xtrace"), On("noclobber"));
        bool On(string name) => s.SetOptions.Contains(name);
        this._ifsUnset = s.IfsUnset;
        this.Shopts = [.. s.Shopts];
        this.Positional = [.. s.Positional];
        this.DirStack.Clear(); this.DirStack.AddRange(s.DirStack);
        this._history.Clear(); this._history.AddRange(s.History);
        this._historyChars = this._history.Sum(h => (long)h.Length);
        this.LastExitCode = s.LastExitCode;
        this._secondsBase = s.SecondsBase;
        this._lastArg = s.LastArg;
        this._pipeStatus = [.. s.PipeStatus];
        this.GetoptsState = s.Getopts;
        this._jobs.Clear(); foreach (var (pid, code) in s.Jobs)
        {
            this._jobs[pid] = code;
        }

        this._lastBg = s.LastBackgroundPid;
        this._nextPid = s.NextPid;
        // a deterministic shell picks up the time and random state where the snapshot left them; another keeps its own
        if (this._virtualNow != null && s.Clock is { } clock)
        {
            this._virtualNow = clock;
        }

        if (this._random != null && s.Random is { } random)
        {
            this._random = random;
        }

        this._variableChars = this.StoredChars();
        this._cwd = this.Fs.IsDirectory(s.Cwd) || this._mounts.Find(s.Cwd) != null ? s.Cwd : "/"; // a mount is listed at the next call
    }
}
