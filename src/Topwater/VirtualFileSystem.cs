// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;

namespace Topwater;

/// <summary>
/// The exception that commands and the file system throw. The shell reports it as "cmd: message" on standard error and
/// ends the command with the given exit code.
/// </summary>
/// <param name="message">The message, without the command name.</param>
/// <param name="exitCode">The exit status the command ends with.</param>
public class ShellException(string message, int exitCode = 1) : Exception(message)
{
    /// <summary>
    /// Gets the exit status the command ends with.
    /// </summary>
    public int ExitCode { get; } = exitCode;
}

/// <summary>
/// The exception for a bad command line. It is printed with GNU's "Try 'cmd --help'" hint, and the command exits with 1, or
/// with 2 for ls, grep, sort and diff.
/// </summary>
/// <param name="message">The message, without the command name.</param>
public sealed class UsageException(string message) : ShellException(message, 1);

/// <summary>
/// The status of a file, directory or symbolic link, as <c>stat</c> reports it.
/// </summary>
/// <param name="IsDirectory">Whether the entry is a directory.</param>
/// <param name="Size">The size in bytes.</param>
/// <param name="Modified">The modification time.</param>
/// <param name="Mode">The Unix permission bits, for example 0x1ED (0755).</param>
/// <param name="Owner">The name of the owning user.</param>
/// <param name="Links">
/// The number of hard links: 1 for a file (more after <c>ln</c>), and for a directory 2 plus one per subdirectory, as on ext4.
/// </param>
/// <param name="LinkTarget">
/// For a symbolic link (from a stat that didn't follow it), the path the link holds; <see cref="Size"/> is then that path's
/// length in bytes.
/// </param>
public readonly record struct FileStat(bool IsDirectory, long Size, DateTime Modified, int Mode, string Owner, int Links = 1, string? LinkTarget = null)
{
    /// <summary>
    /// Gets a value indicating whether this is a symbolic link (from a stat that did not follow it).
    /// </summary>
    public bool IsSymlink => this.LinkTarget != null;

    /// <summary>
    /// Gets the 512-byte blocks in use, as <c>stat %b</c> and <c>ls -s</c> count them, in whole 4 KiB file system blocks.
    /// </summary>
    public long Blocks => this.IsSymlink ? 0 : (this.Size + 4095) / 4096 * 8; // A short link lives in its inode, so it uses no blocks.
}

/// <summary>
/// An in-memory, Unix-style file system with owners and permission bits. All paths are absolute or resolved against "/".
/// </summary>
/// <remarks>
/// <para>
/// Calls from your app are unrestricted (root). While the shell runs the agent's commands it sets <see cref="RunAs"/>, so
/// the agent is an ordinary user and can't write to root-owned places such as /etc or /usr/bin.
/// </para>
/// <para>
/// Apps can "mount" data for the agent by writing files, for example <c>fs.WriteAllText("/data/orders.json", json)</c>. New
/// files belong to the owner of the directory they're created in.
/// </para>
/// <para>
/// Binary files (<see cref="WriteAllBytes"/>, <see cref="AddDocument(string, byte[], bool)"/>) keep their exact bytes; the
/// text API reads them as lossy UTF-8.
/// </para>
/// <para>
/// shortcut: there are no groups and no locking; add them if group permissions or concurrent shells are needed.
/// </para>
/// </remarks>
public sealed class VirtualFileSystem
{
    internal abstract class Node
    {
        private DateTime _modified = DateTime.UtcNow;
        private string _owner = "root";
        private int _mode, _nlink = 1;
        public DateTime Modified { get => this._modified; set { this._modified = value; this.Touch(); } }
        public string Owner { get => this._owner; set { this._owner = value; this.Touch(); } }
        public int Mode { get => this._mode; set { this._mode = value; this.Touch(); } }
        public int Nlink { get => this._nlink; set { this._nlink = value; this.Touch(); } } // The number of names (hard links) this file or link has; unused for directories.
        /// <summary>
        /// When this node (or a directory's list of names) last changed, measured on <see cref="s_changeClock"/>.
        /// </summary>
        public long Changed = Interlocked.Increment(ref s_changeClock);
        public void Touch() => this.Changed = Interlocked.Increment(ref s_changeClock);
        /// <summary>
        /// The information-flow label (Labels.cs): of a file's content, or of a directory's list of names.
        /// </summary>
        public byte Label;
    }
    /// <summary>
    /// Counts changes to the nodes of every file system, so a <see cref="ChangeTracker"/> visits only what changed since it last
    /// looked.
    /// </summary>
    private static long s_changeClock;
    internal sealed class Dir : Node
    {
        public readonly Names Children;
        public long Listed = Interlocked.Increment(ref s_changeClock); // When a name was last added, removed or replaced.
        /// <summary>
        /// For a mounted directory that is not listed yet (see Mounts.cs), the callback run when the directory is looked into. It
        /// notes the directory and returns why it can't be listed yet.
        /// </summary>
        public Func<Dir, string>? Unlisted;
        public Dir() => this.Children = new(this);
    }
    /// <summary>
    /// A directory's names. Adding, removing or replacing one marks the directory's list as changed.
    /// </summary>
    internal sealed class Names(Dir owner) : SortedDictionary<string, Node>(StringComparer.Ordinal)
    {
        public new Node this[string name] { get => base[name]; set { base[name] = value; this.Mark(); } }
        public new void Add(string name, Node node) { base.Add(name, node); this.Mark(); }
        public bool TryAdd(string name, Node node) { if (this.ContainsKey(name)) { return false; } this.Add(name, node); return true; }
        public new bool Remove(string name) { if (!base.Remove(name)) { return false; } this.Mark(); return true; }
        private void Mark() => owner.Listed = Interlocked.Increment(ref s_changeClock);
    }
    internal sealed class LinkNode : Node { private string _target = ""; public string Target { get => this._target; set { this._target = value; this.Touch(); } } }
    internal sealed class FileNode : Node
    {
        /// <summary>
        /// For a mounted file that is not fetched yet (see Mounts.cs), the callback run with the node and the requested path before
        /// the content is read, appended to or copied. It fills the node in or throws.
        /// </summary>
        public Action<FileNode, string>? Loader;
        private string? _text = "";
        private System.Text.StringBuilder? _appended; // `>>` writes accumulate here, so append loops stay linear.
        private byte[]? _data;
        private long? _reportedSize;
        private long _size;
        public string Content
        {
            // The builder is dropped once read, so a file isn't held twice; the next append copies the text once (as the read did).
            get { if (this._text == null) { this._text = this._appended!.ToString(); this._appended = null; } return this._text; }
            set { this._text = value; this._appended = null; this.Touch(); }
        }
        public byte[]? Data { get => this._data; set { this._data = value; this.Touch(); } } // Set for binary files; Content is then unused.
        public long? ReportedSize { get => this._reportedSize; set { this._reportedSize = value; this.Touch(); } } // What `ls -l` and `stat` show for a program stub, whose real content is only a few bytes.
        public long Size { get => this._size; set { this._size = value; this.Touch(); } } // The real bytes held, as counted against the file system's capacity.
        public byte[] Raw => this.Data ?? System.Text.Encoding.UTF8.GetBytes(this.Content);

        /// <summary>
        /// Stores text or bytes in the file, replacing or appending to its content.
        /// </summary>
        /// <param name="reserve">Called with the change in size before anything changes; it throws to refuse the write.</param>
        public void Store(string? text, byte[]? bytes, bool append, Action<long> reserve)
        {
            if (this.Loader != null) { this.Loader = null; this.ReportedSize = null; } // The content is replaced (the caller loaded it first if appending).
            if (bytes == null && ByteText.HasEscapes(text))
            {
                bytes = ByteText.Encode(text!); // Binary data that came through a pipe.
            }

            if (bytes != null || (append && this.Data != null))
            {
                bytes ??= System.Text.Encoding.UTF8.GetBytes(text!);
                long size = append ? this.Size + bytes.Length : bytes.Length;
                reserve(size - this.Size);
                this.Data = append ? [.. this.Raw, .. bytes] : bytes;
                this.Content = "";
                this.Size = size;
            }
            else
            {
                long size = (append ? this.Size : 0) + System.Text.Encoding.UTF8.GetByteCount(text!);
                reserve(size - this.Size);
                this.Size = size;
                if (append)
                {
                    this._appended ??= new System.Text.StringBuilder(this.Content);
                    this._appended.Append(text);
                    this._text = null;
                }
                else
                {
                    this.Content = text!;
                }

                this.Data = null;
            }
        }
    }

