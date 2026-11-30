// Copyright (c) Grant Miller. Licensed under the MIT License.

// One Topwater machine per Agent Framework session, saved with the session. Runs offline: a scripted chat client stands
// in for the model, so there is no API key and no model call. Put your own IChatClient where ScriptedModel is.
//
//   dotnet run --project examples/SessionMachines
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Topwater.Agents;

var directory = Path.Combine(Path.GetTempPath(), "topwater-session-machines-example");

// The two lines that matter: a machine per session, saved in a directory, and the shell tool over them.
var machines = new TopwaterSessionMachines(directory);
AIAgent agent = new ScriptedModel().AsAIAgent(tools: [machines.AsAIFunction(requireApproval: false)]);

// Two users' sessions on the same agent each get their own machine.
AgentSession alice = await agent.CreateSessionAsync();
AgentSession bob = await agent.CreateSessionAsync();
Console.WriteLine(await agent.RunAsync("$ echo 'draft one' > notes.txt && cd /tmp && export STAGE=review", alice));
Console.WriteLine(await agent.RunAsync("$ echo \"files in bob's home: $(ls ~ | wc -l)\"", bob));

// Save Alice's session wherever you keep sessions: it holds a signed machine id, not the machine.
string saved = (await agent.SerializeSessionAsync(alice)).GetRawText();
Console.WriteLine($"session JSON: {saved.Length} characters");

// Later, maybe in another process: a new agent, the session from its JSON, and the machine is back.
var restartedMachines = new TopwaterSessionMachines(directory);
AIAgent restarted = new ScriptedModel().AsAIAgent(tools: [restartedMachines.AsAIFunction(requireApproval: false)]);
AgentSession resumed = await restarted.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>(saved));
Console.WriteLine(await restarted.RunAsync("$ cat ~/notes.txt; pwd; echo $STAGE", resumed));
return 0;

/// <summary>
/// Stands in for a model: runs the command after "$ " in the user's message with the shell tool, then answers with the
/// tool's result.
/// </summary>
internal sealed class ScriptedModel : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var last = messages.Last();
        if (last.Contents.OfType<FunctionResultContent>().LastOrDefault() is { } result)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"{result.Result}")));
        }

        var call = new FunctionCallContent(Guid.NewGuid().ToString("N"), "run_shell", new Dictionary<string, object?> { ["command"] = last.Text[2..] });
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call])));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
