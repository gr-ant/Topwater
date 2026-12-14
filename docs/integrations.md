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
[web access](web.md#the-tool-description) it names the sites and methods `curl` and `wget` can reach instead. In our
tests this beat both pretending to be an ordinary machine and announcing "this is a simulation". Every adapter lets you
pass your own description; the wording matters, so measure before you change it.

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

### Approving a mount's changes

A [staged mount](mounts.md#modes) keeps the agent's edits in the machine until you apply them. `TopwaterMountChanges`
puts that step in the agent's run as an ordinary Agent Framework approval: the model calls `apply_mount_changes`
when its edits are done, the run ends with a `ToolApprovalRequestContent`, and your user approves or rejects it as
any other approval.

```csharp
var changes = new TopwaterMountChanges(shell);
AIAgent agent = chatClient.AsAIAgent(
    tools: [executor.AsAIFunction(requireApproval: false), changes.AsAIFunction()])
    .AsBuilder().UseToolApproval().Build();

AgentResponse response = await agent.RunAsync("Mark the plan in /mnt/wiki as final and publish it.", session);
List<AIContent> answers = [];
foreach (ToolApprovalRequestContent request in response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>())
{
    MountChangeReview? review = await changes.ReviewAsync(request);   // null: another tool's request
    bool yes = AskYourUser(review?.Text ?? $"Allow {request.ToolCall}?");
    answers.Add(request.CreateResponse(yes, yes ? null : "The user rejected these changes."));
}
response = await agent.RunAsync(new ChatMessage(ChatRole.User, answers), session);
```

- `ReviewAsync` returns the changes approval would apply (`Changes`, contents and the source's notes included) and
  `Text`, a summary to show: the source, the number of changes and bytes, and a line for each of the first 50.
  Names in it stay on one line (new lines, bidirectional overrides and other control characters are escaped) and
  are cut at 200 characters, so a hostile file name can't fake or hide a line.
- **Approval applies exactly what `ReviewAsync` returned.** It records a SHA-256 digest of every change (kind, path,
  target, version and content). On approval the function takes the shell's call lock, compares the pending changes
  with that digest, and only if they match applies them with `ApplyChangesAsync`, still holding the lock, so no
  command can change them in between. If anything changed after the review (the agent, another agent on the same
  shell, a refresh), nothing is applied, the changes stay pending, and the model is told to ask again.
- An approval for a request that was never reviewed applies nothing: call `ReviewAsync` before asking. The digests
  live in memory, in the `TopwaterMountChanges` object (the latest 100), so an approval answered in another process,
  or by a "don't ask again" rule of `UseToolApproval`, also applies nothing.
- A rejection leaves the changes pending. The model gets the framework's rejection with your reason, and the
  function's description tells it not to ask again unless the user says so. `mount --discard` or
  `shell.DiscardChanges` drops them.
- A failure while applying (a conflict with the source, a source error) stops there; the model is told which change
  and the kind of failure, never the source's error text, and the rest stay pending.

One model check, `anthropic/claude-haiku-5.5` through OpenRouter (2026-11-28), one run each way: asked to edit a
wiki page in a staged mount and publish it, it edited with `run_shell` and called `apply_mount_changes` once. Approved,
the change reached the source. Rejected, it said the edit was still staged and that it would not publish again unless
told to, and did not ask again. Two runs show the flow works, not how often it does.

### Running Agent Skills scripts

Agent Framework's `AgentSkillsProvider` hands a skill's scripts to a runner you provide; the one it ships,
`SubprocessScriptRunner`, starts them as processes on the host and is meant for demonstrations.
`TopwaterSkillScriptRunner` (experimental, `TW013`) runs them in a Topwater shell instead:

```csharp
var skills = new AgentSkillsProvider("skills", new TopwaterSkillScriptRunner(shell).RunAsync);
AIAgent agent = chatClient.AsAIAgent(new ChatClientAgentOptions { AIContextProviders = [skills] });
```

The skill's folder is copied read-only to `/skills/<name>/` (bounded, links not followed, copied again only when it
changes), each argument reaches the script as one literal word, and the shell's limits, approvals, labels and audit
trail apply. A `.sh` script runs in Topwater's bash. **Python runs only through a `python3` you register**: the
sandboxed one from `Topwater.Python` ([Python](python.md)), or a host Python in bubblewrap; without one a `.py` script
fails with `python3: command not found` (exit code 127). See [Agent Skills scripts](agent-skills.md) for the setup, the framework's
approvals, and the limits.

### One machine per session

`TopwaterShellExecutor` is bound to one shell. For an agent that serves many sessions, `TopwaterSessionMachines`
(experimental, `TW014`) gives each `AgentSession` its own machine and saves it with the session:

```csharp
var machines = new TopwaterSessionMachines("machines");
AIAgent agent = chatClient.AsAIAgent(tools: [machines.AsAIFunction(requireApproval: false)]);
```

The session's `StateBag` holds only a random machine id signed for its owner; the machine is saved to a store after
every call and loaded again when a serialized session or a workflow checkpoint comes back. An edited or foreign id
gets a fresh machine and a warning, never someone else's. See [Session machines](session-machines.md).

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

The same approver can answer the shell's effect approvals (experimental, `TW005`): `curl` writes under
`WebPolicy.ApprovalMethods`, `RegisterApi` endpoints with `ApprovalMethods`, and destructive MCP tools.
`approver.AsEffectApprover()` turns each into a `ToolApprovalRequestContent` named after the program (or the tool) whose
arguments are `kind`, `program`, `method`, `target`, `headers`, `bodyPreview`, `bodyLength`, `bodyTruncated`,
`bodyDigest`, `commandLine` and `labelReason`:

```csharp
var shell = new Shell(new ShellOptions { EffectApprover = approver.AsEffectApprover() });
```

The approver is awaited inside the running bash call, so it has to answer there (a console prompt, a desktop dialog, a
card your host awaits). Microsoft.Extensions.AI's own approval flow, which returns the request to the caller and takes
the answer in the next request, cannot pause a call that is already running; a bridge to it is not built yet. See
[Approving writes](web.md#approving-writes).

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

A client that cannot start a local process (a hosted agent, or Copilot Studio, which has not been tried yet) reaches the same tool over HTTP from
`Topwater.Mcp.Server`, an ASP.NET Core package that gives each caller its own machine. See
[HTTP MCP server](mcp-server.md).
