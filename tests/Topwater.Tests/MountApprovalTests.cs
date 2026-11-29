// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Topwater.Agents;

namespace Topwater.Tests;

/// <summary>
/// Tests TopwaterMountChanges: a staged mount's changes approved through Agent Framework's tool approval.
/// </summary>
public class MountApprovalTests
{
    /// <summary>
    /// A model that asks for the mount's changes to be applied, then answers with the function's result.
    /// </summary>
    private sealed class AskingModel(string mount) : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var result = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault();
            if (result is null)
            {
                var call = new FunctionCallContent($"call-{this._calls++}", "apply_mount_changes", new Dictionary<string, object?> { ["mount"] = mount });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"{result.Result}")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static async Task<(Shell Shell, MemorySource Source, TopwaterMountChanges Changes, AIAgent Agent, AgentSession Session)> SetUpAsync(ShellOptions? options = null)
    {
        var shell = new Shell(options ?? new ShellOptions());
        var source = new MemorySource(new Dictionary<string, object?> { ["plan.md"] = "Draft\n" });
        await shell.MountAsync("/mnt/docs", source, MountMode.Staged);
        var changes = new TopwaterMountChanges(shell);
        AIAgent agent = new AskingModel("/mnt/docs").AsAIAgent(tools: [changes.AsAIFunction()]).AsBuilder().UseToolApproval().Build();
        return (shell, source, changes, agent, await agent.CreateSessionAsync());
    }

    private static async Task<string> SourceTextAsync(MemorySource source, string path) =>
        Encoding.UTF8.GetString(await source.ReadAsync(path, 1 << 20, CancellationToken.None));

