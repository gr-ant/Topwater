# Changelog

Topwater is in preview: APIs and file formats may change between previews. The packages are on NuGet, PyPI and npm
(from 0.1.0-preview.4 for PyPI and npm).

## Unreleased

### Agents in a file (new, TypeScript)

- One YAML file describes an agent: model, machine, tools written in bash, MCP servers, approvals, checks it has to pass before it is
  done, and limits ([docs/agents.md](docs/agents.md)). `spec/agent` has the schema and the cases every engine has to pass;
  `agent/typescript` is the first engine, with a command line. It is not on npm yet. The agents on tpwtr.com run on it.

### Website

- https://tpwtr.com/agents, /machines and /shared, with a GitHub sign-in: machines that last, with starting files and a list of
  sites they may reach; agents with a free model, a machine and MCP servers; and encrypted secrets that are put into requests
  on the way out and that neither the machine nor the model sees. What is stored is described in `docs/accounts.md`.
- Those pages have a sidebar, with tools as a section of their own: a command or an MCP server is saved once and chosen in each
  agent's settings, and can ask a person before each use. Forms slide in over the page, and a
  machine has tabs for its terminal, files, history, secrets and agents. A secret is attached to machines (any call from there) or
  to agents (their own calls only), or to everything.
- The visualizer's copy of d3 is checked against its known hash before it runs.
- Opening https://tpwtr.com/new or a machine's address in a browser shows a terminal on that machine. Agents and `curl` get plain
  text as before. JSON answers also say the current folder and how many calls are left.
- The documentation is at https://tpwtr.com/docs/, built from `docs/`. New pages: a bash tool for .NET agents, a comparison with
  just-bash, Mirage and containers, and a PowerShell guide. The existing pages were reviewed and wrong claims corrected: the Graph
  connector covers OneDrive and SharePoint only, and the Mirage connector has not been tried with a real service.
- The site is now https://tpwtr.com, and the old `gr-ant.github.io/Topwater` links redirect there. Its first page shows every
  way to install Topwater, a setup prompt to paste into a coding agent, the live terminal, and a tour of the features.
- https://tpwtr.com/~ is a machine of your own that stays in your browser, for you or for an agent that drives one:
  `topwater.run`, `upload`, `download` and `reset` in the page. `download` now also takes a folder, and `upload` is new.
- A pretend SharePoint site beside a terminal on the front page: a document library and a list that change as you type, with
  the connector's own rules.

### Fixed (all three)

- `grep -E` no longer warns about a `*`, `+` or `?` inside brackets, as in `(^|[ |*])x`.

### Fixed (Python and TypeScript)

- `declare -g` inside a function sets the global when a local of the same name hides it, as in bash and in .NET; it
  used to set the local.

### Changed (.NET)

- On .NET 8, `Topwater.AI`, `Topwater.Agents`, `Topwater.Mcp` and `Topwater.Mcp.Server` bring `System.Text.Json` 10.0.16, which closes
  two denial of service holes (CVE-2026-128145, CVE-2026-136570). On .NET 10 the fix comes with .NET itself: update to 10.0.16.
- A command that keeps the files it reads (`sort`, `paste`, `column`, `comm`, `join`, `jq`, `base64`, `od`, `cmp`, `bc`)
  now counts every file but the one it is working on against `MaxStringBytes`, and stops with `sort: input too large`;
  `sort f f ...` with twenty copies of an 18 MB file used to grow to 4.7 GB. `tar c` and `zip`, which build the
  archive in memory, count the files they archive against `MaxFileSystemBytes` (30 copies of a 21 MB file grew to
  2.8 GB). `wc`, `head`, `tail` and `sed` now read one file at a time and keep none. A script run from a
  file or standard input (`bash f`, `source`, `.`, `pwsh -File`) counts its text the same way (`script too large`).
  `head` and `tail` of several files print a header for each file operand, as GNU does, even when another could not
  be read. Python and TypeScript count none of these.
- Memory, steps and nesting of a call go through one budget (`docs/limits.md`, "How .NET enforces them"). What
  changes: `od`, `xxd`, `cmp`, `strings`, `rmdir -p` and git's walks now stop at the call's time limit and at
  `timeout`; `grep`'s match timeout is the time the call has left, not 5 s; commands that run commands (`timeout`,
  `xargs`, `env`, `command`, `time`, `sudo`) nest at most 256 deep (`maximum nesting level exceeded`), where 5,000
  nested `timeout`s overflowed the stack; function calls don't count toward it. awk's `printf` and `sprintf` refuse a width or precision past the string limit
  before making it, `cut -c 1-999999999` no longer builds a set of every position, `head -c` of a pipe holds one piece
  instead of what it prints, and `bc` prints a decimal result (`scale=99999; sqrt(2)`) in a second instead of 12 s.
- **Standard input for a call.** `Shell.RunAsync(commandLine, stdin, cancellationToken)` runs a command line with
  `stdin` (`ReadOnlyMemory<byte>`, any bytes, at most `MaxStringBytes`) as its standard input, read as a pipe is. The
  token has no default, so `RunAsync(commandLine, default)` still picks the overload without input. A recording shell
  refuses it (`InvalidOperationException`), since a recording holds command lines only. An overload with a `DataLabel` (`TW006`) labels
  input from an untrusted or private source; without it the input is trusted and public.
- `declare -g` inside a function now sets the global when a local of the same name hides it, as in bash; it used to
  set the local. Python and TypeScript do the same now (see Fixed).
- Array literals (`a=(...)`, `a+=(...)`, `declare -A m=(...)`) now count toward `MaxStringBytes` like scalars, so
  `a=("$s")` with a value past the limit now stops with `value too large` where it used to pass.
- **`yes`** (C# only): prints its arguments, or `y`, until its reader goes (141), the call's time limit or the output
  limit stops it.
- **Pipelines stream.** The stages of a pipeline run concurrently over 64 KiB pipes instead of each running to the end
  into a buffer, so `seq 1 1e12 | head -1` and `while :; do echo y; done | head -3` print and stop as in bash. A stage
  that writes after its reader has gone ends with status 141 (SIGPIPE), which `PIPESTATUS` and `pipefail` report; a
  program killed that way ends alone, a builtin's write ends its whole stage. The stages take turns (one runs until it
  waits on a pipe), so a run, its stderr order and its replay are the same every time. Each stage but the last is still
  a subshell, and the last still runs in the current shell. A waiting stage holds no thread, and a pipeline costs about
  what it did before. `cat`, `head`, `tr`, `cut`, `awk`, `grep` and `sed` read standard input as it arrives, so
  `yes | grep -m1 y` or `yes | sed 1q` end the writer with 141 as in bash, and `seq` prints as it goes (no 1M cap,
  except with `-w`). Commands that read all of their input still hold it; that, and what pipes hold past 64 KiB, count
  together against `MaxStringBytes` for the whole call. A pipeline has at most `MaxPipelineStages` (256) commands. With
  labels on, a stage starts with the label of what was written to it so far, and what it reads later joins in as it
  reads. Python and TypeScript are unchanged.

## 0.1.0-preview.10 (2026-11-30)

### Added (.NET)

- **PowerShell in the machine** (`TW016`, experimental, new package `Topwater.PowerShell`).
  `shell.RegisterPowerShell()` adds a `pwsh` program: `pwsh -c '...'`, `pwsh -File x.ps1 args` or `pwsh x.ps1`.
  PowerShell's own parser (`System.Management.Automation`, MIT) reads the script and Topwater runs a subset of the
  language and about thirty cmdlets on the machine's files, mounts and programs, under the shell's limits, labels,
  approvals and audit trail. A real PowerShell runspace was tried first and rejected: in its most restricted mode a
  script could still read and write host files through `[xml]`, and neither catastrophic regular expressions nor
  memory could be bounded. See [docs/design/powershell.md](docs/design/powershell.md).
