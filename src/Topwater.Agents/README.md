# Topwater.Agents

Run Microsoft Agent Framework's shell tool and file tools in a [Topwater](https://github.com/gr-ant/Topwater) shell:
an interpreter in your process with its own file system, so no command the model writes starts a process or
touches a file on the host. Experimental (`TW003`) and pinned to exact framework versions
(`Microsoft.Agents.AI.Tools.Shell` 1.28.0-preview.261106.1, `Microsoft.Agents.AI` 1.28.0).

```bash
dotnet add package Topwater.Agents --prerelease
```

```csharp
using Microsoft.Agents.AI;
using Topwater;
using Topwater.Agents;

var shell = new Shell();
await using var executor = new TopwaterShellExecutor(shell);

// the framework's shell tool: named run_shell, result in the framework's format (stdout, "stderr: ...", "exit_code: N")
AIAgent agent = chatClient.AsAIAgent(
    instructions: "You are a helpful assistant.",
    tools: [executor.AsAIFunction(requireApproval: false)]);
Console.WriteLine(await agent.RunAsync("How many lines are in notes.txt?"));
```

- `TopwaterShellExecutor` is a `ShellExecutor`. The shell is persistent (directory, variables and files carry over).
  A command that hits one of the shell's limits comes back as a result: a timeout is exit code 124 with `TimedOut`
  set, and the note naming the limit ends `Stderr`. Output past 30,000 characters is cut and `Truncated` is set.
- `requireApproval` defaults to `true`, as in the framework. Nothing a command does reaches the host, so you can turn
  it off; leave it on if you want a person to see each command anyway (it works with `UseToolApproval()`).
- `TopwaterFileStore` is an `AgentFileStore` over one directory of the shell (by default the user's home), for
  `FileAccessProvider` and `FileMemoryProvider`. It runs as the shell's user, within the shell's disk limit, and
  refuses paths that leave its root or enter a mounted folder.
- `TopwaterMountChanges` lets the model ask for a [staged mount](https://github.com/gr-ant/Topwater/blob/main/docs/mounts.md)'s
  changes to be applied, through the framework's tool approval: `changes.AsAIFunction()` is `apply_mount_changes`,
  and `await changes.ReviewAsync(request)` gives you the changes and a bounded summary to show your user. Approval
  applies exactly the reviewed changes, or nothing if they changed since; rejection leaves them pending.
- `TopwaterSkillScriptRunner` (experimental, `TW013`) runs Agent Skills scripts in the shell: pass its `RunAsync`
  to the framework's `AgentSkillsProvider` (below). The skill's folder is copied read-only to `/skills/<name>/`, and
  the scripts run under the shell's limits, approvals, labels and audit trail. `.sh` runs in Topwater's bash; Python
  runs only through a `python3` you register, otherwise it fails with `command not found` (127).
- `TopwaterSessionMachines` (experimental, `TW014`) gives each `AgentSession` its own machine, saved after every
  call and back after `SerializeSessionAsync`/`DeserializeSessionAsync` or a workflow checkpoint (below). The session
  holds only a signed machine id; the machine goes to a store you own.
- Calls through every executor, file store, `TopwaterMountChanges` and skill script over the same shell run one at a
  time, together with the shell's `AsAIFunction()` and `BashTool.ExecuteAsync`.

One machine per session, saved with it:

```csharp
#pragma warning disable TW014 // experimental
var machines = new TopwaterSessionMachines("machines");   // saved machines and their signing key live here
AIAgent agent = chatClient.AsAIAgent(tools: [machines.AsAIFunction(requireApproval: false)]);

AgentSession session = await agent.CreateSessionAsync();
await agent.RunAsync("Write hello to notes.txt", session);
JsonElement saved = await agent.SerializeSessionAsync(session);         // keep it wherever you keep sessions
AgentSession resumed = await agent.DeserializeSessionAsync(saved);      // later, even in another process
await agent.RunAsync("What is in notes.txt?", resumed);                 // the file is still there
```

See [docs/session-machines.md](https://github.com/gr-ant/Topwater/blob/main/docs/session-machines.md) for owners,
the template (mounts, programs, limits), bad ids and the store.

Agent Skills, with their scripts in the shell:

```csharp
#pragma warning disable TW013 // experimental
var skills = new AgentSkillsProvider("skills", new TopwaterSkillScriptRunner(shell).RunAsync, options: new()
{
    // The framework asks a person before each skill tool by default.
    DisableLoadSkillApproval = true,
    DisableReadSkillResourceApproval = true,
    DisableRunSkillScriptApproval = true,
});
AIAgent agent = chatClient.AsAIAgent(new ChatClientAgentOptions { AIContextProviders = [skills] });
```

See [docs/agent-skills.md](https://github.com/gr-ant/Topwater/blob/main/docs/agent-skills.md) for Python and the details.

If you use `ShellEnvironmentProvider`, set `OverrideFamily = ShellFamily.Posix` and your own `InstructionsFormatter`:
its default text names the host's operating system, not the shell's.

For a plain `bash` tool with Topwater's own result format, `shell.AsAIFunction()` from `Topwater.AI` works in Agent
Framework too. See [docs/integrations.md](https://github.com/gr-ant/Topwater/blob/main/docs/integrations.md#microsoft-agent-framework).
