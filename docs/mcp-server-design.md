# HTTP MCP server: design

`Topwater.Mcp.Server` serves Topwater machines to MCP clients over Streamable HTTP, so a client that cannot start a
local process (Copilot Studio, a hosted agent, a team's shared endpoint) can still give its model a sandboxed `bash`
tool. This note is the design for batch 3A of decision 047 (row 2D). It reuses what the
stdio server in the CLI already does (`src/Topwater.Cli/McpServerCommand.cs`, `Machine.cs`) and changes what HTTP and
many users in one process make necessary. The [Review](#review) at the end attacks the design and records what changed
because of it; the [open questions](#open-questions-for-the-board) carry the board's answers and the changes it
asked for.

**Status: built in 3A** (see [mcp-server.md](mcp-server.md) for the package as it is). Where the build differs from
the body below, the build wins:

- Handles (`ConversationMachines`, the `machine` argument, `MaxMachinesPerPrincipal`) are cut, as the board decided.
- Admission counts every machine at its limits (2 × (`MaxFileSystemBytes` + `MaxStringBytes`)), not at what it holds
  now. With the body's rule the 1 GB memory test admitted all 16 hostile users, and once they filled their machines
  calls failed with `OutOfMemoryException`; with this rule 6 fit and none does. Concurrency uses the same count.
- `CallReserveBytes` is 224 MB, measured (worst rise 148 MB, plus 50%; 25% ran out of memory once).
- Retention is 24 hours. `StoreRetention` and `StoreMaxBytes` are `FileShellStore.Retention` and `MaxBytes`.
- R7: there is no `OnError`; host and store failures go to the machine's `ShellOptions.OnHostError`, or to the log.
- R8: no async snapshot API in core; the server buffers and runs the synchronous `Save` and `Load` on the thread pool.
  At most two saved machines are read at once.
- R9: with `ConfigureMachine` the tool description also drops "no network access", since setup may allow some.
- `CreateOptions` may not set `ShellOptions.FileSystem` (machines would share it).
- The tests run on .NET 10 only (on .NET 8 they would need the ASP.NET Core 8 runtime); the package builds for both.

- [What changed under us: MCP 2026-07-28 has no sessions](#what-changed-under-us-mcp-2026-07-28-has-no-sessions)
- [Shape of the package](#shape-of-the-package)
- [Which machine a call runs on](#which-machine-a-call-runs-on)
- [The registry: caps and idle eviction](#the-registry-caps-and-idle-eviction)
- [Memory budget](#memory-budget)
- [The state store](#the-state-store)
- [Who may connect](#who-may-connect)
- [How a host configures each machine](#how-a-host-configures-each-machine)
- [What the model sees](#what-the-model-sees)
- [Threat model](#threat-model)
- [Hosting](#hosting)
- [Defaults](#defaults)
- [Out of scope](#out-of-scope)
- [Tests that 3A must add](#tests-that-3a-must-add)
- [Open questions for the board](#open-questions-for-the-board)
- [Review](#review)
- [Sources](#sources)

## What changed under us: MCP 2026-07-28 has no sessions

The board's brief says "one shell per MCP session". That was written against MCP 2025-11-25, where a Streamable HTTP
server hands out an `Mcp-Session-Id` at `initialize` and the client sends it back on every request. The current
revision, **2026-07-28**, removed both: there is no `initialize` handshake and no session header. Every request
carries its protocol version and client capabilities in `_meta`, and the spec says a server that needs state across
calls should mint its own handles and have them passed back as ordinary tool arguments (SEP-2567). List results such
as `tools/list` may no longer differ from one connection to the next.

The C# SDK followed. `ModelContextProtocol.AspNetCore` 2.4.0 (7 November 2026, the same version as the
`ModelContextProtocol.Core` 2.4.0 the repo already uses) defaults to `HttpServerSessionMode.Stateless`. A `Stateful`
server refuses 2026-07-28 requests, so dual-era clients fall back to `initialize`; `StatefulForInitializeClients`
gives sessions to old clients and serves new ones per request. The session knobs (`IdleTimeout`,
`MaxIdleSessionCount`, `EventStreamStore`, `SessionMigrationHandler`) are marked obsolete (`MCP9006`) and only apply to
`initialize` clients.

So "one shell per MCP session" cannot be the whole rule: a 2026-07-28 client has no session to hang a shell on. This
design keeps the intent (each user's or conversation's machine is its own, and lasts across calls) and gets it without
protocol sessions. **The server runs the SDK in its default stateless mode and keeps its own registry of machines,
keyed by who is calling and, optionally, by a machine handle.** Old and new clients go through the same path. The
SDK's session features are not used at all.

## Shape of the package

| | |
|---|---|
| Package | `Topwater.Mcp.Server`, net8.0 and net10.0 (decision 047: the only package that references ASP.NET Core) |
| References | `Microsoft.AspNetCore.App` (framework reference), `ModelContextProtocol.AspNetCore` 2.4.0, `Topwater`, `Topwater.AI` |
| Not referenced | `Microsoft.Identity.Web`, any Azure package. Entra sign-in is configured by the host app (below) |
| Entry points | `services.AddTopwaterMcpServer(Action<TopwaterServerOptions>)`, `app.MapTopwaterMcp(string pattern = "/mcp")` |
| Core changes | `ShellSnapshot.SaveAsync`/`LoadAsync` (decision 047, 3A) and a public read of a shell's accounted size (see [Memory budget](#memory-budget)) |
| Standalone | a small host program and container image, `topwater-mcp-server`, built from `examples/McpServer` (see [Hosting](#hosting)) |

Source layout (C# only, like the connectors; `tools/layout.json` gets C#-only entries with a note):

| File | What is in it |
|---|---|
| `TopwaterServerOptions.cs` | options and defaults |
| `ServerExtensions.cs` | `AddTopwaterMcpServer`, `MapTopwaterMcp`, the host-name, origin and size checks |
| `MachineRegistry.cs` | machines by key, the caps, idle eviction, the memory brake |
| `MachineTool.cs` | the `bash` tool: finds the machine, takes a call slot, runs `BashTool.ExecuteAsync`, schedules the save |
| `IShellStore.cs`, `FileShellStore.cs` (in `Topwater`, shared with `Topwater.Agents`' session machines) | the state store interface and the one store we ship |
| `ApiKeyAuthentication.cs` | the built-in API key scheme |

## Which machine a call runs on

A call's machine is found from a **key** made of two parts.

1. **The caller (principal).** Taken from the authenticated user (see [Who may connect](#who-may-connect)):
   - Entra ID: the tenant id and object id claims (`tid`, `oid`). Not the UPN or e-mail, which can change and be
     reassigned.
   - API key: the configured name of the key (`alice`, `copilot-prod`), never the key itself.
   - No authentication (loopback only): the fixed principal `local`.
2. **The machine handle (optional).** With `ConversationMachines = true`, the `bash` tool takes a second, optional
   argument `machine`. A call without it starts a new machine and its output begins with one line naming it:
   `[machine m-4f9c2a1b7e3d4a6c8b0f; pass it as "machine" to keep working on this machine]`. A call with it runs on
   that machine. Handles are 80 random bits from `RandomNumberGenerator`, written as 20 hex digits, and are only ever
   looked up together with the principal. A handle presented by another principal is "no such machine", the same
   answer as for a handle that never existed.

With `ConversationMachines = false` (the default; see open question 1), each principal has exactly one machine, and
the tool schema is exactly `BashTool`'s: one string argument, `command`. That matches `topwater mcp` today: one person,
one machine that persists. With handles on, the schema is `BashTool`'s plus the optional `machine` string, so it is
still a superset.

Why not the protocol session for old clients? It would give two different rules depending on the client's protocol
era, and the old era is on a deprecation path. A single rule is easier to test and to explain. A legacy client loses
nothing: its machine is still found by principal (or handle).

Inside one machine, calls run one at a time: the tool goes through `Shell.AsAIFunction`, whose per-shell gate
(`src/Topwater.AI/ShellFunction.cs`) already serialises calls in arrival order. A machine may have at most
`MaxQueuedCallsPerMachine` (4) calls waiting; the fifth gets a tool error at once (see
[What the model sees](#what-the-model-sees)).

## The registry: caps and idle eviction

`MachineRegistry` holds a dictionary from key to an entry: the `Shell`, its gate, when it was last used, how many calls
are waiting or running, and when it was last saved. All decisions about creating, evicting and saving machines are
made under one registry lock; running a command never holds that lock.

**Caps.**

| Cap | Default | Past it |
|---|---|---|
| `MaxMachines` (whole server) | 64 | an idle machine is evicted to make room; if every machine is busy, the call is refused |
| `MaxMachinesPerPrincipal` | 8 | that principal's least recently used idle machine is evicted; if all 8 are busy, the call is refused |
| `MaxQueuedCallsPerMachine` | 4 | the call is refused |
| `MaxConcurrentCalls` (whole server) | derived from the memory budget, at least 1 | the call waits up to `CallSlotWait` (10 s), then is refused |

A refusal is a tool result with `isError: true` and a sentence that tells the model what to do (try again shortly),
not an HTTP error, because a model reads tool results and a client may surface HTTP errors as a broken server.

A machine is created lazily, on the first `tools/call` that needs it. Nothing is created for `tools/list`,
`server/discover` or `initialize`, so a flood of those costs only what the SDK spends on a request.

**Idle eviction.** A background loop runs every 15 seconds. A machine with no call waiting or running, unused for
`IdleTimeout` (30 minutes), is saved to the store (if there is one) and dropped. A machine with a call in progress is
never evicted, by this loop or by the caps. Eviction disposes what the host registered for it (see
[How a host configures each machine](#how-a-host-configures-each-machine)).

**Coming back.** The next call for an evicted key loads the machine from the store and runs as if nothing happened.
Without a store, or if the load fails, the call runs on a fresh machine and its output starts with
`[this machine was reset: it was idle too long (or the server restarted), so earlier files and variables are gone]`.
The model must be told: silently handing it an empty machine is how it ends up reporting files that do not exist.

## Memory budget

Everything below rests on what `docs/limits.md` measured: at the library defaults (128 MB disk, 32 MB strings) one
hostile session peaks at about 0.8 GB of working set while a call runs, and keeps about 230 MB live afterwards, nearly
all of it a full disk, because text is held as .NET strings at two bytes per character. A server that admits machines
without a budget is one `yes | head -c 100M`-style recipe per user away from an out-of-memory kill of every user.

The budget has three layers, from cheap and exact to coarse and real.

**1. Tighter per-machine limits.** The server's default `ShellOptions` are smaller than the library's:
`MaxFileSystemBytes` 32 MB, `MaxStringBytes` 8 MB, `MaxCallDuration` 60 s, `MaxExtractBytes` 32 MB. The host can
change them (per principal, through `CreateOptions`). These are the limits that already exist and are already tested;
the server only picks smaller values.

**2. Accounting by what Topwater already counts.** Each machine's **resident size** is estimated from counters the core
keeps anyway: `Fs.UsedBytes` (bytes of all files) and the shell's total variable characters (`_variableChars`, today
internal; 3A adds a public read, `Shell.AccountedBytes`, returning `2 * (Fs.UsedBytes + variable characters)` to
reflect two bytes per character). A machine that is being saved also counts the snapshot it pins until the write ends
(the snapshot shares file contents, but the zip writer's buffers and any content replaced meanwhile do not). Every call
also reserves a **call peak**, `CallReserveBytes`, for the transient memory a call can use beyond what it leaves
behind. Its default is set in 3A by measurement: rerun the `docs/limits.md` recipes at the server's per-machine limits
and take the worst peak plus 25 %. The estimate today, scaling the measured 240-720 MB by the 4x smaller limits, is
about 200 MB.

The **budget** is `MemoryBudgetBytes`, by default 70 % of `GC.GetGCMemoryInfo().TotalAvailableMemoryBytes` (which
already honours a container's memory limit and `DOTNET_GCHeapHardLimit`). It is enforced as:

- `MaxConcurrentCalls = max(1, (budget - sum of resident sizes) / CallReserveBytes)`, recomputed whenever a call
  starts or ends. A call waits for a slot; a call that cannot get one in `CallSlotWait` is refused.
- A new machine is admitted only if the resident sizes plus the new machine's worst case
  (`2 * (MaxFileSystemBytes + MaxStringBytes)`) plus one call reserve fit in the budget; otherwise idle machines are
  evicted, least recently used first, until it fits, and if it still does not, the call is refused.

**3. A brake on real memory.** Accounting is an estimate; the garbage collector decides what is really used. The same
15-second loop reads `GC.GetGCMemoryInfo()` (heap size and memory load after the last collection, no forced
collection). Above 90 % of the budget it evicts idle machines until it is under, and lowers `MaxConcurrentCalls` to 1
until the next reading is under 80 %. It never stops a running call; a running call is bounded by its own limits.

**Backstop.** The container image sets `DOTNET_GCHeapHardLimit` (and the docs say to give the container a memory limit),
so if all of the above is wrong the process fails with an out-of-memory error instead of the kernel killing a
neighbour. Losing the process loses at most the calls in flight and anything not yet saved (see the save policy).

What is not counted: the host's own registered commands and mounts (a mount's listing, an MCP mount's client), the
SDK's request buffers, and Kestrel. The host owns its commands' memory; request sizes are capped (see
[Threat model](#threat-model)).

## The state store

```csharp
public interface IShellStore
{
    ValueTask<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken);   // null: not stored
    ValueTask WriteAsync(string key, Func<Stream, CancellationToken, ValueTask> write, CancellationToken cancellationToken);
    ValueTask DeleteAsync(string key, CancellationToken cancellationToken);
}
```

`key` is opaque to the store: the hex SHA-256 of principal and handle, so no user name or tenant id becomes a file name.
The one store shipped is `FileShellStore(directory)`: `<directory>/<key>.topwater`, written to a temporary file and
moved into place, as `Machine.SaveTo` does, so a crash never leaves half a file. It refuses to start if the directory
is not writable (the CLI's `CheckWritable` reasoning: fail at start, not at the first save). No Blob store (cut in
047); a host can implement the interface.

**Saving.** `Shell.Snapshot()` is cheap and immutable (`Session.cs`: contents are shared, not copied). So the save is
split: after a call that ended, while the machine's gate is still held, the server takes a snapshot; the tool result is
returned at once; the snapshot is written in the background by `ShellSnapshot.SaveAsync` into the store. Writes are
coalesced: one background writer per machine, and a newer snapshot replaces one still waiting. **A machine is saved at
most every `SaveInterval` (30 s)**, on eviction, and at shutdown (bounded by the host's `ShutdownTimeout`). So a crash
loses at most the last 30 seconds of work. The CLI saves after every call; a server with many machines at 32 MB each
cannot (see [Review](#review), objection 4).

**Loading.** `ShellSnapshot.LoadAsync(stream, limits)` with the **server's** limits for that principal, never anything
from the file, as `Machine.Open` does today. The store is the server's own, but it is still read as untrusted: a file
someone put in the directory, or one written under older, larger limits, must not get past today's limits. A file that
fails to load is moved aside (`<key>.topwater.bad`), logged for the host, and the call runs on a fresh machine with the
reset line above.

**Async in core (3A).** `ShellSnapshot.SaveAsync(Stream, CancellationToken)` and `LoadAsync(Stream, ShellOptions?,
CancellationToken)`. On net10 they use the async zip APIs .NET 10 added (to be confirmed when written); on net8 they
run the existing synchronous code on a pool thread over a buffered stream, with cancellation checked between entries.
The synchronous methods stay.

**Retention.** The store keeps a machine's file for `StoreRetention` (7 days) after its last save; the eviction loop
deletes older files once an hour. `StoreMaxBytes` (10 GB) caps the directory; past it the oldest files go first. A
machine whose file was deleted comes back as a reset machine with the line above.

## Who may connect

Three modes. The server refuses to start in a combination that is unsafe, rather than warning.

| Mode | Binds to | Who is the principal | For |
|---|---|---|---|
| **None** (default) | loopback only (`127.0.0.1`, `[::1]`) | `local` | one person on their own computer: the HTTP twin of `topwater mcp` |
| **API key** | anything | the key's configured name | a single service or a single user, and Copilot Studio's "API key" option |
| **Host authentication** | anything | the host's authenticated user (Entra ID through Microsoft.Identity.Web) | many users; Copilot Studio with OAuth 2.0 |

**None.** Starting with no authentication and a non-loopback address (including `0.0.0.0`, `*`, or a container's
`ASPNETCORE_URLS=http://+:8080`) throws at startup with a message naming the two other modes. There is no flag to
override it; anyone who wants an open server can put their own authentication in front and use host mode. Loopback is
not enough on its own: a web page in the user's browser can reach `localhost` (DNS rebinding), so the server also
checks `Host` against `localhost;127.0.0.1;[::1]` and refuses any request whose `Origin` header is present and not in
`AllowedOrigins` (empty by default) with 403, as the transport spec requires.

**API key.** Built into the package, because it is a few dozen lines and Copilot Studio supports it. Keys are
configured as name and SHA-256 hash (`TopwaterServerOptions.ApiKeys`), read from configuration, never from the command
line. The key comes in a header (`X-Api-Key` by default; the name is configurable). Not in the query string: query
strings end up in proxy and server logs. Compared in constant time against every configured hash. One key is one
principal, so **people who share a key share a machine** (with `ConversationMachines` off) or can reach each other's
machines if a handle leaks. The docs say: one key per person or per service.

**Host authentication, and Entra ID.** The package does not reference Microsoft.Identity.Web (4.18.0, MIT). The host
app configures authentication the ordinary ASP.NET Core way and the package calls `RequireAuthorization()` on the
endpoint and reads the principal from `HttpContext.User`. For Entra:

```csharp
builder.Services.AddAuthentication().AddMicrosoftIdentityWebApi(builder.Configuration.GetSection("AzureAd"));
builder.Services.AddTopwaterMcpServer(o => o.Authentication = TopwaterAuthentication.Host);
app.MapTopwaterMcp().RequireAuthorization();
```

The principal is `tid` + `oid`; a token without both is refused (403). Why Entra for the Copilot Studio path: Copilot
Studio's OAuth 2.0 option gives each user of the agent their own sign-in, so each user gets their own machine and the
server can tell users apart without trusting anything the client says. Two things to know: Entra ID does not offer
OAuth dynamic client registration, so in Copilot Studio this is the **Manual** OAuth option (client id and secret of an
app registration, authorize and token URLs, then adding Copilot Studio's callback URL to the registration); and the
MCP spec's protected-resource metadata (so a generic client can find the authorization server) is served by the SDK's
authentication handler, which 3A wires in host mode and checks against a real client.

Why the reference stays out of the package: Microsoft.Identity.Web pulls in MSAL and a large dependency tree that
every user of the package would carry, while the integration is three lines of host code. That is the same argument
decision 047 used to cut the `TokenCredential` adapter.

## How a host configures each machine

The package has no idea what commands a host wants; the host says so per machine:

```csharp
builder.Services.AddTopwaterMcpServer(o =>
{
    o.CreateOptions = principal => new ShellOptions { MaxFileSystemBytes = 32L << 20 };   // optional, per principal
    o.ConfigureMachine = async (machine, cancellationToken) =>
    {
        // machine.Shell, machine.User (ClaimsPrincipal), machine.Principal (string), machine.Restored (bool)
        machine.Shell.RegisterApi("crm", endpoints, handlerFor(machine.User));
        await machine.Shell.MountAsync("/mnt/docs", sourceFor(machine.User), MountMode.Staged, cancellationToken);
        machine.OnEnd(async ct => { /* apply or discard staged changes, dispose clients */ });
    };
    o.Store = new FileShellStore("/var/lib/topwater");
});
```

Order on creation and on every load: `new Shell(CreateOptions(principal))`, then `ConfigureMachine`, then (when loading)
`Restore(snapshot)`. Commands and mount sources are not in snapshots (`ShellSnapshot` docs), so they must be registered
again on every load, and they must be registered before the restore so that 1D's rule holds: a snapshot attaches a
source only at the path where this host mounted it, and a snapshot naming another path is refused.

`ConfigureMachine` runs under a time limit (`ConfigureTimeout`, 30 s, the token passed in). Past it, or if it throws,
the call is refused with a tool error and the host gets the exception through `OnError`; the model never sees host
exception text (046's B5 lesson: exception text carries URLs and secrets).

Staged mount changes saved in a snapshot come back after a load as the mount's held changes. The server's own store
wrote them, so the server calls `AcceptSnapshotChangesAsync` for each mount after the restore. `OnEnd` runs on eviction
and shutdown, after the final save, so a host can apply, report or discard pending changes before the machine is
dropped.

Credentials are the host's job and are per machine: `ConfigureMachine` gets the user, so it can hand each machine
a token for that user (for Graph, the on-behalf-of flow from Microsoft.Identity.Web in the host). A host that registers
one app-wide credential on every machine gives every user the same access; the docs say so in the same paragraph.

## What the model sees

**The tool.** Name `bash`, schema `BashTool`'s (plus the optional `machine` argument with handles on), output from
`BashTool.ExecuteAsync`: the same text, exit code line and limit trailers as every other integration. Since 2026-07-28
the tool list may not vary per connection, so the description is fixed per server, not per machine:

- No host commands registered (the standalone server): `McpServerCommand.Description`, the stdio server's text, which
  ends "Run `help` to list the commands and `<command> --help` for usage." Moved from the CLI into `Topwater.AI` (or
  core) so both servers use one string.
- Host commands registered: `BashTool.Description`, whose last sentence says the other programs are live interfaces
  to real systems.
- Handles on: one more sentence, "The first line of a call without `machine` names a new machine; pass that name as
  `machine` in later calls to keep its files."
- Mounts and web access are not in the description (they can differ per machine); the host may set `ToolDescription`
  to its own text if all its machines look alike.

**The server's own description sentence.** Used for `serverInfo` (`Implementation.Description`), the `instructions`
field, and what the docs tell people to paste into Copilot Studio's "Server description" (which its orchestrator reads
to decide when to call the server):

> A private simulated Linux machine with a `bash` tool for working with files and text; commands run in memory on the
> server and cannot reach its real files, processes or network.

When the host has registered commands, the server appends: "Programs this server's operator added act on real systems;
`help` lists them." Same rule as the tool description, so the two never disagree.

**Refusals**, all as tool results with `isError: true`, written to be acted on:

- `server busy: too many commands are running; try again in a few seconds`
- `this machine is already running 4 commands; wait for them to finish`
- `server at capacity: no room for a new machine right now; try again later`
- `no such machine: m-...; call without "machine" to start a new one` (handles on)

## Threat model

Who is hostile: the model (it types anything), whatever the model read (prompt injection), any network client
before authentication, and an authenticated user against other users. Trusted: the host's code and its configuration,
the server's machine, and the store directory (only the server may write it; the load checks are still on).

**Isolation between users.** Each machine is its own `Shell`; shells share nothing mutable except command handlers the
host registers on several of them (`Fork` docs say the same). The store key is a hash of principal and handle; a
handle is looked up only with its principal. What is not isolated: one process, one garbage-collected heap, one thread
pool. A bug in core that crashes the process (a stack overflow cannot be caught in .NET) takes every user's in-flight
call and up to 30 s of unsaved work with it. The core checks nesting against the real stack (`docs/limits.md`, and 1C
added the jq paths), and every hostile-input fix so far went into core, so the server inherits them. **This is soft
multi-tenancy.** For users who must not affect each other at all (different customers), the docs say: one server
process (container) per tenant. See open question 7.

**Denial of service.**

| Attack | Bound |
|---|---|
| Big request bodies | Kestrel `MaxRequestBodySize` 1 MB on the MCP endpoint (default 30 MB); a command is a string inside it |
| Slow requests (slowloris) | Kestrel's minimum data rate and header timeout (defaults), `MaxConcurrentConnections` 1,000 |
| Many requests | the ASP.NET Core rate limiter (in the shared framework, no dependency), per principal: 10 calls/s, 600/min, configurable |
| Long calls | `MaxCallDuration` 60 s per call; `CallSlotWait` 10 s waiting for a slot |
| Many machines | `MaxMachines`, `MaxMachinesPerPrincipal`, eviction |
| Memory in one call | the per-machine limits, `CallReserveBytes` and the concurrency they set |
| Disk | per-machine `MaxFileSystemBytes`; the store's `StoreMaxBytes` and retention |
| Huge outputs | tool output is cut at 30,000 + 5,000 characters (`ShellResult.ToToolOutput`) |
| Abandoned calls | a client that disconnects cancels its request (stateless mode passes `RequestAborted`); the shell stops at the next cancellation check, and in any case within `MaxCallDuration` |
| Unauthenticated floods | rejected before the SDK parses a body; no machine is created for anything but an authenticated `tools/call` |

**Host reach.** The agent's shell cannot reach the server's files, processes or network: core starts no processes and
`curl`/`wget` see no network unless the host calls `AllowWeb`, whose policy refuses internal addresses (so a
server in Azure does not expose its metadata service). Host programs (`RegisterHostCommand`) do start real processes;
the server does not forbid them, but the docs for the server say they run on the server's computer for every user, and
the standalone server registers none.

**Leaks.** Commands and outputs are not logged unless the host opts into telemetry (047's 2B rule). The API key and
bearer tokens never reach logs, the store or the agent. The handle is not a credential (it only works with its
principal), but it is still kept out of logs. Host exceptions go to `OnError`, never to the model.

**Cross-site requests.** Host-name check, `Origin` check, no CORS unless the host adds it.

## Hosting

ASP.NET Core minimal API with the official SDK:

```csharp
builder.Services.AddMcpServer(o => { o.ServerInfo = ...; })
    .WithHttpTransport(t => t.SessionMode = HttpServerSessionMode.Stateless)   // the 2.4.0 default, set explicitly
    .WithTools([machineTool]);
app.MapMcp(pattern);
```

`AddTopwaterMcpServer` and `MapTopwaterMcp` wrap exactly that, plus the checks above, the registry as a hosted service
(for the eviction loop and the save-on-shutdown), and the rate limiter. The tool is one `McpServerTool` whose handler
reads `HttpContext.User` for the principal; it is built from `Shell.AsAIFunction` per machine so the gate and the
output text are the existing ones.

The **standalone server** is `examples/McpServer`, about forty lines over the package, also built as the container
image `topwater-mcp-server` next to the existing one. Configuration through ASP.NET Core's usual sources
(`appsettings.json`, `TOPWATER__` environment variables): auth mode, API key hashes or the `AzureAd` section, store
directory, limits. It registers no commands. It is what the Copilot Studio walkthrough (3C) points at, deployed to
Azure Container Apps or App Service behind HTTPS (Copilot Studio requires a public HTTPS URL). Whether we publish the
image is open question 3.

The CLI does not get `topwater serve`: it would pull ASP.NET Core into the tool package, which 047 rules out.

## Defaults

| Option | Default |
|---|---|
| `Authentication` | `None`, loopback only |
| `ConversationMachines` | `false` (one machine per principal) |
| `MaxMachines` / `MaxMachinesPerPrincipal` | 64 / 8 |
| `IdleTimeout` | 30 min |
| `MemoryBudgetBytes` | 70 % of `TotalAvailableMemoryBytes` |
| `CallReserveBytes` | measured in 3A (estimate 200 MB) |
| `CallSlotWait` | 10 s |
| `MaxQueuedCallsPerMachine` | 4 |
| Per machine: disk / strings / call time / extraction | 32 MB / 8 MB / 60 s / 32 MB |
| `SaveInterval` | 30 s |
| `Store` | none (machines live in memory until evicted) |
| `StoreRetention` / `StoreMaxBytes` | 7 days / 10 GB |
| Request body | 1 MB |
| Rate | 10 calls/s and 600 per minute per principal |
| `ConfigureTimeout` | 30 s |

## Out of scope

- More than one server instance behind a load balancer. Machines live in one process; the store is a local
  directory. Scale-out needs a shared store and a lock per machine across instances; not before someone asks.
- A Blob or database store package (cut in 047; the interface allows one in host code).
- The SDK's protocol sessions, resumable streams, the legacy HTTP+SSE transport, `subscriptions/listen`.
- Resources, prompts, sampling, elicitation and MRTR. Approval steps are 3B's, in `Topwater.Agents`.
- Process isolation per user (open question 7), and anything that starts processes on behalf of users.
- Per-user Graph tokens (on-behalf-of) inside the package. The host does it in `ConfigureMachine`.
- Recording and replay through the server, fork, undo, and export or import of machines over HTTP.
- An admin API or UI (list machines, kill one). Telemetry from 2B covers watching it.
- Python and TypeScript servers (frozen).
- `topwater serve` in the CLI.

## Tests that 3A must add

- Two principals never see each other's files; a handle from one principal fails for the other with the same text
  as an unknown handle.
- No authentication plus a non-loopback address fails at startup. A foreign `Origin` gets 403. A foreign `Host` is
  refused.
- API key: wrong key 401, right key works, key never in logs (a test logger collects everything).
- Caps: the 65th machine evicts an idle one; with all busy it is refused with the text above; a busy machine is never
  evicted.
- Idle eviction then a call: same files with a store; the reset line without one.
- Memory: under a container memory limit (or `DOTNET_GCHeapHardLimit`) of 1 GB, 16 principals each run the
  `docs/limits.md` exhaustion recipes at once; the process survives, every call ends with a result or a refusal. This
  test also produces the measured `CallReserveBytes`.
- Store: a crash between a call and its save loses at most `SaveInterval`; a corrupt or oversized store file becomes
  `.bad` and a reset machine; a file written under larger limits is refused by today's limits.
- A mount registered in `ConfigureMachine` comes back after eviction with its staged changes, and `OnEnd` sees them.
- A client disconnect cancels the call (`sleep 99` ends early).
- Old (`initialize`, 2025-11-25) and new (2026-07-28) clients from the SDK both reach the same machine for the same
  principal.

## Open questions for the board

The board answered these on 28 November 2026 and asked for nine changes (R1 to R9) before 3A is built. Where an
answer or a change contradicts the sections above, the answer wins until the body is updated during 3A.

1. **Machine per principal or per conversation?** Per principal only. Handles (`ConversationMachines` and the
   `machine` argument) are cut from the first version, not shipped as an option, so the tool schema is exactly
   `BashTool`'s. They come back only if a user asks or a measurement (the seven harness tasks, two models, with and
   without `machine`, counting dropped or mixed-up handles) shows models keep them. The docs say that one user's
   conversations share one machine.
2. **What does Copilot Studio actually send?** Needs Grant's tenant and a Copilot Studio trial or licence. It gates the
   Copilot Studio walkthrough, not 3A. Before that, 3A is tested with the C# SDK's client in both protocol eras and with
   MCP Inspector.
3. **The standalone server: an example only, or a published image too?** An example only (`examples/McpServer`). No
   published image for now; that comes back to the board and Grant after the walkthrough. `Topwater.Mcp.Server` is
   built and tested but kept out of the release packages until Grant approves the new NuGet ID.
4. **Entra stays in host code, not in the package.** Agreed. The walkthrough shows the app registration and the
   Manual OAuth setup step by step.
5. **Server limits smaller than the library's.** Accepted. They are options, a limit that fires names itself in the
   tool result, and the server docs list both sets.
6. **Save every 30 s, not after every call.** Accepted, plus on eviction and graceful shutdown. The docs state the
   30-second loss window.
7. **Soft multi-tenancy.** Acceptable for the first version; no process isolation in 3A. The docs say one process
   (container) per tenant when tenants must not affect each other, and the security review looks specifically for
   anything that can still take the process down.
8. **Retention of saved machines.** Default 24 hours, not 7 days, configurable. The docs say how a file name is
   derived, so an operator can delete one user's machine.

### Changes from the board's review

- **R1 One gate per shell, owned by core.** The gate inside `Shell.AsAIFunction` is private to `Topwater.AI` and is
  released inside each call, so the server cannot hold it while it takes a snapshot. `Topwater.Agents` also keeps its
  own separate lock, so a shell shared between `AsAIFunction` and a `TopwaterFileStore` or `TopwaterShellExecutor`
  can run two calls at once today. One internal gate per `Shell` in core, used by `Topwater.AI`, `Topwater.Agents` and
  the server. Fixed on main first, before 3A and 3B.
- **R2 Loading races.** The registry puts a loading entry in place under its lock; later calls for the same key wait
  for it; caps count it and eviction skips it. Two first calls never build two machines.
- **R3 Saves and eviction in order.** One writer per key, the newest snapshot wins, eviction waits for that writer.
  Eviction saves outside the lock and drops the entry only if no call started meanwhile.
- **R4 Principals carry their scheme** (`entra:<tid>:<oid>`, `key:<name>`, `local`), and the store key is SHA-256 over
  length-prefixed fields, so no two principals can share a key.
- **R5 Loopback is checked on every request** in None mode, as well as at startup, and the startup check reads the
  addresses Kestrel actually bound.
- **R6 The store is a write path to real systems.** Changes accepted from a stored snapshot are applied later under
  the user's credentials, so `FileShellStore` creates its directory owner-only and refuses to start if others can
  write it, and the `IShellStore` docs say write access to a store carries that power.
- **R7 One host-error channel:** `ShellOptions.OnHostError` (from the telemetry work), set on each machine unless
  `CreateOptions` set one, also receives the server's own `ConfigureMachine` and store failures. No separate
  `OnError`. Spans carry no principal unless the host opts in.
- **R8 No new public async snapshot API.** The server runs the existing `Save` and `Load` on the thread pool over a
  buffered stream, the same on net8 and net10. `Shell.AccountedBytes` is internal.
- **R9 Descriptions never overclaim.** When `ConfigureMachine` is set, the server uses `BashTool.Description` and adds
  its operator sentence to the server description, because it cannot know what a machine was given (web access
  reaches a real network without being a program). The plain sentence is for the standalone server only.

## Review

The Principal Engineer's attack on this design, made on paper against main at the time of writing, with the
answer to each and what changed.

**1. "One shell per MCP session" is gone, and the design replaced it with something the model can break.** The brief
assumed protocol sessions; the current spec has none. Handles are the spec's own answer, but they turn the model into
the keeper of state: a model that forgets or misquotes `machine` gets a new, empty machine, and the cap of 8 per
principal turns a forgetful model into evictions of its own earlier machines.
*Answer, changed:* handles became opt-in instead of the default; the default is one machine per principal, which
needs nothing from the model and matches `topwater mcp`. With handles on, a new machine says so on its first line, an
unknown handle is an error rather than a fresh machine, and the AI SME's measurement (open question 1) decides
whether they can become the default.

**2. Per principal plus a shared API key equals one machine for everyone.** Copilot Studio's API key option is
configured once per connection; if an agent's maker shares one key, every user of the agent writes into the same
files and reads each other's.
*Answer:* true, and the design cannot detect it. Changed: the docs for API key mode say "one key per person or per
service" in the setup steps, not just in a safety section; the Copilot Studio walkthrough uses Entra; and API key
mode logs a startup warning that all callers with one key share machines.

**3. The memory budget measures the wrong thing.** `Fs.UsedBytes` and variable characters are what the shell decided
to count; the heap also holds parse trees, pipeline buffers, the zip writer, Kestrel buffers, the large-object heap's
fragmentation, and memory the GC has not given back. A budget computed from counters will be wrong in the dangerous
direction.
*Answer:* the counters are used only for admission (cheap, deterministic, testable); the real-memory brake reads the
GC's own numbers and acts on them; the backstop is a hard heap limit. Changed: `CallReserveBytes` is no longer a
guess. It is measured by the 3A memory test (16 hostile principals under a 1 GB limit), and that test is a gate for
3A, not a nice-to-have.

**4. Saving after every call does not scale.** The first draft saved after each call like the CLI: 64 machines at 32
MB, one call a second each, is up to 2 GB/s of zip writing, and each save pins a snapshot.
*Answer, changed:* saves are coalesced per machine and at most every `SaveInterval`, plus on eviction and shutdown;
the pinned snapshot is counted in the machine's resident size; open question 6 asks the board to accept the 30 s
window.

**5. One process for all users means one stack overflow for all users.** .NET cannot catch it.
*Answer:* the core already checks nesting against the real stack and has had every deep-input path fixed so far
(1C); the hostile-input suite runs on a small-stack thread. That is mitigation, not isolation, so the design names
it soft multi-tenancy and asks the board (open question 7) rather than claiming more.

**6. `ConfigureMachine` runs on every load, so a mount lists its source on every return from eviction.** A slow or
failing source then makes every first call after idle slow or failed, the 046 B6 shape.
*Answer:* `ConfigureTimeout` bounds it, a failure is a refusal the model can retry, and a listing that fails later
leaves the mount unavailable until a later call lists it (`Mounts.cs`), rather than failing every call. Unchanged.

**7. Abandoned calls hold slots.** In the SDK's stateful mode a client disconnect does not cancel the handler.
*Answer:* this design uses stateless mode, where the handler's token is the request's `RequestAborted`, so a
disconnect cancels the call. Built-ins that do not look at the token are still bounded by `MaxCallDuration`. A test
checks it (`sleep 99` and disconnect).

**8. Fixed tool description loses the mount and web sentences.** `BashTool.DescriptionFor` tells the model about
mounted folders and allowed sites; a fixed description cannot.
*Answer:* the spec forbids per-connection tool lists, so per-machine text is not possible over 2026-07-28. The host
can set `ToolDescription` when its machines are alike, and `help`, `mount` and `ls` show the rest. Unchanged; worth
one line in the AI SME's check.

**9. The API key scheme is security code we now own.** Hash storage, constant-time comparison and header parsing are
easy to get subtly wrong.
*Answer:* kept, because Copilot Studio offers API keys and the alternative is telling people to write their own. It
is small, uses only `CryptographicOperations.FixedTimeEquals` and SHA-256, and gets the 3A security review 047
already requires. Keys in query strings stay refused.

**10. The standalone server is a remote shell on the internet with our name on it.** Even a sandboxed one is a target
for abuse (cryptomining in awk loops, storage for unwanted content).
*Answer:* it refuses to start without authentication off loopback, every call is bounded in time and memory, it has
no network unless configured, and storage is capped and expires. Whether we publish an image at all is open
question 3.

## Sources

Checked on 28 November 2026.

- [ModelContextProtocol.AspNetCore on NuGet](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore) (2.4.0, 7 November 2026; net8.0, net9.0, net10.0)
- [`HttpServerTransportOptions`](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.AspNetCore.HttpServerTransportOptions.html), [transports](https://raw.githubusercontent.com/modelcontextprotocol/csharp-sdk/main/docs/concepts/transports/transports.md) and [stateless and stateful](https://raw.githubusercontent.com/modelcontextprotocol/csharp-sdk/main/docs/concepts/stateless/stateless.md) in the C# SDK docs
- [MCP 2026-07-28 changelog](https://modelcontextprotocol.io/specification/2026-07-28/changelog.md) and [Streamable HTTP](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http.md)
- [SEP-2567, sessionless MCP](https://github.com/modelcontextprotocol/modelcontextprotocol/pull/2567)
- [Copilot Studio: connect to an existing MCP server](https://learn.microsoft.com/microsoft-copilot-studio/mcp-add-existing-server-to-agent) (updated 20 November 2026)
- [Microsoft.Identity.Web on NuGet](https://www.nuget.org/packages/Microsoft.Identity.Web) (4.18.0, MIT)
