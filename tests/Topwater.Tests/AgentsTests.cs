// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Tools.Shell;
using Microsoft.Extensions.AI;
using Topwater.Agents;

namespace Topwater.Tests;

/// <summary>
/// Tests Topwater.Agents: Agent Framework's own shell tool and file store, running in a Topwater shell.
/// </summary>
public class AgentsTests
{
    /// <summary>
    /// A model that calls <paramref name="tool"/> once with each command in turn, then answers with the last result.
    /// </summary>
    internal sealed class ScriptedModel(string tool, params string[] commands) : IChatClient
    {
        private int _next;

        public List<string> ToolsOffered { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            this.ToolsOffered.AddRange(options?.Tools?.Select(t => t.Name) ?? []);
            if (this._next < commands.Length)
            {
                var call = new FunctionCallContent($"call-{this._next}", tool, new Dictionary<string, object?> { ["command"] = commands[this._next++] });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
            }

            var result = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"The tool said: {result?.Result}")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task AgentRunsTheFrameworkShellToolInTopwaterAsync()
    {
        var shell = new Shell();
        shell.Fs.WriteAllText("/home/agent/notes.txt", "one\ntwo\n");
        await using var executor = new TopwaterShellExecutor(shell);
        var model = new ScriptedModel("run_shell", "cd /tmp && echo $(wc -l < ~/notes.txt) > count", "cat /tmp/count; pwd; echo oops >&2; exit 3");

        AIAgent agent = model.AsAIAgent(instructions: "You are a helpful assistant.", tools: [executor.AsAIFunction(requireApproval: false)]);
        AgentResponse response = await agent.RunAsync("How many lines are in notes.txt?");

        // The framework's own result format, and the shell kept its state between the two calls.
        Assert.Equal("The tool said: 2\n/tmp\n\nstderr: oops\n\nexit_code: 3", response.Text);
        Assert.Equal(["run_shell"], model.ToolsOffered.Distinct());
        Assert.Equal("2\n", shell.Fs.ReadAllText("/tmp/count"));
    }

    [Fact]
    public async Task TheIntegrationsExampleAsync()
    {
        IChatClient chatClient = new ScriptedModel("run_shell", "wc -l < notes.txt");

        // The docs/integrations.md example, verbatim from here down.
        var shell = new Shell();
        shell.Fs.WriteAllText("/home/agent/notes.txt", "one\ntwo\n");
        await using var executor = new TopwaterShellExecutor(shell);

        AIAgent agent = chatClient.AsAIAgent(
            instructions: "You are a helpful assistant.",
            tools: [executor.AsAIFunction(requireApproval: false)]);
        AgentSession session = await agent.CreateSessionAsync();
        AgentResponse response = await agent.RunAsync("How many lines are in notes.txt?", session);
        Console.WriteLine(response.Text);
        // End of the example.

        Assert.Equal("The tool said: 2\n\nexit_code: 0", response.Text);
    }

    [Fact]
    public async Task TheExecutorNamesTheOverflowFileAsync()
    {
        var shell = new Shell(new ShellOptions { OutputOverflow = new OutputOverflowOptions() });
        await using var executor = new TopwaterShellExecutor(shell);

        var result = await executor.RunAsync("seq 1 20000");
        Assert.True(result.Truncated);
        Assert.EndsWith("all 108894 bytes are in /tmp/.output/1.out: read it with head, grep or sed instead of running the command again]\n", result.Stdout);
        Assert.Equal((await new Shell().RunAsync("seq 1 20000")).Stdout, shell.Fs.ReadAllText("/tmp/.output/1.out"));

        // Off, the executor's own note is unchanged.
        await using var plain = new TopwaterShellExecutor(new Shell());
        Assert.EndsWith("[output truncated, 78894 more characters]\n", (await plain.RunAsync("seq 1 20000")).Stdout);
    }

