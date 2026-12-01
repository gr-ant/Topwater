// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Threading.Tasks;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// Hostile scripts from the review of the sweep (after commit f6e91f0): new strings the evaluator keeps without charging
/// them, so a loop holds far more than the 256 MB budget for one call. Each keeps 300 copies of a 1M-character string
/// (about 600 MB).
/// </summary>
[Collection(AloneCollection.Name)]
public sealed class PowerShellSweepReviewTests
{
    [Theory]
    [InlineData("$s = ' ' + ('x' * 1000000); $r = @(); foreach ($i in 1..300) { $r += $s.Trim() }; \"kept $($r.Count)\"")]
    [InlineData("$s = 'y' + ('x' * 1000000); $r = @(); foreach ($i in 1..300) { $r += $s.Substring(1) }; \"kept $($r.Count)\"")]
    [InlineData("$s = 'x' * 1000000; $e = @($s, 'y'); $r = @(); foreach ($i in 1..300) { $r += [string]$e }; \"kept $($r.Count)\"")]
    [InlineData("$s = 'x' * 1000000; $e = @($s, 'y'); $r = @(); foreach ($i in 1..300) { $r += $e -as [string] }; \"kept $($r.Count)\"")]
    [InlineData("$s = 'x' * 1000000; $e = @($s, 'y'); $a = @(,$e) * 300; $r = @($a | ForEach-Object { [string]$_ }); \"kept $($r.Count)\"")]
    [InlineData("$s = 'x' * 1000000; $h = @{}; foreach ($i in 1..300) { $h[@($s, $i)] = 1 }; \"kept $($h.Count)\"")]
    public async Task StringsTheScriptKeepsAreChargedAsync(string script)
    {
        var sh = await PowerShellTests.MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(60) });
        var r = await PowerShellTests.PwshAsync(sh, script);
        Assert.DoesNotContain("kept 300", r.Stdout, StringComparison.Ordinal);
        Assert.Contains("256 MB", r.Stderr + r.Trailer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProgramsArgumentsAreChargedAsync()
    {
        // The argument list holds 300 separate texts of one two-element array at once before the program starts.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var sh = await PowerShellTests.MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(60) });
        var r = await PowerShellTests.PwshAsync(sh, "$s = 'x' * 1000000; $e = @($s, 'y'); $a = @(,$e) * 300; true $a; 'ran'");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.DoesNotContain("ran", r.Stdout, StringComparison.Ordinal);
        Assert.True(allocated < 512L << 20, $"allocated {allocated >> 20} MB");
    }
}
