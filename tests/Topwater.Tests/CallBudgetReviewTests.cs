// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Review of the per-call budget and input-file counting. Each test fails on the branch as reviewed.
/// </summary>
public class CallBudgetReviewTests
{
    private static Shell SmallStrings() => new(new ShellOptions { MaxStringBytes = 1L << 20 });

    private const string ThreeHundredK = "awk 'BEGIN { for (i = 0; i < 300; i++) printf \"%01000d\\n\", 0 }' > f; ";

    // sed's 10 million steps now count every step the call takes while sed runs, so an upstream awk's steps use up sed's
    // allowance: sed alone takes about 1.5M steps here, and main runs it.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnUpstreamStageDoesNotSpendSedsStepsAsync()
    {
        // Some 20 s alone; a loaded machine running the whole suite took past the default 120 s call limit.
        var r = await new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromMinutes(15) }).RunAsync("seq 1 1500000 | awk '{ for (j = 0; j < 5; j++); print }' | sed -n '$p'");
        Assert.Equal("", r.Stderr);
        Assert.Equal("1500000\n", r.Stdout);
    }

    // head and tail are done with each file before the next, as in GNU, but read them all into a list first and are now
    // counted: `head -n1 *.log` fails once the files but the last add up to MaxStringBytes.
    [Theory]
    [InlineData("head -n1 f f f f f f f f f f | grep -c 0")]
    [InlineData("tail -n1 f f f f f f f f f f | grep -c 0")]
    public async Task HeadAndTailOfSeveralFilesStreamAsync(string cmd)
    {
        var r = await SmallStrings().RunAsync(ThreeHundredK + cmd);
        Assert.Equal("", r.Stderr);
        Assert.Equal("10\n", r.Stdout);
    }

    // tar builds the whole archive in memory from every file it is given, uncounted: 30 copies of a 21 MB file peak at
    // 2.8 GB with the default options, and the count of operands, not the disk, bounds it.
    [Fact]
    public async Task TarCountsTheFilesItKeepsAsync()
    {
        var r = await SmallStrings().RunAsync(ThreeHundredK + "tar cf /dev/null f f f f f f f f f f");
        Assert.Contains("too large (limit 1 MB)", r.Stderr);
    }

    // jq leaves the call's budget in a [ThreadStatic], which holds the whole shell (and its file system) alive on a pool
    // thread after the session is gone.
    [Fact]
    public void JqDoesNotKeepAShellAlive()
    {
        var weak = RunJqOnThread();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weak.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunJqOnThread()
    {
        WeakReference? weak = null;
        var t = new System.Threading.Thread(() =>
        {
            weak = RunJq();
            // The thread lives on, as a pool thread would.
            s_park.Wait();
        });
        t.IsBackground = true;
        t.Start();
        while (weak is null)
        {
            System.Threading.Thread.Sleep(10);
        }

        return weak;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunJq()
    {
        var sh = new Shell();
        Assert.Equal("1\n", sh.RunAsync("jq -n 1").GetAwaiter().GetResult().Stdout);
        return new WeakReference(sh);
    }

    private static readonly System.Threading.ManualResetEventSlim s_park = new(false);
}
