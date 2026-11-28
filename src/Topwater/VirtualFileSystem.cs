// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Topwater;

/// <summary>Thrown by commands and the filesystem; becomes "cmd: message" on stderr with the given exit code.</summary>
public class ShellException(string message, int exitCode = 1) : Exception(message)
{
    /// <summary>The exit status the command ends with.</summary>
    public int ExitCode { get; } = exitCode;
}

/// <summary>A bad command line: printed with GNU's "Try 'cmd --help'" hint; exits 1, or 2 for ls, grep, sort and diff.</summary>
public sealed class UsageException(string message) : ShellException(message, 1);

/// <param name="Mode">Unix permission bits, e.g. 0x1ED (0755).</param>
/// <param name="Links">Hard links: 1 for a file (more after `ln`); 2 plus one per subdirectory for a directory, as on ext4.</param>
/// <param name="LinkTarget">For a symbolic link (a stat that didn't follow it): the path it holds. Its Size is that path's length in bytes.</param>
public readonly record struct FileStat(bool IsDirectory, long Size, DateTime Modified, int Mode, string Owner, int Links = 1, string? LinkTarget = null)
{
    /// <summary>True for a symbolic link (a stat that did not follow it).</summary>
    public bool IsSymlink => this.LinkTarget != null;

    /// <summary>512-byte blocks in use, as `stat %b` and `ls -s` count them: whole 4 KiB filesystem blocks.</summary>
    public long Blocks => this.IsSymlink ? 0 : (this.Size + 4095) / 4096 * 8; // a short link lives in its inode: no blocks
}

