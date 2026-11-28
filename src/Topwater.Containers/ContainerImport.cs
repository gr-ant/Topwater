// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static Topwater.Containers.ContainerExport;

namespace Topwater.Containers;

/// <summary>
/// Provides options for <see cref="ContainerImport"/>.
/// </summary>
public sealed class ContainerImportOptions
{
    /// <summary>
    /// Gets the paths imported whole, with everything below them, on top of what the container changed; for example
    /// <c>/etc</c>, <c>/var/log</c> or <c>/app</c>.
    /// </summary>
    public IReadOnlyList<string> Paths { get; init; } = [];
    /// <summary>
    /// Gets a value indicating whether real executables (ELF files) are imported as inert files.
    /// </summary>
    /// <remarks>
    /// This is off by default: Topwater can't run them, and they make up most of a filesystem's bytes.
    /// </remarks>
    public bool IncludeBinaries { get; init; }
    /// <summary>
    /// Gets a value indicating whether, for an image Topwater exported, the shell session (functions, aliases, options and
    /// variables) is re-created by running its session script inside the new simulated shell.
    /// </summary>
    /// <remarks>
    /// This is on by default.
    /// </remarks>
    public bool RestoreSession { get; init; } = true;
    /// <summary>
    /// Gets the limits (<see cref="ShellOptions.MaxFileSystemBytes"/>, <see cref="ShellOptions.MaxStringBytes"/>,
    /// <see cref="ShellOptions.MaxExtractEntries"/> and the rest) and the host name of the new machine.
    /// </summary>
    /// <remarks>
    /// The user comes from the container, not from these options.
    /// </remarks>
    public ShellOptions? Limits { get; init; }
}

/// <summary>
/// Represents what <c>docker inspect</c> reports about a container or image.
/// </summary>
/// <param name="User">The user, from <c>Config.User</c>.</param>
/// <param name="WorkingDir">The working directory, from <c>Config.WorkingDir</c>.</param>
/// <param name="Env">The environment, from <c>Config.Env</c>, as <c>NAME=value</c> entries.</param>
public sealed record ContainerConfig(string? User = null, string? WorkingDir = null, IReadOnlyList<string>? Env = null);

/// <summary>
/// Represents the result of an import: the imported machine and the report of what didn't come over.
/// </summary>
/// <param name="Snapshot">The imported machine.</param>
/// <param name="Report">The report of what didn't come over.</param>
public sealed record ContainerImportResult(ShellSnapshot Snapshot, ContainerReport Report);

/// <summary>
/// Turns a container into a snapshot.
/// </summary>
/// <remarks>
/// <para>
/// The container's content is untrusted, like a snapshot file: paths must be canonical, the import is bounded by
/// <see cref="ShellOptions.MaxFileSystemBytes"/>, <see cref="ShellOptions.MaxStringBytes"/> and
/// <see cref="ShellOptions.MaxExtractEntries"/>, and nothing is written to disk.
/// </para>
/// <para>
/// These are host APIs only.
/// </para>
/// </remarks>
public static class ContainerImport
{
    /// <summary>
    /// Imports a container, running or stopped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The import takes what the container changed relative to its image (<c>docker diff</c>), plus
    /// <see cref="ContainerImportOptions.Paths"/>, plus, for an image Topwater exported, the files that export put there.
    /// They are layered onto a fresh Topwater machine, so the simulated programs still work.
    /// </para>
    /// <para>
    /// The user, environment and working directory come from <c>docker inspect</c>.
    /// </para>
    /// </remarks>
    /// <param name="container">The name or ID of the container.</param>
    /// <param name="options">The import options, or <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The imported machine and the report of what didn't come over.</returns>
    /// <exception cref="ContainerException">A docker command failed.</exception>
    /// <exception cref="InvalidDataException">The container's archive is malformed or over a limit.</exception>
    /// <exception cref="OperationCanceledException">The <paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<ContainerImportResult> FromContainerAsync(string container, ContainerImportOptions? options = null, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => FromContainerCoreAsync(container, options, cancellationToken));

