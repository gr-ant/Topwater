// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// The sweep of every operator, conversion, method and cmdlet that walks a collection or makes strings and arrays
/// (docs/design/powershell.md, "Collections and new values"): each must stop at the call's time limit over a huge array,
/// and each must be charged for what it keeps.
/// </summary>
public class PowerShellSweepTests
{
    // 200,000 references to one array holding a 4M-character string: every element is slow to turn into text.
    private const string Slow = "$s = 'x' * 4000000; $e = ,$s; $a = @(,$e) * 200000; ";

    // 300 references to one 1M-character string, and to an array holding it: anything that copies each element keeps
    // 300M characters (600 MB), past the call's 256 MB budget.
    private const string Big = "$s = 'x' * 1000000; $e = ,$s; $a = @(,$e) * 300; $t = @($s) * 300; ";

    private static async Task<(ShellResult Result, TimeSpan Took)> RunAsync(string script, ShellOptions options)
    {
        var sh = await PowerShellTests.MakeAsync(options);
        var watch = Stopwatch.StartNew();
        var run = PowerShellTests.PwshAsync(sh, script);
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.True(done == run, "still running after 30s; the call's time limit did not stop it");
        return (await run, watch.Elapsed);
    }

    [Trait("Category", "Slow")]
    [Theory]
    [InlineData("$null = $a -match 'y'")]
    [InlineData("$null = $a -notmatch 'y'")]
    [InlineData("$null = $a -like 'y*'")]
    [InlineData("$null = $a -eq 'y'")]
    [InlineData("$null = $a -gt 'y'")]
    [InlineData("$null = $a -contains 'y'")]
    [InlineData("$null = 'y' -in $a")]
    [InlineData("$null = 'y' -notin $a")]
    [InlineData("$null = $a -replace 'y', 'z'")]
    [InlineData("$null = $a -split 'y'")]
    [InlineData("$null = -split $a")]
    [InlineData("$null = $a -join ''")]
    [InlineData("$null = '{0}' -f $a")]
    [InlineData("$null = [string[]]$a")]
    [InlineData("$null = [string]::Join('', $a)")]
    [InlineData("$null = $a.Contains('y')")]
    [InlineData("$null = $a.IndexOf('y')")]
    [InlineData("$null = $a | Where-Object { $_ -eq 'y' }")]
    [InlineData("$null = $a | ForEach-Object Length")]
    [InlineData("$null = $a | Select-Object -Unique")]
    [InlineData("$null = $a | Select-Object -Last 1")]
    [InlineData("$null = $a | Sort-Object")]
    [InlineData("$null = $a | Group-Object")]
    [InlineData("$null = $a | Measure-Object")]
    [InlineData("$null = $a | ConvertTo-Json -Depth 1")]
    [InlineData("$null = $a | Out-String")]
    [InlineData("$null = $a | Select-String 'y'")]
    [InlineData("$null = $a | Set-Content /data/out.txt")]
    [InlineData("$null = \"$a\"")]
    [InlineData("$null = $a + $a")]
    [InlineData("if ($a) { }")]
    public async Task EachWalkStopsAtTheTimeLimitAsync(string use)
    {
        var (_, took) = await RunAsync(Slow + use, new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(2) });
        Assert.True(took < TimeSpan.FromSeconds(30), $"took {took}");
    }

    [Theory]
    [InlineData("$r = $a -split 'q'")]
    [InlineData("$r = -split $a")]
    [InlineData("$r = $a -replace 'q', 'r'")]
    [InlineData("$r = [string[]]$a")]
    [InlineData("$r = $t | ForEach-Object { $_.ToUpper() }")]
    [InlineData("$r = $t | ForEach-Object { $_.Split('q') }")]
    [InlineData("$r = $t | ForEach-Object { $_ + 'y' }")]
    [InlineData("$r = $a | ForEach-Object { \"$_\" }")]
    [InlineData("$r = $a | Select-String 'x'")]
    [InlineData("$r = $a | Out-String -Stream")]
    [InlineData("$r = $a | Format-Table")]
    [InlineData("$r = $a | Select-Object -Unique; $r2 = $a | Group-Object")]
    [InlineData("$r = foreach ($x in $a) { '{0}' -f $x }")]
    public async Task EachCopyIsChargedAsync(string use)
    {
        var (r, _) = await RunAsync(Big + use + "; 'kept'", new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(60) });
        string all = r.Stdout + r.Stderr + r.Trailer;
        Assert.DoesNotContain("kept", r.Stdout, StringComparison.Ordinal);
        Assert.Matches("MB of strings and collections|too large", all);
    }

    [Theory]
    [InlineData("#requires -Version 99\n'ran'", "requires PowerShell 99")]
    [InlineData("#requires -Assembly System.Xml\n'ran'", "-Assembly")]
    [InlineData("#requires -PSEdition Desktop\n'ran'", "edition")]
    [InlineData("#requires -RunAsAdministrator\n'ran'", "elevation")]
    public async Task UnmetRequirementsStopTheScriptAsync(string script, string message)
    {
        var (r, _) = await RunAsync(script, new ShellOptions());
        Assert.Equal("", r.Stdout);
        Assert.Contains(message, r.Stderr, StringComparison.Ordinal);
        Assert.NotEqual(0, r.ExitCode);
    }

    [Theory]
    [InlineData("#requires -Version 7\n'ran'")]
    [InlineData("#requires -Version 5.1\n'ran'")]
    [InlineData("#requires -PSEdition Core\n'ran'")]
    public async Task MetRequirementsRunAsync(string script)
    {
        var (r, _) = await RunAsync(script, new ShellOptions());
        Assert.Equal(("ran\n", ""), (r.Stdout, r.Stderr));
    }
}
