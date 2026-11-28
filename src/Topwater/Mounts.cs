// Copyright (c) Grant Miller. Licensed under the MIT License.

// Mounted sources: outside stores of files shown as directories in the machine (docs/mounts.md). See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Dir = Topwater.VirtualFileSystem.Dir;
using FileNode = Topwater.VirtualFileSystem.FileNode;
using Node = Topwater.VirtualFileSystem.Node;

namespace Topwater;

/// <summary>What the agent's changes to a mount do: nothing (read-only), a change set the host applies (staged), or writes
/// applied after every command (live). Saved as "read-only", "staged" and "live".</summary>
public enum MountMode
{
    /// <summary>The agent can read the mount but not change it.</summary>
    ReadOnly,
    /// <summary>The agent's changes wait as pending changes until the host applies them.</summary>
    Staged,
    /// <summary>The agent's changes are written to the source after every command.</summary>
    Live
}

// ---------- sources ----------

/// <summary>One entry a source lists: <paramref name="Name"/> (one path segment), whether it is a directory, its size in bytes
/// (null: not known until read), when it was modified (UTC; null: unknown) and <paramref name="Version"/>, an opaque string that
/// changes when the entry does (an ETag, a revision, a modification time).</summary>
public sealed record MountEntry(string Name, bool IsDir, long? Size = 0, DateTime? Modified = null, string Version = "");

/// <summary>A source throws it when the expected version no longer matches what it holds.</summary>
public class MountConflictException(string message) : Exception(message);

/// <summary>A source throws it with a message the agent may see ("page.md: the page is locked"). Anything else a source throws
/// is shown to the agent as "the source failed"; its text goes to the host only.</summary>
public class MountSourceException(string message) : Exception(message);

/// <summary>Which changes a source can make; None for a read-only source. Staged and live mounts need Write.</summary>
[Flags]
public enum MountCapabilities
{
    /// <summary>The source is read-only.</summary>
    None = 0,
    /// <summary>It can create and replace files.</summary>
    Write = 1,
    /// <summary>It can delete entries.</summary>
    Delete = 2,
    /// <summary>It can rename and move entries.</summary>
    Rename = 4,
    /// <summary>It can create directories.</summary>
    Mkdir = 8
}

/// <summary>
/// An outside store of files (docs/mounts.md). Paths are canonical and absolute within the source: "/" is its root.
/// <see cref="Type"/> and <see cref="Id"/> are saved in snapshots, so they must not hold secrets. Every method gets a token
/// that is cancelled at the call's time limit. A read-only source implements only the listing and reading members; the
/// others default to refusing.
/// </summary>
public interface IMountSource
{
    /// <summary>The kind of source, e.g. "local-folder" or "graph". Saved in snapshots.</summary>
    string Type { get; }
    /// <summary>Which store of that kind, e.g. a folder or site name. Saved in snapshots, so never a secret.</summary>
    string Id { get; }
    /// <summary>The changes the source can make.</summary>
    MountCapabilities Capabilities { get; }
    /// <summary>A directory's entries; more than <paramref name="maxEntries"/> are not used, so a source that pages may stop there.</summary>
    Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken);
    /// <summary>One entry, or null when missing.</summary>
    Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken);
    /// <summary>A file's bytes; may refuse past <paramref name="maxBytes"/>.</summary>
    Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken);
    /// <summary>Creates the file (<paramref name="expectedVersion"/> null: it must not exist) or replaces it; returns its new version.</summary>
    Task<string> WriteAsync(string path, byte[] data, string? expectedVersion, CancellationToken cancellationToken) => throw new NotSupportedException("the source cannot write");
    /// <summary>Deletes the entry, provided its version is still <paramref name="expectedVersion"/>.</summary>
    Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => throw new NotSupportedException("the source cannot delete");
    /// <summary>Returns the entry's new version (null: unchanged).</summary>
    Task<string?> RenameAsync(string path, string to, string? expectedVersion, CancellationToken cancellationToken) => throw new NotSupportedException("the source cannot rename");
    /// <summary>Returns the new directory's version (null: none).</summary>
    Task<string?> MkdirAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException("the source cannot mkdir");
    /// <summary>What the host should know about a pending change before applying it ("this move is a copy and a delete"), or
    /// null. It comes with <see cref="Shell.PendingChanges"/> (<see cref="MountChange.Note"/>), never to the agent.</summary>
    string? Note(MountChange change) => null;
    /// <summary>True for a source whose tree changes on its own and after any write (a live web page): the mount lists it again
    /// at the start of every call and after every write it applies, dropping what it fetched. Default false.</summary>
    bool Volatile => false;
}

