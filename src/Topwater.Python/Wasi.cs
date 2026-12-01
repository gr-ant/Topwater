// Copyright (c) Grant Miller. Licensed under the MIT License.

// WASI preview1 over the shell's virtual filesystem, for the python3 command (PythonCommand.cs).
//
// The guest is bashkit's CPython build (assets/python-wasm). It reaches only what this file hands it: the virtual filesystem
// as the agent's user, the command's stdin and output, a clock and random bytes. There is no host filesystem, socket,
// process or thread API: sockets answer ENOTSUP and the guest's HTTP bridge is refused. Wasmtime's own WASI is never used
// (it maps real directories). See docs/python.md.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Wasmtime;

namespace Topwater.Python;

internal static class Wasi
{
    // ---------- artifacts and runtime ----------

    // assets/python-wasm/MANIFEST pins python.wasm.xz; this add-on carries the same module gzipped (tools/python-wasm), so it
    // checks the decompressed module, whose hash the design note gives
    internal const string ModuleSha256 = "71df1f2cf7b3dbc0ee56b7fc58243f6ae17d9d57cdbb50855598241a7a357600";
    internal const string StdlibSha256 = "a2fbfc15b11fe851fffe3a84369f4d8c73992904ea23bbc045d89373737e15ea";
    internal const string ModuleFile = "python.wasm.gz";
    internal const string StdlibFile = "python314.zip";
    internal const string StdlibPath = "/usr/local/lib/python314.zip"; // where the snapshot expects the stdlib; served from memory, read-only
    // CPython recurses in C (parser, repr, nested containers): the default 512 KB overflows before RecursionError. 2 MB is the
    // most Wasmtime's C API accepts (its async stack size, which .NET can't set); bashkit uses 4 MB.
    private const int MaxWasmStack = 2 << 20;
    internal const int ThreadStack = 32 << 20; // the native stack of the thread the guest runs on: wasm's stack plus the host's frames
    private static readonly TimeSpan s_epochTick = TimeSpan.FromMilliseconds(10); // how late a timed-out guest may notice

    /// <summary>One compiled interpreter per process and artifacts: the engine, the module, and a linker whose functions serve the
    /// guest of the thread that calls them. Each call gets a fresh store and instance.</summary>
    internal sealed class Runtime
    {
        public readonly Engine Engine;
        public readonly Module Module;
        public readonly Linker Linker;
        public readonly byte[] Stdlib;
        private int _calls;
        private bool _ticking;
        private readonly object _lock = new();

        public Runtime(string? cacheDir)
        {
            this.Stdlib = Load(StdlibFile);
            if (Sha256(this.Stdlib) != StdlibSha256)
            {
                throw new PythonUnavailableException($"{StdlibFile}: not the expected file (its sha256 differs)");
            }

            this.Engine = new Engine(new Config().WithEpochInterruption(true).WithMaximumStackSize(MaxWasmStack));
            var version = typeof(Engine).Assembly.GetName().Version?.ToString() ?? "unknown";
            var key = cacheDir is null ? null : CompileCache.Key(cacheDir, version);
            var cached = key is null ? null : Path.Combine(cacheDir!, $"python-{ModuleSha256[..16]}-wasmtime-{version}.cwasm");
            // A good cache file is used without unpacking the module: its HMAC's key names the pinned module's hash.
            var module = cached is null ? null : CompileCache.Load(this.Engine, cached, key!);
            if (module is null)
            {
                module = Module.FromBytes(this.Engine, "python", LoadModule());
                if (cached is not null)
                {
                    CompileCache.Store(cached, key!, module.Serialize());
                }
            }

            this.Module = module;
            this.Linker = new Linker(this.Engine);
            Define(this.Linker);
        }

        /// <summary>Keeps the epoch ticking while a call runs; stops when none does. One ticker at most, however calls start and end:
        /// each tick only makes the running guests look at the clock (the store's deadline callback), so a second would only waste.</summary>
        public IDisposable Ticking()
        {
            lock (this._lock)
            {
                this._calls++;
                if (!this._ticking)
                {
                    this._ticking = true;
                    new Thread(this.Tick) { IsBackground = true, Name = "topwater-python-epoch" }.Start();
                }
            }
            return new Done(() =>
            {
                lock (this._lock)
                {
                    this._calls--;
                }
            });
        }

        private void Tick()
        {
            while (true)
            {
                Thread.Sleep(s_epochTick);
                lock (this._lock)
                {
                    if (this._calls == 0)
                    {
                        this._ticking = false;
                        return;
                    }
                }

                this.Engine.IncrementEpoch();
            }
        }

        private sealed class Done(Action a) : IDisposable
        {
            public void Dispose() => a();
        }
    }

    private static readonly Dictionary<string, Runtime> s_runtimes = new(StringComparer.Ordinal);

