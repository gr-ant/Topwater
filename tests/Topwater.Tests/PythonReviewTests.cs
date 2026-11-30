// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Python;
using Wasmtime;
using Module = Wasmtime.Module;

namespace Topwater.Tests;

/// <summary>
/// Review of TW018: a hand-made module calls the WASI functions of Wasi.cs through the real linker with hostile arguments,
/// as a guest that took over CPython's memory could.
/// </summary>
public class PythonReviewTests
{
    private const string Imports = """
        (module
          (import "wasi_snapshot_preview1" "fd_write" (func $fd_write (param i32 i32 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "fd_read" (func $fd_read (param i32 i32 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "fd_pread" (func $fd_pread (param i32 i32 i32 i64 i32) (result i32)))
          (import "wasi_snapshot_preview1" "fd_pwrite" (func $fd_pwrite (param i32 i32 i32 i64 i32) (result i32)))
          (import "wasi_snapshot_preview1" "fd_seek" (func $fd_seek (param i32 i64 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "fd_close" (func $fd_close (param i32) (result i32)))
          (import "wasi_snapshot_preview1" "fd_readdir" (func $fd_readdir (param i32 i32 i32 i64 i32) (result i32)))
          (import "wasi_snapshot_preview1" "fd_filestat_set_size" (func $fd_filestat_set_size (param i32 i64) (result i32)))
          (import "wasi_snapshot_preview1" "fd_prestat_dir_name" (func $fd_prestat_dir_name (param i32 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "path_open" (func $path_open (param i32 i32 i32 i32 i32 i64 i64 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "path_readlink" (func $path_readlink (param i32 i32 i32 i32 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "path_filestat_set_times" (func $path_filestat_set_times (param i32 i32 i32 i32 i64 i64 i32) (result i32)))
          (import "wasi_snapshot_preview1" "poll_oneoff" (func $poll_oneoff (param i32 i32 i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "random_get" (func $random_get (param i32 i32) (result i32)))
          (import "wasi_snapshot_preview1" "args_get" (func $args_get (param i32 i32) (result i32)))
          (memory (export "memory") 1)
          (export "fd_write" (func $fd_write))
          (export "fd_read" (func $fd_read))
          (export "fd_pread" (func $fd_pread))
          (export "fd_pwrite" (func $fd_pwrite))
          (export "fd_seek" (func $fd_seek))
          (export "fd_close" (func $fd_close))
          (export "fd_readdir" (func $fd_readdir))
          (export "fd_filestat_set_size" (func $fd_filestat_set_size))
          (export "fd_prestat_dir_name" (func $fd_prestat_dir_name))
          (export "path_open" (func $path_open))
          (export "path_readlink" (func $path_readlink))
          (export "path_filestat_set_times" (func $path_filestat_set_times))
          (export "poll_oneoff" (func $poll_oneoff))
          (export "random_get" (func $random_get))
          (export "args_get" (func $args_get)))
        """;

    private const int Page = 65536;

    private sealed class Harness : IDisposable
    {
        public readonly Engine Engine = new();
        public readonly Store Store;
        public readonly Instance Instance;
        public readonly Memory Memory;
        public readonly Wasi.Guest Guest;

        public Harness(Shell shell, byte[]? stdin = null, long maxMemory = 256L << 20, DateTime? deadline = null)
        {
            var linker = new Linker(this.Engine);
            typeof(Wasi).GetMethod("Define", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [linker]);
            this.Store = new Store(this.Engine);
            this.Instance = linker.Instantiate(this.Store, Module.FromText(this.Engine, "hostile", Imports));
            this.Memory = this.Instance.GetMemory("memory")!;
            this.Guest = new Wasi.Guest(shell.Fs, ["python3"], [], stdin ?? [], 1 << 20, maxMemory, [], deadline ?? DateTime.MaxValue, CancellationToken.None)
            {
                Memory = this.Memory,
            };
            Wasi.s_current = this.Guest;
        }

        public object? Call(string name, params ValueBox[] args) => this.Instance.GetFunction(name)!.Invoke(args);

        public int Errno(string name, params ValueBox[] args) => (int)this.Call(name, args)!;

        public int Path(string path, int at = 1024)
        {
            var b = Encoding.UTF8.GetBytes(path);
            this.Memory.WriteString(at, path, Encoding.UTF8);
            return b.Length;
        }

