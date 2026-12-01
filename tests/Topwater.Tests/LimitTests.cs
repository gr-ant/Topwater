// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Resource limits (decision 007): every exhaustion recipe ends in bounded time with its message, and the shell stays usable.
/// </summary>
public class LimitTests
{
    private static Shell Quick(double seconds = 1) => new(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(seconds) });

    /// <summary>
    /// Runs a call that must hit the time limit; checks exit 124, the trailer, the bound, and that the next call works.
    /// </summary>
    private static async Task<ShellResult> HitsTimeLimitAsync(Shell sh, string cmd, double seconds = 1)
    {
        var (r, _) = await TestHost.Timed(() => sh.RunAsync(cmd));
        Assert.Equal(124, r.ExitCode);
        Assert.EndsWith($"[stopped: this call exceeded the {seconds} s time limit; split the work into shorter calls. Running it again will hit the same limit. Files and variables changed before this point are kept.]", r.ToToolOutput());
        Assert.Equal("ok\n", (await sh.RunAsync("echo ok")).Stdout);
        return r;
    }

    [Fact]
    public async Task SleepForeverStopsAtTheCallLimitAndKeepsEarlierOutputAsync()
    {
        var sh = Quick();
        var r = await HitsTimeLimitAsync(sh, "x=kept; echo before; sleep 99999 2>/dev/null");
        Assert.StartsWith("before\n", r.ToToolOutput());
        Assert.Equal("kept\n", (await sh.RunAsync("echo $x")).Stdout);
    }

    [Fact]
    public void CallBudgetCountsHeldCharsStepsAndLevels()
    {
        var budget = new Shell(new ShellOptions { MaxStringBytes = 100 }).Budget;
        budget.Retain(60, "output", "filter");
        var full = Assert.Throws<LimitExceeded>(() => budget.Retain(41, "sort: input", "use fewer files"));
        Assert.Contains("sort: input too large (limit 100 bytes); use fewer files", full.Message);
        Assert.Equal(60, budget.Held); // A refused amount is not counted.
        budget.Release(60);
        budget.Retain(100, "output", "filter");

        budget.Step(CancellationToken.None, 5);
        Assert.Equal(5, budget.Steps);
        Assert.Throws<OperationCanceledException>(() => budget.Step(new CancellationToken(true)));

        var depth = CallBudget.Depth(2, () => new LimitExceeded("too deep", "nesting"));
        using (depth.Enter())
        {
            using var second = depth.Enter();
            Assert.Throws<LimitExceeded>(() => depth.Enter());
            Assert.Equal(2, depth.Level);
        }

        Assert.Equal(0, depth.Level);
    }

    [Fact]
    public async Task ConfiguredDurationIsPrintedAsync() => await HitsTimeLimitAsync(Quick(1.5), "sleep 60", 1.5);

    [Fact]
    public async Task ShellLoopOfAwkRunsStopsAtTheCallLimitAsync() =>
        await HitsTimeLimitAsync(Quick(), "while :; do awk 'BEGIN { while (1) x++ }' 2>/dev/null; done");

    [Fact]
    public async Task SlowRegexOverManyLinesStopsAtTheCallLimitAsync() =>
        await HitsTimeLimitAsync(Quick(), "x=$(printf 'a%.0s' {1..22})b; for i in {1..5000}; do echo $x; done > s.txt; grep -cE '(a|aa)+$' s.txt 2>/dev/null");

    [Theory]
    [InlineData("awk 'BEGIN { while (1) x++ }'")]
    [InlineData("sed ':a; s/^/x/; ba' <<< x")] // The pattern space grows, so each step is slower than the last.
    [InlineData("jq -n 'last(range(1e12))'")]
    public async Task TimeoutInterruptsABuiltInLoopAsync(string loop)
    {
        var sh = new Shell();
        var (r, _) = await TestHost.Timed(() => sh.RunAsync($"timeout 0.1 {loop}; echo $?"));
        Assert.Equal("124\n", r.Stdout);
    }

    [Fact]
    public async Task LoopLimitNamesWhichLimitTrippedAsync()
    {
        var sh = new Shell(new ShellOptions { MaxLoopIterations = 10 });
        var one = await sh.RunAsync("while :; do :; done 2>/dev/null");
        Assert.Contains("loop aborted after 10 iterations (the limit for one loop)", one.Stderr);
        Assert.StartsWith("[stopped: loop aborted after 10 iterations", one.ToToolOutput().Split('\n')[^1]);
        var all = await sh.RunAsync("for i in {1..10}; do for j in {1..10}; do :; done; done");
        Assert.Contains("loop aborted after 100 iterations in this call (the limit for all loops in one call)", all.Stderr);
    }

    // ---------- File system ----------

    private static Shell SmallDisk() => new(new ShellOptions { MaxFileSystemBytes = 1L << 20, MaxLoopIterations = 5_000 });
    private const string Kilobyte = "x=$(printf '%01023d' 0); ";

    [Fact]
    public async Task AppendLoopStopsAtTheCapAndRmFreesSpaceAsync()
    {
        var sh = SmallDisk();
        var r = await sh.RunAsync(Kilobyte + "for i in {1..2000}; do echo $x >> f.txt; done; echo done");
        Assert.Contains("bash: line 1: /home/agent/f.txt: No space left on device", r.Stderr);
        Assert.EndsWith("done\n", r.Stdout); // The call goes on.
        Assert.True(sh.Fs.UsedBytes <= 1L << 20);
        Assert.Equal("1\n", (await sh.RunAsync(Kilobyte + "echo $x >> f.txt; echo $?")).Stdout);
        var df = (await sh.RunAsync("df -h .")).Stdout;
        Assert.Matches(@"/dev/sda1\s+1\.0M\s+1\.0M\s+\d+\s+100% /", df);
        Assert.Equal("0\n", (await sh.RunAsync("rm f.txt; echo hi > g.txt; echo $?")).Stdout);
        Assert.Matches(@"/dev/sda1\s+1\.0M\s+\S+K\s+", (await sh.RunAsync("df -h .")).Stdout);
    }

    [Fact]
    public async Task UnboundedAppendLoopEndsAtTheLoopLimitAsync()
    {
        var r = await SmallDisk().RunAsync(Kilobyte + "while :; do echo $x >> f.txt; done");
        Assert.Contains("No space left on device", r.Stderr);
        Assert.Contains("loop aborted after 5000 iterations", r.ToToolOutput());
    }

    [Fact]
    public async Task CpRecursiveStopsAtTheCapAsync()
    {
        var sh = SmallDisk();
        var r = await sh.RunAsync(Kilobyte + "mkdir d; for i in {1..400}; do echo $x > d/$i; done; cp -r d d2; echo $?; cp -r d d3");
        Assert.Equal("0\n", r.Stdout);
        Assert.Contains("cp: error writing 'd3': No space left on device", r.Stderr);
        Assert.Equal(1, r.ExitCode);
        Assert.False(sh.Fs.Exists("/home/agent/d3"));
    }

    [Fact]
    public async Task TarExtractStopsAtTheCapAsync()
    {
        var sh = SmallDisk();
        var r = await sh.RunAsync(Kilobyte + "mkdir d; for i in {1..600}; do echo $x > d/$i; done; tar czf d.tgz d; rm -r d; mkdir a b; tar xzf d.tgz -C a; echo $?; tar xzf d.tgz -C b");
        Assert.StartsWith("0\n", r.Stdout);
        Assert.Contains("Cannot open: No space left on device", r.Stderr);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Equal("ok\n", (await sh.RunAsync("rm -r a b; tar xzf d.tgz -C . && echo ok")).Stdout);
    }

    [Fact]
    public async Task HostWritesAreCountedButNeverRefusedAsync()
    {
        var sh = SmallDisk();
        sh.Fs.WriteAllText("/data.txt", new string('x', 2 << 20));
        sh.Fs.AddDocument("/docs/a.bin", new byte[100]);
        Assert.True(sh.Fs.UsedBytes > 2 << 20);
        var r = await sh.RunAsync("df .; echo y > y.txt");
        Assert.Matches(@"/dev/sda1\s+1024\s+20\d\d\s+0\s+", r.Stdout);
        Assert.Contains("No space left on device", r.Stderr);
    }

    // ---------- Strings ----------

    private static Shell SmallStrings() => new(new ShellOptions { MaxStringBytes = 1L << 20 });

    /// <summary>
    /// Runs a call that must hit the string limit: exit 1, the message on stderr and in the trailer, then a working shell.
    /// </summary>
    private static async Task<ShellResult> HitsStringLimitAsync(Shell sh, string cmd, string message)
    {
        var (r, _) = await TestHost.Timed(() => sh.RunAsync(cmd));
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("bash: " + message, r.Stderr);
        var last = r.ToToolOutput().Split('\n')[^1];
        Assert.StartsWith("[stopped: " + message, last);
        Assert.EndsWith("Running it again will hit the same limit. Files and variables changed before this point are kept.]", last);
        Assert.Equal("ok\n", (await sh.RunAsync("echo ok")).Stdout);
        return r;
    }

    [Fact]
    public async Task BashStringDoublingStopsAtTheDefaultLimitAsync() =>
        await HitsStringLimitAsync(new Shell(), "x=a; while :; do x=$x$x; done 2>/dev/null", "variables in total too large (limit 32 MB)");

    [Theory]
    [InlineData("awk 'BEGIN { x = \"a\"; while (1) x = x x }' 2>/dev/null", "awk: string too large (limit 1 MB)")]
    [InlineData("awk 'BEGIN { x = \"ab\"; while (1) gsub(/./, \"&&\", x) }'", "awk: string too large (limit 1 MB)")]
    [InlineData("echo a | sed ':a; s/.*/&&/; ba' 2>/dev/null", "sed: pattern space too large (limit 1 MB)")]
    [InlineData("jq -n 'reduce range(100) as $i (\"a\"; . + .)' 2>/dev/null", "jq: value too large (limit 1 MB)")]
    [InlineData("jq -n 'reduce range(100) as $i ([1]; . + .)'", "jq: value too large (limit 1 MB)")]
    [InlineData("jq -n '\"ab\" * 1e12'", "jq: value too large (limit 1 MB)")]
    [InlineData("x=$(printf '%02000d' 0); y=${x//?/$x}", "expansion too large (limit 1 MB)")]
    [InlineData("m=$(printf '%01000d' 0); echo {1..10000}$m >/dev/null", "expansion too large (limit 1 MB)")]
    [InlineData("big=$(printf '%0100000d' 0); for ((i = 0; i < 1000000; i++)); do a[i]=$big; done", "variables in total too large (limit 1 MB)")]
    [InlineData("awk 'BEGIN { for (i = 0; i < 2100; i++) printf \"%01000d\", 0 }' > f; read -r x < f", "x: value too large (limit 1 MB)")]
    [InlineData("awk 'BEGIN { for (i = 0; i < 2100; i++) printf \"%01000d\", 0 }' > f; cat f 2>/dev/null", "output too large (limit 1 MB)")]
    [InlineData("awk 'BEGIN { for (i = 0; i < 2100; i++) printf \"%01000d\", 0 }' > f; cat f | wc -c", "output too large (limit 1 MB)")]
    [InlineData("awk 'BEGIN { for (i = 0; i < 2100; i++) printf \"%01000d\", 0 }' > f; x=$(cat f)", "output too large (limit 1 MB)")]
    // Aliases and traps live as long as the session, as variables do, and used not to be counted at all.
    [InlineData("v=$(printf '%010000d' 0); v=$v$v$v$v$v$v$v$v$v$v; v=$v$v$v; for i in 1 2 3 4; do alias a$i=$v; done", "variables in total too large (limit 1 MB)")]
    [InlineData("v=$(printf '%010000d' 0); v=$v$v$v$v$v$v$v$v$v$v; v=$v$v$v; trap \"$v\" USR1 USR2 HUP INT", "variables in total too large (limit 1 MB)")]
    // A width, or a script, is counted before anything that size is made (budget-invariant holes).
    [InlineData("awk 'BEGIN { printf \"%*d\", 1e9, 1 }'", "awk: string too large (limit 1 MB)")]
    [InlineData("awk 'BEGIN { x = sprintf(\"%.1000000000f\", 1) }'", "awk: string too large (limit 1 MB)")]
    [InlineData("awk 'BEGIN { for (i = 0; i < 2100; i++) printf \":%01000d\\n\", 0 }' > s; . ./s", "script too large (limit 1 MB)")]
    [InlineData("awk 'BEGIN { for (i = 0; i < 2100; i++) printf \":%01000d\\n\", 0 }' > s; bash < s", "script too large (limit 1 MB)")]
    public async Task StringRecipesStopAtTheConfiguredLimitAsync(string cmd, string message) => await HitsStringLimitAsync(SmallStrings(), cmd, message);

    [Fact]
    public async Task HostileWidthsRangesAndNestingEndQuicklyAsync()
    {
        var sh = Quick(20);
        var (r, took) = await TestHost.Timed(() => sh.RunAsync(
            "echo abc | cut -c 1-999999999; echo 'scale=99999; sqrt(2)' | bc | wc -c; yes | head -c 20000000 > /dev/null; echo $?"));
        Assert.Equal("abc\n102942\n0\n", r.Stdout);
        Assert.True(took < TimeSpan.FromSeconds(15), $"took {took}");

        // Commands that run commands nest without a script between them: 5,000 nested timeouts overflowed the stack.
        r = await sh.RunAsync("$(printf 'timeout 9 %.0s' {1..5000}) true");
        Assert.Contains("maximum nesting level exceeded", r.Stderr);
        Assert.Equal("ok\n", (await sh.RunAsync("timeout 9 timeout 9 echo ok")).Stdout);
    }

    // A command that keeps every file it reads (sort f f f ...) used not to count them: 20 copies of an 18 MB file peaked at
    // 4.7 GB. Each file it works on is free, as one file of any size can be read; those it keeps count.
    [Theory]
    [InlineData("sort f f f f f f f f f f > /dev/null", "sort")]
    [InlineData("paste f f f f f f f f f f > /dev/null", "paste")]
    [InlineData("column f f f f f f f f f f > /dev/null", "column")]
    [InlineData("base64 f f f f f f f f f f > /dev/null", "base64")]
    [InlineData("od f f f f f f f f f f > /dev/null", "od")]
    [InlineData("tar cf /dev/null f f f f f f f f f f", "tar")]
    [InlineData("bc f f f f f f f f f f > /dev/null", "bc")]
    public async Task CommandsThatKeepTheirInputFilesCountThemAsync(string cmd, string name) =>
        await HitsStringLimitAsync(SmallStrings(), "awk 'BEGIN { for (i = 0; i < 300; i++) printf \"%01000d\\n\", 0 }' > f; " + cmd, name + ": input too large (limit 1 MB)");

    [Fact]
    public async Task CommandsDoneWithEachFileReadAnyNumberAsync()
    {
        var sh = SmallStrings();
        var r = await sh.RunAsync("awk 'BEGIN { for (i = 0; i < 3000; i++) printf \"%01000d\\n\", 0 }' > f; set -- f f f f f f f f f f; "
            + "cat \"$@\" > o; wc -l < o; wc -l \"$@\" | tail -1; grep -c . \"$@\" > o; wc -l < o; md5sum \"$@\" > o; wc -l < o; "
            + "tac \"$@\" > o; wc -l < o; cut -c1 \"$@\" > o; wc -l < o; nl \"$@\" > o; rev \"$@\" > o; strings \"$@\" > o; head -n1 \"$@\" > o; tail -n1 \"$@\" > o; sed -n 1p \"$@\" > o; sort f > o; wc -l < o");
        Assert.Equal("30000\n   30000 total\n10\n10\n30000\n30000\n3000\n", r.Stdout);
        Assert.Equal(0, r.ExitCode);
    }

    [Fact]
    public async Task HistoryKeepsTheNewestLinesWithinTheStringLimitAsync()
    {
        // Every call's line used to be kept for good, so calls of 300 KB each grew the history without bound.
        var sh = SmallStrings();
        var line = "#" + new string('x', 300_000);
        for (int i = 0; i < 10; i++)
        {
            await sh.RunAsync(line + i);
        }

        Assert.InRange(sh.History.Sum(h => (long)h.Length), 1, 1L << 20);
        Assert.Equal(line + 9, sh.History[^1]);
        Assert.Equal("ok\n", (await sh.RunAsync("echo ok")).Stdout);
    }

    [Fact]
    public async Task HugePrintfWidthIsBoundedAsync() =>
        Assert.Equal("10000\n", (await SmallStrings().RunAsync("printf '%0999999999d' 1 | wc -c")).Stdout);

    [Fact]
    public async Task RedirectsAreBoundedByTheDiskNotTheStringLimitAsync()
    {
        var sh = SmallStrings();
        var r = await sh.RunAsync("awk 'BEGIN { for (i = 0; i < 3000; i++) printf \"%01000d\\n\", 0 }' > f; cat f f > g; wc -c < g");
        Assert.Equal("6006000\n", r.Stdout);
        Assert.Equal(0, r.ExitCode);
    }

    [Fact]
    public async Task VariablesCanBeRewrittenNearTheLimitAsync()
    {
        // x is 600 KB: x=${x}y holds 1.2 MB for a moment but only 600 KB afterwards, so the limit must not count both.
        var sh = SmallStrings();
        await sh.RunAsync("kb() { awk -v n=$1 'BEGIN { for (i = 0; i < n; i++) printf \"%01000d\", 0 }'; }");
        var r = await sh.RunAsync("x=$(kb 600); for i in 1 2 3; do x=${x}y; done; echo ${#x}; unset x; y=$(kb 900); echo ${#y}");
        Assert.Equal("600003\n900000\n", r.Stdout);
    }

    [Fact]
    public async Task TrailerSurvivesTheOutputCapsAsync()
    {
        var r = await Quick().RunAsync("seq 1 20000; seq 1 3000 >&2; sleep 99");
        var text = r.ToToolOutput();
        Assert.Contains("[output truncated", text);
        Assert.EndsWith("Files and variables changed before this point are kept.]", text);
    }

    [Fact]
    public async Task JqDefRecursionIsBoundedAsync()
    {
        // A def that never stops recursing ends in an error, not a hang or a crash; 100 levels deep still works.
        var r = await new Shell().RunAsync("jq -n 'def f: f; f'; echo $?; jq -n 'def r: if . < 99 then .+1 | r else . end; 0 | r'");
        Assert.Equal("5\n99\n", r.Stdout);
        Assert.Contains("recursion too deep", r.Stderr);
    }

    // Board 041: inputs that used to run for minutes or grow without bound now stop inside a short call limit.

    [Fact]
    public async Task GitApplyHunkSearchIsLinearAsync()
    {
        var sh = Quick(2);
        sh.Fs.CreateDirectory("/tmp/w", true);
        sh.Fs.WriteAllBytes("/tmp/w/big", System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("x\n", 30000))));
        const int N = 30000;
        var patch = $"--- a/big\n+++ b/big\n@@ -1,{N + 1} +1,{N + 1} @@\n" + string.Concat(Enumerable.Repeat(" x\n", N)) + "-absent\n+y\n";
        sh.Fs.WriteAllBytes("/tmp/w/p", System.Text.Encoding.ASCII.GetBytes(patch));
        var r = await sh.RunAsync("cd /tmp/w && git apply p; echo $?");
        Assert.Equal("1\n", r.Stdout);
        Assert.Contains("patch does not apply", r.Stderr);
    }

    // The name lengths are picked so that the unbounded match takes about 10 seconds in Python. The deadline is made to pass
    // as soon as the command reads it, so the match gets the shortest timeout and the outcome does not depend on real time.
    [Theory]
    [InlineData("tar -cf t.tar --transform='s/\\(a*\\)*b/x/' $n", 26)]
    [InlineData("tar -cf t.tar --transform='s/(a|aa)+b/x/x' $n", 36)]
    [InlineData("tar -cf t.tar --exclude='*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b' $n", 32)]
    [InlineData("find . -name '*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b'", 32)]
    public async Task TarAndFindPatternsHonourTheTimeLimitAsync(string cmd, int n)
    {
        var sh = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromMinutes(10), DeadlineReadsBeforeTrip = 0 });
        var r = await TestHost.WaitAsync(sh.RunAsync($"mkdir -p /tmp/w && cd /tmp/w && n={new string('a', n)}c && echo x > $n && {cmd}"), "the call");
        Assert.Equal(124, r.ExitCode);
        Assert.Contains("time limit", r.ToToolOutput());
    }

    /// <summary>
    /// Verifies the test seam: the deadline passes after the given number of reads, whatever the real time.
    /// </summary>
    [Fact]
    public async Task TheDeadlineTripsAfterTheConfiguredNumberOfReadsAsync()
    {
        var sh = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromMinutes(10), DeadlineReadsBeforeTrip = 0 });
        // The unbounded match would take about 10 s; with the deadline already passed it gets the shortest match timeout.
        var r = await sh.RunAsync($"mkdir -p /tmp/w && cd /tmp/w && n={new string('a', 26)}c && echo x > $n && find . -name '*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b'; echo done");
        Assert.Equal(124, r.ExitCode);
        Assert.Contains("time limit", r.ToToolOutput());
        Assert.Equal("ok\n", (await sh.RunAsync("echo ok")).Stdout);
    }

    [Fact]
    public async Task JqDepthLimitIsTheSameForEveryKindOfFunctionAsync()
    {
        var sh = new Shell();
        var kinds = new Dictionary<string, string>
        {
            ["filter"] = "def f(n): if n == 0 then 0 else 1 + f(n-1) end; f(N)",
            ["value"] = "def f($n): if $n == 0 then 0 else 1 + f($n-1) end; f(N)",
            ["none"] = "def r: if . < N then .+1 | r else . end; 0 | r",
        };
        foreach (var (name, src) in kinds)
        {
            Assert.True((await sh.RunAsync($"jq -n '{src.Replace("N", "99")}'")).Stdout == "99\n", name);
            var r = await sh.RunAsync($"jq -n '{src.Replace("N", "100")}'");
            Assert.True(r.ExitCode == 5 && r.Stderr.Contains("recursion too deep"), name);
        }
    }

    [Fact]
    public async Task DirectoriesStopAtTheLongestPathLinuxAllowsAsync()
    {
        // rm -r, cp -r, Clone and the change tracker used to walk a tree by recursion, so a tree nested with mv beyond any path
        // the agent could type crashed the host with a stack overflow.
        var sh = new Shell();
        var r = await sh.RunAsync("""
            n=$(printf 'x%.0s' {1..250}); d=a; for i in {1..16}; do d=$d/$n; done
            mkdir -p $d && echo deep
            mkdir $d/$n; echo "mkdir $?"
            mkdir -p b/$n/$n; mv b $d; echo "mv $?"
            mkdir -p c/$n/$n; cp -r c $d; echo "cp $?"
            ln -s $PWD/$d l; mkdir -p l/$n/$n; echo "link $?"
            mkdir -p $d/$n/$n/$n; echo "mkdir -p $?"
            ls b c >/dev/null && echo kept
            """);
        Assert.Equal("deep\nmkdir 1\nmv 1\ncp 1\nlink 1\nmkdir -p 1\nkept\n", r.Stdout);
        Assert.Equal(5, r.Stderr.Split('\n').Count(l => l.EndsWith("File name too long")));
    }

    [Theory]
    // What the agent writes, nested deeply: each of these used to recurse once per level and crash the host with a stack overflow.
    [InlineData("( ", 50_000, "", "eval \"[[ $(cat p) a ]]\"")]
    [InlineData("( ", 50_000, "", "test $(cat p) a")]
    [InlineData("\\( ", 50_000, "", "eval find /tmp $(cat p) -true")]
    [InlineData("(", 50_000, "1", "awk \"BEGIN { print $(cat p) }\"")]
    [InlineData("1+", 50_000, "1", "awk \"BEGIN { print $(cat p) }\"")]
    [InlineData("if(1)", 50_000, "print 1", "awk \"BEGIN { $(cat p) }\"")]
    [InlineData("(", 50_000, "1", "bc < p")]
    [InlineData("1+", 50_000, "1", "bc < p")]
    [InlineData("[", 50_000, "", "jq . p")]
    [InlineData("try ", 50_000, "1", "jq -n \"$(cat p)\"")]
    [InlineData("{a:", 50_000, "1", "jq -n \"$(cat p)\"")]
    [InlineData("", 0, "", "jq -n 'reduce range(50000) as $i (null; [.]) | tojson'")]
    [InlineData("", 0, "", "jq -n 'reduce range(50000) as $i (null; [.]) | . == .'")]
    [InlineData("", 0, "", "jq -n -c 'reduce range(50000) as $i (null; [.])'")]
    public async Task DeepNestingEndsTheCallInsteadOfTheHostAsync(string token, int n, string end, string cmd)
    {
        var sh = new Shell();
        sh.Fs.WriteAllText("/home/agent/p", string.Concat(Enumerable.Repeat(token, n)) + end);
        var r = await sh.RunAsync(cmd);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("maximum nesting level exceeded", r.Stderr);
        Assert.Equal("ok\n", (await sh.RunAsync("echo ok")).Stdout);
    }

    [Theory]
    // A chain, or a run of !, is not nesting: it runs, and quickly.
    [Trait("Category", "Slow")]
    [InlineData("eval \"[[ $(printf '! %.0s' $(seq 50000)) a ]]\"; echo $?", "0\n")]
    [InlineData("find /tmp $(printf -- '-false -o %.0s' $(seq 50000)) -true -prune", "/tmp\n")]
    [InlineData("find /tmp -maxdepth 0 $(printf -- '! %.0s' $(seq 50001)) -false", "/tmp\n")]
    public async Task LongChainsAreNotNestingAsync(string cmd, string expected)
    {
        var (r, took) = await TestHost.Timed(() => new Shell().RunAsync(cmd));
        Assert.Equal(expected, r.Stdout);
        Assert.True(took < TimeSpan.FromSeconds(30), $"took {took}");
    }

    [Theory]
    // jq helpers on a deep value, run from a host thread with a small stack.
    [InlineData("[$v, $v] | unique | length")]
    [InlineData("[$v, $v] | sort | length")]
    [InlineData("[$v, $v] | group_by(.) | length")]
    [InlineData("[$v, $v] | unique_by(.) | length")]
    [InlineData("[$v, [$v]] | min | length")]
    [InlineData("{a: $v, b: $v} | to_entries | sort_by(.value) | length")]
    [InlineData("$v | getpath([range(30000) | 0]) | length")]
    [InlineData("[$v | tostream] | length")]
    [InlineData("$v | [paths] | length")]
    [InlineData("$v | [leaf_paths] | length")]
    [InlineData("$v | [..] | length")]
    [InlineData("$v | flatten | length")]
    [InlineData("$v | walk(.) | length")]
    [InlineData("$v | tojson | length")]
    [InlineData("$v | tostring | length")]
    [InlineData("$v | @json | length")]
    [InlineData("$v | @text | length")]
    [InlineData("$v | @base64 | length")]
    [InlineData("$v | contains($v)")]
    [InlineData("$v | inside($v)")]
    [InlineData("$v | index([$v])")]
    [InlineData("[$v] - [$v] | length")]
    [InlineData("[$v] | indices([$v])")]
    [InlineData("$v | . < $v")]
    [InlineData("$v | . == $v")]
    [InlineData("$v | del(.[0][0]) | length")]
    [InlineData("$v | delpaths([[range(30000) | 0]]) | length")]
    [InlineData("$v | to_entries | length")]
    [InlineData("[$v] | add | length")]
    [InlineData("$v + $v | length")]
    [InlineData("{a: $v} * {a: $v} | length")]
    [InlineData("{a: (reduce range(30000) as $i (null; {a: .}))} * {a: (reduce range(30000) as $i (null; {a: .}))} | length")]
    [InlineData("$v | any")]
    [InlineData("[$v] | in([$v])? // 1")]
    [InlineData("$v | [path(..)] | length")]
    [InlineData("$v | [recurse(.[]?)] | length")]
    [InlineData("$v | tojson | fromjson | length")]
    [InlineData("$v | ltrimstr($v)? | length")]
    public void JqHelpersOnDeepValuesEndTheCallOnASmallStack(string filter)
    {
        var sh = new Shell();
        var cmd = $"jq -n 'reduce range(30000) as $i (null; [.]) as $v | {filter}'";
        ShellResult? r = null, after = null;
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try { r = sh.RunAsync(cmd).GetAwaiter().GetResult(); after = sh.RunAsync("echo ok").GetAwaiter().GetResult(); }
            catch (Exception e) { failed = e; }
        }, maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();
        Assert.Null(failed);
        if (r!.ExitCode != 0)
        {
            Assert.Matches("maximum nesting level exceeded|recursion too deep|not supported|too many steps", r.Stderr);
        }

        Assert.Equal("ok\n", after!.Stdout);
    }

    // A unary operator nests through one parser function calling itself, which only the stack check bounds (mutation
    // testing found these checks had no test that needed them).
    [Theory]
    [InlineData("echo $(( $(printf -- '- %.0s' {1..5000})1 ))")]
    [InlineData("echo \"$(printf -- '- %.0s' {1..5000})1\" | bc")]
    [InlineData("jq -n \"0 + $(printf -- '- %.0s' {1..5000})1\"")]
    [InlineData("awk \"BEGIN { print $(printf -- '- %.0s' {1..5000})1 }\"")]
    public void DeepUnaryOperatorsEndTheCallOnASmallStack(string cmd)
    {
        var sh = new Shell();
        ShellResult? r = null, after = null;
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try { r = sh.RunAsync(cmd).GetAwaiter().GetResult(); after = sh.RunAsync("echo ok").GetAwaiter().GetResult(); }
            catch (Exception e) { failed = e; }
        }, maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();
        Assert.Null(failed);
        if (r!.ExitCode != 0)
        {
            Assert.Matches("nest|too deep", r.Stderr);
        }

        Assert.Equal("ok\n", after!.Stdout);
    }

    [Fact]
    public async Task FileOfManyFilesStopsAtTheCallLimitAsync()
    {
        // Each file is read whole; 2,000 of 1 MB take about half a minute without a check between them.
        var sh = Quick();
        sh.Fs.WriteAllBytes("/tmp/f", System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(new string('a', 25) + "\n", 40_000))));
        await HitsTimeLimitAsync(sh, "file $(printf '/tmp/f %.0s' {1..2000}) > /dev/null");
    }

    [Theory]
    // Each of these used to copy the rest of the path, or every path's prefix, per level: 26 GB for setpath with a path of 100,000 steps.
    [Trait("Category", "Slow")]
    [InlineData("jq -n 'null | setpath([range(30000) | 0]; 1) | length'")]
    [InlineData("jq -n 'reduce range(10000) as $i (null; [.]) | [paths] | length'")]
    [InlineData("jq -n 'reduce range(10000) as $i (null; [.]) | [..] | length'")]
    public async Task JqHelpersOnLongPathsStayBoundedAsync(string cmd)
    {
        var (r, took) = await TestHost.Timed(() => new Shell().RunAsync(cmd));
        Assert.True(took < TimeSpan.FromSeconds(60), $"took {took}");
        Assert.NotEqual(0, r.ExitCode);
        Assert.Matches("too many steps|maximum nesting level exceeded", r.Stderr);
    }

    [Fact]
    public async Task EmptyFilesAndDirectoriesCountAgainstTheDiskAsync()
    {
        // Empty files hold no bytes, but each costs the host memory: 600,000 took 350 MB in one call, and calls add up.
        var sh = new Shell(new ShellOptions { MaxFileSystemBytes = 16L << 20 }); // That allows 16,384 names.
        var r = await sh.RunAsync("mkdir d && cd d && seq 20000 | xargs touch; echo $?; ls | wc -l; df / | tail -1 | awk '{print $3}'");
        var lines = r.Stdout.Split('\n');
        Assert.Equal("123", lines[0]); // xargs reports that a run of touch failed.
        Assert.InRange(int.Parse(lines[1]), 15_000, 16_384);
        Assert.Contains("No space left on device", r.Stderr);
        r = await sh.RunAsync("mkdir x; ln -s a y; cp -r /home/agent/d /tmp/e; echo $?; cd; rm -rf d; mkdir z && echo made");
        Assert.Contains("1\nmade\n", r.Stdout);
    }
}

