// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// Hostile scripts from the third review round (after commit 3312380).
/// </summary>
[Collection(AloneCollection.Name)]
public sealed class PowerShellFinalReviewTests
{
    private static async Task<(ShellResult Result, TimeSpan Took)> RunAsync(string script, ShellOptions? options = null, int giveUpSeconds = 30)
    {
        var sh = await PowerShellTests.MakeAsync(options);
        var watch = Stopwatch.StartNew();
        var run = PowerShellTests.PwshAsync(sh, script);
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(giveUpSeconds)));
        Assert.True(done == run, $"still running after {giveUpSeconds}s; the call's time limit did not stop it");
        return (await run, watch.Elapsed);
    }

    [Trait("Category", "Slow")]
    [Fact]
    public async Task AComparisonOverAnArrayStopsAtTheTimeLimitAsync()
    {
        // 200,000 references to one array holding a 4M-character string: -match filters the array, turning each element to
        // text (a new 4M-character string each time) with no step count or cancellation check between elements.
        var (r, took) = await RunAsync(
            "$s = 'x' * 4000000; $e = ,$s; $a = @(,$e) * 200000; $null = $a -match 'y'",
            new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(2) },
            giveUpSeconds: 20);
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(took < TimeSpan.FromSeconds(30), $"took {took}");
    }

    [Fact]
    public async Task SplittingAnArrayIsChargedForItsPiecesAsync()
    {
        // 300 references to one array holding a 1M-character string: -split keeps 300 distinct 1M-character copies
        // (600 MB) and charges 8 bytes each, past the 256 MB budget for the call.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var (r, _) = await RunAsync("$s = 'x' * 1000000; $e = ,$s; $a = @(,$e) * 300; $r = $a -split 'q'; \"split $($r.Count)\"");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.DoesNotContain("split 300", r.Stdout, StringComparison.Ordinal);
        Assert.True(allocated < 512L << 20, $"allocated {allocated >> 20} MB");
    }

    [Trait("Category", "Slow")]
    [Fact]
    public async Task TheWordScanIsLinearAsync()
    {
        // A comment holding 'using' and then 4 MB of words near the refused ones: the scan is one pass.
        string script = "<# using " + string.Concat(Enumerate("usingx modulex using  configurationx ", 1 << 16)) + "#>\n'ok'";
        var (r, took) = await RunAsync(script, new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(30) });
        Assert.Equal("ok\n", r.Stdout);
        Assert.True(took < TimeSpan.FromSeconds(30), $"took {took}");
    }

    private static System.Collections.Generic.IEnumerable<string> Enumerate(string s, int n) => Enumerable.Repeat(s, n);
}
