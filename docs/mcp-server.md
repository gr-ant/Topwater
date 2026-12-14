# HTTP MCP server

`Topwater.Mcp.Server` serves Topwater machines to MCP clients over Streamable HTTP from an ASP.NET Core app, so a
client that cannot start a local process (Copilot Studio, a hosted agent, a team's shared endpoint) can still give its
model a sandboxed `bash` tool. Each caller gets one private machine, which lasts across calls. It is the HTTP twin of
[`topwater mcp`](cli.md#mcp-server), which serves one machine over stdio.

The package is experimental (`TW004`), .NET 8 and .NET 10: `dotnet add package Topwater.Mcp.Server --prerelease`. The reasoning
behind it is in the [design notes](mcp-server-design.md), and the project's own security review, not an outside audit, in
[the review notes](design/mcp-server-security-review.md).

**Copilot Studio has not been tried with it yet.** It is a target, and the notes below say which of its options each
mode is meant for, but nobody has connected Copilot Studio to this server so far. The server is tested with the MCP
C# SDK's own client (both protocol versions) and with MCP Inspector.

- [Quick start](#quick-start)
- [Who may connect](#who-may-connect)
- [One machine per caller](#one-machine-per-caller)
- [Setting up each machine](#setting-up-each-machine)
- [Changing a machine while it runs](#changing-a-machine-while-it-runs)
- [Limits and memory](#limits-and-memory)
- [Saving machines](#saving-machines)
- [What the model sees](#what-the-model-sees)
- [Isolation](#isolation)
- [Options](#options)

## Quick start

```csharp
using Topwater.Mcp.Server;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddTopwaterMcpServer();   // no authentication: loopback only
var app = builder.Build();
app.MapTopwaterMcp();                      // POST /mcp
app.Run();
```

The standalone server is [`examples/McpServer`](../examples/McpServer/Program.cs), about thirty lines over the
package, configured from `appsettings.json` or `Topwater__` environment variables:

```sh
dotnet run --project examples/McpServer                    # http://localhost:5000/mcp
Topwater__Authentication=ApiKey \
Topwater__ApiKeys__alice=$(printf %s "$ALICE_KEY" | sha256sum | cut -d' ' -f1) \
Topwater__StoreDirectory=/var/lib/topwater \
ASPNETCORE_URLS=http://+:8080 dotnet run --project examples/McpServer
```

The server runs the MCP SDK (`ModelContextProtocol.AspNetCore` 2.4.0) in stateless mode. Clients of the current
protocol (2026-07-28, no sessions) and older clients (`initialize`, 2025-11-25) both work and reach the same machine.

## Who may connect

| `Authentication` | Listens on | The caller is | For |
|---|---|---|---|
| `None` (default) | loopback only | `local` | one person on their own computer |
| `ApiKey` | anything | `key:` and the key's name | a service, or one key per person; meant for Copilot Studio's API key option (not tried yet) |
| `Host` | anything | `entra:TENANT:OBJECT` from the `tid` and `oid` claims | many users signed in with Entra ID; meant for Copilot Studio with OAuth 2.0 (not tried yet) |

**None.** The server refuses to start when Kestrel has bound anything but a loopback address (`0.0.0.0`, `+`, `*`, a
LAN address), and it also refuses every request whose connection is not loopback on both ends or whose `Host` header
is not `localhost`, `127.0.0.1` or `[::1]`, so a web page using DNS rebinding cannot reach it. A request that carries
`Forwarded`, `X-Forwarded-For`, `X-Forwarded-Host` or `X-Real-IP` is refused too, since a reverse proxy on the same
computer makes every caller look local; a proxy that adds none of them and sends `Host: localhost` cannot be told apart,
so never put one in front of this mode. There is no switch to turn this off; put your own authentication in front and
use `Host`.

**ApiKey.** Keys are configured by name with their SHA-256 hash in hexadecimal, never the key itself
(`options.ApiKeys["alice"] = "<hash>"`). The key comes in the `X-Api-Key` header (`ApiKeyHeader` changes the name),
never in the query string, which ends up in logs. It is compared in constant time against every configured hash.
**Everyone who uses one key shares one machine**, and reads and writes the same files: give each person or service
its own key. The server logs a warning saying so at startup.

**Host.** The app configures ASP.NET Core authentication itself; the package requires an authenticated user on the
endpoint and takes the tenant and object id claims (`tid`, `oid`, or the long claim types Microsoft.Identity.Web
maps them to). Both must be GUIDs; a user without them gets 403. For Entra ID:

```csharp
builder.Services.AddAuthentication().AddMicrosoftIdentityWebApi(builder.Configuration.GetSection("AzureAd"));
builder.Services.AddTopwaterMcpServer(o => o.Authentication = TopwaterAuthentication.Host);
// ...
app.MapTopwaterMcp();   // requires authorization in Host mode
```

The package does not reference Microsoft.Identity.Web. A generic MCP client finds the authorization server through
the MCP protected-resource metadata; add the SDK's `AddMcp` authentication scheme
(`ModelContextProtocol.AspNetCore.Authentication`) as the challenge scheme to serve it.

**Every mode.** A request with an `Origin` header not in `AllowedOrigins` (empty by default) gets 403, request bodies
are capped at 1 MB, and each caller may make 10 requests a second and 600 a minute (429 past that). These checks run
before the SDK reads the body, and no machine is created for anything but a `tools/call`.

## One machine per caller

A caller has exactly one machine; all of one user's conversations share it, as with `topwater mcp`. The tool schema
is exactly `BashTool`'s: one string argument, `command`. Calls on one machine run one at a time, in arrival order.

A machine is created on the caller's first `tools/call` and dropped after `IdleTimeout` (30 minutes) unused. When the
server needs room it drops the least recently used idle machine; a machine with a call waiting or running is never
dropped. When it comes back:

- with a store, it is loaded and carries on;
- without one (or if its saved file is gone or bad), the call runs on a fresh machine and its output starts with
  `[this machine was reset: it was idle too long (or the server restarted), so earlier files and variables are gone]`,
  so the model does not report files that no longer exist.

## Setting up each machine

The package does not know which commands, mounts or web access a host wants; `ConfigureMachine` sets each machine up,
on creation and every time it is loaded:

```csharp
builder.Services.AddTopwaterMcpServer(o =>
{
    o.Authentication = TopwaterAuthentication.Host;
    o.CreateOptions = principal => new ShellOptions { MaxFileSystemBytes = 32L << 20, MaxStringBytes = 8L << 20,
        MaxCallDuration = TimeSpan.FromSeconds(60), OnHostError = e => logger.LogError(e, "topwater") };
    o.ConfigureMachine = async (machine, cancellationToken) =>
    {
        // machine.Shell, machine.User (ClaimsPrincipal), machine.Principal, machine.Restored
        await machine.Shell.MountAsync("/mnt/docs", SourceFor(machine.User), MountMode.Staged, cancellationToken);
        machine.OnEnd(async ct => { /* apply or discard /mnt/docs's pending changes */ });
    };
    o.Store = new FileShellStore("/var/lib/topwater");
});
```

- The order is: `new Shell(CreateOptions(principal))`, then `ConfigureMachine`, then (when loading) the saved files.
  Commands and mount sources are not saved, so they are registered again on every load; a saved machine attaches a
  source only at the path where `ConfigureMachine` mounted it.
- Staged changes saved with a machine come back as that mount's pending changes. The server never applies them; your
  `OnEnd` handler or your own code does.
- `ConfigureMachine` and each `OnEnd` handler get `ConfigureTimeout` (30 seconds). If setup throws or runs over, the
  call is refused with `server error: this machine could not be prepared; try again shortly`; the exception goes to
  the machine's `ShellOptions.OnHostError` (or the log when `CreateOptions` sets none), never to the model. Store
  failures go there too.
- `CreateOptions` must set the limits it wants (the options it returns are used as they are) and must not set
  `FileSystem`, which every machine would share; such a machine is refused.
- Credentials are per machine. `ConfigureMachine` gets the user, so it can hand each machine a token for that user.
  A credential registered on every machine gives every user the same access.
- Host programs (`RegisterHostCommand`) start real processes on the server's computer for every user who has them.

## Changing a machine while it runs

`TopwaterMachines` (experimental, `TW019`) changes one caller's machine between its calls: mount a folder, write files
in, register a program. It is for your own admin endpoint or job, behind authentication of its own; the MCP endpoint
never calls it, so a caller's model can't ask for a host folder.

```csharp
var machines = app.Services.GetRequiredService<TopwaterMachines>();
app.MapPost("/admin/machines/{principal}/docs", async (string principal, CancellationToken ct) =>
    await machines.ChangeAsync(principal, "mount team-docs /mnt/docs read-only",
        "[the operator mounted the team's docs at /mnt/docs, read-only]",
        (machine, token) => machine.Shell.MountAsync("/mnt/docs", DocsSource(), MountMode.ReadOnly, token), ct)
        ? Results.Ok() : Results.NotFound())
   .RequireAuthorization("operators");   // your own policy, not the MCP callers'
```

- The principal is `local`, `key:` and an API key's name, or `entra:TENANT:OBJECT`, as in [Who may connect](#who-may-connect).
- It returns false when that caller has no loaded machine (no call yet, or dropped while idle).
- The change waits for the running call and runs before the next, under the machine's call lock. With
  `ShellOptions.Audit` on it is recorded as tool `host_mount` with your action text as its command line.
- The model's next output starts with your note, so it learns what changed.
- Files written in are saved with the machine. A mount source or program is not, so after the machine is dropped and
  loaded again, only what `ConfigureMachine` sets up is there: add what must stay in `ConfigureMachine`, from your own
  per-caller list.

## Limits and memory

Each machine has smaller limits than the library's defaults unless `CreateOptions` says otherwise:

| | Server | Library |
|---|---|---|
| Files (`MaxFileSystemBytes`) | 32 MB | 128 MB |
| One string, and all variables (`MaxStringBytes`) | 8 MB | 32 MB |
| One call (`MaxCallDuration`) | 60 s | 120 s |
| One extraction (`MaxExtractBytes`) | 32 MB | 64 MB |

A limit that fires names itself in the tool output, as everywhere else.

Text is held as .NET strings, two bytes per character, so a machine at these limits can hold about 80 MB. The memory
budget (`MemoryBudgetBytes`, by default 70% of the memory available to the process, which honours a container's limit
and `DOTNET_GCHeapHardLimit`) is spent like this:

- **Admission.** A new machine is admitted only if every machine counted at its limits (or at what it holds, if more),
  plus the new one, plus one call's reserve, fits in the budget; otherwise idle machines are dropped, least recently
  used first, and if it still does not fit the call is refused with `server at capacity: no room for a new machine
  right now; try again later`.
- **Concurrency.** Calls run at once as long as each has `CallReserveBytes` (224 MB) of the budget left over; at least
  one always runs. A call that waits longer than `CallSlotWait` (10 s) is refused with `server busy: too many commands
  are running; try again in a few seconds`. A machine may have `MaxQueuedCallsPerMachine` (4) calls waiting or
  running; past that the call is refused at once.
- **Approvals.** A call that waits for `ShellOptions.EffectApprover` keeps its slot for the whole wait (up to
  `MaxApprovalWait`, 5 minutes by default). Calls waiting for an approver may hold at most half the slots (at least
  one); past that the effect is refused at once without asking, with the reason `not asked: too many approvals are
  already waiting on this server` (the refusal holds for the rest of that call, as any refusal does). So callers whose
  approvals never come back cannot leave nothing for everyone else.
- **Brake.** Every 15 seconds the server reads the garbage collector's heap size. Above 90% of the budget it drops idle
  machines and runs one call at a time until the heap is under 80%.

The 224 MB reserve is the worst rise in memory measured for one call at the server's limits (148 MB, extracting
archives on a nearly full disk) plus 50%; with 25% a call under the 768 MB heap limit once ran out of memory. The
memory test runs the standalone server under a 1 GB heap limit with 16 users each running the
[exhaustion recipes](limits.md) and deeply nested braces, patterns and parameter expansions at once: 6 machines are
admitted and the rest refused as at capacity, no call runs out of memory, and the process peaks at about 1.1 GB
resident. Under the 768 MB heap limit .NET sets for itself in a 1 GB container, 2 or 3 machines fit and the process
peaks at about 750 MB. At the server's limits a server holds about (0.7 × heap − 224 MB) / 80 MB machines; give the
container a memory limit, so that if all of this is wrong the process gets an out-of-memory error instead of the
kernel killing a neighbour.

Refusals are tool results with `isError: true`, so the model reads them and can retry.

A client that disconnects cancels its call (the server stops it at the next cancellation check, and in any case
within the call's time limit).

## Saving machines

Without a `Store` machines live in memory only. With `FileShellStore(directory)`:

- A machine is saved at most every `SaveInterval` (30 s) after a call changed it, when it is dropped, and at graceful
  shutdown. **A crash loses at most the last 30 seconds of work** (the CLI saves after every call; a server with many
  machines cannot). Saves are coalesced: one writer per machine, and a newer snapshot replaces one still waiting.
- The file of a principal's machine is `<key>.topwater`, where the key is the SHA-256 hash, in lowercase hexadecimal,
  of the length-prefixed fields `topwater.machine` and the principal (`FileShellStore.KeyFor("key:alice")`). To delete
  one user's machine, delete that file.
- Files are kept 24 hours after their last save (`Retention`), and the oldest go first past 10 GB (`MaxBytes`); the
  server prunes once an hour.
- Loading uses the machine's own limits, never the file's: a file written under larger limits, a damaged file or one
  someone else put there is renamed `<key>.topwater.bad`, reported to `OnHostError`, and the machine starts afresh with
  the reset line.
- The directory is created owner-only (`700`) and files owner-only (`600`). On Unix the store refuses to start if the
  directory's group or others may write it, and it refuses a directory it cannot write. **Write access to the store is
  a write path to real systems**: a saved machine's staged mount changes come back as pending changes, which your code
  may apply under the user's credentials.

`IShellStore` is three methods (open, write, delete) for a store of your own.

## What the model sees

One tool, `bash`, with `BashTool`'s schema and output. Since the tool list may not vary per connection, the
descriptions are fixed per server:

| | Tool description | Server description (`serverInfo.description` and `instructions`) |
|---|---|---|
| No `ConfigureMachine` (the standalone server) | `BashTool.Description` without the sentence about the app's programs | "A private simulated Linux machine with a `bash` tool for working with files and text; commands run in memory on the server and cannot reach its real files, processes or network." |
| `ConfigureMachine` set | `BashTool.Description`, with "the network only where this server's operator allowed it" instead of "no network" | "...commands run in memory on the server. Programs, folders and web access this server's operator added act on real systems; `help` lists the programs." |

The server cannot know what one machine was given, so with host setup it never promises there is no network.
`ToolDescription` replaces the tool text when all your machines look alike. For Copilot Studio, the server description
is meant to go into its "Server description" field (not tried yet).

## Isolation

Each caller's machine is its own `Shell`; machines share nothing mutable except command handlers the host registers on
several of them. A principal names its scheme (`local`, `key:`, `entra:`), so an API key name can never equal an Entra
user, and store keys are hashed over length-prefixed fields, so no two principals share a file.

This is **soft multi-tenancy**: one process, one heap, one thread pool. A bug in the interpreter that crashes the
process (a stack overflow cannot be caught in .NET) ends every user's call in flight and up to 30 seconds of unsaved
work. For users who must not affect each other at all, such as different customers, run one server process (container)
per tenant.

An `EffectApprover` does not say whose machine is asking. Make it inside `CreateOptions`, which gets the principal,
so that each approval goes to the right person; one approver shared by all machines cannot tell users apart.

The server logs no commands, outputs, API keys, tokens or principals. Exceptions from host code and the store go to
`OnHostError`, or to the log when none is set.

## Options

`TopwaterServerOptions`, set in `AddTopwaterMcpServer(o => ...)`:

| Option | Default |
|---|---|
| `Authentication` | `None` (loopback only) |
| `ApiKeys`, `ApiKeyHeader` | none, `X-Api-Key` |
| `AllowedOrigins` | none |
| `MaxMachines` | 64 |
| `MaxQueuedCallsPerMachine` | 4 |
| `IdleTimeout` | 30 minutes |
| `MemoryBudgetBytes` | 70% of the memory available to the process |
| `CallReserveBytes` | 224 MB |
| `CallSlotWait` | 10 s |
| `SaveInterval` | 30 s |
| `Store` | none; `FileShellStore` keeps files 24 hours, at most 10 GB |
| `CreateOptions` | the server's limits above |
| `ConfigureMachine`, `ConfigureTimeout` | none, 30 s |
| `ToolDescription` | the text above |
| `MaxRequestBodyBytes` | 1 MB |
| `MaxRequestsPerSecond`, `MaxRequestsPerMinute` | 10, 600 per caller |

Kestrel's `MaxConcurrentConnections` is set to 1,000 unless the app set it.

Not in this version: a machine per conversation (handles), several server instances behind a load balancer, an admin
API, resources and prompts, and process isolation per user.