[Collection(AloneCollection.Name)]
public class HeapTests
{
    /// <summary>
    /// Verifies that the nesting limit, hit a few thousand compound commands deep, ends the call quickly.
    /// </summary>
    /// <remarks>
    /// With <c>ConfigureAwait(false)</c> on the interpreter's awaits, unwinding from this depth took about 20 seconds.
    /// </remarks>
    [Trait("Category", "Slow")]
    [Theory]
    [InlineData("{ ", "; }", 3000)]
    [InlineData("if true; then ", "; fi", 3000)]
    [InlineData("{ ", "; }", 999)]
    [InlineData("( ", " )", 999)]
    public async Task TheNestingLimitUnwindsQuicklyAsync(string open, string close, int depth)
    {
        var sh = new Shell();
        string command = string.Concat(Enumerable.Repeat(open, depth)) + "echo hi" + string.Concat(Enumerable.Repeat(close, depth));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await sh.RunAsync(command);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
        Assert.True(r.Stdout == "hi\n" || r.Stderr.Contains("nested too deeply") || r.Stderr.Contains("nesting level exceeded"), r.Stderr);
    }

    /// <summary>
    /// Verifies that braces and parameter words nested as deep as a 1 MB command allows end quickly at a limit.
    /// </summary>
    /// <remarks>
    /// Each level copied or relexed the whole word: 60,000 levels of <c>${x:-</c> ran for over three minutes past
    /// MaxCallDuration, and 60,000 of <c>{a,</c> ran out of memory (an MCP server without a heap limit grew to 26 GB).
    /// </remarks>
    [Trait("Category", "Slow")]
    [Theory]
    [InlineData("${x:-", "}", "")]
    [InlineData("${x:-", "}", "\"")]
    [InlineData("${x#", "}", "\"")]
    [InlineData("${x/a/", "}", "")]
    [InlineData("{a,", "b}", "")]
    [InlineData("@(a|", "b)", "")]   // overflowed the stack, which no catch survives
    public async Task DeepBracesAndParameterWordsStopQuicklyAsync(string open, string close, string quote)
    {
        var sh = new Shell(new ShellOptions { MaxStringBytes = 8L << 20, MaxCallDuration = TimeSpan.FromSeconds(60) });
        string word = string.Concat(Enumerable.Repeat(open, 60_000)) + string.Concat(Enumerable.Repeat(close, 60_000));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await sh.RunAsync($"echo {quote}{word}{quote} | wc -c");

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
        Assert.Matches("nested too deeply|too many items", r.Stderr);
        if (open[0] == '@')
        {
            Assert.Contains("nested too deeply", (await sh.RunAsync($"[[ a == {word} ]]")).Stderr);
            Assert.Contains("nested too deeply", (await sh.RunAsync($"case a in {word}) ;; esac")).Stderr);
        }

        Assert.Equal("hi\n", (await sh.RunAsync("echo hi")).Stdout);
    }

