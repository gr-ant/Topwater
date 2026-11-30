// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Cli;

#pragma warning disable TW006 // a copy can carry an information-flow label (experimental)

/// <summary>
/// Holds the options every subcommand accepts: limits, a state file, and copies in from and out to the host.
/// </summary>
internal sealed class MachineOptions
{
    public string? State { get; set; }
    public string? From { get; set; }
    public List<(string Host, string Vfs)> Imports { get; } = [];
    public List<(string Vfs, string Host)> Exports { get; } = [];
    public double? TimeoutSeconds { get; set; }
    public long? DiskMegabytes { get; set; }
    /// <summary>
    /// Gets or sets the session name that <c>topwater mount</c> reaches the running machine by, or <see langword="null"/> for
    /// no control channel.
    /// </summary>
    public string? Session { get; set; }
    /// <summary>
    /// Gets the host folders that <c>topwater mount</c> may copy or mount from; empty means any.
    /// </summary>
    public List<string> AllowMount { get; } = [];

    public ShellOptions ToShellOptions()
    {
        var o = new ShellOptions();
        return new ShellOptions
        {
            MaxCallDuration = this.TimeoutSeconds is { } t ? TimeSpan.FromSeconds(t) : o.MaxCallDuration,
            MaxFileSystemBytes = this.DiskMegabytes is { } d ? d << 20 : o.MaxFileSystemBytes,
        };
    }
}

/// <summary>
/// Represents one simulated machine for the length of a command.
/// </summary>
/// <remarks>
/// The machine is loaded from <see cref="MachineOptions.State"/> if that file exists, otherwise from
/// <see cref="MachineOptions.From"/>, otherwise it starts fresh. The <c>--import</c> copies are applied, the state is saved
/// back after each call, and the <c>--export</c> paths are copied out on <see cref="Close"/>. The host is touched only at
/// those points, and only at the paths the user named.
/// </remarks>
internal sealed class Machine
{
    private readonly MachineOptions _options;
    private readonly TextWriter _log;
    public Shell Shell { get; }

    private Machine(MachineOptions options, Shell shell, TextWriter log) { this._options = options; this.Shell = shell; this._log = log; }

    /// <summary>
    /// Opens the machine.
    /// </summary>
    /// <param name="options">The machine options.</param>
    /// <param name="log">The writer that receives diagnostics.</param>
    /// <param name="saves">Whether the caller will save the state file; <see langword="false"/> when it only reads it.</param>
    /// <returns>The opened machine.</returns>
    /// <exception cref="CliException">
    /// The state file or an import is bad, or, when <paramref name="saves"/> is <see langword="true"/>, the state file
    /// cannot be written.
    /// </exception>
    public static Machine Open(MachineOptions options, TextWriter log, bool saves = true)
    {
        var shell = new Shell(options.ToShellOptions());
        RefuseHistory(options.State, shell.Options);
        var start = options.State is { } s && File.Exists(s) ? s : options.From;
        if (start is { } state)
        {
            try
            {
                using var file = File.OpenRead(state);
                shell.Restore(ShellSnapshot.Load(file, shell.Options));
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                throw new CliException($"{state}: {e.Message}");
            }
        }
        if (saves && options.State is { } path)
        {
            CheckWritable(path);
        }

        foreach (var (host, vfs) in options.Imports)
        {
            Import(shell, host, vfs, warn: log.WriteLine);
        }

        return new Machine(options, shell, log);
    }

    /// <summary>
    /// Refuses a state file that holds a recording.
    /// </summary>
    /// <remarks>
    /// A state file is rewritten after every command with the machine alone, so a recording stored there would lose its
    /// history and checkpoints. The error points at the ways to use it that leave it as it is.
    /// </remarks>
    /// <param name="state">The state file path, or <see langword="null"/> when there is none.</param>
    /// <param name="limits">The limits that apply while reading the file.</param>
    /// <exception cref="CliException">The file cannot be read or is a recording.</exception>
    public static void RefuseHistory(string? state, ShellOptions limits)
    {
        if (state == null || !File.Exists(state))
        {
            return;
        }

        bool history;
        try
        {
            using var file = File.OpenRead(state);
            history = ShellSnapshot.HasHistory(file, limits);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            throw new CliException($"{state}: {e.Message}");
        }
        if (history)
        {
            throw new CliException($"{state} is a recording; --state would overwrite it with the machine alone and lose its history. " +
                $"Start from it with --from {state} (never written), or copy its machine into a new state file with: topwater import {state} --state NEW");
        }
    }