        public void Iov(int at, int ptr, int len)
        {
            this.Memory.WriteInt32(at, ptr);
            this.Memory.WriteInt32(at + 4, len);
        }

        public void Dispose()
        {
            Wasi.s_current = null;
            this.Store.Dispose();
            this.Engine.Dispose();
        }
    }

    /// <summary>
    /// Pointers, lengths and counts at and past the end of memory, negative and huge, are refused with EFAULT or EINVAL by the
    /// host functions themselves, and nothing of the host's memory is read or written.
    /// </summary>
    [Fact]
    public void OutOfRangePointersAndCountsAreRefused()
    {
        using var h = new Harness(new Shell());
        h.Iov(0, 100, 5);
        Assert.Equal(Wasi.EFAULT, h.Errno("fd_write", 1, Page - 4, 1, 16)); // the iovec array crosses the end
        Assert.Equal(Wasi.EINVAL, h.Errno("fd_write", 1, 0, -1, 16));
        Assert.Equal(Wasi.EINVAL, h.Errno("fd_write", 1, 0, int.MinValue, 16));
        h.Iov(0, -1, 2);
        Assert.Equal(Wasi.EFAULT, h.Errno("fd_write", 1, 0, 1, 16)); // 0xFFFFFFFF + 2 is not wrapped to 1
        h.Iov(0, Page - 1, int.MaxValue);
        Assert.Equal(Wasi.EFAULT, h.Errno("fd_write", 1, 0, 1, 16));
        Assert.Empty(h.Guest.Output);
        Assert.Equal(Wasi.ENAMETOOLONG, h.Errno("path_open", 3, 0, 0, -1, 0, 0L, 0L, 0, 16));
        Assert.Equal(Wasi.EFAULT, h.Errno("path_open", 3, 0, Page - 2, 10, 0, 0L, 0L, 0, 16));
        Assert.Equal(Wasi.EFAULT, h.Errno("path_open", 3, 0, -10, 5, 0, 0L, 0L, 0, 16));
        Assert.Equal(Wasi.EFAULT, h.Errno("random_get", Page - 1, 2));
        Assert.Equal(Wasi.EINVAL, h.Errno("random_get", 0, -1));
        Assert.Equal(Wasi.EFAULT, h.Errno("args_get", Page - 2, 0));
        Assert.Equal(Wasi.EFAULT, h.Errno("poll_oneoff", Page - 40, 0, 1, 16));
        Assert.Equal(Wasi.EINVAL, h.Errno("poll_oneoff", 0, 0, int.MaxValue, 16));
        Assert.Equal(Wasi.EFAULT, h.Errno("fd_prestat_dir_name", 3, Page, 1));
        Assert.Equal(Wasi.EBADF, h.Errno("fd_close", int.MinValue));
        Assert.Equal(Wasi.EBADF, h.Errno("fd_close", 1 << 30));
        Assert.Equal(Wasi.Success, h.Errno("fd_readdir", 3, 0, int.MaxValue, long.MaxValue, 16)); // a cookie past the end lists nothing
        Assert.Equal(0, h.Memory.ReadInt32(16));
        Assert.Equal(Wasi.EINVAL, h.Errno("fd_readdir", 3, 0, 100, long.MinValue, 16));
    }