/// <summary>
/// A directory on the host (an Obsidian vault, a folder of notes). Read-only unless <c>writable</c>. Only regular files and
/// directories are listed: symbolic links, FIFOs and devices are left out, never followed or opened (a file is opened without
/// following a link and without blocking). Names with <c>\</c> (and on Windows <c>:</c>, reserved device names and a trailing
/// dot or space) are refused. Each name is checked for a link just before use, which leaves a small window if someone else
/// changes the folder meanwhile (docs/mounts.md). Errors name paths within the folder, never the host's path. The version is
/// the modification time and size.
/// </summary>
public sealed class LocalFolderSource : IMountSource
{
    private readonly string _root;
    private static readonly HashSet<string> s_windowsReserved = ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })];

    /// <summary>Serves the host folder <paramref name="root"/>: read-only unless <paramref name="writable"/>. <paramref name="id"/> defaults to the folder's name.</summary>
    public LocalFolderSource(string root, bool writable = false, string? id = null)
    {
        var full = Path.GetFullPath(root);
        this._root = (new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full).TrimEnd(Path.DirectorySeparatorChar);
        if (this._root.Length == 0)
        {
            this._root = Path.DirectorySeparatorChar.ToString();
        }

        if (!Directory.Exists(this._root))
        {
            throw new ArgumentException($"{root}: not a directory");
        }

        this.Id = id ?? Path.GetFileName(this._root);
        this.Capabilities = writable ? MountCapabilities.Write | MountCapabilities.Delete | MountCapabilities.Rename | MountCapabilities.Mkdir : MountCapabilities.None;
    }

    /// <inheritdoc/>
    public string Type => "local-folder";
    /// <inheritdoc/>
    public string Id { get; }
    /// <inheritdoc/>
    public MountCapabilities Capabilities { get; }

    private static string[] Names(string path)
    {
        if (VirtualFileSystem.Normalize("/", path) != path || path.Contains('\0'))
        {
            throw new MountSourceException($"{path}: not a canonical path");
        }

        var names = path == "/" ? [] : path.Split('/')[1..];
        foreach (var n in names)
        {
            if (n.Contains('\\') || (OperatingSystem.IsWindows() && (n.Contains(':') || n != n.TrimEnd(' ', '.') || s_windowsReserved.Contains(n.Split('.')[0].ToUpperInvariant()))))
            {
                throw new MountSourceException($"{path}: not a name a file can have here");
            }
        }

        return names;
    }

    /// <summary>The host path of <paramref name="names"/>: no symbolic link on the way (the last name too when <paramref name="last"/>),
    /// and never outside the root.</summary>
    private string Host(string path, string[] names, bool last)
    {
        var cur = this._root;
        for (int i = 0; i < names.Length; i++)
        {
            cur = Path.Join(cur, names[i]);
            if ((last || i < names.Length - 1) && new FileInfo(cur).LinkTarget != null)
            {
                throw new MountSourceException($"{path}: {Errno.ENOENT}");
            }
        }
        var full = Path.GetFullPath(cur);
        if (full != this._root && !full.StartsWith(this._root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new MountSourceException($"{path}: {Errno.ENOENT}");
        }

        return full;
    }

    private static class Errno
    {
        public const string ENOENT = "No such file or directory";
    }

    /// <summary>What the agent may see of a host error: the path within the folder and the system's reason, never the host path.</summary>
    private static MountSourceException Fail(string path, Exception e) => e switch
    {
        MountSourceException m => m,
        UnauthorizedAccessException => new($"{path}: Permission denied"),
        FileNotFoundException or DirectoryNotFoundException => new($"{path}: {Errno.ENOENT}"),
        IOException { HResult: > 0 and < 4096 } io when !OperatingSystem.IsWindows() => new($"{path}: {Marshal.GetPInvokeErrorMessage(io.HResult)}"),
        _ => new($"{path}: failed"),
    };

    private T Guard<T>(string path, Func<T> run)
    {
        try { return run(); }
        catch (MountConflictException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or MountSourceException or ArgumentException or NotSupportedException) { throw Fail(path, e); }
    }

    private static MountEntry Entry(string name, FileSystemInfo f)
    {
        bool dir = f is DirectoryInfo;
        long size = dir ? 0 : ((FileInfo)f).Length;
        var t = f.LastWriteTimeUtc;
        return new(name, dir, size, t, $"{t.Ticks}:{size}");
    }

    /// <summary>A regular file or directory at a host path (not a link, FIFO or device), or null.</summary>
    private static FileSystemInfo? Plain(string full)
    {
        var fi = new FileInfo(full);
        if (fi.LinkTarget != null)
        {
            return null;
        }

        var type = Posix.Type(full);
        if (type == 0 || type is int t && t != Posix.Regular && t != Posix.Directory)
        {
            return null;
        }

        return Directory.Exists(full) ? new DirectoryInfo(full) : fi.Exists ? fi : null;
    }

    private FileSystemInfo? Check(string path, string full, string? expected)
    {
        var st = Plain(full);
        var now = st is null ? null : Entry("", st).Version;
        if (now != expected && !(st is DirectoryInfo && expected != null))
        {
            throw new MountConflictException($"{path}: version {now ?? "None"}, expected {expected ?? "None"}");
        }

        return st;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken) => Task.FromResult(this.Guard(path, () =>
    {
        var output = new List<MountEntry>();
        foreach (var f in new DirectoryInfo(this.Host(path, Names(path), true)).EnumerateFileSystemInfos().Take(maxEntries * 2 + 64)) // links and devices are skipped, not counted
        {
            if (Plain(f.FullName) is not { } plain)
            {
                continue;
            }

            output.Add(Entry(f.Name, plain));
            if (output.Count >= maxEntries)
            {
                break;
            }
        }
        return (IReadOnlyList<MountEntry>)output;
    }));

    /// <inheritdoc/>
    public Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken) => Task.FromResult(path == "/" ? new MountEntry("", true) : this.Guard(path, () =>
        Plain(this.Host(path, Names(path), false)) is { } f ? new MountEntry(path[(path.LastIndexOf('/') + 1)..], f is DirectoryInfo, Entry("", f).Size, f.LastWriteTimeUtc, Entry("", f).Version) : null));

    /// <inheritdoc/>
    public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken) => Task.FromResult(this.Guard(path, () =>
    {
        var full = this.Host(path, Names(path), false);
        // never blocks on a FIFO, never follows a link; then only a regular file is read
        using var stream = Posix.OpenRead(full, path) is { } handle ? new FileStream(handle, FileAccess.Read, 1)
            : Plain(full) is FileInfo ? new FileStream(full, FileMode.Open, FileAccess.Read) : throw new MountSourceException($"{path}: not a regular file");
        if (!stream.CanSeek)
        {
            throw new MountSourceException($"{path}: not a regular file");
        }

        if (stream.Length > maxBytes)
        {
            throw new MountSourceException(CommandSpec.Message("mount", "tooLarge"));
        }

        var buffer = new byte[Math.Min(stream.Length, maxBytes) + 1];
        int n = 0, got;
        while (n < buffer.Length && (got = stream.Read(buffer, n, buffer.Length - n)) > 0)
        {
            n += got;
        }

        return buffer[..n];
    }));

    /// <inheritdoc/>
    public Task<string> WriteAsync(string path, byte[] data, string? expectedVersion, CancellationToken cancellationToken) => Task.FromResult(this.Guard(path, () =>
    {
        var names = Names(path);
        if (names.Length == 0)
        {
            throw new MountSourceException("/: the root itself");
        }

        var full = this.Host(path, names, true);
        this.Check(path, full, expectedVersion);
        var tmp = Path.Join(Path.GetDirectoryName(full), $".tw-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}.tmp");
        try
        {
            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            {
                f.Write(data); // exclusive: never through a link
            }

            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        return Entry("", new FileInfo(full)).Version;
    }));

    /// <inheritdoc/>
    public Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken) => Task.FromResult(this.Guard(path, () =>
    {
        var full = this.Host(path, Names(path), true);
        var st = this.Check(path, full, expectedVersion);
        if (st is DirectoryInfo)
        {
            Directory.Delete(full);
        }
        else if (st is null)
        {
            throw new MountSourceException($"{path}: {Errno.ENOENT}");
        }
        else
        {
            File.Delete(full);
        }

        return true;
    }));

    /// <inheritdoc/>
    public Task<string?> RenameAsync(string path, string to, string? expectedVersion, CancellationToken cancellationToken) => Task.FromResult(this.Guard(path, () =>
    {
        var from = this.Host(path, Names(path), true);
        var target = this.Host(to, Names(to), true);
        if (Plain(target) != null || new FileInfo(target).LinkTarget != null)
        {
            throw new MountConflictException($"{to}: already exists");
        }

        var st = this.Check(path, from, expectedVersion);
        if (st is DirectoryInfo)
        {
            Directory.Move(from, target);
        }
        else
        {
            File.Move(from, target);
        }

        return (string?)null;
    }));

    /// <inheritdoc/>
    public Task<string?> MkdirAsync(string path, CancellationToken cancellationToken) => Task.FromResult(this.Guard(path, () =>
    {
        var full = this.Host(path, Names(path), true);
        if (Directory.Exists(full) || File.Exists(full))
        {
            throw new MountSourceException($"{path}: File exists");
        }

        if (!Directory.Exists(Path.GetDirectoryName(full)))
        {
            throw new MountSourceException($"{path}: {Errno.ENOENT}");
        }

        Directory.CreateDirectory(full);
        return (string?)null;
    }));

    /// <summary>The few POSIX calls .NET doesn't offer: the type of a file (lstat) and opening one without following a link or
    /// blocking. Linux (x64, arm64) and macOS (arm64); elsewhere null, and the managed checks above stand alone.</summary>
    private static class Posix
    {
        public const int Regular = 0x8000, Directory = 0x4000;
        private static readonly bool s_linux = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;
        private static readonly bool s_mac = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        private static readonly bool s_arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

        [DllImport("libc", EntryPoint = "lstat", SetLastError = true)] private static extern int LStat(string path, byte[] buf);
        [DllImport("libc", EntryPoint = "__lxstat", SetLastError = true)] private static extern int LXStat(int version, string path, byte[] buf);
        [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int Open(string path, int flags);

        private static int ModeOf(byte[] buf) => s_mac ? BitConverter.ToUInt16(buf, 4) : BitConverter.ToInt32(buf, s_arm ? 16 : 24);

        /// <summary>The S_IFMT bits of a path, not following a last link; 0 when missing; null when this platform can't tell.</summary>
        public static int? Type(string path)
        {
            if (!s_linux && !s_mac)
            {
                return null;
            }

            var buf = new byte[512];
            int r;
            try { r = LStat(path, buf); }
            catch (EntryPointNotFoundException) { r = LXStat(s_arm ? 0 : 1, path, buf); } // glibc before 2.33
            return r != 0 ? 0 : ModeOf(buf) & 0xF000;
        }

        /// <summary>A file opened read-only without following a link or blocking (O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC), or null
        /// where this platform isn't covered.</summary>
        public static SafeFileHandle? OpenRead(string full, string path)
        {
            if (!s_linux && !s_mac)
            {
                return null;
            }

            int flags = s_mac ? 0x100 | 0x4 | 0x1000000 : (s_arm ? 0x8000 : 0x20000) | 0x800 | 0x80000;
            int fd = Open(full, flags);
            if (fd < 0)
            {
                throw new MountSourceException($"{path}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
            }

            var handle = new SafeFileHandle(fd, ownsHandle: true);
            // shortcut: the type is read by path (lstat) after the open, not from the descriptor (fstat, whose struct layout varies);
            // the open itself followed no link, and the caller also refuses a stream that can't seek
            if (Type(full) is int t && t != Regular)
            {
                handle.Dispose();
                throw new MountSourceException($"{path}: not a regular file");
            }
            return handle;
        }
    }
}

/// <summary>
/// Files kept in memory: for tests, and as a test double. <c>files</c> maps paths ("notes/a.md"; a trailing "/" for an
/// empty directory) to a string or bytes. <see cref="Set"/> and <see cref="Remove"/> change it from outside; each change takes
/// the next version ("1", "2", ...). <see cref="Hook"/>, called before every operation, can wait or throw to simulate latency,
/// failures and conflicts. <see cref="Calls"/> lists every (op, path) asked.
/// </summary>
public sealed class MemorySource : IMountSource
{
    private readonly Dictionary<string, (byte[]? Data, string Version)> _items = new(StringComparer.Ordinal) { ["/"] = (null, "0") }; // Data null: a directory
    private int _next;

    /// <summary>Starts with <paramref name="files"/> (see the class summary); every entry reports <paramref name="modified"/> as its modification time (default 2026-01-01 UTC).</summary>
    public MemorySource(IReadOnlyDictionary<string, object?>? files = null, string id = "memory", DateTime? modified = null)
    {
        this.Id = id;
        this.Modified = modified ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var (p, v) in (files ?? new Dictionary<string, object?>()).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (p.EndsWith('/'))
            {
                this.Mkdirs(VirtualFileSystem.Normalize("/", p));
            }
            else
            {
                this.Set(p, v ?? throw new ArgumentException($"{p}: no content"));
            }
        }
    }

    /// <inheritdoc/>
    public string Type => "memory";
    /// <inheritdoc/>
    public string Id { get; }
    /// <summary>The modification time every entry reports.</summary>
    public DateTime Modified { get; }
    /// <inheritdoc/>
    public MountCapabilities Capabilities { get; set; } = MountCapabilities.Write | MountCapabilities.Delete | MountCapabilities.Rename | MountCapabilities.Mkdir;
    /// <summary>Called with (op, path) before every operation; it can wait or throw to simulate latency, failures and conflicts.</summary>
    public Func<string, string, Task>? Hook { get; set; }
    /// <summary>Every (op, path) asked of the source, in order.</summary>
    public List<(string Op, string Path)> Calls { get; } = [];

    private string NextVersion() => Interlocked.Increment(ref this._next).ToString(CultureInfo.InvariantCulture);

    private void Mkdirs(string path)
    {
        if (this._items.ContainsKey(path))
        {
            return;
        }

        this.Mkdirs(VirtualFileSystem.GetParent(path));
        this._items[path] = (null, this.NextVersion());
    }

    /// <param name="content">A string (stored as UTF-8) or bytes.</param>
    public void Set(string path, object content)
    {
        path = VirtualFileSystem.Normalize("/", path);
        this.Mkdirs(VirtualFileSystem.GetParent(path));
        this._items[path] = (content switch { string s => Encoding.UTF8.GetBytes(s), byte[] b => (byte[])b.Clone(), _ => throw new ArgumentException("content is a string or bytes") }, this.NextVersion());
    }

    /// <summary>Removes an entry, and everything under it, from outside the mount.</summary>
    public void Remove(string path)
    {
        path = VirtualFileSystem.Normalize("/", path);
        foreach (var p in this._items.Keys.Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal)).ToList())
        {
            this._items.Remove(p);
        }
    }

    /// <summary>Every path below the root and its content (null: a directory), sorted.</summary>
    public SortedDictionary<string, byte[]?> Tree() =>
        new(this._items.Where(kv => kv.Key != "/").ToDictionary(kv => kv.Key, kv => kv.Value.Data, StringComparer.Ordinal), StringComparer.Ordinal);

    private async Task EnterAsync(string op, string path)
    {
        lock (this.Calls)
        {
            this.Calls.Add((op, path));
        }

        if (this.Hook != null)
        {
            await this.Hook(op, path).ConfigureAwait(false);
        }
    }

    private MountEntry? EntryAt(string path) => this._items.TryGetValue(path, out var item)
        ? new(path[(path.LastIndexOf('/') + 1)..], item.Data == null, item.Data?.Length ?? 0, this.Modified, item.Version) : null;

    private bool IsDir(string path) => this._items.TryGetValue(path, out var item) && item.Data == null;

    private static MountSourceException Missing(string path) => new($"{path}: No such file or directory");

    private void Check(string path, string? expected)
    {
        var now = this._items.TryGetValue(path, out var item) ? item.Version : null;
        if (now != expected)
        {
            throw new MountConflictException($"{path}: version {now ?? "None"}, expected {expected ?? "None"}");
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken)
    {
        await this.EnterAsync("list", path).ConfigureAwait(false);
        if (!this.IsDir(path))
        {
            throw Missing(path);
        }

        var prefix = path.TrimEnd('/') + "/";
        return [.. this._items.Keys.Where(p => p != "/" && p.StartsWith(prefix, StringComparison.Ordinal) && !p[prefix.Length..].Contains('/')).Take(maxEntries).Select(p => this.EntryAt(p)!)];
    }

    /// <inheritdoc/>
    public async Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken)
    {
        await this.EnterAsync("stat", path).ConfigureAwait(false);
        return this.EntryAt(path);
    }

    /// <inheritdoc/>
    public async Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken)
    {
        await this.EnterAsync("read", path).ConfigureAwait(false);
        return this._items.TryGetValue(path, out var item) && item.Data != null ? item.Data : throw Missing(path);
    }

    /// <inheritdoc/>
    public async Task<string> WriteAsync(string path, byte[] data, string? expectedVersion, CancellationToken cancellationToken)
    {
        await this.EnterAsync("write", path).ConfigureAwait(false);
        this.Check(path, expectedVersion);
        var parent = VirtualFileSystem.GetParent(path);
        if (!this.IsDir(parent))
        {
            throw Missing(parent);
        }

        var version = this.NextVersion();
        this._items[path] = ((byte[])data.Clone(), version);
        return version;
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken)
    {
        await this.EnterAsync("delete", path).ConfigureAwait(false);
        if (this.IsDir(path))
        {
            if (this._items.Keys.Any(p => p.StartsWith(path + "/", StringComparison.Ordinal)))
            {
                throw new MountSourceException($"{path}: Directory not empty");
            }
        }
        else
        {
            this.Check(path, expectedVersion);
        }

        if (!this._items.Remove(path))
        {
            throw Missing(path);
        }
    }

    /// <inheritdoc/>
    public async Task<string?> RenameAsync(string path, string to, string? expectedVersion, CancellationToken cancellationToken)
    {
        await this.EnterAsync("rename", path).ConfigureAwait(false);
        if (this._items.ContainsKey(to))
        {
            throw new MountConflictException($"{to}: already exists");
        }

        if (!this.IsDir(path))
        {
            this.Check(path, expectedVersion);
        }

        var parent = VirtualFileSystem.GetParent(to);
        if (!this.IsDir(parent))
        {
            throw Missing(parent);
        }

        foreach (var p in this._items.Keys.Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal)).ToList())
        {
            this._items[to + p[path.Length..]] = this._items[p];
            this._items.Remove(p);
        }
        return null;
    }

    /// <inheritdoc/>
    public async Task<string?> MkdirAsync(string path, CancellationToken cancellationToken)
    {
        await this.EnterAsync("mkdir", path).ConfigureAwait(false);
        if (this._items.ContainsKey(path))
        {
            throw new MountConflictException($"{path}: already exists");
        }

        var parent = VirtualFileSystem.GetParent(path);
        if (!this.IsDir(parent))
        {
            throw Missing(parent);
        }

        var version = this.NextVersion();
        this._items[path] = (null, version);
        return version;
    }
}

