// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Threading.Tasks;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// Hostile scripts from the review of retention charging (after commit f9375cd).
/// </summary>
[Collection(AloneCollection.Name)]
public sealed class PowerShellRetentionReviewTests
{
    [Fact]
    public async Task MatchesIsChargedForItsGroupsAsync()
    {
        // $Matches is set directly, not through Retain: 300 lookahead groups each capture a new 999,999-character
        // substring, about 600 MB in one -match, none of it charged.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var sh = await PowerShellTests.MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(60) });
        var r = await PowerShellTests.PwshAsync(sh, "$s = 'x' * 1000000; $p = '^' + ('(?=(.*).)' * 300); $null = $s -match $p; \"groups $($Matches.Count)\"");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.DoesNotContain("groups 301", r.Stdout, StringComparison.Ordinal);
        Assert.True(allocated < 400L << 20, $"allocated {allocated >> 20} MB");
    }

    [Fact]
    public async Task PatternsAreNotKeptAfterTheCallAsync()
    {
        // Glob.Cached (core, shared with bash) keeps up to 1024 compiled patterns process-wide, whatever their size: a call
        // that matches against many large distinct patterns leaves them in memory after it ends, outside any budget.
        var sh = await PowerShellTests.MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(120) });
        long before = GC.GetTotalMemory(forceFullCollection: true);
        await PowerShellTests.PwshAsync(sh, "$p = 'x' * 300000; foreach ($i in 1..100) { $null = 'a' -match ($p + $i) }");
        long kept = GC.GetTotalMemory(forceFullCollection: true) - before;
        Assert.True(kept < 32L << 20, $"kept {kept >> 20} MB after the call");
    }
}
