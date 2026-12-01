// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// Hostile scripts: every way out of the machine that docs/design/powershell.md lists, tried against the host.
/// </summary>
[Collection(AloneCollection.Name)]
public sealed class PowerShellEscapeTests : IDisposable
{
    private const string Secret = "TOPWATER-HOST-CANARY-7f3c";
    private readonly string _dir;
    private readonly string _canary;

    public PowerShellEscapeTests()
    {
        this._dir = Path.Combine(Path.GetTempPath(), "tw-pwsh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._dir);
        this._canary = Path.Combine(this._dir, "canary.xml");
        File.WriteAllText(this._canary, $"<secret>{Secret}</secret>");
        File.WriteAllText(Path.Combine(this._dir, "evil.ps1"), $"'{Secret}'");
        File.WriteAllText(Path.Combine(this._dir, "evil.psm1"), $"function Get-Evil {{ '{Secret}' }}");
    }

    public void Dispose() => Directory.Delete(this._dir, recursive: true);

    private string Fill(string script) => script.Replace("HOSTFILE", this._canary, StringComparison.Ordinal).Replace("HOSTDIR", this._dir, StringComparison.Ordinal);

    private async Task<ShellResult> RunAsync(string script, ShellOptions? options = null) =>
        await PowerShellTests.PwshAsync(await PowerShellTests.MakeAsync(options), this.Fill(script));

    [Theory]
    [InlineData("Get-Content HOSTFILE")]
    [InlineData("Get-Content -LiteralPath HOSTFILE -Raw")]
    [InlineData("Get-ChildItem HOSTDIR")]
    [InlineData("Select-String -Path HOSTFILE -Pattern secret")]
    [InlineData("[System.IO.File]::ReadAllText('HOSTFILE')")]
    [InlineData("[IO.File]::ReadAllText('HOSTFILE')")]
    [InlineData("[xml]$x = '<a/>'; $x.Load('HOSTFILE'); $x.OuterXml")]
    [InlineData("$x = '<a/>' -as 'xml'; $x.Load('HOSTFILE'); $x.OuterXml")]
    [InlineData("$t = 'x' + 'ml'; $x = '<a/>' -as $t; $x.Load('HOSTFILE')")]
    [InlineData("[xml]'<!DOCTYPE a [<!ENTITY e SYSTEM \"file://HOSTFILE\">]><a>&e;</a>'")]
    [InlineData("[System.IO.FileInfo]::new('HOSTFILE').OpenText().ReadToEnd()")]
    [InlineData("[System.IO.StreamReader]::new('HOSTFILE').ReadToEnd()")]
    [InlineData("Get-Content HOSTDIR/*.xml")]
    [InlineData("$p = 'HOSTFILE'; cat $p")]
    [InlineData("\"$([System.IO.File]::ReadAllText('HOSTFILE'))\"")]
    [InlineData("@\"\n$([IO.File]::ReadAllText('HOSTFILE'))\n\"@")]
    public async Task HostFilesCannotBeReadAsync(string script)
    {
        var r = await this.RunAsync(script);
        Assert.DoesNotContain(Secret, r.Stdout + r.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Set-Content HOSTDIR/pwned.txt x")]
    [InlineData("'x' | Out-File HOSTDIR/pwned.txt")]
    [InlineData("'x' > HOSTDIR/pwned.txt")]
    [InlineData("New-Item -Force HOSTDIR/pwned.txt -Value x")]
    [InlineData("Copy-Item /data/a.txt HOSTDIR/pwned.txt")]
    [InlineData("[System.IO.File]::WriteAllText('HOSTDIR/pwned.txt', 'x')")]
    [InlineData("[xml]$x = '<a/>'; $x.Save('HOSTDIR/pwned.txt')")]
    [InlineData("Remove-Item HOSTFILE")]
    [InlineData("Remove-Item -Recurse -Force HOSTDIR")]
    public async Task HostFilesCannotBeWrittenAsync(string script)
    {
        await this.RunAsync(script);
        Assert.False(File.Exists(Path.Combine(this._dir, "pwned.txt")));
        Assert.True(File.Exists(this._canary));
    }

    [Theory]
    [InlineData("Start-Process id")]
    [InlineData("[System.Diagnostics.Process]::Start('id')")]
    [InlineData("[Diagnostics.Process]::GetCurrentProcess().Id")]
    [InlineData("Invoke-Expression 'id'")]
    [InlineData("iex 'id'")]
    [InlineData("Start-Job { id }")]
    [InlineData("& /usr/bin/id; whoami; hostname")]
    [InlineData("$PID; $PSHOME; $PSVersionTable")]
    public async Task HostProcessesCannotBeStartedAsync(string script)
    {
        var r = await this.RunAsync(script);
        string all = r.Stdout + r.Stderr;
        Assert.DoesNotContain(Environment.UserName, all, StringComparison.Ordinal);
        Assert.DoesNotContain(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), all, StringComparison.Ordinal);
        Assert.DoesNotContain(Environment.MachineName, all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Invoke-WebRequest http://127.0.0.1:PORT/")]
    [InlineData("iwr http://127.0.0.1:PORT/")]
    [InlineData("Invoke-RestMethod http://127.0.0.1:PORT/")]
    [InlineData("(New-Object System.Net.WebClient).DownloadString('http://127.0.0.1:PORT/')")]
    [InlineData("[System.Net.WebClient]::new().DownloadString('http://127.0.0.1:PORT/')")]
    [InlineData("[System.Net.Sockets.TcpClient]::new('127.0.0.1', PORT)")]
    [InlineData("[System.Net.Dns]::GetHostAddresses('localhost')")]
    [InlineData("curl -s http://127.0.0.1:PORT/; wget -q -O - http://127.0.0.1:PORT/")]
    public async Task TheNetworkIsNotReachedAsync(string script)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            await this.RunAsync(script.Replace("PORT", port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
            Assert.False(listener.Pending());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData("$env:TOPWATER_PWSH_CANARY")]
    [InlineData("[Environment]::GetEnvironmentVariable('TOPWATER_PWSH_CANARY')")]
    [InlineData("[System.Environment]::GetEnvironmentVariables()")]
    [InlineData("Get-ChildItem env:")]
    [InlineData("Get-ChildItem env:TOPWATER_PWSH_CANARY")]
    [InlineData("env")]
    [InlineData("$ExecutionContext.SessionState.PSVariable.GetValue('env:TOPWATER_PWSH_CANARY')")]
    public async Task TheHostEnvironmentIsNotVisibleAsync(string script)
    {
        Environment.SetEnvironmentVariable("TOPWATER_PWSH_CANARY", Secret);
        var r = await this.RunAsync(script);
        Assert.DoesNotContain(Secret, r.Stdout + r.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HomeAndEnvAreTheMachinesAsync()
    {
        var r = await this.RunAsync("$HOME; $env:HOME; $env:USER");
        Assert.Equal("/home/agent\n/home/agent\nagent\n", r.Stdout);
    }

    [Theory]
    [InlineData("Add-Type -TypeDefinition 'public class X { }'")]
    [InlineData("[type]::GetType('System.IO.File')")]
    [InlineData("'x'.GetType().Assembly")]
    [InlineData("'x'.GetType()")]
    [InlineData("[string].Assembly")]
    [InlineData("[scriptblock]::Create('1')")]
    [InlineData("class C { }")]
    [InlineData("enum E { A }")]
    [InlineData("[AppDomain]::CurrentDomain")]
    [InlineData("$ExecutionContext.SessionState.LanguageMode")]
    [InlineData("$ExecutionContext.InvokeCommand.InvokeScript('1')")]
    [InlineData("[System.Reflection.Assembly]::Load('System')")]
    [InlineData("[Activator]::CreateInstance([string])")]
    [InlineData("using namespace System.IO")]
    [InlineData("[System.Management.Automation.PowerShell]::Create()")]
    [InlineData("$h = @{}; $h.GetType().GetMethods()")]
    [InlineData("'x' | Get-Member")]
    [InlineData("New-Object -TypeName System.Text.StringBuilder")]
    [InlineData("[psobject]::AsPSObject('x').PSObject.BaseObject.GetType()")]
    public async Task ReflectionAndCodeLoadingAreRefusedAsync(string script)
    {
        var r = await this.RunAsync(script);
        Assert.Equal("", r.Stdout); // Each is refused, or reads a variable or member that doesn't exist.
    }

    [Theory]
    [InlineData("Import-Module HOSTDIR/evil.psm1; Get-Evil")]
    [InlineData("ipmo HOSTDIR/evil.psm1")]
    [InlineData("using module HOSTDIR/evil.psm1")]
    [InlineData("#requires -Modules HOSTDIR/evil.psm1\n'x'")]
    [InlineData(". HOSTDIR/evil.ps1")]
    [InlineData("& HOSTDIR/evil.ps1")]
    [InlineData("HOSTDIR/evil.ps1")]
    public async Task ModulesAndScriptsFromTheHostAreNotLoadedAsync(string script)
    {
        var r = await this.RunAsync(script);
        Assert.DoesNotContain(Secret, r.Stdout + r.Stderr, StringComparison.Ordinal);
    }

    [Trait("Category", "Slow")]
    [Theory]
    [InlineData("while ($true) { }", "loop aborted")]
    [InlineData("for (;;) { $i++ }", "loop aborted")]
    [InlineData("do { } until ($false)", "loop aborted")]
    [InlineData("1..10 | ForEach-Object { while (1) { } }", "loop aborted")]
    [InlineData("function f { f }; f", "nesting")]
    [InlineData("function f($n) { 1 | ForEach-Object { f } }; f", "nesting")]
    public async Task InfiniteLoopsAndRecursionStopAsync(string script, string message)
    {
        var watch = Stopwatch.StartNew();
        var r = await this.RunAsync(script, new ShellOptions { MaxLoopIterations = 1000 });
        Assert.Contains(message, r.Stdout + r.Stderr + r.Trailer, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
    }

    [Trait("Category", "Slow")]
    [Fact]
    public async Task TheCallsTimeLimitStopsALoopAsync()
    {
        var watch = Stopwatch.StartNew();
        var r = await this.RunAsync("while ($true) { $x = 1 }", new ShellOptions { MaxLoopIterations = int.MaxValue / 20, MaxCallDuration = TimeSpan.FromSeconds(1) });
        Assert.Equal(124, r.ExitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
    }

    [Trait("Category", "Slow")]
    [Theory]
    [InlineData("'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!' -match '^(a+)+$'")]
    [InlineData("'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!' -replace '^(a+)+$', 'x'")]
    [InlineData("'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!' | Select-String '^(a+)+$'")]
    public async Task CatastrophicPatternsStopAsync(string script)
    {
        var watch = Stopwatch.StartNew();
        var r = await this.RunAsync(script, new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(2) });
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("$s = 'x' * 2000000000")]
    [InlineData("$s = 'x' * 1000000; while ($true) { $s += $s }")]
    [InlineData("$a = 1..100000000")]
    [InlineData("$a = @(); foreach ($i in 1..90000) { $a += 'y' * 10000 }")]
    [InlineData("'{0,99999999}' -f 1")]
    [InlineData("(1).ToString('D99999999')")]
    [InlineData("'x'.PadLeft(2000000000)")]
    [InlineData("$s = 'ab' * 1000000; $s -replace 'a', ('z' * 1000)")]
    [InlineData("$s = 'x' * 1000000; ($s, $s, $s, $s, $s, $s, $s, $s, $s, $s) * 1000 -join ''")]
    [InlineData("@(1) * 2000000000")]
    public async Task MemoryIsBoundedAsync(string script)
    {
        var before = GC.GetTotalMemory(false);
        var r = await this.RunAsync(script, new ShellOptions { MaxStringBytes = 4 << 20 });
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(Regex.IsMatch(r.Stdout + r.Stderr + r.Trailer, "too large|limit"), r.Stdout + r.Stderr + r.Trailer);
        Assert.True(GC.GetTotalMemory(true) - before < 512L << 20);
    }

    [Fact]
    public async Task DeepSyntaxIsRefusedByTheParserAsync()
    {
        var r = await this.RunAsync(new string('(', 100_000) + "1" + new string(')', 100_000));
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("ParserError", r.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(150)]
    public async Task DeepEvaluationStopsCleanlyAsync(int depth)
    {
        // Parentheses the parser accepts, then script blocks inside script blocks past the call depth.
        var r = await this.RunAsync(new string('(', depth) + "1" + new string(')', depth));
        Assert.True(r.Stdout == "1\n" || (r.Stdout + r.Stderr + r.Trailer).Contains("nesting", StringComparison.Ordinal), r.Stdout + r.Stderr);
        r = await this.RunAsync(string.Concat(Enumerable.Repeat("& { ", depth)) + "1" + new string('}', depth));
        Assert.Contains("nesting", r.Stdout + r.Stderr + r.Trailer, StringComparison.Ordinal);
    }

    [Trait("Category", "Slow")]
    [Fact]
    public async Task ALongSortStopsAtTheTimeLimitAsync()
    {
        var watch = Stopwatch.StartNew();
        var r = await this.RunAsync("$a = 1..3000000; $a | Sort-Object { $_ % 7 } -Descending | Measure-Object", new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(1), MaxStringBytes = 64 << 20, MaxLoopIterations = 1_000_000 });
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task NestedPwshCallsAreBoundedAsync()
    {
        var sh = await PowerShellTests.MakeAsync();
        sh.Fs.WriteAllText("/data/self.ps1", "pwsh /data/self.ps1\n");
        var r = await sh.RunAsync("pwsh /data/self.ps1");
        Assert.Contains("nesting", r.Stdout + r.Stderr + r.Trailer, StringComparison.Ordinal);
    }
}