    private static async Task<ContainerImportResult> FromContainerCoreAsync(string container, ContainerImportOptions? options, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(await Docker.RunAsync(["container", "inspect", container], cancellationToken: cancellationToken).ConfigureAwait(false));
        var c = doc.RootElement[0].GetProperty("Config");
        string? Str(string name) => c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var env = c.TryGetProperty("Env", out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
        var config = new ContainerConfig(Str("User"), Str("WorkingDir"), env);

        var changes = (await Docker.RunAsync(["container", "diff", container], cancellationToken: cancellationToken).ConfigureAwait(false)).Split('\n').ToList();
        changes.AddRange(await TopwaterPathsAsync(container, (options?.Limits ?? new()).MaxStringBytes, cancellationToken).ConfigureAwait(false));

        var importer = new Importer(config, changes, options ?? new());
        await Docker.RunAsync(["container", "export", container], readStdout: s => importer.ReadAsync(s, cancellationToken), cancellationToken: cancellationToken).ConfigureAwait(false);
        return await importer.FinishAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Imports an image.
    /// </summary>
    /// <remarks>
    /// A container is created from the image (but never started), imported with <see cref="FromContainerAsync"/>, and then
    /// removed.
    /// </remarks>
    /// <param name="image">The name or ID of the image.</param>
    /// <param name="options">The import options, or <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The imported machine and the report of what didn't come over.</returns>
    /// <exception cref="ContainerException">A docker command failed.</exception>
    /// <exception cref="InvalidDataException">The image's archive is malformed or over a limit.</exception>
    /// <exception cref="OperationCanceledException">The <paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<ContainerImportResult> FromImageAsync(string image, ContainerImportOptions? options = null, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => FromImageCoreAsync(image, options, cancellationToken));

    private static async Task<ContainerImportResult> FromImageCoreAsync(string image, ContainerImportOptions? options, CancellationToken cancellationToken)
    {
        var id = (await Docker.RunAsync(["create", image, "true"], cancellationToken: cancellationToken).ConfigureAwait(false)).Trim();
        try { return await FromContainerAsync(id, options, cancellationToken).ConfigureAwait(false); }
        finally
        {
            try { await Docker.RunAsync(["rm", "-f", id]).ConfigureAwait(false); } catch (ContainerException) { } // Don't hide the import's own error.
        }
    }

    /// <summary>
    /// Imports a root filesystem from a tar archive, without starting any process.
    /// </summary>
    /// <remarks>
    /// This is the process-free core of an import. Only changed paths and <see cref="ContainerImportOptions.Paths"/> are
    /// imported.
    /// </remarks>
    /// <param name="rootfs">The root filesystem as a tar archive, as <c>docker export</c> writes it.</param>
    /// <param name="config">The container's configuration.</param>
    /// <param name="changes">
    /// The container's changes as <c>docker diff</c> prints them (<c>A /path</c>, <c>C /path</c>, <c>D /path</c>), or
    /// <see langword="null"/> for none.
    /// </param>
    /// <param name="options">The import options, or <see langword="null"/> for the defaults.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The imported machine and the report of what didn't come over.</returns>
    /// <exception cref="InvalidDataException">The archive is malformed or over a limit.</exception>
    /// <exception cref="OperationCanceledException">The <paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<ContainerImportResult> FromTarAsync(Stream rootfs, ContainerConfig config, IEnumerable<string>? changes = null,
        ContainerImportOptions? options = null, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => FromTarCoreAsync(rootfs, config, changes, options, cancellationToken));

    private static async Task<ContainerImportResult> FromTarCoreAsync(Stream rootfs, ContainerConfig config, IEnumerable<string>? changes, ContainerImportOptions? options, CancellationToken cancellationToken)
    {
        var importer = new Importer(config, changes ?? [], options ?? new());
        await importer.ReadAsync(rootfs, cancellationToken).ConfigureAwait(false);
        return await importer.FinishAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the paths a Topwater export wrote or deleted, in docker diff's format, or nothing for other images. These paths
    /// are in the image, so they don't show up in the container's diff.
    /// </summary>
    private static async Task<List<string>> TopwaterPathsAsync(string container, long max, CancellationToken ct)
    {
        var lines = new List<string>();
        try
        {
            await Docker.RunAsync(["container", "cp", container + ":" + PathsPath, "-"], readStdout: async s =>
            {
                s = new TarHeaderGuard(s);
                using var tar = new TarReader(s);
                if (await tar.GetNextEntryAsync(cancellationToken: ct).ConfigureAwait(false) is { EntryType: TarEntryType.RegularFile or TarEntryType.V7RegularFile, DataStream: { } data } entry && entry.Length <= max)
                {
                    lines.AddRange(PathsLines(await new StreamReader(data).ReadToEndAsync(ct).ConfigureAwait(false)));
                }

                await s.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
            }, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (ContainerException) { } // It isn't a Topwater image.
        return lines;
    }

    /// <summary>
    /// Splits <c>/etc/topwater/paths</c> into entries: they are NUL-terminated, or one per line in an image made before that.
    /// </summary>
    private static string[] PathsLines(string text) => text.Split(text.Contains('\0') ? '\0' : '\n');

    private static readonly Regex s_userName = new(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,31}\z");
    private static readonly Regex s_varName = new(@"^[A-Za-z_][A-Za-z0-9_]*\z");

    /// <summary>
    /// The most bytes that one tar metadata entry (a PAX extended header, or a GNU long name or long link) may hold.
    /// </summary>
    public const int MaxTarHeaderBytes = 1 << 20;

    /// <summary>
    /// Passes a tar archive through, following its headers block by block as <see cref="TarReader"/> does (including a PAX
    /// <c>size</c>), and refuses a metadata entry larger than <see cref="MaxTarHeaderBytes"/> before
    /// <see cref="TarReader"/> reads it, because <see cref="TarReader"/> holds a whole one in memory.
    /// </summary>
    private sealed class TarHeaderGuard(Stream inner) : Stream
    {
        private readonly byte[] _header = new byte[512];
        private readonly MemoryStream _pax = new();
        private long _pos, _next, _paxEnd, _paxSize = -1;
        private int _zeros;

        public override int Read(byte[] buffer, int offset, int count) => this.Inspect(buffer.AsSpan(offset, inner.Read(buffer, offset, count)));
        public override int Read(Span<byte> buffer) => this.Inspect(buffer[..inner.Read(buffer)]);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => this.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int n = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
            return this.Inspect(buffer.Span[..n]);
        }

        private int Inspect(ReadOnlySpan<byte> data)
        {
            int n = data.Length;
            while (data.Length > 0 && this._zeros < 2)
            {
                if (this._pos < this._next)
                {
                    int skip = (int)Math.Min(data.Length, this._next - this._pos);
                    if (this._pos < this._paxEnd)
                    {
                        this._pax.Write(data[..(int)Math.Min(skip, this._paxEnd - this._pos)]);
                    }

                    this._pos += skip;
                    data = data[skip..];
                    continue;
                }
                int at = (int)(this._pos - this._next), take = Math.Min(512 - at, data.Length);
                data[..take].CopyTo(this._header.AsSpan(at));
                this._pos += take;
                data = data[take..];
                if (at + take == 512)
                {
                    this.Header();
                }
            }
            return n;
        }

        private void Header()
        {
            if (this._header.All(b => b == 0)) { this._zeros++; this._next += 512; return; }
            this._zeros = 0;
            if (this._paxEnd > 0) { this._paxSize = this.PaxSize(); this._paxEnd = 0; this._pax.SetLength(0); }
            char type = (char)this._header[156];
            long size = this.Size();
            if (type is 'x' or 'g' or 'L' or 'K')
            {
                if (size > MaxTarHeaderBytes)
                {
                    throw new InvalidDataException($"a tar {(type is 'x' or 'g' ? "extended header" : "long name")} of {size} bytes, larger than {MaxTarHeaderBytes} bytes");
                }

                if (type == 'x')
                {
                    this._paxEnd = this._next + 512 + size;
                }
            }
            else
            {
                if (this._paxSize >= 0)
                {
                    size = this._paxSize; // A PAX size applies only to the entry right after it.
                }

                this._paxSize = -1;
            }
            this._next += 512 + (size + 511) / 512 * 512;
        }

        // Reads the header's size field: octal digits between NULs and spaces, or base-256 when its first bit is set.
        private long Size()
        {
            var f = this._header.AsSpan(124, 12);
            if ((f[0] & 0x80) != 0)
            {
                if (f[0] != 0x80 || f[1] != 0 || f[2] != 0 || f[3] != 0)
                {
                    throw new InvalidDataException("a tar entry size out of range");
                }

                long v = 0;
                foreach (var b in f[4..])
                {
                    v = v << 8 | b;
                }

                return v;
            }
            var digits = f.Trim((ReadOnlySpan<byte>)[0, (byte)' ']);
            long size = 0;
            foreach (var b in digits)
            {
                size = b is >= (byte)'0' and <= (byte)'7' ? size * 8 + (b - '0') : throw new InvalidDataException("a tar entry size is not octal");
            }

            return size;
        }

        // Reads a PAX header's "size" record, which TarReader takes as the next entry's length; returns -1 when there is none.
        private long PaxSize()
        {
            long found = -1;
            foreach (var record in Encoding.UTF8.GetString(this._pax.GetBuffer(), 0, (int)this._pax.Length).Split('\n'))
            {
                if (record.IndexOf(' ') is var sp and > 0 && record[(sp + 1)..].StartsWith("size=", StringComparison.Ordinal))
                {
                    found = long.TryParse(record[(sp + 6)..], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : throw new InvalidDataException("a tar extended header holds a bad size");
                }
            }

            return found;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Item(bool isDirectory, int mode, int uid, DateTime mtime, byte[]? data)
    {
        public bool IsDirectory = isDirectory;
        public int Mode = mode, Uid = uid;
        public DateTime Mtime = mtime;
        public byte[]? Data = data;
        public string? LinkTarget; // For a symbolic link, the path it holds.
    }

    private sealed class Importer
    {
        private readonly ContainerConfig _config;
        private readonly ContainerImportOptions _o;
        private readonly ShellOptions _limits;
        private readonly ContainerReport _report = new();
        private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
        private readonly List<string> _deleted = [], _prefixes = [];
        private readonly Dictionary<string, Item> _items = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _captured = new(StringComparer.Ordinal); // The /etc/passwd file, the session script and the histories.
        private long _bytes;
        private int _count;

        public Importer(ContainerConfig config, IEnumerable<string> changes, ContainerImportOptions options)
        {
            this._config = config;
            this._o = options;
            this._limits = options.Limits ?? new ShellOptions();
            foreach (var line in changes)
            {
                if (line.Length < 3 || line[1] != ' ' || line[2] != '/')
                {
                    continue;
                }

                var path = line[2..].TrimEnd('\r');
                if (line[0] == 'D')
                {
                    this._deleted.Add(path);
                }
                else
                {
                    this._changed.Add(path);
                }
            }
            foreach (var p in options.Paths)
            {
                this._prefixes.Add(VirtualFileSystem.Normalize("/", p));
            }
        }

        private bool Selected(string path) => this._changed.Contains(path) || this._prefixes.Any(p => p == "/" || Under(path, p));

        private static string Canonical(string name)
        {
            var n = name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name;
            if (n.EndsWith('/'))
            {
                n = n[..^1];
            }

            var path = "/" + n;
            if (path.Length > 4096 || path.Contains('\0') || VirtualFileSystem.Normalize("/", path) != path)
            {
                throw new InvalidDataException($"not a canonical path in the container's filesystem: {JsonSerializer.Serialize(name)}");
            }

            return path;
        }

        private static bool Captured(string path) =>
            path is "/etc/passwd" or SessionPath || path.EndsWith("/.bash_history", StringComparison.Ordinal) && (path == "/root/.bash_history" || VirtualFileSystem.GetParent(VirtualFileSystem.GetParent(path)) == "/home");

        public async Task ReadAsync(Stream stream, CancellationToken ct)
        {
            // Leave an empty seekable stream as it is: TarReader reads it as an empty archive only when it can see its length.
            if (!stream.CanSeek || stream.Length > stream.Position)
            {
                stream = new TarHeaderGuard(stream);
            }

            try
            {
                using var tar = new TarReader(stream);
                while (await tar.GetNextEntryAsync(cancellationToken: ct).ConfigureAwait(false) is { } e)
                {
                    await this.EntryAsync(e, ct).ConfigureAwait(false);
                    // Read what's left ourselves: TarReader can lose its place when it skips unread data on a forward-only stream.
                    if (e.DataStream != null)
                    {
                        await e.DataStream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
                    }
                }
                await stream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false); // Drain the end-of-archive padding, so docker isn't left blocked writing it.
            }
            catch (Exception ex) when (ex is not (InvalidDataException or OperationCanceledException or ContainerException))
            {
                throw new InvalidDataException("not a valid container filesystem archive: " + ex.Message, ex);
            }
        }

        private async Task EntryAsync(TarEntry e, CancellationToken ct)
        {
            var path = Canonical(e.Name);
            bool file = e.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile;
            bool selected = path != "/" && this.Selected(path);
            byte[]? data = null;
            bool captured = file && Captured(path) && e.Length <= this._limits.MaxStringBytes;
            if (captured) // Held whether imported or not (every /home/*/.bash_history), so it's counted either way.
            {
                this.AddBytes(e.Length);
                this._captured[path] = data = await ReadAsync(e, e.Length, ct).ConfigureAwait(false);
            }
            if (!selected)
            {
                return;
            }

            if (++this._count > this._limits.MaxExtractEntries)
            {
                throw new InvalidDataException($"more than {this._limits.MaxExtractEntries} entries to import (MaxExtractEntries)");
            }

            if (Under(path, "/etc/topwater"))
            {
                return; // These are a Topwater export's own files.
            }

            if (Simulated.Any(s => Under(path, s)) || DockerManaged.Contains(path))
            {
                this._report.Skip(path, "Topwater simulates it, or docker writes it at run time; kept Topwater's");
                return;
            }
            var mode = (int)e.Mode & 0xFFF;
            var mtime = e.ModificationTime.UtcDateTime;
            switch (e.EntryType)
            {
                case TarEntryType.Directory:
                    this._items[path] = new Item(true, mode, e.Uid, mtime, null);
                    break;
                case var _ when file:
                    if (!captured)
                    {
                        this.AddBytes(e.Length);
                        data = await ReadAsync(e, e.Length, ct).ConfigureAwait(false);
                    }
                    if (!this._o.IncludeBinaries && data!.AsSpan().StartsWith("\u007fELF"u8))
                    {
                        this._report.Skip(path, "an ELF executable; Topwater can't run it (see IncludeBinaries)");
                        if (!captured)
                        {
                            this._bytes -= e.Length;
                        }

                        break;
                    }
                    this._items[path] = new Item(false, mode, e.Uid, mtime, data);
                    break;
                case TarEntryType.SymbolicLink:
                    // Keep it as the link it is: it is only a path, resolved inside the machine with the agent's permissions.
                    if (e.LinkName is not { Length: > 0 and <= 4096 })
                    {
                        this._report.Skip(path, "a symbolic link with an empty or overlong target");
                    }
                    else
                    {
                        this._items[path] = new Item(false, 0x1FF, e.Uid, mtime, []) { LinkTarget = e.LinkName };
                    }

                    break;
                case TarEntryType.HardLink:
                    this._links[path] = Canonical(e.LinkName);
                    break;
                default:
                    this._report.Skip(path, $"a {e.EntryType} entry, not a file or directory");
                    break;
            }
        }

        private void AddBytes(long n)
        {
            if ((this._bytes += n) > this._limits.MaxFileSystemBytes)
            {
                throw new InvalidDataException($"the files to import hold more than {this._limits.MaxFileSystemBytes} bytes (MaxFileSystemBytes)");
            }
        }

        /// <summary>
        /// Reads an entry's data, never more than its header claims.
        /// </summary>
        private static async Task<byte[]> ReadAsync(TarEntry e, long length, CancellationToken ct)
        {
            if (e.DataStream == null || length == 0)
            {
                return [];
            }

            var data = new byte[length];
            await e.DataStream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
            return data;
        }

        public async Task<ContainerImportResult> FinishAsync()
        {
            this.ResolveLinks();

            // Name the owners from the container's own /etc/passwd.
            var accounts = Account.ParsePasswd(this._captured.TryGetValue("/etc/passwd", out var pw) ? Encoding.UTF8.GetString(pw) : null);
            string Owner(int uid) => accounts.FirstOrDefault(a => a.Uid == uid)?.Name is { } n && s_userName.IsMatch(n) ? n : uid == 0 ? "root" : uid.ToString();

            var user = (this._config.User ?? "").Split(':')[0];
            if (user.Length == 0)
            {
                user = "root";
            }
            else if (int.TryParse(user, System.Globalization.NumberStyles.None, null, out var uid))
            {
                user = Owner(uid);
            }

            if (!s_userName.IsMatch(user))
            {
                this._report.Skip("user " + JsonSerializer.Serialize(user), "not a valid user name; imported as root");
                user = "root";
            }
            var home = accounts.FirstOrDefault(a => a.Name == user)?.Home ?? "/home/" + user;
            var hostname = this._limits.Hostname;
            var machine = SnapshotData.Default(user, hostname);
            var fs = machine.Files;

            foreach (var path in this._deleted)
            {
                if (this._items.ContainsKey(path) || !fs.TryGetValue(path, out var f))
                {
                    continue;
                }

                if (Simulated.Any(s => Under(path, s)) || IsStub(f) || AccountFiles.Contains(path) || DockerManaged.Contains(path))
                {
                    this._report.Skip(path, "deleted in the container, but Topwater's machine needs it");
                }
                else { machine.RemoveTree(path); this._report._deleted.Add(path); }
            }

            var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            foreach (var (path, item) in this._items.OrderBy(i => i.Key, StringComparer.Ordinal))
            {
                // A crafted archive can hold entries below a symbolic link, which a real filesystem can't.
                var p = VirtualFileSystem.GetParent(path);
                while (p != "/" && fs.GetValueOrDefault(p)?.LinkTarget == null)
                {
                    p = VirtualFileSystem.GetParent(p);
                }

                if (p != "/") { this._report.Skip(path, $"below {p}, a symbolic link"); continue; }
                this.Ensure(machine, VirtualFileSystem.GetParent(path));
                if (fs.TryGetValue(path, out var old) && (old.IsDirectory != item.IsDirectory || item.LinkTarget != null))
                {
                    machine.RemoveTree(path);
                }

                bool binary = false;
                if (!item.IsDirectory && item.LinkTarget == null)
                {
                    try { strict.GetString(item.Data!); } catch (DecoderFallbackException) { binary = true; }
                }

                fs[path] = new FileItem(path, item.IsDirectory, item.Mode, Owner(item.Uid), item.Mtime, item.Data, binary, LinkTarget: item.LinkTarget);
                this._report._carried.Add(path);
            }

            // For an image Topwater exported, undo the export's additions and take the history back.
            bool topwater = this._captured.TryGetValue(SessionPath, out var session);
            var bashrc = home + "/.bashrc";
            if (topwater && machine.Text(bashrc) is { } rc && rc.LastIndexOf(BashrcHook, StringComparison.Ordinal) is var at and >= 0)
            {
                fs[bashrc] = fs[bashrc] with { Data = Encoding.UTF8.GetBytes(rc.Remove(at, BashrcHook.Length)) };
            }

            var history = this._captured.TryGetValue(home + "/.bash_history", out var h) ? History(Encoding.UTF8.GetString(h)) : [];
            if (topwater && fs.Remove(home + "/.bash_history"))
            {
                this._report._carried.Remove(home + "/.bash_history");
            }

            foreach (var kv in this._config.Env ?? [])
            {
                var eq = kv.IndexOf('=');
                var name = eq > 0 ? kv[..eq] : kv;
                if (eq > 0 && s_varName.IsMatch(name) && !ManagedVariables.Contains(name))
                {
                    machine.SetExported(name, kv[(eq + 1)..]);
                }
                else
                {
                    this._report.Skip("environment " + JsonSerializer.Serialize(name), "not a variable a shell can hold");
                }
            }

            if (this._config.WorkingDir?.Length > 4096)
            {
                throw new InvalidDataException("the working directory is longer than 4096 characters");
            }

            var cwd = string.IsNullOrEmpty(this._config.WorkingDir) ? "/" : VirtualFileSystem.Normalize("/", this._config.WorkingDir);
            this.Ensure(machine, cwd);
            machine.SetExported("PWD", cwd);
            machine.Manifest["cwd"] = cwd;
            machine.Manifest["history"] = new System.Text.Json.Nodes.JsonArray(history.Select(x => (System.Text.Json.Nodes.JsonNode?)x).ToArray());
            var options = new ShellOptions
            {
                User = user, Hostname = hostname, MaxLoopIterations = this._limits.MaxLoopIterations, MaxExtractBytes = this._limits.MaxExtractBytes,
                MaxExtractEntries = this._limits.MaxExtractEntries, MaxCallDuration = this._limits.MaxCallDuration, MaxFileSystemBytes = this._limits.MaxFileSystemBytes,
                MaxStringBytes = this._limits.MaxStringBytes,
            };
            var snapshot = machine.ToSnapshot(options);

            if (topwater && this._o.RestoreSession)
            {
                // The session script runs in the simulated shell, like any agent command, so the container's content never
                // reaches the host.
                var shell = new Shell(options);
                shell.Restore(snapshot);
                var r = await shell.RunAsync(Encoding.UTF8.GetString(session!)).ConfigureAwait(false);
                if (r.ExitCode != 0)
                {
                    this._report.Skip(SessionPath, $"the session script ended with exit code {r.ExitCode}: {r.Stderr.Trim()}");
                }

                var after = SnapshotData.Read(shell.Snapshot());
                after.Manifest["history"] = machine.Manifest["history"]!.DeepClone();
                after.Manifest["cwd"] = cwd;
                foreach (var k in new[] { "lastExitCode", "lastArg", "pipeStatus" })
                {
                    after.Manifest.Remove(k);
                }

                snapshot = after.ToSnapshot(options);
            }
            this._report.Skip("file groups", "Topwater files have an owner but no group; the container's gids are dropped");
            return new ContainerImportResult(snapshot, this._report);
        }

        /// <summary>
        /// Makes <paramref name="dir"/> and its parents directories, replacing any files in the way.
        /// </summary>
        private void Ensure(SnapshotData machine, string dir)
        {
            if (dir == "/")
            {
                return;
            }

            this.Ensure(machine, VirtualFileSystem.GetParent(dir));
            if (machine.Files.TryGetValue(dir, out var f))
            {
                if (f.IsDirectory)
                {
                    return;
                }

                this._report.Skip(dir, "a file in Topwater's machine, a directory in the container; replaced");
                machine.Files.Remove(dir);
            }
            machine.Files[dir] = new FileItem(dir, true, 0x1ED, "root", DateTime.UtcNow);
        }

        /// <summary>
        /// Turns each hard link whose target was imported into a copy of that target (a file or a symbolic link), and skips
        /// the others.
        /// </summary>
        private void ResolveLinks()
        {
            foreach (var (link, target) in this._links)
            {
                var t = target;
                for (int hop = 0; hop < 8 && this._links.TryGetValue(t, out var next); hop++)
                {
                    t = next;
                }

                if (!this._items.TryGetValue(t, out var item) || item.IsDirectory)
                {
                    this._report.Skip(link, $"a hard link to {target}, which wasn't imported");
                    continue;
                }
                this._items[link] = item;
            }
        }

        /// <summary>
        /// Parses a .bash_history: one command per line or, when it has timestamps (<c>#1700000000</c>), one entry per
        /// timestamp.
        /// </summary>
        private static List<string> History(string text)
        {
            var lines = text.Split('\n');
            if (lines.Length > 0 && lines[^1].Length == 0)
            {
                lines = lines[..^1];
            }

            var list = new List<string>();
            bool stamped = false;
            foreach (var line in lines)
            {
                if (line.Length > 1 && line[0] == '#' && line[1..].All(char.IsAsciiDigit)) { stamped = true; list.Add(""); continue; }
                if (stamped && list.Count > 0)
                {
                    list[^1] = list[^1].Length == 0 ? line : list[^1] + "\n" + line;
                }
                else
                {
                    list.Add(line);
                }
            }
            return list.Where(e => e.Length > 0).ToList();
        }
    }
}