// ---------- changes ----------

/// <summary>What a <see cref="MountChange"/> does.</summary>
public enum MountChangeKind
{
    /// <summary>Creates or replaces a file.</summary>
    Write,
    /// <summary>Deletes an entry.</summary>
    Delete,
    /// <summary>Moves an entry to <see cref="MountChange.To"/>.</summary>
    Rename,
    /// <summary>Creates a directory.</summary>
    Mkdir
}

/// <summary>One operation that makes the source match the mount: <see cref="Path"/> (and <see cref="To"/> for a rename) within
/// the source; <see cref="Version"/>: what the entry was when read (null: it must not exist); <see cref="Content"/> for a write.
/// ApplyChangesAsync matches changes by value, content included; <see cref="Note"/> is not compared.</summary>
public sealed record MountChange(MountChangeKind Kind, string Path, string? To = null, string? Version = null, byte[]? Content = null)
{
    /// <summary>The source's note for the host (<see cref="IMountSource.Note"/>), set by <see cref="Shell.PendingChanges"/>.
    /// Never shown to the agent, never saved.</summary>
    public string? Note { get; init; }

    /// <inheritdoc/>
    public bool Equals(MountChange? other) => other is not null && this.Kind == other.Kind && this.Path == other.Path && this.To == other.To && this.Version == other.Version
        && (this.Content == null ? other.Content == null : other.Content != null && this.Content.AsSpan().SequenceEqual(other.Content));

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.Kind, this.Path, this.To, this.Version, this.Content?.Length);

    /// <summary>"write", "delete", "rename" or "mkdir", as files and the mount command name it.</summary>
    internal string KindName => this.Kind.ToString().ToLowerInvariant();
}

/// <summary>What ApplyChangesAsync did: the changes applied, the one it stopped at (null if none) with the error (the source's
/// full text: for the host, not the agent), whether that was a conflict (the source changed since it was read), and in
/// <see cref="NotTried"/> the changes after it.</summary>
public sealed record MountApplyResult(IReadOnlyList<MountChange> Applied, MountChange? Failed = null, string? Error = null, bool Conflict = false)
{
    /// <summary>The changes after the failed one, which were not tried.</summary>
    public IReadOnlyList<MountChange> NotTried { get; init; } = [];
}

/// <summary>A mount as <see cref="Shell.Mounts"/> lists it. Error: why it is unavailable or its listing failed (the source's
/// full text; null when it works); Warnings: what its listings left out; Held: how many changes from a loaded snapshot wait
/// for <see cref="Shell.AcceptSnapshotChangesAsync"/>.</summary>
public sealed record MountInfo(string Path, MountMode Mode, string Type, string Id, string? Error, IReadOnlyList<string> Warnings, int Held = 0);

/// <summary>One question a recording kept and its answer: list (Entries), stat (Entry; null: missing), read (Body), write,
/// rename and mkdir (Version), delete; Error (as the agent may see it) and Conflict when the source refused.</summary>
public sealed record MountExchange(string Mount, string Op, string Path, string? To = null, IReadOnlyList<MountEntry>? Entries = null,
    MountEntry? Entry = null, byte[]? Body = null, string? Version = null, string? Error = null, bool Conflict = false);

/// <summary>A mount as a snapshot keeps it: its definition, the agent's changes, a loaded snapshot's held changes and (in
/// memory only, never saved) its listing, so restoring it in this process needs no source call.</summary>
internal sealed record SavedMount(string Path, MountMode Mode, string Type, string Id, IReadOnlyList<MountChange> Changes,
    IReadOnlyList<MountChange> Held, IReadOnlyList<KeyValuePair<string, (MountEntry Entry, bool Unlisted)>>? Listing);

// ---------- mounts ----------

/// <summary>What the mount read from the source at one path: the entry, the node it became, and its content's hash once fetched.</summary>
internal sealed class MountBase(MountEntry entry, Node? node, byte[]? digest = null)
{
    public MountEntry Entry = entry;
    public Node? Node = node;
    public byte[]? Digest = digest;
    public long? Clock; // the node's change clock right after it was fetched: unchanged since means clean, can be evicted
}

/// <summary>A source call that failed: <see cref="Safe"/> for the agent and recordings, <see cref="Full"/> for the host.</summary>
internal sealed class SourceFailure(string safe, string full) : Exception(safe)
{
    public string Safe { get; } = safe;
    public string Full { get; } = full;
}

internal sealed class MountPoint(MountManager mounts, string path, IMountSource? source, MountMode mode)
{
    public readonly MountManager Mounts = mounts;
    public readonly string Path = path;
    public readonly IMountSource? Source = source;
    public readonly MountMode Mode = mode;
    public string Type = source?.Type ?? "", Id = source?.Id ?? "";
    public Dictionary<string, MountBase> Base = new(StringComparer.Ordinal);
    private Dictionary<string, string?> _expected = new(StringComparer.Ordinal); // versions a replayed change was made on, which win over Base's
    private HashSet<string> _absent = new(StringComparer.Ordinal); // paths a replayed write expects not to exist yet
    public bool Stale; // restored from a file: listed at the start of the next call
    public List<MountChange> Held = []; // changes not in the tree: from a loaded snapshot (quarantined), or while unavailable
    public string? Error; // the full text, for the host
    public string? Shown; // what the agent sees of it
    public List<string> Warnings = [];
    private List<Node> _misses = []; // files and directories used before they were fetched or listed
    private readonly Dictionary<FileNode, string> _failed = new(ReferenceEqualityComparer.Instance); // why a file could not be fetched (safe to show)
    private List<MountBase> _fetched = []; // in fetch order, for eviction
    public List<MountChange> Stuck = []; // live mode: changes that failed, not tried again until they change
    public bool Busy; // applying: a pipeline's other stage leaves it to the end of the call
    public bool Trusted = true; // held changes may be replayed at the next listing (a replay's), not only by the host
    public string? LastSafe; // what the agent may see of the last apply's error

    private VirtualFileSystem Fs => this.Mounts.Shell.Fs;

    public bool Available => this.Error == null && !this.Stale && this.Source != null;

    public MountInfo Info() => new(this.Path, this.Mode, this.Type, this.Id, this.Error, [.. this.Warnings], this.Held.Count);

    public string Machine(string p) => p == "/" ? this.Path : this.Path + p;

    public MountCapabilities Capabilities() => this.Source?.Capabilities ?? MountCapabilities.None;

    private bool Current => this.Mounts.Items.Find(m => m.Path == this.Path) == this;

    // ----- talking to the source -----

