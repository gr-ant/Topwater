# Agent Skills scripts (.NET, experimental)

`TopwaterSkillScriptRunner` runs Agent Skills scripts in a Topwater shell. It is the script runner Agent Framework's
`AgentSkillsProvider` asks for, so a skill's scripts run in the sandbox instead of as processes on your machine. C#
only, in the `Topwater.Agents` package, experimental (`TW013`).

## Quickstart

```bash
dotnet add package Topwater.Agents --prerelease
```

```csharp
#pragma warning disable TW013 // experimental
using Microsoft.Agents.AI;
using Topwater;
using Topwater.Agents;

var shell = new Shell();
var skills = new AgentSkillsProvider("skills", new TopwaterSkillScriptRunner(shell).RunAsync, options: new()
{
    // The framework asks a person before each skill tool by default; see "Approvals" below.
    DisableLoadSkillApproval = true,
    DisableReadSkillResourceApproval = true,
    DisableRunSkillScriptApproval = true,
});

AIAgent agent = chatClient.AsAIAgent(new ChatClientAgentOptions { AIContextProviders = [skills] });
Console.WriteLine(await agent.RunAsync("Summarise the amount column of sales.csv."));
```

The Topwater part is one argument: `new TopwaterSkillScriptRunner(shell).RunAsync` where you would pass the
framework's `SubprocessScriptRunner.RunAsync`. It works the same through the builder,
`new AgentSkillsProviderBuilder().UseFileSkill("skills").UseFileScriptRunner(runner.RunAsync).Build()`.
`examples/AgentSkills` is a complete program; without `OPENAI_API_KEY` it runs a skill's script once, with no model.

**Approvals.** By default the framework wraps `load_skill`, `read_skill_resource` and `run_skill_script` in an
approval: `RunAsync` then ends with a `ToolApprovalRequestContent` for your user, and nothing has run yet. Keep that
if you want a person to see each call (it works with `UseToolApproval()`), or turn it off as above. The scripts run in
the shell either way; `load_skill` and `read_skill_resource` are the framework's and read the skill's files from the
host, as they do with any runner.

**Python needs a `python3` you register.** A `.sh` script runs in Topwater's bash; a `.py` script runs only if you give
the shell a `python3` command, otherwise it fails as bash would, with `python3: command not found` and exit code 127.
Most public skills' scripts are Python. The `Topwater.Python` package gives the shell one that stays in the sandbox:
real CPython in WebAssembly, over the machine's files, with no host access or network ([Python](python.md)):

```csharp
var shell = new Shell().RegisterPython();   // Topwater.Python (TW018)
var runner = new TopwaterSkillScriptRunner(shell);
```

A skill whose scripts need third-party packages or the network needs a real Python on the host instead, inside
bubblewrap (Linux):

```csharp
shell.RegisterHostCommand("python3", "/usr/bin/python3", new HostCommandOptions
{
    Launcher = HostSandbox.Bubblewrap(network: false),
    SharedDirectories = ["/tmp", TopwaterSkillScriptRunner.SkillsRoot], // so the program sees the skills' copies
    Environment = new Dictionary<string, string> { ["PYTHONDONTWRITEBYTECODE"] = "1" }, // the copies are read-only
});
```

That Python is a host program, under the rules of [host programs](programs.md#real-host-programs): it is your opt-in, and bubblewrap,
not Topwater, is what contains it. Topwater adds its limits, labels, approvals and audit trail around the call; it
is not a Python sandbox. `.js` scripts work the same way with a host `node`. `.ps1` scripts run with the `pwsh` of
`Topwater.PowerShell`, which stays in the sandbox ([PowerShell](powershell.md)), or with a host one. Other kinds of script (`.cs`, `.csx`)
are refused with a message.

## What happens on a call

When the model calls the framework's `run_skill_script` tool:

1. **Arguments.** They must be a JSON array of strings (the schema the framework gives the model). An object, a
   number, a nested array, a `null` item or a string with a NUL character is refused with an `Error: ...` text, and
   nothing runs. At most 1,024 arguments of 65,536 characters in all.
2. **Copy.** The skill's folder is read from the host and copied into the machine as a read-only
   [mount](mounts.md) at `/skills/<name>/`. Symbolic links and devices in the folder are skipped, never followed. The
   copy is bounded: 1,000 files and folders, 16 MiB, 8 levels of folders by default
   (`TopwaterSkillScriptRunnerOptions.MaxEntries`, `MaxBytes`, `MaxDepth`); past a limit the call returns an error
   and runs nothing. The folder is hashed on every call and copied again only when its content changed.
3. **Run.** The script runs as one command of the shell, `bash '/skills/<name>/scripts/x.sh' 'arg' ...` (or
   `python3 ...`), every argument single-quoted, so quotes, `$(...)`, backticks and new lines arrive as literal
   text, never as shell syntax. The working directory is the shell's own (the user's home by default), so a script
   writes its output there, not into its read-only folder.
4. **Result.** The same text as the framework's shell tool: standard output, `stderr: ...` when there is any, and
   `exit_code: N`.

A script can do only what the shell's `bash` tool can do. Everything that applies to a call applies to it:

- the shell's [limits](limits.md) (a timeout is exit code 124);
- [effect approvals](web.md#approving-writes) for web requests, API calls and tools;
- [labels](labels.md): the copy has `TopwaterSkillScriptRunnerOptions.Label`, by default trusted and public (you
  installed the skill). Give an untrusted label to a skill from somewhere you don't trust, so that what it reads
  taints the session;
- the [audit trail](audit.md): one record per script run, with the command line;
- the shell's call lock: scripts, `TopwaterShellExecutor` commands and the file store run one at a time.

The framework's own approval of `run_skill_script` comes before all of this, when it is on (see
[Approvals](#quickstart)).

## Not covered

- Topwater has no Node of its own; it runs only as a host program you register. Python (standard library only) and a
  subset of PowerShell run in the sandbox with `Topwater.Python` and `Topwater.PowerShell`, or as host programs.
- The agent's own shell commands can read `/skills/` too, as any mount.