/// <summary>
/// In-memory Unix-style filesystem with owners and permission bits. All paths are absolute or resolved against "/".
/// Calls from your app are unrestricted (root). While the shell runs the agent's commands it sets <see cref="RunAs"/>,
/// so the agent is an ordinary user: it can't write to root-owned places such as /etc or /usr/bin.
/// Apps can "mount" data for the agent by writing files, e.g. <c>fs.WriteAllText("/data/orders.json", json)</c>;
/// new files belong to the owner of the directory they're created in.
/// Binary files (<see cref="WriteAllBytes"/>, <see cref="AddDocument(string, byte[], bool)"/>) keep their exact bytes; the text API reads them as lossy UTF-8.
/// shortcut: no groups, no locking; add them if group permissions or concurrent shells are needed.
/// </summary>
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
        public int Nlink { get => this._nlink; set { this._nlink = value; this.Touch(); } } // names this file or link has (hard links); unused for directories
        /// <summary>When this node (or a directory's list of names) last changed, on <see cref="s_changeClock"/>.</summary>
        public long Changed = Interlocked.Increment(ref s_changeClock);
        public void Touch() => this.Changed = Interlocked.Increment(ref s_changeClock);
    }
    /// <summary>Counts changes to every filesystem's nodes, so a <see cref="ChangeTracker"/> visits only what moved since it last looked.</summary>
    private static long s_changeClock;
    internal sealed class Dir : Node
    {
        public readonly Names Children;
        public long Listed = Interlocked.Increment(ref s_changeClock); // when a name was last added, removed or replaced
        /// <summary>A mounted directory not listed yet (Mounts.cs): called when it is looked into; notes it and returns why it can't be.</summary>
        public Func<Dir, string>? Unlisted;
        public Dir() => this.Children = new(this);
    }
    /// <summary>A directory's names; adding, removing or replacing one marks the directory's list changed.</summary>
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
        /// <summary>A mounted file not fetched yet (Mounts.cs): called with the node and the path asked before its content is read, appended to or copied; it fills the node in or throws.</summary>
        public Action<FileNode, string>? Loader;
        private string? _text = "";
        private System.Text.StringBuilder? _appended; // `>>` writes accumulate here, so append loops stay linear
        private byte[]? _data;
        private long? _reportedSize;
        private long _size;
        public string Content
        {
            // the builder is dropped once read, so a file isn't held twice; the next append copies it once (as the read did)
            get { if (this._text == null) { this._text = this._appended!.ToString(); this._appended = null; } return this._text; }
            set { this._text = value; this._appended = null; this.Touch(); }
        }
        public byte[]? Data { get => this._data; set { this._data = value; this.Touch(); } } // set for binary files; Content is then unused
        public long? ReportedSize { get => this._reportedSize; set { this._reportedSize = value; this.Touch(); } } // what `ls -l` and `stat` show for a program stub, whose real content is a few bytes
        public long Size { get => this._size; set { this._size = value; this.Touch(); } } // real bytes held, as counted against the filesystem's capacity
        public byte[] Raw => this.Data ?? System.Text.Encoding.UTF8.GetBytes(this.Content);

        /// <param name="reserve">Called with the change in size before anything changes; throws to refuse the write.</param>
        public void Store(string? text, byte[]? bytes, bool append, Action<long> reserve)
        {
            if (this.Loader != null) { this.Loader = null; this.ReportedSize = null; } // replaced (the caller loaded it first if appending)
            if (bytes == null && ByteText.HasEscapes(text))
            {
                bytes = ByteText.Encode(text!); // binary that came through a pipe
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

    /// <summary>The permission bits of a new file: 0644.</summary>
    public const int DefaultFileMode = 0b110_100_100; // 0644
    /// <summary>The permission bits of a new directory: 0755.</summary>
    public const int DefaultDirMode = 0b111_101_101;  // 0755

    /// <summary>The shell's umask: bits taken away from what the agent's commands create (your own calls create 0644 and 0755).</summary>
    internal int Umask { get; set; } = 0b000_010_010; // 0022
    private int Masked(int mode) => mode & ~(this.RunAs == null ? 0b000_010_010 : this.Umask);

    private Dir _root = new() { Mode = DefaultDirMode };

    /// <summary>Where new modification times come from: the owning shell's clock (virtual when ShellOptions.StartTime is set).</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Most bytes the files may hold in total; the agent's writes past it fail with "No space left on device".
    /// Writes from your app are counted but never refused. <see cref="Shell"/> sets it from <see cref="ShellOptions.MaxFileSystemBytes"/>.</summary>
    public long Capacity { get; set; } = long.MaxValue;

    /// <summary>Bytes all files hold now (what `df` reports as used).</summary>
    public long UsedBytes { get; internal set; }

    /// <summary>Counts a change in stored bytes, refusing growth past <see cref="Capacity"/> for the agent (RunAs set).</summary>
    private void Reserve(long delta, string path)
    {
        if (delta > 0 && this.RunAs != null && this.UsedBytes + delta > this.Capacity)
        {
            throw new ShellException($"{path}: {NoSpace}");
        }

        this.UsedBytes += delta;
    }

    internal const string NoSpace = CommandSpec.Errno.ENOSPC;

    /// <summary>Names (files, directories, links) the agent may fill the disk with: one per KB of <see cref="Capacity"/>, at
    /// least 10,000, four times what ext4 gives a disk that size. An empty file or directory holds no bytes but costs the host
    /// some 500 bytes of memory, so without a count a session could fill memory with them.</summary>
    private long MaxEntries => Math.Max(10_000, this.Capacity / 1024);
    private long _entries; // names created since the last count: an over-estimate, recounted when it passes the limit

    /// <summary>Counts <paramref name="n"/> new names for the agent (RunAs set), refusing them past <see cref="MaxEntries"/>.</summary>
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

    /// <summary>The longest real path a directory may have, as Linux's PATH_MAX. It bounds how deep a tree goes: rm -r, cp -r,
    /// snapshots and the change tracker walk trees by recursion, and mv could otherwise nest one below any path.</summary>
    internal const int MaxPath = 4095;

    /// <summary>Refuses a directory (or <paramref name="tree"/> moved there) whose real path, or a path below it, would pass <see cref="MaxPath"/>.</summary>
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

    /// <summary>Drops one name of each node in a tree being removed; returns the bytes freed (a file goes with its last name).</summary>
    private static long Unlink(Node n) => n switch
    {
        Dir d => d.Children.Values.Sum(Unlink),
        _ when --n.Nlink > 0 => 0,
        FileNode f => f.Size,
        _ => 0,
    };

    // async-local, so the app's own calls stay unrestricted while an agent command is awaiting (and concurrent shells sharing
    // this filesystem don't see each other's user); commands the app registers run inside the agent's flow, as the agent
    private readonly AsyncLocal<string?> _runAs = new();

    /// <summary>User the agent's commands run as, or null for unrestricted access (your app). Flows with the async
    /// call that sets it: <see cref="Shell.RunAsync"/> and the commands it runs see the agent; your other code doesn't.</summary>
    public string? RunAs { get => this._runAs.Value; set => this._runAs.Value = value; }

    private bool Restricted => this.RunAs is not null and not "root";
    private string? User => this.RunAs is "root" ? null : this.RunAs; // null: unrestricted

    /// <summary>Temporarily lifts <see cref="RunAs"/> restrictions (for shell internals).</summary>
    public IDisposable AsRoot()
    {
        var saved = this.RunAs;
        this.RunAs = null;
        return new Restore(() => this.RunAs = saved);
    }

    private sealed class Restore(Action a) : IDisposable { public void Dispose() => a(); }

    /// <summary>Resolves <paramref name="path"/> against <paramref name="cwd"/> and collapses "." and "..".</summary>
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

    /// <summary>The last segment of a path ("/" for the root).</summary>
    public static string GetName(string path) => Normalize("/", path) is var p && p == "/" ? "/" : p[(p.LastIndexOf('/') + 1)..];
    /// <summary>The directory that holds a path ("/" for the root and its children).</summary>
    public static string GetParent(string path) => Normalize("/", path) is var p && p.LastIndexOf('/') is var i and > 0 ? p[..i] : "/";

    /// <summary>"drwxr-xr-x" style rendering of a mode.</summary>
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
            chars[3] = chars[3] == 'x' ? 's' : 'S'; // setuid (04000)
        }

        if ((mode & 0x400) != 0)
        {
            chars[6] = chars[6] == 'x' ? 's' : 'S'; // setgid (02000)
        }

        if ((mode & 0x200) != 0)
        {
            chars[9] = chars[9] == 'x' ? 't' : 'T'; // sticky bit (01000)
        }

        return new string(chars);
    }

    /// <summary>"lrwxrwxrwx" for a symbolic link, else as <see cref="FormatMode(bool, int)"/>.</summary>
    public static string FormatMode(FileStat st) => st.IsSymlink ? "l" + FormatMode(false, st.Mode)[1..] : FormatMode(st.IsDirectory, st.Mode);

    /// <summary>Symbolic links followed in one lookup before it fails with <see cref="Loop"/>, as on Linux.</summary>
    private const int MaxLinkHops = 40;
    internal const string Loop = CommandSpec.Errno.ELOOP;

    /// <summary>Where a path leads: the directory holding (or that would hold) its last entry, that entry's name and node
    /// (null if absent), and its physical path. Parent is null when the path can't be reached (Why says why), and for "/".</summary>
    private readonly record struct Spot(Dir? Parent, string Name, Node? Node, string Real, string Why);

    /// <summary>Walks <paramref name="path"/>; like Linux, each directory passed through needs search (x) permission, symbolic
    /// links in the middle are followed (a relative one from the directory holding it), and the last one only when
    /// <paramref name="follow"/>. ".." goes up from where the walk really is. A loop fails after 40 links, never hangs.</summary>
    private Spot Walk(string path, bool follow = true)
    {
        var user = this.User;
        var chain = new List<(string Name, Dir Dir)> { ("", this._root) }; // the directories walked into, for ".." and the real path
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
        bool onFile = false; // a file was reached with more of the path to go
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
            bool final = todo.All(t => t is "" or "."), bare = todo.Count == 0; // bare: no trailing slash, which would mean a directory
            if (!dir.Children.TryGetValue(seg, out var next))
            {
                return final ? new(bare ? dir : null, seg, null, Real(seg), CommandSpec.Errno.ENOENT) : Fail(CommandSpec.Errno.ENOENT);
            }

            if (next is LinkNode link && (!bare || follow))
            {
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

    /// <summary>Why <paramref name="path"/> can't be reached: "Permission denied", "Not a directory", "Too many levels of
    /// symbolic links" or "No such file or directory".</summary>
    internal string WhyMissing(string path, bool follow = true) => this.Find(path, out var why, follow) == null ? why : CommandSpec.Errno.ENOENT;

    /// <summary>Where an entry is created, removed or renamed: its directory (which needs search permission) and name. The last
    /// name is not followed, so this is the link itself when it is one.</summary>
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

    /// <summary>In a sticky directory (/tmp) only the entry's owner or the directory's may remove or rename the entry.</summary>
    private void RequireNotSticky(Dir dir, Node entry, string path)
    {
        if (this.User is { } u && (dir.Mode & 0x200) != 0 && entry.Owner != u && dir.Owner != u)
        {
            throw new ShellException($"{path}: {CommandSpec.Errno.EPERM}");
        }
    }

    /// <param name="follow">false: a symbolic link counts itself (lstat), even one whose target is missing.</param>
    public bool Exists(string path, bool follow = true) => this.Find(path, follow) != null;
    /// <summary>Whether the path is a directory.</summary>
    public bool IsDirectory(string path, bool follow = true) => this.Find(path, follow) is Dir;
    /// <summary>Whether the path is a regular file.</summary>
    public bool IsFile(string path, bool follow = true) => this.Find(path, follow) is FileNode;
    /// <summary>Whether the path itself is a symbolic link.</summary>
    public bool IsSymlink(string path) => this.Find(path, follow: false) is LinkNode;
    /// <summary>Whether the path exists and its permission bits let the current user read it.</summary>
    public bool CanRead(string path) => this.Find(path) is { } n && this.Allowed(n, 4);
    /// <summary>Whether the path exists and its permission bits let the current user write it.</summary>
    public bool CanWrite(string path) => this.Find(path) is { } n && this.Allowed(n, 2);
    /// <summary>Whether the path exists and its permission bits let the current user execute it.</summary>
    public bool CanExecute(string path) => this.Find(path) is { } n && this.Allowed(n, 1);

    /// <summary>Whether two paths lead to the same file or directory (`test -ef`): through hard or symbolic links.</summary>
    public bool SameFile(string a, string b, bool follow = true) => this.Find(a, follow) is { } n && ReferenceEquals(n, this.Find(b, follow));

    /// <param name="follow">false: a symbolic link's own status (lstat), with <see cref="FileStat.LinkTarget"/> set.</param>
    public FileStat Stat(string path, bool follow = true) => this.Find(path, out var why, follow) switch
    {
        Dir d => new(true, 4096, d.Modified, d.Mode, d.Owner, 2 + d.Children.Values.Count(c => c is Dir)),
        FileNode f => new(false, f.ReportedSize ?? f.Data?.Length ?? System.Text.Encoding.UTF8.GetByteCount(f.Content), f.Modified, f.Mode, f.Owner, f.Nlink),
        LinkNode l => new(false, System.Text.Encoding.UTF8.GetByteCount(l.Target), l.Modified, l.Mode, l.Owner, l.Nlink, l.Target),
        _ => throw new ShellException($"{path}: {why}"),
    };

    /// <summary>The path a symbolic link holds (`readlink`); "Invalid argument" for anything else.</summary>
    public string ReadLink(string path) => this.Find(path, out var why, follow: false) switch
    {
        LinkNode l => l.Target,
        null => throw new ShellException($"{path}: {why}"),
        _ => throw new ShellException($"{path}: {CommandSpec.Errno.EINVAL}"),
    };

    /// <summary>The physical absolute path with every symbolic link resolved (`realpath`, `pwd -P`). With
    /// <paramref name="existing"/> false the last name may be missing (`readlink -f`). Null, with <paramref name="why"/>,
    /// when it can't be resolved.</summary>
    public string? RealPath(string path, out string why, bool existing = true)
    {
        var spot = this.Walk(path);
        why = spot.Why is "" ? CommandSpec.Errno.ENOENT : spot.Why;
        return spot.Node != null || (!existing && spot.Parent != null) ? spot.Real : null;
    }

    /// <summary>Like <see cref="Normalize"/>, but ".." leaves where the path so far really is, after its symbolic links, as
    /// the kernel resolves it (the shell's cwd itself stays logical, as bash keeps it).</summary>
    public string NormalizePhysical(string cwd, string path)
    {
        var full = path.StartsWith('/') ? path : cwd.TrimEnd('/') + "/" + path;
        // "." or ".." last names a directory itself, never a link to it (a logical cwd may be reached through one)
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

    /// <summary>Creates a symbolic link at <paramref name="path"/> holding <paramref name="target"/> (`ln -s`), which need not exist.</summary>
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
        this.ReserveEntries(1, path);
        spot.Parent!.Children[spot.Name] = new LinkNode { Target = target, Owner = this.RunAs ?? spot.Parent.Owner, Mode = 0x1FF, Modified = this.Clock() };
        spot.Parent.Modified = this.Clock();
    }

    /// <summary>Gives <paramref name="existing"/> a second name, <paramref name="path"/> (`ln`). With <paramref name="follow"/>
    /// false a symbolic link is linked itself. Like Linux with protected_hardlinks, the agent may only link files it owns or
    /// can read and write.</summary>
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

        this.ReserveEntries(1, path);
        node.Nlink++;
        spot.Parent!.Children[spot.Name] = node;
        spot.Parent.Modified = this.Clock();
    }

    /// <summary>Reads a file as UTF-8 text. Throws <see cref="ShellException"/> when it is missing, a directory or unreadable.</summary>
    public string ReadAllText(string path) => this.ReadNode(path) is var f && f.Data == null ? f.Content : System.Text.Encoding.UTF8.GetString(f.Data);

    /// <summary>What `cat` and `&lt;` put on a pipe: like <see cref="ReadAllText"/>, but a binary file's bytes survive (see <see cref="ByteText"/>).</summary>
    internal string ReadPipeText(string path) => this.ReadNode(path) is var f && f.Data == null ? f.Content : ByteText.Decode(f.Data);

    /// <summary>The file's exact bytes (UTF-8 for files written as text).</summary>
    public byte[] ReadAllBytes(string path) => this.ReadNode(path) is var f && f.Data != null ? (byte[])f.Data.Clone() : f.Raw;

    private FileNode ReadNode(string path)
    {
        switch (this.Find(path, out var why))
        {
            case FileNode f: this.Require(f, 4, path); f.Loader?.Invoke(f, path); return f;
            case Dir: throw new ShellException($"{path}: {CommandSpec.Errno.EISDIR}");
            default: throw new ShellException($"{path}: {why}");
        }
    }

    /// <summary>Creates or replaces a file with the text, stored as UTF-8.</summary>
    public void WriteAllText(string path, string content) => this.Write(path, content, null, append: false);
    /// <summary>Adds the text to the end of a file, creating it when missing.</summary>
    public void AppendAllText(string path, string content) => this.Write(path, content, null, append: true);
    /// <summary>Creates or replaces a file with a copy of the bytes.</summary>
    public void WriteAllBytes(string path, byte[] data) => this.Write(path, null, (byte[])data.Clone(), append: false);

    /// <summary>Mounts a real document from the host for the agent; see <see cref="AddDocument(string, byte[], bool)"/>.</summary>
    public void AddDocument(string vfsPath, string hostPath, bool alsoMarkdown = false) => this.AddDocument(vfsPath, File.ReadAllBytes(hostPath), alsoMarkdown);

    /// <summary>Stores a document's bytes at <paramref name="vfsPath"/> (creating parent directories); with
    /// <paramref name="alsoMarkdown"/>, also writes its Markdown conversion to "&lt;vfsPath&gt;.md".</summary>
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

        var spot = this.Walk(path); // through a symbolic link, even a dangling one: its target is written or created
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

            f.Store(content, data, append, d => this.Reserve(d, path));
            f.Modified = this.Clock();
        }
        else
        {
            this.Require(dir, 2, path);
            this.ReserveEntries(1, path);
            var file = new FileNode { Owner = this.RunAs ?? dir.Owner, Mode = this.Masked(0b110_110_110), Modified = this.Clock() };
            file.Store(content, data, false, d => this.Reserve(d, path));
            dir.Children[spot.Name] = file;
        }
        dir.Modified = this.Clock();
    }

    /// <summary>Back-dates a path (and optionally everything under it), so system files don't all look brand new.</summary>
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

    /// <summary>Sets a modification time (tar and unzip restoring one); as with utime(2), only the owner may.</summary>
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

    /// <summary>Sets a file's modification time to now, creating an empty file when it is missing.</summary>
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

    /// <summary>Creates a directory; with <paramref name="parents"/>, any missing parents too (<c>mkdir -p</c>).</summary>
    public void CreateDirectory(string path, bool parents = false)
    {
        path = Normalize("/", path);
        RequireDepth(path, null, path); // before making parents: each one is a walk of the whole path
        if (this.Find(path, follow: false) != null) // a symbolic link counts, even a dangling one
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
                made.Mode |= 0b011_000_000; // mkdir -p: a parent it makes stays writable and searchable by its owner
            }
        }
        var spot = this.Place(path);
        this.Require(spot.Parent!, 2, path);
        RequireDepth(spot.Real, null, path); // through a link the real path can be longer
        this.ReserveEntries(1, path);
        spot.Parent!.Children[spot.Name] = new Dir { Owner = this.RunAs ?? spot.Parent.Owner, Mode = this.Masked(0b111_111_111), Modified = this.Clock() };
        spot.Parent.Modified = this.Clock();
    }

    /// <summary>Entry names in a directory, sorted ordinally.</summary>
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

                return d.Children.Keys.ToList();
            case null: throw new ShellException($"{path}: {why}");
            default: throw new ShellException($"{path}: {CommandSpec.Errno.ENOTDIR}");
        }
    }

    /// <summary>Removes an entry (a symbolic link itself, never what it leads to); <paramref name="recursive"/> for a
    /// directory with entries, whose links are removed, not followed.</summary>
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
            throw new ShellException($"{path}: {u(ud)}"); // what is in it is not known yet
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
        parent.Children.Remove(spot.Name);
        this.UsedBytes -= Unlink(node);
    }

    // shortcut: all or nothing, naming the first entry that can't go; real rm -r removes what it can.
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

    /// <summary>Copies a file or tree. While restricted, anything unreadable fails the whole copy; see the overload.</summary>
    public void Copy(string source, string dest) => this.Copy(source, dest, (p, _) => throw new ShellException($"{p}: {CommandSpec.Errno.EACCES}"));

    /// <summary>Like `cp -r`: entries the user can't read are skipped and passed to <paramref name="denied"/> (path, is directory).</summary>
    /// <param name="followTop">Copy what <paramref name="source"/> leads to when it is a symbolic link (cp without -r, or -H),
    /// rather than the link.</param>
    /// <param name="followAll">Copy what every symbolic link in the tree leads to (cp -L); a link back into a directory being
    /// copied goes to <paramref name="broken"/> as "cyclic", one leading nowhere with its reason.</param>
    /// <param name="broken">(path, reason) for a link -L can't copy; null to throw.</param>
    /// <param name="tick">Called for each entry copied: the caller's time limit (links can make a copy far bigger than the tree).</param>
    /// <param name="preserve">cp -p: the copies keep their sources' modes and times; otherwise the umask applies and the time is now.</param>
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

        var target = place.Node is LinkNode ? this.Find(dest) : place.Node; // a file is copied through a link onto its target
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
        var copying = new HashSet<Dir>(ReferenceEqualityComparer.Instance); // directories on the way down, so -L can't loop
        long cloned = 0;
        broken ??= (p, reason) => throw new ShellException($"{p}: {reason}");
        Node? Clone(Node n, string path, int at)
        {
            if (n is LinkNode l)
            {
                if (!followAll)
                {
                    return new LinkNode { Target = l.Target, Owner = this.RunAs ?? parent.Owner, Mode = l.Mode, Modified = this.Clock() };
                }

                if (this.Find(path, out var reason) is not { } to) { broken(path, reason); return null; }
                n = to;
            }
            // a directory already being copied further up, reached through a link (even one higher up), as cp -L reports it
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
                // the copy is built before it is stored: links can make it far bigger than the tree, so charge it as it grows
                if (this.RunAs != null && this.UsedBytes + (cloned += f.Size) > this.Capacity)
                {
                    throw new ShellException($"{dest}: {NoSpace}");
                }

                return new FileNode { Content = f.Content, Data = f.Data, Size = f.Size, Owner = this.RunAs ?? parent.Owner, Mode = preserve ? f.Mode : this.Masked(f.Mode) & ~0xC00, Modified = preserve ? f.Modified : this.Clock() };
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

            var copy = new Dir { Owner = this.RunAs ?? parent.Owner, Mode = preserve ? n.Mode : this.Masked(n.Mode), Modified = preserve ? n.Modified : this.Clock() };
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
        // copying onto an existing file writes into it, keeping its owner and mode, as cp does
        if (target is FileNode tf && clone is FileNode cf)
        {
            tf.Store(cf.Content, cf.Data, false, d => this.Reserve(d, dest));
            tf.Modified = cf.Modified;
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
        }
    }

    /// <summary>Renames an entry; a symbolic link is moved itself, and a link at <paramref name="dest"/> is replaced, not followed.</summary>
    public void Move(string source, string dest)
    {
        source = Normalize("/", source);
        dest = Normalize("/", dest);
        var node = this.Find(source, out var why, follow: false) ?? throw new ShellException($"{source}: {why}");
        var from = this.Place(source);
        var to = this.Place(dest);
        // by real paths: through a link, a directory could otherwise be moved into itself and cut off from the tree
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
            return; // two hard links of one file: rename(2) leaves both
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
            this.Require(node, 2, source); // its ".." entry changes
        }

        this.RequireNotSticky(from.Parent!, node, source);
        if (existing != null)
        {
            this.RequireNotSticky(target, existing, dest);
        }

        from.Parent!.Children.Remove(from.Name);
        if (existing != null)
        {
            this.UsedBytes -= Unlink(existing);
        }

        target.Children[to.Name] = node;
    }

    // ---------- snapshots ----------

    /// <summary>One entry as a snapshot sees it: a directory, a file holding <paramref name="Text"/> or (binary) <paramref name="Data"/>,
    /// or a symbolic link holding <paramref name="LinkTarget"/>. <paramref name="HardLink"/>: an earlier entry's path that this
    /// one is another name of (the entry still carries the content).</summary>
    internal readonly record struct Entry(string Path, bool IsDirectory, int Mode, string Owner, DateTime Modified, string? Text = null, byte[]? Data = null,
        long? ReportedSize = null, string? LinkTarget = null, string? HardLink = null);

    /// <summary>A detached copy of the tree. Contents (strings and byte arrays, never changed in place) are shared, not copied.</summary>
    internal VirtualFileSystem Clone() => new() { _root = (Dir)CloneNode(this._root, new(ReferenceEqualityComparer.Instance)), UsedBytes = this.UsedBytes, Capacity = this.Capacity, Umask = this.Umask };

    /// <summary>Replaces this tree with a copy of <paramref name="source"/>'s, keeping <see cref="Capacity"/>.</summary>
    internal void ReplaceWith(VirtualFileSystem source)
    {
        this._root = (Dir)CloneNode(source._root, new(ReferenceEqualityComparer.Instance));
        this.UsedBytes = source.UsedBytes;
    }

    /// <param name="copies">Nodes with several names already copied, so hard links stay one node.</param>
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
        (copy.Mode, copy.Owner, copy.Modified, copy.Nlink) = (n.Mode, n.Owner, n.Modified, n.Nlink);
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

    /// <summary>Every entry, parents before children, "/" first.</summary>
    internal IEnumerable<Entry> Entries()
    {
        var first = new Dictionary<Node, string>(ReferenceEqualityComparer.Instance); // where each hard-linked node was seen first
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
        FileNode f => new(path, false, f.Mode, f.Owner, f.Modified, f.Data == null ? f.Content : null, f.Data, f.ReportedSize, HardLink: hard),
        LinkNode l => new(path, false, l.Mode, l.Owner, l.Modified, LinkTarget: l.Target, HardLink: hard),
        _ => new(path, true, n.Mode, n.Owner, n.Modified),
    };

    /// <summary>
    /// The paths whose entry (as <see cref="Entries"/> gives it) changed since the tracker last looked, sorted: the same list
    /// as comparing two snapshots, without copying the tree. Each look walks the nodes but builds entries only for nodes
    /// changed since (<see cref="Node.Changed"/>), names a directory gained or replaced, and hard-linked files, whose first
    /// name can move when another name changes.
    /// </summary>
    internal sealed class ChangeTracker
    {
        private readonly VirtualFileSystem _fs;
        private long _seen = long.MaxValue; // the first look sees everything as new
        private readonly Dictionary<string, (Entry Entry, Node Node)> _known = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Name, Node Node)[]> _names = new(StringComparer.Ordinal); // each directory's names when last looked at

        public ChangeTracker(VirtualFileSystem fs) { this._fs = fs; this.Changes(); }

        public List<string> Changes()
        {
            long now = Volatile.Read(ref s_changeClock);
            var changed = new List<string>();
            var gone = new HashSet<string>(StringComparer.Ordinal); // what was below a removed or replaced name, until seen again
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
                    this._names.Remove(path); // it may have been a directory
                }

                return;
            }
            if (!moved && d.Listed <= this._seen)
            {
                foreach (var (name, child) in this._names[path]) // the same names as last time, without walking the sorted tree
                {
                    if (child is Dir || child.Changed > this._seen || child.Nlink > 1)
                    {
                        this.Visit(child, Child(path, name), false, changed, gone, first);
                    }
                }

                return;
            }
            // names gained, lost or replaced: merge the sorted lists of before and now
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
                    this.Gone(p, gone); // replaced: what was below it is gone unless seen again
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

    /// <summary>Adds a snapshot entry ("/" sets the root's attributes). Its parent must already be a directory, reached without
    /// symbolic links (so an entry can't land anywhere but its own path), and the name free.</summary>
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

    /// <summary>Changes permission bits. While restricted, only the owner may do this.</summary>
    public void Chmod(string path, int mode)
    {
        var node = this.Find(path, out var why) ?? throw new ShellException($"cannot access '{path}': {why}");
        if (this.Restricted && node.Owner != this.RunAs)
        {
            throw new ShellException($"changing permissions of '{path}': {CommandSpec.Errno.EPERM}");
        }

        node.Mode = mode & 0xFFF;
    }

    /// <summary>Changes the owner (and, with <paramref name="recursive"/>, everything below). Unrestricted callers only.</summary>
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
