// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// The fixes for the review's findings that its own tests (PowerShellReviewTests) don't cover.
/// </summary>
public sealed class PowerShellReviewFixTests : IDisposable
{
    private const string Secret = "TOPWATER-MODULE-CANARY-41d";
    private readonly string _dir;

    public PowerShellReviewFixTests()
    {
        this._dir = Path.Combine(Path.GetTempPath(), "tw-pwsh-fix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._dir);
        File.WriteAllText(Path.Combine(this._dir, "m.psm1"), $"class {Secret} {{ }}\n");
    }

    public void Dispose() => Directory.Delete(this._dir, recursive: true);

    private static async Task<ShellResult> RunAsync(string script, ShellOptions? options = null) =>
        await PowerShellTests.PwshAsync(await PowerShellTests.MakeAsync(options), script);

    [Theory]
    [InlineData("using module PATH")]
    [InlineData("USING   MODULE PATH")]
    [InlineData("using `\nmodule PATH")]
    [InlineData("using <# comment #> module PATH")]
    [InlineData("'x'\nusing module PATH")]
    [InlineData("using assembly PATH")]
    [InlineData("using namespace System.IO")]
    [InlineData("configuration C { }")]
    [InlineData("Configuration <# c #> C\n{\n}")]
    public async Task ParseTimeHostAccessIsRefusedBeforeParsingAsync(string script)
    {
        string? before = Environment.GetEnvironmentVariable("PSModulePath");
        var r = await RunAsync(script.Replace("PATH", Path.Combine(this._dir, "m.psm1"), StringComparison.Ordinal) + $"\nclass K {{ [{Secret}]$x }}");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("PowerShell's parser resolves", r.Stderr, StringComparison.Ordinal);
        Assert.Equal(before, Environment.GetEnvironmentVariable("PSModulePath"));
    }

    [Theory]
    [InlineData("$using = 1; $configuration = 2; $using + $configuration", "3\n")]
    [InlineData("'not using anything'", "not using anything\n")]
    public async Task OrdinaryWordsAreNotRefusedAsync(string script, string expected)
    {
        Assert.Equal(expected, (await RunAsync(script)).Stdout);
    }

    [Trait("Category", "Slow")]
    [Fact]
    public async Task TheRefusalCheckIsOneLinearPassAsync()
    {
        // The regex this replaced backtracked on block comments for seconds, then refused a harmless script.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await RunAsync("'using " + string.Concat(System.Linq.Enumerable.Repeat("<#a#>", 40)) + " x'");
        Assert.Equal(0, r.ExitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task AReplacementThatRepeatsAGroupIsBoundedBeforeItExpandsAsync()
    {
        // '$1' a hundred times over a 1M-character group would be 100M characters inside one m.Result.
        var r = await RunAsync("$s = 'x' * 1000000; $null = $s -replace '(x+)', ('$1' * 100); 'kept'", new ShellOptions { MaxStringBytes = 4 << 20 });
        Assert.DoesNotContain("kept", r.Stdout, StringComparison.Ordinal);
        Assert.Contains("too large", r.Stdout + r.Stderr + r.Trailer, StringComparison.Ordinal);
        Assert.Equal("ab-ab\n", (await RunAsync("'ab' -replace '(a)(b)', '$1$2-${1}b'")).Stdout);
    }

    [Fact]
    public async Task FormatItemsAreFormattedOneByOneAsync()
    {
        var r = await RunAsync("'{0,5}|{1,-3}|{{x}}|{0:N2}|{ 1 }' -f 1234.5, 2; try { '{2}' -f 1 } catch { 'bad index' }; try { '{0' -f 1 } catch { 'bad format' }");
        Assert.Equal(("1234.5|2  |{x}|1,234.50|2\nbad index\nbad format\n", ""), (r.Stdout, r.Stderr));
    }

    [Fact]
    public async Task NestedPwshCallsShareOneBudgetAsync()
    {
        // Each level makes 3 MB of strings; alone each is under the 4 MB budget (MaxStringBytes 0.5 MB x 8), together not.
        var sh = await PowerShellTests.MakeAsync(new ShellOptions { MaxStringBytes = 512 << 10 });
        sh.Fs.WriteAllText("/data/level.ps1", "param([int]$n) $a = foreach ($i in 1..6) { 'x' * 250000 }; if ($n -gt 0) { pwsh /data/level.ps1 ($n - 1) }; \"level $n\"\n");
        var r = await sh.RunAsync("pwsh /data/level.ps1 3");
        Assert.Contains("MB of strings and collections", r.Stdout + r.Stderr + r.Trailer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypeLiteralsWorkWithIsAndAsAsync()
    {
        var r = await RunAsync("'5' -as [int]; 5 -is [int]; 'x' -is [string]; 'x' -isnot [int]; 'z' -as [int]");
        Assert.Equal(("5\nTrue\nTrue\nTrue\n", ""), (r.Stdout, r.Stderr));
    }

    [Fact]
    public async Task NullConvertsToZeroAsync()
    {
        var r = await RunAsync("[int]$null; [long]$null; [double]$null; $null + 1");
        Assert.Equal(("0\n0\n0\n1\n", ""), (r.Stdout, r.Stderr));
    }

    [Fact]
    public async Task DoublesPrintAsPowerShellDoesAsync()
    {
        var r = await RunAsync("0.1 + 0.2; 1 / 3; 2.5; 1e20; \"$(0.1 + 0.2)\"");
        Assert.Equal("0.3\n0.333333333333333\n2.5\n1E+20\n0.3\n", r.Stdout);
    }

    [Fact]
    public async Task BitwiseOperatorsAsync()
    {
        var r = await RunAsync("12 -band 10; 12 -bor 3; 12 -bxor 10; 1 -shl 4; 256 -shr 2; -bnot 5");
        Assert.Equal("8\n15\n6\n16\n64\n-6\n", r.Stdout);
    }

    [Fact]
    public async Task AnOutOfRangeCharIsAnErrorAsync()
    {
        var r = await RunAsync("[char]99999999");
        Assert.Contains("System.Char", r.Stderr, StringComparison.Ordinal);
        Assert.Equal("c\n", (await RunAsync("[char]99")).Stdout);
    }

    [Fact]
    public async Task SplitTakesACountAsync()
    {
        Assert.Equal("a\nbXc\n", (await RunAsync("'aXbXc'.Split('X', 2)")).Stdout);
    }

    [Fact]
    public async Task DotNetOverflowsAreCatchableAsync()
    {
        var r = await RunAsync("try { [math]::Abs([long]::MinValue) } catch { 'caught' }; [math]::Abs([long]::MinValue); 'after'");
        Assert.Equal("caught\nafter\n", r.Stdout);
        Assert.StartsWith("RuntimeException:", r.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("$a = @(1,2); $a[0] = $a; $a")]
    [InlineData("$a = @(1,2); $a[0] = $a; $a -join ','")]
    [InlineData("$a = @(1,2); $a[0] = $a; Write-Host $a")]
    [InlineData("$a = @(1,2); $a[0] = $a; $a | Set-Content /data/x.txt")]
    [InlineData("$a = @(1,2); $a[0] = $a; '{0}' -f $a")]
    [InlineData("$a = @(1,2); $a[0] = $a; $a | Sort-Object")]
    [InlineData("$a = @(1,2); $a[0] = $a; ,$a | Group-Object")]
    [InlineData("$a = @(1,2); $a[0] = $a; [string[]]$a")]
    public async Task OtherWalksOfASelfReferencingArrayStopAsync(string script)
    {
        var r = await RunAsync(script, new ShellOptions { MaxStringBytes = 1 << 20 });
        Assert.NotEqual(0, r.ExitCode);
    }
}