- **`Topwater.Mcp.Server` is published on NuGet** (`TW004`, experimental): its security review is in
  [docs/design/mcp-server-security-review.md](docs/design/mcp-server-security-review.md). From that review: calls waiting
  for an effect approval hold at most half the call slots, and past that the effect is refused without asking; a store
  that cannot be read now fails the call instead of replacing the saved machine with a fresh one; with Entra ID the
  tenant and object ids must come from one signed-in identity; setup that runs out of time gives the documented
  "could not be prepared" refusal. Copilot Studio is a target but has not been tried yet.
- **Add to a running session: `topwater mount`** (experimental). Start `topwater mcp` or `topwater shell` with `--session NAME`, then
  from any of your terminals: `topwater mount ~/proj:/mnt/proj` (read-only, or `--staged`, `--live`, `--copy`),
  `--url URL PATH` (a download) or `--url URL --live` (the site for the agent's curl and wget), `--program NAME` (a
  host program in bubblewrap) and `--mcp NAME -- COMMAND` (a stdio MCP server with a minimal environment; tools not
  marked read-only only with `--trust-tools`). Programs have no network unless `--network` (the public internet only:
  a network namespace of their own made by pasta, with nftables rules that refuse this computer's addresses and every
  private, loopback and link-local range) or `--host-network` (your network namespace, localhost and X11 included); `--env VAR` passes one variable, `--replace` lets a program take a
  command's place, `--unsandboxed` drops bubblewrap. `topwater unmount`, `topwater mounts` and `topwater changes PATH
  --apply|--discard` go with it. The agent's next output starts with a line saying what was added. The session
  listens on a Unix socket in a directory that must be yours alone; both sides check the other's user id
  (`SO_PEERCRED`, `getpeereid`), so the agent and other users can't reach it, and `--allow-mount DIR` bounds the host
  paths. Names from the machine are escaped before they reach your terminal. See
  [docs/cli.md](docs/cli.md#adding-to-a-running-session).
- **`TopwaterMachines` in `Topwater.Mcp.Server`** (`TW019`, experimental) changes one caller's machine between its
  calls, for an operator endpoint with its own authentication: audited as tool `host_mount`, with a note for the
  model's next output. See [docs/mcp-server.md](docs/mcp-server.md#changing-a-machine-while-it-runs).
- **Python in the machine** (`TW018`, experimental), in the new `Topwater.Python` package:
  `new Shell().RegisterPython()` adds `python3`, real CPython 3.14.8 compiled to WebAssembly (bashkit's build, pinned
  by SHA-256) and run in-process with Wasmtime 50 over Topwater's own WASI implementation. `python3 -c`, scripts,
  `-m`, stdin and the standard library work on the machine's files as the agent's user, under the call's time limit,
  cancellation, a memory cap (`PythonOptions.MaxMemory`, 256 MB), the disk cap, the output limit, labels and the audit
  trail. No host file, socket, process or thread is reachable, and there is no network: `urllib` and friends fail
  with a connection error. `TopwaterSkillScriptRunner` runs `.py` skill scripts through it. The first registration in
  a process compiles the interpreter (seconds; `PythonOptions.CacheDirectory` keeps it between processes); each call
  then takes a few milliseconds. The package is 10 MB and depends on `Wasmtime` (native libraries per platform). A new
  corpus area, `python`, records 82 cases from `python3` on Ubuntu 24.04. See [docs/python.md](docs/python.md).
- **A real SQL database in the machine** (`TW017`, experimental). The new `Topwater.Sqlite` package adds `sqlite3`:
  `new Shell().AddSqlite()`. It is real SQLite (through SQLitePCLRaw), run in process on database files that live in
  the machine's filesystem: the file is loaded with `sqlite3_deserialize` on SQLite's `memdb` VFS and written back whole
  when the command ends, only if it changed, so what the agent writes is a real SQLite file and a real one put into the
  machine opens. SQL arguments, stdin, `:memory:`, ten output modes and the dot-commands agents use (`.tables`,
  `.schema`, `.import`, `.read`, `.dump`, `.output`, `.mode`, `.headers`, ...) behave as sqlite3 3.45.1 does on
  Ubuntu 24.04 (63 recorded corpus cases). Nothing reaches the host: `ATTACH`, `.import`, `.read`, `.output`, `.open`
  and `.save` use machine files, `.shell` runs the machine's bash, and `VACUUM INTO`, extensions and the pragmas that
  touch process-wide state are refused; pragmas are an allowlist, SQLite keeps its temporary data in memory, and it runs only on the bundled
  e_sqlite3, whose lockdown each connection reads back. The call's time limit and cancellation, a 256 MB memory budget
  counted per connection (with a 1 GB process-wide backstop), streaming `.import`, `MaxStringBytes` per value and the disk cap apply, and labels, approvals,
  mounts and the audit trail see the file's read and write like any command's. See [docs/sqlite.md](docs/sqlite.md).
- In `spec/`, an option without `ports` takes its command's.
- **One machine per agent session, saved with the session** (`TW014`, experimental). `TopwaterSessionMachines` in
  `Topwater.Agents` gives each Agent Framework `AgentSession` its own Topwater machine:
  `var machines = new TopwaterSessionMachines("machines")` and `tools: [machines.AsAIFunction()]`. The tool finds the
  running session through the framework's `AIAgent.CurrentRunContext`. The session's `StateBag` holds only a random
  machine id with an HMAC-SHA256 over the id and the owner (`Owner`, from your own context); the machine is saved to
  an `IShellStore` after every call and comes back after `SerializeSessionAsync`/`DeserializeSessionAsync` or a
  workflow checkpoint restore, with its files, working directory, variables, history, labels and staged mount changes.
  Live mounts are attached again from the template (`Configure`), never saved. An edited, made-up, foreign-owner or
  other-key id, a missing store entry or a snapshot that fails the limits gives a fresh machine and a logged warning,
  never someone else's machine; a saved machine that fails to load is set aside, not overwritten. The store keeps
  the latest machine only, not one per checkpoint. A failed save is logged as an error and the call's result says so.
  `examples/SessionMachines` runs offline. See [docs/session-machines.md](docs/session-machines.md).
- `IShellStore` and `FileShellStore` (`TW004`) moved from `Topwater.Mcp.Server` to `Topwater` (namespace `Topwater`),
  so the HTTP MCP server and session machines share one store. The MCP server is unreleased; code that used them only
  needs `using Topwater;`.
- **Purview sensitivity labels as Topwater labels** (`TW015`, experimental). `GraphOptions.SensitivityLabels` maps
  your tenant's Microsoft Purview sensitivity label ids to `DataLabel`s: with labels on, the first read of a Word,
  Excel, PowerPoint or PDF file in a Graph mount asks Graph for its labels (`extractSensitivityLabels`, cached per file
  content) as it downloads it, and the file gets the mapped label joined with the mount's. An unmapped label, an
  error, a 423, a malformed or oversized answer or a lookup over 10 seconds makes the file `LabelOptions.DefaultLabel`
  (private). Built on per-file labels for any mount source (`ILabeledSource`); mounts whose source labels nothing are
  unchanged. Tested against the answer shapes Microsoft Learn documents, not yet against a real tenant; not a
  compliance control. See [docs/connectors/purview-labels.md](docs/connectors/purview-labels.md).
- **Agent Skills scripts in the shell** (`TW013`, experimental). `TopwaterSkillScriptRunner` in `Topwater.Agents` is
  a script runner for Agent Framework's `AgentSkillsProvider`:
  `new AgentSkillsProvider("skills", new TopwaterSkillScriptRunner(shell).RunAsync)`. It runs a skill's scripts in a
  Topwater shell instead of host processes. The skill's folder is copied read-only to `/skills/<name>/` with a label
  you choose (trusted and public by default), bounded in files, bytes and depth, without following links, and copied
  again only when its content changes. Arguments must be a JSON array of strings and each reaches the script as one
  literal word. The shell's limits, effect approvals, labels, audit trail and call lock apply. `.sh` scripts run in
  Topwater's bash; Python, Node and PowerShell scripts run only through a `python3`, `node` or `pwsh` you register
  (for example a host Python in bubblewrap), otherwise they fail with `command not found` (127): Topwater is not a
  Python sandbox. `examples/AgentSkills` runs one offline. See [docs/agent-skills.md](docs/agent-skills.md).
- **Output overflow** (`TW010`, experimental). With `ShellOptions.OutputOverflow` set, a standard output or error that
  the bash tool's text cuts (past 30,000 or 5,000 characters) is saved in full to `/tmp/.output/N.out` or `N.err` in
  the machine, and the cut note names the file and its size and says to read it with `head`, `grep` or `sed`. The ring
  keeps `Keep` files of at most `MaxBytes` each, drops the oldest, counts against the disk limit (a full disk shows the
  plain note), gives each file the output's label, and is left out of snapshots, saves, forks and recordings;
  `Restore` empties it. The audit record's `tool_output_sha256` covers the note. Off, nothing changes, and
  `ShellResult.ToToolOutput` is unchanged. No claim yet that models do better with it. See
  [docs/output-overflow.md](docs/output-overflow.md).

### Changed (.NET)

- `--import` reads through `LocalFolderSource`. A FIFO or device in the folder is skipped instead of blocking the
  start. A file or folder inside whose name has a `\` (on Windows also a reserved name, a `:` or a trailing dot or
  space) is skipped with a warning on standard error; before, a `\` name was copied. A copy is now refused past
  100,000 entries, 64 directories deep, or through a symbolic link already in the machine (a state file the agent wrote
  may hold one).

### Fixed (all ports)

- Adding or removing a name in a directory now changes the directory's modification time, as on Linux: `mv` (both
  directories), `rm`, `rmdir`, `cp` making a new file, `sed -i`, and git checking out, resetting or removing files.
  Writing into an existing file (`>`, `>>`, `cp` onto a file) no longer does. A snapshot of a machine with mounts no
  longer changes the time of the mount's parent.

### Fixed (.NET)

- `timeout` now ends a command waiting on a slow mounted source: the fetch before and after a command takes the
  command's token, and `timeout` no longer fetches its command's files before its timer starts. `timeout 1 cat
  /mnt/slow/file` used to wait for the source, up to the call's time limit.
- The process-wide cache of compiled patterns (`[[ =~ ]]`, `case`, `${var#pattern}`, word splitting, and pwsh's
  operators) no longer keeps patterns longer than 4,096 characters: a call that matched many large patterns left them in
  memory after it ended, outside any call's limits. They are built each time instead.

