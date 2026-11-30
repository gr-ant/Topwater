# Session machines (.NET, experimental)

`TopwaterSessionMachines` gives every Agent Framework `AgentSession` its own Topwater machine and saves it with the
session: serialize the session, deserialize it tomorrow in another process, or restore a workflow from a checkpoint,
and the agent finds its files, working directory, variables and history where it left them. C# only, in the
`Topwater.Agents` package, experimental (`TW014`).

## Quickstart

```bash
dotnet add package Topwater.Agents --prerelease
```

```csharp
#pragma warning disable TW014 // experimental
using System.Text.Json;
using Microsoft.Agents.AI;
using Topwater.Agents;

var machines = new TopwaterSessionMachines("machines");   // saved machines and their signing key live here
AIAgent agent = chatClient.AsAIAgent(tools: [machines.AsAIFunction(requireApproval: false)]);

AgentSession session = await agent.CreateSessionAsync();
Console.WriteLine(await agent.RunAsync("Write hello to notes.txt", session));
JsonElement saved = await agent.SerializeSessionAsync(session);   // store this wherever you keep sessions

// Later, maybe in another process: the session comes back with its machine.
AgentSession resumed = await agent.DeserializeSessionAsync(saved);
Console.WriteLine(await agent.RunAsync("What is in notes.txt?", resumed));
```

The Topwater part is the first two lines: where you would pass `new TopwaterShellExecutor(shell).AsAIFunction()`,
pass `machines.AsAIFunction()`. Nothing else in your agent or session handling changes. The tool is the framework's
shell tool (`run_shell`, the same result text as `TopwaterShellExecutor`), and `requireApproval` defaults to `true` as
there; nothing a command does reaches the host, so you can turn it off. `examples/SessionMachines` is a complete
program that runs offline, with a scripted chat client and no API key.

## What happens

- **First call of a session.** A new machine is made from the template (below). A random 128-bit machine id, with an
  HMAC-SHA256 over the id and the owner, goes into the session's `StateBag` under `topwater.machine`. That string is
  all Topwater adds to the session: the machine itself never goes into the session's JSON, so a session store with
  small items (a Cosmos DB item is at most 2 MB) is fine.
- **Every call.** The command runs in the session's machine, then the machine is saved to the store, so a crash loses
  at most the call in progress. Calls on one session object run one at a time.
- **A session object** keeps its machine in memory for as long as it lives. A deserialized session is a new object:
  its first call checks the id's signature and loads the saved machine.
- **Workflows.** A workflow checkpoint serializes each agent's session, so the id rides along. Restored from a
  checkpoint, in this process or another, the agent's next call loads its machine.
- **Only the latest machine is kept.** The store holds one machine per session, as the last call left it. An older
  copy of the session's JSON, or a workflow restored to an earlier checkpoint than its latest, gets that latest
  machine, not the machine as it was at that point.

## The template

```csharp
var machines = new TopwaterSessionMachines("machines", new TopwaterSessionMachinesOptions
{
    CreateOptions = () => new ShellOptions { MaxFileSystemBytes = 64L << 20 },
    Configure = async (shell, ct) =>
    {
        await shell.MountAsync("/mnt/wiki", wikiSource, MountMode.Staged, ct);
        shell.Fs.WriteAllText("/home/agent/README", "Your files are kept between conversations.\n");
    },
});
```

`CreateOptions` makes each machine's options (limits, user, labels). `Configure` runs on every new shell before its
first call: mount folders, register programs, allow web access, write starting files. A saved machine is put back into
a shell that `Configure` has just set up, so:

- **Live mounts are attached again, not saved.** The mount's own files stay in the source; what the machine had
  staged for it comes back as that mount's pending changes, which only you apply (as with the
  [HTTP MCP server](mcp-server.md)).
- **Starting files** appear only in new machines; a restored machine has its own files.
- **The saved machine is loaded under `CreateOptions`' limits**, never the limits it was saved with, through the same
  checks as any [`.topwater` file](snapshots-and-recordings.md).

