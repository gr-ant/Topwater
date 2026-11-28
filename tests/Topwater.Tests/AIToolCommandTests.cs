// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Topwater.AI;

namespace Topwater.Tests;

/// <summary>
/// Tests Microsoft.Extensions.AI functions registered as shell commands.
/// </summary>
public class AIToolCommandTests
{
    private static readonly AIFunction s_add = AIFunctionFactory.Create(
        ([Description("The first number")] int a, [Description("The second number")] int b) => a + b, "add", "Add two whole numbers.");

    private static readonly AIFunction s_echo = AIFunctionFactory.Create((string text) => text, "echo_text", "Return the text unchanged.");

    private static readonly AIFunction s_delete = new ApprovalRequiredAIFunction(
        AIFunctionFactory.Create((string path) => $"deleted {path}", "delete_file", "Delete a file."));

    [Fact]
    public async Task RegistersAndCallsFunctionsAsync()
    {
        var shell = new Shell().RegisterTools("calc", [s_add, s_echo, AIFunctionFactory.Create(() => new { ok = true }, "status")], description: "Small helpers");
        var r = await shell.RunAsync("calc add --a 2 --b 40");
        Assert.Equal(("42\n", 0), (r.Stdout, r.ExitCode));
        Assert.Equal("hi there\n", (await shell.RunAsync("calc echo-text --text 'hi there'")).Stdout);
        Assert.Equal("7\n", (await shell.RunAsync("""calc add --json '{"a":3,"b":4}'""")).Stdout);
        Assert.True(System.Text.Json.Nodes.JsonNode.Parse((await shell.RunAsync("calc status")).Stdout)!["ok"]!.GetValue<bool>());
        Assert.Equal("5\n", (await shell.RunAsync("calc add --a 2 --b 3 | cat")).Stdout);
    }

    [Fact]
    public async Task HelpComesFromDescriptionAndSchemaAsync()
    {
        var shell = new Shell().RegisterTools("calc", [s_add, s_echo], description: "Small helpers");
        var group = (await shell.RunAsync("calc --help")).Stdout;
        Assert.Contains("Small helpers", group);
        Assert.Contains("add        Add two whole numbers.", group);
        Assert.Contains("echo-text  Return the text unchanged.", group);
        Assert.Contains("calc", (await shell.RunAsync("help")).Stdout);

        var one = (await shell.RunAsync("calc add --help")).Stdout;
        Assert.Contains("Usage: calc add --a INT --b INT", one);
        Assert.Contains("--a INT", one);
        Assert.Contains("The first number (required)", one);
    }

    [Fact]
    public void ApprovalRequiredWithoutApproverIsRefusedAtRegistration()
    {
        var shell = new Shell();
        var e = Assert.Throws<ArgumentException>(() => shell.RegisterTools("fs", [s_echo, s_delete]));
        Assert.Contains("delete_file", e.Message);
        Assert.False(shell.Commands.ContainsKey("fs"));
        // Wrapped in another function, the need for approval is still seen.
        Assert.Throws<ArgumentException>(() => shell.RegisterTools("fs", [new PassThrough(s_delete)]));
        Assert.Throws<ArgumentException>(() => shell.RegisterTools("fs", [s_echo, s_echo]));
    }

    [Fact]
    public async Task ApproverApprovesAsync()
    {
        var seen = new List<ToolApprovalRequestContent>();
        var shell = new Shell().RegisterTools("fs", [s_echo, s_delete], (request, _) =>
        {
            seen.Add(request);
            return new(request.CreateResponse(true));
        });
        var r = await shell.RunAsync("fs delete-file --path /tmp/a");
        Assert.Equal(("deleted /tmp/a\n", 0), (r.Stdout, r.ExitCode));
        await shell.RunAsync("fs echo-text --text x");
        var call = Assert.IsType<FunctionCallContent>(Assert.Single(seen).ToolCall);   // Only the function that needs approval asks.
        Assert.Equal("delete_file", call.Name);
        Assert.Equal("/tmp/a", call.Arguments!["path"]!.ToString());
    }

