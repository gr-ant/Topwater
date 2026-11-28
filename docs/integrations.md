# Connect to a model

Give the model one tool, using the name, description and input schema that Topwater provides. When the model calls
it, run the command and return the text.

| | Tool definition | Run a call |
|---|---|---|
| **.NET** | `BashTool.Name`, `BashTool.Description`, `BashTool.InputSchemaJson` | `await BashTool.ExecuteAsync(shell, command)` |
| **Python** | `topwater.TOOL_NAME`, `TOOL_DESCRIPTION`, `TOOL_INPUT_SCHEMA` | `await topwater.execute_tool(shell, command)` |
| **TypeScript** | `BashTool.name`, `BashTool.description`, `BashTool.inputSchema` | `await BashTool.execute(shell, command)` |

The tool is named `bash` and takes one string argument, `command`. The text that comes back is stdout, then stderr,
then `[exit code N]` when the command failed, and a note when a [limit](limits.md) cut something off. Use one shell
per conversation; a shell is not safe to share between threads.

If your framework is listed below, an adapter does this wiring for you.

| | Frameworks |
|---|---|
| .NET | [Microsoft Agent Framework](#microsoft-agent-framework), [Microsoft.Extensions.AI](#microsoftextensionsai), [Semantic Kernel](#semantic-kernel), the [OpenAI and Anthropic SDKs](#openai-and-anthropic-sdks) |
| Python | LangChain and LangGraph, LlamaIndex, OpenAI Agents SDK, Claude Agent SDK, Pydantic AI, CrewAI, smolagents, Google ADK: [python/README.md](../python/README.md#agent-frameworks) |
| TypeScript | Vercel AI SDK, OpenAI Agents, LangChain.js and LangGraph.js, Mastra, Claude Agent SDK: [typescript/README.md](../typescript/README.md#agent-frameworks) |
| Any MCP client | [`topwater mcp`](#mcp-clients), no code |

## The tool description

The default description tells the model the truth: it is in a sandboxed shell, git works on local repositories,
Python, the network and package installation are not available, and your programs are live. On a shell with
[web access](web.md#the-tool-description) it names the sites and methods `curl` and `wget` can reach
instead. In testing this beat
both pretending to be an ordinary machine and announcing "this is a simulation". Every adapter lets you pass your
own description; the wording matters, so measure before you change it.

## Microsoft Agent Framework

Agent Framework (`Microsoft.Agents.AI`, the successor to Semantic Kernel agents and AutoGen) has a shell tool of its
own, `Microsoft.Agents.AI.Tools.Shell`, whose commands run through a `ShellExecutor`. The framework's executors run
them on the host or in a Docker container. `Topwater.Agents` adds one that runs them in a Topwater shell, so the
framework's tool, its approvals and its file tools work unchanged and nothing reaches the host:

```csharp
using Microsoft.Agents.AI;
using Topwater;
using Topwater.Agents;

var shell = new Shell();
shell.Fs.WriteAllText("/home/agent/notes.txt", "one\ntwo\n");
await using var executor = new TopwaterShellExecutor(shell);

AIAgent agent = chatClient.AsAIAgent(
    instructions: "You are a helpful assistant.",
    tools: [executor.AsAIFunction(requireApproval: false)]);
AgentSession session = await agent.CreateSessionAsync();
AgentResponse response = await agent.RunAsync("How many lines are in notes.txt?", session);
Console.WriteLine(response.Text);
```

- The tool is the framework's: named `run_shell`, one string parameter `command`, and the result in the framework's
  format (stdout, `stderr: ...`, `exit_code: N`). The description is Topwater's (`BashTool.DescriptionFor`).
- The shell is persistent, like the framework's `ShellMode.Persistent`: the directory, variables and files carry over.
- A [limit](limits.md) ends a command with a result, never an exception: a timeout is exit code 124 with `TimedOut`,
  and the note naming the limit ends `Stderr`. Output past 30,000 characters (stderr: 5,000) is cut and `Truncated`
  is set; pass `maxOutputLength` to change it.
- `requireApproval` defaults to `true`, as in the framework, and then works with `UseToolApproval()`. Approval is the
  framework's safety boundary for its host executor; here the sandbox is, so turn it off unless you want a person to
  see each command anyway.
- `TopwaterFileStore` is an `AgentFileStore` over a directory of the shell (by default the user's home), for
  `FileAccessProvider` and `FileMemoryProvider`. The file tools and the shell see the same files. It runs as the
  shell's user within its disk limit, and refuses a path that leaves its root (symbolic links included) or enters a
  [mount](mounts.md).
- Calls through every executor and file store over the same shell run one at a time, together with the shell's
  `AsAIFunction()` and `BashTool.ExecuteAsync`.
- If you add `ShellEnvironmentProvider`, set `OverrideFamily = ShellFamily.Posix` and your own
  `InstructionsFormatter`: its default text describes the host's operating system, not the shell.

`Topwater.Agents` is experimental (`TW003`) and pinned to exact versions (`Microsoft.Agents.AI.Tools.Shell`
1.28.0-preview.261106.1, `Microsoft.Agents.AI` 1.28.0), because the shell tool is a framework preview.

**Or Topwater's own `bash` tool.** `shell.AsAIFunction()` from `Topwater.AI` (see [below](#microsoftextensionsai))
goes into the same `tools:` list, depends only on Microsoft.Extensions.AI and is not experimental. The agent invokes
it itself; there is no `UseFunctionInvocation` to add. `examples/AgentFrameworkAgent` is a complete agent on OpenAI
with it.

The two did equally well. The seven tasks of `examples/Harness` (`TOOL=bash` or `TOOL=run_shell`), one run each,
through an Agent Framework agent on OpenRouter (2026-11-28):

| Model | `bash` (`AsAIFunction()`) | `run_shell` (`TopwaterShellExecutor`) |
|---|---|---|
| `anthropic/claude-haiku-5.5` | 7/7, 2.3 commands a task | 7/7, 3.6 commands a task |
| `openai/gpt-5.6-luna` | 6/7, 4.1 commands a task | 6/7, 3.4 commands a task |

GPT failed the same task (7, the incident review) with both tools. The number of commands moved both ways; one run
each is too few to say more. Use `run_shell` if you want the framework's tool, approvals
or file tools; `bash` if you want a stable package.

## Claude Agent SDK

The Claude Agent SDK comes with Claude Code's own tools, and its `Bash` runs on the host. Adding a Topwater tool
next to them would leave that door open. `bash_options(shell)` in Python and
`bashOptions(shell)` in TypeScript return options for `query` that close it:

- the only tool is the shell, served by an in-process MCP server, so Claude sees it as `mcp__topwater__bash`;
- Claude Code's built-in tools are off (`tools=[]`), its real `Bash` among them;
- the developer's own Claude Code settings, allow rules and MCP servers stay out of the session
  (`setting_sources=[]` and `strict_mcp_config=True`; `settingSources: []` and `strictMcpConfig: true`).

Examples are in [python/README.md](../python/README.md#agent-frameworks) and
[typescript/README.md](../typescript/README.md#agent-frameworks).

## Microsoft.Extensions.AI

`Topwater.AI` turns a shell into an `AIFunction`, so any `IChatClient` (OpenAI, Azure OpenAI, Ollama, ...) can use it
through the standard function-invocation middleware. It depends only on `Microsoft.Extensions.AI.Abstractions`;
`UseFunctionInvocation` comes from the `Microsoft.Extensions.AI` package.

```csharp
using Microsoft.Extensions.AI;
using Topwater;
using Topwater.AI;

var shell = new Shell();
shell.Fs.WriteAllText("/home/agent/notes.txt", "one\ntwo\n");

IChatClient client = new ChatClientBuilder(innerClient).UseFunctionInvocation().Build();
var options = new ChatOptions { Tools = [shell.AsAIFunction()] };
List<ChatMessage> history = [new(ChatRole.User, "How many lines are in notes.txt?")];

var response = await client.GetResponseAsync(history, options);
history.AddMessages(response);
Console.WriteLine(response.Text);
```

The function is named `bash`, takes one string parameter `command` (the schema in `BashTool.InputSchemaJson`) and
returns the same text as `BashTool.ExecuteAsync`, `[exit code N]` included. `shell.AsAIFunction("...")` replaces the
description. Models may ask for several calls at once: calls through functions made from the same shell run one at a
time, in arrival order. Calling `shell.RunAsync` yourself at the same time is not covered.

The other direction works too: `shell.RegisterTools("crm", functions, approver)` gives the agent your `AIFunction`s
as commands it discovers with `crm --help`, with approval for an `ApprovalRequiredAIFunction`. See
[Microsoft.Extensions.AI functions](programs.md#microsoftextensionsai-functions-net).

### Semantic Kernel

Semantic Kernel (1.4x and later) wraps any `AIFunction` as a kernel function, so the same function is a plugin with no
extra package:

```csharp
using Microsoft.SemanticKernel;
using Topwater.AI;

kernel.Plugins.AddFromFunctions("shell", [shell.AsAIFunction().AsKernelFunction()]);
var settings = new PromptExecutionSettings { FunctionChoiceBehavior = FunctionChoiceBehavior.Auto() };
var answer = await kernel.InvokePromptAsync("How many lines are in notes.txt?", new(settings));
```

The model sees it as `shell-bash` (Semantic Kernel prefixes the plugin name), with the same description and schema.

Tested with Semantic Kernel 1.82. For new agents Microsoft points to [Agent Framework](#microsoft-agent-framework).

### OpenAI and Anthropic SDKs

Both official SDKs give an `IChatClient`, which then takes the function as above:

```csharp
IChatClient openai = new OpenAIClient(key).GetChatClient(model).AsIChatClient();   // package Microsoft.Extensions.AI.OpenAI
IChatClient claude = new AnthropicClient().AsIChatClient(model);                   // package Anthropic
```

If you drive the OpenAI SDK without `IChatClient`, `shell.AsAIFunction().AsOpenAIChatTool()` (or
`AsOpenAIResponseTool()`) gives its tool type; send the tool call's `command` to `BashTool.ExecuteAsync`. Tested with
`OpenAI` 2.15 and `Anthropic` 13.14, against a fake HTTP server.

## MCP clients

Clients that speak MCP (Claude Desktop, Claude Code, Cursor, VS Code, or your own `ModelContextProtocol` client) need no
code: run [`topwater mcp`](cli.md), which serves the same `bash` tool over stdio. `Topwater.Mcp`
is the other direction: it mounts MCP servers inside the shell.

A client that cannot start a local process (Copilot Studio, a hosted agent) reaches the same tool over HTTP from
`Topwater.Mcp.Server`, an ASP.NET Core package that gives each caller its own machine. See
[HTTP MCP server](mcp-server.md).