    /// <summary>
    /// Verifies that a function that calls itself without end stops quickly at the nesting limit.
    /// </summary>
    [Trait("Category", "Slow")]
    [Fact]
    public async Task EndlessRecursionUnwindsQuicklyAsync()
    {
        var sh = new Shell();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await sh.RunAsync("f() { f; }; f");

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
        Assert.Contains("nesting level exceeded", r.Stderr);
    }

    [Fact]
    public async Task JoinOnOneRepeatedKeyStreamsItsOutputAsync()
    {
        var sh = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(1) });
        sh.Fs.CreateDirectory("/tmp/w", true);
        sh.Fs.WriteAllBytes("/tmp/w/a", System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("k v\n", 10000))));
        // The managed heap is sampled while join runs (alone, because the heap is the whole process's). Holding the product
        // used to grow it by gigabytes.
        long peak = 0;
        using var done = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                peak = Math.Max(peak, GC.GetTotalMemory(true)); // Measure what is held, not garbage a server GC hasn't collected yet.
                await Task.Delay(50);
            }
        });
        var r = await sh.RunAsync("cd /tmp/w && join a a > /dev/null");
        done.Cancel();
        await sampler;
        Assert.NotEqual(0, r.ExitCode);  // The time limit ends 100 million rows.
        Assert.True(peak < 1L << 30, $"peak heap {peak >> 20} MB");
    }

    [Trait("Category", "Slow")]
    [Fact]
    public async Task LongRunsOfQuantifiersStayFastAsync()
    {
        var sh = new Shell();
        // A 1 MB run of * on one atom (run alone, because it allocates a lot and a busy heap made it 20 times slower) is one quantifier, built in one pass.
        var (r, took) = await TestHost.Timed(() => sh.RunAsync("p='*'; for i in {1..20}; do p=$p$p; done; echo aaa | grep -cE \"a$p\"; [[ aaa =~ a$p ]]; echo $?; echo aaa | sed -E \"s/a$p/X/\""));
        Assert.Equal("1\n0\nX\n", r.Stdout);
        Assert.True(took < TimeSpan.FromSeconds(30), $"took {took}");
        r = await sh.RunAsync("p=$(printf '\\{1\\}%.0s' {1..40}); echo aaa | grep -c \"a$p\"");
        Assert.Equal("grep: Regular expression too big\n", r.Stderr);
    }

    [Fact]
    public async Task LargePatternsAreNotKeptAfterTheCallAsync()
    {
        // The compiled-pattern cache is shared by every shell in the process and outlives the call: a large pattern is
        // built each time instead of kept, and still matches.
        string big = "^" + new string('x', Glob.MaxCachedPattern) + "$";
        Assert.NotSame(Glob.Cached(big, System.Text.RegularExpressions.RegexOptions.None), Glob.Cached(big, System.Text.RegularExpressions.RegexOptions.None));

        var sh = new Shell();
        var r = await sh.RunAsync("p=$(printf 'x%.0s' $(seq 5000)); s=$p; [[ $s =~ ^$p$ ]] && echo regex; case $s in $p) echo case;; esac; echo \"${s#$p}end\"");
        Assert.Equal("regex\ncase\nend\n", r.Stdout);
    }
}
