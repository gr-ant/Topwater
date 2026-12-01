// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Linq;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Pipelines stream: the stages run concurrently over bounded pipes, a reader that stops early ends its writer with a broken
/// pipe (141, as SIGPIPE), and a stage stays a subshell. Expected values are what bash 5.2 prints, except where lastpipe differs.
/// </summary>
public class PipelineTests
{
    [Theory]
    [InlineData("while :; do echo y; done | head -3; echo ${PIPESTATUS[*]}", "y\ny\ny\n141 0\n")]
    [InlineData("seq 1 1e12 | head -1; echo ${PIPESTATUS[*]}", "1\n141 0\n")]
    [InlineData("seq 100000 | head -1 | cat; echo ${PIPESTATUS[*]}", "1\n141 0 0\n")]
    [InlineData("seq 10 | head -1; echo ${PIPESTATUS[*]}", "1\n0 0\n")]
    [InlineData("set -o pipefail; while :; do echo y; done | head -1; echo $?", "y\n141\n")]
    [InlineData("seq 100000 | head -c 6; echo", "1\n2\n3\n\n")]
    [InlineData("seq 70000 | (read a; read b; echo $a $b)", "1 2\n")]
    // A program killed by SIGPIPE ends alone; a builtin's write ends its whole stage.
    [InlineData("{ seq 100000; echo after $? >/dev/null; } | head -1; echo ${PIPESTATUS[*]}", "1\n0 0\n")]
    [InlineData("{ seq 100000; echo after; } | head -1; echo ${PIPESTATUS[*]}", "1\n141 0\n")]
    [InlineData("{ for i in $(seq 30000); do echo $i; done; echo after; } | head -1; echo ${PIPESTATUS[*]}", "1\n141 0\n")]
    public async Task AReaderThatStopsEndsItsWriterAsync(string cmd, string expected)
    {
        var r = await new Shell().RunAsync(cmd);
        Assert.Equal(expected, r.Stdout);
        Assert.Equal("", r.Stderr);
    }

    [Fact]
    public async Task TheLastStageKeepsItsVariablesAndEarlierStagesAreSubshellsAsync()
    {
        var sh = new Shell();
        // Each writer fills the pipe many times over, so the stages take turns all along.
        Assert.Equal("100000\n", (await sh.RunAsync("seq 100000 | while read x; do n=$((n+1)); done; echo $n")).Stdout);
        Assert.Equal("1 1\n", (await sh.RunAsync("x=1; { x=2; seq 100000; x=3; } | { read a; echo $a $x; }")).Stdout);
        Assert.Equal("70000 /\n", (await sh.RunAsync("cd /; seq 70000 | { cd /tmp; cat; } | tail -1 | { read l; echo $l $PWD; }")).Stdout);
        Assert.Equal("a=100000\n", (await sh.RunAsync("f() { local a=1; seq 100000 | while read l; do a=$l; done; echo a=$a; }; f")).Stdout);
        Assert.Equal("1\n", (await sh.RunAsync("echo $x")).Stdout);
    }

    [Fact]
    public async Task APipeHoldsOnlyAFewPiecesAtATimeAsync()
    {
        // The writer prints far more than the string limit allows any one buffer to hold.
        var sh = new Shell(new ShellOptions { MaxStringBytes = 1L << 20 });
        Assert.Equal("1\n2\n", (await sh.RunAsync("seq 3000000 | head -2")).Stdout);
        // A command that reads all of its input still holds all of it.
        Assert.Contains("output too large (limit 1 MB)", (await sh.RunAsync("seq 3000000 | wc -l")).Stderr);
    }

    [Fact]
    public async Task AStageThatKeepsReplacingItsOwnVariablesStaysWithinTheLimitAsync()
    {
        // A stage counts what it writes; replacing what it wrote itself frees that again.
        var sh = new Shell(new ShellOptions { MaxStringBytes = 1L << 20 });
        var r = await sh.RunAsync("seq 90000 | while read l; do x=$l$l$l$l$l$l$l$l; a+=(x); done | cat; echo ok");
        Assert.Equal("ok\n", r.Stdout);
        Assert.Equal("", r.Stderr);
    }

    [Fact]
    public async Task APipelineStillEndsAtTheCallsTimeLimitAsync()
    {
        var sh = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(1) });
        var (r, took) = await TestHost.Timed(() => sh.RunAsync("x=kept; seq 1 1e12 | sleep 99999 | cat"));
        Assert.Equal(124, r.ExitCode);
        Assert.True(took < TimeSpan.FromSeconds(9), $"took {took}");
        Assert.Equal("kept\n", (await sh.RunAsync("echo $x")).Stdout);
        Assert.Equal("ok\n", (await sh.RunAsync("echo ok | cat")).Stdout);
    }

    [Fact]
    public async Task YesEndsAtThePipeTheTimeLimitOrTheOutputLimitAsync()
    {
        var sh = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(1), MaxStringBytes = 1L << 20 });
        Assert.Equal("ok\nok\n141 0\n", (await sh.RunAsync("yes ok | head -2; echo ${PIPESTATUS[*]}")).Stdout);
        Assert.Equal(124, (await sh.RunAsync("yes > /dev/null")).ExitCode);
        var r = await sh.RunAsync("yes");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("output too large (limit 1 MB)", r.Trailer);
    }

    [Fact]
    public async Task StagesTakeTurnsTheSameWayEveryTimeAsync()
    {
        // 64-character lines, so the 4,000 of them fill the pipe four times over.
        const string Cmd = "{ for i in $(seq 4000); do printf '%063d\\n' $i; [ $((i % 1000)) = 0 ] && echo w$i >&2; done; } | while read l; do [ $((10#$l % 1500)) = 0 ] && echo r$((10#$l)) >&2; done";
        var first = await new Shell().RunAsync(Cmd);
        Assert.Equal(["r1500", "r3000", "w1000", "w2000", "w3000", "w4000"], first.Stderr.TrimEnd().Split('\n').Order(StringComparer.Ordinal));
        var lines = first.Stderr.Split('\n');
        Assert.True(Array.IndexOf(lines, "r1500") < Array.IndexOf(lines, "w4000"), first.Stderr); // The reader ran before the writer ended.
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(first.Stderr, (await new Shell().RunAsync(Cmd)).Stderr);
        }
    }
}
