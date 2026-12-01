# Command line and MCP server

`topwater` is the simulated machine as a program: a shell in your terminal, and an MCP server that gives any MCP
client (Claude Desktop, Claude Code, Cursor, VS Code) a sandboxed `bash` tool with no code.

- [Install](#install)
- [Commands](#commands)
- [Options](#options)
- [MCP server](#mcp-server)
- [Adding to a running session](#adding-to-a-running-session)
- [Docker](#docker)
- [What touches your computer](#what-touches-your-computer)

## Install

As a .NET tool (needs .NET 10 or later):

```bash
dotnet tool install -g Topwater.Cli --prerelease
```

As a standalone binary, no .NET needed. Releases from `0.1.0-preview.3` on carry binaries for Linux, macOS and
Windows (x64 and arm64); until that release is out, use the .NET tool or build from source.

```bash
curl -fsSL https://gr-ant.github.io/Topwater/install.sh | sh          # Linux, macOS: installs to ~/.local/bin
```

```powershell
irm https://gr-ant.github.io/Topwater/install.ps1 | iex               # Windows: then topwater works in PowerShell and CMD
```

The scripts check the download against the release's `SHA256SUMS`. `TOPWATER_VERSION` picks a release tag and
`TOPWATER_INSTALL_DIR` the folder. The binaries are also on the [releases
page](https://github.com/gr-ant/Topwater/releases).

From source: `dotnet run --project src/Topwater.Cli -- run "ls /"`.

## Commands

```bash
topwater                                      # an interactive shell on a fresh machine
topwater run "ls -la /etc | head"             # one command; its exit code is passed through
topwater mcp --state ~/.topwater/m.topwater   # an MCP server over stdio; the machine is kept across restarts
topwater snapshot info machine.topwater
topwater replay run.topwater                  # re-run a recorded session and report what differs
```

| Command | What it does |
|---|---|
| `topwater` or `topwater shell` | An interactive shell: prompt, line editing, history, Ctrl+C stops the running command, `exit` or Ctrl+D quits. Output is the text the model would get, `[exit code N]` and limit notes included. With stdin piped, runs it as one script |
| `topwater run "<cmd>"` | Runs one command. stdout and stderr go to yours, and the exit code is passed through. Several words are joined with spaces and parsed by the shell, like `ssh` |
| `topwater mcp` | An [MCP server](#mcp-server) over stdio with one tool, `bash` |
| `topwater snapshot save FILE` | Builds a machine from the options (for example `--import`) and writes it to FILE |
| `topwater snapshot load FILE` | An interactive shell on FILE. FILE is not changed |
| `topwater snapshot info FILE` | Checks FILE and prints its creation time, user, files and session size, and for a recording its calls |
| `topwater export FILE` | Writes the machine the options give (`--state`, `--from`, `--import`) to FILE as a [`.topwater` file](snapshots-and-recordings.md#the-file-format). A source with history (a recording, or an older `.jsonl` one) keeps it, which also converts old recordings |
| `topwater import FILE --state STATE` | Checks FILE (a `.topwater` file, a snapshot or an older `.jsonl` recording) and writes its machine to STATE. For a recording that is the machine after its last call |
| `topwater replay FILE` | Replays a recording on a fresh machine and prints the report. Exit code 0 when every call matches, 1 when one does not. A run without a virtual clock is compared with `ReplayNormalizers.Volatile` |
| `topwater mount ...` | Adds a host folder or file, a download, a site, a host program or an MCP server to a [running session](#adding-to-a-running-session) |
| `topwater unmount WHAT` | Takes away what `mount` added: a machine path, a program name or a site |
| `topwater mounts` | Lists what `mount` added to a running session |
| `topwater changes PATH [--apply\|--discard]` | Shows, applies or discards the agent's changes in a staged mount |

## Options

Every command takes the same options:

| Option | Effect |
|---|---|
| `--state FILE` | Load the machine from FILE if it exists. Save it after every command (through a temporary file) and on exit. If FILE's folder cannot be written, `shell`, `run` and `mcp` stop at start (exit code 2); a save that fails later makes them exit with 1 |
| `--from FILE` | Start from FILE when there is no `--state` file yet. FILE is never written |
| `--import HOST:PATH` | Copy a host file or directory into the machine at start, owned by the agent. A copy, not a mount; symlinks are skipped. Refused if it would not fit on the simulated disk. Repeatable |
| `--export PATH:HOST` | Copy PATH out to the host on exit. Overwrites same-named files, deletes nothing, never writes through a host symlink or outside HOST. Repeatable |
| `--timeout SECONDS` | Time limit for one command (default 120) |
| `--disk MB` | Size of the simulated disk (default 128) |
| `--session NAME` | `shell` and `mcp` only: listen for [`topwater mount`](#adding-to-a-running-session) under NAME (letters, digits, `.`, `-`, `_`) |
| `--allow-mount DIR` | `shell` and `mcp` only: `topwater mount` may copy or mount host paths only inside DIR, after following links. Repeatable; without it, any path you name |

State files, snapshots and recordings are all `.topwater` files, and older snapshot zips load as they are. A
recording is refused as `--state`, because the state file is rewritten as the machine alone and the history would be
lost: start from it with `--from`, or copy its machine to a new state file with `topwater import`.

## MCP server

`topwater mcp` serves one tool, `bash`, with one string argument `command`. The name, schema and output text are
those of `BashTool`, `[exit code N]` and limit notes included. The description is `BashTool`'s without the last
sentence about the app's own programs, since the standalone server has none. Calls run one at a time. Logs go to
stderr. When its input closes, the server answers every request it has already read, then stops, so a script can pipe
requests in and close the pipe.

Claude Desktop (`claude_desktop_config.json`, under Settings > Developer > Edit Config):

```json
{
  "mcpServers": {
    "topwater": {
      "command": "/Users/you/.dotnet/tools/topwater",
      "args": ["mcp", "--state", "/Users/you/.topwater/machine.topwater"]
    }
  }
}
```

Use the full path to the binary (`~/.dotnet/tools/topwater` for the .NET tool, `~/.local/bin/topwater` for the
install script, `%USERPROFILE%\.dotnet\tools\topwater.exe` on Windows): desktop apps often do not see your shell's
`PATH`. Leave out `--state` for a fresh machine every time the app starts. Cursor, VS Code and other clients take the
same `command` and `args`.

## Adding to a running session

Experimental. `--import` copies files in when the machine starts. To add things while the agent works, start the
machine with a session name, then run `topwater mount` from any terminal of yours:

```bash
topwater mcp --session work --state ~/.topwater/work.topwater          # in the MCP client's config
topwater --session work                                                # or an interactive shell

topwater mount ~/projects/api:/mnt/api                    # a folder, read-only, read from your disk as the agent goes
topwater mount ~/projects/api:/home/agent/api --copy      # a copy the agent can change; your folder is untouched
topwater mount ~/notes:/mnt/notes --staged                # the agent's changes wait for you
topwater changes /mnt/notes                               # ... list them, then --apply or --discard
topwater mount --url https://example.com/spec.pdf /home/agent/   # download a copy
topwater mount --url https://docs.example.com --live      # let the agent's curl and wget GET from that site
topwater mount --program jq                               # a program from your PATH, run in bubblewrap
topwater mount --mcp notes -- /usr/bin/my-mcp-server      # a stdio MCP server, run in bubblewrap
topwater mount --mcp fs --unsandboxed --env NPM_CONFIG_CACHE -- npx -y @modelcontextprotocol/server-filesystem /data
topwater mounts                                           # what you added
topwater unmount /mnt/api                                 # take it away again
```

`--session` is needed only when several sessions run; with one, the commands find it. The agent learns about each
change at the start of its next command's output, such as `[the user mounted a folder from their computer at /mnt/api,
read-only]`, and `mount` in the machine lists the mounted folders. A request waits for the command that is running,
so a command sees the machine as it was when it started; `topwater mount` waits up to 5 minutes for the answer.

| Kind | Copy | Live |
|---|---|---|
| Folder | `HOST:PATH --copy` | `HOST:PATH` read-only (default), `--staged`, or `--live` (the agent's changes are written to your folder after every command) |
| File | `HOST:PATH --copy` | not offered: mount its folder |
| URL | `--url URL PATH` downloads it (PATH ending in `/` keeps the URL's file name) | `--url URL --live` adds an https site to the agent's web access, GET only |
| Program | | `--program NAME[=PROGRAM]` registers a [host program](programs.md#real-host-programs) |
| MCP server | | `--mcp NAME -- COMMAND [ARGS...]` mounts a stdio [MCP server](programs.md#mcp-servers) as the program NAME |

- **Folders and files.** Copies and mounts read only regular files and directories: symbolic links, FIFOs and devices
  are skipped, never followed or opened, and so are names a file can't have in the machine's sources (a `\`; on
  Windows also reserved names), each with a line saying so. HOST is resolved with every link followed before it is
  checked against `--allow-mount`. A copy is refused past the simulated disk's free space, 100,000 entries or 64
  directories deep; a mount lists lazily, within the [mount limits](mounts.md#safety-and-limits). The machine path must
  be absolute, free of control characters and outside `/bin`, `/sbin`, `/usr`, `/lib*`, `/etc`, `/proc`, `/dev` and
  `/sys`, and a copy never writes through a symbolic link already in the machine (the agent may have made one to steer
  it). A mount point must be missing or an empty directory. The agent sees the folder's name (`local-folder:api`),
  never its host path. `unmount` of a copy deletes it from the machine; of a staged or live mount with changes waiting,
  it is refused until you apply or discard them.
- **URLs.** A download is http or https without a user name in the URL, follows at most 10 redirects (never from
  https to http), stops after 60 seconds and at the free disk space. Loopback, private and link-local addresses (such
  as the cloud metadata address 169.254.169.254) are refused, whether a redirect or a public-looking name
  (`127.0.0.1.nip.io`) leads there. The one exception is a URL whose host you typed as a local address itself or as
  `localhost`, at the port you typed: `http://localhost:8000/report.csv` and `http://192.168.1.20/x` work, but not a
  redirect from there to another host or port. A file name taken from the URL that holds a control
  character or `/` becomes `download`. `--live` takes https sites only, since the machine's [web policy](web.md) can't
  allow plain http for one site alone, and the policy still refuses private and loopback addresses.
- **Programs and MCP servers** run under [bubblewrap](programs.md#real-host-programs). They see a private folder (for a
  program, a copy of the agent's home; for an MCP server, an empty temporary folder that is its `HOME`), `/usr`, `/bin`,
  `/lib*` and a few files from `/etc`, read-only; not your home directory or the rest of your disk. A program gets
  [the environment host programs get](programs.md#real-host-programs); an MCP server gets only `PATH`, `HOME`, `TMPDIR`
  and `LANG`. `--env VAR` (repeatable) adds VAR with its value from the terminal you run `topwater mount` in, so a
  token reaches the one server that needs it. A program the agent drives freely (`sh`, `python3`, `node`) hands what
  you pass to the agent: `--env TOKEN` on one of those gives the agent the token. The network depends on one option:

  | Option | What the program can reach |
  |---|---|
  | none | no network at all |
  | `--network` | the public internet, through a network namespace of its own made by [pasta](https://passt.top) (the `passt` package), with nftables rules loaded in that namespace before the program starts. They refuse every address of this computer (all interfaces, IPv4 and IPv6, such as `docker0` and VPN addresses) and every network it is directly on, as each interface's prefix (your LAN's subnet, its IPv6 /64, so neighbours with global IPv6 addresses and a rotated temporary address too; a prefix shorter than /8 or /32, as some VPNs set, is refused as its address alone). They also refuse every non-public range: loopback, private (10/8, 172.16/12, 192.168/16), shared 100.64/10, link-local 169.254/16 (cloud metadata), 0/8, 192.0.0/24, 198.18/15, multicast and reserved, `::1`, `fc00::/7`, `fe80::/10`, `fec0::/10` and IPv4-mapped IPv6. So no `localhost` service, no service on any of your addresses, nothing on the networks you are on, and no abstract Unix sockets (X11, D-Bus). Still reachable: any public address that isn't on one of your networks, including networks a VPN routes to through public addresses. Name lookups go to your upstream DNS servers (behind systemd-resolved's 127.0.0.53, the ones it forwards to) on port 53 only, through a resolv.conf of the sandbox's own; a server that is this computer's own address is not used, and when none is left, `topwater mount` warns that names won't resolve. The rules follow the addresses the computer has when the program (or MCP server) starts. Nothing is forwarded into the sandbox, and the program runs in a user namespace of its own, which can't change the rules. Refused when pasta or `nft` (the `nftables` package) is missing, or the rules can't be loaded |
  | `--host-network` | **your** network namespace, as if it ran in your session: every service listening on `localhost` (development servers, databases, admin ports), abstract Unix sockets such as the X11 display (`@/tmp/.X11-unix/X0`, so it can read the screen and send keystrokes to your desktop) and your local network. Only for programs you trust with that |
  | `--unsandboxed` | no sandbox: everything your user can do, files included. An MCP server started this way gets `PATH`, `HOME`, `LANG` and the `--env` variables, not the rest of the session's environment (on Windows, the whole environment) |

  bubblewrap needs Linux; on macOS and Windows, `--unsandboxed` is the only choice and you make it each time. A program
  doesn't take the place of a command the machine has (`ls`, `git`) unless you add `--replace`. An MCP server's tools
  are mounted only when the server marks them read-only (`readOnlyHint: true`): there is no one to approve each call,
  so tools that change things, even only by adding (`send_email`, `create_issue`), are left out (`topwater mount` says
  which) unless you pass `--trust-tools`.
- **Labels.** `--label public|private|untrusted|untrusted-private` sets the [label](labels.md) of what a folder or
  download brings in. Folders and files default to public, downloads and sites to untrusted. A site is never labeled
  below untrusted: `--label` there can only add `private`. The CLI's own machine doesn't track labels; they matter
  when the state file is loaded into an app that does.
- **What is kept.** Copies and downloads are files in the machine, saved with `--state`. Mounts, sites, programs and
  MCP servers last until the process exits; a mount saved in the state file comes back unavailable (`mount` says so)
  until you mount it again. Programs and MCP servers are stopped when the session ends, before the last save.
- **What you are shown.** Names that come from the machine, a source or a server (the agent's file names in `topwater
  changes`, an MCP server's tool names, error text) are printed as they are when plain, and quoted like bash's `$'...'`
  when they hold control, zero-width or bidirectional characters, so they can't move the cursor, clear the screen or
  fake a line in your terminal.

**Only you can do this, not the agent.** The session listens on a Unix domain socket,
`$XDG_RUNTIME_DIR/topwater/NAME.sock` (else `~/.topwater/run/`; `%LOCALAPPDATA%\topwater\run` on Windows), in a
directory that must be a real directory, owned by you, that no other user can open (mode 700). The session checks
that before it listens and `topwater mount` before it connects, and both refuse otherwise. The socket itself is mode
600. Each side then checks the other's user id (`SO_PEERCRED` on Linux, `getpeereid` on macOS) and refuses any user
but its own, including when the id can't be read. On Windows there is no such check: the folder relies on
`%LOCALAPPDATA%`'s access list, which gives only you access. The agent's `bash` runs in the simulated machine, which
has no sockets, no host files and no `topwater` command, so nothing it types or writes can reach the socket; a program
you add runs in bubblewrap, which shows it neither the socket nor its folder. A session name is not a secret, and
guessing one gains nothing. Anything running as your user can use the socket, as it could edit your files anyway. In
Docker, run `topwater mount` inside the container (`docker exec CONTAINER topwater mount ...`) with paths the
container can see.

Notes to the agent are ordinary lines at the start of the tool output. A command can print a line that looks like
one, so they tell the agent what changed but are not proof; names in them are quoted like `$'...'` when they hold a
line break or other control character, so one note is always one line.

## Docker

From `0.1.0-preview.5` on, each release is also a container image, `ghcr.io/gr-ant/topwater`, for linux/amd64 and
linux/arm64. Tags: the version (`0.1.0-preview.10`), `preview` for the newest release, and `latest` for the newest
release without a preview suffix (there is none yet, so use `preview`).

```bash
docker run -it --rm ghcr.io/gr-ant/topwater:preview                          # an interactive shell
docker run --rm ghcr.io/gr-ant/topwater:preview run "ls -la /etc | head"
docker run -i --rm ghcr.io/gr-ant/topwater:preview mcp                       # the MCP server over stdio
```

The entrypoint is `topwater`, so the arguments are the [commands](#commands) and [options](#options) above; with none
it opens a shell. `-i` keeps stdin open, which the MCP server and piped scripts need, and `-t` gives the shell a
terminal.

The image runs as a non-root user (`app`, uid 1654) in `/data`, which that user owns, so relative paths such as
`--state machine.topwater` land there. Keep the machine across runs in a named volume:

```bash
docker run -i --rm -v topwater:/data ghcr.io/gr-ant/topwater:preview mcp --state machine.topwater
```

For a host folder instead, on Linux add `--user "$(id -u):$(id -g)"` so the container can write it and the files are
yours: `docker run -i --rm --user "$(id -u):$(id -g)" -v ~/.topwater:/data ...`. `--import` and `--export` take paths
inside the container, so mount the host folder first: `-v "$PWD:/work" ... run --import /work/src:/home/agent/src`.

MCP clients start the container as the server. Claude Desktop (Cursor takes the same `command` and `args`):

```json
{
  "mcpServers": {
    "topwater": {
      "command": "docker",
      "args": ["run", "-i", "--rm", "-v", "topwater:/data", "ghcr.io/gr-ant/topwater:preview", "mcp", "--state", "machine.topwater"]
    }
  }
}
```

VS Code (`.vscode/mcp.json`):

```json
{
  "servers": {
    "topwater": {
      "type": "stdio",
      "command": "docker",
      "args": ["run", "-i", "--rm", "-v", "topwater:/data", "ghcr.io/gr-ant/topwater:preview", "mcp", "--state", "machine.topwater"]
    }
  }
}
```

Leave out `-v` and `--state` for a fresh machine every time. The image is the release's standalone Linux binary on
Ubuntu's chiseled .NET base (no shell, no package manager; about 50 MB), and the container sees no host files except
the ones you mount. Each image has a signed build provenance attestation:
`gh attestation verify oci://ghcr.io/gr-ant/topwater:0.1.0-preview.10 -R gr-ant/Topwater`. To build it yourself, see
[`docker/Dockerfile`](../docker/Dockerfile).

## What touches your computer

- **The machine is simulated.** It is an interpreter and an in-memory filesystem inside the `topwater` process.
  No command starts a process on your computer, there is no network and no host programs, and nothing the model
  types reads or writes your files.
- **The host is touched only where you say so on the command line.**
  - `--state` and `--from` read the file, checked as [untrusted](snapshots-and-recordings.md#loading-untrusted-files).
    `--state` also writes it.
  - `--import` copies into the machine at start. Everything you import is visible to the model, so do not import
    secrets.
  - `--export` copies out at exit. Whatever the model wrote there lands on your disk, so treat it like any download.
  - [`topwater mount`](#adding-to-a-running-session), only for a session started with `--session`, copies or mounts
    what you name, and `--live` mounts and `--unsandboxed` programs act on your computer as you; `--host-network`
    programs reach your `localhost` services and desktop session.
- **Limits stop runaway commands:** 120 s per command, a 128 MB disk, and the other [limits](limits.md).
- **The process has your permissions,** as any program does. The sandbox is the interpreter, not an OS-level jail.

None of these commands is reachable from the agent's `bash` tool, and none touches Docker. Container images are made
from code with [`Topwater.Containers`](containers.md).