    /// <summary>The process's compiled interpreter: the first call compiles it (seconds), later calls reuse it.</summary>
    internal static Runtime GetRuntime(string? cacheDir)
    {
        lock (s_runtimes)
        {
            if (!s_runtimes.TryGetValue(cacheDir ?? "", out var rt))
            {
                try
                {
                    rt = new Runtime(cacheDir);
                }
                catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or TypeInitializationException or EntryPointNotFoundException or WasmtimeException)
                {
                    // Wasmtime has no native library for this platform, or can't compile the module here
                    throw new PythonUnavailableException($"Wasmtime can't run here: {e.Message}", e);
                }

                s_runtimes[cacheDir ?? ""] = rt;
            }

            return rt;
        }
    }

    /// <summary>Forgets the compiled interpreter of one cache folder (tests of the compile cache).</summary>
    internal static void ForgetRuntime(string? cacheDir)
    {
        lock (s_runtimes)
        {
            s_runtimes.Remove(cacheDir ?? "");
        }
    }

    /// <summary>The module this assembly carries, unpacked and checked against its pinned hash.</summary>
    private static byte[] LoadModule()
    {
        byte[] wasm;
        try
        {
            using var unzip = new GZipStream(new MemoryStream(Load(ModuleFile)), CompressionMode.Decompress);
            using var raw = new MemoryStream();
            var chunk = new byte[1 << 16];
            for (int n; (n = unzip.Read(chunk)) > 0;)
            {
                if (raw.Length + n > MaxModule)
                {
                    throw new InvalidDataException(); // a bomb is refused before it fills memory
                }

                raw.Write(chunk, 0, n);
            }

            wasm = raw.ToArray();
        }
        catch (InvalidDataException)
        {
            wasm = [];
        }

        return Sha256(wasm) == ModuleSha256 ? wasm : throw new PythonUnavailableException($"{ModuleFile}: not the expected file (its sha256 differs)");
    }

    /// <summary>A file this assembly carries.</summary>
    private static byte[] Load(string name)
    {
        using var s = typeof(Wasi).Assembly.GetManifestResourceStream(name) ?? throw new PythonUnavailableException($"{name}: missing from the add-on");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private const int MaxModule = 64 << 20; // python.wasm is 19 MB; more from the gzip is not the module

    // ---------- guest state ----------

    // WASI preview1 errno values (not Linux's)
    internal const int Success = 0, E2BIG = 1, EACCES = 2, EBADF = 8, EEXIST = 20, EFAULT = 21, EFBIG = 22, EINVAL = 28, EIO = 29, EISDIR = 31, ELOOP = 32, EMFILE = 33;
    internal const int ENAMETOOLONG = 37, ENOENT = 44, ENOSPC = 51, ENOTDIR = 54, ENOTEMPTY = 55, ENOTSUP = 58, EPERM = 63, EROFS = 69, ESPIPE = 70, EXDEV = 75;
    private static readonly Dictionary<string, int> s_byText = new(StringComparer.Ordinal)
    {
        [CommandSpec.Errno.ENOENT] = ENOENT, [CommandSpec.Errno.EACCES] = EACCES, [CommandSpec.Errno.EPERM] = EPERM, [CommandSpec.Errno.ENOTDIR] = ENOTDIR,
        [CommandSpec.Errno.EISDIR] = EISDIR, [CommandSpec.Errno.EEXIST] = EEXIST, [CommandSpec.Errno.ENOTEMPTY] = ENOTEMPTY, [CommandSpec.Errno.EINVAL] = EINVAL,
        [CommandSpec.Errno.ENOSPC] = ENOSPC, [CommandSpec.Errno.EBADF] = EBADF, [CommandSpec.Errno.ELOOP] = ELOOP,
        [CommandSpec.Errno.ENAMETOOLONG] = ENAMETOOLONG, [CommandSpec.Errno.EXDEV] = EXDEV, ["Read-only file system"] = EROFS,
    };
    private static readonly Dictionary<int, string> s_text = s_byText.ToDictionary(kv => kv.Value, kv => kv.Key);

    private const byte FiletypeUnknown = 0, FiletypeDirectory = 3, FiletypeRegularFile = 4, FiletypeSymbolicLink = 7;
    private const int OflagsCreat = 1, OflagsDirectory = 2, OflagsExcl = 4, OflagsTrunc = 8;
    private const int FdflagsAppend = 1;
    private const int LookupSymlinkFollow = 1;
    private const long RightsFdRead = 1 << 1, RightsFdWrite = 1 << 6, RightsFdReaddir = 1 << 14, RightsAll = (1 << 30) - 1;
    private const int FstflagsMtim = 1 << 2, FstflagsMtimNow = 1 << 3;
    private const int ClockRealtime = 0, ClockMonotonic = 1;
    private const byte EventtypeClock = 0, EventtypeFdRead = 1, EventtypeFdWrite = 2;
    private const int SubclockflagsAbstime = 1;
    private const int RootFd = 3; // the one preopen, "/": the snapshot's wasi-libc cached exactly this table
    private const int MaxFds = 1024;
    private const int MaxPath = 4096;
    private const int MaxIovs = 1024;
    private const int MaxRandom = 1 << 20;
    private const int MaxFileBytes = 0x7FFFFFC7; // an open file is one MemoryStream, whose array holds at most Array.MaxLength bytes
    private static readonly TimeSpan s_maxSleepSlice = TimeSpan.FromMilliseconds(250);

    internal sealed class WasiException(int errno) : Exception(errno.ToString())
    {
        public int Errno { get; } = errno;
    }

    /// <summary>proc_exit: the guest ends the call with this status.</summary>
    internal sealed class ProcExitException(int code) : Exception("proc_exit")
    {
        public int Code { get; } = code;
    }

    /// <summary>The call's deadline passed (a sleep reached it, or the epoch found it): the guest is stopped.</summary>
    internal sealed class InterruptedException() : Exception("interrupted");

    /// <summary>stdout plus stderr passed the shell's string limit: the guest is stopped and the call ends as for any command.</summary>
    internal sealed class OutputFullException() : Exception("output full");

    /// <summary>A filesystem call for the guest: its result, or WasiException with the errno. A mounted file or folder the source has
    /// not been asked for yet is fetched (the host waits, within the call's time) and the call tried once more; a mount's failure is
    /// kept for the command to print after the program (the agent may run it again).</summary>
    private static T Fs<T>(Func<T> fn)
    {
        try
        {
            return fn();
        }
        catch (ShellException e)
        {
            var g = Current;
            bool mounted = g?.Fetch is not null;
            if (IsMiss(e) && mounted && g!.Fetch!())
            {
                if (g.TimedOut)
                {
                    throw new InterruptedException(); // cancelled or out of time while it waited: nothing more reaches the filesystem
                }

                try
                {
                    return fn();
                }
                catch (ShellException again)
                {
                    e = again;
                }
            }
            if (IsMiss(e) && mounted)
            {
                g!.Notes.Add(e.Message);
            }

            throw new WasiException(ErrnoOf(e));
        }
    }

    private static void Fs(Action fn) => Fs(() =>
    {
        fn();
        return 0;
    });

    private static string Tail(ShellException e) => e.Message[(e.Message.LastIndexOf(": ", StringComparison.Ordinal) is var i and >= 0 ? i + 2 : 0)..];

    private static readonly string[] s_missTexts = [CommandSpec.Message("mount", "notFetched"), CommandSpec.Message("mount", "notListed"), CommandSpec.Message("mount", "retry")];

    // The fixed end of a label refusal (Labels.cs CheckWrite), after the mount's accepted label.
    private static readonly string s_labelRefusal = CommandSpec.Message("mount", "labelBlocked", ("source", ""), ("label", ""), ("mount", ""), ("accepts", "\0")).Split('\0')[^1];

    /// <summary>A mounted file or folder the source has not been asked for yet: the only error worth a fetch and a retry.</summary>
    private static bool IsMiss(ShellException e) => s_missTexts.Any(t => e.Message.Contains(t, StringComparison.Ordinal));

    /// <summary>The WASI errno for a filesystem error, by its text ("path: Permission denied"): a label refusal is EACCES, as a
    /// mode is, and anything else (a mount's own failure) EIO.</summary>
    internal static int ErrnoOf(ShellException e) =>
        s_byText.TryGetValue(Tail(e), out var errno) ? errno : e.Message.EndsWith(s_labelRefusal, StringComparison.Ordinal) ? EACCES : EIO;

    internal static string ErrnoText(int errno) => s_text.GetValueOrDefault(errno, "Input/output error");

    /// <summary>A file's contents while the program has it open, shared by every descriptor on it (as one inode's are): saved at close
    /// and sync, and before a call names a path (stat, rename, link), so other names see what was written. Once the file was unlinked
    /// or replaced (Gone), its descriptors keep the contents, which are never saved.</summary>
    internal sealed class WasiNode(string path, MemoryStream data, long stored, long mtime, bool counted = true)
    {
        public string Path = path;
        public MemoryStream Data = data;
        public bool Dirty, Gone;
        public long Stored = stored, Mtime = mtime;
        public int Handles;
        public readonly bool Counted = counted; // in the buffer budget (the stdlib is not)

        /// <summary>The contents, writable (a file opened only for reading holds the filesystem's bytes as they are).</summary>
        public MemoryStream Writable()
        {
            if (!this.Data.CanWrite)
            {
                var copy = new MemoryStream();
                this.Data.Position = 0;
                this.Data.CopyTo(copy);
                this.Data = copy;
            }
            return this.Data;
        }
    }

    /// <summary>A descriptor on a file: its own position and mode over the shared contents.</summary>
    internal sealed class WasiFile
    {
        public readonly WasiNode Node;
        public long Pos;
        public readonly bool Read, Write;
        public bool Append;
        public string Name; // the real path this descriptor was opened under: another name of a hard-linked file keeps it alive

        public WasiFile(WasiNode node, bool read, bool write, bool append, string? name = null)
        {
            (this.Node, this.Read, this.Write, this.Append, this.Name) = (node, read, write, append, name ?? node.Path);
            node.Handles++;
        }

        public string Path => this.Node.Path;
        public MemoryStream Data => this.Node.Data;
        public bool Dirty { get => this.Node.Dirty; set => this.Node.Dirty = value; }
        public long Stored => this.Node.Stored;
        public long Mtime { get => this.Node.Mtime; set => this.Node.Mtime = value; }
    }

    internal sealed class WasiDir(string path)
    {
        public readonly string Path = path;
        public List<(byte[] Name, byte Kind, ulong Ino)>? Entries;
    }

    private static readonly object s_stdinFd = "stdin", s_stdoutFd = "stdout", s_stderrFd = "stderr", s_rootFd = "root";

    /// <summary>Everything one python3 call's instance can reach.</summary>
    internal sealed class Guest
    {
        public readonly VirtualFileSystem FileSystem;
        public readonly List<byte[]> Args, Env;
        public readonly byte[] Stdin;
        public int StdinPos;
        public readonly List<(int Fd, byte[] Data)> Output = []; // (1 or 2, bytes) in the order written, so 2>&1 keeps it
        public long Written;
        public readonly long OutputCap, MaxMemory;
        public readonly byte[] Stdlib;
        public readonly DateTime Deadline; // UTC
        public readonly CancellationToken Cancel; // `timeout` and the host's cancellation
        public readonly System.Diagnostics.Stopwatch Started = System.Diagnostics.Stopwatch.StartNew();
        public readonly List<object?> Fds = [s_stdinFd, s_stdoutFd, s_stderrFd, s_rootFd];
        public long Buffered; // bytes held in open files' buffers, at most MaxMemory in all
        public readonly Dictionary<string, WasiNode> Nodes = new(StringComparer.Ordinal); // open files by real path
        public byte[]? Pending;
        public readonly Func<bool>? Fetch; // fetches what mounts were asked for and missed; null: no mounts
        public readonly List<(string Path, int Errno)> WriteBackErrors = [];
        public readonly List<string> Notes = [];
        public Memory? Memory;

        public Guest(VirtualFileSystem fs, IEnumerable<string> args, IEnumerable<KeyValuePair<string, string>> env, byte[] stdin, long outputCap, long maxMemory,
            byte[] stdlib, DateTime deadline, CancellationToken cancel, Func<bool>? fetch = null)
        {
            this.FileSystem = fs;
            this.Args = [.. args.Select(a => ByteText.Encode(a.Replace("\0", "")))];
            this.Env = [.. env.Where(e => e.Key.Length > 0 && !e.Key.Contains('=') && !(e.Key + e.Value).Contains('\0')).Select(e => ByteText.Encode($"{e.Key}={e.Value}"))];
            this.Stdin = stdin;
            this.OutputCap = outputCap;
            this.MaxMemory = maxMemory;
            this.Stdlib = stdlib;
            this.Deadline = deadline;
            this.Cancel = cancel;
            this.Fetch = fetch;
        }

        public bool TimedOut => this.Cancel.IsCancellationRequested || DateTime.UtcNow >= this.Deadline;

        // -- descriptors --

        public int Alloc(object entry)
        {
            for (int i = RootFd + 1; i < this.Fds.Count; i++)
            {
                if (this.Fds[i] is null)
                {
                    this.Fds[i] = entry;
                    return i;
                }
            }

            if (this.Fds.Count >= MaxFds)
            {
                throw new WasiException(EMFILE);
            }

            this.Fds.Add(entry);
            return this.Fds.Count - 1;
        }

        public object Fd(int fd) => fd >= 0 && fd < this.Fds.Count && this.Fds[fd] is { } e ? e : throw new WasiException(EBADF);

        /// <summary>The absolute path for a guest path relative to a directory descriptor; ".." stops at "/" (the whole sandbox).</summary>
        public string Resolve(int dirfd, byte[] raw)
        {
            if (raw.Length == 0)
            {
                throw new WasiException(ENOENT);
            }

            if (raw.Length > MaxPath)
            {
                throw new WasiException(ENAMETOOLONG);
            }

            if (Array.IndexOf(raw, (byte)0) >= 0)
            {
                throw new WasiException(EINVAL);
            }

            var d = this.Fd(dirfd);
            var dbase = d == s_rootFd ? "/" : d is WasiDir dir ? dir.Path : throw new WasiException(ENOTDIR);
            return this.FileSystem.NormalizePhysical(dbase, ByteText.Decode(raw));
        }

        // -- files --

        public void Reserve(long extra)
        {
            if (this.Buffered + extra > this.MaxMemory)
            {
                throw new WasiException(ENOSPC);
            }

            this.Buffered += extra;
        }

        /// <summary>How large the file may grow: what the filesystem has free, plus what it holds of this file already.</summary>
        public long Room(WasiFile f) => this.FileSystem.RunAs is not null ? this.FileSystem.Capacity - this.FileSystem.UsedBytes + f.Stored : 1L << 62;

        /// <summary>The key of a path's open file: its real path (shortcut: hard links are separate keys, so two names of one file
        /// opened at once are two buffers; upgrade if programs do that).</summary>
        public string NodeKey(string path, bool follow = true)
        {
            if (follow)
            {
                return this.FileSystem.RealPath(path, out _, existing: false) ?? path;
            }

            var parent = VirtualFileSystem.GetParent(path);
            return (this.FileSystem.RealPath(parent, out _) ?? parent).TrimEnd('/') + "/" + path[(path.LastIndexOf('/') + 1)..];
        }

        public WasiFile Opened(string key, MemoryStream data, long stored, long mtime, bool read, bool write, bool append, string? name = null)
        {
            if (!this.Nodes.TryGetValue(key, out var node))
            {
                this.Reserve(data.Length);
                this.Nodes[key] = node = new WasiNode(key, data, stored, mtime);
            }

            return new WasiFile(node, read, write, append, name);
        }

        /// <summary>Before the name <paramref name="key"/> goes away (unlink, or a rename over it): another name an open descriptor
        /// of its buffer was opened under that is still the same file, which then carries the buffer; null when there is none.</summary>
        public string? OtherName(string key) => this.Nodes.TryGetValue(key, out var node)
            ? this.Fds.OfType<WasiFile>().Where(f => f.Node == node && f.Name != key).Select(f => f.Name)
                .FirstOrDefault(n => this.FileSystem.SameFile(n, key, follow: false))
            : null;

        public void Release(WasiFile f)
        {
            var node = f.Node;
            if (--node.Handles == 0 && node.Counted)
            {
                this.Buffered -= node.Data.Length;
                if (this.Nodes.TryGetValue(node.Path, out var n) && n == node)
                {
                    this.Nodes.Remove(node.Path);
                }
            }
        }

        public void Save(WasiNode node)
        {
            if (!node.Dirty || node.Gone)
            {
                return;
            }

            Fs(() => this.FileSystem.WriteAllBytes(node.Path, node.Data.ToArray()));
            node.Dirty = false;
            node.Stored = node.Data.Length;
        }

        /// <summary>Before a call names a path: open files' writes are saved, so its size, a rename or a link sees them. A save that
        /// fails is left for close or exit to report.</summary>
        public void Sync()
        {
            foreach (var node in this.Nodes.Values.ToList())
            {
                try
                {
                    this.Save(node);
                }
                catch (WasiException)
                {
                }
            }
        }

        /// <summary>The name key was unlinked or replaced. With <paramref name="other"/> (from <see cref="OtherName"/>) the file
        /// lives on under that name, which now carries the buffer; otherwise its open descriptors keep their contents, which are
        /// never saved.</summary>
        public void Detach(string key, string? other = null)
        {
            if (!this.Nodes.Remove(key, out var node))
            {
                return;
            }

            if (other is null)
            {
                node.Gone = true;
                return;
            }

            node.Path = other;
            this.Nodes[other] = node;
        }

        /// <summary>A rename: open files at src (or under it) are now at dst; one open at dst was replaced (and lives on as
        /// <paramref name="other"/>, if another name of it is open).</summary>
        public void Moved(string src, string dst, string? other = null)
        {
            this.Detach(dst, other);
            var under = src.TrimEnd('/') + "/";
            string Renamed(string p) => p == src || p.StartsWith(under, StringComparison.Ordinal) ? dst + p[src.Length..] : p;
            foreach (var key in this.Nodes.Keys.Where(k => Renamed(k) != k).ToList())
            {
                this.Nodes.Remove(key, out var node);
                node!.Path = Renamed(key);
                this.Nodes[node.Path] = node;
            }

            foreach (var f in this.Fds.OfType<WasiFile>())
            {
                f.Name = Renamed(f.Name);
            }
        }

        /// <summary>At exit: files the program wrote but never closed are saved, as a real process's are.</summary>
        public void FlushAll()
        {
            foreach (var node in this.Nodes.Values.ToList())
            {
                if (node.Dirty)
                {
                    try
                    {
                        this.Save(node);
                    }
                    catch (WasiException e)
                    {
                        this.WriteBackErrors.Add((node.Path, e.Errno));
                    }
                }
            }
        }

        public void WriteOutput(int fd, byte[] data)
        {
            if (this.Written + data.Length > this.OutputCap)
            {
                throw new OutputFullException();
            }

            this.Written += data.Length;
            this.Output.Add((fd, data));
        }
    }

    // ---------- wasi functions ----------

    [ThreadStatic] internal static Guest? s_current; // the guest of the call running on this thread: the linker is shared by every call
    private static Guest? Current => s_current;
    private static Guest G => s_current!;

    private static Memory Mem() => G.Memory ?? throw new WasiException(EFAULT);

    private static void Check(int ptr, int n)
    {
        if ((long)(uint)ptr + (uint)n > Mem().GetLength())
        {
            throw new WasiException(EFAULT);
        }
    }

    private static byte[] Read(int ptr, int n)
    {
        Check(ptr, n);
        return n == 0 ? [] : Mem().GetSpan((uint)ptr, (int)(uint)n).ToArray();
    }

    private static void Write(int ptr, ReadOnlySpan<byte> data)
    {
        var mem = Mem();
        long p = (uint)ptr;
        if (p + data.Length > mem.GetLength())
        {
            throw new WasiException(EFAULT);
        }

        if (data.Length > 0)
        {
            data.CopyTo(mem.GetSpan(p, data.Length));
        }
    }

    private static void U32(int ptr, long v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)v);
        Write(ptr, b);
    }

    private static void U64(int ptr, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, v);
        Write(ptr, b);
    }

    private static byte[] PathArg(int ptr, int n)
    {
        if ((uint)n > MaxPath)
        {
            throw new WasiException(ENAMETOOLONG);
        }

        return Read(ptr, n);
    }

    private static List<(int Ptr, int Len)> Iovs(int ptr, int count)
    {
        if (count < 0 || count > MaxIovs)
        {
            throw new WasiException(EINVAL);
        }

        var raw = Read(ptr, count * 8);
        var list = new List<(int, int)>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add((BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(i * 8)), BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(i * 8 + 4))));
        }

        return list;
    }

    private static void StringTable(List<byte[]> items, int ptrs, int buf)
    {
        var offsets = new byte[items.Count * 4];
        var blob = new MemoryStream();
        long at = (uint)buf;
        for (int i = 0; i < items.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(offsets.AsSpan(i * 4), (uint)(at + blob.Length));
            blob.Write(items[i]);
            blob.WriteByte(0);
        }
        Write(ptrs, offsets);
        Write(buf, blob.ToArray());
    }

    // shortcut: a SHA-256 prefix, where the Python port uses blake2b-8; inode numbers differ between ports (each is stable)
    private static ulong Ino(string path) => BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(ByteText.Encode(path))) | 1;

    private static byte[] Filestat(byte filetype, long size, long mtime, ulong ino, long nlink = 1)
    {
        var b = new byte[64];
        BinaryPrimitives.WriteUInt64LittleEndian(b, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), ino);
        b[16] = filetype;
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(24), nlink);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(32), size);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(40), mtime);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(48), mtime);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(56), mtime);
        return b;
    }

    private static long Ns(DateTime when) => (DateTime.SpecifyKind(when, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks * 100;

    private static long NowNs(Guest g) => Ns(g.FileSystem.Clock()); // the machine's clock: virtual when the shell has one

    private static byte[] StatPath(Guest g, string path, bool follow)
    {
        if (path == StdlibPath)
        {
            return Filestat(FiletypeRegularFile, g.Stdlib.Length, 0, Ino(path));
        }

        g.Sync();
        var st = Fs(() => g.FileSystem.Stat(path, follow));
        var kind = st.IsSymlink ? FiletypeSymbolicLink : st.IsDirectory ? FiletypeDirectory : FiletypeRegularFile;
        return Filestat(kind, st.Size, Ns(st.Modified), Ino(path), st.Links);
    }

    /// <summary>A WASI function: WasiException becomes its errno, success 0. Exits, timeouts and full output pass through.</summary>
    private static int E(Action fn)
    {
        try
        {
            fn();
            return Success;
        }
        catch (WasiException e)
        {
            return e.Errno;
        }
    }

    private static void ArgsSizesGet(int argc, int size)
    {
        U32(argc, G.Args.Count);
        U32(size, G.Args.Sum(a => a.Length + 1));
    }

    private static void EnvironSizesGet(int count, int size)
    {
        U32(count, G.Env.Count);
        U32(size, G.Env.Sum(e => e.Length + 1));
    }

    private static void ClockTimeGet(int clock, int @out)
    {
        long now = clock switch
        {
            ClockRealtime => NowNs(G),
            _ => MonotonicNs(G), // monotonic, process and thread CPU time: time since this call started
        };
        U64(@out, now);
    }

    private static long MonotonicNs(Guest g) => g.Started.Elapsed.Ticks * 100;

    private static void RandomGet(int buf, int n)
    {
        if (n < 0 || n > MaxRandom)
        {
            throw new WasiException(EINVAL);
        }

        Write(buf, RandomNumberGenerator.GetBytes(n));
    }

    private static void FdPrestatGet(int fd, int buf)
    {
        if (G.Fd(fd) != s_rootFd)
        {
            throw new WasiException(EBADF);
        }

        var b = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), 1);
        Write(buf, b);
    }

    private static void FdPrestatDirName(int fd, int buf, int n)
    {
        if (G.Fd(fd) != s_rootFd)
        {
            throw new WasiException(EBADF);
        }

        if (n < 1)
        {
            throw new WasiException(EINVAL);
        }

        Write(buf, "/"u8);
    }

    private static void FdFdstatGet(int fd, int buf)
    {
        var e = G.Fd(fd);
        (byte kind, int flags, long rights) = e == s_stdinFd ? (FiletypeUnknown, 0, RightsFdRead) // pipes, not terminals: isatty() is false
            : e == s_stdoutFd || e == s_stderrFd ? (FiletypeUnknown, 0, RightsFdWrite)
            : e is WasiFile f ? (FiletypeRegularFile, f.Append ? FdflagsAppend : 0, RightsAll)
            : (FiletypeDirectory, 0, RightsAll);
        var b = new byte[24];
        b[0] = kind;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), (ushort)flags);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(8), rights);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16), rights);
        Write(buf, b);
    }

    private static void FdFdstatSetFlags(int fd, int flags)
    {
        if (G.Fd(fd) is WasiFile f)
        {
            f.Append = (flags & FdflagsAppend) != 0;
        }
    }

    private static void FdFilestatGet(int fd, int buf)
    {
        var g = G;
        var e = g.Fd(fd);
        var data = e is WasiFile f ? Filestat(FiletypeRegularFile, f.Data.Length, f.Mtime, Ino(f.Path))
            : e == s_rootFd ? Filestat(FiletypeDirectory, 4096, 0, Ino("/"))
            : e is WasiDir d ? StatPath(g, d.Path, true)
            : Filestat(FiletypeUnknown, 0, 0, (ulong)fd + 1);
        Write(buf, data);
    }

    private static void FdFilestatSetSize(int fd, long size)
    {
        var g = G;
        if (g.Fd(fd) is not WasiFile f)
        {
            throw new WasiException(EINVAL);
        }

        if (!f.Write)
        {
            throw new WasiException(EBADF);
        }

        if (size < 0)
        {
            throw new WasiException(EINVAL);
        }

        if (size > g.Room(f) || size > MaxFileBytes)
        {
            throw new WasiException(EFBIG);
        }

        long current = f.Data.Length;
        g.Reserve(Math.Max(0, size - current));
        g.Buffered -= Math.Max(0, current - size);
        f.Node.Writable().SetLength(size); // extending fills with zeros
        f.Dirty = true;
    }

    private static int ReadInto(int fd, int iovsPtr, int n, long? offset)
    {
        var g = G;
        var iovs = Iovs(iovsPtr, n);
        foreach (var (ptr, length) in iovs)
        {
            Check(ptr, length); // every destination checked before anything is consumed, as read(2) does
        }

        long want = iovs.Sum(v => (long)(uint)v.Len);
        var e = g.Fd(fd);
        byte[] chunk;
        if (e == s_stdinFd)
        {
            if (offset is not null)
            {
                throw new WasiException(ESPIPE);
            }

            int take = (int)Math.Min(want, g.Stdin.Length - g.StdinPos);
            chunk = g.Stdin.AsSpan(g.StdinPos, take).ToArray();
            g.StdinPos += take;
        }
        else if (e is WasiFile f)
        {
            if (!f.Read)
            {
                throw new WasiException(EBADF);
            }

            long start = offset ?? f.Pos;
            int take = (int)Math.Max(0, Math.Min(want, f.Data.Length - start));
            chunk = new byte[take];
            if (take > 0)
            {
                f.Data.Position = start;
                f.Data.ReadExactly(chunk);
            }
            if (offset is null)
            {
                f.Pos = start + take;
            }
        }
        else if (e == s_stdoutFd || e == s_stderrFd)
        {
            throw new WasiException(EBADF);
        }
        else
        {
            throw new WasiException(EISDIR);
        }

        int done = 0;
        foreach (var (ptr, length) in iovs)
        {
            if (done >= chunk.Length)
            {
                break;
            }

            int piece = (int)Math.Min((uint)length, chunk.Length - done);
            Write(ptr, chunk.AsSpan(done, piece));
            done += piece;
        }
        return done;
    }

    internal static int WriteFrom(int fd, int iovsPtr, int n, long? offset)
    {
        var g = G;
        var iovs = Iovs(iovsPtr, n);
        foreach (var (ptr, length) in iovs)
        {
            Check(ptr, length); // every range checked before anything changes
        }

        long total = iovs.Sum(v => (long)(uint)v.Len);
        if (total > int.MaxValue)
        {
            throw new WasiException(EINVAL); // the result is an i32 count
        }

        // copied only once the destination has room: 1024 vectors over the whole memory would be terabytes
        var e = g.Fd(fd);
        if (e == s_stdoutFd || e == s_stderrFd)
        {
            if (offset is not null)
            {
                throw new WasiException(ESPIPE);
            }

            if (g.Written + total > g.OutputCap)
            {
                throw new OutputFullException();
            }

            var data = new MemoryStream((int)total);
            foreach (var (ptr, length) in iovs)
            {
                data.Write(Read(ptr, length));
            }

            g.WriteOutput(e == s_stdoutFd ? 1 : 2, data.ToArray());
            return (int)total;
        }
        if (e is not WasiFile f)
        {
            throw new WasiException(e == s_rootFd || e is WasiDir ? EISDIR : EBADF);
        }

        if (!f.Write)
        {
            throw new WasiException(EBADF);
        }

        long start = f.Append ? f.Data.Length : offset ?? f.Pos;
        if (start > long.MaxValue - total)
        {
            throw new WasiException(EFBIG);
        }

        long end = start + total;
        if (end > MaxFileBytes)
        {
            throw new WasiException(EFBIG);
        }

        if (end > f.Data.Length)
        {
            if (end > g.Room(f))
            {
                throw new WasiException(ENOSPC);
            }

            g.Reserve(end - f.Data.Length);
        }
        var stream = f.Node.Writable();
        stream.Position = start; // past the end: the gap fills with zeros
        foreach (var (ptr, length) in iovs)
        {
            stream.Write(Read(ptr, length));
        }

        f.Dirty = true;
        f.Mtime = NowNs(g);
        if (offset is null)
        {
            f.Pos = end;
        }

        return (int)total;
    }

    private static void FdSeek(int fd, long offset, int whence, int @out)
    {
        var e = G.Fd(fd);
        if (e == s_stdinFd || e == s_stdoutFd || e == s_stderrFd)
        {
            throw new WasiException(ESPIPE);
        }

        if (e is not WasiFile f)
        {
            throw new WasiException(EBADF);
        }

        long? origin = whence switch { 0 => 0, 1 => f.Pos, 2 => f.Data.Length, _ => null };
        if (origin is not { } o || o + offset < 0)
        {
            throw new WasiException(EINVAL);
        }

        f.Pos = o + offset;
        U64(@out, f.Pos);
    }

    private static void FdTell(int fd, int @out)
    {
        var e = G.Fd(fd);
        if (e == s_stdinFd || e == s_stdoutFd || e == s_stderrFd)
        {
            throw new WasiException(ESPIPE);
        }

        if (e is not WasiFile f)
        {
            throw new WasiException(EBADF);
        }

        U64(@out, f.Pos);
    }

    private static void FdClose(int fd)
    {
        var g = G;
        var e = g.Fd(fd);
        g.Fds[fd] = null;
        if (e is WasiFile f)
        {
            g.Release(f);
            g.Save(f.Node);
        }
    }

    private static void FdSync(int fd)
    {
        var g = G;
        if (g.Fd(fd) is WasiFile f)
        {
            g.Save(f.Node);
        }
    }

    private static List<(byte[] Name, byte Kind, ulong Ino)> Entries(Guest g, object d)
    {
        var path = d == s_rootFd ? "/" : ((WasiDir)d).Path;
        var output = new List<(byte[], byte, ulong)> { ("."u8.ToArray(), FiletypeDirectory, Ino(path)), (".."u8.ToArray(), FiletypeDirectory, Ino(VirtualFileSystem.GetParent(path))) };
        var names = Fs(() => g.FileSystem.List(path)).ToList();
        var stdlibName = StdlibPath[(StdlibPath.LastIndexOf('/') + 1)..];
        if (path == VirtualFileSystem.GetParent(StdlibPath) && !names.Contains(stdlibName))
        {
            names.Add(stdlibName);
            names.Sort(StringComparer.Ordinal);
        }
        foreach (var name in names)
        {
            var child = path.TrimEnd('/') + "/" + name;
            byte kind;
            if (child == StdlibPath)
            {
                kind = FiletypeRegularFile;
            }
            else
            {
                try
                {
                    var st = g.FileSystem.Stat(child, follow: false);
                    kind = st.IsSymlink ? FiletypeSymbolicLink : st.IsDirectory ? FiletypeDirectory : FiletypeRegularFile;
                }
                catch (ShellException)
                {
                    kind = FiletypeUnknown;
                }
            }
            output.Add((ByteText.Encode(name), kind, Ino(child)));
        }
        return output;
    }

    private static void FdReaddir(int fd, int buf, int n, long cookie, int used)
    {
        var g = G;
        var e = g.Fd(fd);
        if (e != s_rootFd && e is not WasiDir)
        {
            throw new WasiException(ENOTDIR);
        }

        var entries = e is WasiDir d ? d.Entries ??= Entries(g, d) : Entries(g, e);
        if (cookie < 0 || n < 0)
        {
            throw new WasiException(EINVAL);
        }

        var output = new MemoryStream();
        for (long i = cookie; i < entries.Count; i++)
        {
            if (output.Length >= n)
            {
                break;
            }

            var (name, kind, ino) = entries[(int)i];
            var head = new byte[24];
            BinaryPrimitives.WriteInt64LittleEndian(head, i + 1);
            BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(8), ino);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(16), (uint)name.Length);
            head[20] = kind;
            output.Write(head);
            output.Write(name);
        }
        if (output.Length > n)
        {
            output.SetLength(n);
        }

        Write(buf, output.ToArray());
        U32(used, output.Length);
    }

    private static void PathOpen(int dirfd, int pathPtr, int pathLen, int oflags, long rights, int fdflags, int @out)
    {
        var g = G;
        var path = g.Resolve(dirfd, PathArg(pathPtr, pathLen));
        bool wantDir = (oflags & OflagsDirectory) != 0, creat = (oflags & OflagsCreat) != 0, excl = (oflags & OflagsExcl) != 0, trunc = (oflags & OflagsTrunc) != 0;
        bool append = (fdflags & FdflagsAppend) != 0;
        bool write = (rights & RightsFdWrite) != 0 || trunc || append;
        bool read = (rights & (RightsFdRead | RightsFdReaddir)) != 0 || !write;
        var fs = g.FileSystem;
        if (path == StdlibPath)
        {
            if (write || creat)
            {
                throw new WasiException(EROFS);
            }

            if (wantDir)
            {
                throw new WasiException(ENOTDIR);
            }

            U32(@out, g.Alloc(new WasiFile(new WasiNode(path, new MemoryStream(g.Stdlib, 0, g.Stdlib.Length, false, true), g.Stdlib.Length, 0, counted: false), true, false, false)));
            return;
        }
        FileStat? st = null;
        int why = 0;
        try
        {
            st = Fs(() => fs.Stat(path));
        }
        catch (WasiException e)
        {
            why = e.Errno;
        }
        if (st is { IsDirectory: true })
        {
            if (creat && excl)
            {
                throw new WasiException(EEXIST);
            }

            if (write)
            {
                throw new WasiException(EISDIR);
            }

            U32(@out, g.Alloc(new WasiDir(path)));
            return;
        }
        if (st is { } s)
        {
            if (wantDir)
            {
                throw new WasiException(ENOTDIR);
            }

            if (creat && excl)
            {
                throw new WasiException(EEXIST);
            }

            if (write && !fs.CanWrite(path) || read && !fs.CanRead(path))
            {
                throw new WasiException(EACCES);
            }

            var name = g.NodeKey(path);
            var key = name;
            if (s.Links > 1 && !g.Nodes.ContainsKey(key))
            {
                // another name of one file: its open buffer is this one's too, as one inode's contents are
                key = g.Nodes.Values.FirstOrDefault(n => fs.SameFile(n.Path, path))?.Path ?? key;
            }

            g.Nodes.TryGetValue(key, out var node);
            MemoryStream data;
            long stored;
            if (trunc)
            {
                if (s.Size > 0 || node is { Stored: > 0 })
                {
                    Fs(() => fs.WriteAllBytes(path, [])); // O_TRUNC empties the file now, as open(2) does
                }

                if (node is not null) // and for the descriptors already open on it
                {
                    g.Buffered -= node.Data.Length;
                    (node.Data, node.Stored, node.Dirty) = (new MemoryStream(), 0, false);
                }
                (data, stored) = (new MemoryStream(), 0);
            }
            else if (node is not null)
            {
                (data, stored) = (node.Data, node.Stored);
            }
            else
            {
                var raw = Fs(() => fs.ReadAllBytes(path));
                data = write ? new MemoryStream() : new MemoryStream(raw, 0, raw.Length, false, true);
                if (write)
                {
                    data.Write(raw);
                }

                stored = raw.Length;
            }
            U32(@out, g.Alloc(g.Opened(key, data, stored, Ns(s.Modified), read, write, append, name)));
            return;
        }
        if (why != ENOENT || !creat || wantDir)
        {
            throw new WasiException(why);
        }

        if (excl && fs.Exists(path, follow: false))
        {
            throw new WasiException(EEXIST); // a dangling symbolic link: O_CREAT | O_EXCL never follows one
        }

        Fs(() => fs.WriteAllBytes(path, [])); // the parent must exist and be writable: the filesystem checks it as for any command
        U32(@out, g.Alloc(g.Opened(g.NodeKey(path), new MemoryStream(), 0, NowNs(g), read, write, append)));
    }

    private static void PathFilestatGet(int dirfd, int flags, int pathPtr, int pathLen, int buf)
    {
        var g = G;
        var path = g.Resolve(dirfd, PathArg(pathPtr, pathLen));
        Write(buf, StatPath(g, path, (flags & LookupSymlinkFollow) != 0));
    }

    private static void PathFilestatSetTimes(int dirfd, int flags, int pathPtr, int pathLen, long mtim, int fst)
    {
        var g = G;
        var path = g.Resolve(dirfd, PathArg(pathPtr, pathLen));
        if (path == StdlibPath)
        {
            throw new WasiException(EROFS);
        }

        DateTime? when = (fst & FstflagsMtimNow) != 0 ? g.FileSystem.Clock()
            : (fst & FstflagsMtim) != 0 ? DateTime.UnixEpoch.AddTicks(mtim / 100) : null;
        g.Sync();
        Fs(() => g.FileSystem.Stat(path));
        if (when is { } w)
        {
            Fs(() => g.FileSystem.SetModifiedTime(path, w, follow: (flags & LookupSymlinkFollow) != 0));
        }
    }

    private static void PathCreateDirectory(int dirfd, int pathPtr, int pathLen)
    {
        var g = G;
        var path = g.Resolve(dirfd, PathArg(pathPtr, pathLen));
        if (path == StdlibPath || g.FileSystem.Exists(path, follow: false))
        {
            throw new WasiException(EEXIST);
        }

        Fs(() => g.FileSystem.CreateDirectory(path));
    }

    private static void PathRemoveDirectory(int dirfd, int pathPtr, int pathLen)
    {
        var g = G;
        var path = g.Resolve(dirfd, PathArg(pathPtr, pathLen));
        if (path == "/")
        {
            throw new WasiException(EACCES);
        }

        if (!Fs(() => g.FileSystem.Stat(path, follow: false)).IsDirectory)
        {
            throw new WasiException(ENOTDIR);
        }

        Fs(() => g.FileSystem.Delete(path)); // refuses a directory with entries (ENOTEMPTY)
    }

    private static void PathUnlinkFile(int dirfd, int pathPtr, int pathLen)
    {
        var g = G;
        var path = g.Resolve(dirfd, PathArg(pathPtr, pathLen));
        if (path == StdlibPath)
        {
            throw new WasiException(EROFS);
        }

        if (Fs(() => g.FileSystem.Stat(path, follow: false)).IsDirectory)
        {
            throw new WasiException(EISDIR);
        }

        var key = g.NodeKey(path, follow: false);
        var other = g.OtherName(key);
        Fs(() => g.FileSystem.Delete(path));
        g.Detach(key, other);
    }

    private static void PathRename(int fd1, int oldPtr, int oldLen, int fd2, int newPtr, int newLen)
    {
        var g = G;
        var src = g.Resolve(fd1, PathArg(oldPtr, oldLen));
        var dst = g.Resolve(fd2, PathArg(newPtr, newLen));
        if (src == StdlibPath || dst == StdlibPath)
        {
            throw new WasiException(EROFS);
        }

        var fs = g.FileSystem;
        g.Sync();
        var s = Fs(() => fs.Stat(src, follow: false));
        FileStat? d = fs.Exists(dst, follow: false) ? Fs(() => fs.Stat(dst, follow: false)) : null;
        string srcKey = g.NodeKey(src, follow: false), dstKey = g.NodeKey(dst, follow: false);
        if (srcKey == dstKey || d is not null && fs.SameFile(src, dst, follow: false))
        {
            return; // rename(2): one file under both names stays as it is
        }

        if (s.IsDirectory && dstKey.StartsWith(srcKey.TrimEnd('/') + "/", StringComparison.Ordinal))
        {
            throw new WasiException(EINVAL); // into itself
        }

        if (d is { IsDirectory: true }) // a directory replaces an empty one; anything else can't
        {
            if (!s.IsDirectory)
            {
                throw new WasiException(EISDIR);
            }

            Fs(() => fs.Delete(dst));
        }
        else if (d is not null && s.IsDirectory)
        {
            throw new WasiException(ENOTDIR);
        }

        var other = g.OtherName(dstKey);
        Fs(() => fs.Move(src, dst));
        g.Moved(srcKey, dstKey, other);
    }

    private static void PathSymlink(int oldPtr, int oldLen, int dirfd, int newPtr, int newLen)
    {
        var g = G;
        var raw = PathArg(oldPtr, oldLen);
        if (Array.IndexOf(raw, (byte)0) >= 0)
        {
            throw new WasiException(EINVAL);
        }

        var target = ByteText.Decode(raw);
        var link = g.Resolve(dirfd, PathArg(newPtr, newLen));
        if (link == StdlibPath)
        {
            throw new WasiException(EEXIST);
        }

        Fs(() => g.FileSystem.CreateSymlink(link, target));
    }

    private static void PathReadlink(int dirfd, int pathPtr, int pathLen, int buf, int n, int used)
    {
        var g = G;
        var path = g.Resolve(dirfd, PathArg(pathPtr, pathLen));
        var target = ByteText.Encode(Fs(() => g.FileSystem.ReadLink(path)));
        var shown = target.AsSpan(0, Math.Min(target.Length, Math.Max(0, n)));
        Write(buf, shown);
        U32(used, shown.Length);
    }

    private static void PathLink(int fd1, int flags, int oldPtr, int oldLen, int fd2, int newPtr, int newLen)
    {
        var g = G;
        var src = g.Resolve(fd1, PathArg(oldPtr, oldLen));
        var dst = g.Resolve(fd2, PathArg(newPtr, newLen));
        if (src == StdlibPath || dst == StdlibPath)
        {
            throw new WasiException(EROFS);
        }

        bool follow = (flags & LookupSymlinkFollow) != 0;
        g.Sync();
        if (Fs(() => g.FileSystem.Stat(src, follow)).IsDirectory)
        {
            throw new WasiException(EPERM); // link(2): no hard links to directories
        }

        Fs(() => g.FileSystem.CreateHardLink(src, dst, follow));
    }

    private static void PollOneoff(int subs, int events, int n, int nevents)
    {
        var g = G;
        if (n <= 0 || n > 64)
        {
            throw new WasiException(EINVAL);
        }

        var raw = Read(subs, n * 48);
        var ready = new List<(ulong Userdata, ushort Error, byte Kind, long Nbytes)>();
        (long Timeout, ulong Userdata)? sleep = null;
        for (int i = 0; i < n; i++)
        {
            var sub = raw.AsSpan(i * 48, 48);
            ulong userdata = BinaryPrimitives.ReadUInt64LittleEndian(sub);
            byte kind = sub[8];
            if (kind == EventtypeClock)
            {
                int clock = BinaryPrimitives.ReadInt32LittleEndian(sub[16..]);
                long timeout = (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(sub[24..]), long.MaxValue);
                int flags = BinaryPrimitives.ReadUInt16LittleEndian(sub[40..]);
                if ((flags & SubclockflagsAbstime) != 0)
                {
                    timeout = Math.Max(0, timeout - (clock == ClockRealtime ? NowNs(g) : MonotonicNs(g)));
                }

                if (sleep is null || timeout < sleep.Value.Timeout)
                {
                    sleep = (timeout, userdata);
                }
            }
            else if (kind is EventtypeFdRead or EventtypeFdWrite)
            {
                int fd = BinaryPrimitives.ReadInt32LittleEndian(sub[16..]);
                try
                {
                    var e = g.Fd(fd);
                    long nbytes = e == s_stdinFd ? g.Stdin.Length - g.StdinPos : e is WasiFile f ? Math.Max(0, f.Data.Length - f.Pos) : 0;
                    ready.Add((userdata, Success, kind, nbytes));
                }
                catch (WasiException err)
                {
                    ready.Add((userdata, (ushort)err.Errno, kind, 0));
                }
            }
            else
            {
                throw new WasiException(EINVAL);
            }
        }
        if (ready.Count == 0 && sleep is { } s)
        {
            // a real sleep, in slices, never past the call's deadline or a cancelled call (which then ends the guest)
            var until = DateTime.UtcNow + TimeSpan.FromTicks(Math.Min(s.Timeout / 100, TimeSpan.MaxValue.Ticks / 2));
            while (DateTime.UtcNow is var now && now < until)
            {
                if (g.TimedOut)
                {
                    throw new InterruptedException();
                }

                var left = (until < g.Deadline ? until : g.Deadline) - now;
                g.Cancel.WaitHandle.WaitOne(left < s_maxSleepSlice ? left : s_maxSleepSlice);
            }
            ready.Add((s.Userdata, Success, EventtypeClock, 0));
        }
        var output = new byte[ready.Count * 32];
        for (int i = 0; i < ready.Count; i++)
        {
            var ev = output.AsSpan(i * 32);
            BinaryPrimitives.WriteUInt64LittleEndian(ev, ready[i].Userdata);
            BinaryPrimitives.WriteUInt16LittleEndian(ev[8..], ready[i].Error);
            ev[10] = ready[i].Kind;
            BinaryPrimitives.WriteInt64LittleEndian(ev[16..], ready[i].Nbytes);
        }
        Write(events, output);
        U32(nevents, ready.Count);
    }

    private const string W = "wasi_snapshot_preview1";

    private static void Define(Linker l)
    {
        l.DefineFunction(W, "args_get", (int argv, int buf) => E(() => StringTable(G.Args, argv, buf)));
        l.DefineFunction(W, "args_sizes_get", (int argc, int size) => E(() => ArgsSizesGet(argc, size)));
        l.DefineFunction(W, "environ_get", (int env, int buf) => E(() => StringTable(G.Env, env, buf)));
        l.DefineFunction(W, "environ_sizes_get", (int count, int size) => E(() => EnvironSizesGet(count, size)));
        l.DefineFunction(W, "clock_res_get", (int id, int @out) => E(() => U64(@out, 1000)));
        l.DefineFunction(W, "clock_time_get", (int clock, long precision, int @out) => E(() => ClockTimeGet(clock, @out)));
        l.DefineFunction(W, "fd_advise", (int fd, long offset, long length, int advice) => E(() => G.Fd(fd)));
        l.DefineFunction(W, "fd_close", (int fd) => E(() => FdClose(fd)));
        l.DefineFunction(W, "fd_datasync", (int fd) => E(() => FdSync(fd)));
        l.DefineFunction(W, "fd_fdstat_get", (int fd, int buf) => E(() => FdFdstatGet(fd, buf)));
        l.DefineFunction(W, "fd_fdstat_set_flags", (int fd, int flags) => E(() => FdFdstatSetFlags(fd, flags)));
        l.DefineFunction(W, "fd_filestat_get", (int fd, int buf) => E(() => FdFilestatGet(fd, buf)));
        l.DefineFunction(W, "fd_filestat_set_size", (int fd, long size) => E(() => FdFilestatSetSize(fd, size)));
        l.DefineFunction(W, "fd_filestat_set_times", (int fd, long atim, long mtim, int flags) => Success);
        l.DefineFunction(W, "fd_pread", (int fd, int iovs, int n, long offset, int nread) =>
            E(() => U32(nread, ReadInto(fd, iovs, n, offset >= 0 ? offset : throw new WasiException(EINVAL)))));
        l.DefineFunction(W, "fd_prestat_get", (int fd, int buf) => E(() => FdPrestatGet(fd, buf)));
        l.DefineFunction(W, "fd_prestat_dir_name", (int fd, int buf, int n) => E(() => FdPrestatDirName(fd, buf, n)));
        l.DefineFunction(W, "fd_pwrite", (int fd, int iovs, int n, long offset, int nwritten) =>
            E(() => U32(nwritten, WriteFrom(fd, iovs, n, offset >= 0 ? offset : throw new WasiException(EINVAL)))));
        l.DefineFunction(W, "fd_read", (int fd, int iovs, int n, int nread) => E(() => U32(nread, ReadInto(fd, iovs, n, null))));
        l.DefineFunction(W, "fd_readdir", (int fd, int buf, int n, long cookie, int used) => E(() => FdReaddir(fd, buf, n, cookie, used)));
        l.DefineFunction(W, "fd_seek", (int fd, long offset, int whence, int @out) => E(() => FdSeek(fd, offset, whence, @out)));
        l.DefineFunction(W, "fd_sync", (int fd) => E(() => FdSync(fd)));
        l.DefineFunction(W, "fd_tell", (int fd, int @out) => E(() => FdTell(fd, @out)));
        l.DefineFunction(W, "fd_write", (int fd, int iovs, int n, int nwritten) => E(() => U32(nwritten, WriteFrom(fd, iovs, n, null))));
        l.DefineFunction(W, "path_create_directory", (int fd, int ptr, int len) => E(() => PathCreateDirectory(fd, ptr, len)));
        l.DefineFunction(W, "path_filestat_get", (int fd, int flags, int ptr, int len, int buf) => E(() => PathFilestatGet(fd, flags, ptr, len, buf)));
        l.DefineFunction(W, "path_filestat_set_times", (int fd, int flags, int ptr, int len, long atim, long mtim, int fst) =>
            E(() => PathFilestatSetTimes(fd, flags, ptr, len, mtim, fst)));
        l.DefineFunction(W, "path_link", (int fd1, int flags, int oldPtr, int oldLen, int fd2, int newPtr, int newLen) =>
            E(() => PathLink(fd1, flags, oldPtr, oldLen, fd2, newPtr, newLen)));
        l.DefineFunction(W, "path_open", (int fd, int dirflags, int ptr, int len, int oflags, long rights, long inheriting, int fdflags, int @out) =>
            E(() => PathOpen(fd, ptr, len, oflags, rights, fdflags, @out)));
        l.DefineFunction(W, "path_readlink", (int fd, int ptr, int len, int buf, int n, int used) => E(() => PathReadlink(fd, ptr, len, buf, n, used)));
        l.DefineFunction(W, "path_remove_directory", (int fd, int ptr, int len) => E(() => PathRemoveDirectory(fd, ptr, len)));
        l.DefineFunction(W, "path_rename", (int fd1, int oldPtr, int oldLen, int fd2, int newPtr, int newLen) =>
            E(() => PathRename(fd1, oldPtr, oldLen, fd2, newPtr, newLen)));
        l.DefineFunction(W, "path_symlink", (int oldPtr, int oldLen, int fd, int newPtr, int newLen) => E(() => PathSymlink(oldPtr, oldLen, fd, newPtr, newLen)));
        l.DefineFunction(W, "path_unlink_file", (int fd, int ptr, int len) => E(() => PathUnlinkFile(fd, ptr, len)));
        l.DefineFunction(W, "poll_oneoff", (int subs, int events, int n, int nevents) => E(() => PollOneoff(subs, events, n, nevents)));
        l.DefineFunction(W, "proc_exit", (int code) => throw new ProcExitException(code));
        l.DefineFunction(W, "sched_yield", () => Success);
        l.DefineFunction(W, "random_get", (int buf, int n) => E(() => RandomGet(buf, n)));
        l.DefineFunction(W, "sock_accept", (int fd, int flags, int @out) => ENOTSUP);
        l.DefineFunction(W, "sock_recv", (int fd, int iovs, int n, int flags, int nread, int oflags) => ENOTSUP);
        l.DefineFunction(W, "sock_send", (int fd, int iovs, int n, int flags, int nwritten) => ENOTSUP);
        l.DefineFunction(W, "sock_shutdown", (int fd, int how) => ENOTSUP);
        l.DefineFunction("bashkit", "http_request", (int ptr, int n, long timeoutMs, int outLen) => HttpRequest(outLen));
        l.DefineFunction("bashkit", "http_take", (int buf, int n) => HttpTake(buf, n));
    }

    // ---------- http bridge ----------

    // The guest's HTTP shims (urllib.request, requests, httpx over bashkit.http_request / bashkit.http_take) are refused:
    // python3 has no network. http_request answers "network error" with a reason, http_take hands the reason over.
    private const int HttpNetwork = 1, HttpFault = 4;
    private static readonly byte[] s_noNetwork = "python3 has no network access in this machine"u8.ToArray();

    private static int HttpRequest(int outLen)
    {
        try
        {
            U32(outLen, s_noNetwork.Length);
        }
        catch (WasiException)
        {
            return HttpFault;
        }

        G.Pending = s_noNetwork;
        return HttpNetwork;
    }

    private static int HttpTake(int buf, int n)
    {
        var g = G;
        var payload = g.Pending;
        g.Pending = null;
        if (payload is null || n != payload.Length)
        {
            return HttpFault;
        }

        try
        {
            Write(buf, payload);
        }
        catch (WasiException)
        {
            return HttpFault;
        }

        return 0;
    }

    // ---------- running a call ----------

    /// <summary>How a call ended: Code (the exit status) unless TimedOut, StackOverflow, Aborted (abort()), or Trap (another fatal
    /// error's text).</summary>
    internal sealed record Outcome(int Code = 1, bool TimedOut = false, bool StackOverflow = false, string? Trap = null, bool Aborted = false);

    /// <summary>Runs bashkit_run on a fresh instance, on this thread; saves the files the program left open. Throws OutputFullException.</summary>
    internal static Outcome Run(Runtime rt, Guest guest)
    {
        using var store = new Store(rt.Engine);
        store.SetLimits(memorySize: guest.MaxMemory, instances: 1, tables: 4, memories: 1);
        // the deadline is checked every tick, not counted in ticks: `timeout` cancels the call's token at a time we don't know
        store.SetEpochDeadline(1);
        store.SetEpochDeadlineCallback(_ => guest.TimedOut ? throw new InterruptedException() : 1UL);
        s_current = guest;
        try
        {
            using (rt.Ticking())
            {
                var instance = rt.Linker.Instantiate(store, rt.Module);
                guest.Memory = instance.GetMemory("memory");
                instance.GetAction("_initialize")?.Invoke();
                var run = instance.GetFunction<int>("bashkit_run") ?? throw new WasmtimeException("the module has no bashkit_run");
                return new Outcome(run());
            }
        }
        catch (Exception e) when (e is WasmtimeException or ProcExitException or InterruptedException)
        {
            for (Exception? x = e; x != null; x = x.InnerException)
            {
                switch (x)
                {
                    case ProcExitException p: return new Outcome(p.Code);
                    case InterruptedException: return new Outcome(TimedOut: true);
                    case OutputFullException o: throw o;
                }
            }

            if (e is TrapException { Type: TrapCode.Interrupt } || guest.TimedOut)
            {
                return new Outcome(TimedOut: true);
            }

            if (e is TrapException { Type: TrapCode.StackOverflow })
            {
                return new Outcome(StackOverflow: true);
            }

            if (e is TrapException { Type: TrapCode.Unreachable })
            {
                return new Outcome(Aborted: true); // abort(): the C library's last resort, SIGABRT for a real process
            }

            var line = e.Message.Split('\n')[0];
            return new Outcome(Trap: line.Length > 200 ? line[..200] : line);
        }
        finally
        {
            s_current = null;
            guest.FlushAll();
            guest.Memory = null;
        }
    }
}
