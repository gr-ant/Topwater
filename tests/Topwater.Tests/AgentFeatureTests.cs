// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Features agents reach for most: control flow, expansions, awk, diff and everyday utilities.
/// </summary>
public class AgentFeatureTests
{
    private static async Task<string> OutAsync(Shell shell, string cmd)
    {
        var r = await shell.RunAsync(cmd);
        Assert.True(r.ExitCode == 0, $"`{cmd}` exited {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    [Fact]
    public async Task AppCommandsGoThroughPathLikeProgramsAsync()
    {
        var sh = new Shell().Register("greet", ctx => { ctx.Stdout.WriteLine("app " + string.Join(' ', ctx.Args)); return 0; });
        Assert.Equal("app a\n/usr/bin/greet\n", await OutAsync(sh, "greet a; command -v greet"));
        // A script earlier on PATH shadows it, as a wrapper would.
        await OutAsync(sh, "mkdir -p ~/bin && printf '#!/bin/sh\\necho wrapped; /usr/bin/greet \"$@\"\\n' > ~/bin/greet && chmod +x ~/bin/greet");
        Assert.Equal("wrapped\napp b\n", await OutAsync(sh, "PATH=~/bin:$PATH greet b"));
        Assert.Equal(127, (await sh.RunAsync("PATH=/nowhere greet")).ExitCode);
        // Shell builtins have no program file and keep working whatever PATH holds.
        Assert.Equal("x\n", await OutAsync(sh, "PATH=/nowhere; cd /tmp; echo x"));
    }

    [Theory]
    [InlineData("printf '#!/usr/bin/env foo\\n' > b/foo")]
    [InlineData("printf '#!/usr/bin/timeout 5\\n' > b/foo")]
    [InlineData("printf '#!/usr/bin/env -S bar\\n' > b/foo; printf '#!/usr/bin/env -S foo\\n' > b/bar; chmod +x b/bar")]
    public async Task ShebangLoopsStopAtTheScriptNestingLimitAsync(string setup)
    {
        var sh = new Shell();
        await OutAsync(sh, $"mkdir b; {setup}; chmod +x b/foo");
        // Run under a deadline, so a regression fails the test instead of hanging it.
        var r = await Task.Run(() => sh.RunAsync("PATH=$PWD/b:$PATH foo")).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("[stopped: maximum script nesting level exceeded (100).", r.ToToolOutput());
        Assert.Equal("ok\n", await OutAsync(sh, "echo ok"));
    }

    [Fact]
    public async Task PathLookupDetailsAsync()
    {
        var sh = new Shell();
        await OutAsync(sh, "mkdir -p ~/bin b && printf 'echo hi\\n' > ~/bin/x && printf 'echo b\\n' > b/y && chmod +x ~/bin/x b/y");
        // A ~ at the start of a PATH entry is expanded during the search.
        Assert.Equal("hi\nx is hashed (/home/agent/bin/x)\n", await OutAsync(sh, "PATH=\"~/bin:$PATH\"; x; type x"));
        Assert.Equal("builtin hash -p /home/agent/bin/x x\n", await OutAsync(sh, "hash -l"));
        Assert.Equal("builtin hash -p /home/agent/bin/x x\n", await OutAsync(sh, "hash -lt x"));
        Assert.Equal("", await OutAsync(sh, "hash b/y; hash -r; hash -l"));
        foreach (var o in new[] { "t", "d", "lt" })
        {
            var r = await sh.RunAsync("hash -" + o);
            Assert.Equal((1, $"bash: line 1: hash: -{o[^1]}: option requires an argument\n"), (r.ExitCode, r.Stderr));
        }
        // A hashed program whose directory can no longer be searched.
        var d = await sh.RunAsync("PATH=$PWD/b:$PATH; y; chmod 000 b; y; echo $?; chmod 755 b");
        Assert.Equal(("b\n126\n", "bash: line 1: /home/agent/b/y: Permission denied\n"), (d.Stdout, d.Stderr));
    }

    [Fact]
    public async Task ScriptsRunWithArgumentsAsync()
    {
        var sh = new Shell();
        await OutAsync(sh, "cat > run.sh <<'EOF'\n#!/bin/bash\nset -e\necho \"script $1 $2 ($#)\"\nfor a in \"$@\"; do echo \"arg: $a\"; done\nEOF\nchmod +x run.sh");
        Assert.Equal("script x y z (2)\narg: x\narg: y z\n", await OutAsync(sh, "./run.sh x 'y z'"));
        Assert.Equal("script a  (1)\narg: a\n", await OutAsync(sh, "bash run.sh a"));
        await OutAsync(sh, "printf '#!/usr/bin/env python3\\nprint(1)\\n' > p.py && chmod +x p.py");
        var r = await sh.RunAsync("./p.py");
        Assert.Equal(127, r.ExitCode);
        Assert.Contains("python3\u2019: No such file or directory", r.Stderr);
        Assert.Equal(127, (await sh.RunAsync("./missing.sh")).ExitCode);
        Assert.Equal(2, (await sh.RunAsync("exit 2")).ExitCode);
        var e = await sh.RunAsync("set -e; echo one; false; echo two");
        Assert.Equal(("one\n", 1), (e.Stdout, e.ExitCode));
    }

    [Fact]
    public async Task AwkAsync()
    {
        var sh = new Shell();
        sh.Fs.WriteAllText("/home/agent/data.csv", "name,dept,salary\nann,eng,120\nbob,ops,90\ncat,eng,100\n");
        Assert.Equal("ann\nbob\ncat\n", await OutAsync(sh, "awk -F, 'NR>1 {print $1}' data.csv"));
        Assert.Equal("310\n", await OutAsync(sh, "awk -F, 'NR>1 {s+=$3} END {print s}' data.csv"));
        Assert.Equal("eng 220\nops 90\n", await OutAsync(sh, "awk -F, 'NR>1 {t[$2]+=$3} END {for (d in t) print d, t[d]}' data.csv | sort"));
        Assert.Equal("ann:120.00\n", await OutAsync(sh, "awk -F, 'NR > 1 && $3 > 100 {printf \"%s:%.2f\\n\", $1, $3}' data.csv"));
        Assert.Equal("4\n", await OutAsync(sh, "awk 'END {print NR}' data.csv"));
        Assert.Equal("bob\n", await OutAsync(sh, "awk -F, '/ops/ {print $1}' data.csv"));
        Assert.Equal("a\nb\n", await OutAsync(sh, "printf 'a\\nb\\na\\nb\\n' | awk '!seen[$0]++'"));
        Assert.Equal("3 c\n", await OutAsync(sh, "echo 'a b c' | awk '{print NF, $NF}'"));
        Assert.Equal("X-b\n", await OutAsync(sh, "echo 'a-b' | awk '{sub(/a/, \"X\"); print}'"));
        Assert.Equal("3 HELLO ell\n", await OutAsync(sh, "echo hello | awk '{n=gsub(/l/, \"L\"); print n-1+2, toupper(\"hello\"), substr(\"hello\", 2, 3)}'"));
        Assert.Equal("1-2-3\n", await OutAsync(sh, "echo '1 2 3' | awk -v OFS=- '{$1=$1; print}'"));
        Assert.Equal("x=5\n", await OutAsync(sh, "awk -v n=5 'BEGIN {print \"x=\" n}'"));
        Assert.Equal("2\n", await OutAsync(sh, "awk 'BEGIN {n = split(\"a:b\", parts, \":\"); print n}'"));
        Assert.Equal("big\nsmall\n", await OutAsync(sh, "printf '10\\n2\\n' | awk '{if ($1 > 5) print \"big\"; else print \"small\"}'"));
        Assert.Equal("line2\nline3\n", await OutAsync(sh, "printf 'line1\\nline2\\nline3\\nline4\\n' | awk '/line2/,/line3/'"));
        Assert.Equal("0.333333\n", await OutAsync(sh, "awk 'BEGIN {print 1/3}'"));
        await OutAsync(sh, "awk -F, 'NR>1 {print $1 > \"names.txt\"}' data.csv");
        Assert.Equal("ann\nbob\ncat\n", sh.Fs.ReadAllText("/home/agent/names.txt"));
    }

    [Fact]
    public async Task DiffAndUtilitiesAsync()
    {
        var sh = new Shell();
        sh.Fs.WriteAllText("/home/agent/a.txt", "one\ntwo\nthree\n");
        sh.Fs.WriteAllText("/home/agent/b.txt", "one\nTWO\nthree\nfour\n");
        var r = await sh.RunAsync("diff a.txt b.txt");
        Assert.Equal(1, r.ExitCode);
        Assert.Equal("2c2\n< two\n---\n> TWO\n3a4\n> four\n", r.Stdout);
        r = await sh.RunAsync("diff -u a.txt b.txt");
        Assert.Equal("--- a.txt\n+++ b.txt\n@@ -1,3 +1,4 @@\n one\n-two\n+TWO\n three\n+four\n", r.Stdout);
        Assert.Equal("", await OutAsync(sh, "diff a.txt a.txt"));

        Assert.Equal("app.tar.gz\n/var/log\nreport\n", await OutAsync(sh, "basename /var/log/app.tar.gz; dirname /var/log/app.tar.gz; basename report.txt .txt"));
        Assert.Equal("/home/agent/a.txt\n", await OutAsync(sh, "realpath a.txt"));
        Assert.Equal("1\n2\n3\n", await OutAsync(sh, "seq 3"));
        Assert.Equal("0,5,10\n", await OutAsync(sh, "seq -s, 0 5 10"));
        Assert.Equal("14\n", await OutAsync(sh, "stat -c %s a.txt"));
        Assert.Equal("a.txt: ASCII text\n", await OutAsync(sh, "file a.txt"));
        Assert.Equal("three\ntwo\none\n", await OutAsync(sh, "tac a.txt"));
        Assert.Equal("olleh\n", await OutAsync(sh, "echo hello | rev"));
        Assert.Equal("one,two,three\n", await OutAsync(sh, "paste -sd, a.txt"));
        Assert.Equal("     1\tone\n     2\ttwo\n     3\tthree\n", await OutAsync(sh, "nl a.txt"));
        Assert.Equal("aGVsbG8=\nhello", await OutAsync(sh, "echo -n hello | base64; echo aGVsbG8= | base64 -d"));
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824  -\n", await OutAsync(sh, "echo -n hello | sha256sum"));
        Assert.Equal("a    bb\nccc  d\n", await OutAsync(sh, "printf 'a bb\\nccc d\\n' | column -t"));
        Assert.StartsWith("/tmp/tmp.", await OutAsync(sh, "mktemp"));
        Assert.Contains("ID=ubuntu", await OutAsync(sh, "cat /etc/os-release"));
        Assert.Contains("grep\n", await OutAsync(sh, "ls /usr/bin"));
        Assert.Equal("", await OutAsync(sh, "cat /dev/null; echo hi > /dev/null"));
        Assert.Equal("uid=1000(agent) gid=1000(agent) groups=1000(agent)\n4\n", await OutAsync(sh, "id; nproc"));
        Assert.Equal(124, (await sh.RunAsync("timeout 0.05 sleep 5")).ExitCode);
        Assert.StartsWith("mawk", await OutAsync(sh, "awk --version"));
        Assert.Equal("a.txt\nb.txt\n", await OutAsync(sh, "find . -mmin -5 -name '*.txt' | sort | sed 's|./||'"));
        Assert.Equal("", await OutAsync(sh, "grep -rIl ELF /usr/bin; ls -d /var/tmp /opt >/dev/null"));
    }

    /// <summary>
    /// Gaps found by running Gemini against the shell (examples/gemini_harness.py).
    /// </summary>
    [Fact]
    public async Task GapsFoundByRealModelAsync()
    {
        var sh = new Shell();
        await OutAsync(sh, "mkdir -p project/src && touch project/src/a.py project/src/b.py project/README.md");
        // The script Gemini wrote: read -d '' with find -print0 and process substitution.
        await OutAsync(sh, "cat << 'EOF' > ~/backup.sh\n#!/bin/bash\nset -e\nBACKUP_DIR=\"$HOME/backup\"\nmkdir -p \"$BACKUP_DIR\"\ncount=0\n" +
                      "while IFS= read -r -d '' file; do\n    cp \"$file\" \"$BACKUP_DIR/\"\n    count=$((count + 1))\n" +
                      "done < <(find \"$HOME/project\" -type f -name \"*.py\" -print0)\necho \"$count\"\nEOF\nchmod +x ~/backup.sh");
        Assert.Equal("2\n", await OutAsync(sh, "~/backup.sh"));
        Assert.Equal("a.py\nb.py\n", await OutAsync(sh, "ls backup"));
        Assert.Equal("", await OutAsync(sh, "ls /dev/fd")); // Process-substitution files are cleaned up.

        Assert.Equal("project/README.md\nproject/src/a.py\nproject/src/b.py\n", await OutAsync(sh, "find project -name '*.md' -o -name '*.py' | sort"));
        Assert.Equal("project/src\n", await OutAsync(sh, "find project -type d ! -name project"));
        Assert.Equal("x\nx\n", await OutAsync(sh, "echo x > project/src/a.py; echo x > project/src/b.py; find project -name '*.py' -exec cat {} \\;"));
        Assert.Equal("x\nx\n", await OutAsync(sh, "find project -name '*.py' -exec cat {} +"));
        await OutAsync(sh, "find project -name '*.md' -delete");
        Assert.False(sh.Fs.Exists("/home/agent/project/README.md"));

        Assert.Equal("project:\nsrc\n\nproject/src:\na.py\nb.py\n", await OutAsync(sh, "ls -R project"));
        Assert.Equal("sort (GNU coreutils) 9.4\n", await OutAsync(sh, "sort --version"));
        Assert.StartsWith("GNU bash, version 5", await OutAsync(sh, "bash --version"));
        Assert.Equal("file\n", await OutAsync(sh, "type -t ls"));
        Assert.Contains("/bin/sh", await OutAsync(sh, "ls /bin/sh /etc/issue"));
        Assert.Equal("a|b\n", await OutAsync(sh, "printf 'a,b' | { IFS= read -r -d , x; read -r y; echo \"$x|$y\"; }"));
        Assert.Equal("3\n", await OutAsync(sh, "wc -l < <(printf '1\\n2\\n3\\n')"));
        Assert.Equal("north 220\nsouth 100\neast 42\n", await OutAsync(sh, "printf 'south 100\\neast 42\\nnorth 220\\n' | sort -k2,2nr"));
        Assert.Equal("b,2,x\na,10,y\n", await OutAsync(sh, "printf 'a,10,y\\nb,2,x\\n' | sort -t, -k2n --debug"));
        Assert.Equal("project/src/a.py:x\n", await OutAsync(sh, "mkdir -p project/node_modules; echo x > project/node_modules/z.py; echo x > project/n.txt; grep -r --include='*.py' --exclude=b.py --exclude-dir={node_modules,.git} x project"));
    }

    /// <summary>
    /// The agent is a regular, non-root user.
    /// </summary>
    [Fact]
    public async Task RegularUserPermissionsAsync()
    {
        var sh = new Shell();
        // chmod on the agent's own files is real and visible.
        await OutAsync(sh, "printf 'echo ran' > s.sh");
        var r = await sh.RunAsync("./s.sh");
        Assert.Equal((126, "bash: line 1: ./s.sh: Permission denied\n"), (r.ExitCode, r.Stderr));
        Assert.Equal("-rw-r--r--\n-rwxr-xr-x\nran\n", await OutAsync(sh, "ls -l s.sh | cut -c1-10; chmod +x s.sh; ls -l s.sh | cut -c1-10; ./s.sh"));
        Assert.Equal("mode of 's.sh' changed from 0755 (rwxr-xr-x) to 0700 (rwx------)\n", await OutAsync(sh, "chmod -v go-rx s.sh"));
        Assert.Equal("640 agent\n", await OutAsync(sh, "chmod 640 s.sh; stat -c '%a %U' s.sh"));
        Assert.Equal("ok\n", await OutAsync(sh, "[ -x /usr/bin/grep ] && [ ! -w /etc/passwd ] && [ -w ~ ] && echo ok"));

        // System areas belong to root.
        foreach (var (cmd, err) in new[]
        {
            ("echo x > /etc/motd", "bash: line 1: /etc/motd: Permission denied\n"),
            ("rm /usr/bin/grep", "rm: cannot remove '/usr/bin/grep': Permission denied\n"),
            ("chmod 777 /etc/passwd", "chmod: changing permissions of '/etc/passwd': Operation not permitted\n"),
            ("chown agent /etc/passwd", "chown: changing ownership of '/etc/passwd': Operation not permitted\n"),
            ("ls /root", "ls: cannot open directory '/root': Permission denied\n"),
            ("sudo cat /etc/shadow", "agent is not in the sudoers file.\n"),
        })
        {
            r = await sh.RunAsync(cmd);
            Assert.True(r.ExitCode != 0 && r.Stderr == err, $"{cmd}: [{r.ExitCode}] {r.Stderr}");
        }
        Assert.True(sh.Fs.IsFile("/usr/bin/grep"));
        Assert.Contains("root:x:0:0", await OutAsync(sh, "cat /etc/passwd"));               // It is still readable.
        Assert.Equal("drwxrwxrwt root\n", await OutAsync(sh, "stat -c '%A %U' /tmp"));      // Shared scratch space.
        Assert.Equal("x\n", await OutAsync(sh, "echo x > /tmp/f && cat /tmp/f"));
        r = await sh.RunAsync("find / -name shadow");                                  // Unreadable directories are reported, not fatal.
        Assert.Equal((1, "find: \u2018/proc/tty/driver\u2019: Permission denied\nfind: \u2018/root\u2019: Permission denied\n" +
            "find: \u2018/var/cache/apt/archives/partial\u2019: Permission denied\nfind: \u2018/var/cache/ldconfig\u2019: Permission denied\n"), (r.ExitCode, r.Stderr));

        // The app itself is unrestricted, and files it creates belong to the directory's owner.
        sh.Fs.WriteAllText("/etc/app.conf", "mode=prod");
        sh.Fs.WriteAllText("/home/agent/notes.txt", "hi");
        Assert.Equal("root\nagent\n", await OutAsync(sh, "stat -c %U /etc/app.conf ~/notes.txt"));
        Assert.Equal("hi!\n", await OutAsync(sh, "echo '!' >> ~/notes.txt; tr -d '\\n' < ~/notes.txt; echo"));
    }

    [Fact]
    public async Task RunawayLoopsAreStoppedAsync()
    {
        var sh = new Shell(new ShellOptions { MaxLoopIterations = 50 });
        var r = await sh.RunAsync("while true; do :; done");
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("loop aborted", r.Stderr);
    }
}

/// <summary>
/// Details a model checks when it is deciding whether the machine is real.
/// </summary>
public class RealismTests
{
    [Fact]
    public async Task ShellBuiltinsAreNotProgramFilesAndSystemFilesAreOldAsync()
    {
        var sh = new Shell().Register("orders", _ => 0);
        var bin = (await sh.RunAsync("ls /bin")).Stdout.Split('\n');
        foreach (var name in new[] { "eval", "cd", "export", "break", "source", "history" })
        {
            Assert.DoesNotContain(name, bin);
        }

        foreach (var name in new[] { "ls", "grep", "test", "echo", "orders" })
        {
            Assert.Contains(name, bin);
        }

        Assert.Equal("ok\n", (await sh.RunAsync("eval 'echo ok'; cd /tmp && export X=1 && type cd >/dev/null")).Stdout);

        // Nothing outside the agent's own areas looks recently modified.
        await sh.RunAsync("echo hi > ~/new.txt");
        Assert.Equal("/home/agent\n/home/agent/new.txt\n", (await sh.RunAsync("find / -mmin -120 -not -path '/tmp*' -not -path '/var/tmp*' -not -path '/proc*' -not -path '/sys' -not -path '/run' 2>/dev/null | sort")).Stdout);
    }
}

public class LivedInMachineTests
{
    [Fact]
    public async Task TheMachineHasTheUsualClutterAsync()
    {
        var sh = new Shell().Register("orders", _ => 0);
        async Task<string> Out(string c) => (await sh.RunAsync(c)).Stdout;

        Assert.Contains("HISTSIZE=1000", await Out("cat ~/.bashrc"));
        Assert.Equal(".bash_logout\n.bashrc\n.profile\n", await Out("ls -A ~"));
        Assert.Equal("", await Out("ls ~"));
        foreach (var dir in new[] { "proc", "sys", "lib", "sbin", "run", "boot" })
        {
            Assert.Contains(dir, (await Out("ls /")).Split('\n'));
        }

        Assert.Equal("4\n", await Out("grep -c ^processor /proc/cpuinfo"));
        Assert.Equal(await Out("nproc"), await Out("grep -c ^processor /proc/cpuinfo"));
        Assert.Contains("8014880", await Out("grep MemTotal /proc/meminfo"));
        Assert.Contains("topwater", await Out("cat /etc/hosts"));
        Assert.Contains("agent:x:1000:", await Out("cat /etc/group"));

        // Programs are not all the same suspicious 16 bytes.
        long grep = long.Parse(await Out("stat -c %s /usr/bin/grep")), orders = long.Parse(await Out("stat -c %s /usr/bin/orders"));
        Assert.True(grep > 10_000 && orders > 10_000 && grep != orders);
    }
}
