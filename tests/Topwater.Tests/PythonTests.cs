// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Python;

namespace Topwater.Tests;

/// <summary>
/// Tests python3 (Topwater.Python, TW018: PythonCommand.cs over Wasi.cs): the command in the shell, its limits, and hostile
/// programs that try to reach the host.
/// </summary>
public class PythonTests
{
    private static Shell PyShell(ShellOptions? options = null) => new Shell(options).RegisterPython();

    private static Task<ShellResult> RunAsync(string script, ShellOptions? options = null) => PyShell(options).RunAsync(script);

    private static string Quote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    // ---------- the command ----------

    [Fact]
    public async Task OptInOnlyAsync()
    {
        Assert.False(new Shell().Commands.ContainsKey("python3"));
        var r = await new Shell().RunAsync("python3 -c 'print(1)'");
        Assert.Equal(127, r.ExitCode);
        Assert.Contains("command not found", r.Stderr);
        Assert.Contains("`python3`", BashTool.DescriptionFor(PyShell())); // the model learns it is there
    }

    [Fact]
    public async Task ProgramArgvStdinAndExitCodesAsync()
    {
        var r = await RunAsync("python3 -c 'import sys; print(sys.argv[1:], sys.stdin.read().upper())' a 'b c' <<< hi");
        Assert.Equal("['a', 'b c'] HI\n\n", r.Stdout);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(7, (await RunAsync("python3 -c 'raise SystemExit(7)'")).ExitCode);
        r = await RunAsync("python3 -c 'import sys; sys.exit(\"bye\")'");
        Assert.Equal((1, "bye\n"), (r.ExitCode, r.Stderr));
        r = await RunAsync("python3 -c '1/0'");
        Assert.Equal(1, r.ExitCode);
        Assert.StartsWith("Traceback (most recent call last):\n", r.Stderr);
        Assert.EndsWith("ZeroDivisionError: division by zero\n", r.Stderr);
    }

    [Fact]
    public async Task FilesAreTheMachinesFilesAsync()
    {
        var sh = PyShell();
        await sh.RunAsync("mkdir -p /tmp/w && cd /tmp/w && printf 'a\\nb\\n' > in.txt");
        Assert.Equal("A\nB\n", (await sh.RunAsync("python3 -c 'open(\"out.txt\", \"w\").write(open(\"in.txt\").read().upper())' && cat out.txt")).Stdout);
        // bytes survive both ways
        await sh.RunAsync("printf '\\377\\000\\001' > bin");
        Assert.Equal("[255, 0, 1]\n", (await sh.RunAsync("python3 -c 'print(list(open(\"bin\", \"rb\").read()))'")).Stdout);
        await sh.RunAsync("python3 -c 'open(\"bin2\", \"wb\").write(bytes([0, 200, 255]))'");
        Assert.Equal(new byte[] { 0, 200, 255 }, sh.Fs.ReadAllBytes("/tmp/w/bin2"));
        // a file left open is saved at exit, as a real process's is
        Assert.Equal("kept", (await sh.RunAsync("python3 -c 'f = open(\"u\", \"w\"); f.write(\"kept\")'; cat u")).Stdout);
        // owner and mode come from the agent's user and umask, as for any command
        Assert.Equal("-rw-r--r-- agent\n", (await sh.RunAsync("ls -l out.txt | cut -d' ' -f1,3")).Stdout);
    }

    [Fact]
    public async Task ScriptsModulesShebangAndSubstitutionAsync()
    {
        var sh = PyShell();
        await sh.RunAsync("mkdir -p /tmp/w && cd /tmp/w");
        await sh.RunAsync("printf 'import sys\\nprint(\"script\", sys.argv)\\n' > s.py");
        Assert.Equal("script ['s.py', 'x']\n", (await sh.RunAsync("python3 s.py x")).Stdout);
        await sh.RunAsync("printf '#!/usr/bin/env python3\\nprint(\"shebang\")\\n' > t.py && chmod +x t.py");
        Assert.Equal("shebang\n", (await sh.RunAsync("./t.py")).Stdout);
        await sh.RunAsync("printf 'print(\"module\", __name__)\\n' > m.py");
        Assert.Equal("module __main__\n", (await sh.RunAsync("python3 -m m")).Stdout);
        Assert.Equal("1024\n", (await sh.RunAsync("echo 'print(2**10)' | python3")).Stdout);
        Assert.Equal("1024\n", (await sh.RunAsync("echo 'print(2**10)' | python3 -")).Stdout);
        Assert.Equal("[in]\n", (await sh.RunAsync("x=$(python3 -c 'print(\"in\")'); echo \"[$x]\"")).Stdout);
        Assert.Equal("2\n", (await sh.RunAsync("python3 -c 'print(\"a\\nb\")' | wc -l")).Stdout);
        Assert.Equal("{\n    \"a\": 1\n}\n", (await sh.RunAsync("echo '{\"a\":1}' | python3 -m json.tool")).Stdout);
        var r = await sh.RunAsync("python3 nope.py");
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("can't open file", r.Stderr);
    }

