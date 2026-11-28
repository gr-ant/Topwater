// Copyright (c) Grant Miller. Licensed under the MIT License.

// A Microsoft Agent Framework agent on a Topwater shell, with its telemetry on: run it under Aspire
// (dotnet run --project examples/AspireAgent/AspireAgent.AppHost) to see the spans in the dashboard, or alone to see
// them in the console. Offline, a scripted client plays the model; with OPENAI_API_KEY set, a real model does.
using System;
using System.Collections.Generic;
using AspireAgent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using OpenAI;
using Topwater;
using Topwater.Agents;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();
using var host = builder.Build();
await host.StartAsync();

// Each task and the command the scripted client runs for it. The last one never ends, so the shell's loop limit stops it.
var tasks = new Dictionary<string, string>
{
    ["Which region sold the most in sales.csv?"] = "awk -F, 'NR > 1 { total[$1] += $2 } END { for (r in total) print total[r], r }' sales.csv | sort -rn",
    ["How many lines does each file in the home directory have?"] = "wc -l *",
    ["Count to infinity."] = "i=0; while true; do i=$((i + 1)); done",
};

var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
IChatClient model = string.IsNullOrEmpty(key)
    ? new ScriptedChatClient(tasks)
    : new OpenAIClient(key).GetChatClient(Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5-mini").AsIChatClient();
Console.WriteLine(string.IsNullOrEmpty(key) ? "model: scripted (offline)" : "model: OpenAI");

var shell = new Shell();
shell.Fs.WriteAllText("/home/agent/sales.csv", "region,amount\nnorth,120\nsouth,80\nnorth,45\neast,200\nsouth,15\n");
shell.Fs.WriteAllText("/home/agent/notes.txt", "call the east office\nsend the q3 report\n");

#pragma warning disable TW003 // Topwater.Agents is experimental
await using var executor = new TopwaterShellExecutor(shell);
#pragma warning restore TW003

// Both layers report: the chat client its model calls and tool calls, the agent its runs.
AIAgent agent = model.AsBuilder().UseOpenTelemetry().Build()
    .AsAIAgent(name: "shell-agent", instructions: "Answer using the run_shell tool. Files are in the home directory.", tools: [executor.AsAIFunction(requireApproval: false)])
    .AsBuilder().UseOpenTelemetry().Build();
AgentSession session = await agent.CreateSessionAsync();

foreach (var task in tasks.Keys)
{
    Console.WriteLine($"> {task}");
    AgentResponse response = await agent.RunAsync(task, session);
    Console.WriteLine(response.Text);
}

// Stopping and disposing the host flushes the telemetry still buffered, before Aspire sees the process end.
await host.StopAsync();