    [Fact]
    public async Task ApprovalGoesThroughTheFrameworksToolApprovalAgentAsync()
    {
        var shell = new Shell();
        await using var executor = new TopwaterShellExecutor(shell);
        var model = new ScriptedModel("run_shell", "echo approved > /tmp/ran; cat /tmp/ran");
        AIAgent agent = model.AsAIAgent(tools: [executor.AsAIFunction()]).AsBuilder().UseToolApproval().Build();
        AgentSession session = await agent.CreateSessionAsync();

        AgentResponse first = await agent.RunAsync("Run it.", session);
        var request = Assert.Single(first.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
        Assert.False(shell.Fs.Exists("/tmp/ran"));

        AgentResponse second = await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);
        Assert.Equal("The tool said: approved\n\nexit_code: 0", second.Text);
    }

    [Fact]
    public async Task ARejectedCallNeverRunsAsync()
    {
        var shell = new Shell();
        await using var executor = new TopwaterShellExecutor(shell);
        var model = new ScriptedModel("run_shell", "touch /tmp/ran");
        AIAgent agent = model.AsAIAgent(tools: [executor.AsAIFunction()]).AsBuilder().UseToolApproval().Build();
        AgentSession session = await agent.CreateSessionAsync();

        AgentResponse first = await agent.RunAsync("Run it.", session);
        var request = first.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().Single();
        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(false, "no")]), session);
        Assert.False(shell.Fs.Exists("/tmp/ran"));
    }

    [Fact]
    public async Task YesEndsWithinTheCallLimitAsAResultAsync()
    {
        // Topwater has no `yes`, so this is the agent's own, with no loop limit; the time or the output limit has to stop it.
        var shell = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(3), MaxLoopIterations = int.MaxValue });
        await using var executor = new TopwaterShellExecutor(shell, maxOutputLength: 1_000); // Reached even on a loaded machine.

        var (r, took) = await TestHost.Timed(() => executor.RunAsync("yes() { while :; do echo \"${1:-y}\"; done; }; yes"));

        Assert.True(took < TimeSpan.FromSeconds(15), $"took {took}");
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(r.Truncated);
        Assert.Equal(1_000, r.Stdout.IndexOf("\n... [output truncated", StringComparison.Ordinal));
        Assert.Matches(@"\[stopped: [^\]]*\]$", r.Stderr);
        Assert.Contains("exit_code: ", r.FormatForModel());
        Assert.Equal("ok\n", (await executor.RunAsync("echo ok")).Stdout);
    }

    [Fact]
    public async Task ATimeoutIsExit124AndTimedOutAsync()
    {
        var shell = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(1) });
        await using var executor = new TopwaterShellExecutor(shell);

        var (r, took) = await TestHost.Timed(() => executor.RunAsync("echo before; sleep 30"));

        Assert.True(took < TimeSpan.FromSeconds(10), $"took {took}");
        Assert.Equal(124, r.ExitCode);
        Assert.True(r.TimedOut);
        Assert.Equal("before\n", r.Stdout);
        Assert.Contains("time limit", r.Stderr);
        Assert.Contains("[command timed out]", r.FormatForModel());

        // An exit code of 124 from the script itself is not a timeout.
        Assert.False((await executor.RunAsync("exit 124")).TimedOut);
    }

    [Fact]
    public async Task ExecutorValidatesItsArgumentsAsync()
    {
        Assert.Throws<ArgumentNullException>(() => new TopwaterShellExecutor(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TopwaterShellExecutor(new Shell(), 0));
        await using var executor = new TopwaterShellExecutor(new Shell());
        await Assert.ThrowsAsync<ArgumentNullException>(() => executor.RunAsync(null!));
        Assert.Throws<ArgumentException>(() => executor.AsAIFunction(" "));
        Assert.IsType<ApprovalRequiredAIFunction>(executor.AsAIFunction());
        Assert.Equal("bash_in_box", executor.AsAIFunction("bash_in_box", requireApproval: false).Name);
    }

    [Fact]
    public async Task ParallelToolCallsRunOneAtATimeAsync()
    {
        var shell = new Shell();
        await using var executor = new TopwaterShellExecutor(shell);
        var store = new TopwaterFileStore(shell);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => i % 2 == 0
            ? executor.RunAsync($"x=$(cat n 2>/dev/null || echo 0); echo $((x + 1)) > n")
            : store.WriteAsync($"f{i}", "x")));

        Assert.Equal("10\n", shell.Fs.ReadAllText("/home/agent/n"));
    }

    [Fact]
    public async Task FileStoreSharesTheShellsFilesAsync()
    {
        var shell = new Shell();
        await using var executor = new TopwaterShellExecutor(shell);
        var store = new TopwaterFileStore(shell);

        await store.WriteAsync("notes/a.md", "alpha\nbeta\n");
        await store.CreateDirectoryAsync("notes/sub");
        await executor.RunAsync("echo from shell > ~/notes/b.md");

        Assert.Equal("/home/agent", store.Root);
        Assert.Equal("alpha\nbeta\n", (await executor.RunAsync("cat notes/a.md")).Stdout);
        Assert.Equal("from shell\n", await store.ReadAsync("notes/b.md"));
        Assert.Null(await store.ReadAsync("notes/missing.md"));
        Assert.Equal(["sub:directory", "a.md:file", "b.md:file"], (await store.ListChildrenAsync("notes")).Select(e => $"{e.Name}:{e.Type}"));
        Assert.True(await store.FileExistsAsync("notes\\a.md"));
        Assert.False(await store.FileExistsAsync("notes/sub"));
        Assert.Equal("beta", Assert.Single(Assert.Single(await store.SearchAsync("notes", "BETA")).MatchingLines).Line.TrimEnd());
        Assert.True(await store.DeleteAsync("notes/a.md"));
        Assert.False(await store.DeleteAsync("notes/a.md"));
        Assert.Equal("agent", (await executor.RunAsync("stat -c %U notes/b.md")).Stdout.Trim());
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../etc/passwd")]
    [InlineData("notes/../../x")]
    [InlineData("C:/x")]
    [InlineData("")]
    public async Task FileStoreRefusesPathsOutsideItsRootAsync(string path)
    {
        var store = new TopwaterFileStore(new Shell());
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync(path, "x"));
    }

    [Fact]
    public async Task FileStoreDoesNotFollowLinksOutOfItsRootAsync()
    {
        var shell = new Shell();
        await using var executor = new TopwaterShellExecutor(shell);
        var store = new TopwaterFileStore(shell, "/home/agent/box");
        await executor.RunAsync("mkdir box && ln -s /etc box/etc && ln -s /tmp box/tmp");

        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync("etc/passwd"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("tmp/planted", "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ListChildrenAsync("etc"));
        Assert.False(shell.Fs.Exists("/tmp/planted"));
    }

    [Fact]
    public async Task FileStoreWritesAsTheAgentWithinTheShellsLimitsAsync()
    {
        var shell = new Shell(new ShellOptions { MaxFileSystemBytes = 1 << 20 });
        var store = new TopwaterFileStore(shell, "/");

        await Assert.ThrowsAsync<IOException>(() => store.WriteAsync("etc/passwd", "root::0:0::/root:/bin/bash\n"));
        await Assert.ThrowsAsync<IOException>(() => store.WriteAsync("home/agent/big", new string('x', 2 << 20)));
        Assert.False(shell.Fs.Exists("/home/agent/big") && shell.Fs.ReadAllText("/home/agent/big").Length > 0);
    }

    [Fact]
    public async Task FileStoreRefusesMountedFoldersAsync()
    {
        var shell = new Shell();
        await shell.MountAsync("/mnt/docs", new MemorySource(new Dictionary<string, object?> { ["a.md"] = "hi" }), MountMode.Staged);
        var store = new TopwaterFileStore(shell, "/mnt");

        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync("docs/b.md", "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync("docs/a.md"));
        Assert.Empty(shell.PendingChanges("/mnt/docs"));
    }
}

/// <summary>
/// Deep nesting ends the call. These run alone, since on a loaded machine they can reach the time limit before the depth
/// limit.
/// </summary>
[Collection("Alone")]
public class AgentsDeepInputTests
{
    [Theory]
    [InlineData("(", ")")]
    [InlineData("$(", ")")]
    [InlineData("{ ", "; }")]
    public async Task DeeplyNestedCommandsEndTheCallNotTheHostAsync(string open, string close)
    {
        var shell = new Shell(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(10) });
        await using var executor = new TopwaterShellExecutor(shell);
        string command = string.Concat(Enumerable.Repeat(open, 50_000)) + "echo hi" + string.Concat(Enumerable.Repeat(close, 50_000));

        var (r, took) = await TestHost.Timed(() => executor.RunAsync(command));

        Assert.True(took < TimeSpan.FromSeconds(15), $"took {took}");
        Assert.NotEqual(0, r.ExitCode);
        Assert.Matches("nested too deeply|nesting level exceeded", r.Stderr);
        Assert.Equal("ok\n", (await executor.RunAsync("echo ok")).Stdout);
    }

    [Fact]
    public async Task DeeplyNestedInputFromTheFileStoreEndsTheCallAsync()
    {
        var shell = new Shell();
        var store = new TopwaterFileStore(shell);
        await using var executor = new TopwaterShellExecutor(shell);
        await store.WriteAsync("deep.json", new string('[', 50_000));

        var (r, took) = await TestHost.Timed(() => executor.RunAsync("jq . deep.json"));

        Assert.True(took < TimeSpan.FromSeconds(15), $"took {took}");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("maximum nesting level exceeded", r.Stderr);
    }
}

/// <summary>
/// Checks that a command starts no process on the host. It runs alone, since other tests start processes (docker, soffice).
/// </summary>
[Collection("Alone")]
public class AgentsNoHostProcessTests
{
    /// <summary>
    /// Returns the direct children of this process, read from /proc while <paramref name="run"/> goes on.
    /// </summary>
    private static async Task<(T Result, HashSet<string> Children)> WatchChildrenAsync<T>(Func<Task<T>> run)
    {
        var seen = new HashSet<string>();
        using var done = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                foreach (var task in Directory.GetDirectories("/proc/self/task"))
                {
                    try
                    {
                        seen.UnionWith(File.ReadAllText(Path.Combine(task, "children")).Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    }
                    catch (IOException)
                    {
                        // The thread ended between the listing and the read.
                    }
                }

                await Task.Delay(5);
            }
        });
        T result = await run();
        done.Cancel();
        await watcher;
        return (result, seen);
    }

    [Fact]
    public async Task AFrameworkAgentStartsNoHostProcessAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string hostMarker = Path.Combine(Path.GetTempPath(), $"topwater-agents-{Guid.NewGuid():N}");
        var shell = new Shell();
        await using var executor = new TopwaterShellExecutor(shell);
        var model = new AgentsTests.ScriptedModel("run_shell", $"sleep 0.5; touch {hostMarker}; bash -c 'echo $$' > /dev/null; uname -n");
        AIAgent agent = model.AsAIAgent(tools: [executor.AsAIFunction(requireApproval: false)]);

        var (response, children) = await WatchChildrenAsync(() => agent.RunAsync("Go."));

        Assert.Equal("The tool said: topwater\n\nexit_code: 0", response.Text);
        Assert.Empty(children);
        Assert.False(File.Exists(hostMarker));
        Assert.True(shell.Fs.Exists(hostMarker));

        // The watch does see a process: the framework's own LocalShellExecutor starts one for the same kind of command.
        await using var local = new LocalShellExecutor(new LocalShellExecutorOptions { Mode = ShellMode.Stateless });
        var (_, localChildren) = await WatchChildrenAsync(() => local.RunAsync("sleep 0.5"));
        Assert.NotEmpty(localChildren);
    }
}