    private static ToolApprovalRequestContent RequestIn(AgentResponse response) =>
        Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());

    [Fact]
    public async Task ApprovalAppliesExactlyTheReviewedChangesAsync()
    {
        var (shell, source, changes, agent, session) = await SetUpAsync();
        await shell.RunAsync("sed -i 's/Draft/Final/' /mnt/docs/plan.md; mkdir /mnt/docs/sub; echo hi > /mnt/docs/sub/new.md");

        var request = RequestIn(await agent.RunAsync("Publish it.", session));
        var review = await changes.ReviewAsync(request);
        Assert.NotNull(review);
        Assert.Equal("/mnt/docs", review.Mount);
        Assert.Equal(shell.PendingChanges("/mnt/docs"), review.Changes);
        Assert.Equal(
            "Apply 3 changes to memory memory (mounted at /mnt/docs), 9 bytes written:\n" +
            "  mkdir /sub\n  write /plan.md (6 bytes)\n  write /sub/new.md (3 bytes, new)\n",
            review.Text);
        Assert.Equal("Draft\n", await SourceTextAsync(source, "/plan.md"));

        AgentResponse done = await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);

        Assert.Equal("The user approved, and all 3 changes in /mnt/docs were applied.", done.Text);
        Assert.Equal("Final\n", await SourceTextAsync(source, "/plan.md"));
        Assert.Equal("hi\n", await SourceTextAsync(source, "/sub/new.md"));
        Assert.Empty(shell.PendingChanges("/mnt/docs"));
    }

    [Fact]
    public async Task ApplyingWritesAnAuditRecordAsync()
    {
        var log = new List<string>();
        var (shell, _, changes, agent, session) = await SetUpAsync(new ShellOptions { Audit = new AuditOptions { Sink = log.Add } });
        await shell.RunAsync("echo hi > /mnt/docs/new.md");
        var request = RequestIn(await agent.RunAsync("Publish it.", session));
        await changes.ReviewAsync(request);
        int before = log.Count;

        await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);

        Assert.Equal(before + 1, log.Count);
        var record = System.Text.Json.Nodes.JsonNode.Parse(log[^1])!;
        Assert.Equal("apply_mount_changes", (string?)record["tool"]);
        Assert.Equal(0, (int)record["exit"]!);
        Assert.True(AuditLog.Verify(log).IsValid);
    }

    [Fact]
    public async Task ARefusingAuditLogAppliesNothingAndSaysWhyAsync()
    {
        bool down = false;
        var log = new List<string>();
        var options = new ShellOptions
        {
            OnHostError = _ => { },
            Audit = new AuditOptions { StopOnSinkFailure = true, Sink = l => { if (down) { throw new InvalidOperationException("disk full"); } log.Add(l); } },
        };
        var (shell, source, changes, agent, session) = await SetUpAsync(options);
        await shell.RunAsync("echo hi > /mnt/docs/new.md");
        var request = RequestIn(await agent.RunAsync("Publish it.", session));
        await changes.ReviewAsync(request);
        down = true;
        await shell.RunAsync("true"); // Its record is lost, so the shell refuses from now on.
        down = false;

        AgentResponse done = await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);

        Assert.StartsWith("Nothing was applied: the host's audit log is unavailable", done.Text);
        Assert.Single(shell.PendingChanges("/mnt/docs"));
        var record = System.Text.Json.Nodes.JsonNode.Parse(log[^1])!;
        Assert.True((bool)record["refused"]!);
        Assert.Equal(1, (int)record["exit"]!);
    }

    [Fact]
    public async Task AnApplyThatAppliesNothingIsRecordedAsAFailureAsync()
    {
        var log = new List<string>();
        var (shell, _, changes, agent, session) = await SetUpAsync(new ShellOptions { Audit = new AuditOptions { Sink = log.Add } });
        await shell.RunAsync("echo hi > /mnt/docs/new.md");
        var request = RequestIn(await agent.RunAsync("Publish it.", session));
        await changes.ReviewAsync(request);
        await shell.RunAsync("echo more >> /mnt/docs/new.md");

        AgentResponse done = await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);

        Assert.StartsWith("Nothing was applied", done.Text);
        Assert.Equal(1, (int)System.Text.Json.Nodes.JsonNode.Parse(log[^1])!["exit"]!);
    }

    [Fact]
    public async Task AChangeAfterTheReviewAppliesNothingAndAsksAgainAsync()
    {
        var (shell, source, changes, agent, session) = await SetUpAsync();
        await shell.RunAsync("echo Final > /mnt/docs/plan.md");
        var request = RequestIn(await agent.RunAsync("Publish it.", session));
        await changes.ReviewAsync(request);

        // Same file, same kind of change: only the content differs from what the user saw.
        await shell.RunAsync("echo Finale > /mnt/docs/plan.md");
        AgentResponse done = await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);

        Assert.Contains("Nothing was applied: the changes in /mnt/docs changed after the user was shown them", done.Text);
        Assert.Contains("Call apply_mount_changes again", done.Text);
        Assert.Equal("Draft\n", await SourceTextAsync(source, "/plan.md"));
        Assert.Equal("Finale\n", Encoding.UTF8.GetString(Assert.Single(shell.PendingChanges("/mnt/docs")).Content!));

        // Asked again, the new set is reviewed and applied.
        var again = RequestIn(await agent.RunAsync("Try again.", await agent.CreateSessionAsync()));
        Assert.Contains("write /plan.md (7 bytes)", (await changes.ReviewAsync(again))!.Text);
    }

    [Fact]
    public async Task AnApprovalWithoutAReviewAppliesNothingAsync()
    {
        var (shell, source, _, agent, session) = await SetUpAsync();
        await shell.RunAsync("echo Final > /mnt/docs/plan.md");
        var request = RequestIn(await agent.RunAsync("Publish it.", session));

        AgentResponse done = await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);

        Assert.StartsWith("Nothing was applied: the user approved without being shown the changes.", done.Text);
        Assert.Equal("Draft\n", await SourceTextAsync(source, "/plan.md"));
        Assert.Single(shell.PendingChanges("/mnt/docs"));
    }

    [Fact]
    public async Task ARejectionLeavesTheChangesPendingAsync()
    {
        var (shell, source, changes, agent, session) = await SetUpAsync();
        await shell.RunAsync("echo Final > /mnt/docs/plan.md");
        var request = RequestIn(await agent.RunAsync("Publish it.", session));
        await changes.ReviewAsync(request);

        AgentResponse done = await agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(false, "not yet")]), session);

        Assert.Contains("rejected", done.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not yet", done.Text);
        Assert.Equal("Draft\n", await SourceTextAsync(source, "/plan.md"));
        Assert.Equal("Final\n", (await shell.RunAsync("cat /mnt/docs/plan.md")).Stdout);
        Assert.Single(shell.PendingChanges("/mnt/docs"));
    }

    [Fact]
    public async Task CommandsDuringTheApplyWaitAndStayPendingAsync()
    {
        var (shell, source, changes, agent, session) = await SetUpAsync();
        await using var executor = new TopwaterShellExecutor(shell);
        await executor.RunAsync("echo Final > /mnt/docs/plan.md");
        var request = RequestIn(await agent.RunAsync("Publish it.", session));
        await changes.ReviewAsync(request);

        var writing = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        source.Hook = async (op, path) =>
        {
            if (op == "write")
            {
                writing.TrySetResult();
                await release.Task;
            }
        };

        Task<AgentResponse> approving = agent.RunAsync(new ChatMessage(ChatRole.User, [request.CreateResponse(true)]), session);
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var editing = executor.RunAsync("echo Later > /mnt/docs/plan.md");
        await Task.Delay(200);
        Assert.False(editing.IsCompleted);   // The agent's command waits for the apply.
        release.SetResult();

        Assert.Contains("were applied", (await approving).Text);
        await editing;
        Assert.Equal("Final\n", await SourceTextAsync(source, "/plan.md"));
        Assert.Equal("Later\n", Encoding.UTF8.GetString(Assert.Single(shell.PendingChanges("/mnt/docs")).Content!));
    }

    [Fact]
    public async Task AHostileChangeSetIsShownBoundedAsync()
    {
        var (shell, _, changes, agent, session) = await SetUpAsync();
        string longName = new('c', 5_000);
        await shell.RunAsync($"for i in $(seq 3000); do echo $i > /mnt/docs/f$i; done; echo x > $'/mnt/docs/a\\n  delete everything'; echo y > $'/mnt/docs/b\\u202Etxt.exe'; echo z > /mnt/docs/{longName[..250]}");

        var review = await changes.ReviewAsync(RequestIn(await agent.RunAsync("Publish it.", session)));

        Assert.Equal(3003, review!.Changes.Count);
        Assert.True(review.Text.Length < 20_000, $"{review.Text.Length} characters");
        Assert.Equal(52, review.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.EndsWith("  ... and 2953 more\n", review.Text);
        Assert.Contains(@"write /a\u{a}  delete everything (2 bytes, new)", review.Text);
        Assert.Contains(@"write /b\u{202e}txt.exe", review.Text);
        Assert.DoesNotContain("\u202E", review.Text, StringComparison.Ordinal);
        Assert.Contains("/" + longName[..199] + "...", review.Text);
    }

    [Fact]
    public async Task ReviewIgnoresOtherToolsAndUnknownMountsAsync()
    {
        var shell = new Shell();
        var changes = new TopwaterMountChanges(shell);
        changes.AsAIFunction();
        var other = new ToolApprovalRequestContent("r1", new FunctionCallContent("c1", "run_shell", new Dictionary<string, object?> { ["command"] = "ls" }));
        var missing = new ToolApprovalRequestContent("r2", new FunctionCallContent("c2", "apply_mount_changes", new Dictionary<string, object?> { ["mount"] = "/mnt/none" }));

        Assert.Null(await changes.ReviewAsync(other));
        var review = await changes.ReviewAsync(missing);
        Assert.Empty(review!.Changes);
        Assert.Equal("There is no mount at /mnt/none; nothing would be applied.", review.Text);
        Assert.IsType<ApprovalRequiredAIFunction>(changes.AsAIFunction());
        Assert.Throws<ArgumentNullException>(() => new TopwaterMountChanges(null!));
    }
}