## 0.1.0-preview.9 (2026-11-30)

### Added (.NET)

- **Mirage mount** (`TW009`, experimental). `MirageSource` mounts a folder of a Mirage server you run (Notion, Slack,
  Gmail, S3, Postgres and its other integrations) as an ordinary folder, read-only, staged or live, with approvals,
  labels and the audit trail applying as for any mount. It is tested with `mirage-ai` 0.1.0 (API version `0.1`) and
  refuses another API version unless `AllowUntestedVersion` is set. `LayoutAsync` returns Mirage's layout text for the
  folder, which `AgentVfsOptions.PathLayouts` adds to `VFS.md` fenced and cleaned. Not affiliated with Mirage's
  publisher. See [docs/connectors/mirage.md](docs/connectors/mirage.md).
- **A fuller bash tool description** (`TW009` for the new members). `BashTool.DescriptionFor` now names the host's
  programs (the first 20, then "and N more"), says what each mount is (its source's kind and description, from the new
  `MountOptions.Description` or the source, as `MountInfo.Description`), and tells the model to read `/VFS.md` and
  `/SKILL.md` when they exist. Everything added is cleaned like `VFS.md` text and capped at 1,500 characters; a shell
  with no programs, mounts or those files gets the same text as before. Mount sentences now name the source's kind,
  for example `` `/mnt/notes` is a folder from outside (memory), read-only. ``

