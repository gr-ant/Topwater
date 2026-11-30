// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Topwater.Agents;

namespace Topwater.Tests;

/// <summary>
/// Tests Topwater.Agents' session machines (TW014): one machine per Agent Framework session, saved with it.
/// </summary>
public sealed class SessionMachinesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("topwater-sessions-").FullName;
    private readonly TestLog _log = new();
    private string _owner = "alice";

    public void Dispose() => Directory.Delete(this._dir, recursive: true);

    /// <summary>
    /// A model that runs the command in the user's last message (<c>$ command</c>) and then answers with the tool's result.
    /// </summary>
    private sealed class CommandModel : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var last = messages.Last();
            if (last.Contents.OfType<FunctionResultContent>().LastOrDefault() is { } result)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"The tool said: {result.Result}")));
            }

            var call = new FunctionCallContent(Guid.NewGuid().ToString("N"), "run_shell", new Dictionary<string, object?> { ["command"] = last.Text[2..] });
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await this.GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class TestLog : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            this.Entries.Enqueue((logLevel, formatter(state, exception)));
    }

    /// <summary>
    /// A store that fails every write.
    /// </summary>
    private sealed class BrokenStore : IShellStore
    {
        public ValueTask<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) => new((Stream?)null);

        public ValueTask WriteAsync(string key, Func<Stream, CancellationToken, ValueTask> write, CancellationToken cancellationToken) =>
            throw new IOException("disk full");

        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken) => default;
    }

    private TopwaterSessionMachines Machines(Func<Shell, CancellationToken, Task>? configure = null) =>
        new(this._dir, new TopwaterSessionMachinesOptions { Owner = () => this._owner, Logger = this._log, Configure = configure });

    // A fixed id: a workflow checkpoint names its agents' executors by agent id.
    private static AIAgent Agent(TopwaterSessionMachines machines) =>
        new CommandModel().AsAIAgent(new ChatClientAgentOptions { Id = "worker", ChatOptions = new() { Tools = [machines.AsAIFunction(requireApproval: false)] } });

    private static async Task<string> RunAsync(AIAgent agent, AgentSession session, string command) =>
        (await agent.RunAsync("$ " + command, session)).Text;

    private static string Out(string text) => Regex.Replace(text.Replace("The tool said: ", "", StringComparison.Ordinal), "\n*exit_code: 0$", "").TrimEnd('\n');

    private static async Task<AgentSession> RoundTripAsync(AIAgent from, AgentSession session, AIAgent to) =>
        await to.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>((await from.SerializeSessionAsync(session)).GetRawText()));

    private int Warnings => this._log.Entries.Count(e => e.Level == LogLevel.Warning);

    [Fact]
    public async Task S1TwoSessionsOnOneAgentHaveSeparateMachinesAsync()
    {
        var machines = this.Machines();
        var agent = Agent(machines);
        var a = await agent.CreateSessionAsync();
        var b = await agent.CreateSessionAsync();

        await RunAsync(agent, a, "echo secret > ~/a.txt; cd /tmp; X=1");
        Assert.Equal("0", Out(await RunAsync(agent, b, "ls ~ | wc -l")).Trim());
        Assert.Equal("/home/agent:", Out(await RunAsync(agent, b, "pwd; echo \"$X:\"")).Replace("\n", "", StringComparison.Ordinal));
        Assert.Equal("secret\n/tmp", Out(await RunAsync(agent, a, "cat ~/a.txt; pwd")).Trim());
        Assert.NotSame(await machines.GetShellAsync(a), await machines.GetShellAsync(b));
    }

    [Fact]
    public async Task S2TheStateBagHoldsOnlyASignedIdAsync()
    {
        var machines = this.Machines();
        var agent = Agent(machines);
        var session = await agent.CreateSessionAsync();
        (await machines.GetShellAsync(session)).Fs.WriteAllText("/home/agent/big.txt", new string('q', 100_000));
        await RunAsync(agent, session, "wc -c < big.txt");

        // The session's JSON holds the id and the framework's chat history, never the machine's files.
        var json = (await agent.SerializeSessionAsync(session)).GetRawText();
        Assert.DoesNotContain("qqqqqqqq", json, StringComparison.Ordinal);
        Assert.True(json.Length < 2000, json);
        var entry = JsonDocument.Parse(json).RootElement.GetProperty("stateBag").GetProperty(TopwaterSessionMachines.StateKey);
        Assert.Equal(JsonValueKind.String, entry.ValueKind);
        Assert.Matches("^[0-9a-f]{32}\\.[0-9a-f]{64}$", entry.GetString());
        Assert.True(new FileInfo(Assert.Single(Directory.EnumerateFiles(this._dir, "*.topwater"))).Length > 100);
    }

    [Fact]
    public async Task S3SerializeDiscardDeserializeBringsTheMachineBackAsync()
    {
        var source = new MemorySource(new Dictionary<string, object?> { ["a.md"] = "original", ["b.md"] = "live" });
        Func<Shell, CancellationToken, Task> configure = (shell, ct) => shell.MountAsync("/mnt/docs", source, MountMode.Staged, ct);
        var first = this.Machines(configure);
        var agent = Agent(first);
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "mkdir ~/w; echo kept > ~/w/f; cd ~/w; export E=exported; V=plain; echo changed > /mnt/docs/a.md");
        (await first.GetShellAsync(session)).Fs.SetLabel("/home/agent/w/f", DataLabel.Private);
        await first.SaveAsync(session);
        var json = (await agent.SerializeSessionAsync(session)).GetRawText();

        // A new process: new machines over the same directory, a new agent, the session from its JSON.
        var second = this.Machines(configure);
        var fresh = Agent(second);
        var restored = await fresh.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>(json));
        Assert.Equal("kept\n/home/agent/w\nexported plain", Out(await RunAsync(fresh, restored, "cat f; pwd; echo $E $V")));
        Assert.Contains("echo changed", Out(await RunAsync(fresh, restored, "history")), StringComparison.Ordinal);
        var shell = await second.GetShellAsync(restored);
        Assert.Equal(DataLabel.Private, shell.Fs.GetLabel("/home/agent/w/f"));

        // The mount is attached again from the template: its live file reads through, the staged change is pending again.
        Assert.Equal("live", Out(await RunAsync(fresh, restored, "cat /mnt/docs/b.md")).Trim());
        Assert.Equal("changed", Out(await RunAsync(fresh, restored, "cat /mnt/docs/a.md")).Trim());
        Assert.Single(shell.PendingChanges("/mnt/docs"));
        Assert.Equal("original", System.Text.Encoding.UTF8.GetString(await source.ReadAsync("/a.md", 1000, default)));
        Assert.Equal(0, this.Warnings);
    }

    [Fact]
    public async Task S4AWorkflowRestoredFromACheckpointResumesWithItsMachineAsync()
    {
        var checkpoints = CheckpointManager.CreateInMemory();
        CheckpointInfo? last = null;
        var agent = Agent(this.Machines());
        var workflow = AgentWorkflowBuilder.BuildSequential([agent]);
        await using (var run = await InProcessExecution.RunStreamingAsync(workflow, new List<ChatMessage> { new(ChatRole.User, "$ echo from-before > ~/note; cd /tmp") }, checkpoints))
        {
            await run.TrySendMessageAsync(new TurnToken(emitEvents: true));
            await foreach (var e in run.WatchStreamAsync())
            {
                last = (e as SuperStepCompletedEvent)?.CompletionInfo?.Checkpoint ?? last;
            }
        }

        Assert.NotNull(last);

        // Another process: new machines, agent and workflow, resumed from the checkpoint, then a second turn.
        var resumedAgent = Agent(this.Machines());
        var resumedWorkflow = AgentWorkflowBuilder.BuildSequential([resumedAgent]);
        var outputs = new List<string>();
        await using (var run = await InProcessExecution.ResumeStreamingAsync(resumedWorkflow, last!, checkpoints))
        {
            await run.TrySendMessageAsync(new List<ChatMessage> { new(ChatRole.User, "$ cat ~/note; pwd") });
            await run.TrySendMessageAsync(new TurnToken(emitEvents: true));
            await foreach (var e in run.WatchStreamAsync())
            {
                if (e is AgentResponseUpdateEvent update)
                {
                    outputs.Add(update.Update.Text);
                }
            }
        }

        Assert.Contains("from-before\n/tmp", string.Concat(outputs), StringComparison.Ordinal);
        Assert.Equal(0, this.Warnings);
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("forged")]
    [InlineData("not-a-string")]
    [InlineData("huge")]
    [InlineData("other-key")]
    public async Task S5ABadIdGivesAFreshMachineAndAWarningAsync(string how)
    {
        var machines = this.Machines();
        var agent = Agent(machines);
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "echo mine > ~/f");
        session.StateBag.TryGetValue(TopwaterSessionMachines.StateKey, out string? value);
        var json = (await agent.SerializeSessionAsync(session)).GetRawText();

        string forged = how switch
        {
            "tampered" => json.Replace(value!, value![..40] + (value[40] == 'a' ? 'b' : 'a') + value[41..], StringComparison.Ordinal),
            "forged" => json.Replace(value!, new string('1', 32) + "." + new string('2', 64), StringComparison.Ordinal),
            "not-a-string" => json.Replace($"\"{value}\"", "{\"id\":[1,2,3]}", StringComparison.Ordinal),
            "huge" => json.Replace(value!, value + new string('a', 1 << 20), StringComparison.Ordinal),
            _ => json,
        };
        var other = how == "other-key"
            ? new TopwaterSessionMachines(new FileShellStore(this._dir), new byte[32], new TopwaterSessionMachinesOptions { Owner = () => this._owner, Logger = this._log })
            : this.Machines();
        var fresh = Agent(other);
        var restored = await fresh.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>(forged));

        Assert.Equal("0", Out(await RunAsync(fresh, restored, "ls ~ | wc -l")).Trim());
        Assert.Equal(1, this.Warnings);
        restored.StateBag.TryGetValue(TopwaterSessionMachines.StateKey, out string? replaced);
        Assert.Matches("^[0-9a-f]{32}\\.[0-9a-f]{64}$", replaced);
        Assert.NotEqual(value![..32], replaced![..32]);

        // The original machine is untouched by the forged session's calls.
        var again = Agent(this.Machines());
        Assert.Equal("mine", Out(await RunAsync(again, await again.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>(json)), "cat ~/f")).Trim());
    }

    [Fact]
    public async Task S5AnotherOwnersSessionLoadsNothingOfTheirsAsync()
    {
        var agent = Agent(this.Machines());
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "echo alice-only > ~/f");
        var json = (await agent.SerializeSessionAsync(session)).GetRawText();

        this._owner = "mallory";
        var fresh = Agent(this.Machines());
        var stolen = await fresh.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>(json));
        Assert.Equal("0", Out(await RunAsync(fresh, stolen, "ls ~ | wc -l")).Trim());
        Assert.Equal(1, this.Warnings);

        // Mallory's writes went to a machine of hers, not over Alice's.
        await RunAsync(fresh, stolen, "echo mallory > ~/f");
        this._owner = "alice";
        var back = Agent(this.Machines());
        Assert.Equal("alice-only", Out(await RunAsync(back, await back.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>(json)), "cat ~/f")).Trim());
    }

    [Fact]
    public async Task S5AMissingStoreEntryGivesAFreshMachineAndAWarningAsync()
    {
        var agent = Agent(this.Machines());
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "echo x > ~/f");
        foreach (var file in Directory.EnumerateFiles(this._dir, "*.topwater"))
        {
            File.Delete(file);
        }

        var fresh = Agent(this.Machines());
        var restored = await RoundTripAsync(agent, session, fresh);
        Assert.Equal("0", Out(await RunAsync(fresh, restored, "ls ~ | wc -l")).Trim());
        Assert.Equal(1, this.Warnings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S5AnOversizedOrCorruptSnapshotIsNotLoadedAsync(bool oversized)
    {
        var options = new TopwaterSessionMachinesOptions { Owner = () => this._owner, Logger = this._log, CreateOptions = () => new ShellOptions { MaxFileSystemBytes = 1 << 20 } };
        var agent = Agent(new TopwaterSessionMachines(this._dir, options));
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "echo x > ~/f");
        var file = Assert.Single(Directory.EnumerateFiles(this._dir, "*.topwater"));
        File.WriteAllBytes(file, oversized ? new byte[ShellSnapshot.MaxArchiveBytes(options.CreateOptions()) + 1] : "not a zip"u8.ToArray());

        var fresh = Agent(new TopwaterSessionMachines(this._dir, options));
        var restored = await RoundTripAsync(agent, session, fresh);
        Assert.Equal("0", Out(await RunAsync(fresh, restored, "ls ~ | wc -l")).Trim());
        Assert.Equal(1, this.Warnings);

        // The bad file is set aside, not overwritten: the fresh machine saved under a new id.
        var bad = Assert.Single(Directory.EnumerateFiles(this._dir, "*.topwater.bad"));
        Assert.Equal(file + ".bad", bad);
        Assert.NotEqual(file, Assert.Single(Directory.EnumerateFiles(this._dir, "*.topwater")));
    }

    [Fact]
    public async Task S5AMachineSavedWithAnotherTemplatesMountsIsSetAsideNotOverwrittenAsync()
    {
        var source = new MemorySource(new Dictionary<string, object?> { ["a.md"] = "x" });
        var agent = Agent(this.Machines((shell, ct) => shell.MountAsync("/mnt/docs", source, MountMode.Staged, ct)));
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "echo kept > ~/f");
        var file = Assert.Single(Directory.EnumerateFiles(this._dir, "*.topwater"));

        // The host moved the mount: the saved machine names a path the template no longer mounts.
        var fresh = Agent(this.Machines((shell, ct) => shell.MountAsync("/mnt/other", source, MountMode.Staged, ct)));
        var restored = await RoundTripAsync(agent, session, fresh);
        Assert.Equal("0", Out(await RunAsync(fresh, restored, "ls ~ | wc -l")).Trim());
        Assert.Equal(1, this.Warnings);
        Assert.True(File.Exists(file + ".bad"));
    }

    /// <summary>
    /// A file store whose reads can be made to fail, and that calls each write twice, as a retrying store might.
    /// </summary>
    private sealed class FlakyStore(string directory) : IShellStore
    {
        private readonly FileShellStore _inner = new(directory);

        public bool FailReads { get; set; }

        public int Writes { get; private set; }

        public ValueTask<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            this.FailReads ? throw new IOException("connection reset") : this._inner.OpenReadAsync(key, cancellationToken);

        public async ValueTask WriteAsync(string key, Func<Stream, CancellationToken, ValueTask> write, CancellationToken cancellationToken)
        {
            this.Writes++;
            await write(new MemoryStream(), cancellationToken);
            await this._inner.WriteAsync(key, write, cancellationToken);
        }

        public ValueTask DeleteAsync(string key, CancellationToken cancellationToken) => this._inner.DeleteAsync(key, cancellationToken);
    }

    [Fact]
    public async Task AStoreThatCannotBeReadFailsTheCallAndOverwritesNothingAsync()
    {
        var store = new FlakyStore(this._dir);
        var key = new byte[32];
        var agent = Agent(new TopwaterSessionMachines(store, key, new TopwaterSessionMachinesOptions { Logger = this._log }));
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "echo kept > ~/f");

        // A retried write (the store called write twice) still saved the whole machine.
        var machines = new TopwaterSessionMachines(store, key, new TopwaterSessionMachinesOptions { Logger = this._log });
        var restored = await RoundTripAsync(agent, session, Agent(machines));
        store.FailReads = true;
        int writes = store.Writes;
        await Assert.ThrowsAsync<IOException>(() => machines.GetShellAsync(restored));
        Assert.Equal(writes, store.Writes);

        store.FailReads = false;
        Assert.Equal("kept", (await machines.GetShellAsync(restored)).Fs.ReadAllText("/home/agent/f").Trim());
        Assert.Equal(0, this.Warnings);
    }

    [Fact]
    public async Task ALiveSessionIsRefusedToAnotherOwnerAsync()
    {
        var machines = this.Machines();
        var agent = Agent(machines);
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "echo alice > ~/f");

        this._owner = "mallory";
        await Assert.ThrowsAsync<InvalidOperationException>(() => machines.GetShellAsync(session));
        Assert.DoesNotContain("alice", await RunAsync(agent, session, "cat ~/f"), StringComparison.Ordinal);

        var nullOwner = new TopwaterSessionMachines(this._dir, new TopwaterSessionMachinesOptions { Owner = () => null! });
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await nullOwner.GetShellAsync(await agent.CreateSessionAsync()));
    }

    [Fact]
    public async Task S6SavedAfterEveryCallAsync()
    {
        var agent = Agent(this.Machines());
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "echo one > ~/f");
        var json = (await agent.SerializeSessionAsync(session)).GetRawText();
        await RunAsync(agent, session, "echo two >> ~/f");

        // No SaveAsync: each call saved the machine, so a copy made from the older JSON sees both calls.
        var fresh = Agent(this.Machines());
        var restored = await fresh.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>(json));
        Assert.Equal("one\ntwo", Out(await RunAsync(fresh, restored, "cat ~/f")));
    }

    [Fact]
    public async Task S6AStoreFailureIsReportedNotSkippedAsync()
    {
        var machines = new TopwaterSessionMachines(new BrokenStore(), new byte[32], new TopwaterSessionMachinesOptions { Logger = this._log });
        var agent = Agent(machines);
        var session = await agent.CreateSessionAsync();

        var text = await RunAsync(agent, session, "echo hi");
        Assert.Contains("hi", text, StringComparison.Ordinal);
        Assert.Contains("could not be saved", text, StringComparison.Ordinal);
        Assert.Contains(this._log.Entries, e => e.Level == LogLevel.Error);
        await Assert.ThrowsAsync<IOException>(() => machines.SaveAsync(session));
    }

    [Fact]
    public async Task ConcurrentCallsOnOneSessionShareOneMachineAndAllSaveAsync()
    {
        var machines = this.Machines();
        var agent = Agent(machines);
        var session = await agent.CreateSessionAsync();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => RunAsync(agent, session, $"echo {i} >> ~/log"))));

        var fresh = Agent(this.Machines());
        var restored = await RoundTripAsync(agent, session, fresh);
        Assert.Equal(Enumerable.Range(0, 20).Select(i => i.ToString()).Order(), Out(await RunAsync(fresh, restored, "cat ~/log")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Order());
        Assert.Single(Directory.EnumerateFiles(this._dir, "*.topwater"));
    }

    [Fact]
    public async Task TheToolRefusesToRunOutsideAnAgentRunAsync()
    {
        var tool = this.Machines().AsAIFunction(requireApproval: false);
        Assert.Null(AIAgent.CurrentRunContext);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await tool.InvokeAsync(new AIFunctionArguments { ["command"] = "echo hi" }));
    }

    [Fact]
    public async Task TheKeyFileIsMadeOnceOwnerOnlyAndCheckedAsync()
    {
        var agent = Agent(this.Machines());
        var session = await agent.CreateSessionAsync();
        await RunAsync(agent, session, "echo x > ~/f");
        var keyFile = Path.Combine(this._dir, TopwaterSessionMachines.KeyFileName);
        var key = File.ReadAllBytes(keyFile);
        Assert.Equal(32, key.Length);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
        }

        _ = this.Machines();
        Assert.Equal(key, File.ReadAllBytes(keyFile));
        File.WriteAllBytes(keyFile, new byte[5]);
        Assert.Contains("32-byte key", Assert.Throws<InvalidOperationException>(() => this.Machines()).Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new TopwaterSessionMachines(new BrokenStore(), new byte[31]));
    }

    [Fact]
    public async Task TheQuickstartAsync()
    {
        IChatClient chatClient = new CommandModel();
        var machinesDirectory = Path.Combine(this._dir, "machines");

        // The docs/session-machines.md quickstart, with a temporary directory and the scripted model's prompts.
        var machines = new TopwaterSessionMachines(machinesDirectory);   // saved machines and their signing key live here
        AIAgent agent = chatClient.AsAIAgent(tools: [machines.AsAIFunction(requireApproval: false)]);

        AgentSession session = await agent.CreateSessionAsync();
        Console.WriteLine(await agent.RunAsync("$ echo hello > notes.txt", session));
        JsonElement saved = await agent.SerializeSessionAsync(session);   // store this wherever you keep sessions

        // Later, maybe in another process: the session comes back with its machine.
        AgentSession resumed = await agent.DeserializeSessionAsync(saved);
        Console.WriteLine(await agent.RunAsync("$ cat notes.txt", resumed));
        // End of the quickstart.

        Assert.Equal("hello", Out((await agent.RunAsync("$ cat notes.txt", resumed)).Text).Trim());
    }
}
