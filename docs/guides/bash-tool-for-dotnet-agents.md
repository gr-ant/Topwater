# Give a .NET agent a bash tool

Models already know how to use a shell. Give an agent one `bash` tool and it can search files, transform data and chain your
own functions together, without a separate tool definition for each step. The hard part is safety: a tool that starts
`/bin/bash` on your server gives the model your server.

This guide adds a `bash` tool to a .NET agent with Topwater. The shell is simulated: commands are interpreted inside your
process, over files held in memory. There is no container to run and no real shell behind it.

## 1. Create the shell

```bash
dotnet add package Topwater --prerelease
dotnet add package Topwater.AI --prerelease
```

Topwater runs on .NET 8 and later and is in preview, so its API may still change.

```csharp
using Topwater;
using Topwater.AI;

var shell = new Shell();
shell.Fs.WriteAllText("/home/agent/sales.csv", "region,amount\nnorth,120\nsouth,80\nnorth,45\neast,200\n");
```

Use one `Shell` per conversation. Files, variables and the working directory carry over from one tool call to the next.

## 2. Give it to your agent

`shell.AsAIFunction()` returns a standard `AIFunction` from Microsoft.Extensions.AI, so the same line works in the common .NET
agent libraries.

**Microsoft Agent Framework**

```csharp
AIAgent agent = chatClient.AsAIAgent(
    instructions: "Answer using the bash tool. Files are in the home directory.",
    tools: [shell.AsAIFunction()]);

Console.WriteLine(await agent.RunAsync("Which region sold the most?"));
```

**Semantic Kernel**

```csharp
kernel.Plugins.AddFromFunctions("shell", [shell.AsAIFunction().AsKernelFunction()]);
```

**Any `IChatClient`** (OpenAI, Azure OpenAI, Anthropic, Ollama)

```csharp
IChatClient client = new ChatClientBuilder(innerClient).UseFunctionInvocation().Build();
var options = new ChatOptions { Tools = [shell.AsAIFunction()] };
```

To answer the question above, a model might run:

```console
$ awk -F, 'NR > 1 { t[$1] += $2 } END { for (r in t) print r, t[r] }' sales.csv | sort -k2 -nr
east 200
north 165
south 80
```

[Connect to a model](../integrations.md) has complete samples for each library, including Agent Framework's own shell tool.

## 3. Turn your code into commands

Register a class, and its methods become programs the agent can find, read the help for, and pipe:

```csharp
shell.Register(new Tools());

public record Order(int Id, string Customer, string Status);

public class Tools
{
    private static readonly Order[] s_all =
        [new(1, "Acme", "open"), new(2, "Globex", "shipped"), new(3, "Acme", "open")];

    [Command("orders", Description = "List orders")]
    public IEnumerable<Order> Orders(string? status = null) =>
        s_all.Where(o => status is null || o.Status == status);
}
```

```console
$ orders --status open | jq length
2
```

Your methods are real code. They run with your application's permissions, so register only what you would let the agent do.
MCP servers, HTTP APIs and real host programs can be added the same way: see [Your programs](../programs.md).

## 4. Know what the agent can and can't do

| The agent tries | What happens |
|---|---|
| `grep`, `sed`, `awk`, `jq`, `git`, `tar` and about 140 other commands | They work on the files in the machine ([the full list](../machine.md#built-in-programs)) |
| Reading your server's files or starting a process | There is nothing there: the files and processes are simulated |
| `curl https://example.com` | `Could not resolve host`, until you [allow the site](../web.md) |
| `python3`, `node` | `command not found`. A sandboxed [`python3`](../python.md) is a separate package |
| A loop that never ends, or a huge file | Stopped by a [limit](../limits.md), and the model is told which one |

The sandbox is an interpreter inside your process, not a virtual machine. It keeps the shell's commands away from your
server, but a bug in the interpreter would be a bug in your process. If you serve customers who must be fully isolated from
each other, run one process or container per customer as well. [Limits and safety](../limits.md) describes what is
simulated and what is real.

## Where to go next

- [Compare Topwater with just-bash, Mirage and containers](compare.md)
- [SharePoint and OneDrive files as a folder](../connectors/graph.md), with changes you approve first
- [Save a machine with each Agent Framework session](../session-machines.md)
- [Serve machines over HTTP as an MCP server](../mcp-server.md)