- **AgentVFS descriptions** (`TW008`, experimental). `shell.VfsMarkdown()` and `shell.SkillMarkdown()` describe a shell
  as an implementation of the [AgentVFS](https://agentvfs.org) specification: a `VFS.md` with a row for the root, each
  mount and each path in `AgentVfsOptions.PathDescriptions`, and a `SKILL.md` listing the host's programs and the
  built-in commands with their summaries from `spec/`. Untrusted descriptions are cleaned and escaped, and every table is
  capped. The host decides whether the agent sees them (for example `shell.Fs.WriteAllText("/VFS.md", ...)`). See
  [docs/mounts.md](docs/mounts.md#agentvfs).
- **Audit trail** (`TW007`, experimental). `ShellOptions.Audit` makes every call write one record to a sink you own:
  the principal, SHA-256 of the command (its text only with `IncludeSensitiveData`), exit code and limit, size and
  SHA-256 of the output and of what the model was shown, each `curl`/`wget` request (URLs without query by default),
  each effect approval and refusal, and each label violation. Records are ASCII JSON lines chained by HMAC-SHA256
  (`AuditOptions.Key`) or SHA-256, and `AuditLog.Verify` names the first line where a chain was edited, cut, reordered
  or spliced (whole chains are checked against the heads you keep). `Shell.AuditChain` and `Shell.AuditHead` identify the chain and its newest record for anchoring;
  `StopOnSinkFailure` refuses calls while the sink is failing. `Topwater.Agents`' file store and `apply_mount_changes`
  write records too, marked with `tool`. See [docs/audit.md](docs/audit.md).

## 0.1.0-preview.8 (2026-11-28)

### Effect approvals (.NET, experimental)

- **Writes can wait for a person** (`TW005`, decision 052). `ShellOptions.EffectApprover` is asked before each request
  with a method in `WebPolicy.ApprovalMethods` (`curl`, `wget`) or `ApiEndpoint.ApprovalMethods` (`RegisterApi`), and
  before each call to a tool with `ToolSpec.RequiresApproval`. The call waits at the effect with its time limit paused
  (`ShellOptions.MaxApprovalWait`, 5 minutes by default), and the approver sees an `EffectRequest`: the program, the
  method, the full URL or tool name, an escaped preview and SHA-256 of the body, and the command line, never a
  credential the host adds. Nothing is sent before a yes; a no, a throwing or late approver, is a real refusal that
  tells the model the decision is final, and the same request is refused for the rest of the call without asking. A
  redirect to another URL asks again. Recordings store refusals (`error: "refused"`), and a replay never asks. See
  [docs/web.md](docs/web.md#approving-writes).
- **Breaking: MCP mounts ask before destructive tools.** A tool that may be destructive (see the review fixes below) requires approval, so
  mounting one in a shell without an approver throws `ArgumentException`; set `McpMountOptions.RequiresApproval` (for
  example `_ => false`) to decide per tool instead.
- `Topwater.AI`: `ToolApprover.AsEffectApprover()` answers effect approvals with a Microsoft.Extensions.AI approver
  that replies in process. The bridge to Agent Framework's request/response approvals and MCP elicitation is not built.

### Effect approvals: review fixes (.NET, experimental)

- **Breaking: MCP tools without annotations need approval.** Following the MCP specification (`readOnlyHint` defaults
  to false, `destructiveHint` to true), a mounted tool requires approval unless the server marks it `readOnlyHint: true`
  or `destructiveHint: false`. Mounting a server that annotates nothing in a shell without an approver now throws
  `ArgumentException`; `McpMountOptions.RequiresApproval` (for example `_ => false`) is the opt-out. The McpShell and
  McpAgent examples opt out.
- **The approver sees the headers.** `EffectRequest.Headers` lists every header that goes out (never the host's
  credential), for curl, wget and `RegisterApi`, and headers are part of the request a yes or a no is about, so
  `X-HTTP-Method-Override: DELETE` padded out of the command line can't ride on a yes for a plain POST.
- **The target is the URL sent.** `EffectRequest.Target` has dot segments resolved as the request goes out, so
  `/public/%2e%2e/admin` shows as `/admin`.
- **Padding can't hide the body.** Runs of more than 8 spaces show as `\u{20}*N`; non-ASCII spaces, combining marks,
  C1 controls and bidirectional characters are escaped in the preview, the headers and the command line; and the new
  `EffectRequest.BodyLength` and `BodyTruncated` say how much the preview shows.
- **A late approver loses.** An approver that ignores its token is cut off at `MaxApprovalWait`, and its late yes no
  longer sends the request.
- **One yes, one request.** A redirect hop asks again even back to the same URL; a yes is reused only by `--retry`.
- **An approver may re-enter the shell.** A call it runs no longer resets the waiting call's time limit, request count
  or refusals.
- `AsEffectApprover()` passes `headers`, `bodyLength`, `bodyTruncated` and `labelReason` as well.

### Information-flow labels, step 1 (.NET, experimental)

- **Data keeps track of where it came from** (`TW006`, decision 052). With `ShellOptions.Labels` set to
  `LabelMode.Enforce`, every file, pipe and command output carries a `DataLabel` (trusted or untrusted, public or
  private). Sources: a mount's `MountOptions.Label` (new `MountAsync` overload), `WebPolicy.Label` and
  `ApiEndpoint.Label` (untrusted by default), `LabelOptions.Programs` for registered programs, and
  `VirtualFileSystem.SetLabel` for your own files. Sinks: `WebPolicy.Accepts`, `ApiEndpoint.Accepts` and
  `MountOptions.Accepts`; a request or write carrying more is refused as a policy block that names the source, on
  stderr and in the trailer, or, with `LabelViolationAction.Ask`, goes to `ShellOptions.EffectApprover`
  (`EffectRequest.LabelReason`).
- Labels follow data per command, through pipes and redirections: `grep x private | jq . > out; echo done` leaves `out`
  private and shows the model only public data. A call floor covers control flow (`$(...)`, `read`, `$?`, tested exit
  statuses, globs), and `Shell.SessionLabel` covers what the model was shown, since it can retype it. `LabelMode.DryRun`
  changes nothing the agent sees and logs each violation as a `topwater.shell.label_violation` span event.
- **Snapshot format version 4.** A shell that tracks labels saves each file's label and the session label; snapshots
  without labels restore with `LabelOptions.DefaultLabel` (private). Forks and recordings keep labels. A shell with
  labels off writes the same versions as before. See [docs/labels.md](docs/labels.md), which also lists what labels
  can't see (the model channel, timing, length and metadata). Labels have not been evaluated against prompt injection.
- Every change to a mount is checked (new, removed and renamed names, links), a symbolic link's target carries its
  label, and a labeled shell's file system can't be shared with another shell.
- `spec/`: curl's `reasonLabel` and mount's `labelBlocked` messages (C# only; the frozen ports carry unused entries),
  and the `EXDEV` errno.

### Mounts (all ports)

- **A hard link never spans a mount boundary.** As between devices on Linux, `ln` between a mount and anything outside
  it fails with `Invalid cross-device link`, and `mv` across the boundary copies and then removes. Before, a hard link
  out of a writable mount let a write elsewhere change the source.

### Security (.NET)

- **Browser: another site's page can't send the policy's credential.** A credential went with any request whose frame
  showed its site, so a page elsewhere could navigate a frame or window it opened there (a location, a form posted to
  that frame) and send it with its own request, and a script could read the API through a redirect of its own site,
  which the source followed with the credential. Who asks is now read from the `Referer`, a redirect followed for a
  page's script keeps the credential only on the first URL's origin, and a navigation's redirect only within its
  origin.
- **Browser: `LaunchAsync` runs Chromium with its sandbox.** Playwright turns the sandbox off unless asked, so a
  renderer bug a page exploited ran as the host's user. Where the sandbox can't start, the launch fails (see
  [docs/browser.md](docs/browser.md#mounting-a-page)).
- **Browser: a window the page opened and closed again** no longer replaces the page at the agent's next action.

### Fixed (all ports)

- **A `>` to the file a command reads empties it first, as in bash.** `cat < f > f`, `sort < "$f" > "$f"` and
  `while read l; ...; done < f > f` read the file's old contents and wrote them back; now f ends up empty. Bash starts a
  pipeline's stages together, so `tr a-z A-Z < f | sort -u > f` empties f too (for a target written out literally).

### Examples and docs

- `examples/McpShell` asks on the terminal before a destructive MCP tool runs (and refuses when its input is a pipe),
  so servers such as `@modelcontextprotocol/server-filesystem` mount again. The `Topwater.Mcp` README says which tools
  need an approver.
- Benchmarks: `h_pickaxe`, `h_join_payroll` and `h_bisect` now pass on Topwater (git `log -S`, `join`, `git bisect`);
  the round-2 episodes, recorded before, are unchanged.
- New docs section "Fault testing with Polly" in [docs/web.md](docs/web.md): a Polly chaos pipeline as
  `WebPolicy.Handler` makes requests fail, slow down or time out on purpose, so a host can see how its agent copes. The
  example on the page runs as a test.

## 0.1.0-preview.7 (2026-11-28)

Everything since `0.1.0-preview.6`. New on NuGet: `Topwater.Agents`, for Microsoft Agent Framework (experimental,
`TW003`). The HTTP MCP server (`Topwater.Mcp.Server`) and the browser source (`Topwater.Browser`) are in the repository
but not in the release packages yet. This release also fixes inputs that could stop the whole host process or run past
the call's time limit, in all three ports (see Security).

### HTTP MCP server (.NET, experimental)

- **New package `Topwater.Mcp.Server`** (`TW004`, net8.0 and net10.0; not in the release packages until its NuGet ID
  is approved): `services.AddTopwaterMcpServer(...)` and `app.MapTopwaterMcp()` serve the `bash` tool over Streamable
  HTTP with the MCP SDK in stateless mode, so clients of the 2026-07-28 protocol and older `initialize` clients reach
  the same machine. One machine per caller: `local` without authentication (loopback only, checked at startup against
  the bound addresses and on every request, with the `Host` and `Origin` checks), `key:NAME` with API keys (SHA-256
  hashes, constant-time compare, header only), or `entra:TENANT:OBJECT` with the host's own authentication.
  Caps on machines and queued calls, idle eviction, a memory budget that admits machines at their limits and sets how
  many calls run at once (its per-call reserve, 224 MB, measured), a brake on the GC's heap size, 1 MB requests and a
  per-caller rate limit. Refusals are tool results. `ConfigureMachine` sets each machine up (commands, mounts, web);
  `FileShellStore` saves machines at most every 30 s, on eviction and at shutdown, owner-only, kept 24 hours; staged
  mount changes come back pending and are never applied by the server. See [docs/mcp-server.md](docs/mcp-server.md).
- **`examples/McpServer`**: the standalone server, configured from `appsettings.json` or `Topwater__` variables.

### Security

- **Compound commands nest at most 1000 deep** in one script (.NET; `command is nested too deeply`). A script nested a
  few thousand deep used to parse, then take from 20 seconds to several minutes to unwind from the run-time nesting
  limit, well past the call's time limit.
- **Deep braces, patterns and parameter expansions stop at a limit** (`pattern is nested too deeply`, `parameter
  expansion is nested too deeply`, `brace expansion: too many items`), in all three ports. A 1 MB word of nested
  `@(a|...)` overflowed the stack and ended the .NET process; nested `{a,...}` ran out of memory; nested `${x:-...}`,
  `${x#...}` and `${x/a/...}` ran minutes past the call's time limit in .NET, Python and TypeScript. Parameter
  expansions nest at most 100 deep and their levels together hold at most `MaxStringBytes` characters (100 levels of a
  long word held 270 MB in the MCP server), and long `${x op word}` words are no longer cached between calls.

### Fixed (.NET)

- **One lock per shell for every tool entry point.** `shell.AsAIFunction()` (`Topwater.AI`) and
  `TopwaterShellExecutor` and `TopwaterFileStore` (`Topwater.Agents`) each had their own lock, so a host that gave an
  agent both over one shell could run two calls on it at once, and a shell is not thread-safe. They now share one lock
  owned by the shell, which `BashTool.ExecuteAsync` also takes. A call made from inside another call on the same shell
  (a command that uses the file store, say) does not wait for itself. `Shell.RunAsync` called directly is still not
  serialized.

### Microsoft.Extensions.AI functions as commands (.NET)

- **`Topwater.AI`: `shell.RegisterTools(program, functions, approver, description)`** registers `AIFunction`s as one
  program with a subcommand per function, on top of the schema-based `RegisterTools`: help comes from each
  function's description and JSON schema, and arguments map the same way. A function that requires approval
  (`ApprovalRequiredAIFunction`) is refused at registration unless the host passes a `ToolApprover`, which gets a
  `ToolApprovalRequestContent` and answers with `request.CreateResponse(...)`; a refusal exits 1 and tells the model
  the decision is final. A function's exception is a failed command (exit 1) whose details are not shown, except an
  `ArgumentException`'s message. See [docs/programs.md](docs/programs.md#microsoftextensionsai-functions-net).

### Approving a mount's changes in Agent Framework (.NET)

- **`Topwater.Agents`: `TopwaterMountChanges`.** `AsAIFunction()` gives the model `apply_mount_changes(mount)`, an
  `ApprovalRequiredAIFunction`, so a staged mount's pending changes reach the user as an Agent Framework approval
  request (`UseToolApproval`). `ReviewAsync(request)` returns the changes and a summary to show: at most 50 lines,
  names on one line with control and formatting characters escaped and cut at 200 characters. Approval applies
  exactly the reviewed changes, checked against a SHA-256 digest under the shell's call lock; if they changed after
  the review, or the request was never reviewed, nothing is applied and the model is told to ask again. Rejection
  leaves them pending. Experimental (`TW003`).

### Telemetry (.NET)

- **Spans and metrics** from core `Topwater`, through the runtime's `System.Diagnostics` only: an `ActivitySource` and
  a `Meter` named `Topwater`. Each `Shell.RunAsync` call is one `execute_tool bash` span (OpenTelemetry GenAI
  conventions) with the exit code, the input and output sizes, `error.type` and `topwater.shell.limit` when a limit
  stopped it, and `topwater.shell.limit` and `topwater.shell.truncated` events. Metrics: the
  `gen_ai.execute_tool.duration` histogram and the `topwater.shell.limit_hits` counter. Without a listener a call
  does no telemetry work. Wire it up with `AddSource("Topwater")` and `AddMeter("Topwater")`.
- **`ShellOptions.EnableSensitiveTelemetryData`** (off by default) adds the command line and the tool output to the
  span. A `RegisterApi` or web policy credential stays off every span and metric either way.
- **`ShellOptions.OnHostError`** receives the exceptions the model only gets a short message for: a credential
  callback, a mounted source or a registered command that threw, a failed `api` request, an interpreter bug.
  See [docs/telemetry.md](docs/telemetry.md).
- **`examples/AspireAgent`**: an Aspire 17 AppHost running an Agent Framework agent on `TopwaterShellExecutor`, with
  Topwater's, Agent Framework's and Microsoft.Extensions.AI's spans and metrics in the Aspire dashboard. A scripted
  chat client stands in for the model, so it runs offline; `OPENAI_API_KEY` switches to a real one.

### Agent Framework's own tools in the sandbox (.NET)

- **`Topwater.Agents`**, a new package for Microsoft Agent Framework, marked `[Experimental("TW003")]` and pinned to
  exact framework versions (`Microsoft.Agents.AI.Tools.Shell` 1.28.0-preview.261106.1, `Microsoft.Agents.AI`
  1.28.0). `TopwaterShellExecutor` is a `ShellExecutor` over `Shell.RunAsync`, so the framework's shell tool
  (`executor.AsAIFunction()`, named `run_shell`) runs in Topwater and starts no process on the host. Limits come back
  as results, never exceptions: a timeout is exit code 124 with `TimedOut`, the note naming the limit ends `Stderr`,
  and output past 30,000 characters is cut with `Truncated`. Approval works through the framework's
  `UseToolApproval()`. `TopwaterFileStore` is an `AgentFileStore` over a directory of the shell for the framework's
  file tools; it runs as the shell's user within its disk limit and refuses paths that leave its root or enter a
  mount. See [docs/integrations.md](docs/integrations.md#microsoft-agent-framework).
- **`examples/Harness`**: `TOOL=bash` or `TOOL=run_shell` runs the seven tasks as an Agent Framework agent on
  OpenRouter, with Topwater.AI's tool or the framework's.

### A web page as files (.NET)

- **`Topwater.Browser`**, a new project, built from source for now (not in the release packages). `BrowserSource` mounts a live web page, driven by Microsoft Playwright in a
  Chromium the host launches (`BrowserSource.LaunchAsync`, or a page of your own), as a sysfs-like tree: `url`,
  `title`, `status`, `text.md`, `tree.txt`, `screenshot.png`, `dialog`, `back`/`forward`/`reload`, a directory per
  interactive element under `elements/` (`click`, `value`, `checked`, `options`, `press`, `href`, and `upload/` for
  file fields) and `forms/<name>/fields.json` and `submit`. Writing a file is an action, applied right after the
  command that wrote it, and the next command sees the new page. Every request the page makes is fetched by Topwater
  under the host's `WebPolicy` (address pinning included); the browser is launched with no network of its own, and
  downloads, WebSockets and non-http schemes are refused. Marked `[Experimental("TW002")]`. See
  [docs/browser.md](docs/browser.md); `examples/BrowserMount` logs in to a public practice site.
- **Faster pages.** Images, media and fonts are answered in the browser without a request (`SkippedResourceTypes`,
  default `image`, `media`, `font`; an image gets a blank 1x1 GIF); scripts, style sheets, images and fonts the
  site lets anyone keep are cached for the source's life, after the policy's check (`CacheBytes`, 20 MB; nothing
  sent with a cookie or credential, or that sets a cookie); the start of a call keeps the last accessibility tree
  when the page hasn't changed; `text.md` reads only the parts of the page's HTML the converter uses; responses are
  asked for gzip. Four Wikipedia articles in a row went from 19.1-19.7 s to 13.8-14.6 s, the same articles served
  from memory from 5.9 s to 4.9 s (`examples/BrowserMount --bench`, `TOPWATER_BENCH=1 dotnet test --filter
  BrowserBench`).

### Mounts

- **Volatile sources.** `IMountSource.Volatile` (default false) marks a source whose tree changes after any write: the
  mount lists it again at the start of every call and after every command whose writes it applied, and a write it
  refuses is reported once (`mount: PATH: REASON`) instead of staying pending. Existing sources are unaffected.
- **`>` into a directory not listed yet** lists the directories on the way first, instead of failing with "not listed
  from the mounted source yet".

## 0.1.0-preview.6 (2026-11-28)

Everything since `0.1.0-preview.5`. Topwater now leads with .NET and the Microsoft stack: new work is in the .NET
packages, and the Python and TypeScript packages keep their features and get fixes (this release has hang and memory
fixes for both).

### .NET 10

- **The libraries target `net8.0` and `net10.0`.** `Topwater`, `Topwater.AI`, `Topwater.Mcp`, `Topwater.Containers`
  and `Topwater.Replay` each carry both builds, so a host on .NET 8 keeps working and one on .NET 10 gets a native
  build. .NET 8 went out of support on 2026-11-10; it stays in the libraries through the previews.
- **The CLI, the standalone binaries and the container image are on .NET 10.** The `Topwater.Cli` tool now needs
  .NET 10 or later; the binaries and the image need no .NET. The image is based on `runtime-deps:10.0-noble-chiseled`.
  The examples target `net10.0`.
- **Package validation.** Each package is checked against the last release when it is packed; the one intended break
  in this release (a `CancellationToken` on the Shell's mount methods) is recorded in `CompatibilitySuppressions.xml`.

### Connectors (.NET)

- **OneDrive and SharePoint.** `Topwater.Connectors.GraphSource` mounts a OneDrive, a document library or a whole
  SharePoint site (its libraries, lists and subsites) through Microsoft Graph. Files are their real bytes; a list item
  is a `Title.md` file of front matter, one column a line. Moves, renames, new folders, deletes and column edits become
  Graph requests checked with `If-Match`; names and values SharePoint would refuse are refused before anything is
  sent. Signing in stays with the host (a token function); no new package dependency. `GraphSource` and `GraphOptions` are
  marked `[Experimental("TW001")]` while the previews last: suppress TW001 to use them. `examples/GraphMount` signs in
  with Azure.Identity and lets an agent restructure a site, staged. [docs/connectors/graph.md](docs/connectors/graph.md)
- **Live write tests for Graph.** Files in a scratch folder and items in a scratch list run against a real SharePoint
  site when `TOPWATER_LIVE_GRAPH=1`, `TOPWATER_GRAPH_TOKEN` and `TOPWATER_GRAPH_SITE` are set, and clean up after
  themselves; without them they do nothing. They passed against a sandbox tenant on 2026-11-27.

### Mounted sources (.NET)

- **Breaking: a `CancellationToken` on the mount methods.** `MountAsync`, `ApplyChangesAsync`,
  `AcceptSnapshotChangesAsync` and `RefreshMountAsync` take an optional `CancellationToken` as their last parameter.
  It reaches every source call they make, and `ApplyChangesAsync` stops between changes. Source code that calls them
  compiles as before; code compiled against preview.5 must be rebuilt.
- **The source's note reaches the host.** A source may implement `IMountSource.Note(change)`, and each change from
  `PendingChanges` carries it in `MountChange.Note` (for `GraphSource`: a move between libraries is a copy and a
  delete). The agent never sees it, and snapshots don't save it.
- **A snapshot can't move a host's source.** A snapshot that attaches a source you mounted at another path, or at a
  second one, is refused with an error naming your path, before anything changes.
- A refresh that fails or is cancelled keeps the files and the agent's pending changes as they were; before, `mount -r`
  against a failing source dropped them.

### Security (.NET)

- **Deep nesting ends the call, not the host.** Nested `[[ ]]`, `test`, `find`, `awk`, `bc` and jq expressions, and
  jq values, stop with `maximum nesting level exceeded` instead of overflowing the stack; jq input nested deeper than
  10,000 is refused the same way on every host; `setpath`, `delpaths`, `paths` and `..` count against jq's step limit
  and the call's time.
- **Disk and paths.** A directory path longer than 4,095 characters (Linux's limit) is refused; empty files,
  directories and links count against the disk, one name per KB.
- **Archives and documents.** `zip` and `unzip` count an archive's entries before loading its directory; `to-markdown`
  refuses XML nested deeper than 256.
- **git.** `diff`, `show` and `apply` refuse files of more than a million lines and keep a commit's diff within the
  output limit; `fsck` holds a bounded number of links; config and packed-refs are read once per command, and a
  continued config line over 16 KB is refused.
- **Snapshots and recordings.** A snapshot holds at most 1,000 mounts; old JSON Lines recordings with bad fields fail
  with an error instead of a crash; loading a recording compares the manifest with the last checkpoint as typed
  manifests, so padding can't inflate it.
- **Replay on real bash reads at most a set amount of output.** `DockerTarget` reads each docker command's stdout and
  stderr up to `DockerTargetOptions.MaxOutputBytes` (64 MiB): past it the command is killed and the call throws, so a
  recording of `yes` ends with an error and bounded memory.
- **Old JSON Lines recordings have a size cap.** One larger than `MaxFileSystemBytes` (128 MB) is refused from its
  length before it is read; a 300 MB file used to take 3.27 GB of memory.
- **Loading a recording has a time bound.** The checkpoints' manifests together may hold at most 4 times what one may
  (about 900 MB at the defaults), so 1,000 padded checkpoints are refused in about 5 s instead of read for 196 s.
- **Container import caps tar headers.** A PAX extended header, GNU long name or long link larger than 1 MiB is refused
  before it is read; the tar reader held one whole in memory (a 256 MB header took up to 1.3 GB).
- **jq sorting on deep values.** `sort`, `unique`, `group_by`, `unique_by`, `sort_by`, `min`, `max` and `del` on values
  nested deeper than the stack allows now stop with `maximum nesting level exceeded`, as the other jq helpers do,
  instead of `Failed to compare two elements in the array`. A test runs every recursive jq helper on a deep value from
  a host thread with a 256 KB stack.
- **Aliases, traps and history are bounded.** Aliases and traps now count in `variables in total` against
  `MaxStringBytes`; filling them ends the call with the string-limit message and the next call runs. The history
  keeps the newest lines that fit in `MaxStringBytes` and drops the oldest. Before, all three grew without bound for
  the life of the session.

### Python and TypeScript

- **The hostile inputs fixed in .NET end within the call's limits here too.** A path longer than 4,095 characters is
  refused; empty files, directories and links count against the disk; commands given many files check the call's time
  limit for each; git refuses a continued config line over 16 KB, reads packed-refs once, keeps a commit's diff within
  the output limit and bounds what fsck holds; a snapshot holds at most 1,000 mounts; Python's zip and unzip count the
  entries before reading the directory. The `mount` deadline race fixed in TypeScript after `0.1.0-preview.5` is in.

## 0.1.0-preview.5 (2026-11-27)

Everything since `0.1.0-preview.4`. With this preview Topwater is parked: it stays available and is maintained
lightly. [ROADMAP.md](ROADMAP.md) lists the work that is parked on branches and the ideas not started.

### Mounted sources

- **Outside files as a folder.** A host can show an outside store of files as a directory in the machine:
  `shell.MountAsync("/mnt/notes", source, MountMode.Staged)` (Python `shell.mount`, TypeScript `shell.mount`). A source
  is a small class with `list`, `stat`, `read` and, if it can, `write`, `delete`, `rename` and `mkdir`; its credentials
  never reach the agent. `LocalFolderSource` (a host directory, read-only unless `writable`; Obsidian vaults work) and
  `MemorySource` (for tests) come with it. In `read-only` mode nothing can change; in `staged` mode the agent's edits
  stay in the machine and `PendingChanges` returns them as a change set (write, delete, rename, mkdir, each with the
  version it was made on) to apply in full or in part (`ApplyChangesAsync` stops at a conflict) or discard; in `live`
  mode they are applied after every command and when the call ends. File contents are fetched when a command names
  them, within the disk cap. A new command, `mount`, lists the mounts, shows pending changes (`-c`), lists a source
  again (`-r`) and drops the agent's changes (`--discard`). Large sources are listed 2,000 entries at a
  time, the rest when a command names it. Snapshots keep each mount's definition and pending changes, not the source's
  files (format version 3 when there is a mount); a snapshot never sets a mode or applies anything, and the changes in
  one loaded from a file wait for `AcceptSnapshotChangesAsync`. Recordings keep the sources' answers, so a replay never
  calls them. The tool description names each mounted folder and its mode. See [Mounted sources](docs/mounts.md).

### Command line and container image

- **Container image.** Each release now pushes `ghcr.io/gr-ant/topwater` for linux/amd64 and
  linux/arm64 (tags: the version, `preview`, and `latest` for releases without a preview suffix):
  `docker run -i --rm ghcr.io/gr-ant/topwater:preview mcp`. It is the standalone Linux binary on Ubuntu's chiseled .NET
  base, runs as a non-root user in `/data`, and carries an SBOM and a signed build provenance attestation. CI builds
  it for amd64 and arm64 and smoke-tests a run, an MCP session and `--state` on every push. See
  [Docker](docs/cli.md#docker).
- **`topwater mcp` answers what it has read before it stops.** When its input closed, the server used to stop at once
  and cancel the requests still running, so `printf ... | topwater mcp` printed no answers and exited 0. It now
  answers every request already read (up to one call limit plus 10 s), then stops.
- **A `--state` file that cannot be written is an error.** `shell`, `run` and `mcp` used to log "could not save" and
  exit 0, losing the machine; they now check at start that the file can be written (exit code 2 with the path), and a
  save that fails later makes them exit with 1. `export` and `snapshot save`, which only read `--state`, are
  unchanged.

### git

- **More git history and checking commands.** `git log -S<string>` and `-G<regex>` (the pickaxe; a commit's diff
  shows only the files that matched), `git log --parents`, `git rev-list --reverse` and `--parents`, `git diff
  --check` (trailing whitespace, a space before a tab in the indent, new blank lines at the end; exit 2), `git
  merge-base` (`-a`, `--octopus`, `--is-ancestor`) and `git fsck` (unreadable, missing and dangling objects, loose and
  packed).
- **`git apply`, `git am`, `git format-patch` and `git bisect`.** `apply` takes unified diffs from `git diff` or
  `diff -u` (`--check`, `--stat`, `--numstat`, `--summary`, `--index`, `--cached`, `-R`, `-p`); each hunk must match
  exactly, at an offset if need be, and nothing is applied when one fails. `am` applies `format-patch` mailboxes as
  commits with their authors (`--continue`, `--skip`, `--abort`, `--show-current-patch`). `bisect` has `start`,
  `good`/`bad` (and `old`/`new`), `skip`, `reset`, `log` and `run`, where exit 125 skips a commit. `apply` and `am`
  keep symbolic links as links and refuse to write beyond one, `am` decodes RFC 2047 encoded `From` and `Subject`
  headers, and `git status` mentions an `am` or `bisect` in progress.
- **`git checkout .` works.** It used to fail with "invalid path 'refs/heads/.'" in the Python port.
- **`git diff --check` reports leftover conflict markers.**

### Other commands

- **`comm` and `join`, `grep --label`, `chmod --reference`.** New programs `comm` (`-1 -2 -3`, `--check-order`,
  `--output-delimiter`, `--total`) and `join` (`-t -1 -2 -j -a -v -o -e -i`, `--header`).
- **`tar --exclude`, `--owner`, `--group`, `--numeric-owner` and `--transform`.** `--exclude` takes a wildcard matched
  against the name or any run of its components; `--transform`/`--xform` renames members with `s/regex/replacement/`
  (flags `g`, `i`, `x`, a number); a name it turns into an absolute or `../` path is stripped back inside the
  target directory, as GNU tar does. Repeated options now keep every value in all three ports. In Python, wildcards
  in `find -name`, `case` and `tar --exclude` are now stopped by the call's time limit like other patterns.
- **jq `def`.** Functions with filter and `$value` parameters, recursion and lexical scope (Python and C#; the
  TypeScript port had them). Nesting stops at 100 calls with "recursion too deep", the same in every port.
- **`tar` from a deleted working directory.** After `rm -rf` of the current directory, `tar tf /abs/a.tar` failed
  with `tar: {file}: Cannot open`. tar now needs the working directory only when given `-C` or relative names, as
  real tar does, and the spec tests check that every message lookup supplies all of its placeholders.
- **`curl --retry-max-time` counts the waits already slept,** so a timer that wakes a millisecond early can no longer
  add a retry.

### Compatibility

- **TypeScript: `Shell`'s internal members now show their types in the `.d.ts`.** The shell's source is split into
  `shell/*.ts` parts (see [docs/architecture.md](docs/architecture.md)). The 97 members that were `private`
  (`execScript`, `expandWords`, `cwdPath`, `lineno`, ...) are now typed members marked `@internal`, like the ones that
  already were; they appear in `dist/shell.d.ts` and the new `dist/shell/*.d.ts`, are not public API and may change.
  The public members and the package entry points' types are unchanged.
- **The three ports follow one source layout.** They now share file names, sections and command
  order ([docs/architecture.md](docs/architecture.md), checked by `tools/check_layout.py`). In Python, `topwater.shell`
  is a package and the commands are split by domain (`topwater.commands.net` is now `topwater.commands.web`); imports
  from the package's top level are unchanged. Every module now imports on its own in a fresh process.

### Benchmark

- **Round 2 results.** Large-document tasks and harder shell tasks, with function tools plus Python and Docker bash
  plus Python as extra arms; see [benchmarks/RESULTS.md](benchmarks/RESULTS.md).

## 0.1.0-preview.4 (2026-11-26)

First release on PyPI (`pip install --pre topwater`) and npm (`npm install topwater@next`).

- **PyPI and npm release jobs.** A release tag can also publish the Python package to PyPI and the TypeScript
  package to npm with trusted publishing, once each is switched on. All three ports' tests pass before anything is
  published, and both take their version from the tag: `v0.1.0-preview.4` is `0.1.0a4` on PyPI (PEP 440 has no
  "preview"; alpha, not release candidate) and `0.1.0-preview.4` on npm, under the `next` tag.
- **More `curl` and `wget` options.** `curl --retry` (with `--retry-delay`, `--retry-max-time`, `--retry-all-errors`,
  `--retry-connrefused`), `--proto`, `--proto-redir`, `--fail-early`, more `-w` variables (`time_total` and the other
  times, `size_upload`, `scheme`, `errormsg`, ...), and `--tlsv1.2`, `--http1.1`, `--no-progress-meter`, `-#`
  accepted and ignored; `wget -nv`, `-P`, `-nc`, `--spider`, with `-t` and `--show-progress` accepted. With several
  URLs and no `--fail-early`, `curl` now exits with the last URL's status, as curl does.
  `--retry` waits at least the server's `Retry-After`; on a virtual clock the `-w` times read 0, so recordings replay.
- **Malformed web responses fail the same way in every port**, as curl does: a body that ends before its
  `Content-Length` or last chunk is written as far as it came (curl 18, wget 4) and recorded that way, as is one the
  connection resets (curl 56); an unreadable status line or header (or a NUL in one) is 8, no response 52, a bad chunk
  size 56; a longer body is cut at its `Content-Length`; folded headers are joined; interim responses (`103 Early
  Hints`) are skipped and count toward the 64 KB header limit. Recordings may hold `error` `partial`, `reset`, `weird`
  and `empty`.
- **A compressed body from a host with a credential is scrubbed only when it is whole.** A gzip or deflate stream cut
  short (by the server, or by the response cap) used to be decoded as far as it went, so the scrub could miss a
  credential cut in two; it now fails, and nothing of any cut-short body from such a host is kept.
- **No global switch for the private-address check.** The test-only hooks that let loopback through were process-wide
  settings in each library; the tests now give their own shell a test-only transport instead.
- **`find -links N`** selects by link count, and `/usr/local/man` is a link to `share/man` as on Ubuntu.
- **git reads packed repositories.** A repository copied in after `git clone` or `git gc`, with its objects in
  `.git/objects/pack` and its refs in `packed-refs`, works for every command; new objects are written loose next to the
  pack. The pack and its index are checked and bounded as hostile input (checksums, offsets, delta depth and cycles,
  inflated sizes). `git gc` and `git repack` are not available: git here writes no packs. This replaces the "history
  is packed" error.
- **git shows a clone's remote-tracking branches.** `branch -r`/`-a`/`-vv`, `log --decorate`, ahead/behind in
  `status` and `status -sb`, `checkout <name>` creating a tracking branch from `origin/<name>`, `@{u}`, and
  `remote -v` listing the remotes in `.git/config`. A detached HEAD is named after what was checked out
  ("HEAD detached at v1"), as real git does.

## 0.1.0-preview.3 (2026-11-26)

Everything since `0.1.0-preview.2`.

### Compatibility

- **Snapshots are format 2.** A default machine now holds symbolic links (`/etc/os-release` and three more), so every
  machine this version saves is snapshot format 2. `0.1.0-preview.2` refuses such a file and asks for an upgrade. This
  version still loads format 1.
- **Recordings are `.topwater` files.** A recording is saved as one zip that holds the machine, the calls and the
  checkpoints, the same file a snapshot is. Older `.jsonl` recordings still load, and saving one again (or
  `topwater export`, or a test run with `TOPWATER_RERECORD=1`) converts it.
- **`command not found` is exactly bash's line.** `bash: line 1: python3: command not found`, status 127, with no
  `(run 'help' ...)` hint after it.
- **Error messages follow bash and GNU.** The shell's own errors start `bash: line N:`, and file and usage errors
  use the GNU wording. Code that matched Topwater's earlier messages needs a look.
- **The default tool description changed:** it now says that git works on local repositories, and on a shell with
  web access it names the sites and methods. Integrations compute it per shell (`BashTool.DescriptionFor(shell)`,
  `tool_description(shell)`, `BashTool.descriptionFor(shell)`) unless you pass your own.
- **`curl` and `wget` exist.** Without a web policy they fail as on an offline machine (`Could not resolve host`,
  exit 6 and 4) where they used to be `command not found` (127).
- **On a UI thread, .NET calls run on the thread pool.** Called from a thread with a synchronization context
  (WinForms, WPF, MAUI, Avalonia), the public async methods (`RunAsync`, `BashTool.ExecuteAsync`, the `AIFunction`,
  replay, MCP and container methods) move their work to the thread pool, so blocking on them no longer deadlocks.
  Host commands then run on a pool thread, not the UI thread; a handler that touches UI objects must marshal itself.
  Console apps and ASP.NET Core are unchanged. See [docs/programs.md](docs/programs.md#your-own-commands).
- **TypeScript needs Node 22.3 or later** (was 22).
- **The CLI refuses a recording as `--state`,** because the state file is rewritten as the machine alone. Use
  `--from`, or `topwater import`.
- **The npm package declares no framework peers.** `ai` and `@openai/agents` are no longer optional peer
  dependencies; install the SDK you use. The package now packs only `dist`.

### The machine

- **`git`** for local repositories, in all three implementations: `init`, `add`, `commit`, `status`, `log`, `diff`,
  `branch`, `checkout`, `switch`, `merge` with conflict markers, `stash`, `tag`, `reset`, `restore` and plumbing. The
  repository is git's own on-disk format, so real git reads it. No network and no packfiles.
- **Symbolic and hard links:** `ln`, `readlink`, link-aware `ls`, `cp`, `mv`, `rm`, `find`, `grep -r`/`-R` and `tar`.
- **Commands are found through `PATH`,** as in bash, with its `hash` table; `#!` scripts count as a nesting level.
- **A more convincing Ubuntu:** `/etc/profile`, `/etc/profile.d`, `/etc/skel`, `/proc/self`, the usual folders under
  `/usr` and `/var`, login shells that read the profile, and places an ordinary user cannot read.
- **`apt`, `apt-get`, `apt-cache` and `dpkg`** exist and say that nothing can be installed.
- **Closer to the real tools:** `cmp`, `diff -r`, `sed` `r` and `R`, `cp --backup`, `date -I` and `%:z`,
  `ls -s`, `--time-style` and `--full-time`, `umask`, `env` options, `awk` division by zero as in mawk.

### Web access

- **Allow-listed web access** in all three implementations: `shell.AllowWeb(new WebPolicy { ... })`,
  `shell.allow_web(WebPolicy(...))`, `shell.allowWeb({ ... })`. `curl` and `wget` reach the hosts you list
  (`name`, `*.name`, `name:port`) with the methods you list, `GET` by default.
- **Guarantees:** internal and private addresses are always refused, connections go to the address that was
  checked, every redirect is checked like the first URL, and nothing of your process's proxy settings or cookies is
  used.
- **Credentials per host,** added in your code and scrubbed from what comes back. For such a host a compressed
  body is decoded before the scrub and the agent's `Range` is dropped. `RegisterApi` has the same fix.
- **A blocked host explains itself** by default (`Blocked by the web policy: ... is not an allowed host`), so the
  agent stops retrying; `ExplainBlocked = false` makes it look like an unknown host.
- **Recordings hold the web exchanges,** and a replay serves them without touching the network.

### Files, recordings and containers

- **The `.topwater` file:** one format for a machine and its history, with JSON Schemas in `spec/topwater-file`.
- **CLI:** `topwater export`, `import` and `replay`; `snapshot info` counts a recording's calls.
- **Python:** snapshots (`snapshot`, `restore`, `fork`, `save`, `load`), recordings (`start_recording`, `shell_at`,
  `replay`) and containers (`topwater.containers`).
- **TypeScript:** recordings save as `.topwater` files and load every older format.
- **Recording viewer:** compare any two moments, continue from any turn as a branch, compare branches, and download
  a branch as its own `.topwater` file.
- **Hardening:** loaders bound the number of zip entries, checkpoints and history lines; container imports count
  histories toward the limit and report bad data as one error type; the Docker replay target drops capabilities and
  caps CPU, memory and file size; host programs never follow the agent's symbolic links out of their folder.

### Integrations

- **.NET:** Microsoft Agent Framework, and the OpenAI and Anthropic SDKs, take `shell.AsAIFunction()` as it is.
- **Python:** adapters for the OpenAI Agents SDK, Claude Agent SDK, Pydantic AI, CrewAI, smolagents and Google ADK,
  next to LangChain and LlamaIndex.
- **TypeScript:** adapters for LangChain.js and LangGraph.js, Mastra and the Claude Agent SDK, next to the Vercel AI
  SDK and OpenAI Agents.
- **Claude Agent SDK:** `bash_options` (Python) and `bashOptions` (TypeScript) build options whose only tool is the
  Topwater shell, with Claude Code's own tools and the developer's settings left out.
- Calls on one shell run one at a time, whichever adapter makes them.

### Distribution and project

- **Standalone `topwater` binaries** for Linux, macOS and Windows on every release, with `install.sh` and
  `install.ps1`.
- **Every package carries** Topwater's `LICENSE` and `THIRD-PARTY-NOTICES.md`.
- **The command spec** (`spec/`): every command, option, help text and message as JSON, from which each
  implementation's tables are generated.
- **`AGENTS.md`:** the rules for contributors.

## 0.1.0-preview.2

Released 2026-11-25. The first release of `Topwater.Containers`, `Topwater.Replay` and `Topwater.Cli`. See the
[release notes](https://github.com/gr-ant/Topwater/releases/tag/v0.1.0-preview.2).

## 0.1.0-preview.1

The first release: `Topwater`, `Topwater.Mcp` and `Topwater.AI`.
