// Copyright (c) Grant Miller. Licensed under the MIT License.

using System.Threading.Tasks;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// Review of the per-call budget. Fails on the branch as reviewed.
/// </summary>
[Collection("Measured")]
public sealed class CallBudgetReviewTests
{
    // pwsh's loop limit (10 x MaxLoopIterations = 1M) now counts from the call's shared steps, so one jq run that takes
    // 1.5M of its own 20M steps leaves the script no loop at all; the error then blames pwsh's loops.
    [Fact]
    public async Task AJqRunDoesNotSpendThePwshLoopLimitAsync()
    {
        var sh = await PowerShellTests.MakeAsync();
        var r = await sh.RunAsync("pwsh -c 'jq -n \"[range(1500000)]|length\"; foreach ($i in 1..10) {}; 1'");
        Assert.Equal("", r.Stderr);
        Assert.Equal("1500000\n1\n", r.Stdout);
    }
}