    /// <summary>
    /// The permission bits of a new file: 0644.
    /// </summary>
    public const int DefaultFileMode = 0b110_100_100; // Octal 0644.
    /// <summary>
    /// The permission bits of a new directory: 0755.
    /// </summary>
    public const int DefaultDirMode = 0b111_101_101;  // Octal 0755.

    /// <summary>
    /// The shell's umask: the bits taken away from what the agent's commands create. Your own calls create 0644 and 0755.
    /// </summary>
    internal int Umask { get; set; } = 0b000_010_010; // Octal 0022.
    private int Masked(int mode) => mode & ~(this.RunAs == null ? 0b000_010_010 : this.Umask);

    private Dir _root = new() { Mode = DefaultDirMode };

    /// <summary>
    /// The owning shell's labels, when it tracks them: reads join the running command's label, and writes are stamped with it.
    /// </summary>
    internal LabelFlow? Flow;

    /// <summary>
    /// Gets the mount point that holds a path, or <see langword="null"/>; a hard link can't join two of them (or a mount and
    /// the rest of the tree), as on Linux, where each is its own device.
    /// </summary>
    internal Func<string, string?>? MountOf;

    /// <summary>
    /// The shell this file system belongs to, so that a second shell can't share it when either tracks labels.
    /// </summary>
    internal object? Owner;

    /// <summary>
    /// Gets the label a write or a name change is stamped with now: the running command's, or none outside a call.
    /// </summary>
    private byte Stamp => this.Flow?.Stamp ?? 0;

    /// <summary>
    /// Checks the agent's write of data labeled <paramref name="label"/> to <paramref name="real"/> against the mount it lands in.
    /// </summary>
    private void CheckWrite(string real, byte label)
    {
        if (this.Flow is { } flow && this.RunAs != null)
        {
            flow.CheckWrite(real, label);
        }
    }

    private static byte TreeLabel(Node n) => n is Dir d ? d.Children.Values.Aggregate(d.Label, (l, c) => (byte)(l | TreeLabel(c))) : n.Label;

    /// <summary>
    /// Gets the information-flow label of a file's content or a directory's list of names (docs/labels.md).
    /// </summary>
    /// <param name="path">The path; a symbolic link is followed.</param>
    /// <returns>The label.</returns>
    /// <exception cref="ShellException">The path can't be reached.</exception>
    [Experimental("TW006")]
    public DataLabel GetLabel(string path) => DataLabel.FromBits((this.Find(path, out var why) ?? throw new ShellException($"{path}: {why}")).Label);

    /// <summary>
    /// Sets the information-flow label of a file's content or a directory's list of names, such as for private data your app
    /// puts in the file system (docs/labels.md).
    /// </summary>
    /// <remarks>
    /// This is your app's call; nothing the agent types can lower a label.
    /// </remarks>
    /// <param name="path">The path; a symbolic link is followed.</param>
    /// <param name="label">The new label.</param>
    /// <param name="recursive"><see langword="true"/> to set it on everything below a directory as well.</param>
    /// <exception cref="ShellException">The path can't be reached.</exception>
    [Experimental("TW006")]
    public void SetLabel(string path, DataLabel label, bool recursive = false)
    {
        var node = this.Find(path, out var why) ?? throw new ShellException($"{path}: {why}");
        void Set(Node n)
        {
            n.Label = label.Bits;
            n.Touch();
            if (recursive && n is Dir d)
            {
                foreach (var c in d.Children.Values)
                {
                    Set(c);
                }
            }
        }

        Set(node);
    }

    /// <summary>
    /// Raises every label in the tree to at least <paramref name="bits"/>, for a snapshot restored without labels.
    /// </summary>
    internal void RaiseAll(byte bits)
    {
        static void Raise(Node n, byte bits)
        {
            n.Label |= bits;
            if (n is Dir d)
            {
                foreach (var c in d.Children.Values)
                {
                    Raise(c, bits);
                }
            }
        }

        Raise(this._root, bits);
    }

    /// <summary>
    /// Where new modification times come from: the owning shell's clock, which is virtual when
    /// <see cref="ShellOptions.StartTime"/> is set.
    /// </summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>
    /// Gets or sets the most bytes the files may hold in total. The agent's writes past it fail with "No space left on device".
    /// </summary>
    /// <remarks>
    /// Writes from your app are counted but never refused. <see cref="Shell"/> sets this from
    /// <see cref="ShellOptions.MaxFileSystemBytes"/>.
    /// </remarks>
    public long Capacity { get; set; } = long.MaxValue;

    /// <summary>
    /// Gets the bytes all files hold now, which <c>df</c> reports as used.
    /// </summary>
    public long UsedBytes { get; internal set; }

    /// <summary>
    /// Counts a change in stored bytes, refusing growth past <see cref="Capacity"/> for the agent (when <see cref="RunAs"/> is
    /// set).
    /// </summary>
    private void Reserve(long delta, string path)
    {
        if (delta > 0 && this.RunAs != null && this.UsedBytes + delta > this.Capacity)
        {
            throw new ShellException($"{path}: {NoSpace}");
        }

        this.UsedBytes += delta;
    }

    internal const string NoSpace = CommandSpec.Errno.ENOSPC;

    /// <summary>
    /// The most names (files, directories and links) the agent may fill the disk with: one per KB of <see cref="Capacity"/>,
    /// and at least 10,000, which is four times what ext4 gives a disk of that size.
    /// </summary>
    /// <remarks>
    /// An empty file or directory holds no bytes but costs the host about 500 bytes of memory, so without a count a session
    /// could fill memory with them.
    /// </remarks>
    private long MaxEntries => Math.Max(10_000, this.Capacity / 1024);
    private long _entries; // The names created since the last count. It is an over-estimate, recounted when it passes the limit.

    /// <summary>
    /// Counts <paramref name="n"/> new names for the agent (when <see cref="RunAs"/> is set), refusing them past
    /// <see cref="MaxEntries"/>.
    /// </summary>
    private void ReserveEntries(long n, string path)
    {
        if (this.RunAs == null || (this._entries += n) <= this.MaxEntries)
        {
            return;
        }

        long count = 0;
        var todo = new Stack<Dir>();
        todo.Push(this._root);
        while (todo.Count > 0)
        {
            foreach (var child in todo.Pop().Children.Values)
            {
                count++; if (child is Dir d)
                {
                    todo.Push(d);
                }
            }
        }

        this._entries = count + n;
        if (this._entries > this.MaxEntries) { this._entries = count; throw new ShellException($"{path}: {NoSpace}"); }
    }

    /// <summary>
    /// The longest real path a directory may have, like Linux's PATH_MAX.
    /// </summary>
    /// <remarks>
    /// It bounds how deep a tree goes: rm -r, cp -r, snapshots and the change tracker walk trees by recursion, and mv could
    /// otherwise nest a tree below any path.
    /// </remarks>
    internal const int MaxPath = 4095;