    /// <summary>
    /// Offsets and sizes at the limits of a long: no overflow reaches the buffers.
    /// </summary>
    [Fact]
    public void HugeOffsetsAndSizesAreRefused()
    {
        var sh = new Shell();
        sh.Fs.WriteAllText("/tmp/f", "data");
        using var h = new Harness(sh);
        int n = h.Path("/tmp/f");
        Assert.Equal(Wasi.Success, h.Errno("path_open", 3, 0, 1024, n, 0, (1L << 1) | (1L << 6), 0L, 0, 16));
        int fd = h.Memory.ReadInt32(16);
        h.Memory.WriteByte(200, (byte)'x');
        h.Iov(0, 200, 1);
        Assert.Equal(Wasi.EINVAL, h.Errno("fd_pwrite", fd, 0, 1, long.MinValue, 16));
        Assert.Equal(Wasi.EFBIG, h.Errno("fd_pwrite", fd, 0, 1, long.MaxValue, 16));
        Assert.Equal(Wasi.EINVAL, h.Errno("fd_pread", fd, 0, 1, -1L, 16));
        Assert.Equal(Wasi.Success, h.Errno("fd_pread", fd, 0, 1, long.MaxValue, 16));
        Assert.Equal(0, h.Memory.ReadInt32(16));
        Assert.Equal(Wasi.EINVAL, h.Errno("fd_seek", fd, long.MinValue, 0, 16));
        Assert.Equal(Wasi.Success, h.Errno("fd_seek", fd, long.MaxValue, 0, 16));
        Assert.Equal(Wasi.EINVAL, h.Errno("fd_seek", fd, long.MaxValue, 1, 16)); // Pos + offset wraps negative
        Assert.Equal(Wasi.EFBIG, h.Errno("fd_write", fd, 0, 1, 16));
        Assert.NotEqual(Wasi.Success, h.Errno("fd_filestat_set_size", fd, long.MaxValue));
        Assert.Equal(Wasi.EINVAL, h.Errno("fd_filestat_set_size", fd, -1L));
        Assert.Equal(4, h.Guest.Buffered);
        Assert.Equal(Wasi.Success, h.Errno("path_filestat_set_times", 3, 0, 1024, n, 0L, long.MinValue, 1 << 2));
        Assert.Equal(Wasi.Success, h.Errno("path_filestat_set_times", 3, 0, 1024, n, 0L, long.MaxValue, 1 << 2));
    }

    /// <summary>
    /// A read whose second destination lies outside memory fails with EFAULT before consuming anything, as read(2) does.
    /// </summary>
    [Fact]
    public void AFaultingReadDoesNotConsumeStdin()
    {
        using var h = new Harness(new Shell(), stdin: Encoding.ASCII.GetBytes("abcdef"));
        h.Iov(0, 100, 3);
        h.Iov(8, Page + 10, 3);
        Assert.Equal(Wasi.EFAULT, h.Errno("fd_read", 0, 0, 2, 16));
        h.Iov(0, 100, 6);
        Assert.Equal(Wasi.Success, h.Errno("fd_read", 0, 0, 1, 16));
        Assert.Equal(6, h.Memory.ReadInt32(16));
    }

    /// <summary>
    /// Was: MemoryStream's 2 GB limit, reachable when the host raised MaxMemory past 2 GB, became a trap. Now a size past what
    /// one open file holds is EFBIG, and RegisterPython refuses a MaxMemory past 4 GB.
    /// </summary>
    [Fact]
    public void ASizePastTwoGigabytesIsRefused()
    {
        var sh = new Shell();
        sh.Fs.WriteAllText("/tmp/f", "");
        using var h = new Harness(sh, maxMemory: 8L << 30);
        int n = h.Path("/tmp/f");
        Assert.Equal(Wasi.Success, h.Errno("path_open", 3, 0, 1024, n, 0, 1L << 6, 0L, 0, 16));
        int fd = h.Memory.ReadInt32(16);
        Assert.Equal(Wasi.EFBIG, h.Errno("fd_filestat_set_size", fd, 3L << 30));
        h.Iov(0, 200, 1);
        Assert.Equal(Wasi.EFBIG, h.Errno("fd_pwrite", fd, 0, 1, (long)int.MaxValue, 16));
        h.Iov(0, 200, 0);
        Assert.Equal(Wasi.EFBIG, h.Errno("fd_pwrite", fd, 0, 1, (long)int.MaxValue, 16)); // even an empty write there
        Assert.Throws<ArgumentOutOfRangeException>(() => new Shell().RegisterPython(new PythonOptions { MaxMemory = 5L << 30 }));
    }