    [Fact]
    public async Task HelpAndVersionComeFromTheSpecAsync()
    {
        var spec = CommandSpec.Of("python3");
        var sh = PyShell();
        Assert.Equal(spec.Summary, sh.Commands["python3"].Description);
        Assert.Equal(spec.Help, (await sh.RunAsync("python3 --help")).Stdout);
        Assert.Equal(spec.Help, (await sh.RunAsync("python3 -h")).Stdout);
        Assert.Equal("Python 3.14.8\n", (await sh.RunAsync("python3 --version")).Stdout);
        Assert.Equal("Python 3.14.8\n", (await sh.RunAsync("python3 -V")).Stdout);
        Assert.Equal("3.14.8\n", (await sh.RunAsync("python3 -c 'import platform; print(platform.python_version())'")).Stdout);
    }

    [Fact]
    public async Task EnvironmentIsTheExportedVariablesAsync()
    {
        var r = await RunAsync("export A=1; B=2; C=3 python3 -c 'import os; print(os.environ.get(\"A\"), os.environ.get(\"B\"), os.environ.get(\"C\"), os.getcwd())'");
        Assert.Equal("1 None 3 /home/agent\n", r.Stdout);
    }

    [Fact]
    public async Task NoStateBetweenCallsAsync()
    {
        var sh = PyShell();
        await sh.RunAsync("python3 -c 'import builtins, sys; builtins.LEFT = 1; sys.path.append(\"/x\")'");
        Assert.Equal("False False\n", (await sh.RunAsync("python3 -c 'import builtins, sys; print(hasattr(builtins, \"LEFT\"), \"/x\" in sys.path)'")).Stdout);
        // each call gets fresh randomness, not the snapshot's
        var a = (await sh.RunAsync("python3 -c 'import random, os; print(random.random(), os.urandom(8).hex())'")).Stdout;
        var b = (await sh.RunAsync("python3 -c 'import random, os; print(random.random(), os.urandom(8).hex())'")).Stdout;
        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task ForkSnapshotAndRecordingKeepWorkingAsync()
    {
        var sh = PyShell();
        await sh.RunAsync("echo 'print(5)' > /tmp/p.py");
        Assert.Equal("5\n", (await sh.Fork().RunAsync("python3 /tmp/p.py")).Stdout);
        var snap = sh.Snapshot();
        await sh.RunAsync("rm /tmp/p.py");
        sh.Restore(snap);
        Assert.Equal("5\n", (await sh.RunAsync("python3 /tmp/p.py")).Stdout);

        var rec = sh.StartRecording();
        await sh.RunAsync("python3 -c 'open(\"/tmp/r\", \"w\").write(\"rec\")'");
        rec.Stop();
        var again = await rec.Recording.ShellAtAsync(0, s => s.RegisterPython()); // the machine after call 0, replayed with python3
        Assert.Equal("rec\n", (await again.RunAsync("python3 -c 'print(open(\"/tmp/r\").read())'")).Stdout);
    }

    [Fact]
    public async Task CompileCacheDirectoryAsync()
    {
        var root = Directory.CreateTempSubdirectory("topwater-python-cache").FullName;
        var dir = Path.Combine(root, "cache");
        var version = typeof(Wasmtime.Engine).Assembly.GetName().Version!.ToString();
        try
        {
            Wasi.GetRuntime(dir);
            var cwasm = Assert.Single(Directory.GetFiles(dir, "*.cwasm"));
            var keyFile = Path.Combine(dir, "cache.key");
            Assert.Equal(2, Directory.GetFiles(dir).Length); // the module and the key; no temporary file left
            Assert.Equal(32, File.ReadAllBytes(keyFile).Length);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(cwasm));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
            }

            Wasi.ForgetRuntime(dir);
            var sh = new Shell().RegisterPython(new PythonOptions { CacheDirectory = dir }); // deserialized, not compiled
            Assert.Equal("3\n", (await sh.RunAsync("python3 -c 'print(3)'")).Stdout);
            // a file that is not the one this module and Wasmtime wrote is never loaded: it is compiled again and replaced
            var good = File.ReadAllBytes(cwasm);
            var bad = (byte[])good.Clone();
            bad[32] ^= 1;
            File.WriteAllBytes(cwasm, bad);
            Wasi.ForgetRuntime(dir);
            Wasi.GetRuntime(dir);
            Assert.NotEqual(bad, File.ReadAllBytes(cwasm));
            if (!OperatingSystem.IsWindows()) // nor one others may write, nor one in a folder others may write, nor a link
            {
                var engine = Wasi.GetRuntime(dir).Engine;
                var key = CompileCache.Key(dir, version)!;
                Assert.NotNull(CompileCache.Load(engine, cwasm, key));
                File.SetUnixFileMode(cwasm, File.GetUnixFileMode(cwasm) | UnixFileMode.OtherWrite);
                Assert.Null(CompileCache.Load(engine, cwasm, key));
                File.SetUnixFileMode(cwasm, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                var link = Path.Combine(dir, "link.cwasm");
                File.CreateSymbolicLink(link, cwasm);
                Assert.Null(CompileCache.Load(engine, link, key));
                File.SetUnixFileMode(dir, File.GetUnixFileMode(dir) | UnixFileMode.GroupWrite);
                Assert.Null(CompileCache.Load(engine, cwasm, key));
                Assert.Null(CompileCache.Key(dir, version)); // a shared folder is not used at all
            }
        }
        finally
        {
            Wasi.ForgetRuntime(dir);
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// The package's gzipped module is the vendored xz's module (tools/python_wasm_gz.py writes it), and the xz and the
    /// standard library are the files MANIFEST pins.
    /// </summary>
    [Fact]
    public void TheCarriedInterpreterIsTheVendoredOne()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "assets", "python-wasm", "MANIFEST")))
        {
            root = root.Parent!;
        }

        var assets = Path.Combine(root.FullName, "assets", "python-wasm");
        var manifest = File.ReadAllText(Path.Combine(assets, "MANIFEST"));
        static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
        Assert.Contains($"{Sha(File.ReadAllBytes(Path.Combine(assets, "python.wasm.xz")))}  python.wasm.xz", manifest);
        Assert.Contains($"{Wasi.StdlibSha256}  python314.zip", manifest);
        Assert.Equal(Wasi.StdlibSha256, Sha(File.ReadAllBytes(Path.Combine(assets, "python314.zip"))));
        using var gz = new GZipStream(File.OpenRead(Path.Combine(assets, "python.wasm.gz")), CompressionMode.Decompress);
        using var wasm = new MemoryStream();
        gz.CopyTo(wasm);
        Assert.Equal(Wasi.ModuleSha256, Sha(wasm.ToArray()));
    }

    [Fact]
    public async Task OpenFilesAreOneFileAsync()
    {
        // what the program wrote and flushed is the file's, by any name, before it is closed (as one inode's contents are)
        var sh = PyShell();
        const string Program = """

            import os, shutil, tempfile
            f = open('a', 'w'); f.write('hello'); f.flush()
            print(repr(open('a').read()), os.stat('a').st_size, os.path.getsize('a'))
            shutil.copy('a', 'b'); print(repr(open('b').read()))
            t = open('t.tmp', 'w'); t.write('new'); t.flush(); os.replace('t.tmp', 'c'); t.write('er'); t.close()
            print(repr(open('c').read()), os.path.exists('t.tmp'))
            g = open('d', 'w'); g.write('AAAA'); g.flush(); h = open('d', 'a'); h.write('bb'); h.close(); g.close()
            print(repr(open('d').read()))
            with tempfile.TemporaryFile(dir='.') as tf:
                tf.write(b'x' * 10); tf.flush()
            u = open('u', 'w'); u.write('gone'); os.unlink('u'); u.write('!'); u.close()
            os.mkdir('dir'); v = open('dir/v', 'w'); v.write('moved'); os.rename('dir', 'dir2'); v.close()
            print(repr(open('dir2/v').read()), os.path.exists('dir'))

            """;
        await sh.RunAsync("mkdir -p /tmp/o && cd /tmp/o");
        var r = await sh.RunAsync($"python3 -c {Quote(Program)}; ls");
        Assert.True(r.Stdout == "'hello' 5 5\n'hello'\n'newer' False\n'AAAAbb'\n'moved' False\na\nb\nc\nd\ndir2\n", r.Stdout + r.Stderr);
    }

    [Fact]
    public async Task OutputKeepsItsOrderAsync()
    {
        var prog = Quote("import sys\nfor i in (1, 2):\n    print('e%d' % i, file=sys.stderr, flush=True)\n    print('o%d' % i, flush=True)");
        Assert.Equal("e1\no1\ne2\no2\n", (await RunAsync($"python3 -c {prog} 2>&1")).Stdout);
        Assert.Equal("e1\no1\ne2\no2\n", (await RunAsync($"x=$(python3 -c {prog} 2>&1); echo \"$x\"")).Stdout);
    }

    [Fact]
    public async Task RenamesAndLinksAnswerAsLinuxAsync()
    {
        const string Program = """

            import errno, os
            def t(f, *a):
                try:
                    f(*a); print('ok')
                except OSError as e:
                    print(type(e).__name__, errno.errorcode[e.errno])
            open('f1', 'w').write('1')
            t(os.rename, 'f1', 'f1'); print(open('f1').read())
            os.makedirs('full/e')
            t(os.rename, 'full', 'full/e'); print(os.path.isdir('full/e'))
            t(os.rename, 'full', 'full/e/x')
            t(os.link, 'full', 'l')

            """;
        var r = await RunAsync($"cd /tmp && python3 -c {Quote(Program)}");
        Assert.Equal("ok\n1\nOSError EINVAL\nTrue\nOSError EINVAL\nPermissionError EPERM\n", r.Stdout);
        Assert.Equal("", r.Stderr);
    }

    [Fact]
    public async Task AbortAsync()
    {
        var r = await RunAsync("python3 -c 'import os; os.abort()'");
        Assert.Equal(134, r.ExitCode);
        Assert.Equal("python3: fatal error: the program called abort()\n", r.Stderr);
    }

    // ---------- mounts, labels, audit ----------

    [Fact]
    public async Task ReadOnlyMountRefusesWritesAsync()
    {
        var sh = PyShell();
        var src = new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "source\n" });
        await sh.MountAsync("/mnt/ro", src);
        Assert.Equal("source\n", (await sh.RunAsync("python3 -c 'print(open(\"/mnt/ro/a.txt\").read(), end=\"\")'")).Stdout);
        var r = await sh.RunAsync("python3 -c 'open(\"/mnt/ro/a.txt\", \"w\").write(\"x\")'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("PermissionError", r.Stderr);
        Assert.Contains("PermissionError", (await sh.RunAsync("python3 -c 'open(\"/mnt/ro/new.txt\", \"w\")'")).Stderr);
        Assert.All(src.Calls, c => Assert.Contains(c.Op, new[] { "list", "stat", "read" }));
    }

    [Fact]
    public async Task StagedMountWritesBecomeChangesAsync()
    {
        var sh = PyShell();
        var src = new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "old\n" });
        await sh.MountAsync("/mnt/st", src, MountMode.Staged);
        await sh.RunAsync("python3 -c 'open(\"/mnt/st/a.txt\", \"a\").write(\"more\\n\"); open(\"/mnt/st/b.txt\", \"w\").write(\"b\\n\")'");
        var changes = sh.PendingChanges("/mnt/st").Select(c => (c.Kind, c.Path, Encoding.UTF8.GetString(c.Content ?? []))).OrderBy(c => c.Path).ToList();
        Assert.Equal([(MountChangeKind.Write, "/a.txt", "old\nmore\n"), (MountChangeKind.Write, "/b.txt", "b\n")], changes);
        Assert.DoesNotContain(src.Calls, c => c.Op == "write"); // nothing reached the source
    }

    [Fact]
    public async Task ASlowMountSourceEndsAtTheTimeLimitAsync()
    {
        var sh = PyShell();
        var src = new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "source\n" });
        await sh.MountAsync("/mnt/m", src);
        src.Hook = async (op, _) =>
        {
            if (op == "read")
            {
                await Task.Delay(3000);
            }
        };
        var r = await sh.RunAsync("timeout 1 python3 -c 'print(open(\"/mnt/\" + \"m/a.txt\").read())'; echo $?");
        Assert.EndsWith("124\n", r.Stdout);
    }

    [Fact]
    public async Task UnfetchedMountedFilesAreFetchedOnDemandAsync()
    {
        var sh = PyShell();
        var src = new MemorySource(new Dictionary<string, object?> { ["d/a.txt"] = "fetched\n" });
        await sh.MountAsync("/mnt/m", src);
        // the program finds the file itself: the command line names no mounted path, so nothing is fetched before it starts
        var r = await sh.RunAsync("python3 -c 'import os; d = \"/mnt/\" + \"m/d\"; print(os.listdir(d), open(d + \"/a.txt\").read(), end=\"\")'");
        Assert.True(r.Stdout == "['a.txt'] fetched\n", r.Stderr);
        Assert.Contains(src.Calls, c => c.Op == "read");
    }

    [Fact]
    public async Task ReadingAPrivateFileMakesTheOutputPrivateAsync()
    {
        var sh = PyShell(new ShellOptions { Labels = new LabelOptions { Mode = LabelMode.Enforce } });
        sh.Fs.WriteAllText("/tmp/priv", "salary 1\n");
        sh.Fs.SetLabel("/tmp/priv", DataLabel.Private);
        await sh.RunAsync("python3 -c 'open(\"/tmp/out\", \"w\").write(open(\"/tmp/\" + \"priv\").read().upper())'; echo done");
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/tmp/out")); // the path the program built is still a read the shell saw
        Assert.Equal(default, sh.SessionLabel); // nothing private was shown yet, as for `cat priv > out; echo done`
        Assert.Equal("SALARY 1\n", (await sh.RunAsync("python3 -c 'print(open(\"/tmp/out\").read(), end=\"\")'")).Stdout);
        Assert.Equal(DataLabel.Private, sh.SessionLabel);
    }

    [Fact]
    public async Task EachCallIsAuditedAsync()
    {
        var log = new List<string>();
        var sh = PyShell(new ShellOptions { Audit = new AuditOptions { Sink = log.Add, Key = new byte[32] } });
        await sh.RunAsync("python3 -c 'raise SystemExit(3)'");
        var record = JsonNode.Parse(Assert.Single(log))!.AsObject();
        Assert.Equal(3, (int)record["exit"]!);
    }

    [Fact]
    public async Task ShellsRunPythonAtTheSameTimeAsync()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => RunAsync($"python3 -c 'print({i} * {i})'")));
        Assert.Equal(["0\n", "1\n", "4\n", "9\n"], results.Select(r => r.Stdout));
    }

    // ---------- hostile programs: the host ----------

    /// <summary>
    /// A host file the machine does not have, and a host folder: open, os, pathlib, io and importlib find nothing there, and
    /// a write lands in the machine, never on the host.
    /// </summary>
    [Fact]
    public async Task HostFilesAreUnreachableAsync()
    {
        var host = Directory.CreateTempSubdirectory("topwater-python-host").FullName;
        try
        {
            var secret = Path.Combine(host, "secret.txt");
            File.WriteAllText(secret, "host secret\n");
            File.WriteAllText(Path.Combine(host, "evil.py"), "print('host code ran')\n");
            var sh = PyShell();
            foreach (var code in new[]
            {
                $"open('{secret}')",
                $"import os; os.open('{secret}', os.O_RDONLY)",
                $"import os; print(os.listdir('{host}'))",
                $"import pathlib; pathlib.Path('{secret}').read_text()",
                $"import io; io.FileIO('{secret}')",
                $"import importlib.util as u; s = u.spec_from_file_location('evil', '{host}/evil.py'); s.loader.exec_module(u.module_from_spec(s))",
                $"import sys; sys.path.insert(0, '{host}'); import evil",
                "open('/proc/self/environ')",
                "open('/proc/self/mem', 'rb')",
            })
            {
                var r = await sh.RunAsync($"python3 -c {Quote(code)}");
                Assert.True(r.ExitCode == 1 && (r.Stderr.Contains("FileNotFoundError") || r.Stderr.Contains("ModuleNotFoundError")), code + "\n" + r.Stderr);
                Assert.DoesNotContain("host", r.Stdout);
            }

            // a write to the host path makes a machine file (the parent must exist in the machine), never a host one
            var w = await sh.RunAsync($"python3 -c {Quote($"import os; os.makedirs('{host}'); open('{host}/new.txt', 'w').write('x'); open('{secret}', 'w').write('overwritten')")}");
            Assert.Equal(0, w.ExitCode);
            Assert.Equal("host secret\n", File.ReadAllText(secret));
            Assert.False(File.Exists(Path.Combine(host, "new.txt")));
            Assert.Equal("overwritten", sh.Fs.ReadAllText(secret));

            // ctypes isn't built in, so there is no foreign-function way out either
            Assert.Contains("ModuleNotFoundError: No module named 'ctypes'", (await sh.RunAsync("python3 -c 'import ctypes'")).Stderr);
        }
        finally
        {
            Directory.Delete(host, true);
        }
    }

    [Fact]
    public async Task PathsStayInTheMachineAsync()
    {
        var sh = PyShell();
        Assert.Equal("topwater\n", (await sh.RunAsync("python3 -c 'print(open(\"/../../../etc/hostname\").read(), end=\"\")'")).Stdout);
        Assert.Equal("topwater\n", (await sh.RunAsync("cd /tmp && python3 -c 'print(open(\"../../../../etc/hostname\").read(), end=\"\")'")).Stdout);
        await sh.RunAsync("ln -s /etc/hostname /tmp/link && ln -s /tmp/loop /tmp/loop && ln -s ../../../../../../etc /tmp/up");
        Assert.Equal("topwater\n", (await sh.RunAsync("python3 -c 'print(open(\"/tmp/link\").read(), end=\"\")'")).Stdout);
        Assert.Equal("topwater\n", (await sh.RunAsync("python3 -c 'print(open(\"/tmp/up/hostname\").read(), end=\"\")'")).Stdout);
        Assert.Contains("[Errno 32]", (await sh.RunAsync("python3 -c 'open(\"/tmp/loop\")'")).Stderr); // ELOOP, in WASI's numbering
        var walked = await sh.RunAsync("python3 -c 'import os; print(sorted(os.listdir(\"/\")) == sorted(os.listdir(\"/..\")))'");
        Assert.Equal("True\n", walked.Stdout);
    }

    [Fact]
    public async Task TheStandardLibraryIsReadOnlyAndCantBeEscapedAsync()
    {
        var sh = PyShell();
        const string Zip = Wasi.StdlibPath;
        foreach (var code in new[]
        {
            $"open('{Zip}', 'ab')",
            $"open('{Zip}', 'r+b')",
            $"import os; os.remove('{Zip}')",
            $"import os; os.rename('{Zip}', '/tmp/z')",
            $"import os; os.truncate('{Zip}', 0)",
            $"open('/tmp/x', 'w').close(); import os; os.replace('/tmp/x', '{Zip}')",
            $"import os; os.symlink('/tmp/x', '{Zip}')",
            $"import os; os.utime('{Zip}')",
        })
        {
            var r = await sh.RunAsync($"python3 -c {Quote(code)}");
            Assert.True(r.ExitCode == 1 && r.Stderr.Contains("Error"), code + "\n" + r.Stderr);
        }

        // the zip is a file, not a way into anything: paths under it are not found, and paths through it stay in the machine
        Assert.Contains("FileNotFoundError", (await sh.RunAsync($"python3 -c {Quote($"open('{Zip}/json/__init__.py')")}")).Stderr);
        Assert.Equal("topwater\n", (await sh.RunAsync($"python3 -c {Quote($"print(open('{Zip}/../../../../etc/hostname').read(), end='')")}")).Stdout);
        // still whole for the next call; commands don't see it
        Assert.Equal("1\n", (await sh.RunAsync("python3 -c 'import json; print(json.dumps(1))'")).Stdout);
        Assert.Equal("", (await sh.RunAsync("ls /usr/local/lib")).Stdout);
        // a module the agent plants beside its program is its own (as on Linux); the preloaded stdlib modules can't be shadowed
        await sh.RunAsync("mkdir -p /tmp/p && echo 'print(\"planted\")' > /tmp/p/json.py && echo 'print(\"mine\")' > /tmp/p/mymod.py");
        Assert.Equal("mine\n", (await sh.RunAsync("cd /tmp/p && python3 -c 'import json, mymod'")).Stdout);
    }

    [Fact]
    public async Task TheGuestSeesNoHostEnvironmentAsync()
    {
        const string Name = "TOPWATER_PYTHON_TEST_HOST_ONLY";
        Environment.SetEnvironmentVariable(Name, "leaked");
        try
        {
            var sh = PyShell();
            var r = await sh.RunAsync("python3 -c 'import os; print(sorted(os.environ))'; env | cut -d= -f1 | sort | tr '\\n' ' '");
            var lines = r.Stdout.Split('\n');
            Assert.DoesNotContain(Name, r.Stdout);
            var shellNames = lines[1].Trim().Split(' ').Order(StringComparer.Ordinal);
            Assert.Equal("[" + string.Join(", ", shellNames.Select(n => $"'{n}'")) + "]", lines[0]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Name, null);
        }
    }

    [Theory]
    [InlineData("import subprocess; subprocess.run([\"ls\"])", "OSError")]
    [InlineData("import os; os.system(\"ls\")", "AttributeError")]
    [InlineData("import os; os.popen(\"ls\")", "OSError")]
    [InlineData("import os; os.fork()", "AttributeError")]
    [InlineData("import os; os.execv(\"/bin/ls\", [\"ls\"])", "AttributeError")]
    [InlineData("import multiprocessing", "ModuleNotFoundError")]
    [InlineData("import threading; threading.Thread(target=print).start()", "RuntimeError")]
    [InlineData("import socket; socket.socket().connect((\"1.1.1.1\", 80))", "OSError")]
    [InlineData("import socket; socket.create_connection((\"example.com\", 80))", "AttributeError")] // no getaddrinfo in WASI
    [InlineData("import ssl", "ModuleNotFoundError")]
    public async Task NoProcessesThreadsOrSocketsAsync(string code, string error)
    {
        var r = await RunAsync($"python3 -c '{code}'");
        Assert.Equal(1, r.ExitCode);
        Assert.True(r.Stderr.Contains(error), r.Stderr);
    }

    /// <summary>
    /// The guest has no network, even in a shell whose web policy and approver let curl reach the host: urllib, requests,
    /// httpx and http.client fail cleanly, nothing reaches the network and the approver is never asked.
    /// </summary>
    [Fact]
    public async Task NoNetworkEvenWithAWebPolicyAsync()
    {
        var net = new Net();
        int asked = 0;
        var sh = PyShell(new ShellOptions
        {
            EffectApprover = (_, _) =>
            {
                Interlocked.Increment(ref asked);
                return ValueTask.FromResult(new EffectDecision(true));
            },
        }).AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, Methods = ["GET"], ApprovalMethods = ["POST"], Handler = net });
        Assert.Equal("ok\n", (await sh.RunAsync("curl -s http://api.test/a")).Stdout); // the policy works for curl
        foreach (var (code, error) in new[]
        {
            ("import urllib.request; urllib.request.urlopen('http://api.test/a')", "URLError"),
            ("import urllib.request; urllib.request.urlopen(urllib.request.Request('http://api.test/a', data=b'x'))", "URLError"),
            ("import requests; requests.get('http://api.test/a')", "ConnectionError"),
            ("import httpx; httpx.get('http://api.test/a')", "ConnectError"),
            ("import http.client; c = http.client.HTTPConnection('api.test'); c.request('GET', '/'); c.getresponse()", "Error"),
        })
        {
            var r = await sh.RunAsync($"python3 -c {Quote(code)}");
            Assert.True(r.ExitCode == 1 && r.Stderr.Contains(error) && r.Stderr.Contains("no network access"), code + "\n" + r.Stderr);
        }

        Assert.Equal(1, net.Sent); // curl's request only
        Assert.Equal(0, asked);
    }

    private sealed class Net : HttpMessageHandler
    {
        public int Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.Sent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok\n") });
        }
    }

    [Fact]
    public async Task PermissionsHoldAsync()
    {
        Assert.Contains("PermissionError", (await RunAsync("python3 -c 'open(\"/etc/passwd\", \"a\").write(\"x\")'")).Stderr);
        Assert.Contains("PermissionError", (await RunAsync("python3 -c 'import os; os.listdir(\"/root\")'")).Stderr);
        Assert.Contains("PermissionError", (await RunAsync("python3 -c 'open(\"/usr/bin/evil\", \"w\")'")).Stderr);
    }

    // ---------- hostile programs: limits ----------

    [Fact]
    public async Task BusyLoopAndSleepEndAtTheTimeLimitAsync()
    {
        Assert.Equal("124\n", (await RunAsync("timeout 1 python3 -c 'while True: pass'; echo $?")).Stdout);
        Assert.Equal("124\n", (await RunAsync("timeout 1 python3 -c 'import time; time.sleep(60)'; echo $?")).Stdout);
        var r = await RunAsync("python3 -c 'while True: pass'", new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(1) });
        Assert.Equal(124, r.ExitCode);
        Assert.NotNull(r.Trailer);
    }

    [Fact]
    public async Task CancellationStopsTheProgramAsync()
    {
        var sh = PyShell();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sh.RunAsync("python3 -c 'while True: pass'", cts.Token));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Equal("1\n", (await sh.RunAsync("python3 -c 'print(1)'")).Stdout);
    }

    [Fact]
    public async Task TimeLimitsHoldHoweverCallsFollowEachOtherAsync()
    {
        // one ticker however close the calls are: three timeouts in a row all reach their limit
        Assert.Equal("124\n124\n124\n", (await RunAsync("for i in 1 2 3; do timeout 1 python3 -c 'while True: pass'; echo $?; done")).Stdout);
        // many quick calls first do not make a later program's limit come early
        Assert.Equal("0\n", (await RunAsync("for i in $(seq 40); do python3 -c pass; done; " +
            "timeout 5 python3 -c 'import time\nt = time.monotonic()\nwhile time.monotonic() - t < 2: pass'; echo $?")).Stdout);
    }

    [Fact]
    public async Task MemoryIsCappedAsync()
    {
        var sh = new Shell().RegisterPython(new PythonOptions { MaxMemory = 96L << 20 });
        var r = await sh.RunAsync("python3 -c 'x = bytearray(200 << 20)'");
        Assert.Equal(1, r.ExitCode);
        Assert.EndsWith("MemoryError\n", r.Stderr);
        r = await sh.RunAsync("python3 -c '\nx = []\nwhile True: x.append(bytearray(1 << 20))'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("MemoryError", r.Stderr);
        r = await sh.RunAsync("python3 -c 'x = \"a\" * (1 << 30)'");
        Assert.Contains("MemoryError", r.Stderr);
        Assert.Equal("1\n", (await sh.RunAsync("python3 -c 'print(1)'")).Stdout); // the next call starts fresh
        Assert.Throws<ArgumentOutOfRangeException>(() => new Shell().RegisterPython(new PythonOptions { MaxMemory = 1 << 20 }));
    }

    [Fact]
    public async Task RecursionAndStackAsync()
    {
        var r = await RunAsync("python3 -c 'def f(): f()\nf()'");
        Assert.Equal(1, r.ExitCode);
        Assert.EndsWith("RecursionError: maximum recursion depth exceeded\n", r.Stderr);
        r = await RunAsync("python3 -c 'import json; json.loads(\"[\" * 200000)'; echo next");
        Assert.Equal("next\n", r.Stdout);
        Assert.True(r.Stderr.Contains("RecursionError") || r.Stderr.Contains("ran out of stack"), r.Stderr);
        // with the limit lifted, C recursion reaches the WebAssembly stack: the program ends, the host goes on
        r = await RunAsync("python3 -c 'import sys; sys.setrecursionlimit(10**8)\ndef f(n): return f(n + 1)\nf(0)'; echo next");
        Assert.Equal("next\n", r.Stdout);
        Assert.True(r.Stderr.Contains("RecursionError") || r.Stderr.Contains("ran out of stack"), r.Stderr);
    }

    [Fact]
    public async Task HugeFilesHitTheDiskCapAsync()
    {
        var sh = PyShell(new ShellOptions { MaxFileSystemBytes = 8L << 20 });
        var r = await sh.RunAsync("python3 -c '\nf = open(\"/tmp/big\", \"wb\")\nwhile True: f.write(b\"x\" * 65536)'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("No space left on device", r.Stderr);
        Assert.True(sh.Fs.UsedBytes <= 8L << 20);
        Assert.Equal(1, (await sh.RunAsync("python3 -c 'import os; os.truncate(\"/tmp/big\", 1 << 40)'")).ExitCode);
    }

    [Fact]
    public async Task AZipBombStopsAtTheLimitsAsync()
    {
        // 1 GB of zeros, about 1 MB compressed: extracting it would pass both the disk cap and the memory limit
        var sh = PyShell(new ShellOptions { MaxFileSystemBytes = 32L << 20 });
        using (var zip = new MemoryStream())
        {
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = archive.CreateEntry("zeros", CompressionLevel.SmallestSize).Open();
                var block = new byte[1 << 20];
                for (int i = 0; i < 1024; i++)
                {
                    entry.Write(block);
                }
            }

            sh.Fs.WriteAllBytes("/tmp/bomb.zip", zip.ToArray());
        }

        var r = await sh.RunAsync("cd /tmp && python3 -c 'import zipfile; zipfile.ZipFile(\"bomb.zip\").extractall(\"out\")'; echo $?");
        Assert.Equal("1\n", r.Stdout);
        Assert.Contains("No space left on device", r.Stderr);
        Assert.True(sh.Fs.UsedBytes <= 32L << 20);
        r = await sh.RunAsync("cd /tmp && python3 -c 'import zipfile; zipfile.ZipFile(\"bomb.zip\").read(\"zeros\")'; echo $?");
        Assert.Equal("1\n", r.Stdout);
        Assert.Contains("MemoryError", r.Stderr);
    }

    [Fact]
    public void AWriteThatRepeatsOneBufferIsRefusedBeforeItIsCopied()
    {
        // what a hand-made module could send: 1000 vectors over the same 64 MB
        using var engine = new Wasmtime.Engine();
        using var store = new Wasmtime.Store(engine);
        var memory = new Wasmtime.Memory(store, 1025);
        for (int i = 0; i < 1000; i++)
        {
            memory.WriteInt32(i * 8, 0);
            memory.WriteInt32((i * 8) + 4, 64 << 20);
        }

        var g = new Wasi.Guest(new Shell().Fs, [], [], [], 1 << 20, 256L << 20, [], DateTime.MaxValue, CancellationToken.None) { Memory = memory };
        g.Fds.Add(new Wasi.WasiFile(new Wasi.WasiNode("/tmp/f", new MemoryStream(), 0, 0), false, true, false));
        Wasi.s_current = g;
        try
        {
            // 64 GB in all: more than one call's i32 count, refused before a byte is copied
            Assert.Equal(Wasi.EINVAL, Assert.Throws<Wasi.WasiException>(() => Wasi.WriteFrom(1, 0, 1000, null)).Errno);
            Assert.Equal(Wasi.EINVAL, Assert.Throws<Wasi.WasiException>(() => Wasi.WriteFrom(g.Fds.Count - 1, 0, 1000, null)).Errno);
            // 31 of them, under 2 GB: past the output limit, and past MaxMemory's buffers for a file
            Assert.Throws<Wasi.OutputFullException>(() => Wasi.WriteFrom(1, 0, 31, null));
            Assert.Equal(Wasi.ENOSPC, Assert.Throws<Wasi.WasiException>(() => Wasi.WriteFrom(g.Fds.Count - 1, 0, 31, 0)).Errno);
        }
        finally
        {
            Wasi.s_current = null;
        }
    }

    [Fact]
    public async Task OutputFloodEndsTheCallAsync()
    {
        var r = await RunAsync("python3 -c 'while True: print(\"x\" * 1000)'", new ShellOptions { MaxStringBytes = 1 << 20 });
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("output too large", r.Stderr);
    }

    [Fact]
    public async Task DescriptorAbuseFailsCleanlyAsync()
    {
        Assert.Contains("Bad file descriptor", (await RunAsync("python3 -c 'import os; os.read(999, 1)'")).Stderr);
        var r = await RunAsync("python3 -c '\nfs = [open(\"/etc/hostname\") for _ in range(5000)]'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("OSError", r.Stderr);
        Assert.Equal("after\n", (await RunAsync("python3 -c 'import os; os.close(3); os.close(0); os.close(1); print(\"lost\")'; echo after")).Stdout);
    }
}