    [Fact]
    public async Task ApproverRefusalIsFinalAsync()
    {
        int calls = 0;
        var inner = AIFunctionFactory.Create((string path) => { calls++; return "deleted"; }, "delete_file");
        var shell = new Shell().RegisterTools("fs", [new ApprovalRequiredAIFunction(inner)], (request, _) => new(request.CreateResponse(false, "not on Fridays")));
        var r = await shell.RunAsync("fs delete-file --path /tmp/a");
        Assert.Equal(1, r.ExitCode);
        Assert.Equal("", r.Stdout);
        Assert.Contains("refused", r.Stderr);
        Assert.Contains("not on Fridays", r.Stderr);
        Assert.Contains("final", r.Stderr);
        Assert.DoesNotContain("Try", r.Stderr);
        Assert.Equal(0, calls);

        // An approver that fails refuses too.
        shell = new Shell().RegisterTools("fs", [new ApprovalRequiredAIFunction(inner)], (_, _) => throw new ArgumentException("secret"));
        r = await shell.RunAsync("fs delete-file --path /tmp/a");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("final", r.Stderr);
        Assert.DoesNotContain("secret", r.Stderr);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FunctionErrorsBecomeCommandErrorsAsync()
    {
        var boom = AIFunctionFactory.Create(string () => throw new InvalidOperationException("db password is hunter2"), "boom");
        var bad = AIFunctionFactory.Create(string (string s) => throw new ArgumentException("s must be short"), "bad");
        var shell = new Shell().RegisterTools("t", [boom, bad, s_add]);
        var r = await shell.RunAsync("t boom; echo after $?");
        Assert.Equal("after 1\n", r.Stdout);
        Assert.Contains("t boom: the function failed", r.Stderr);
        Assert.DoesNotContain("hunter2", r.Stderr);
        Assert.Contains("s must be short", (await shell.RunAsync("t bad --s x")).Stderr);
        Assert.Equal(2, (await shell.RunAsync("t add --a 1")).ExitCode);   // A required option is missing.
    }

    [Fact]
    public async Task HostileArgumentsAreBoundedAsync()
    {
        var shell = new Shell(new ShellOptions { MaxStringBytes = 1 << 20 }).RegisterTools("t", [s_add, s_echo]);
        Assert.Equal(2, (await shell.RunAsync("t add --a 1e999 --b 1")).ExitCode);
        Assert.Equal(2, (await shell.RunAsync("t add --a 1 --b 2 --c 3")).ExitCode);
        Assert.Equal(2, (await shell.RunAsync("t add --json '[1]'")).ExitCode);
        Assert.Equal(2, (await shell.RunAsync("t add --json \"$(printf '[%.0s' {1..5000})\"")).ExitCode);   // Too deep to parse.
        Assert.Equal(1, (await shell.RunAsync("""t add --json '{"a":"x","b":1}'""")).ExitCode);         // The wrong type in JSON.
        Assert.Equal(2, (await shell.RunAsync("t no-such-tool")).ExitCode);
        // An argument past the shell's string limit stops the call before the function sees it.
        var big = await shell.RunAsync("x=a; for i in {1..19}; do x=$x$x; done; t echo-text --text \"$x$x$x\"");
        Assert.Equal(1, big.ExitCode);
        Assert.Contains("too large", big.Stderr);
        Assert.Equal("", big.Stdout);
    }

    [Fact]
    public async Task OutputAndTimeAreBoundedAsync()
    {
        var huge = AIFunctionFactory.Create(() => new string('a', 4 << 20), "huge");
        var hang = AIFunctionFactory.Create(async (CancellationToken ct) => { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); return "never"; }, "hang");
        var shell = new Shell(new ShellOptions { MaxStringBytes = 1 << 20, MaxCallDuration = TimeSpan.FromMilliseconds(300) }).RegisterTools("t", [huge, hang]);
        var r = await shell.RunAsync("x=$(t huge); echo ${#x}");
        Assert.NotEqual(0, r.ExitCode);
        Assert.DoesNotContain("4194304", r.Stdout);
        Assert.Equal(124, (await shell.RunAsync("t hang")).ExitCode);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var slow = new Shell().RegisterTools("t", [hang]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.RunAsync("t hang", cts.Token));
    }

    private sealed class PassThrough(AIFunction inner) : DelegatingAIFunction(inner);
}
