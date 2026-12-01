// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// Hostile scripts from the second review round (after commit 29da0dd). Each fails on that commit.
/// </summary>
[Collection(AloneCollection.Name)]
public sealed class PowerShellReReviewTests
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

    [Theory]
    [InlineData("configuration x # a line comment between the name and the brace\n{ }")]
    [InlineData("configuration x\n# a comment line\n{ }")]
    public async Task ConfigurationIsRefusedWhateverIsBetweenItsPartsAsync(string script)
    {
        // The text check allows only spaces, backticks and block comments between the name and '{'; a line comment gets
        // past it, and the parser then runs DSC's class cache: it reads /etc/passwd and PowerShell's telemetry id on the
        // host, looks for /etc/opt/omi/conf/dsc, and puts a host .NET stack trace in the parse error.
        var (r, _) = await RunAsync(script);
        Assert.DoesNotContain("DscClassCache", r.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("/etc/opt/omi", r.Stderr, StringComparison.Ordinal);
        Assert.Contains("not supported", r.Stderr, StringComparison.Ordinal);
    }

    [Trait("Category", "Slow")]
    [Theory]
    [InlineData("$x = $a.foo")]
    [InlineData("$a")]
    [InlineData("$a | Where-Object foo | Out-Null")]
    public async Task ASharedNestedArrayUnderTheDepthLimitStopsAtTheTimeLimitAsync(string use)
    {
        // 60 levels (under the 100 cap), two children each sharing one array: 2^60 visits. GetMember and FormatText walk
        // it without counting steps or checking the call's cancellation, and nothing they append grows.
        var (r, took) = await RunAsync("$a = @(); foreach ($i in 1..60) { $a = @($a, $a) }; " + use, new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(2) }, giveUpSeconds: 20);
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(took < TimeSpan.FromSeconds(30), $"took {took}");
    }

    [Fact]
    public async Task TheBudgetIsNotCarriedFromOneCallToTheNextAsync()
    {
        // Each call makes 160 MB of strings and frees them, under the 256 MB budget for one call.
        var sh = await PowerShellTests.MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(60) });
        string script = "$a = 'x' * 20000000; $b = 'x' * 20000000; $c = 'x' * 20000000; $d = 'x' * 20000000; 'ok'";
        for (int i = 0; i < 3; i++)
        {
            var r = await PowerShellTests.PwshAsync(sh, script);
            Assert.True(r.ExitCode == 0, $"call {i}: {r.Stderr}{r.Trailer}");
        }
    }

    [Fact]
    public async Task SeparatePwshRunsInOneCallEachHaveTheirBudgetAsync()
    {
        // Not nested: one pwsh ends before the next starts, so its memory is gone; a loop of pwsh runs should not add up.
        var sh = await PowerShellTests.MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(60) });
        string one = PowerShellTests.Quote("$a = 'x' * 20000000; $b = 'x' * 20000000; $c = 'x' * 20000000; $d = 'x' * 20000000; 'ok'");
        var r = await sh.RunAsync($"pwsh -c {one}; pwsh -c {one}; pwsh -c {one}");
        Assert.Equal("ok\nok\nok\n", r.Stdout);
    }

    [Fact]
    public async Task NumberFormatsAreEstimatedBeforeTheyAllocateAsync()
    {
        // {0:N} of 1e308 is about 410 characters, estimated at 64: 400,000 items pass the estimate under 32 MB and make
        // about 164M characters inside string.Format before Str refuses them.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var (r, _) = await RunAsync("$f = '{0:N}' * 400000; $s = $f -f 1e308");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(allocated < 200L << 20, $"allocated {allocated >> 20} MB");
    }
}
