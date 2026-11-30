// Copyright (c) Grant Miller. Licensed under the MIT License.

// An Agent Framework agent with Agent Skills whose scripts run in a Topwater shell, not on this machine.
//
//   dotnet run --project examples/AgentSkills                      (no key: runs the skill's script once, directly)
//   OPENAI_API_KEY=... dotnet run --project examples/AgentSkills   (an agent picks the skill and runs it)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using Topwater;
using Topwater.Agents;

var shell = new Shell();
shell.Fs.WriteAllText("/home/agent/sales.csv", "region,amount\nnorth,120\nsouth,80\nnorth,45\neast,200\nsouth,15\n");

// The line that matters: the skills' scripts run in the shell, from a read-only copy at /skills/<name>/.
using var skills = new AgentSkillsProvider(
    Path.Combine(AppContext.BaseDirectory, "skills"),
    new TopwaterSkillScriptRunner(shell).RunAsync,
    options: new AgentSkillsProviderOptions { DisableRunSkillScriptApproval = true });

var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
if (string.IsNullOrEmpty(key))
{
    // No model: call the framework's run_skill_script tool the way a model would.
    var context = await skills.InvokingAsync(new AIContextProvider.InvokingContext(new NoModel().AsAIAgent(), null, new AIContext()));
    var runSkillScript = (AIFunction)context.Tools!.Single(t => t.Name == AgentSkillsProvider.RunSkillScriptToolName);
    Console.WriteLine(await runSkillScript.InvokeAsync(new AIFunctionArguments
    {
        ["skillName"] = "csv-stats",
        ["scriptName"] = "scripts/stats.sh",
        ["arguments"] = JsonSerializer.SerializeToElement(new[] { "/home/agent/sales.csv", "amount" }),
    }));
    return 0;
}

IChatClient chatClient = new OpenAIClient(key).GetChatClient(Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5-mini").AsIChatClient();
AIAgent agent = chatClient.AsAIAgent(new ChatClientAgentOptions
{
    ChatOptions = new() { Instructions = "Use your skills. Files are in /home/agent." },
    AIContextProviders = [skills],
});
var question = args.Length > 0 ? string.Join(' ', args) : "What are the row count, total and mean of the amount column in sales.csv?";
Console.WriteLine(await agent.RunAsync(question));
return 0;

/// <summary>
/// A chat client that is never called: the offline path only needs an agent to build the skills' tools.
/// </summary>
internal sealed class NoModel : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
