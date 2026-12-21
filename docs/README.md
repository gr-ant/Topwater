# Topwater documentation

Start with the [README](../README.md) for the quickstart. These pages are the reference, also at [tpwtr.com/docs](https://tpwtr.com/docs/). Samples are C#; the
[Python](../python/README.md) and [TypeScript](../typescript/README.md) pages show the same calls in their own names
and say where each implementation differs.

| Page | What is in it |
|---|---|
| [Give a .NET agent a bash tool](guides/bash-tool-for-dotnet-agents.md) | From an empty project to an agent with a shell and your own commands |
| [Topwater, just-bash, Mirage and containers](guides/compare.md) | Which way of giving an agent a shell fits, and when Topwater doesn't |
| [The machine](machine.md) | The shell language, the built-in programs, `git`, files and permissions, documents, what is not there |
| [Your programs](programs.md) | Your functions, JSON Schema tools, MCP servers, authenticated HTTP APIs and real host programs as commands |
| [Web access](web.md) | `curl` and `wget` to the sites you allow: the policy, the guarantees, recordings |
| [Mounted sources](mounts.md) | Outside files as a folder: modes, change sets, writing a source, safety |
| [Information-flow labels](labels.md) | Where data came from decides where it may go (.NET, experimental): sources, sinks, the call floor, the session label, and what labels can't see |
| [Connectors](connectors/README.md) | OneDrive and SharePoint through Microsoft Graph, with its [Purview sensitivity labels](connectors/purview-labels.md), and a Mirage server's folders ([mirage.md](connectors/mirage.md), not tried with a real service yet) (.NET) |
| [A web page as files](browser.md) | A live page in a real browser, mounted like a device under `/sys` (.NET): the tree, actions, safety |
| [SQLite in the machine](sqlite.md) | `sqlite3` on database files in the machine (.NET, `Topwater.Sqlite`; TypeScript, `topwater/sqlite`): what works, what is refused, limits |
| [Connect to a model](integrations.md) | The tool definition, and the adapters for agent frameworks |
| [Agents in a file](agents.md) | An agent's model, machine, tools and rules in one YAML file, and the engine that runs it (TypeScript, new) |
| [Accounts on tpwtr.com](accounts.md) | What the site stores, how secrets are protected, limits |
| [Agent Skills scripts](agent-skills.md) | A skill's scripts run in the shell through Agent Framework's `AgentSkillsProvider` (.NET, experimental) |
| [Python](python.md) | `python3`: real CPython in WebAssembly over the machine's files, no host access or network (.NET, `Topwater.Python`, experimental) |
| [PowerShell](powershell.md) | `pwsh`: a subset of PowerShell over the machine's files and programs (.NET, `Topwater.PowerShell`, experimental); the reasoning is in the [design notes](design/powershell.md) |
| [Session machines](session-machines.md) | One machine per Agent Framework session, saved with the session and its workflow checkpoints (.NET, experimental) |
| [Command line and MCP server](cli.md) | The `topwater` command: install, commands, options, MCP clients |
| [HTTP MCP server](mcp-server.md) | `Topwater.Mcp.Server`: one machine per caller over HTTP, for hosted agents (Copilot Studio not tried yet) |
| [Snapshots and recordings](snapshots-and-recordings.md) | Undo, fork, save and load; deterministic runs; record and replay; the `.topwater` file |
| [Containers](containers.md) | A machine as a Docker image, and a container as a machine |
| [Limits and safety](limits.md) | What is simulated, what is real, and every limit |
| [Audit trail](audit.md) | A tamper-evident record of every call: who, what, requests, approvals, label violations (.NET, experimental) |
| [Output overflow](output-overflow.md) | Output the tool cuts, saved in full to a capped ring of files in the machine (.NET, experimental) |
| [Telemetry](telemetry.md) | Spans and metrics for every call, through `System.Diagnostics` (.NET); the host-only error callback |

Elsewhere in the repository:

| Page | What is in it |
|---|---|
| [python/README.md](../python/README.md) | The Python package and its agent framework adapters |
| [typescript/README.md](../typescript/README.md) | The TypeScript package, its adapters and the browser build |
| [spec/README.md](../spec/README.md) | The command spec: every command, option, help text and message, as JSON |
| [spec/agent](../spec/agent/README.md) | The agent file: its JSON Schema, the engine's rules and the cases every engine has to pass |
| [spec/topwater-file](../spec/topwater-file/README.md) | JSON Schemas for the `.topwater` file |
| [tests/corpus](../tests/corpus/README.md) | The cases recorded from real bash that all three implementations run |
| [tests/web](../tests/web/README.md) | The `curl` and `wget` cases recorded from the real programs |
| [docs/architecture.md](architecture.md) | The source layout: how the three implementations mirror each other |
| [docs/releasing.md](releasing.md) | How a release is made: the release commit, the tag, the workflow, and what to do when a publish fails |
| [CHANGELOG.md](../CHANGELOG.md) | What changed between releases |
| [ROADMAP.md](../ROADMAP.md) | What is parked on branches, and ideas not started |
| [AGENTS.md](../AGENTS.md) | Rules for contributors, human or AI |