If `Configure` mounts folders or registers programs, the tool's description can't see them by default (it is built
from a shell made with `CreateOptions` only). Pass your own:
`machines.AsAIFunction(description: BashTool.DescriptionFor(aShellSetUpTheSameWay))`.

## Owners

```csharp
Owner = () => httpContextAccessor.HttpContext!.User.FindFirst("oid")!.Value,
```

`Owner` returns who the current call is for, from your own context, never from the session. The id's signature
covers the owner, and the store key is derived from both, so a session's JSON taken to another user's call opens a
fresh machine for that user, never the first user's. A live session object kept in memory and brought to another
user's call is refused (`InvalidOperationException`). By default every session has the same owner, which is right
for one user or a single trust domain.

`Owner` is called on every call, and also when you call `GetShellAsync` or `SaveAsync`, so it must give the session's
owner there too (in a background job, say); otherwise the session starts a fresh machine. Returning `null` fails the
call rather than falling back to the shared default owner.

## When an id is bad

The session's JSON is a trust boundary you may not control (a client may hold it, a checkpoint store may be shared).
An id that is edited, made up, signed with another key or for another owner, or not a string at all never loads
anything: the session gets a fresh machine with a new id, and a warning goes to `Logger`. The same happens, with a
warning, when the id is good but the store has nothing under it (never saved, or deleted after `Retention`), or what
it has can't be loaded (corrupt, larger than the limits allow, or attached to mounts the template no longer has):
then the saved machine is set aside, renamed `<key>.topwater.bad` in a `FileShellStore`, and the fresh machine gets a
new id, so it never overwrites the old one. A store that can't be read at all (an I/O error, a timeout) fails the call
instead, and the next call tries again. Nothing of anyone else's is ever loaded.

## The store and the key

`new TopwaterSessionMachines(directory)` stores machines with `FileShellStore`, the store the HTTP MCP server uses:
one owner-only file per machine, written to a temporary file and moved into place, in a directory that others may not
write. Machines unused for 24 hours are deleted, and the oldest go first past 10 GB (checked at most once an hour). The
signing key is made on first use as `session-machines.key` in the same directory (32 random bytes, owner-only); keep
the directory between restarts, or every session starts afresh.

For your own store or key:

```csharp
var machines = new TopwaterSessionMachines(
    new FileShellStore("/var/lib/agent-machines") { Retention = TimeSpan.FromDays(30) },
    key: Convert.FromBase64String(builder.Configuration["MachineKey"]!));   // at least 32 bytes, the same on every host
```

`IShellStore` is three methods (open, write, delete) for a database or blob store of your own. Write access to the
store is write access to every session's machine and to its staged mount changes, which you may later apply under a
user's credentials: only your server should hold it. Anyone who can read the store, or the key file next to it, can
read every machine and sign ids.

## Failures

- **A failed save** (including a store timeout) is logged as an error to `Logger`, and the call's result ends with a
  line telling the model the machine could not be saved. Set `Logger`: without one, only the model hears of it.
  `SaveAsync(session)` saves on demand and throws the store's exception.
- **Outside an agent run** the tool has no session to find, and throws `InvalidOperationException`. It finds the
  session through the framework's `AIAgent.CurrentRunContext`, which `ChatClientAgent` and workflow agents set for
  every run.
- **Two copies of one session** deserialized side by side each get their own machine; the one saved last wins.
- **Calling back into the same session** from a registered program or from `Configure` waits forever: calls on one
  session run one at a time.

## Reaching a machine yourself

`await machines.GetShellAsync(session)` returns the session's shell, made or loaded as its first call would, so you
can put files in before the agent starts or read what it left. Your changes are saved with the next call, or call
`SaveAsync(session)`.

## Not included

Saving live mounts' contents, putting the machine inline in the session's JSON, and sharing one machine between
sessions are not offered. `TopwaterFileStore` and `TopwaterSkillScriptRunner` take one shell; for those, get the
session's shell with `GetShellAsync`.
