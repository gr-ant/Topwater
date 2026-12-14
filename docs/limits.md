# Limits and safety

- [What is simulated, and what is real](#what-is-simulated-and-what-is-real)
- [Limits](#limits)
- [How the limits behave](#how-the-limits-behave)
- [Differences in Python and TypeScript](#differences-in-python-and-typescript)

## What is simulated, and what is real

**Simulated.** Shell commands are interpreted in your process and read and write only the in-memory filesystem.
They cannot open host files, start processes or use the network. On a shell with nothing registered and no web
access allowed, nothing the agent types reaches the host.

**Real, and your responsibility:**

- **Your functions, MCP servers and registered APIs do real work.** Expose only what you would let the agent do.
  [Authenticated API calls](programs.md#authenticated-api-calls) lists what `RegisterApi` guarantees and what it does
  not.
- **Web access reaches the sites you list.** The agent can read anything there, and send what it has read to any
  allowed site with an allowed method. [Web access](web.md) lists the guarantees.
- **Mounted sources reach the stores you mount.** The agent reads what a source lists, and in staged and live mode
  your application (or, in live mode, the shell) writes its changes back. [Mounted sources](mounts.md#safety-and-limits)
  lists the guarantees.
- **A mounted web page runs in a real browser.** Its requests go through your web policy, but the sites' own scripts
  run in Chromium. [A web page as files](browser.md#what-it-cant-enforce) lists what that leaves open.
- **Host programs run with your process's permissions.** Topwater does not sandbox them unless you ask. Read
  [Real host programs](programs.md#real-host-programs) before registering one.
- **Files you load are untrusted.** Snapshots, recordings and container imports are checked and bounded
  ([Loading untrusted files](snapshots-and-recordings.md#loading-untrusted-files)).
- **An exported container image is agent-authored content.** Run it as carefully as the agent itself
  ([Containers](containers.md#safety)).

## Limits

The limits keep what the agent types from hanging a call, crashing the host or using up its memory. Every one is on by
default, with the same defaults in all three implementations. They are checks inside one process, not an operating
system boundary: a call can run a few seconds past its time limit ([how the limits behave](#how-the-limits-behave)), and
Python and TypeScript can't always interrupt a regular expression
([differences](#differences-in-python-and-typescript)). The ones with an option are set on `ShellOptions` (Python: keyword
arguments to `Shell(...)` in snake_case; TypeScript: the `Shell` constructor's options in camelCase, with
`maxCallDurationMs` in milliseconds):

| Limit | Default | Option | What the agent sees | Exit code | Ends the call |
|---|---|---|---|---|---|
| Time for one tool call | 120 s | `MaxCallDuration` | trailer `[stopped: this call exceeded the 120 s time limit; split the work into shorter calls. Running it again will hit the same limit. Files and variables changed before this point are kept.]` | 124 | yes |
| Names (files, directories, links) | one per KB of `MaxFileSystemBytes`, at least 10,000 | `MaxFileSystemBytes` | `<cmd>: /path: No space left on device` | 1, for that command | no |
| A directory's real path | 4,095 characters | none | `mkdir: cannot create directory 'x': File name too long` (also `mv` and `cp -r` of a tree that would end up deeper) | 1, for that command | no |
| All files together | 128 MB | `MaxFileSystemBytes` | the real error: `bash: /path: No space left on device` (redirects), `cp: error writing 'x': No space left on device`, `tar: x: Cannot open: No space left on device`, `<cmd>: /path: No space left on device` | 1, for that command | no |
| One string; all variables, aliases and traps together; the history | 32 MB | `MaxStringBytes` | `bash: <what> too large (limit 32 MB); <what to do instead>` on stderr, and the same text in the trailer (see below) | 1 | yes |
| Commands in one pipeline | 256 | `MaxPipelineStages` | `bash: pipeline has too many commands (300; the limit is 256); split it or write to a file between parts`, and trailer | 1 | yes |
| One loop | 100,000 iterations | `MaxLoopIterations` | `bash: loop aborted after 100000 iterations (the limit for one loop); process the whole input with one command (awk, sed, xargs) instead of a shell loop`, and trailer | 1 | yes |
| All loops in one call | 10 × `MaxLoopIterations` | `MaxLoopIterations` | `bash: loop aborted after 1000000 iterations in this call (the limit for all loops in one call); ...`, and trailer | 1 | yes |
| One archive extraction or decompression | 64 MB, 100,000 entries | `MaxExtractBytes`, `MaxExtractEntries` | `tar: output exceeds the 67108864-byte extraction limit; stopping` (and the entry-count form) | 2 or 1, as the real program | no |
| Nesting | scripts 100, functions 200, arithmetic 100, extglob patterns 100, parameter expansions 100 (holding at most `MaxStringBytes` characters together), `[[ ( ... ) ]]` 1,000, commands that run commands (`timeout`, `env`, `xargs`, `command`, `time`, `exec`) 256, and the .NET stack (`test`, `find`, `awk`, `bc`, `jq` programs, and jq helpers on deep values), checked as it is used, so a host thread with a small stack is safe | none | `bash: maximum script nesting level exceeded (100)`, `bash: f: maximum function nesting level exceeded (200)`, `bash: arithmetic is nested too deeply`, `bash: pattern is nested too deeply`, `bash: parameter expansion is nested too deeply`, `bash: maximum nesting level exceeded`, and trailer | 1 | yes |
| One regular-expression match | 5 s | none | `bash: pattern matching took too long`, and trailer | 1 | yes |
| One `awk`, `sed`, `jq` run | 10M loop iterations, 10M steps, 20M steps | none | `awk: loop iteration limit exceeded`, `sed: too many steps (a branch loops forever?)`, `jq: error (at <unknown>): too many steps (possible infinite loop)` | 2, 1, 5 | no |
| One `bc` run | 5 s, and 100000 digits per number | none | `bc: computation stopped: exceeded the 5 s limit (lower scale or use smaller operands)`, `bc: number too large` | 1 | no |
| Brace expansion, `seq -w`, `diff` | 10,000 items, 1M numbers, 25M table cells | none | `bash: brace expansion: too many items`, `seq: too many numbers`, `diff: files too large to compare` | 1 (2 for diff) | no |
| Tool output | 30,000 characters of stdout, 5,000 of stderr | `ToToolOutput(maxChars)` | `... [output truncated, N more characters]` | | |
| Replay on real bash (`DockerTarget`) | `CallTimeout` 30 s, 64 MiB each of stdout and stderr per docker command | `DockerTargetOptions.CallTimeout`, `MaxOutputBytes` | (host side) the call is killed and returns 124; past the output cap the docker command is killed and `RunAsync` throws `InvalidOperationException` | 124 | the replay |
| Host programs | 120 s, 1 MB of output | `HostCommandOptions.Timeout`, `MaxOutputBytes` | `prog: timed out after 120s` (the program is killed; the call goes on) | 124 | no |

## How the limits behave

- **The trailer.** A limit that ends the call adds a bracketed last line to the tool output: `[stopped: <the
  message>. Running it again will hit the same limit. Files and variables changed before this point are
  kept.]`. It comes after `[exit code N]`, is never cut by the output caps, and shows even when the command sent
  its stderr to `/dev/null`. Output produced before the limit is returned with it. `ShellResult.Trailer` holds
  it for callers that don't use `ToToolOutput`. The next call runs normally.
- **Time.** The call's time limit is also what `sleep`, `timeout`, host programs and the built-ins see as
  cancellation: `sed`, `jq`, `awk` and `grep` check it as they go, so the call stops close to the limit and
  `timeout 5 awk '...'` interrupts awk. A single regular-expression match is not interruptible and may run up to
  5 s past the limit, and one synchronous step of another built-in on a capped input (a big `sort` or `diff`)
  may take a few seconds. When the time limit ends a call, an `EXIT` trap does not get to run.
- **Other per-command caps.** `git diff`, `show` and `apply` refuse a file of more than 1,000,000 lines, `git fsck`
  keeps at most 1,000,000 links, `to-markdown` refuses XML nested more than 256 deep, and a snapshot holds at most
  1,000 mounts.
- **Loaded files.** An old JSON Lines recording may be at most `MaxFileSystemBytes` bytes, refused from its length
  before it is read. The checkpoints of a `.topwater` recording may hold at most 4 times what one manifest may
  (about 900 MB at the defaults), which bounds a load to a few seconds. In a container import, a tar metadata entry
  (PAX header, GNU long name or link) may hold at most 1 MiB. Details in
  [Loading untrusted files](snapshots-and-recordings.md#loading-untrusted-files) and [Containers](containers.md#safety).
- **Disk.** `df` shows the cap as the disk's size and what the files really hold as used. Sizes are UTF-8
  bytes, the same as `ls -l`. A write that would go past the cap fails whole (nothing is written) and the call
  goes on; `rm` frees the space again. Your app's own writes (`WriteAllText`, `AddDocument`, ... outside a call)
  are counted but never refused, so the agent may find the disk already full. A filesystem shared between
  shells takes its cap from the last `Shell` created on it.
- **Strings.** Counted in characters (one per byte for ASCII text; in memory .NET uses two bytes per
  character). `<what>` names what grew: `output` (a command's buffered output: the call's stdout or stderr,
  `$(...)`, `<(...)`, or what one command has read from a pipe), `x: value` (one variable or element), `variables in total` (variables, arrays, aliases and traps together), `expansion`
  (one word, all the words of one command together, or `${x//pat/rep}`), `awk: string`, `sed: pattern space`,
  `jq: value` (strings, and arrays at 8 bytes per element). Each message names what to do instead, such as
  `write the data to a file instead`. A redirect (`> file`) is not limited by it: the shell writes through to
  the file every megabyte, so files are bounded by the disk cap. Pipelines stream (.NET): a stage
  waits once its pipe holds 64 KiB, so memory doesn't grow with what a stage prints and `seq 1 1e12 | head -1` prints
  `1`. These read standard input a line or a piece at a time: `cat`, `head`, `tr`, `cut`, `awk` (with the default
  `RS`), `grep` (standard input alone, without `-c`, `-l`, `-L` or context lines), `sed` (standard input alone), and
  the shell's `read`, `mapfile` and `while read` loops. Every other command reads all of its input before it starts
  (among them `sort`, `uniq`, `wc`, `tail`, `tac`, `rev`, `nl`, `paste`, `tee`, `xargs`, `jq`, `od`, `base64`, the
  checksums and the archivers). What such commands gather from pipes, and what pipes hold past their 64 KiB (one
  large write by a command that can't wait in the middle), count together, across all stages, against the
  32 MB: past it the call fails with `output too large` even though the data would fit on the disk; filter earlier
  or raise the option. Files count the same way: one input file of any size can be read, but a command that keeps the
  files it read while it reads the next (`sort`, `paste`, `column`, `comm`, `join`, `jq`, `base64`, `od`, `cmp`, `bc`)
  counts all but the one it is working on, and fails with `sort: input too large`. `tar c` and `zip` build the archive
  in memory, so the files they put in it count against `MaxFileSystemBytes`, which the archive must fit in anyway. Commands done with each file before the next (`cat`, `grep`, `wc`, `cut`, `head`, `tail`,
  `sed`, `nl`, `rev`, `tac`, `strings`, the checksums) read any number. A script (`bash file`, `source`, `.`, a script
  on standard input, `pwsh -File`) counts its text while it runs, as it is parsed whole: past the limit,
  `script too large`. A pipeline stage that waits on its pipe also holds the variables it set, the parameters of the
  function it is in and the arguments of the program it runs; that counts, across all waiting stages, with the
  variables of the shell itself (`variables in total too large`). Stages take turns rather than run at once, so
  `sleep 1 | sleep 1` takes two seconds, not one, and the call's time limit counts both. The history keeps the
  newest command lines that fit in the limit and drops the oldest, as `HISTSIZE` does, so it never ends a call.
- **Memory.** Measured on .NET 8 (Release, workstation GC, Linux x64), one `Shell` at the defaults running every
  exhaustion recipe in turn as separate calls (string doubling in bash, awk, sed and jq; `printf '%0999999999d'`;
  `${x//?/$x}`; `{1..10000}$big`; a million `a[i]=$big`; filling the disk with appends, `cp -r` and `tar x`;
  piping and capturing a 100 MB file): peak process working set **about 0.8 GB** (762 MB with
  `DOTNET_GCHeapHardLimit=4GB`, 816 MB without). Run one at a time in a fresh process, the string recipes peak
  at 240-370 MB and the disk recipes at 360-720 MB. What stays live after the calls is about 230 MB, nearly all of
  it a full disk: text files are held as .NET strings, two bytes per character, so 128 MB of text costs about
  256 MB, and reading a file that was built by appends briefly holds it twice. Plan on roughly 1 GB per hostile
  session at the defaults, less with lower `MaxFileSystemBytes` and `MaxStringBytes`. The time-limit recipes
  (`sleep 99999`, a shell loop of awk runs, slow regex over many lines) stay under 60 MB.
- **Archives** are untrusted. `tar` and `unzip` never write outside the target directory: names with `..` are refused
  (tar) or cleaned (unzip), and leading `/` is dropped. tar extracts symlinks, but like GNU tar it writes nothing
  below, and hard-links nothing through, a symlink the archive itself created (`Cannot open: Not a directory`), and a
  member replaces a symlink in its way rather than writing through it. Hard links only reach entries already inside
  the target. One extraction or decompression stops with an error past 64 MB (`MaxExtractBytes`) or 100,000 entries
  (`MaxExtractEntries`). Binary data survives pipes and redirects (`tar czf - . | gzip -l`, `gzip -c f > f.gz`); in
  the tool output it shows as U+FFFD.
- **Tool output** is cut at 30,000 characters with a note saying how much was dropped. Error output is cut
  separately, so the error message and exit code are always shown. With [output overflow](output-overflow.md) on
  (.NET), a cut stream is also saved to a file in the machine that the note names.
- **Options.** `set -e` and `pipefail` reset after every tool call, so one stray `set -e` can't affect later calls.
- **Errors.** A command that throws becomes an error message and exit code, not a crash.
- **Sessions.** One shell is one session. Use a separate `Shell` per conversation; a shell is not safe to share between
  threads.

<!-- site:skip -->
## How .NET enforces them

Each limit has one owner, so a new command or engine uses it rather than keeping a count of its own:

- **Time** is the call's token (`MaxCallDuration`, linked to the caller's) and its deadline; `timeout` gives a command
  a shorter token. **Output** is the call's writers, and **regular expressions** take the call's time left.
- **Memory, steps and nesting** are the call's `CallBudget` (`Shell.Budget`, `CommandContext.Budget`; a call inside
  a call shares its caller's):
  - `Retain(chars, what, instead)` / `Release(chars)` count what the call holds at once against `MaxStringBytes`:
    pipes past their 64 KiB, what a command gathered from one, and the input files a command keeps. `Parked` is what
    waiting pipeline stages hold, which shares the limit with variables.
  - `Step(token)` (`ctx.Step()`) marks a step of an engine's loop: it checks the token and, every 1,024 steps, the
    deadline. jq, sed, awk, pwsh, git's walks and loops, `head`, `base64`, `rmdir -p` and `od`/`xxd`/`cmp`/`strings`
    step through it. Each engine counts its own steps for its own limit and message (jq 20M, sed 10M, pwsh
    10 × `MaxLoopIterations` for a pwsh run with the pwsh runs inside it), so another stage's steps never use them up.
  - `CallBudget.Depth(max, tooDeep)` makes a nesting counter whose `using var level = depth.Enter();` checks the
    level and the .NET stack; `CallBudget.CheckStack(tooDeep)` checks the stack alone.
- **What stays apart, and why.** Variables, aliases, traps and the history live as long as the session, not a call,
  so their counts stay on the shell (`ChargeVariable`). What a pipeline stage holds of its own (its arguments, its
  parameter expansions, its depths) belongs to that stage's flow and moves with it. SQLite measures its native memory
  (256 MB per call, and a process backstop), and the Python guest has its own wasm memory, fuel and epoch, which a
  count of characters can't express; both still take the call's token and deadline.

<!-- /site:skip -->

## Differences in Python and TypeScript

The limits table describes .NET. The defaults and messages are the same in Python and TypeScript, with these
differences:

- **A single regular-expression match.** .NET caps one match at 5 s. Python's `re` has no timeout: on the main thread
  a match is interrupted at the call's time limit, but in a worker thread, on Windows, or when the host uses
  `SIGALRM`, a catastrophically backtracking match runs to completion. In Node such a match switches to V8's
  linear-time engine, except for patterns with backreferences, which can overrun the time limit. Browsers have no such
  fallback. Run the shell in a separate process or worker thread if you need a hard stop. Details are in
  [python/README.md](../python/README.md#where-python-differs) and
  [typescript/README.md](../typescript/README.md#differences-from-the-c-version).
- **Nesting** is bounded by Python's recursion limit, or the JavaScript stack, instead of the .NET stack.
- **Memory** has been measured in .NET only. Input files a command keeps, and script text, count against the string
  limit in .NET only.
- **`bc`** is .NET only, so its limits are too.
- **Pipelines** stream in .NET only. In Python and TypeScript each stage still runs to the end before the next one
  starts, so a stage's whole output is held (up to `max_string_bytes` / `maxStringBytes`), an endless writer such as
  `while :; do echo; done | head -1` stops at a limit instead of at `head`, and `seq` stops at 1M numbers.
