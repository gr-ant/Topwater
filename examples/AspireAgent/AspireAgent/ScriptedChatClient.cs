// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace AspireAgent;

/// <summary>
/// Stands in for a model, so the sample runs offline: for a task it knows it calls the tool once with that task's command,
/// then answers with what the command printed.
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private static readonly ChatClientMetadata s_metadata = new("scripted", defaultModelId: "scripted");
    private readonly IReadOnlyDictionary<string, string> _commands;
    private int _calls;

    public ScriptedChatClient(IReadOnlyDictionary<string, string> commands)
    {
        this._commands = commands;
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = messages.ToList();
        var result = history[^1].Contents.OfType<FunctionResultContent>().FirstOrDefault();
        ChatMessage reply;
        if (result is not null)
        {
            reply = new ChatMessage(ChatRole.Assistant, $"The shell answered:\n{result.Result}");
        }
        else
        {
            var task = history.Last(m => m.Role == ChatRole.User).Text;
            var tool = options?.Tools?.FirstOrDefault()?.Name ?? "run_shell";
            var arguments = new Dictionary<string, object?> { ["command"] = this._commands.GetValueOrDefault(task, "echo 'no script for this task'") };
            reply = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call_{Interlocked.Increment(ref this._calls)}", tool, arguments)]);
        }

        return Task.FromResult(new ChatResponse(reply) { ModelId = "scripted" });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await this.GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(ChatClientMetadata) ? s_metadata
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }
}