    /// <summary>
    /// `timeout` stops a program waiting on a mounted file the source is slow to serve: the fetch takes the call's token.
    /// </summary>
    [Fact]
    public async Task TimeoutStopsAProgramWaitingOnAMountAsync()
    {
        var sh = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(30) }).RegisterPython();
        var src = new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "source\n" });
        await sh.MountAsync("/mnt/m", src);
        src.Hook = async (op, _) =>
        {
            if (op == "read")
            {
                await Task.Delay(15000);
            }
        };
        var watch = Stopwatch.StartNew();
        var r = await sh.RunAsync("timeout 1 python3 -c 'print(open(\"/mnt/\" + \"m/a.txt\").read())'; echo $?");
        Assert.EndsWith("124\n", r.Stdout);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"took {watch.Elapsed}");
    }

    /// <summary>
    /// The same slow source read by a command that is not python3: Mounts.BeforeAsync and AfterAsync now take the command's
    /// token, so `timeout` ends the fetch too.
    /// </summary>
    [Fact]
    public async Task TimeoutAndASlowMountForOtherCommandsAsync()
    {
        var sh = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(30) });
        var src = new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "source\n" });
        await sh.MountAsync("/mnt/m", src);
        src.Hook = async (op, _) =>
        {
            if (op == "read")
            {
                await Task.Delay(15000);
            }
        };
        var watch = Stopwatch.StartNew();
        var r = await sh.RunAsync("timeout 1 cat /mnt/m/a.txt; echo $?");
        Assert.EndsWith("124\n", r.Stdout);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"took {watch.Elapsed}: {r.Stdout}");
    }

    /// <summary>
    /// Two names of one file (a hard link) open at once share one buffer, so both writes are kept, as with one inode on Linux.
    /// </summary>
    [Fact]
    public async Task TwoNamesOfOneFileKeepBothWritesAsync()
    {
        var sh = new Shell().RegisterPython();
        var r = await sh.RunAsync("cd /tmp && printf '....' > a && ln a b && python3 -c '\n" +
            "x = open(\"a\", \"r+\"); y = open(\"b\", \"r+\")\nx.write(\"AA\"); y.seek(2); y.write(\"BB\")\nx.close(); y.close()'; cat a");
        Assert.Equal("AABB", r.Stdout);
    }

    /// <summary>
    /// Was: the cache HMAC's key was public (the module hash and Wasmtime version), so any compiled module with that prefix
    /// loaded in place of the interpreter. Now the key includes the folder's secret (cache.key, 0600), so a module signed with
    /// the public part alone is refused.
    /// </summary>
    [Fact]
    public void ACacheFileOfAnotherModuleIsRefusedWhenItsHmacUsesThePublicKey()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = Path.Combine(Directory.CreateTempSubdirectory("topwater-review-cache").FullName, "cache");
        try
        {
            var version = typeof(Engine).Assembly.GetName().Version!.ToString();
            var key = CompileCache.Key(dir, version);
            Assert.NotNull(key);
            using var engine = new Engine(new Config().WithEpochInterruption(true).WithMaximumStackSize(2 << 20));
            using var other = Module.FromText(engine, "other", "(module (func (export \"bashkit_run\") (result i32) i32.const 42))");
            var publicKey = Encoding.UTF8.GetBytes($"{Wasi.ModuleSha256} {version}");
            var body = other.Serialize();
            var path = Path.Combine(dir, "forged.cwasm");
            File.WriteAllBytes(path, [.. System.Security.Cryptography.HMACSHA256.HashData(publicKey, body), .. body]);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.Null(CompileCache.Load(engine, path, key!));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dir)!, true);
        }
    }

    /// <summary>
    /// Filesystem errors keep their meaning: a label refusal is EACCES (PermissionError), not EIO, and is not taken for a
    /// mounted file to fetch.
    /// </summary>
    [Fact]
    public async Task ErrorsKeepTheirMeaningAsync()
    {
        var sh = new Shell(new ShellOptions { Labels = new LabelOptions { Mode = LabelMode.Enforce } }).RegisterPython();
        var src = new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "x\n" });
        await sh.MountAsync("/mnt/pub", src, new MountOptions { Mode = MountMode.Staged, Accepts = new DataLabel() });
        sh.Fs.WriteAllText("/tmp/priv", "secret\n");
        sh.Fs.SetLabel("/tmp/priv", DataLabel.Private);
        var r = await sh.RunAsync("python3 -c 'open(\"/mnt/pub/b.txt\", \"w\").write(open(\"/tmp/priv\").read())'");
        Assert.Contains("PermissionError", r.Stderr);
    }

    /// <summary>
    /// O_CREAT | O_EXCL on a dangling symbolic link is EEXIST, as on Linux, and creates nothing.
    /// </summary>
    [Fact]
    public async Task ExclusiveCreateOnADanglingLinkAsync()
    {
        var sh = new Shell().RegisterPython();
        var r = await sh.RunAsync("cd /tmp && ln -s missing l && python3 -c 'open(\"l\", \"x\")'; ls missing");
        Assert.Contains("FileExistsError", r.Stderr);
        Assert.Contains("No such file", r.Stderr);
    }

    // ---------- second round (fixes in 3f7b294) ----------

    /// <summary>
    /// One name of a hard-linked file is unlinked while both are open: the file lives on under the other name, so a write
    /// through either descriptor is kept, as on Linux.
    /// </summary>
    [Fact]
    public async Task UnlinkingOneNameOfAnOpenHardLinkKeepsTheWritesAsync()
    {
        var sh = new Shell().RegisterPython();
        var r = await sh.RunAsync("cd /tmp && printf '....' > a && ln a b && python3 -c '\n" +
            "import os\nx = open(\"a\", \"r+\"); y = open(\"b\", \"r+\")\nos.unlink(\"a\")\ny.write(\"BB\"); y.close(); x.close()'; cat b");
        Assert.Equal("BB..", r.Stdout);
    }

    /// <summary>
    /// The same, when the name the buffer was first opened under is renamed away: writes reach the other name.
    /// </summary>
    [Fact]
    public async Task RenamingOneNameOfAnOpenHardLinkKeepsTheWritesAsync()
    {
        var sh = new Shell().RegisterPython();
        var r = await sh.RunAsync("cd /tmp && printf '....' > a && ln a b && printf 'zz' > c && python3 -c '\n" +
            "import os\nx = open(\"a\", \"r+\"); y = open(\"b\", \"r+\")\nos.rename(\"c\", \"a\")\ny.write(\"BB\"); y.close(); x.close()'; cat b; echo; cat a");
        Assert.Equal("BB..\nzz", r.Stdout);
    }

    /// <summary>
    /// `timeout` no longer fetches the files on its command line before it starts: the command it runs must still find them,
    /// with their labels, on the first call.
    /// </summary>
    [Fact]
    public async Task WrappersStillReachMountedFilesAsync()
    {
        var sh = new Shell(new ShellOptions { Labels = new LabelOptions { Mode = LabelMode.DryRun } }).RegisterPython();
        var src = new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "hello\n", ["s.py"] = "print(6 * 7)\n" });
        await sh.MountAsync("/mnt/m", src, new MountOptions { Label = DataLabel.Private });
        Assert.Equal("hello\n", (await sh.RunAsync("timeout 5 cat /mnt/m/a.txt")).Stdout);
        Assert.Equal(DataLabel.Private, sh.SessionLabel);
        Assert.Equal("42\n", (await sh.RunAsync("timeout 5 python3 /mnt/m/s.py")).Stdout);
        foreach (var wrap in new[] { "env", "time", "command" })
        {
            var other = new Shell();
            await other.MountAsync("/mnt/m", new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "hello\n" }));
            Assert.True((await other.RunAsync($"{wrap} cat /mnt/m/a.txt")).Stdout.StartsWith("hello\n", StringComparison.Ordinal), wrap);
        }

        var x = new Shell();
        await x.MountAsync("/mnt/m", new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "hello\n" }));
        Assert.Equal("hello\n", (await x.RunAsync("echo /mnt/m/a.txt | timeout 5 xargs cat")).Stdout);
        var staged = new Shell();
        await staged.MountAsync("/mnt/s", new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "old\n" }), new MountOptions { Mode = MountMode.Staged });
        Assert.Equal("old\n", (await staged.RunAsync("timeout 5 sed -i s/old/new/ /mnt/s/a.txt; cat /mnt/s/a.txt")).Stdout.Replace("new", "old"));
        Assert.Single(staged.PendingChanges("/mnt/s"));
    }

    /// <summary>
    /// CompileCache P/Invokes the runtime's own System.Native shim: its FileStatus layout (Flags, Mode, Uid, Gid) must read a
    /// real stat correctly on this runtime, and every untrusted shape fails closed: a folder others may write, a folder
    /// that is a link, a cache file that is a link, a key file of the wrong size.
    /// </summary>
    [Fact]
    public void TheCacheChecksReadRealStatsAndFailClosed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("topwater-review-cache2").FullName;
        try
        {
            var cc = typeof(Wasi).Assembly.GetType("Topwater.Python.CompileCache")!;
            var lstat = cc.GetMethod("LStat", BindingFlags.NonPublic | BindingFlags.Static)!;
            var euid = (uint)cc.GetMethod("GetEUid", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
            var file = Path.Combine(root, "f");
            File.WriteAllText(file, "x");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherWrite);
            object?[] args = [file, null];
            Assert.Equal(0, (int)lstat.Invoke(null, args)!);
            var st = args[1]!;
            int mode = (int)st.GetType().GetField("Mode")!.GetValue(st)!;
            Assert.Equal(0x8000 | 0b100_100_010, mode); // S_IFREG | 0442
            Assert.Equal(euid, (uint)st.GetType().GetField("Uid")!.GetValue(st)!);

            var version = typeof(Engine).Assembly.GetName().Version!.ToString();
            var open = Path.Combine(root, "open");
            Directory.CreateDirectory(open);
            File.SetUnixFileMode(open, (UnixFileMode)0b111_111_111);
            Assert.Null(CompileCache.Key(open, version));
            var real = Path.Combine(root, "real");
            Assert.NotNull(CompileCache.Key(real, version));
            var link = Path.Combine(root, "link");
            Directory.CreateSymbolicLink(link, real);
            Assert.Null(CompileCache.Key(link, version));
            // a key of the wrong size is replaced (atomically), not trusted and not left to disable the cache for good
            File.WriteAllBytes(Path.Combine(real, "cache.key"), new byte[31]);
            var key = CompileCache.Key(real, version)!;
            Assert.NotNull(key);
            Assert.Equal(32, File.ReadAllBytes(Path.Combine(real, "cache.key")).Length);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(real, "cache.key")));
            using var engine = new Engine();
            using var m = Module.FromText(engine, "m", "(module)");
            var body = m.Serialize();
            var target = Path.Combine(root, "target.cwasm");
            File.WriteAllBytes(target, [.. System.Security.Cryptography.HMACSHA256.HashData(key, body), .. body]);
            var cwasm = Path.Combine(real, "x.cwasm");
            File.CreateSymbolicLink(cwasm, target);
            Assert.Null(CompileCache.Load(engine, cwasm, key));
            File.Delete(cwasm);
            File.Copy(target, cwasm);
            File.SetUnixFileMode(cwasm, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.NotNull(CompileCache.Load(engine, cwasm, key)); // the control: the same bytes as a plain file load
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// A host exception inside a WASI function that is not a WASI errno (here: the function finds no guest for its thread)
    /// becomes a trap for the module, not a crash of the host, and the next call works.
    /// </summary>
    [Fact]
    public void AHostExceptionInAFunctionIsATrapNotACrash()
    {
        using var h = new Harness(new Shell());
        Wasi.s_current = null;
        Assert.ThrowsAny<WasmtimeException>(() => h.Call("random_get", 0, 8));
        Wasi.s_current = h.Guest;
        Assert.Equal(Wasi.Success, h.Errno("random_get", 0, 8));
    }

    /// <summary>
    /// Both names of a hard-linked file unlinked while open: the file is gone, so the writes vanish with it, as on Linux.
    /// </summary>
    [Fact]
    public async Task UnlinkingBothNamesOfAnOpenHardLinkDropsTheWritesAsync()
    {
        var sh = new Shell().RegisterPython();
        var r = await sh.RunAsync("mkdir /tmp/u && cd /tmp/u && printf '....' > a && ln a b && python3 -c '\n" +
            "import os\nx = open(\"a\", \"r+\"); y = open(\"b\", \"r+\")\nos.unlink(\"a\"); os.unlink(\"b\")\n" +
            "y.write(\"BB\"); x.write(\"AA\"); y.close(); x.close()'; ls");
        Assert.Equal("", r.Stdout);
        Assert.Equal("", r.Stderr);
    }

    /// <summary>
    /// One name of an open hard-linked file renamed to a new name: the writes land in the renamed file, which is still the
    /// other name's file.
    /// </summary>
    [Fact]
    public async Task RenamingOneNameOfAnOpenHardLinkToANewNameKeepsTheWritesAsync()
    {
        var sh = new Shell().RegisterPython();
        var r = await sh.RunAsync("mkdir /tmp/n && cd /tmp/n && printf '....' > a && ln a b && python3 -c '\n" +
            "import os\nx = open(\"a\", \"r+\"); y = open(\"b\", \"r+\")\nos.rename(\"a\", \"n\")\n" +
            "x.write(\"AA\"); x.close(); y.seek(2); y.write(\"BB\"); y.close()'; cat n; echo; cat b; echo; ls");
        Assert.Equal("AABB\nAABB\nb\nn\n", r.Stdout);
    }
}