    /// <summary>Calls the source, bounded by the call's time limit (and cancelled through its token), and keeps the exchange
    /// while recording. Errors come out as <see cref="MountConflictException"/>, or <see cref="SourceFailure"/>.</summary>
    private async Task<T> CallAsync<T>(string op, string path, Func<IMountSource, CancellationToken, Task<T>> run, Func<T, MountExchange> answer, string? to = null)
    {
        var shell = this.Mounts.Shell;
        var x = new MountExchange(this.Path, op, path, to);
        var left = shell.CallDeadline - DateTime.UtcNow;
        bool bounded = shell.CallDeadline != DateTime.MaxValue && left < TimeSpan.FromDays(40);
        var host = this.Mounts.HostToken;
        host.ThrowIfCancellationRequested();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(host);
        if (bounded)
        {
            cts.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        }

        T r;
        try
        {
            var task = run(this.Source ?? throw new SourceFailure(this.Shown ?? "unavailable", this.Error ?? "unavailable"), cts.Token);
            r = bounded || host.CanBeCanceled ? await task.WaitAsync(cts.Token).ConfigureAwait(false) : await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (host.IsCancellationRequested) { throw new OperationCanceledException(host); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            this.Mounts.Log(x with { Error = Msg("timedOut") });
            // the timer can fire a moment before the deadline the shell checks; the call's time limit ends it, as anywhere else
            var rest = shell.CallDeadline - DateTime.UtcNow;
            if (bounded && rest >= TimeSpan.Zero && rest < TimeSpan.FromSeconds(1))
            {
                await Task.Delay(rest + TimeSpan.FromMilliseconds(2)).ConfigureAwait(false); // a delay can end a moment early too
            }

            if (bounded)
            {
                shell.CheckDeadline();
            }

            throw new SourceFailure(Msg("timedOut"), Msg("timedOut"));
        }
        catch (MountConflictException e)
        {
            this.Mounts.Log(x with { Error = e.Message is { Length: > 0 } m ? m : "conflict", Conflict = true });
            throw;
        }
        catch (Exception e) when (e is OperationCanceledException or ControlFlow) { throw; }
        catch (Exception e)
        {
            var safe = MountManager.SafeText(e);
            if (e is not SourceFailure)
            {
                shell.ReportHostError(e);
            }

            this.Mounts.Log(x with { Error = safe });
            throw new SourceFailure(safe, e is SourceFailure f ? f.Full : e.Message is { Length: > 0 } m ? m : e.GetType().Name);
        }
        var logged = answer(r);
        this.Mounts.Log(logged with { Mount = this.Path, Op = op, Path = path, To = to });
        return r;
    }

    private static readonly MountExchange s_blank = new("", "", "");

    private static string? Clip(string? v) => v is { Length: > MountManager.MaxVersion } ? v[..MountManager.MaxVersion] : v;

    public Task<IReadOnlyList<MountEntry>> ListAsync(string p, int maxEntries) =>
        this.CallAsync("list", p, async (s, ct) => (IReadOnlyList<MountEntry>)[.. (await s.ListAsync(p, maxEntries, ct).ConfigureAwait(false) ?? []).Take(maxEntries + 64)], // a few bad names may be skipped; never read without end
            r => s_blank with { Entries = r });

    public Task<MountEntry?> StatAsync(string p) => this.CallAsync("stat", p, (s, ct) => s.StatAsync(p, ct), r => s_blank with { Entry = r });

    public Task<byte[]> ReadAsync(string p, long maxBytes) =>
        this.CallAsync("read", p, async (s, ct) => await s.ReadAsync(p, maxBytes, ct).ConfigureAwait(false) ?? throw new SourceFailure(Msg("notBytes"), Msg("notBytes")), r => s_blank with { Body = r });

    public Task<string?> WriteAsync(string p, byte[] data, string? version) =>
        this.CallAsync("write", p, async (s, ct) => Clip(await s.WriteAsync(p, data, version, ct).ConfigureAwait(false)), r => s_blank with { Version = r });

    public Task<bool> DeleteAsync(string p, string? version) => this.CallAsync("delete", p, async (s, ct) => { await s.DeleteAsync(p, version, ct).ConfigureAwait(false); return true; }, _ => s_blank);

    public Task<string?> RenameAsync(string p, string to, string? version) =>
        this.CallAsync("rename", p, async (s, ct) => Clip(await s.RenameAsync(p, to, version, ct).ConfigureAwait(false)), r => s_blank with { Version = r }, to);

    public Task<string?> MkdirAsync(string p) => this.CallAsync("mkdir", p, async (s, ct) => Clip(await s.MkdirAsync(p, ct).ConfigureAwait(false)), r => s_blank with { Version = r });

    /// <summary>Lists the unlisted directories in <paramref name="queue"/> (source path, node, depth), breadth first, then (deep)
    /// what they hold; no new directory is started past <paramref name="budget"/> entries or <see cref="MountManager.ListSeconds"/>,
    /// and what is left stays "not listed yet".</summary>
    public async Task GrowAsync(List<(string Path, Dir Node, int Depth)> queue, int budget, bool deep = true)
    {
        var shell = this.Mounts.Shell;
        int limit = shell.Options.MaxExtractEntries, seen = 0;
        var clock = Stopwatch.StartNew();
        while (queue.Count > 0)
        {
            var (bp, node, depth) = queue[0];
            queue.RemoveAt(0);
            if (node.Unlisted == null)
            {
                continue;
            }

            int left = limit - (this.Base.Count - 1); // a directory is listed whole (up to the entry limit), never in part
            if (left <= 0 || seen >= budget || clock.Elapsed > MountManager.ListSeconds)
            {
                if (this.Base.Count >= limit)
                {
                    this.Warn(Msg("truncated", ("dir", this.Path), ("limit", limit.ToString(CultureInfo.InvariantCulture))));
                }

                return;
            }
            var got = await this.ListAsync(bp, left).ConfigureAwait(false);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var good = new List<MountEntry>();
            int skipped = 0;
            foreach (var e in got)
            {
                if (!MountManager.Valid(e) || !names.Add(e.Name)) { skipped++; continue; }
                good.Add(e);
            }
            if (skipped > 0)
            {
                this.Warn(Msg("skipped", ("dir", this.Machine(bp)), ("count", skipped.ToString(CultureInfo.InvariantCulture))));
            }

            node.Unlisted = null;
            good = [.. good.OrderBy(e => e.Name, StringComparer.Ordinal)];
            if (good.Count > left)
            {
                good = good[..left];
                this.Warn(Msg("truncated", ("dir", this.Path), ("limit", limit.ToString(CultureInfo.InvariantCulture))));
            }
            foreach (var e in good)
            {
                var child = this.Place(node, MountManager.Join(bp, e.Name), e, depth + 1 < MountManager.MaxDepth);
                seen++;
                if (e.IsDir && deep && depth + 1 < MountManager.MaxDepth)
                {
                    queue.Add((MountManager.Join(bp, e.Name), (Dir)child, depth + 1));
                }
            }
            shell.CheckDeadline();
        }
    }

    private void Warn(string w)
    {
        if (!this.Warnings.Contains(w))
        {
            this.Warnings.Add(w);
        }
    }

    private Node Place(Dir parent, string p, MountEntry e, bool listable)
    {
        bool ro = this.Mode == MountMode.ReadOnly;
        var owner = ro ? "root" : this.Mounts.Shell.Options.User;
        var when = e.Modified ?? this.Fs.Clock();
        Node node = e.IsDir
            ? new Dir { Modified = when, Owner = owner, Mode = ro ? Shell.Oct("555") : Shell.Oct("755"), Unlisted = listable ? this.NotListed : null }
            : new FileNode { Modified = when, Owner = owner, Mode = ro ? Shell.Oct("444") : Shell.Oct("644"), ReportedSize = e.Size ?? 0, Loader = this.Miss };
        parent.Children[p[(p.LastIndexOf('/') + 1)..]] = node;
        this.Base[p] = new(e, node);
        return node;
    }

    // ----- the files in the machine -----

    /// <summary>Replaces the mount point's tree: the root, unlisted, or the saved <paramref name="entries"/> (source path, (entry,
    /// still unlisted)), parents first.</summary>
    public Dir Build(IEnumerable<KeyValuePair<string, (MountEntry Entry, bool Unlisted)>>? entries = null)
    {
        bool ro = this.Mode == MountMode.ReadOnly;
        Dir root;
        using (this.Fs.AsRoot())
        {
            MountManager.DropChildren(this.Fs, this.Path);
            this.Fs.CreateDirectory(this.Path, parents: true);
            root = (Dir)this.Fs.Find(this.Path)!;
        }
        (root.Owner, root.Mode) = ro ? ("root", Shell.Oct("555")) : (this.Mounts.Shell.Options.User, Shell.Oct("755"));
        root.Unlisted = entries == null ? this.NotListed : null;
        this.Base = new(StringComparer.Ordinal) { ["/"] = new(new MountEntry("", true), root) };
        this._fetched = []; this._misses = []; this._failed.Clear();
        this._expected = new(StringComparer.Ordinal); this._absent = new(StringComparer.Ordinal);
        foreach (var (p, (e, unlisted)) in entries ?? [])
        {
            if (p == "/" || !this.Base.TryGetValue(VirtualFileSystem.GetParent(p), out var parent) || !parent.Entry.IsDir)
            {
                continue;
            }

            var node = this.Place((Dir)parent.Node!, p, e, unlisted);
            if (!unlisted && node is Dir d)
            {
                d.Unlisted = null;
            }
        }
        this.Error = this.Shown = null;
        this.Stale = false;
        return root;
    }

    /// <summary>An empty mount point the agent can't open; the changes are kept for a later mount.</summary>
    public void Unavailable(string? why, string? shown = null)
    {
        using (this.Fs.AsRoot())
        {
            MountManager.DropChildren(this.Fs, this.Path);
            this.Fs.CreateDirectory(this.Path, parents: true);
            this.Fs.Chmod(this.Path, 0);
        }
        this.Base = new(StringComparer.Ordinal);
        this.Error = why;
        this.Shown = shown ?? why;
    }

    /// <summary>Lists the unlisted directories on the way to a machine path, and the path itself if it is one (deep: all below).</summary>
    public async Task RevealAsync(string path, bool deep, int budget = -1)
    {
        if (budget < 0)
        {
            budget = MountManager.ListBudget;
        }

        var node = this.Fs.Find(this.Path, follow: false);
        var at = new Dictionary<Node, string>(ReferenceEqualityComparer.Instance);
        foreach (var (p, b) in this.Base)
        {
            if (b.Node != null)
            {
                at[b.Node] = p;
            }
        }

        var rest = path != this.Path ? path[this.Path.Length..].Split('/')[1..] : [];
        foreach (var name in rest.Append(null))
        {
            if (node is not Dir d)
            {
                return;
            }

            var bp = at.GetValueOrDefault(d);
            if (d.Unlisted != null && bp != null)
            {
                await this.GrowAsync([(bp, d, bp != "/" ? bp.Count(c => c == '/') : 0)], budget, deep: deep && name == null).ConfigureAwait(false);
                foreach (var (p, b) in this.Base)
                {
                    if (b.Node != null)
                    {
                        at[b.Node] = p; // the directories it just placed, for the next name
                    }
                }
            }
            else if (name == null && deep)
            {
                await this.GrowAsync([.. MountManager.DirsUnder(d).Where(n => n.Unlisted != null && at.ContainsKey(n)).Select(n => (at[n], n, 0))], budget).ConfigureAwait(false);
            }

            if (name == null)
            {
                return;
            }

            node = d.Children.GetValueOrDefault(name);
        }
    }

    /// <summary>Lists the source again from the top, with the agent's pending changes made again on it when
    /// <paramref name="keep"/>; a failure leaves the mount unavailable until the next call lists it.</summary>
    public async Task RelistAsync(bool keep)
    {
        var changes = keep ? this.Changes() : [];
        try
        {
            var root = this.Build();
            await this.GrowAsync([("/", root, 0)], MountManager.ListBudget).ConfigureAwait(false);
        }
        catch (SourceFailure e)
        {
            this.Unavailable(e.Full, e.Safe);
            this.Stale = true;
            return;
        }
        await this.RevealForAsync(changes).ConfigureAwait(false);
        this.Replay(changes);
    }

    /// <summary>Makes <paramref name="changes"/> again on the tree, remembering the versions they were made on.</summary>
    public void Replay(IReadOnlyList<MountChange> changes)
    {
        using var _ = this.Fs.AsRoot();
        foreach (var c in changes)
        {
            var path = this.Machine(c.Path);
            try
            {
                switch (c.Kind)
                {
                    case MountChangeKind.Write: this.Fs.CreateDirectory(VirtualFileSystem.GetParent(path), parents: true); MountManager.Store(this.Fs, path, c.Content ?? []); break;
                    case MountChangeKind.Mkdir: this.Fs.CreateDirectory(path, parents: true); break;
                    case MountChangeKind.Rename: this.Fs.Move(path, this.Machine(c.To!)); break;
                    case MountChangeKind.Delete: this.Fs.Delete(path, recursive: true); break;
                }
            }
            catch (ShellException e) { this.Warn($"{path}: {e.Message}"); }
            if (c.Kind == MountChangeKind.Write && c.Version == null)
            {
                this._absent.Add(c.Path);
            }
            else if (c.Kind != MountChangeKind.Mkdir)
            {
                this._expected.TryAdd(c.Path, c.Version);
            }
        }
    }

    public async Task RevealForAsync(IEnumerable<MountChange> changes)
    {
        foreach (var c in changes)
        {
            foreach (var p in new[] { c.Path, c.To })
            {
                if (p != null)
                {
                    await this.RevealAsync(this.Machine(VirtualFileSystem.GetParent(p)), false).ConfigureAwait(false);
                }
            }
        }
    }

    private void AddMiss(Node n)
    {
        if (!this._misses.Contains(n))
        {
            this._misses.Add(n);
        }
    }

    /// <summary>A placeholder was read before it was fetched: it is fetched after the command.</summary>
    private void Miss(FileNode node, string path)
    {
        if (!this.Current)
        {
            throw new ShellException($"{path}: {Msg("removed")}");
        }

        this.AddMiss(node);
        var why = this._failed.GetValueOrDefault(node);
        if (why == Msg("tooLarge"))
        {
            throw new ShellException($"{path}: {why}");
        }

        throw new ShellException($"{path}: {(why != null ? why + Msg("retry") : Msg("notFetched"))}");
    }

    /// <summary>A directory nothing listed yet was looked into: it is listed after the command.</summary>
    private string NotListed(Dir node)
    {
        if (this.Current)
        {
            this.AddMiss(node);
        }

        return Msg("notListed");
    }

    public bool HasMisses => this._misses.Count > 0;

    public List<Node> TakeMisses()
    {
        var m = this._misses;
        this._misses = [];
        return m;
    }

    /// <summary>Fetches placeholders, <see cref="MountManager.FetchAtOnce"/> at a time, making room by evicting clean fetched files;
    /// failures are kept for Miss. When the call's time runs out first, says how far it got.</summary>
    public async Task FetchAsync(IEnumerable<Node> nodes, TextWriter? err = null, string where = "")
    {
        var shell = this.Mounts.Shell;
        var at = new Dictionary<Node, (string Path, MountBase Base)>(ReferenceEqualityComparer.Instance);
        foreach (var (p, b) in this.Base)
        {
            if (b.Node != null)
            {
                at[b.Node] = (p, b);
            }
        }

        var todo = nodes.OfType<FileNode>().Where(n => n.Loader != null && at.ContainsKey(n)).ToList();
        int done = 0;
        for (int i = 0; i < todo.Count; i += MountManager.FetchAtOnce)
        {
            if (DateTime.UtcNow >= shell.CallDeadline)
            {
                err?.WriteLine("mount: " + Msg("progress", ("count", done.ToString(CultureInfo.InvariantCulture)), ("total", todo.Count.ToString(CultureInfo.InvariantCulture)), ("dir", where)));
                return;
            }
            var batch = todo.Skip(i).Take(MountManager.FetchAtOnce).ToList();
            long room = this.Fs.Capacity - this.Fs.UsedBytes;
            long need = batch.Sum(n => at[n].Base.Entry.Size ?? 0);
            if (need > room)
            {
                room += this.Evict(need - room);
            }

            long share = Math.Max(room / batch.Count, 0);
            var tasks = batch.Select(n => this.FetchOneAsync(at[n].Path, at[n].Base, share)).ToArray();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (Exception) { } // each task's own outcome is looked at below
            for (int k = 0; k < batch.Count; k++)
            {
                var node = batch[k];
                var t = tasks[k];
                if (t.IsCanceled)
                {
                    throw new OperationCanceledException();
                }

                if (t.Exception?.InnerException is { } e)
                {
                    if (e is OperationCanceledException or ControlFlow)
                    {
                        ExceptionDispatchInfo.Throw(e);
                    }

                    this._failed[node] = e is SourceFailure f ? f.Safe : e.Message;
                    continue;
                }
                var b = at[node].Base;
                if (node.Loader == null)
                {
                    continue; // written while we waited
                }

                var data = t.Result;
                if (data.Length > this.Fs.Capacity - this.Fs.UsedBytes) { this._failed[node] = Msg("tooLarge"); continue; }
                MountManager.Fill(this.Fs, node, data);
                b.Digest = SHA256.HashData(data);
                b.Clock = node.Changed;
                this._failed.Remove(node);
                this._fetched.Add(b);
                done++;
            }
        }
    }

    private async Task<byte[]> FetchOneAsync(string p, MountBase b, long room)
    {
        if ((b.Entry.Size ?? 0) > room)
        {
            throw new SourceFailure(Msg("tooLarge"), Msg("tooLarge"));
        }

        var data = await this.ReadAsync(p, room).ConfigureAwait(false);
        if (data.Length > room)
        {
            throw new SourceFailure(Msg("tooLarge"), Msg("tooLarge"));
        }

        return data;
    }

    /// <summary>Turns the oldest unchanged fetched files back into placeholders; returns the bytes freed.</summary>
    private long Evict(long need)
    {
        long freed = 0;
        while (this._fetched.Count > 0 && freed < need)
        {
            var b = this._fetched[0];
            this._fetched.RemoveAt(0);
            if (b.Node is not FileNode n || n.Loader != null || n.Changed != b.Clock || n.Nlink != 1)
            {
                continue;
            }

            freed += n.Size;
            this.Fs.UsedBytes -= n.Size;
            n.Content = "";
            n.Data = null;
            n.Size = 0;
            n.ReportedSize = b.Entry.Size ?? 0;
            n.Loader = this.Miss;
            b.Digest = null;
            b.Clock = null;
        }
        return freed;
    }

    /// <summary>The placeholders at or below a machine path (no symbolic link is followed).</summary>
    public List<FileNode> StubsUnder(string path)
    {
        var output = new List<FileNode>();
        var stack = new Stack<Node>();
        if (this.Fs.Find(path, follow: false) is { } start)
        {
            stack.Push(start);
        }

        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n is FileNode { Loader: not null } f)
            {
                output.Add(f);
            }
            else if (n is Dir d)
            {
                foreach (var child in d.Children.Values.Reverse())
                {
                    stack.Push(child);
                }
            }
        }
        return output;
    }

    // ----- the change set -----

    /// <summary>The version a base path was read with (or that a replayed change was made on).</summary>
    private string? OldVersion(string p) => this._expected.TryGetValue(p, out var v) ? v : this.Base.TryGetValue(p, out var b) ? b.Entry.Version : null;

    /// <summary>The agent's changes, in an order that applies one after another: deletes of names about to be replaced, renames
    /// and mkdirs as the new tree has them (parents first, moving a name out of the way through a temporary name when it is
    /// taken), then writes, then the remaining deletes (children first). A file still only a placeholder somewhere in the
    /// machine (moved out of the mount) is not deleted until it is fetched.</summary>
    public List<MountChange> Changes()
    {
        if (!this.Available)
        {
            return [];
        }

        if (this.Fs.Find(this.Path, follow: false) is not Dir root || this.Base.Count == 0)
        {
            return [];
        }

        HashSet<Node> inTree = MountManager.Ids(root);
        var at = new Dictionary<Node, string>(ReferenceEqualityComparer.Instance);
        foreach (var (p, b) in this.Base)
        {
            if (p != "/" && b.Node != null)
            {
                at[b.Node] = p;
            }
        }

        var where = new Dictionary<Node, string>(ReferenceEqualityComparer.Instance); // node -> its path in the new tree
        foreach (var (n, p) in MountManager.WalkPaths(root, "/"))
        {
            where.TryAdd(n, p);
        }

        bool InTree(Node? n) => n != null && inTree.Contains(n);
        List<string> gone = this.Base.Where(kv => kv.Key != "/" && !InTree(kv.Value.Node)).Select(kv => kv.Key).OrderByDescending(p => p, StringComparer.Ordinal).ToList();
        var held = gone.Where(p => this.Base[p].Node is FileNode { Nlink: > 0, Loader: not null }).ToHashSet(StringComparer.Ordinal);
        foreach (var p in held)
        {
            this.AddMiss(this.Base[p].Node!); // fetched after the next command, then deleted
        }

        held.UnionWith(gone.Where(p => held.Any(q => q.StartsWith(p + "/", StringComparison.Ordinal))).ToList());
        HashSet<string> dropped = new(held, StringComparer.Ordinal);
        var visited = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var movedDone = new HashSet<string>(StringComparer.Ordinal);
        List<MountChange> ops = [], writes = [];
        List<(string From, string To)> renames = []; // as applied so far, for where a base path is now
        int swap = 0;

        string NowAt(string p)
        {
            foreach (var (f, t) in renames)
            {
                if (p == f || p.StartsWith(f + "/", StringComparison.Ordinal))
                {
                    p = t + p[f.Length..];
                }
            }

            return p;
        }

        // the base path whose entry is at source path p now (renames undone)
        string BaseAt(string p)
        {
            for (int i = renames.Count - 1; i >= 0; i--)
            {
                var (f, t) = renames[i];
                if (p == t || p.StartsWith(t + "/", StringComparison.Ordinal))
                {
                    p = f + p[t.Length..];
                }
            }
            return p;
        }

        string? WriteVersion(string p) => this._absent.Contains(p) ? null : this.OldVersion(p);

        // q is gone and something else stands where it was: delete it, and what was below it, first. Entries below it that
        // still exist elsewhere and move later go to a temporary name at the top first.
        void Drop(string q)
        {
            var keep = this.Base.Where(kv => kv.Key.StartsWith(q + "/", StringComparison.Ordinal) && InTree(kv.Value.Node) && !movedDone.Contains(kv.Key))
                .Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();
            foreach (var g in keep)
            {
                if (keep.Any(k => g.StartsWith(k + "/", StringComparison.Ordinal)))
                {
                    continue;
                }

                var tmp = $"/.topwater-move-{++swap}";
                var from = NowAt(g);
                ops.Add(new(MountChangeKind.Rename, from, To: tmp, Version: this.OldVersion(g)));
                renames.Add((from, tmp));
            }
            foreach (var g in gone)
            {
                if ((g == q || g.StartsWith(q + "/", StringComparison.Ordinal)) && dropped.Add(g))
                {
                    ops.Add(new(MountChangeKind.Delete, NowAt(g), Version: this.OldVersion(g)));
                }
            }
        }

        // source path p is about to be taken: a base entry still there that moves later goes to a temporary name
        void Clear(string p)
        {
            var q = BaseAt(p);
            if (this.Base.TryGetValue(q, out var b) && !movedDone.Contains(q) && InTree(b.Node) && where.GetValueOrDefault(b.Node!) != p)
            {
                var tmp = $"{p}.topwater-swap-{++swap}";
                ops.Add(new(MountChangeKind.Rename, p, To: tmp, Version: this.OldVersion(q)));
                renames.Add((p, tmp));
            }
        }

        void Walk(Dir d, string path, string? was)
        {
            foreach (var (name, n) in d.Children)
            {
                if (n is not (Dir or FileNode))
                {
                    continue; // symbolic links are not part of a change set
                }

                var p = MountManager.Join(path, name);
                var bp = at.GetValueOrDefault(n);
                if (!visited.Add(n))
                {
                    bp = null; // a second hard link
                }

                var orig = was != null ? MountManager.Join(was, name) : null;
                var old = orig != null ? this.Base.GetValueOrDefault(orig) : null;
                bool replaced = old != null && !InTree(old.Node);
                if (bp != null)
                {
                    if (bp != orig)
                    {
                        if (replaced)
                        {
                            Drop(orig!);
                        }

                        Clear(p);
                        var from = NowAt(bp);
                        ops.Add(new(MountChangeKind.Rename, from, To: p, Version: this.OldVersion(bp)));
                        renames.Add((from, p));
                    }
                    movedDone.Add(bp);
                    var b = this.Base[bp];
                    if (n is Dir sub)
                    {
                        Walk(sub, p, bp);
                    }
                    else if (n is FileNode f && f.Loader == null && f.Changed != b.Clock && !SHA256.HashData(f.Raw).AsSpan().SequenceEqual(b.Digest ?? []))
                    {
                        writes.Add(new(MountChangeKind.Write, p, Version: WriteVersion(bp), Content: f.Raw));
                    }

                    continue;
                }
                if (replaced && (n is FileNode) == !old!.Entry.IsDir)
                {
                    dropped.Add(orig!); // a file replaced by a file is a write; a directory made again is the same one
                    if (n is Dir sub)
                    {
                        Walk(sub, p, orig);
                    }
                    else if (n is FileNode { Loader: null } f)
                    {
                        writes.Add(new(MountChangeKind.Write, p, Version: WriteVersion(orig!), Content: f.Raw));
                    }

                    continue;
                }
                if (replaced)
                {
                    Drop(orig!);
                }

                if (n is Dir made)
                {
                    Clear(p); // a write needs no room yet: writes come after every rename
                    ops.Add(new(MountChangeKind.Mkdir, p));
                    Walk(made, p, null);
                }
                else if (n is FileNode { Loader: null } f) // shortcut: a placeholder moved in from another mount is left out
                {
                    var version = this.Base.ContainsKey(p) || this._absent.Contains(p) ? null : this._expected.GetValueOrDefault(p);
                    writes.Add(new(MountChangeKind.Write, p, Version: version, Content: f.Raw));
                }
            }
        }

        Walk(root, "/", "/");
        var deletes = gone.Where(p => !dropped.Contains(p)).Select(p => new MountChange(MountChangeKind.Delete, NowAt(p), Version: this.OldVersion(p))).ToList();
        return [.. ops, .. writes, .. deletes];
    }

    public async Task<MountApplyResult> ApplyAsync(IEnumerable<MountChange>? changes)
    {
        var current = this.Changes();
        var todo = changes == null ? current : changes.Where(current.Contains).ToList();
        if (!this.Available)
        {
            return new([], todo.FirstOrDefault(), this.Error ?? Msg("notListedYet")) { NotTried = [.. todo.Skip(1)] };
        }

        var caps = this.Capabilities();
        var applied = new List<MountChange>();
        this.Busy = true;
        try
        {
            for (int i = 0; i < todo.Count; i++)
            {
                this.Mounts.HostToken.ThrowIfCancellationRequested();
                var c = todo[i];
                string? version = null;
                try
                {
                    if (this.Mode == MountMode.ReadOnly)
                    {
                        throw new SourceFailure(Msg("readOnly"), Msg("readOnly"));
                    }

                    if (!caps.HasFlag(MountManager.Needs(c.Kind)))
                    {
                        throw new SourceFailure(Msg("cannot", ("kind", c.KindName)), Msg("cannot", ("kind", c.KindName)));
                    }

                    var now = await this.StatAsync(c.Path).ConfigureAwait(false);
                    if (c.Kind == MountChangeKind.Mkdir || (c.Kind != MountChangeKind.Write && now is { IsDir: true }))
                    {
                        if ((now != null) != (c.Kind != MountChangeKind.Mkdir)) // directories: only whether they exist
                        {
                            throw new MountConflictException($"{c.Path}: {(now != null ? "already exists" : "missing")}");
                        }
                    }
                    else if (now?.Version != c.Version)
                    {
                        throw new MountConflictException($"{c.Path}: version {now?.Version ?? "None"}, expected {c.Version ?? "None"}");
                    }

                    if (c.Kind == MountChangeKind.Rename && await this.StatAsync(c.To!).ConfigureAwait(false) != null)
                    {
                        throw new MountConflictException($"{c.To}: already exists");
                    }

                    switch (c.Kind)
                    {
                        case MountChangeKind.Write: version = await this.WriteAsync(c.Path, c.Content ?? [], c.Version).ConfigureAwait(false); break;
                        case MountChangeKind.Delete: await this.DeleteAsync(c.Path, c.Version).ConfigureAwait(false); break;
                        case MountChangeKind.Rename: version = await this.RenameAsync(c.Path, c.To!, c.Version).ConfigureAwait(false); break;
                        default: version = await this.MkdirAsync(c.Path).ConfigureAwait(false); break;
                    }
                }
                catch (MountConflictException e)
                {
                    this.LastSafe = null;
                    return new(applied, c, e.Message is { Length: > 0 } m ? m : "conflict", true) { NotTried = [.. todo.Skip(i + 1)] };
                }
                catch (SourceFailure e)
                {
                    this.LastSafe = e.Safe;
                    return new(applied, c, e.Full) { NotTried = [.. todo.Skip(i + 1)] };
                }
                this.Applied(c, version);
                applied.Add(c);
            }
        }
        finally { this.Busy = false; }
        return new(applied);
    }

    /// <summary>What a change applied to the source becomes the mount's new starting point.</summary>
    private void Applied(MountChange c, string? version)
    {
        foreach (var p in new[] { c.Path, c.To })
        {
            if (p != null) { this._expected.Remove(p); this._absent.Remove(p); }
        }

        if (c.Kind == MountChangeKind.Delete) { this.Base.Remove(c.Path); return; }
        if (c.Kind == MountChangeKind.Rename)
        {
            foreach (var p in this.Base.Keys.Where(p => p == c.Path || p.StartsWith(c.Path + "/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList())
            {
                var moved = this.Base[p];
                this.Base.Remove(p);
                this.Base[c.To + p[c.Path.Length..]] = moved;
            }
            if (this.Base.TryGetValue(c.To!, out var rb))
            {
                rb.Entry = rb.Entry with { Name = c.To![(c.To!.LastIndexOf('/') + 1)..], Version = version ?? rb.Entry.Version };
            }

            return;
        }
        var node = this.Fs.Find(this.Machine(c.Path), follow: false);
        var name = c.Path[(c.Path.LastIndexOf('/') + 1)..];
        if (c.Kind == MountChangeKind.Mkdir)
        {
            this.Base[c.Path] = new(new MountEntry(name, true, Modified: this.Fs.Clock(), Version: version ?? ""), node);
            return;
        }
        var data = c.Content ?? [];
        var nb = this.Base[c.Path] = new(new MountEntry(name, false, data.Length, this.Fs.Clock(), version ?? ""), node, SHA256.HashData(data));
        if (node is FileNode f)
        {
            nb.Clock = SHA256.HashData(f.Raw).AsSpan().SequenceEqual(nb.Digest) ? f.Changed : null;
        }
    }

    /// <summary>Each path and (entry, still unlisted), parents first: what a snapshot taken in this process restores from.</summary>
    public List<KeyValuePair<string, (MountEntry Entry, bool Unlisted)>> Listing() =>
        [.. this.Base.Where(kv => kv.Key != "/").OrderBy(kv => kv.Key, StringComparer.Ordinal) // ordinal order puts every directory before what is below it
            .Select(kv => new KeyValuePair<string, (MountEntry, bool)>(kv.Key, (kv.Value.Entry, kv.Value.Node is Dir { Unlisted: not null })))];

    private static string Msg(string key, params (string Name, string Value)[] values) => CommandSpec.Message("mount", key, values);
}

/// <summary>A shell's mounts (Shell.MountAsync and friends call these), the sources the host mounted (by type and id, with the
/// mode it chose), and, while recording, the source exchanges of the current call.</summary>
internal sealed class MountManager(Shell shell)
{
    internal const int MaxDepth = 32; // directories below the mount point that are listed
    private const int MaxNameBytes = 255;
    internal const int MaxVersion = 1024; // characters in a version
    internal static int ListBudget = 2000; // entries one listing pass reads before it leaves the directories still to go as "not listed yet"
    internal static readonly TimeSpan ListSeconds = TimeSpan.FromSeconds(5); // and the time it may take
    internal const int FetchAtOnce = 4; // files fetched at the same time

    // commands that never read a file's content: nothing is fetched before them (they may still list a directory)
    private static readonly HashSet<string> s_noContent = ["ls", "find", "stat", "du", "df", "tree", "cd", "pwd", "test", "[", "mkdir", "rmdir", "rm", "mv", "touch",
        "mount", "chmod", "chown", "chgrp", "ln", "realpath", "readlink", "basename", "dirname", "echo", "printf", "true", "false", "date", "sleep", "seq"];
    // commands that walk a directory they are given: everything below it is listed first
    private static readonly HashSet<string> s_deep = ["find", "du", "tree", "grep", "egrep", "fgrep", "rg", "cp", "tar", "zip", "rm", "diff", "chmod", "chown", "chgrp",
        "to-markdown", "wc", "cat"];

    public readonly Shell Shell = shell;
    public readonly List<MountPoint> Items = [];
    public Dictionary<(string Type, string Id), (IMountSource Source, MountMode Mode, HashSet<string> Paths)> Sources = []; // the host's sources, the modes and mount points it chose
    private readonly AsyncLocal<CancellationToken> _hostToken = new();

    /// <summary>The token of the host's call in progress (MountAsync and the others), which every source call also honours.</summary>
    public CancellationToken HostToken => this._hostToken.Value;
    public List<MountExchange>? ReplayAnswers; // a replay's recorded exchanges: answered instead of any source
    private List<MountExchange> _log = [];

    public void Log(MountExchange x)
    {
        if (this.Shell.Recorder != null)
        {
            lock (this._log)
            {
                this._log.Add(x);
            }
        }
    }

    public List<MountExchange> TakeLog()
    {
        lock (this._log)
        {
            var log = this._log;
            this._log = [];
            return log;
        }
    }

    /// <summary>The mount holding a machine path.</summary>
    public MountPoint? Find(string path) => this.Items.Find(m => path == m.Path || path.StartsWith(m.Path + "/", StringComparison.Ordinal));

    public MountPoint Get(string path) =>
        this.Items.Find(m => m.Path == VirtualFileSystem.Normalize("/", path)) ?? throw new ArgumentException($"{path}: not a mount point");

    /// <summary>The source and mode a restored mount gets: the host's (never the file's mode), or a replay's answers.</summary>
    private (IMountSource? Source, MountMode Mode) SourceFor(string type, string id, string path, MountMode mode) =>
        this.ReplayAnswers != null ? (new ReplaySource(this.ReplayAnswers, path, type, id), mode)
        : this.Sources.TryGetValue((type, id), out var s) ? (s.Source, s.Mode) : (null, mode);

    // ----- the host's API -----

    public async Task MountAsync(string path, IMountSource source, MountMode mode, CancellationToken cancellationToken = default)
    {
        this._hostToken.Value = cancellationToken; // set in this async method: its callees see it, its caller doesn't
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentException($"{mode}: the mode is one of read-only, staged, live");
        }

        if (path is null || !path.StartsWith('/'))
        {
            throw new ArgumentException($"{path}: a mount point is an absolute path other than /");
        }

        path = VirtualFileSystem.Normalize("/", path);
        if (path == "/")
        {
            throw new ArgumentException($"{path}: a mount point is an absolute path other than /");
        }

        if (mode != MountMode.ReadOnly && !source.Capabilities.HasFlag(MountCapabilities.Write))
        {
            throw new ArgumentException($"{path}: the source can't write, so it can only be mounted read-only");
        }

        var old = this.Items.Find(m => m.Path == path);
        if (old != null)
        {
            if (old.Source != null || (old.Type, old.Id) != (source.Type ?? "", source.Id ?? ""))
            {
                throw new ArgumentException($"{path}: already a mount point; unmount it first");
            }
        }
        else
        {
            if (this.Items.Any(m => path.StartsWith(m.Path + "/", StringComparison.Ordinal) || m.Path.StartsWith(path + "/", StringComparison.Ordinal)))
            {
                throw new ArgumentException($"{path}: inside another mount, or holds one");
            }

            var fs = this.Shell.Fs;
            using var _ = fs.AsRoot();
            if (fs.Exists(path, follow: false) && !(fs.IsDirectory(path, follow: false) && fs.List(path).Count == 0))
            {
                throw new ArgumentException($"{path}: exists and is not an empty directory");
            }
        }
        var mount = new MountPoint(this, path, source, mode);
        if (old != null)
        {
            mount.Held = old.Held; // still the host's to accept
        }

        var root = mount.Build();
        try { await mount.GrowAsync([("/", root, 0)], ListBudget).ConfigureAwait(false); }
        catch (SourceFailure e)
        {
            this.Cleanup(mount, old);
            throw new ArgumentException($"{path}: {e.Full}");
        }
        catch
        {
            this.Cleanup(mount, old);
            throw;
        }
        if (old != null)
        {
            this.Items[this.Items.IndexOf(old)] = mount;
        }
        else
        {
            this.Items.Add(mount);
        }

        var key = (mount.Type, mount.Id);
        this.Sources[key] = (source, mode, [.. this.Sources.TryGetValue(key, out var had) ? had.Paths : [], path]);
    }

    private void Cleanup(MountPoint m, MountPoint? old)
    {
        if (old != null) { old.Unavailable(old.Error, old.Shown); return; }
        using var _ = this.Shell.Fs.AsRoot();
        DropChildren(this.Shell.Fs, m.Path);
    }

    public void Unmount(string path)
    {
        var m = this.Get(path);
        this.Items.Remove(m);
        if (!this.Items.Any(o => (o.Type, o.Id) == (m.Type, m.Id)))
        {
            this.Sources.Remove((m.Type, m.Id));
        }
        else if (this.Sources.TryGetValue((m.Type, m.Id), out var s))
        {
            s.Paths.Remove(m.Path);
        }

        using var _ = this.Shell.Fs.AsRoot();
        DropChildren(this.Shell.Fs, m.Path);
        this.Shell.Fs.Chmod(m.Path, Shell.Oct("755"));
    }

    public async Task RefreshAsync(string path, CancellationToken cancellationToken = default)
    {
        this._hostToken.Value = cancellationToken;
        var m = this.Get(path);
        if (m.Source == null)
        {
            throw new SourceFailure(m.Shown ?? "unavailable", m.Error ?? "unavailable");
        }

        var changes = m.Changes();
        var listing = m.Available ? m.Listing() : null;
        var root = m.Build();
        try { await m.GrowAsync([("/", root, 0)], ListBudget).ConfigureAwait(false); }
        catch when (listing != null)
        {
            // failed or cancelled: the files as they were, so the agent's changes are not lost
            m.Build(listing);
            m.Replay(changes);
            throw;
        }
        await m.RevealForAsync(changes).ConfigureAwait(false);
        m.Replay(changes);
    }

    public async Task<MountApplyResult> ApplyAsync(string path, IEnumerable<MountChange>? changes, CancellationToken cancellationToken = default)
    {
        this._hostToken.Value = cancellationToken;
        return await this.Get(path).ApplyAsync(changes).ConfigureAwait(false);
    }

    /// <summary>The pending changes, each with the source's note for the host.</summary>
    public IReadOnlyList<MountChange> Pending(string path)
    {
        var m = this.Get(path);
        return [.. m.Changes().Select(c => m.Source?.Note(c) is { } note ? c with { Note = note } : c)];
    }

    /// <summary>Drops the agent's changes (and, with <paramref name="held"/>, a loaded snapshot's): the files are the source's again.</summary>
    public void Discard(string path, bool held = true)
    {
        var m = this.Get(path);
        if (held)
        {
            m.Held = [];
        }

        if (m.Available)
        {
            m.Build(m.Listing());
        }
    }

    /// <summary>Makes a loaded snapshot's changes the agent's: in the files, and in PendingChanges.</summary>
    public async Task AcceptAsync(string path, CancellationToken cancellationToken = default)
    {
        this._hostToken.Value = cancellationToken;
        var m = this.Get(path);
        if (!m.Available)
        {
            throw new ArgumentException($"{path}: {m.Error ?? "not listed yet"}; mount it, or run a call first");
        }

        var changes = m.Held;
        m.Held = [];
        await m.RevealForAsync(changes).ConfigureAwait(false);
        m.Replay(changes);
    }

    // ----- around commands -----

    /// <summary>At the start of a call: lists the mounts a restore brought back, within the listing budget. A listing that fails
    /// leaves the mount unavailable for this call (tried again at the next); the call itself goes on.</summary>
    public async Task PrepareAsync()
    {
        foreach (var m in this.Items.ToList())
        {
            if (m.Available && m.Source!.Volatile) { await m.RelistAsync(keep: true).ConfigureAwait(false); continue; } // it may have changed since the last call
            if (!(m.Stale && m.Source != null))
            {
                continue;
            }

            try
            {
                var root = m.Build();
                await m.GrowAsync([("/", root, 0)], ListBudget).ConfigureAwait(false);
            }
            catch (SourceFailure e)
            {
                m.Unavailable(e.Full, e.Safe);
                m.Stale = true;
                continue;
            }
            if (m.Trusted && m.Held.Count > 0)
            {
                var changes = m.Held;
                m.Held = [];
                await m.RevealForAsync(changes).ConfigureAwait(false);
                m.Replay(changes);
            }
        }
    }

    private List<string> Named(string w)
    {
        var output = new List<string>();
        int eq = w.IndexOf('=');
        foreach (var part in w.StartsWith('-') && eq >= 0 ? new[] { w, w[(eq + 1)..] } : [w])
        {
            if (part.Length == 0)
            {
                continue;
            }

            var p = this.Shell.ResolvePath(part);
            output.Add(this.Shell.Fs.RealPath(p, out _, existing: false) ?? p);
        }
        return output;
    }

    /// <summary>Lists and fetches what a command is about to use: the paths it names (a directory: one level, or everything below
    /// for a command that walks it), the file it redirects from or appends to, and the working directory only for a recursive
    /// grep given no path. Commands that read no content only list. A file moved out of its mount by `mv` is fetched first,
    /// so its content is never lost.</summary>
    public async Task BeforeAsync(string name, IReadOnlyList<string> argv, TextWriter? err = null, string? redirect = null)
    {
        var fs = this.Shell.Fs;
        var words = redirect != null ? [redirect] : argv.Skip(1);
        var paths = words.SelectMany(this.Named).ToList();
        if (redirect == null && name is "grep" or "egrep" or "fgrep" or "rg" && Recursive(argv) && !paths.Any(p => this.Find(p) != null && fs.Exists(p, follow: false)))
        {
            paths.Add(fs.RealPath(this.Shell.Cwd, out _) ?? this.Shell.Cwd);
        }

        if (redirect == null && argv[0].Contains('/'))
        {
            paths.AddRange(this.Named(argv[0])); // a script run by its path
        }

        bool deep = s_deep.Contains(name) || Recursive(argv);
        bool content = redirect != null ? name != ">" : !s_noContent.Contains(name); // `>` replaces the file: only the way to it is listed
        var outOf = new HashSet<string>(StringComparer.Ordinal);
        if (name == "mv" && paths.Count >= 2)
        {
            var dest = this.Find(paths[^1]);
            foreach (var p in paths.Take(paths.Count - 1))
            {
                if (this.Find(p) is { } m && m != dest)
                {
                    outOf.Add(p);
                }
            }
        }
        foreach (var p in paths)
        {
            var m = this.Find(p);
            if (m is not { Available: true })
            {
                continue;
            }

            await m.RevealAsync(p, deep || outOf.Contains(p)).ConfigureAwait(false);
            if ((content || outOf.Contains(p)) && fs.Exists(p, follow: false))
            {
                await m.FetchAsync(m.StubsUnder(p), err, p).ConfigureAwait(false);
            }
        }
    }

    /// <summary>After a command: lists and fetches what it missed.</summary>
    public async Task AfterAsync()
    {
        foreach (var m in this.Items.ToList())
        {
            if (!m.HasMisses || !m.Available)
            {
                continue;
            }

            var nodes = m.TakeMisses();
            foreach (var n in nodes)
            {
                if (n is Dir { Unlisted: not null } d && m.Base.FirstOrDefault(kv => kv.Value.Node == d).Key is { } bp)
                {
                    await m.GrowAsync([(bp, d, bp.Count(c => c == '/'))], ListBudget, deep: false).ConfigureAwait(false);
                }
            }

            await m.FetchAsync(nodes.OfType<FileNode>()).ConfigureAwait(false);
        }
    }

    /// <summary>Live mode: applies the changes made so far (after a command's redirections are written, and when the call ends).
    /// A change that fails is reported once and left pending; the changes after it are still tried, and it is tried again only
    /// once it changes.</summary>
    public async Task SettleAsync(TextWriter err)
    {
        foreach (var m in this.Items.ToList())
        {
            if (m.Mode != MountMode.Live || !m.Available || m.Busy)
            {
                continue;
            }

            var todo = m.Changes().Where(c => !m.Stuck.Contains(c)).ToList();
            bool tried = todo.Count > 0;
            while (todo.Count > 0)
            {
                var r = await m.ApplyAsync(todo).ConfigureAwait(false);
                if (r.Failed == null)
                {
                    break;
                }

                m.Stuck.Add(r.Failed);
                var where = m.Machine(r.Failed.Path);
                var reason = m.LastSafe ?? CommandSpec.Message("mount", "sourceFailed");
                err.WriteLine("mount: " + (m.Source!.Volatile ? CommandSpec.Message("mount", "refused", ("path", where), ("reason", r.Conflict ? "conflict" : reason)) // dropped below, not pending
                    : r.Conflict ? CommandSpec.Message("mount", "conflict", ("path", where), ("dir", m.Path))
                    : CommandSpec.Message("mount", "failed", ("path", where), ("reason", reason), ("dir", m.Path))));
                todo = [.. r.NotTried];
            }
            if (tried && m.Source!.Volatile)
            {
                // what a write did is only known by listing again; a write that failed was reported above and is dropped
                m.Stuck = [];
                await m.RelistAsync(keep: false).ConfigureAwait(false);
                continue;
            }
            var current = m.Changes();
            m.Stuck = [.. m.Stuck.Where(current.Contains)]; // applied, discarded or changed since: no longer stuck
        }
    }

    // ----- snapshots and recordings -----

    /// <summary>The filesystem (a copy for a snapshot) without what is inside a mount: a snapshot keeps the mount's definition instead.</summary>
    public VirtualFileSystem Outside(VirtualFileSystem copy)
    {
        using var _ = copy.AsRoot();
        foreach (var m in this.Items)
        {
            if (copy.Exists(m.Path, follow: false))
            {
                copy.Delete(m.Path, recursive: true); // a copy's directories are all listed
            }
        }

        return copy;
    }

    /// <summary>Each mount's definition and changes, and (in memory only, never saved) its listing, so restoring the snapshot in
    /// this process needs no source call and keeps the agent's changes.</summary>
    public List<SavedMount> Capture() => [.. this.Items.Select(m => new SavedMount(m.Path, m.Mode, m.Type, m.Id, m.Changes(), [.. m.Held], m.Available ? m.Listing() : null))];

    /// <summary>A snapshot may attach a source the host mounted only where the host mounted it (snapshot paths never repeat or
    /// overlap, so at most once there): a file naming another path is refused before anything changes.</summary>
    public void Check(IReadOnlyList<SavedMount> saved)
    {
        if (this.ReplayAnswers != null)
        {
            return; // a replay's sources are its recorded answers
        }

        foreach (var d in saved)
        {
            if (this.Sources.TryGetValue((d.Type, d.Id), out var s) && !s.Paths.Contains(d.Path))
            {
                throw new InvalidDataException($"{d.Path}: the snapshot attaches {d.Type}:{d.Id} here, but the host mounted {d.Type}:{d.Id} at "
                    + string.Join(", ", s.Paths.Order(StringComparer.Ordinal)) + "; a snapshot can't attach a host's source anywhere else");
            }
        }
    }

    /// <summary>After the files were replaced: the snapshot's mounts with the host's sources and modes. A snapshot taken in this
    /// process brings its listing and changes back as they were; one loaded from a file is listed at the next call, and its
    /// changes wait for the host (AcceptSnapshotChangesAsync), never applied or shown as the agent's on their own.</summary>
    public void Restore(IReadOnlyList<SavedMount> saved)
    {
        this.Check(saved);
        this.Items.Clear();
        foreach (var d in saved)
        {
            var (source, mode) = this.SourceFor(d.Type, d.Id, d.Path, d.Mode);
            var m = new MountPoint(this, d.Path, source, mode) { Type = d.Type, Id = d.Id };
            this.Items.Add(m);
            m.Held = [.. d.Held, .. d.Listing != null && source != null ? [] : d.Changes];
            m.Trusted = this.ReplayAnswers != null; // a replay's sources are its recorded answers: nothing real to protect
            if (source == null)
            {
                m.Unavailable(CommandSpec.Message("mount", "unavailable", ("source", $"{m.Type}:{m.Id}")));
            }
            else if (d.Listing != null)
            {
                m.Build(d.Listing);
                m.Replay(d.Changes);
            }
            else
            {
                m.Unavailable(null);
                m.Stale = true;
            }
        }
    }

    /// <summary>What the mounts hold when a recording starts, as the exchanges a replay's first listing and reads answer from.</summary>
    public List<MountExchange> StartExchanges()
    {
        var output = new List<MountExchange>();
        foreach (var m in this.Items)
        {
            if (!m.Available)
            {
                continue;
            }

            var paths = m.Base.Keys.Order(StringComparer.Ordinal).ToList();
            var kids = paths.Where(p => m.Base[p].Entry.IsDir && m.Base[p].Node is not Dir { Unlisted: not null })
                .ToDictionary(p => p, _ => new List<MountEntry>(), StringComparer.Ordinal);
            foreach (var p in paths)
            {
                if (p != "/" && kids.TryGetValue(VirtualFileSystem.GetParent(p), out var list))
                {
                    list.Add(m.Base[p].Entry);
                }
            }

            foreach (var p in paths)
            {
                var b = m.Base[p];
                if (kids.TryGetValue(p, out var entries))
                {
                    output.Add(new(m.Path, "list", p, Entries: entries));
                }
                else if (b.Digest != null && b.Node is FileNode { Loader: null } f && SHA256.HashData(f.Raw).AsSpan().SequenceEqual(b.Digest))
                {
                    output.Add(new(m.Path, "read", p, Body: f.Raw));
                }
            }
        }
        return output;
    }

    // ----- helpers -----

    internal static string Join(string d, string name) => d == "/" ? "/" + name : d + "/" + name;

    internal static MountCapabilities Needs(MountChangeKind kind) => kind switch
    {
        MountChangeKind.Write => MountCapabilities.Write,
        MountChangeKind.Delete => MountCapabilities.Delete,
        MountChangeKind.Rename => MountCapabilities.Rename,
        _ => MountCapabilities.Mkdir,
    };

    internal static string ModeName(MountMode m) => m switch { MountMode.ReadOnly => "read-only", MountMode.Staged => "staged", _ => "live" };

    internal static MountMode? ParseMode(string? s) => s switch { "read-only" => MountMode.ReadOnly, "staged" => MountMode.Staged, "live" => MountMode.Live, _ => null };

    /// <summary>What the agent may see of a source's error: a <see cref="MountSourceException"/>'s text, else "the source failed".</summary>
    internal static string SafeText(Exception e) => e switch
    {
        MountSourceException m => m.Message is { Length: > 0 } t ? t : CommandSpec.Message("mount", "sourceFailed"),
        SourceFailure f => f.Safe,
        _ => CommandSpec.Message("mount", "sourceFailed"),
    };

    private static bool Recursive(IReadOnlyList<string> argv) =>
        argv.Skip(1).Any(a => a is "--recursive" or "--dereference-recursive" || (a.StartsWith('-') && !a.StartsWith("--") && (a.Contains('r') || a.Contains('R'))));

    /// <summary>An entry a source listed that can be a file: a plain name, sane size and version.</summary>
    internal static bool Valid(MountEntry? e) =>
        e is { Name: { } n, Version: { } v } && n is not ("" or "." or "..") && !n.Contains('/') && !n.Contains('\0')
        && Encoding.UTF8.GetByteCount(n) <= MaxNameBytes && e.Size is null or >= 0 && v.Length <= MaxVersion;

    internal static HashSet<Node> Ids(Dir root)
    {
        var output = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            output.Add(n);
            if (n is Dir d)
            {
                foreach (var c in d.Children.Values)
                {
                    stack.Push(c);
                }
            }
        }
        return output;
    }

    internal static IEnumerable<(Node Node, string Path)> WalkPaths(Dir d, string path)
    {
        foreach (var (name, n) in d.Children)
        {
            var p = Join(path, name);
            yield return (n, p);
            if (n is Dir sub)
            {
                foreach (var x in WalkPaths(sub, p))
                {
                    yield return x;
                }
            }
        }
    }

    /// <summary>A directory and every directory below it, breadth first.</summary>
    internal static List<Dir> DirsUnder(Dir d)
    {
        var output = new List<Dir>();
        var queue = new Queue<Dir>();
        queue.Enqueue(d);
        while (queue.Count > 0)
        {
            var n = queue.Dequeue();
            output.Add(n);
            foreach (var c in n.Children.Values)
            {
                if (c is Dir sub)
                {
                    queue.Enqueue(sub);
                }
            }
        }
        return output;
    }

    /// <summary>Empties a directory (the caller is root), whatever is listed or not in it.</summary>
    internal static void DropChildren(VirtualFileSystem fs, string path)
    {
        var n = fs.Find(path, follow: false);
        if (n is Dir d)
        {
            d.Unlisted = null;
            foreach (var name in d.Children.Keys.ToList())
            {
                if (d.Children[name] is Dir child)
                {
                    foreach (var sub in DirsUnder(child))
                    {
                        sub.Unlisted = null;
                    }
                }

                fs.Delete(Join(path, name), recursive: true);
            }
        }
        else if (n != null)
        {
            fs.Delete(path, recursive: true);
        }
    }

    private static readonly UTF8Encoding s_strict = new(false, throwOnInvalidBytes: true);

    /// <summary>Puts fetched content into a placeholder without marking it changed by the agent.</summary>
    internal static void Fill(VirtualFileSystem fs, FileNode node, byte[] data)
    {
        try { node.Content = s_strict.GetString(data); node.Data = null; }
        catch (DecoderFallbackException) { node.Content = ""; node.Data = data; }
        node.Size = data.Length;
        node.Loader = null;
        node.ReportedSize = null;
        fs.UsedBytes += data.Length;
    }

    internal static void Store(VirtualFileSystem fs, string path, byte[] data)
    {
        string text;
        try { text = s_strict.GetString(data); }
        catch (DecoderFallbackException) { fs.WriteAllBytes(path, data); return; }
        fs.WriteAllText(path, text);
    }
}

