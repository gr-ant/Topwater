# Topwater, just-bash, Mirage and containers compared

There are three common ways to give an AI agent a shell: simulate one inside your application, run a real one in a
container, or run a real one in a virtual machine. This page explains when each fits, including when Topwater is the wrong
choice.

We make Topwater, so read this with that in mind. What it says about the others comes from
[just-bash's README](https://github.com/vercel-labs/just-bash/blob/main/packages/just-bash/README.md) and
[Mirage's README](https://github.com/strukto-ai/mirage) and [documentation](https://docs.mirage.strukto.ai), read on 13
December 2026; we have not tested them side by side. All of them change quickly, so check the current documentation
before you decide.

## The short answer

- **Your agent is written in .NET:** Topwater. It runs inside your application and plugs into Microsoft Agent Framework,
  Semantic Kernel and Microsoft.Extensions.AI.
- **Your agent is written in TypeScript:** start with [just-bash](https://github.com/vercel-labs/just-bash). It is
  TypeScript first. Topwater's TypeScript package still gets fixes, but no new features.
- **Your agent is written in Python, or mostly works across services such as Slack, Gmail and S3:** start with
  [Mirage](https://github.com/strukto-ai/mirage), which connects far more of them than Topwater does.
- **Your agent must build and run real software:** use a container or a virtual machine. A simulated shell can't run `npm
  install`, a compiler or a program you download by itself.
- **You run code from people you don't trust, next to other customers' data:** use a virtual machine, or a container hardened
  for that purpose. A simulation runs inside your process.

## Simulated shells and real ones

| | Simulated shell (Topwater, just-bash, Mirage) | Container or virtual machine |
|---|---|---|
| Where it runs | Inside your application | A separate machine or container that you run or rent |
| Starting one | Creating an object | Starting a container or virtual machine |
| Programs | A fixed set, rewritten to behave like the originals | Any program for that operating system |
| Accuracy | Close to the real tools, with differences | The real tools |
| Your functions as commands | Called directly in your process | Need a network call or a program inside the container |
| Isolation | The interpreter, inside your process | The operating system or a hypervisor |
| Running cost | Your application's own memory and processor time | Infrastructure for each running sandbox |

## Topwater, just-bash and Mirage

All three interpret bash themselves instead of starting a real one, run inside your application, limit what a script can
use, and can let an agent run Python. All three are early: Topwater is a preview, just-bash a beta, and Mirage calls itself
experimental. They differ in what they are built around.

- **Topwater** is built around .NET applications: your C# methods become commands, and people review changes before they are
  applied.
- **just-bash** is built around TypeScript applications, with a compact shell over a choice of filesystems.
- **Mirage** is built around services: dozens of them appear as folders, and a command can be sent on to a real machine.

| | Topwater | just-bash | Mirage |
|---|---|---|---|
| Use it from | C#. Python and TypeScript packages get fixes but no new features | TypeScript | Python and TypeScript |
| .NET library | Yes | Not listed | Not listed |
| License | MIT | Apache 2.0 | Apache 2.0 |
| Between tool calls | Files, variables and the working directory carry over | Files carry over; variables and the working directory reset | Files, variables and the working directory carry over |
| Services as folders | OneDrive and SharePoint (.NET, experimental), or [a source you write](../mounts.md) | Not mentioned | Dozens, such as S3, Google Drive, SharePoint, Slack, Gmail, Notion and Postgres |
| Files from your disk | [Read-only, staged for your review, or live](../mounts.md) | An overlay that keeps writes in memory, or direct read and write | A disk folder, mounted as read-only or writable |
| Git | Built in, for local repositories | Not listed | Built in, as one of its virtual command-line tools |
| Python | [CPython in WebAssembly](../python.md) (.NET, experimental) | CPython in WebAssembly, opt-in | Several choices, in process or on a real machine |
| JavaScript | No | Yes, opt-in | Yes |
| Real programs | [Host programs you register](../programs.md#real-host-programs), or [export to a Docker image](../containers.md) | Offers the same interface as Vercel Sandbox | Sends chosen commands to Docker, E2B, SSH and other machines |
| Snapshots | [Yes, with undo, fork and replay](../snapshots-and-recordings.md) | Not mentioned | Yes, with copies of a workspace |
| Agent libraries | Microsoft Agent Framework, Microsoft.Extensions.AI, Semantic Kernel, and [others](../integrations.md) in Python and TypeScript | AI SDK, through `bash-tool` | OpenAI Agents, LangChain, Claude Agent SDK, Pydantic AI, Vercel AI SDK, Mastra and others |

"Not listed" and "not mentioned" mean we didn't find it in the documentation named above. The feature may exist elsewhere.

Topwater can also [mount a folder from a Mirage server](../connectors/mirage.md). That connector is experimental and has not
been tried with a real service yet. If services are the main reason you want a shell, use Mirage directly.

For .NET there is also [AgentSandbox](https://www.nuget.org/packages/AgentSandbox.Core/), another in-memory filesystem and
shell. We have not tested it, so we don't compare it here.

## How close is the simulation?

Topwater's behaviour is checked against about 2,000 cases recorded from bash and the GNU tools on Ubuntu 24.04. That covers
what agents commonly do, not everything a real machine does: [the machine](../machine.md#not-supported) lists the known
differences.

In [our own benchmark](https://github.com/gr-ant/Topwater/blob/main/benchmarks/RESULTS.md), three models solved 108 of 108
runs of 36 everyday tasks with Topwater, and the same number with real bash in Docker. On 12 harder shell tasks, run
twice, Topwater solved 69 of 72 and Docker solved 72 of 72, and Topwater used about twice the tokens. We wrote the tasks
ourselves and the samples are small, so treat the numbers as a guide. just-bash and Mirage were not part of that benchmark.

## Using both

You don't have to choose once. An agent can do its reading, searching and file work in a simulated shell, and move to a real
container only when a task needs real programs. Topwater can [export a machine as a Docker image](../containers.md) with its
files and working directory in place. What the agent wrote goes with it, so give that image the same limits you would give
the agent.

To try the simulated shell first, open [the one in your browser](https://tpwtr.com/shell/) or follow
[Give a .NET agent a bash tool](bash-tool-for-dotnet-agents.md).
