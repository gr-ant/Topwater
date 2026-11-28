// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Tests incremental mirror sync and the bubblewrap launcher, each skipped where its programs are missing.
/// </summary>
public class HostBridgeTests2
{
    private static bool Unix => File.Exists("/bin/sh");
    private static bool HasBwrap => (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(d => File.Exists(Path.Combine(d, "bwrap")));

    /// <summary>
    /// Returns the bubblewrap launcher, or null (and the test is skipped) where bwrap is missing or can't make a sandbox here.
    /// </summary>
    private static Func<IReadOnlyList<string>, string, IReadOnlyList<string>>? Bwrap(bool network = false)
    {
        if (!HasBwrap)
        {
            return null;
        }
        // A runner may refuse the namespaces or mounts bwrap needs (seen on GitHub: "Can't remount /newroot/tmp"). Only that
        // probe failure skips the test.
        try { return HostSandbox.Bubblewrap(network); }
        catch (InvalidOperationException e) when (e.Message.StartsWith("bwrap cannot create a sandbox", StringComparison.Ordinal)) { return null; }
    }

    private static async Task<string> OutAsync(Shell shell, string cmd)
    {
        var r = await shell.RunAsync(cmd);
        Assert.True(r.ExitCode == 0, $"`{cmd}` exited {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    [Fact]
    public async Task UnchangedFilesAreNotRewrittenAndChangesStillSyncBothWaysAsync()
    {
        if (!Unix)
        {
            return;
        }

        var sh = new Shell();
        using var real = sh.RegisterHostCommand("realsh", "/bin/sh");
        await OutAsync(sh, "echo same > keep.txt && echo one > edit.txt && echo a > prog.txt && realsh -c true");
        var mirror = Path.Combine(real.Root, "home", "agent");
        var keep = Path.Combine(mirror, "keep.txt");
        var stamp = File.GetLastWriteTimeUtc(keep);

        // Right after the export, the agent changes one file and the program another, each keeping the same size.
        Assert.Equal("two\n", await OutAsync(sh, "echo two > edit.txt && realsh -c 'cat edit.txt; echo b > prog.txt'"));
        Assert.Equal("b\n", await OutAsync(sh, "cat prog.txt"));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(keep));

        // Deletions in both directions still travel.
        await OutAsync(sh, "rm keep.txt && realsh -c 'test ! -e keep.txt && rm prog.txt'");
        Assert.False(sh.Fs.Exists("/home/agent/prog.txt"));
        Assert.False(File.Exists(keep));

        // A binary file the program rewrites with the same size comes back.
        sh.Fs.WriteAllBytes("/home/agent/bin.dat", [0, 1, 2, 3]);
        await OutAsync(sh, "realsh -c 'printf \"\\000\\011\\012\\013\" > bin.dat'");
        Assert.Equal(new byte[] { 0, 9, 10, 11 }, sh.Fs.ReadAllBytes("/home/agent/bin.dat"));
    }

    [Fact]
    public async Task ManyQuickSameSizeRewritesAreAllSeenAsync()
    {
        if (!Unix)
        {
            return;
        }

        var sh = new Shell();
        using var real = sh.RegisterHostCommand("realsh", "/bin/sh");
        for (int i = 0; i < 10; i++)
        {
            // The program rewrites the file it was just given, in the same clock tick if the machine is fast.
            Assert.Equal($"{i}\n", await OutAsync(sh, $"echo {i} > n.txt && realsh -c 'cat n.txt; echo {(i + 1) % 10} > n.txt'"));
            Assert.Equal($"{(i + 1) % 10}\n", await OutAsync(sh, "cat n.txt"));
        }
    }

    // ---------- Bubblewrap ----------

    private static (Shell, HostCommand) Sandboxed(Func<IReadOnlyList<string>, string, IReadOnlyList<string>> bwrap)
    {
        var sh = new Shell();
        // RewritePaths is off, so these tests hit the sandbox and not the argument redirection.
        return (sh, sh.RegisterHostCommand("realsh", "/bin/sh", new HostCommandOptions { Launcher = bwrap, RewritePaths = false }));
    }

    [Fact]
    public async Task BubblewrapRunsTheProgramAndRoundTripsFilesAsync()
    {
        if (Bwrap() is not { } bwrap)
        {
            return;
        }

        var (sh, cmd) = Sandboxed(bwrap);
        using var _ = cmd;
        Assert.Equal("hello\n", await OutAsync(sh, "mkdir -p proj && cd proj && echo hello > in.txt && realsh -c 'cat in.txt; cp in.txt out.txt; echo t > /tmp/scratch; awk \"BEGIN{exit 0}\"'"));
        Assert.Equal("hello\n", await OutAsync(sh, "cat ~/proj/out.txt"));
        Assert.Equal("/home/agent/proj\n", await OutAsync(sh, "cd ~ && realsh -c 'cd \"$HOME\"/proj && pwd'"));
        Assert.False(sh.Fs.Exists("/tmp/scratch"));   // The program's /tmp is its own.
    }

    [Fact]
    public async Task BubblewrapHidesTheRealHomeAndOtherFilesAsync()
    {
        if (Bwrap() is not { } bwrap)
        {
            return;
        }

        var secret = Path.Combine(Path.GetTempPath(), $"topwater-secret-{Guid.NewGuid():N}");
        File.WriteAllText(secret, "secret");
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        var homeFile = Directory.EnumerateFiles(home).FirstOrDefault() ?? Path.Combine(home, ".bashrc");
        try
        {
            var (sh, cmd) = Sandboxed(bwrap);
            using var _ = cmd;
            var r = await sh.RunAsync($"realsh -c 'cat \"$1\" || cat \"$2\" || ls -A \"$3\"' x {secret} {homeFile} {home}");
            Assert.DoesNotContain("secret", r.Stdout);
            Assert.NotEqual(0, r.ExitCode);
            // The same command without the sandbox can read it, so the test means something.
            using var plain = sh.RegisterHostCommand("plainsh", "/bin/sh", new HostCommandOptions { RewritePaths = false });
            Assert.Equal("secret", await OutAsync(sh, $"plainsh -c 'cat \"$1\"' x {secret}"));
        }
        finally { File.Delete(secret); }
    }

    [Fact]
    public async Task GitInBubblewrapWorksButItsAliasesCannotReadHostFilesAsync()
    {
        if (!File.Exists("/usr/bin/git") || Bwrap() is not { } bwrap)
        {
            return;
        }

        var secret = Path.Combine(Path.GetTempPath(), $"topwater-secret-{Guid.NewGuid():N}");
        File.WriteAllText(secret, "secret");
        try
        {
            var sh = new Shell();
            using var git = sh.RegisterHostCommand("git", options: new HostCommandOptions
            {
                Launcher = bwrap,
                Environment = { ["GIT_AUTHOR_NAME"] = "A", ["GIT_AUTHOR_EMAIL"] = "a@x", ["GIT_COMMITTER_NAME"] = "A", ["GIT_COMMITTER_EMAIL"] = "a@x" },
            });
            Assert.Equal("1\n", await OutAsync(sh, "git init -q -b main && echo hi > a.txt && git add a.txt && git commit -qm first && git log --oneline | wc -l"));
            var r = await sh.RunAsync($"git -c alias.x='!cat {secret}' x");
            Assert.NotEqual(0, r.ExitCode);
            Assert.DoesNotContain("secret", r.Stdout);
        }
        finally { File.Delete(secret); }
    }

    [Fact]
    public async Task BubblewrapHasNoNetworkByDefaultAsync()
    {
        if (Bwrap() is not { } bwrap)
        {
            return;
        }

        var (sh, cmd) = Sandboxed(bwrap);
        using var _ = cmd;
        // A fresh network namespace has only the loopback interface.
        var ifaces = (await OutAsync(sh, "realsh -c 'cat /proc/net/dev'")).Split('\n').Skip(2).Where(l => l.Contains(':')).Select(l => l.Split(':')[0].Trim());
        Assert.Equal(["lo"], ifaces);
    }

    [Fact]
    public void BubblewrapLauncherBindsTheMirrorAndKeepsTheCommand()
    {
        if (Bwrap(network: true) is not { } net || Bwrap() is not { } off)
        {
            return;
        }

        var argv = net(["/usr/bin/git", "status"], "/tmp/mirror");
        Assert.Contains("--share-net", argv);
        Assert.Equal(["--bind", "/tmp/mirror", "/tmp/mirror", "--", "/usr/bin/git", "status"], argv.TakeLast(6));
        Assert.DoesNotContain("--share-net", off(["/usr/bin/git"], "/tmp/mirror"));
    }
}
