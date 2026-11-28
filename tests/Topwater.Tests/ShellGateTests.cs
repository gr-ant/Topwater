// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Topwater.Agents;
using Topwater.AI;

namespace Topwater.Tests;

/// <summary>
/// Tests the one lock per shell that every tool entry point (Topwater.AI, Topwater.Agents, BashTool) takes.
/// </summary>
public class ShellGateTests
{
    [Fact]
    public async Task CallsThroughEveryEntryPointNeverOverlapAsync()
    {
        var shell = new Shell();
        int inside = 0, overlaps = 0;
        // A command that notices another call running beside it: a second command inside, or the file store writing.
        shell.Register("probe", async ctx =>
        {
            if (Interlocked.Increment(ref inside) > 1)
            {
                Interlocked.Increment(ref overlaps);
            }

            string before = shell.Fs.IsFile("/home/agent/stamp") ? shell.Fs.ReadAllText("/home/agent/stamp") : "";
            await Task.Delay(5);
            string after = shell.Fs.IsFile("/home/agent/stamp") ? shell.Fs.ReadAllText("/home/agent/stamp") : "";
            if (before != after)
            {
                Interlocked.Increment(ref overlaps);
            }

            Interlocked.Decrement(ref inside);
            return 0;
        });

        AIFunction function = shell.AsAIFunction();
        await using var executor = new TopwaterShellExecutor(shell);
        var store = new TopwaterFileStore(shell);

        await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(async () =>
        {
            switch (i % 4)
            {
                case 0:
                    await function.InvokeAsync(new AIFunctionArguments { ["command"] = "probe" });
                    break;
                case 1:
                    await executor.RunAsync("probe");
                    break;
                case 2:
                    await BashTool.ExecuteAsync(shell, "probe");
                    break;
                default:
                    await store.WriteAsync("stamp", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
            }
        })));

        Assert.Equal(0, overlaps);
    }

    [Fact]
    public async Task ACallCanUseTheSameShellFromInsideWithoutDeadlockAsync()
    {
        var shell = new Shell();
        await using var executor = new TopwaterShellExecutor(shell);
        var store = new TopwaterFileStore(shell);
        // Functions the host gives the agent as commands, which themselves go through the shell's lock.
        shell.RegisterTools("host", [
            AIFunctionFactory.Create(async (string text) => await store.WriteAsync("note", text), "save"),
            AIFunctionFactory.Create(async () => await store.ReadAsync("note"), "load"),
        ]);
        AIFunction function = shell.AsAIFunction();

        // A deadlock fails the test instead of hanging the run.
        var result = await executor.RunAsync("host save --text hello && host load").WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("hello", result.Stdout.Trim());
        var text = await function.InvokeAsync(new AIFunctionArguments { ["command"] = "host load" }).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("hello", text?.ToString());
    }
}