    /// <summary>
    /// Fails at start, not at the first save, when the state file cannot be written.
    /// </summary>
    /// <remarks>
    /// In a container or under an MCP client a failed save is easy to miss, and the machine would be gone at the next start.
    /// </remarks>
    private static void CheckWritable(string state)
    {
        var temp = state + ".tmp";   // This is the file SaveTo writes first.
        try
        {
            using (File.Create(temp)) { }
            File.Delete(temp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"--state {state}: cannot be written: {e.Message}");
        }
    }

    /// <summary>
    /// Writes the state file, if there is one.
    /// </summary>
    /// <remarks>
    /// This is called after every command, so a killed process loses at most one command's changes.
    /// </remarks>
    /// <returns><see langword="false"/> if writing failed; otherwise, <see langword="true"/>.</returns>
    public bool Save()
    {
        if (this._options.State is not { } state)
        {
            return true;
        }

        try { SaveTo(this.Shell, state); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { this._log.WriteLine($"topwater: could not save {state}: {e.Message}"); return false; }
    }

    /// <summary>
    /// Saves under the shell's call lock, so a mount from the control channel can't change the machine while it is written.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the wait for the lock.</param>
    /// <returns>What <see cref="Save"/> returns.</returns>
    public Task<bool> SaveGatedAsync(CancellationToken cancellationToken) => this.Shell.RunGatedAsync(() => Task.FromResult(this.Save()), cancellationToken);

    private readonly ConcurrentQueue<string> _notes = new();

    /// <summary>
    /// Adds a line the agent sees before its next command's output, such as what the user mounted meanwhile.
    /// </summary>
    /// <param name="line">The line, without a newline.</param>
    public void Note(string line) => this._notes.Enqueue(line);

    /// <summary>
    /// Takes the waiting notes, each followed by a newline, or an empty string when there are none.
    /// </summary>
    /// <returns>The notes.</returns>
    public string TakeNotes()
    {
        var sb = new StringBuilder();
        while (this._notes.TryDequeue(out var line))
        {
            sb.Append(line).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Saves the state, then copies each <c>--export</c> path out to the host.
    /// </summary>
    /// <returns><see langword="false"/> if the save or an export failed; otherwise, <see langword="true"/>.</returns>
    public bool Close()
    {
        bool ok = this.Save();
        foreach (var (vfs, host) in this._options.Exports)
        {
            try { Export(this.Shell, vfs, host, this._log); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ShellException) { this._log.WriteLine($"topwater: export {vfs} -> {host}: {e.Message}"); ok = false; }
        }
        return ok;
    }

    /// <summary>
    /// Saves the shell through a temporary file, so a crash in the middle of a write never leaves a half-written state file.
    /// </summary>
    /// <param name="shell">The shell to save.</param>
    /// <param name="path">The state file path.</param>
    public static void SaveTo(Shell shell, string path)
    {
        var temp = path + ".tmp";
        using (var file = File.Create(temp))
        {
            shell.Save(file);
        }

        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// Copies a host file or directory into the virtual file system, owned by the agent.
    /// </summary>
    /// <remarks>
    /// The host side is read through <see cref="LocalFolderSource"/>, so only regular files and directories are copied:
    /// symbolic links, FIFOs and devices are skipped, never followed or opened. The copy is refused when it holds more than
    /// <see cref="ShellOptions.MaxExtractEntries"/> entries, is deeper than <see cref="MaxDepth"/>, would not fit on the
    /// simulated disk, or would write through a symbolic link that is already in the machine.
    /// </remarks>
    /// <param name="shell">The shell whose file system receives the copy.</param>
    /// <param name="host">The host file or directory.</param>
    /// <param name="vfs">The destination path in the virtual file system.</param>
    /// <param name="label">The label to give what is copied, or <see langword="null"/> to leave the default.</param>
    /// <param name="what">The word error messages start with.</param>
    /// <param name="warn">
    /// Receives a line for each file or folder inside that is skipped because it can't be read or its name can't be used
    /// (a <c>\</c> anywhere; on Windows also reserved names), or <see langword="null"/> to skip them silently.
    /// </param>
    /// <exception cref="CliException">The copy is refused, or the file or folder named can't be read.</exception>
    public static void Import(Shell shell, string host, string vfs, DataLabel? label = null, string what = "--import", Action<string>? warn = null)
    {
        var fs = shell.Fs;
        vfs = shell.ResolvePath(vfs);
        var full = Path.GetFullPath(host);
        LocalFolderSource source;
        string top;
        if (Directory.Exists(full) && new DirectoryInfo(full).LinkTarget == null)
        {
            (source, top) = (new LocalFolderSource(full), "/");
        }
        else if (File.Exists(full) && new FileInfo(full).LinkTarget == null)
        {
            (source, top) = (new LocalFolderSource(Path.GetDirectoryName(full)!), "/" + Path.GetFileName(full));
        }
        else
        {
            throw new CliException($"{what}: {host}: no such file or directory");
        }

        // The source reads the local disk and finishes synchronously; the async shape is the interface's.
        T Sync<T>(Func<CancellationToken, Task<T>> call)
        {
            try
            {
                return call(CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (MountSourceException e)
            {
                throw new CliException($"{what}: {host}: {e.Message}");
            }
        }

        var files = new List<(string Source, string Vfs, long Size)>();
        var dirs = new List<string>();
        int entries = 0, cap = shell.Options.MaxExtractEntries;
        if (Sync(ct => source.StatAsync(top, ct)) is not { } first)
        {
            throw new CliException($"{what}: {host}: not a regular file or directory");
        }

        if (!first.IsDir)
        {
            files.Add((top, vfs, first.Size ?? 0));
        }
        else
        {
            void Walk(string dir, string target, int depth)
            {
                if (depth > MaxDepth)
                {
                    throw new CliException($"{what}: {host}: more than {MaxDepth} directories deep");
                }

                IReadOnlyList<MountEntry> list;
                try
                {
                    list = source.ListAsync(dir, cap - entries + 1, CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (MountSourceException e)
                {
                    if (dir == top)
                    {
                        throw new CliException($"{what}: {host}: {e.Message}");
                    }

                    warn?.Invoke($"{what}: skipped {dir[1..]}: {e.Message}");
                    return;
                }

                dirs.Add(target);
                foreach (var e in list)
                {
                    if (++entries > cap)
                    {
                        throw new CliException($"{what}: {host}: more than {cap} files and directories");
                    }

                    var child = target == "/" ? "/" + e.Name : target + "/" + e.Name;
                    var path = dir == "/" ? "/" + e.Name : dir + "/" + e.Name;
                    if (e.IsDir)
                    {
                        Walk(path, child, depth + 1);
                    }
                    else
                    {
                        files.Add((path, child, e.Size ?? 0));
                    }
                }
            }
            Walk(top, vfs, 0);
        }

        long total = files.Sum(f => f.Size);
        if (fs.UsedBytes + total > fs.Capacity)
        {
            throw new CliException($"{what}: {host} holds {total} bytes, more than the {fs.Capacity - fs.UsedBytes} free on the simulated disk (raise --disk)");
        }

        // A link already in the machine (the agent may have made it) must not send the copy somewhere else.
        void NoLink(string path)
        {
            if (fs.IsSymlink(path))
            {
                throw new CliException($"{what}: {path} is a symbolic link in the machine; a copy never writes through one");
            }
        }

        var hostRoot = first.IsDir ? full : Path.GetDirectoryName(full)!;
        try
        {
            foreach (var d in dirs)
            {
                NoLink(d);
                if (!fs.IsDirectory(d))
                {
                    fs.CreateDirectory(d, parents: true);
                }
            }

            foreach (var (s, v, _) in files)
            {
                NoLink(v);
                var parent = VirtualFileSystem.GetParent(v);
                if (!fs.IsDirectory(parent))
                {
                    fs.CreateDirectory(parent, parents: true);
                }

                byte[] data;
                try
                {
                    data = source.ReadAsync(s, Math.Max(0, fs.Capacity - fs.UsedBytes), CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (MountSourceException e)
                {
                    if (s == top)
                    {
                        throw new CliException($"{what}: {host}: {e.Message}");
                    }

                    warn?.Invoke($"{what}: skipped {s[1..]}: {e.Message}");
                    continue;
                }

                WriteFile(fs, v, data);
                if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(Path.Combine(hostRoot, s[1..])) & UnixFileMode.UserExecute) != 0)
                {
                    fs.Chmod(v, fs.Stat(v).Mode | 0b001_001_001);
                }
            }
            // The agent can edit what it was given.
            fs.SetOwner(vfs, shell.Options.User, recursive: true);
            if (label is { } l)
            {
                fs.SetLabel(vfs, l, recursive: true);
            }
        }
        catch (ShellException e)
        {
            throw new CliException($"{what}: {e.Message}");
        }
    }

    /// <summary>
    /// The deepest directory a copy goes into, counted from the folder copied.
    /// </summary>
    internal const int MaxDepth = 64;

    private static readonly UTF8Encoding s_strictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>
    /// Writes the data as text when it is valid UTF-8 and as exact bytes otherwise, as the host-program mirror does.
    /// </summary>
    private static void WriteFile(VirtualFileSystem fs, string path, byte[] data)
    {
        try { fs.WriteAllText(path, s_strictUtf8.GetString(data)); }
        catch (DecoderFallbackException) { fs.WriteAllBytes(path, data); }
    }

    // Windows and macOS file systems ignore case by default, so C:\Out and c:\out are the same folder there.
    internal static readonly StringComparison HostPathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Copies a virtual file or directory out to the host.
    /// </summary>
    /// <remarks>
    /// Existing host files at the same paths are overwritten, nothing else is deleted, and nothing is written through a host
    /// symbolic link or outside <paramref name="host"/>.
    /// </remarks>
    /// <param name="shell">The shell whose file system is copied from.</param>
    /// <param name="vfs">The virtual file or directory to copy.</param>
    /// <param name="host">The host destination path.</param>
    /// <param name="log">The writer that receives a line for each skipped path.</param>
    /// <exception cref="CliException"><paramref name="vfs"/> does not exist in the machine.</exception>
    public static void Export(Shell shell, string vfs, string host, TextWriter log)
    {
        var fs = shell.Fs;
        vfs = shell.ResolvePath(vfs);
        if (!fs.Exists(vfs))
        {
            throw new CliException($"--export: {vfs}: no such file or directory in the machine");
        }

        var root = Path.GetFullPath(host);
        bool IsLink(string p) => (File.Exists(p) || Directory.Exists(p)) && new FileInfo(p).LinkTarget != null;
        var top = fs.RealPath(vfs, out _) ?? vfs;
        void Copy(string v, string h)
        {
            if (h != root && (!Path.GetFullPath(h).StartsWith(root + Path.DirectorySeparatorChar, HostPathComparison) || IsLink(h))) { log.WriteLine($"topwater: export: skipped {v} (would write outside {root} or through a link)"); return; }
            // A virtual link is never followed into a directory, since it could loop, fan out or reach the whole machine.
            // It goes out as a copy of its file only when that file is inside what is exported, and no host link is made.
            if (v != vfs && fs.IsSymlink(v) && !(fs.IsFile(v) && fs.RealPath(v, out _) is { } real && real.StartsWith(top + "/", StringComparison.Ordinal)))
            {
                log.WriteLine($"topwater: export: skipped {v} (a symbolic link to {fs.ReadLink(v)}, not a file inside {vfs})");
                return;
            }
            if (fs.IsDirectory(v))
            {
                Directory.CreateDirectory(h);
                foreach (var name in fs.List(v))
                {
                    Copy(v == "/" ? "/" + name : v + "/" + name, Path.Combine(h, name));
                }
            }
            else
            {
                File.WriteAllBytes(h, fs.ReadAllBytes(v));
            }
        }
        Copy(vfs, root);
    }
}

/// <summary>
/// Represents a user error, which is printed without a stack trace and ends with exit code 2.
/// </summary>
internal sealed class CliException(string message) : Exception(message);
