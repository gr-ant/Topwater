// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;

namespace Topwater.Agents;

/// <summary>
/// An <see cref="AgentFileStore"/> over one directory of a Topwater <see cref="Shell"/>'s file system, so the framework's
/// file tools (<see cref="FileAccessProvider"/>, <see cref="FileMemoryProvider"/>) and the shell see the same files and
/// nothing reaches the host's disk.
/// </summary>
/// <remarks>
/// <para>
/// Every operation runs as the shell's user (<see cref="ShellOptions.User"/>), so file permissions and the
/// <see cref="ShellOptions.MaxFileSystemBytes"/> limit apply as they do to the agent's commands. A path must stay inside the
/// root after its symbolic links are followed, and must not lead into a mounted folder (<see cref="Shell.Mounts"/>), whose
/// changes only the shell's commands track.
/// </para>
/// <para>
/// A path that breaks these rules throws <see cref="ArgumentException"/>, as the framework's own stores do; a refusal by the
/// file system (no permission, no space) throws <see cref="IOException"/> with the shell's message.
/// </para>
/// </remarks>
[Experimental("TW003")]
public sealed class TopwaterFileStore : AgentFileStore
{
    private readonly Shell _shell;
    private readonly string _root;

    /// <summary>
    /// Initializes a new instance of the <see cref="TopwaterFileStore"/> class.
    /// </summary>
    /// <param name="shell">The shell whose file system holds the files.</param>
    /// <param name="root">
    /// The absolute directory in the shell that relative paths start from; by default the user's home directory. It is
    /// created when first written to.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="shell"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="root"/> is not an absolute path.</exception>
    public TopwaterFileStore(Shell shell, string? root = null)
    {
        ArgumentNullException.ThrowIfNull(shell);

        root ??= "/home/" + shell.Options.User;
        if (!root.StartsWith('/'))
        {
            throw new ArgumentException("The root must be an absolute path in the shell.", nameof(root));
        }

        this._shell = shell;
        this._root = "/" + string.Join('/', root.Split('/', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Gets the directory in the shell that relative paths start from.
    /// </summary>
    public string Root => this._root;

    /// <inheritdoc />
    public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        return this.RunAsync("Write", path, isDirectory: false, (fs, full) =>
        {
            fs.CreateDirectory(VirtualFileSystem.GetParent(full), parents: true);
            fs.WriteAllText(full, content);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
        this.RunAsync("Read", path, isDirectory: false, (fs, full) => fs.IsFile(full) ? fs.ReadAllText(full) : null, cancellationToken);

    /// <inheritdoc />
    public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default) =>
        this.RunAsync("Delete", path, isDirectory: false, (fs, full) =>
        {
            if (!fs.IsFile(full))
            {
                return false;
            }

            fs.Delete(full);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) =>
        this.RunAsync("ListChildren", directory, isDirectory: true, (fs, full) =>
        {
            if (!fs.IsDirectory(full))
            {
                return (IReadOnlyList<FileStoreEntry>)[];
            }

            List<FileStoreEntry> directories = [];
            List<FileStoreEntry> files = [];
            foreach (string name in fs.List(full))
            {
                string child = full == "/" ? "/" + name : full + "/" + name;
                if (fs.IsDirectory(child))
                {
                    directories.Add(new FileStoreEntry(name, FileStoreEntry.Directory));
                }
                else if (fs.IsFile(child))
                {
                    files.Add(new FileStoreEntry(name, FileStoreEntry.File));
                }
            }

            return [.. directories, .. files];
        }, cancellationToken);

    /// <inheritdoc />
    public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) =>
        this.RunAsync("FileExists", path, isDirectory: false, (fs, full) => fs.IsFile(full), cancellationToken);

    /// <inheritdoc />
    public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        this.RunAsync("CreateDirectory", path, isDirectory: true, (fs, full) =>
        {
            fs.CreateDirectory(full, parents: true);
            return true;
        }, cancellationToken);

    private async Task<T> RunAsync<T>(string operationName, string path, bool isDirectory, Func<VirtualFileSystem, string, T> operation, CancellationToken cancellationToken)
    {
        string relative = Normalize(path, isDirectory);
        string action = relative.Length == 0 ? operationName : operationName + " " + relative;

        return await this._shell.RunAuditedAsync("file_store", action, () => Task.FromResult(this.RunInGate(path, relative, operation)), cancellationToken).ConfigureAwait(false);
    }

    private T RunInGate<T>(string path, string relative, Func<VirtualFileSystem, string, T> operation)
    {
        VirtualFileSystem fs = this._shell.Fs;
        string? previousUser = fs.RunAs;
        fs.RunAs = this._shell.Options.User;
        try
        {
            string full = relative.Length == 0 ? this._root : this._root == "/" ? "/" + relative : this._root + "/" + relative;
            this.CheckInside(fs, path, full);
            return operation(fs, full);
        }
        catch (ShellException e)
        {
            throw new IOException(e.Message, e);
        }
        finally
        {
            fs.RunAs = previousUser;
        }
    }

    private void CheckInside(VirtualFileSystem fs, string path, string full)
    {
        // Resolved again on every call: the agent can replace a directory with a symbolic link between calls.
        string root = fs.RealPath(this._root, out _) ?? this._root;
        string real = fs.RealPath(full, out _, existing: false) ?? full;
        if (!IsUnder(real, root))
        {
            throw new ArgumentException($"Invalid path: '{path}' leads outside the store.", nameof(path));
        }

        if (this._shell.Mounts.Any(m => IsUnder(real, m.Path)))
        {
            throw new ArgumentException($"Invalid path: '{path}' is in a mounted folder; use the shell for it.", nameof(path));
        }
    }

    private static bool IsUnder(string path, string directory) =>
        directory == "/" || path == directory || path.StartsWith(directory + "/", StringComparison.Ordinal);

    private static string Normalize(string path, bool isDirectory)
    {
        ArgumentNullException.ThrowIfNull(path);

        string[] segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (path.StartsWith('/') || path.StartsWith('\\') || (segments.Length > 0 && segments[0].Length >= 2 && segments[0][1] == ':'))
        {
            throw new ArgumentException($"Invalid path: '{path}'. Paths are relative to the store's root.", nameof(path));
        }

        if (segments.Any(s => s is "." or ".."))
        {
            throw new ArgumentException($"Invalid path: '{path}'. Paths must not contain '.' or '..' segments.", nameof(path));
        }

        if (!isDirectory && segments.Length == 0)
        {
            throw new ArgumentException("A file path must not be empty.", nameof(path));
        }

        return string.Join('/', segments);
    }
}