/// <summary>Answers a replay's questions from the recorded exchanges of one mount, never the real source.</summary>
internal sealed class ReplaySource : IMountSource
{
    private readonly Dictionary<(string Op, string Path, string? To), List<MountExchange>> _answers = [];

    public ReplaySource(IEnumerable<MountExchange> exchanges, string mount, string type, string id)
    {
        this.Type = type;
        this.Id = id;
        foreach (var x in exchanges)
        {
            if (x.Mount != mount)
            {
                continue;
            }

            if (!this._answers.TryGetValue((x.Op, x.Path, x.To), out var q))
            {
                this._answers[(x.Op, x.Path, x.To)] = q = [];
            }

            q.Add(x);
        }
    }

    public string Type { get; }
    public string Id { get; }
    public MountCapabilities Capabilities => MountCapabilities.Write | MountCapabilities.Delete | MountCapabilities.Rename | MountCapabilities.Mkdir;

    private MountExchange Answer(string op, string path, string? to = null)
    {
        lock (this._answers)
        {
            if (!this._answers.TryGetValue((op, path, to), out var q) || q.Count == 0)
            {
                throw new MountSourceException(CommandSpec.Message("mount", "replay", ("op", op), ("path", path)));
            }

            var x = q[0];
            if (q.Count > 1)
            {
                q.RemoveAt(0); // the last answer repeats
            }

            if (x.Conflict)
            {
                throw new MountConflictException(x.Error ?? "conflict");
            }

            if (x.Error != null)
            {
                throw new MountSourceException(x.Error);
            }

            return x;
        }
    }

    public Task<IReadOnlyList<MountEntry>> ListAsync(string path, int maxEntries, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MountEntry>>([.. this.Answer("list", path).Entries ?? []]);
    public Task<MountEntry?> StatAsync(string path, CancellationToken cancellationToken) => Task.FromResult(this.Answer("stat", path).Entry);
    public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken) => Task.FromResult(this.Answer("read", path).Body ?? []);
    public Task<string> WriteAsync(string path, byte[] data, string? expectedVersion, CancellationToken cancellationToken) => Task.FromResult(this.Answer("write", path).Version ?? "");
    public Task DeleteAsync(string path, string? expectedVersion, CancellationToken cancellationToken) { this.Answer("delete", path); return Task.CompletedTask; }
    public Task<string?> RenameAsync(string path, string to, string? expectedVersion, CancellationToken cancellationToken) => Task.FromResult(this.Answer("rename", path, to).Version);
    public Task<string?> MkdirAsync(string path, CancellationToken cancellationToken) => Task.FromResult(this.Answer("mkdir", path).Version);
}
