// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Topwater.Cli;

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
            Import(shell, host, vfs);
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
    /// Copies a host file or directory into the virtual file system. Symbolic links are skipped, never followed.
    /// </summary>
    /// <param name="shell">The shell whose file system receives the copy.</param>
    /// <param name="host">The host file or directory.</param>
    /// <param name="vfs">The destination path in the virtual file system.</param>
    /// <exception cref="CliException">The host path does not exist, does not fit on the simulated disk, or cannot be written.</exception>
    public static void Import(Shell shell, string host, string vfs)
    {
        var fs = shell.Fs;
        vfs = shell.ResolvePath(vfs);
        var files = new List<(string Host, string Vfs)>();
        var dirs = new List<string>();
        if (File.Exists(host) && new FileInfo(host).LinkTarget == null)
        {
            files.Add((host, vfs));
        }
        else if (Directory.Exists(host) && new DirectoryInfo(host).LinkTarget == null)
        {
            void Walk(string dir, string target)
            {
                dirs.Add(target);
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (entry.LinkTarget != null)
                    {
                        continue;
                    }

                    var child = target == "/" ? "/" + entry.Name : target + "/" + entry.Name;
                    if (entry is DirectoryInfo)
                    {
                        Walk(entry.FullName, child);
                    }
                    else if (entry is FileInfo)
                    {
                        files.Add((entry.FullName, child));
                    }
                }
            }
            Walk(host, vfs);
        }
        else
        {
            throw new CliException($"--import: {host}: no such file or directory");
        }

        long total = files.Sum(f => new FileInfo(f.Host).Length);
        if (fs.UsedBytes + total > fs.Capacity)
        {
            throw new CliException($"--import: {host} holds {total} bytes, more than the {fs.Capacity - fs.UsedBytes} free on the simulated disk (raise --disk)");
        }

        try
        {
            foreach (var d in dirs)
            {
                if (!fs.IsDirectory(d))
                {
                    fs.CreateDirectory(d, parents: true);
                }
            }

            foreach (var (h, v) in files)
            {
                var parent = VirtualFileSystem.GetParent(v);
                if (!fs.IsDirectory(parent))
                {
                    fs.CreateDirectory(parent, parents: true);
                }

                WriteFile(fs, v, File.ReadAllBytes(h));
                if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(h) & UnixFileMode.UserExecute) != 0)
                {
                    fs.Chmod(v, fs.Stat(v).Mode | 0b001_001_001);
                }
            }
            // The agent can edit what it was given.
            fs.SetOwner(vfs, shell.Options.User, recursive: true);
        }
        catch (ShellException e) { throw new CliException($"--import: {e.Message}"); }
    }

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
    private static readonly StringComparison s_hostPathComparison =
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
            if (h != root && (!Path.GetFullPath(h).StartsWith(root + Path.DirectorySeparatorChar, s_hostPathComparison) || IsLink(h))) { log.WriteLine($"topwater: export: skipped {v} (would write outside {root} or through a link)"); return; }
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
