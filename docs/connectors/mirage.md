# Mirage

Topwater can mount folders from [Mirage](https://github.com/strukto-ai/mirage), an open-source (Apache-2.0) virtual
terminal for agents with a shell of its own ([how the two compare](../guides/compare.md)). Its server shows services such as Notion, Slack, Gmail, GitHub, S3 and Postgres as files. `MirageSource` mounts one folder of a Mirage
server that **you** run, so a Mirage integration should appear in the machine as an ordinary folder, such as `/mnt/notion`.
Topwater's own features still apply on top: mount modes and change sets, [effect approvals](../web.md#approving-writes),
[labels](../labels.md) and the [audit trail](../audit.md).

**Not tried with a real service yet.** The tests use a fake server and, when run by hand, a Mirage server with its memory
and disk stores. Nobody has connected Notion, Slack or any other service through it so far, so expect rough edges.

Topwater is not affiliated with or endorsed by Strukto AI, Mirage's publisher. The client is our own, written from
Mirage's published HTTP API reference. For OneDrive and SharePoint use the native
[`GraphSource`](graph.md) instead.

It is in the .NET package only (`Topwater.Connectors`). `MirageSource` and `MirageOptions` are experimental while
Topwater is in preview: using them is compile error TW009 until you suppress it (`<NoWarn>$(NoWarn);TW009</NoWarn>`).

## Supported versions

The mount is tested with **`mirage-ai` 0.1.0**, whose HTTP API reports version `0.1`. Mirage has no endpoint that
reports its package version, so on its first call the mount reads the API version from the server's `/openapi.json` and
refuses any version not in `MirageSource.SupportedVersions`. A later Mirage release with the same API version passes
this check; the [contract tests](#contract-tests) are what show it still works. To try an untested version anyway, set
`AllowUntestedVersion = true`.

## Setup

1. Install the pinned version in a Python 3.12+ virtual environment (or use Mirage's TypeScript server):

   ```bash
   python -m venv ~/mirage-venv
   ~/mirage-venv/bin/pip install mirage-ai==0.1.0
   ```

2. Start the server in `token` mode (or `jwt`). Don't use the default `local` mode: it accepts any request when no
   token file exists. In `local` and `token` mode every accepted token reaches every workspace and can shut the server
   down, so give Topwater a server of its own.

   ```bash
   export MIRAGE_AUTH_MODE=token
   export MIRAGE_AUTH_TOKEN="$(openssl rand -hex 32)"
   ~/mirage-venv/bin/python -c 'import uvicorn; from mirage.server.app import build_app; uvicorn.run(build_app(), host="127.0.0.1", port=8765)'
   ```

3. Create a workspace with the integrations you want, following Mirage's own documentation (the workspace config holds
   each service's credentials; Topwater never sees them).

4. Mount a folder of it:

   ```csharp
   using System.Net.Http;
   using Topwater;
   using Topwater.Connectors;

   var source = new MirageSource(_ => ValueTask.FromResult(token), new MirageOptions
   {
       ServerUrl = "http://127.0.0.1:8765",
       Workspace = "team",
       Root = "/notion",
       // A server on this machine needs a handler you supply: the default refuses loopback and internal addresses.
       Transport = new SocketsHttpHandler { AllowAutoRedirect = false },
   });

   var shell = new Shell();
   await shell.MountAsync("/mnt/notion", source, MountMode.Staged);
   ```

Options: `ServerUrl` (http only to a loopback host, otherwise https, and never with credentials in it), `Workspace`,
`Root` (default `/`), `Id` (the name saved in snapshots; default `workspace/root`), `Transport`, `Timeout` (one request,
default 60 s), `Rate` (requests a second) and `AllowUntestedVersion`.

The token function is asked before every request and its result is sent only as the `Authorization` header to
`ServerUrl`. It never reaches the agent, `mount`, snapshots, recordings, the audit record or an error message.

## What the agent sees

The folder lists and reads like any other mount, through Mirage's `vfs` endpoints: `readdir` and one `stat` per entry
(eight at a time), `read` (the stored bytes, streamed, cut at the shell's file limit), `write`, `mkdir`, `unlink`,
`rmdir` and `rename`. A listing costs one request per entry: a folder with thousands of messages is slow to list, so
mount a narrower `Root` where you can.

| Mode | Works | Notes |
|---|---|---|
| read-only | `ls`, `cat`, `find`, `grep`, ... | the file's stored bytes (Mirage's `raw` read), so what is written back is what was read |
| staged | all of the above, and the changes wait for `ApplyChangesAsync` | the host sees and approves the change set first |
| live | changes are written after each command | as in any live mount |

What each integration supports is Mirage's: a read-only integration refuses writes, and the agent sees Mirage's
refusal (for example `/mnt/notion/a.md: Read-only file system`). Names Mirage sends that aren't a single name directly in
the listed folder (with `/`, `..`, a NUL, or over 255 bytes) are left out. FIFOs, devices and sockets are left out.
Server errors (5xx) show only their status, never Mirage's text, which may name the server's own files.

**Conflicts.** A file's version is Mirage's fingerprint, revision, modification time and size, as fine as the service
keeps them (Notion's edit time is to the minute, ram and disk to the millisecond). An entry with none of the first
three (some integrations, such as Postgres tables) gets a version that never matches, so writing over it always fails as
a conflict rather than overwriting blindly. The mount has no per-request precondition to send, so before a write,
delete or rename it checks the version and then acts: a change made in the service in between is overwritten unless
Mirage's own stale-write protection refuses it (`stale_write`, shown as a conflict). A rename never replaces an
existing file. A folder has one fixed version.

**Two policy layers.** Mirage's own policies and profiles apply on the server; Topwater's approvals, labels and mount
modes apply in the machine, first. A Mirage refusal reaches the agent as `<path>: Mirage refused: <reason>`, so the agent
(and the audit trail) can tell which layer said no. Neither layer knows the other's rules.

## Describing the folder

After the mount connects, `source.Description` says what the folder holds: the Mirage mount's own description if it has
one, otherwise a phrase for its integration ("Notion pages", "Slack channels and messages"). The bash tool's description
and `VFS.md` show it (cleaned and cut to 150 characters) unless you give your own with `MountOptions.Description`.

Mirage's `VFS.md` also has a layout section for integrations with their own structure (Gmail's labels and dates, for
example). `await source.LayoutAsync()` returns that part, at most 4,000 characters, or `null`. It is the server's text,
untrusted, and its paths are Mirage's: give it to `AgentVfsOptions.PathLayouts`, which fences and cleans it:

```csharp
var options = new AgentVfsOptions();
if (await source.LayoutAsync() is { } layout)
{
    options.PathLayouts["/mnt/notion"] = layout;
}

shell.Fs.WriteAllText("/VFS.md", shell.VfsMarkdown(options));
```

Mount, register programs and write `/VFS.md` before you create the tool (`ShellFunction`, `TopwaterShellExecutor`): the
tool description is built once, then.

<!-- site:skip -->
## Contract tests

`tests/Topwater.Tests/MirageTests.cs` runs the mount against a fake server in every build, and against a real one when
`TOPWATER_MIRAGE_URL` and `TOPWATER_MIRAGE_TOKEN` are set (otherwise those tests return at once). They need no paid
account: each test creates its own workspace with Mirage's `ram` integration at `/` and `disk` at `/d` (a temporary
folder), checks the version, listing, stat, read, write, mkdir, rename, delete, conflicts and error texts, and deletes
the workspace.

```bash
MIRAGE_AUTH_MODE=token MIRAGE_AUTH_TOKEN=test HOME=/tmp/mirage-home \
  ~/mirage-venv/bin/python -c 'import uvicorn; from mirage.server.app import build_app; uvicorn.run(build_app(), host="127.0.0.1", port=8765)' &
TOPWATER_MIRAGE_URL=http://127.0.0.1:8765 TOPWATER_MIRAGE_TOKEN=test dotnet test -c Release --filter MirageTests
```

Run them before adding a version to `SupportedVersions`.

<!-- /site:skip -->

## Limits

| Limit | Value |
|---|---|
| One request | 60 s (`Timeout`); retried on 429 and 503, and listings, stats and reads also on 5xx or no answer |
| One JSON answer | 32 MB |
| A read | the shell's file size limit, asked of Mirage with `size` |
| Entries listed | the mount framework's budget; stats eight at a time |
| A version | 200 characters, longer ones hashed |
| Layout text | 4,000 characters; `VFS.md` read at most 256 KB |
| Description | 150 characters, cleaned |