    /// <summary>
    /// Refuses a directory (or <paramref name="tree"/> moved there) whose real path, or a path below it, would be longer than
    /// <see cref="MaxPath"/>.
    /// </summary>
    private static void RequireDepth(string real, Node? tree, string path)
    {
        long longest = real.Length;
        var todo = new Stack<(Dir Dir, long Length)>();
        if (tree is Dir top)
        {
            todo.Push((top, longest));
        }

        while (todo.Count > 0 && longest <= MaxPath)
        {
            var (d, length) = todo.Pop();
            foreach (var (name, child) in d.Children)
            {
                if (child is Dir sub) { longest = Math.Max(longest, length + 1 + name.Length); todo.Push((sub, length + 1 + name.Length)); }
            }
        }
        if (longest > MaxPath)
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.ENAMETOOLONG}");
        }
    }

    private static long TreeSize(Node n) => n switch { FileNode f => f.Size, Dir d => d.Children.Values.Sum(TreeSize), _ => 0 };

    /// <summary>
    /// Drops one name of each node in a tree being removed and returns the bytes freed. A file goes when its last name does.
    /// </summary>
    private static long Unlink(Node n) => n switch
    {
        Dir d => d.Children.Values.Sum(Unlink),
        _ when --n.Nlink > 0 => 0,
        FileNode f => f.Size,
        _ => 0,
    };

    // This is async-local, so the app's own calls stay unrestricted while an agent command is awaiting, and concurrent shells
    // that share this file system don't see each other's user. Commands the app registers run inside the agent's flow, as the
    // agent.
    private readonly AsyncLocal<string?> _runAs = new();

    /// <summary>
    /// Gets or sets the user the agent's commands run as, or <see langword="null"/> for unrestricted access (your app).
    /// </summary>
    /// <remarks>
    /// The value flows with the async call that sets it: <see cref="Shell.RunAsync(string, CancellationToken)"/> and the commands it runs see the agent,
    /// and your other code doesn't.
    /// </remarks>
    public string? RunAs { get => this._runAs.Value; set => this._runAs.Value = value; }

    private bool Restricted => this.RunAs is not null and not "root";
    private string? User => this.RunAs is "root" ? null : this.RunAs; // Null means unrestricted.

    /// <summary>
    /// Temporarily lifts the <see cref="RunAs"/> restrictions, for shell internals.
    /// </summary>
    /// <returns>An object that restores the previous <see cref="RunAs"/> when disposed.</returns>
    public IDisposable AsRoot()
    {
        var saved = this.RunAs;
        this.RunAs = null;
        return new Restore(() => this.RunAs = saved);
    }

    private sealed class Restore(Action a) : IDisposable { public void Dispose() => a(); }

    /// <summary>
    /// Resolves <paramref name="path"/> against <paramref name="cwd"/> and collapses "." and "..".
    /// </summary>
    /// <param name="cwd">The directory a relative path is resolved against.</param>
    /// <param name="path">The path to resolve.</param>
    /// <returns>The absolute, normalized path.</returns>
    public static string Normalize(string cwd, string path)
    {
        var full = path.StartsWith('/') ? path : cwd.TrimEnd('/') + "/" + path;
        var stack = new List<string>();
        foreach (var seg in full.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".")
            {
                continue;
            }

            if (seg == "..") { if (stack.Count > 0) { stack.RemoveAt(stack.Count - 1); } continue; }
            stack.Add(seg);
        }
        return "/" + string.Join('/', stack);
    }

    /// <summary>
    /// Returns the last segment of a path, or "/" for the root.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The last segment.</returns>
    public static string GetName(string path) => Normalize("/", path) is var p && p == "/" ? "/" : p[(p.LastIndexOf('/') + 1)..];
    /// <summary>
    /// Returns the directory that holds a path; that is "/" for the root and its children.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The parent directory's path.</returns>
    public static string GetParent(string path) => Normalize("/", path) is var p && p.LastIndexOf('/') is var i and > 0 ? p[..i] : "/";

    /// <summary>
    /// Renders a mode in the "drwxr-xr-x" style.
    /// </summary>
    /// <param name="isDirectory">Whether the entry is a directory.</param>
    /// <param name="mode">The permission bits.</param>
    /// <returns>The ten-character rendering.</returns>
    public static string FormatMode(bool isDirectory, int mode)
    {
        var chars = new char[10];
        chars[0] = isDirectory ? 'd' : '-';
        const string Rwx = "rwxrwxrwx";
        for (int i = 0; i < 9; i++)
        {
            chars[i + 1] = (mode & (1 << (8 - i))) != 0 ? Rwx[i] : '-';
        }

        if ((mode & 0x800) != 0)
        {
            chars[3] = chars[3] == 'x' ? 's' : 'S'; // The setuid bit (04000).
        }

        if ((mode & 0x400) != 0)
        {
            chars[6] = chars[6] == 'x' ? 's' : 'S'; // The setgid bit (02000).
        }

        if ((mode & 0x200) != 0)
        {
            chars[9] = chars[9] == 'x' ? 't' : 'T'; // The sticky bit (01000).
        }

        return new string(chars);
    }

    /// <summary>
    /// Renders a status's mode: "lrwxrwxrwx" for a symbolic link, and otherwise as <see cref="FormatMode(bool, int)"/> does.
    /// </summary>
    /// <param name="st">The status.</param>
    /// <returns>The ten-character rendering.</returns>
    public static string FormatMode(FileStat st) => st.IsSymlink ? "l" + FormatMode(false, st.Mode)[1..] : FormatMode(st.IsDirectory, st.Mode);

    /// <summary>
    /// The most symbolic links one lookup follows before it fails with <see cref="Loop"/>, as on Linux.
    /// </summary>
    private const int MaxLinkHops = 40;
    internal const string Loop = CommandSpec.Errno.ELOOP;

    /// <summary>
    /// Where a path leads: the directory that holds (or would hold) its last entry, that entry's name and node (null if it is
    /// absent), and its physical path. Parent is null for "/" and when the path can't be reached, in which case Why says why.
    /// </summary>
    private readonly record struct Spot(Dir? Parent, string Name, Node? Node, string Real, string Why);

    /// <summary>
    /// Walks <paramref name="path"/> as Linux does. Each directory passed through needs search (x) permission, and symbolic
    /// links in the middle are followed (a relative one from the directory that holds it); the last one is followed only when
    /// <paramref name="follow"/> is set.
    /// </summary>
    /// <remarks>
    /// ".." goes up from where the walk really is. A loop fails after 40 links; it never hangs.
    /// </remarks>
    private Spot Walk(string path, bool follow = true)
    {
        var user = this.User;
        var chain = new List<(string Name, Dir Dir)> { ("", this._root) }; // The directories walked into, for ".." and the real path.
        var todo = new Stack<string>();
        void Push(string p)
        {
            var segs = p.Split('/');
            for (int i = segs.Length - 1; i >= 0; i--)
            {
                todo.Push(segs[i]);
            }
        }
        Push(path);
        string Real(string name) => string.Concat(chain.Skip(1).Select(c => "/" + c.Name)) + "/" + name;
        static Spot Fail(string why) => new(null, "", null, "", why);
        int hops = 0;
        bool onFile = false; // A file was reached with more of the path still to go.
        while (todo.Count > 0)
        {
            var seg = todo.Pop();
            if (onFile)
            {
                return Fail(CommandSpec.Errno.ENOTDIR);
            }

            if (seg is "" or ".")
            {
                continue;
            }

            var dir = chain[^1].Dir;
            if (!Permits(dir, user, 1))
            {
                return Fail(CommandSpec.Errno.EACCES);
            }

            if (dir.Unlisted is { } unlisted && seg != "..")
            {
                return Fail(unlisted(dir));
            }

            if (seg == "..") { if (chain.Count > 1) { chain.RemoveAt(chain.Count - 1); } continue; }
            bool final = todo.All(t => t is "" or "."), bare = todo.Count == 0; // Bare means no trailing slash, which would mean a directory.
            if (!dir.Children.TryGetValue(seg, out var next))
            {
                return final ? new(bare ? dir : null, seg, null, Real(seg), CommandSpec.Errno.ENOENT) : Fail(CommandSpec.Errno.ENOENT);
            }

            if (next is LinkNode link && (!bare || follow))
            {
                this.Flow?.Read(link.Label, path); // Where the walk goes next depends on what the link holds.
                if (++hops > MaxLinkHops)
                {
                    return Fail(Loop);
                }

                if (link.Target.StartsWith('/'))
                {
                    chain.RemoveRange(1, chain.Count - 1);
                }

                Push(link.Target);
                continue;
            }
            if (bare)
            {
                return new(dir, seg, next, Real(seg), "");
            }

            if (next is Dir d)
            {
                chain.Add((seg, d));
            }
            else
            {
                onFile = true;
            }
        }
        return chain.Count == 1 ? new(null, "/", this._root, "/", "") : new(chain[^2].Dir, chain[^1].Name, chain[^1].Dir, Real("")[..^1], "");
    }

    internal Node? Find(string path, bool follow = true) => this.Walk(path, follow).Node;

    private Node? Find(string path, out string why, bool follow = true)
    {
        var spot = this.Walk(path, follow);
        why = spot.Why is "" ? CommandSpec.Errno.ENOENT : spot.Why;
        return spot.Node;
    }

    /// <summary>
    /// Returns why <paramref name="path"/> can't be reached: "Permission denied", "Not a directory", "Too many levels of
    /// symbolic links" or "No such file or directory".
    /// </summary>
    internal string WhyMissing(string path, bool follow = true) => this.Find(path, out var why, follow) == null ? why : CommandSpec.Errno.ENOENT;

    /// <summary>
    /// Finds where an entry is created, removed or renamed: its directory (which needs search permission) and its name. The
    /// last name is not followed, so when the entry is a symbolic link this is the link itself.
    /// </summary>
    private Spot Place(string path)
    {
        var spot = this.Walk(path, follow: false);
        if (spot.Parent == null)
        {
            throw new ShellException($"{path}: {(spot.Node != null ? "Device or resource busy" : spot.Why)}");
        }

        return spot;
    }

    private Dir ParentDir(string path) => this.Place(path).Parent!;

    private static bool Permits(Node n, string? user, int bits) => user == null || ((n.Mode >> (n.Owner == user ? 6 : 0)) & bits) == bits;
    private bool Allowed(Node n, int bit) => Permits(n, this.User, bit);

    private void Require(Node n, int bit, string path)
    {
        if (!this.Allowed(n, bit))
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.EACCES}");
        }
    }

    /// <summary>
    /// Enforces the sticky bit: in a sticky directory such as /tmp, only the entry's owner or the directory's owner may remove
    /// or rename the entry.
    /// </summary>
    private void RequireNotSticky(Dir dir, Node entry, string path)
    {
        if (this.User is { } u && (dir.Mode & 0x200) != 0 && entry.Owner != u && dir.Owner != u)
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.EPERM}");
        }
    }

    /// <summary>
    /// Returns whether the path exists.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="follow">
    /// <see langword="false"/> to count a symbolic link itself (as lstat does), even one whose target is missing.
    /// </param>
    /// <returns><see langword="true"/> if the path exists; otherwise, <see langword="false"/>.</returns>
    public bool Exists(string path, bool follow = true) => this.Find(path, follow) != null;
    /// <summary>
    /// Returns whether the path is a directory.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="follow">
    /// <see langword="true"/> to follow a symbolic link at the end of the path; <see langword="false"/> to look at the link itself.
    /// </param>
    /// <returns><see langword="true"/> if the path is a directory; otherwise, <see langword="false"/>.</returns>
    public bool IsDirectory(string path, bool follow = true) => this.Find(path, follow) is Dir;
    /// <summary>
    /// Returns whether the path is a regular file.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="follow">
    /// <see langword="true"/> to follow a symbolic link at the end of the path; <see langword="false"/> to look at the link itself.
    /// </param>
    /// <returns><see langword="true"/> if the path is a regular file; otherwise, <see langword="false"/>.</returns>
    public bool IsFile(string path, bool follow = true) => this.Find(path, follow) is FileNode;
    /// <summary>
    /// Returns whether the path itself is a symbolic link.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns><see langword="true"/> if the path is a symbolic link; otherwise, <see langword="false"/>.</returns>
    public bool IsSymlink(string path) => this.Find(path, follow: false) is LinkNode;
    /// <summary>
    /// Returns whether the path exists and its permission bits let the current user read it.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns><see langword="true"/> if the current user can read the path; otherwise, <see langword="false"/>.</returns>
    public bool CanRead(string path) => this.Find(path) is { } n && this.Allowed(n, 4);
    /// <summary>
    /// Returns whether the path exists and its permission bits let the current user write it.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns><see langword="true"/> if the current user can write the path; otherwise, <see langword="false"/>.</returns>
    public bool CanWrite(string path) => this.Find(path) is { } n && this.Allowed(n, 2);
    /// <summary>
    /// Returns whether the path exists and its permission bits let the current user execute it.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns><see langword="true"/> if the current user can execute the path; otherwise, <see langword="false"/>.</returns>
    public bool CanExecute(string path) => this.Find(path) is { } n && this.Allowed(n, 1);

    /// <summary>
    /// Returns whether two paths lead to the same file or directory through hard or symbolic links, as <c>test -ef</c> checks.
    /// </summary>
    /// <param name="a">The first path.</param>
    /// <param name="b">The second path.</param>
    /// <param name="follow">
    /// <see langword="true"/> to follow a symbolic link at the end of the path; <see langword="false"/> to look at the link itself.
    /// </param>
    /// <returns><see langword="true"/> if both paths lead to the same entry; otherwise, <see langword="false"/>.</returns>
    public bool SameFile(string a, string b, bool follow = true) => this.Find(a, follow) is { } n && ReferenceEquals(n, this.Find(b, follow));

    /// <summary>
    /// Returns the status of a file, directory or symbolic link.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="follow">
    /// <see langword="false"/> for a symbolic link's own status (as lstat gives it), with <see cref="FileStat.LinkTarget"/> set.
    /// </param>
    /// <returns>The status.</returns>
    /// <exception cref="ShellException">The path can't be reached.</exception>
    public FileStat Stat(string path, bool follow = true) => this.Find(path, out var why, follow) switch
    {
        Dir d => new(true, 4096, d.Modified, d.Mode, d.Owner, 2 + d.Children.Values.Count(c => c is Dir)),
        FileNode f => new(false, f.ReportedSize ?? f.Data?.Length ?? System.Text.Encoding.UTF8.GetByteCount(f.Content), f.Modified, f.Mode, f.Owner, f.Nlink),
        LinkNode l => new(false, System.Text.Encoding.UTF8.GetByteCount(l.Target), l.Modified, l.Mode, l.Owner, l.Nlink, this.ReadTarget(l, path)),
        _ => throw new ShellException($"{path}: {why}"),
    };

    private string ReadTarget(LinkNode l, string path)
    {
        this.Flow?.Read(l.Label, path);
        return l.Target;
    }

    /// <summary>
    /// Returns the path a symbolic link holds, as <c>readlink</c> does.
    /// </summary>
    /// <param name="path">The path of the link.</param>
    /// <returns>The link's target.</returns>
    /// <exception cref="ShellException">
    /// The path can't be reached, or it is not a symbolic link ("Invalid argument").
    /// </exception>
    public string ReadLink(string path) => this.Find(path, out var why, follow: false) switch
    {
        LinkNode l => this.ReadTarget(l, path),
        null => throw new ShellException($"{path}: {why}"),
        _ => throw new ShellException($"{path}: {CommandSpec.Errno.EINVAL}"),
    };

    /// <summary>
    /// Returns the physical absolute path with every symbolic link resolved, as <c>realpath</c> and <c>pwd -P</c> do.
    /// </summary>
    /// <param name="path">The path to resolve.</param>
    /// <param name="why">When the path can't be resolved, the reason.</param>
    /// <param name="existing">
    /// <see langword="false"/> to allow the last name to be missing, as <c>readlink -f</c> does.
    /// </param>
    /// <returns>The resolved path, or <see langword="null"/> when it can't be resolved.</returns>
    public string? RealPath(string path, out string why, bool existing = true)
    {
        var spot = this.Walk(path);
        why = spot.Why is "" ? CommandSpec.Errno.ENOENT : spot.Why;
        return spot.Node != null || (!existing && spot.Parent != null) ? spot.Real : null;
    }

    /// <summary>
    /// Resolves a path like <see cref="Normalize"/>, except that ".." leaves where the path so far really is after its symbolic
    /// links, as the kernel resolves it. The shell's working directory itself stays logical, as bash keeps it.
    /// </summary>
    /// <param name="cwd">The directory a relative path is resolved against.</param>
    /// <param name="path">The path to resolve.</param>
    /// <returns>The absolute path.</returns>
    public string NormalizePhysical(string cwd, string path)
    {
        var full = path.StartsWith('/') ? path : cwd.TrimEnd('/') + "/" + path;
        // A last name of "." or ".." names a directory itself, never a link to it (a logical cwd may be reached through one).
        if (path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(".") is "." or "..")
        {
            return this.RealPath(full, out _) ?? Normalize("/", full);
        }

        if (!full.Split('/').Contains(".."))
        {
            return Normalize("/", full);
        }

        var p = "/";
        foreach (var seg in full.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".")
            {
                continue;
            }

            p = seg == ".." ? GetParent(this.RealPath(p, out _) ?? p) : p == "/" ? "/" + seg : p + "/" + seg;
        }
        return p;
    }

    /// <summary>
    /// Creates a symbolic link at <paramref name="path"/> that holds <paramref name="target"/>, as <c>ln -s</c> does. The target
    /// need not exist.
    /// </summary>
    /// <param name="path">Where to create the link.</param>
    /// <param name="target">The path the link holds.</param>
    /// <exception cref="ShellException">
    /// The target is empty, <paramref name="path"/> already exists or can't be reached, or the current user may not write
    /// to its directory.
    /// </exception>
    public void CreateSymlink(string path, string target)
    {
        if (target.Length == 0)
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.ENOENT}");
        }

        var spot = this.Place(path);
        if (spot.Node != null)
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.EEXIST}");
        }

        this.Require(spot.Parent!, 2, path);
        this.CheckWrite(spot.Real, this.Stamp);
        this.ReserveEntries(1, path);
        spot.Parent!.Children[spot.Name] = new LinkNode { Target = target, Owner = this.RunAs ?? spot.Parent.Owner, Mode = 0x1FF, Modified = this.Clock(), Label = this.Stamp };
        spot.Parent.Modified = this.Clock();
        spot.Parent.Label |= this.Stamp;
    }

    /// <summary>
    /// Gives <paramref name="existing"/> a second name, <paramref name="path"/>, as <c>ln</c> does.
    /// </summary>
    /// <remarks>
    /// As on Linux with protected_hardlinks, the agent may only link files it owns or can both read and write.
    /// </remarks>
    /// <param name="existing">The file to link.</param>
    /// <param name="path">The new name.</param>
    /// <param name="follow">
    /// <see langword="true"/> to link what a symbolic link leads to; <see langword="false"/> to link the symbolic link itself.
    /// </param>
    /// <exception cref="ShellException">
    /// <paramref name="existing"/> is missing or a directory, <paramref name="path"/> already exists or can't be reached, or the
    /// current user is not allowed to make the link.
    /// </exception>
    public void CreateHardLink(string existing, string path, bool follow = false)
    {
        var node = this.Find(existing, out var why, follow) ?? throw new ShellException($"{existing}: {why}");
        if (node is Dir)
        {
            throw new ShellException($"{existing}: hard link not allowed for directory");
        }

        var spot = this.Place(path);
        if (spot.Node != null)
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.EEXIST}");
        }

        this.Require(spot.Parent!, 2, path);
        if (this.Restricted && node.Owner != this.RunAs && !this.Allowed(node, 6))
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.EPERM}");
        }

        if (this.MountOf is { } mountOf && mountOf(this.Walk(existing, follow).Real) != mountOf(spot.Real))
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.EXDEV}");
        }

        this.CheckWrite(spot.Real, (byte)(node.Label | this.Stamp));
        this.ReserveEntries(1, path);
        node.Nlink++;
        spot.Parent!.Children[spot.Name] = node;
        spot.Parent.Modified = this.Clock();
        spot.Parent.Label |= this.Stamp;
    }

    /// <summary>
    /// Reads a file as UTF-8 text.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <returns>The file's text.</returns>
    /// <exception cref="ShellException">The file is missing, is a directory or can't be read.</exception>
    public string ReadAllText(string path) => this.ReadNode(path) is var f && f.Data == null ? f.Content : System.Text.Encoding.UTF8.GetString(f.Data);

    /// <summary>
    /// Reads what <c>cat</c> and <c>&lt;</c> put on a pipe. This is like <see cref="ReadAllText"/>, but a binary file's bytes
    /// survive (see <see cref="ByteText"/>).
    /// </summary>
    internal string ReadPipeText(string path) => this.ReadNode(path) is var f && f.Data == null ? f.Content : ByteText.Decode(f.Data);

    /// <summary>
    /// Reads a file's exact bytes; a file written as text gives its UTF-8 encoding.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <returns>A copy of the file's bytes.</returns>
    /// <exception cref="ShellException">The file is missing, is a directory or can't be read.</exception>
    public byte[] ReadAllBytes(string path) => this.ReadNode(path) is var f && f.Data != null ? (byte[])f.Data.Clone() : f.Raw;

    private FileNode ReadNode(string path)
    {
        switch (this.Find(path, out var why))
        {
            case FileNode f: this.Require(f, 4, path); f.Loader?.Invoke(f, path); this.Flow?.Read(f.Label, path); return f;
            case Dir: throw new ShellException($"{path}: {CommandSpec.Errno.EISDIR}");
            default: throw new ShellException($"{path}: {why}");
        }
    }

    /// <summary>
    /// Creates or replaces a file with the text, stored as UTF-8.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="content">The text to write.</param>
    /// <exception cref="ShellException">The file can't be written.</exception>
    public void WriteAllText(string path, string content) => this.Write(path, content, null, append: false);
    /// <summary>
    /// Adds the text to the end of a file, creating the file when it is missing.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="content">The text to append.</param>
    /// <exception cref="ShellException">The file can't be written.</exception>
    public void AppendAllText(string path, string content) => this.Write(path, content, null, append: true);
    /// <summary>
    /// Creates or replaces a file with a copy of the bytes.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="data">The bytes to write.</param>
    /// <exception cref="ShellException">The file can't be written.</exception>
    public void WriteAllBytes(string path, byte[] data) => this.Write(path, null, (byte[])data.Clone(), append: false);

    /// <summary>
    /// Copies a real document from the host into the file system for the agent; see
    /// <see cref="AddDocument(string, byte[], bool)"/>.
    /// </summary>
    /// <param name="vfsPath">Where to store the document in this file system.</param>
    /// <param name="hostPath">The document's path on the host.</param>
    /// <param name="alsoMarkdown">Whether to also write the document's Markdown conversion next to it.</param>
    public void AddDocument(string vfsPath, string hostPath, bool alsoMarkdown = false) => this.AddDocument(vfsPath, File.ReadAllBytes(hostPath), alsoMarkdown);

    /// <summary>
    /// Stores a document's bytes at <paramref name="vfsPath"/>, creating the parent directories.
    /// </summary>
    /// <param name="vfsPath">Where to store the document in this file system.</param>
    /// <param name="data">The document's bytes.</param>
    /// <param name="alsoMarkdown">
    /// Whether to also write the document's Markdown conversion to "&lt;vfsPath&gt;.md".
    /// </param>
    /// <exception cref="ShellException">The document or its directories can't be written.</exception>
    public void AddDocument(string vfsPath, byte[] data, bool alsoMarkdown = false)
    {
        this.CreateDirectory(GetParent(vfsPath), parents: true);
        this.WriteAllBytes(vfsPath, data);
        if (alsoMarkdown)
        {
            this.WriteAllText(vfsPath + ".md", MarkdownConverter.ToMarkdown(data, GetName(vfsPath)));
        }
    }

    private void Write(string path, string? content, byte[]? data, bool append)
    {
        path = Normalize("/", path);
        if (path == "/dev/null" && this.Find(path) != null)
        {
            return;
        }

        var spot = this.Walk(path); // Follow a symbolic link, even a dangling one: its target is written or created.
        var dir = spot.Parent ?? throw new ShellException($"{path}: {(spot.Node != null ? CommandSpec.Errno.EISDIR : spot.Why)}");
        if (spot.Node is { } existing)
        {
            if (existing is not FileNode f)
            {
                throw new ShellException($"{path}: {CommandSpec.Errno.EISDIR}");
            }

            this.Require(f, 2, path);
            if (append)
            {
                f.Loader?.Invoke(f, path);
            }

            byte label = (byte)(this.Stamp | (append ? f.Label : 0));
            this.CheckWrite(spot.Real, label);
            f.Store(content, data, append, d => this.Reserve(d, path));
            f.Modified = this.Clock();
            f.Label = label;
        }
        else
        {
            this.Require(dir, 2, path);
            this.CheckWrite(spot.Real, this.Stamp);
            this.ReserveEntries(1, path);
            var file = new FileNode { Owner = this.RunAs ?? dir.Owner, Mode = this.Masked(0b110_110_110), Modified = this.Clock(), Label = this.Stamp };
            file.Store(content, data, false, d => this.Reserve(d, path));
            dir.Children[spot.Name] = file;
            dir.Label |= this.Stamp;
            dir.Modified = this.Clock(); // Only a new name changes the directory; writing into a file leaves it alone.
        }
    }

    /// <summary>
    /// Back-dates a path (and optionally everything under it), so system files don't all look brand new.
    /// </summary>
    internal void SetModified(string path, DateTime when, bool recursive = false)
    {
        if (this.Find(path) is not { } node)
        {
            return;
        }

        void Walk(Node n)
        {
            n.Modified = when;
            if (recursive && n is Dir d)
            {
                foreach (var child in d.Children.Values)
                {
                    Walk(child);
                }
            }
        }
        Walk(node);
    }

    /// <summary>
    /// Sets a modification time, as tar and unzip do when they restore one. As with utime(2), only the owner may do this.
    /// </summary>
    internal void SetModifiedTime(string path, DateTime when, bool follow = true)
    {
        var node = this.Find(path, out var why, follow) ?? throw new ShellException($"{path}: {why}");
        if (this.Restricted && node.Owner != this.RunAs)
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.EPERM}");
        }

        node.Modified = when;
    }

    internal void SetReportedSize(string path, long size)
    {
        if (this.Find(path) is FileNode f)
        {
            f.ReportedSize = size;
        }
    }

    /// <summary>
    /// Sets a file's modification time to now, creating an empty file when it is missing.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <exception cref="ShellException">The current user may not write the file or create it.</exception>
    public void Touch(string path)
    {
        if (this.Find(path, out var why) is { } n)
        {
            this.Require(n, 2, path);
            n.Modified = this.Clock();
        }
        else if (why == CommandSpec.Errno.EACCES)
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.EACCES}");
        }
        else
        {
            this.WriteAllText(path, "");
        }
    }

    /// <summary>
    /// Creates a directory.
    /// </summary>
    /// <param name="path">The directory's path.</param>
    /// <param name="parents">
    /// <see langword="true"/> to also create any missing parents, and to accept a directory that already exists, as
    /// <c>mkdir -p</c> does.
    /// </param>
    /// <exception cref="ShellException">
    /// The path already exists (and is not a directory accepted by <paramref name="parents"/>), can't be reached, is too long,
    /// or the current user may not create it.
    /// </exception>
    public void CreateDirectory(string path, bool parents = false)
    {
        path = Normalize("/", path);
        RequireDepth(path, null, path); // Check before making parents, since each one is a walk of the whole path.
        if (this.Find(path, follow: false) != null) // A symbolic link counts, even a dangling one.
        {
            if (parents && this.Find(path) is Dir)
            {
                return;
            }

            throw new ShellException($"cannot create directory '{path}': {CommandSpec.Errno.EEXIST}");
        }
        if (parents && !this.Exists(GetParent(path)))
        {
            this.CreateDirectory(GetParent(path), true);
            if (this.Find(GetParent(path)) is Dir made)
            {
                made.Mode |= 0b011_000_000; // With mkdir -p, a parent it makes stays writable and searchable by its owner.
            }
        }
        var spot = this.Place(path);
        this.Require(spot.Parent!, 2, path);
        RequireDepth(spot.Real, null, path); // Through a link, the real path can be longer.
        this.CheckWrite(spot.Real, this.Stamp);
        this.ReserveEntries(1, path);
        spot.Parent!.Children[spot.Name] = new Dir { Owner = this.RunAs ?? spot.Parent.Owner, Mode = this.Masked(0b111_111_111), Modified = this.Clock() };
        spot.Parent.Modified = this.Clock();
        spot.Parent.Label |= this.Stamp;
    }

    /// <summary>
    /// Lists the entry names in a directory, sorted ordinally.
    /// </summary>
    /// <param name="path">The directory's path.</param>
    /// <returns>The entry names.</returns>
    /// <exception cref="ShellException">
    /// The path can't be reached, is not a directory, or can't be read or listed.
    /// </exception>
    public IReadOnlyList<string> List(string path)
    {
        switch (this.Find(path, out var why))
        {
            case Dir d:
                this.Require(d, 4, path);
                if (d.Unlisted is { } u)
                {
                    throw new ShellException($"{path}: {u(d)}");
                }

                this.Flow?.Read(d.Label, path);
                return d.Children.Keys.ToList();
            case null: throw new ShellException($"{path}: {why}");
            default: throw new ShellException($"{path}: {CommandSpec.Errno.ENOTDIR}");
        }
    }

    /// <summary>
    /// Removes an entry. A symbolic link is removed itself, never what it leads to.
    /// </summary>
    /// <param name="path">The entry's path.</param>
    /// <param name="recursive">
    /// <see langword="true"/> to remove a directory that has entries; the links inside are removed, not followed.
    /// </param>
    /// <exception cref="ShellException">
    /// The path is "/", can't be reached, is a non-empty directory without <paramref name="recursive"/>, or the current user
    /// may not remove it or something below it.
    /// </exception>
    public void Delete(string path, bool recursive = false)
    {
        path = Normalize("/", path);
        if (path == "/")
        {
            throw new ShellException("it is dangerous to operate recursively on '/'");
        }

        var node = this.Find(path, out var why, follow: false) ?? throw new ShellException($"{path}: {why}");
        if (node is Dir { Unlisted: { } u } ud)
        {
            throw new ShellException($"{path}: {u(ud)}"); // What is in it is not known yet.
        }

        if (node is Dir d && d.Children.Count > 0 && !recursive)
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.ENOTEMPTY}");
        }

        var spot = this.Place(path);
        var parent = spot.Parent!;
        if (node is Dir tree)
        {
            this.RequireTreeRemovable(tree, path);
        }

        this.Require(parent, 2, path);
        this.RequireNotSticky(parent, node, path);
        this.CheckWrite(spot.Real, this.Stamp);
        parent.Children.Remove(spot.Name);
        parent.Label |= this.Stamp;
        parent.Modified = this.Clock();
        this.UsedBytes -= Unlink(node);
    }

    // shortcut: removal is all or nothing, naming the first entry that can't go, whereas a real rm -r removes what it can.
    private void RequireTreeRemovable(Dir d, string path)
    {
        if (d.Children.Count == 0)
        {
            return;
        }

        var (first, _) = d.Children.First();
        this.Require(d, 4, path);
        this.Require(d, 3, path + "/" + first);
        foreach (var (name, child) in d.Children)
        {
            this.RequireNotSticky(d, child, path + "/" + name);
            if (child is Dir { Unlisted: { } u } unlisted)
            {
                throw new ShellException($"{path}/{name}: {u(unlisted)}");
            }

            if (child is Dir sub)
            {
                this.RequireTreeRemovable(sub, path + "/" + name);
            }
        }
    }

    /// <summary>
    /// Copies a file or a tree. While access is restricted, anything unreadable fails the whole copy; see the overload.
    /// </summary>
    /// <param name="source">The path to copy.</param>
    /// <param name="dest">The path of the copy.</param>
    /// <exception cref="ShellException">The copy is not possible or not allowed.</exception>
    public void Copy(string source, string dest) => this.Copy(source, dest, (p, _) => throw new ShellException($"{p}: {CommandSpec.Errno.EACCES}"));

    /// <summary>
    /// Copies like <c>cp -r</c>: entries the user can't read are skipped and passed to <paramref name="denied"/> with their path
    /// and whether they are directories.
    /// </summary>
    /// <param name="followTop">
    /// Copy what <paramref name="source"/> leads to when it is a symbolic link (cp without -r, or with -H), rather than the link.
    /// </param>
    /// <param name="followAll">
    /// Copy what every symbolic link in the tree leads to (cp -L). A link back into a directory being copied goes to
    /// <paramref name="broken"/> as "cyclic", and one leading nowhere goes there with its reason.
    /// </param>
    /// <param name="broken">Receives the path and reason for a link that -L can't copy; null to throw instead.</param>
    /// <param name="tick">
    /// Called for each entry copied, to apply the caller's time limit (links can make a copy far bigger than the tree).
    /// </param>
    /// <param name="preserve">
    /// cp -p: the copies keep their sources' modes and times. Otherwise the umask applies and the time is now.
    /// </param>
    internal void Copy(string source, string dest, Action<string, bool> denied, bool followTop = true, bool followAll = false, Action<string, string>? broken = null,
        Action? tick = null, bool preserve = false)
    {
        source = Normalize("/", source);
        var node = this.Find(source, out var why, followTop || followAll) ?? throw new ShellException($"{source}: {why}");
        dest = Normalize("/", dest);
        var place = this.Place(dest);
        if (node is Dir && (place.Real + "/").StartsWith(this.RealPath(source, out _) + "/"))
        {
            throw new ShellException($"cannot copy a directory, '{source}', into itself, '{dest}'");
        }

        var target = place.Node is LinkNode ? this.Find(dest) : place.Node; // A file is copied through a link onto its target.
        if (target is Dir && node is not Dir)
        {
            throw new ShellException($"{dest}: {CommandSpec.Errno.EISDIR}");
        }

        var parent = place.Parent!;
        if (target != null)
        {
            this.Require(target, 2, dest);
        }
        else
        {
            this.Require(parent, 2, dest);
        }

        var user = this.User;
        var copying = new HashSet<Dir>(ReferenceEqualityComparer.Instance); // The directories on the way down, so -L can't loop.
        long cloned = 0;
        broken ??= (p, reason) => throw new ShellException($"{p}: {reason}");
        Node? Clone(Node n, string path, int at)
        {
            if (n is LinkNode l)
            {
                if (!followAll)
                {
                    this.Flow?.Read(l.Label, path);
                    return new LinkNode { Target = l.Target, Owner = this.RunAs ?? parent.Owner, Mode = l.Mode, Modified = this.Clock(), Label = (byte)(l.Label | this.Stamp) };
                }

                if (this.Find(path, out var reason) is not { } to) { broken(path, reason); return null; }
                n = to;
            }
            // A directory already being copied further up, reached through a link (even one higher up), is reported as cp -L reports it.
            if (n is Dir again && copying.Contains(again)) { broken(path, "cyclic"); return null; }
            tick?.Invoke();
            this.ReserveEntries(1, dest);
            if (!Permits(n, user, n is Dir ? 5 : 4))
            {
                denied(path, n is Dir);
                return null;
            }
            if (n is FileNode f)
            {
                f.Loader?.Invoke(f, path);
                // The copy is built before it is stored, and links can make it far bigger than the tree, so charge it as it grows.
                if (this.RunAs != null && this.UsedBytes + (cloned += f.Size) > this.Capacity)
                {
                    throw new ShellException($"{dest}: {NoSpace}");
                }

                this.Flow?.Read(f.Label, path);
                return new FileNode { Content = f.Content, Data = f.Data, Size = f.Size, Owner = this.RunAs ?? parent.Owner, Mode = preserve ? f.Mode : this.Masked(f.Mode) & ~0xC00, Modified = preserve ? f.Modified : this.Clock(), Label = (byte)(f.Label | this.Stamp) };
            }
            var dir = (Dir)n;
            if (dir.Unlisted is { } u)
            {
                throw new ShellException($"{path}: {u(dir)}");
            }

            if (at > MaxPath)
            {
                throw new ShellException($"{dest}: {CommandSpec.Errno.ENAMETOOLONG}");
            }

            this.Flow?.Read(dir.Label, path);
            var copy = new Dir { Owner = this.RunAs ?? parent.Owner, Mode = preserve ? n.Mode : this.Masked(n.Mode), Modified = preserve ? n.Modified : this.Clock(), Label = (byte)(dir.Label | this.Stamp) };
            copying.Add(dir);
            foreach (var (k, v) in dir.Children)
            {
                if (Clone(v, path + "/" + k, at + 1 + k.Length) is { } c)
                {
                    copy.Children[k] = c;
                }
            }

            copying.Remove(dir);
            return copy;
        }
        if (Clone(node, source, place.Real.Length) is not { } clone)
        {
            return;
        }

        this.CheckWrite(place.Real, TreeLabel(clone));
        // Copying onto an existing file writes into it, keeping its owner and mode, as cp does.
        if (target is FileNode tf && clone is FileNode cf)
        {
            tf.Store(cf.Content, cf.Data, false, d => this.Reserve(d, dest));
            tf.Modified = cf.Modified;
            tf.Label = cf.Label;
            if (preserve)
            {
                tf.Mode = cf.Mode;
            }
        }
        else
        {
            var old = place.Node;
            long oldSize = old == null ? 0 : TreeSize(old);
            this.Reserve(TreeSize(clone) - oldSize, dest);
            if (old != null)
            {
                this.UsedBytes += oldSize - Unlink(old);
            }

            parent.Children[place.Name] = clone;
            parent.Label |= this.Stamp;
            parent.Modified = this.Clock();
        }
    }

    /// <summary>
    /// Renames an entry. A symbolic link is moved itself, and a link at <paramref name="dest"/> is replaced, not followed.
    /// </summary>
    /// <param name="source">The entry's path.</param>
    /// <param name="dest">The new path.</param>
    /// <exception cref="ShellException">
    /// The source can't be reached, the destination is a directory or lies inside the source, or the current user may not
    /// make the move.
    /// </exception>
    public void Move(string source, string dest)
    {
        source = Normalize("/", source);
        dest = Normalize("/", dest);
        var node = this.Find(source, out var why, follow: false) ?? throw new ShellException($"{source}: {why}");
        var from = this.Place(source);
        var to = this.Place(dest);
        // Compare real paths: through a link, a directory could otherwise be moved into itself and cut off from the tree.
        if ((to.Real + "/").StartsWith(from.Real + "/"))
        {
            throw new ShellException($"cannot move '{source}' to a subdirectory of itself, '{dest}'");
        }

        var existing = to.Node;
        if (existing is Dir)
        {
            throw new ShellException($"{dest}: {CommandSpec.Errno.EISDIR}");
        }

        if (ReferenceEquals(existing, node))
        {
            return; // Two hard links of one file: rename(2) leaves both.
        }

        if (node is Dir)
        {
            RequireDepth(to.Real, node, dest);
        }

        var target = to.Parent!;
        this.Require(from.Parent!, 2, source);
        this.Require(target, 2, dest);
        if (node is Dir && from.Parent != target)
        {
            this.Require(node, 2, source); // Its ".." entry changes.
        }

        this.RequireNotSticky(from.Parent!, node, source);
        if (existing != null)
        {
            this.RequireNotSticky(target, existing, dest);
        }

        if (this.MountOf is { } mountOf && mountOf(from.Real) != mountOf(to.Real))
        {
            // Across a mount boundary, as across devices on Linux: copy, then remove, so no hard link ever spans it.
            if (existing != null)
            {
                this.Delete(dest);
            }

            this.Copy(source, dest, (p, _) => throw new ShellException($"{p}: {CommandSpec.Errno.EACCES}"), followTop: false, preserve: true);
            this.Delete(source, recursive: true);
            return;
        }

        this.CheckWrite(from.Real, this.Stamp); // Taking a name away is a change too.
        this.CheckWrite(to.Real, (byte)(TreeLabel(node) | this.Stamp));
        from.Parent!.Children.Remove(from.Name);
        if (existing != null)
        {
            this.UsedBytes -= Unlink(existing);
        }

        target.Children[to.Name] = node;
        from.Parent!.Label |= this.Stamp;
        target.Label |= this.Stamp;
        from.Parent.Modified = target.Modified = this.Clock();
    }

    // ---------- snapshots ----------

    /// <summary>
    /// One entry as a snapshot sees it: a directory, a file holding <paramref name="Text"/> or (if binary)
    /// <paramref name="Data"/>, or a symbolic link holding <paramref name="LinkTarget"/>. <paramref name="HardLink"/> is the
    /// path of an earlier entry that this one is another name of; the entry still carries the content.
    /// </summary>
    internal readonly record struct Entry(string Path, bool IsDirectory, int Mode, string Owner, DateTime Modified, string? Text = null, byte[]? Data = null,
        long? ReportedSize = null, string? LinkTarget = null, string? HardLink = null, byte Label = 0);

    /// <summary>
    /// Makes a detached copy of the tree. Contents (strings and byte arrays, which are never changed in place) are shared, not
    /// copied.
    /// </summary>
    internal VirtualFileSystem Clone() => new() { _root = (Dir)CloneNode(this._root, new(ReferenceEqualityComparer.Instance)), UsedBytes = this.UsedBytes, Capacity = this.Capacity, Umask = this.Umask };

    /// <summary>
    /// Replaces this tree with a copy of <paramref name="source"/>'s, keeping <see cref="Capacity"/>.
    /// </summary>
    internal void ReplaceWith(VirtualFileSystem source)
    {
        this._root = (Dir)CloneNode(source._root, new(ReferenceEqualityComparer.Instance));
        this.UsedBytes = source.UsedBytes;
    }

    /// <summary>
    /// Copies a node and everything below it.
    /// </summary>
    /// <param name="copies">The nodes with several names that are already copied, so hard links stay one node.</param>
    private static Node CloneNode(Node n, Dictionary<Node, Node> copies)
    {
        if (n.Nlink > 1 && copies.TryGetValue(n, out var done))
        {
            return done;
        }

        Node copy = n switch
        {
            FileNode f => new FileNode { Content = f.Content, Data = f.Data, ReportedSize = f.ReportedSize, Size = f.Size },
            LinkNode l => new LinkNode { Target = l.Target },
            _ => new Dir(),
        };
        (copy.Mode, copy.Owner, copy.Modified, copy.Nlink, copy.Label) = (n.Mode, n.Owner, n.Modified, n.Nlink, n.Label);
        if (n.Nlink > 1)
        {
            copies[n] = copy;
        }

        if (n is Dir d)
        {
            foreach (var (name, child) in d.Children)
            {
                ((Dir)copy).Children.Add(name, CloneNode(child, copies));
            }
        }

        return copy;
    }

    /// <summary>
    /// Lists every entry, parents before children and "/" first.
    /// </summary>
    internal IEnumerable<Entry> Entries()
    {
        var first = new Dictionary<Node, string>(ReferenceEqualityComparer.Instance); // Where each hard-linked node was seen first.
        var stack = new Stack<(string Path, Node Node)>();
        stack.Push(("/", this._root));
        while (stack.Count > 0)
        {
            var (path, n) = stack.Pop();
            string? hard = null;
            if (n.Nlink > 1 && !first.TryAdd(n, path))
            {
                hard = first[n];
            }

            yield return EntryOf(n, path, hard);
            if (n is Dir d)
            {
                foreach (var (name, child) in d.Children.Reverse())
                {
                    stack.Push((Child(path, name), child));
                }
            }
        }
    }

    private static string Child(string dir, string name) => dir == "/" ? "/" + name : dir + "/" + name;

    private static Entry EntryOf(Node n, string path, string? hard) => n switch
    {
        FileNode f => new(path, false, f.Mode, f.Owner, f.Modified, f.Data == null ? f.Content : null, f.Data, f.ReportedSize, HardLink: hard, Label: f.Label),
        LinkNode l => new(path, false, l.Mode, l.Owner, l.Modified, LinkTarget: l.Target, HardLink: hard, Label: l.Label),
        _ => new(path, true, n.Mode, n.Owner, n.Modified, Label: n.Label),
    };

    /// <summary>
    /// Lists, sorted, the paths whose entry (as <see cref="Entries"/> gives it) changed since the tracker last looked. This is
    /// the same list that comparing two snapshots gives, without copying the tree.
    /// </summary>
    /// <remarks>
    /// Each look walks the nodes but builds entries only for nodes changed since then (<see cref="Node.Changed"/>), for names
    /// a directory gained or replaced, and for hard-linked files, whose first name can move when another name changes.
    /// </remarks>
    internal sealed class ChangeTracker
    {
        private readonly VirtualFileSystem _fs;
        private long _seen = long.MaxValue; // The first look sees everything as new.
        private readonly Dictionary<string, (Entry Entry, Node Node)> _known = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Name, Node Node)[]> _names = new(StringComparer.Ordinal); // Each directory's names when it was last looked at.

        public ChangeTracker(VirtualFileSystem fs) { this._fs = fs; this.Changes(); }

        public List<string> Changes()
        {
            long now = Volatile.Read(ref s_changeClock);
            var changed = new List<string>();
            var gone = new HashSet<string>(StringComparer.Ordinal); // What was below a removed or replaced name, until it is seen again.
            var first = new Dictionary<Node, string>(ReferenceEqualityComparer.Instance);
            var root = this._fs._root;
            this.Visit(root, "/", this._seen == long.MaxValue || !ReferenceEquals(this._known["/"].Node, root), changed, gone, first);
            foreach (var p in gone) { this._known.Remove(p); this._names.Remove(p); changed.Add(p); }
            this._seen = now;
            changed.Sort(StringComparer.Ordinal);
            return changed;
        }

        private void Visit(Node n, string path, bool moved, List<string> changed, HashSet<string> gone, Dictionary<Node, string> first)
        {
            string? hard = null;
            if (n.Nlink > 1 && !first.TryAdd(n, path))
            {
                hard = first[n];
            }

            if (moved || n.Changed > this._seen || n.Nlink > 1)
            {
                var e = EntryOf(n, path, hard);
                if (!this._known.TryGetValue(path, out var old) || old.Entry != e)
                {
                    changed.Add(path);
                }

                this._known[path] = (e, n);
                gone.Remove(path);
            }
            if (n is not Dir d)
            {
                if (moved)
                {
                    this._names.Remove(path); // It may have been a directory.
                }

                return;
            }
            if (!moved && d.Listed <= this._seen)
            {
                foreach (var (name, child) in this._names[path]) // The same names as last time, without walking the sorted tree.
                {
                    if (child is Dir || child.Changed > this._seen || child.Nlink > 1)
                    {
                        this.Visit(child, Child(path, name), false, changed, gone, first);
                    }
                }

                return;
            }
            // Names were gained, lost or replaced, so merge the sorted lists from before and now.
            var before = this._names.GetValueOrDefault(path) ?? [];
            var now = new (string Name, Node Node)[d.Children.Count];
            int i = 0, j = 0;
            foreach (var (name, child) in d.Children)
            {
                now[j++] = (name, child);
                while (i < before.Length && string.CompareOrdinal(before[i].Name, name) < 0)
                {
                    this.Gone(Child(path, before[i++].Name), gone);
                }

                bool had = i < before.Length && before[i].Name == name, same = had && ReferenceEquals(before[i].Node, child);
                if (had)
                {
                    i++;
                }

                if (!(moved || !same || child is Dir || child.Changed > this._seen || child.Nlink > 1))
                {
                    continue;
                }

                var p = Child(path, name);
                if (had && (moved || !same))
                {
                    this.Gone(p, gone); // It was replaced, so what was below it is gone unless seen again.
                }

                this.Visit(child, p, moved || !same, changed, gone, first);
            }
            while (i < before.Length)
            {
                this.Gone(Child(path, before[i++].Name), gone);
            }

            this._names[path] = now;
        }

        private void Gone(string path, HashSet<string> gone)
        {
            gone.Add(path);
            if (this._names.TryGetValue(path, out var names))
            {
                foreach (var (name, _) in names)
                {
                    this.Gone(Child(path, name), gone);
                }
            }
        }
    }

    /// <summary>
    /// Adds a snapshot entry; "/" sets the root's attributes. The entry's parent must already be a directory reached without
    /// symbolic links (so an entry can't land anywhere but its own path), and the name must be free.
    /// </summary>
    internal void Put(Entry e)
    {
        if (e.Path == "/" && !e.IsDirectory)
        {
            throw new ShellException("/: Not a directory");
        }

        if (e.LinkTarget is { } t && (t.Length is 0 or > 4096 || t.Contains('\0')))
        {
            throw new ShellException($"{e.Path}: bad link target");
        }

        Node? Plain(string path)
        {
            Node cur = this._root;
            foreach (var seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (cur is not Dir d || !d.Children.TryGetValue(seg, out cur!))
                {
                    return null;
                }
            }

            return cur;
        }
        if (e.HardLink != null)
        {
            if (Plain(e.HardLink) is not { } same || same is Dir)
            {
                throw new ShellException($"{e.Path}: hard link to {e.HardLink}, which is not an earlier file");
            }

            if (Plain(GetParent(e.Path)) is not Dir dir)
            {
                throw new ShellException($"{e.Path}: parent is not a directory");
            }

            if (!dir.Children.TryAdd(GetName(e.Path), same))
            {
                throw new ShellException($"{e.Path}: {CommandSpec.Errno.EEXIST}");
            }

            same.Nlink++;
            return;
        }
        Node node = e.IsDirectory ? (e.Path == "/" ? this._root : new Dir())
            : e.LinkTarget != null ? new LinkNode { Target = e.LinkTarget }
            : new FileNode { Content = e.Text ?? "", Data = e.Data, ReportedSize = e.ReportedSize, Size = e.Data?.Length ?? System.Text.Encoding.UTF8.GetByteCount(e.Text ?? "") };
        node.Mode = e.Mode;
        node.Owner = e.Owner;
        node.Modified = e.Modified;
        node.Label = e.Label;
        if (e.Path == "/")
        {
            return;
        }

        if (Plain(GetParent(e.Path)) is not Dir parent)
        {
            throw new ShellException($"{e.Path}: parent is not a directory");
        }

        if (!parent.Children.TryAdd(GetName(e.Path), node))
        {
            throw new ShellException($"{e.Path}: {CommandSpec.Errno.EEXIST}");
        }

        this.UsedBytes += TreeSize(node);
    }

    /// <summary>
    /// Changes the permission bits. While access is restricted, only the owner may do this.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="mode">The new permission bits; only the low 12 bits are kept.</param>
    /// <exception cref="ShellException">The path can't be reached, or the current user does not own it.</exception>
    public void Chmod(string path, int mode)
    {
        var node = this.Find(path, out var why) ?? throw new ShellException($"cannot access '{path}': {why}");
        if (this.Restricted && node.Owner != this.RunAs)
        {
            throw new ShellException($"changing permissions of '{path}': {CommandSpec.Errno.EPERM}");
        }

        node.Mode = mode & 0xFFF;
    }

    /// <summary>
    /// Changes the owner of a path. Only unrestricted callers may do this.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <param name="owner">The new owner's user name.</param>
    /// <param name="recursive"><see langword="true"/> to change everything below the path too.</param>
    /// <exception cref="ShellException">The path can't be reached, or access is restricted.</exception>
    public void SetOwner(string path, string owner, bool recursive = false)
    {
        var node = this.Find(path, out var why) ?? throw new ShellException($"cannot access '{path}': {why}");
        if (this.Restricted)
        {
            throw new ShellException($"changing ownership of '{path}': {CommandSpec.Errno.EPERM}");
        }

        void Apply(Node n)
        {
            n.Owner = owner;
            if (recursive && n is Dir d)
            {
                foreach (var c in d.Children.Values)
                {
                    Apply(c);
                }
            }
        }
        Apply(node);
    }
}
