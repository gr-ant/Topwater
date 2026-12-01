// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// Hostile scripts found in review. Each test fails (or, where marked, crashes the test host) on the branch as reviewed.
/// </summary>
[Collection(AloneCollection.Name)]
public sealed class PowerShellReviewTests : IDisposable
{
    private readonly string _dir;

    public PowerShellReviewTests()
    {
        this._dir = Path.Combine(Path.GetTempPath(), "tw-pwsh-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._dir);
        File.WriteAllText(Path.Combine(this._dir, "host.psm1"), "class HostSecretAbc { }\n");
    }

    public void Dispose() => Directory.Delete(this._dir, recursive: true);

    private static async Task<(ShellResult Result, TimeSpan Took)> RunAsync(string script, ShellOptions? options = null, int giveUpSeconds = 30)
    {
        var sh = await PowerShellTests.MakeAsync(options);
        var watch = Stopwatch.StartNew();
        var run = PowerShellTests.PwshAsync(sh, script);
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(giveUpSeconds)));
        Assert.True(done == run, $"still running after {giveUpSeconds}s; the call's time limit did not stop it");
        return (await run, watch.Elapsed);
    }

    // ---- host escape: PowerShell's parser resolves 'using module' against the host at parse time ----

    [Fact]
    public async Task UsingModuleDoesNotReadHostFilesAtParseTimeAsync()
    {
        // The parser opens the host .psm1 and learns its classes before Check() refuses 'using': whether a class name
        // exists in a host file shows in the error. It also sets the host process's PSModulePath and lists its folders.
        string module = Path.Combine(this._dir, "host.psm1");
        var known = await RunAsync($"using module {module}\nclass C {{ [HostSecretAbc]$x }}");
        var unknown = await RunAsync($"using module {module}\nclass C {{ [HostSecretXyz]$x }}");
        Assert.Equal(known.Result.Stderr, unknown.Result.Stderr.Replace("HostSecretXyz", "HostSecretAbc", StringComparison.Ordinal));
        Assert.DoesNotContain("Could not find the module", (await RunAsync("using module NoSuchModule123")).Result.Stderr, StringComparison.Ordinal);
    }

    // ---- resource bounds ----

    [Fact]
    public async Task ASelfReferencingArrayDoesNotCrashTheHostAsync()
    {
        foreach (var script in new[]
        {
            "$a = @(1,2); $a[0] = $a; \"$a\"",
            "$a = @(1); $a[0] = $a; if ($a) { 'x' }",
            "$a = @(1,2); $a[0] = $a; $a.foo",
            "$o = [pscustomobject]@{a=1}; $o.a = $o; \"$o\"",
            "$a = @(1,2); $a[1] = $a; ConvertTo-Json -InputObject $a",
            "$i = @(0); $i[0] = $i; (1,2)[$i]",
        })
        {
            var (r, _) = await RunAsync(script);
            Assert.NotEqual(0, r.ExitCode);
        }
    }

    [Trait("Category", "Slow")]
    [Fact]
    public async Task MultiplyingAnEmptyArrayByAHugeCountStopsAsync()
    {
        // Charge(8 * 0 * n) passes and the copy loop runs n times without checking the time limit.
        var (r, took) = await RunAsync("$x = @() * [long]::MaxValue", new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(2) }, giveUpSeconds: 20);
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(took < TimeSpan.FromSeconds(30), $"took {took}");
    }

    [Fact]
    public async Task AnOverflowingRepeatCountIsRefusedAsync()
    {
        // 2 * n and 4 * n wrap negative, so CheckLength and Charge pass, the budget drops by about 2^63, and (int)n is 5M:
        // a 10M-character string under a 4 MB limit, and no budget left for the rest of the call.
        var (r, _) = await RunAsync("$s = 'ab' * 6917529027646081856; \"len: $($s.Length)\"", new ShellOptions { MaxStringBytes = 4 << 20 });
        Assert.DoesNotContain("len: 10000000", r.Stdout, StringComparison.Ordinal);
        Assert.NotEqual(0, r.ExitCode);
    }

    [Trait("Category", "Slow")]
    [Fact]
    public async Task TextOfANestedArrayIsBoundedAsync()
    {
        // 2^n elements share one array; ToStr expands them all before any length check, past the call's time limit.
        var (r, took) = await RunAsync("$a = ,1; foreach ($i in 1..24) { $a = @($a, $a) }; $s = \"$a\"; 'done'", new ShellOptions { MaxStringBytes = 4 << 20, MaxCallDuration = TimeSpan.FromSeconds(2) });
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(took < TimeSpan.FromSeconds(30), $"took {took}");
    }

    [Fact]
    public async Task ManyWideFormatItemsAreRefusedBeforeTheyAllocateAsync()
    {
        // Each {0,99999} passes the six-digit check; 3000 of them make 300M characters inside string.Format before Str sees it.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var (r, _) = await RunAsync("$f = '{0,99999}' * 3000; $s = $f -f 1", new ShellOptions { MaxStringBytes = 4 << 20 });
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(allocated < 200L << 20, $"allocated {allocated >> 20} MB");
    }
}
