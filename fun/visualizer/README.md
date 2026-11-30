# Machine visualizer (for fun)

A live map of a virtual Topwater machine. The directory tree is drawn as a map, a little agent marker sits on the
current directory, and every command lights up what it touched as it runs. This is a toy, not an official example: it
isn't in `Topwater.sln` and nothing depends on it.

![Commands typed into the box: a copy arc and two new nodes](screenshots/commands.png)

## Run it

```sh
dotnet run --project fun/visualizer            # then open http://127.0.0.1:8770
URL=http://127.0.0.1:9000 dotnet run --project fun/visualizer
dotnet run --project fun/visualizer -- --selftest   # checks the tree diff and the command heuristics
```

It needs the .NET 10 SDK and listens on localhost only. Everything runs in Topwater's in-memory machine. The only host
files it reads are this repo's benchmark fixtures and transcripts, used for replay.

## What you see

- **The map.** Working areas (`/home`, `/tmp`, `/work`, the current directory and anything the agent touched) are open.
  System folders (`/usr`, `/etc`, `/var`, `/bin`...), `.git` and any folder with more than 120 entries start closed,
  with an item count. Click a folder to open or close it, and a file to preview its first 4 KB. A folder shows at
  most 40 children until you click "+N more". Drag to pan, scroll to zoom, and press **Fit** to see the whole tree.
- **The marker** glides to the new directory on `cd`. A speech bubble shows the command it is running.
- **Actions**, animated in order after each command: blue pulse = read, purple arc = copy / move / archive (source to
  destination), green pulse = created, orange = written, red = deleted (the node fades out). New nodes appear on the
  map. **Follow the agent** pans to wherever the action is.
- **The log** on the right lists each command with its output (cut at 4,000 characters) and chips for what changed;
  hover over a chip to see the paths.

## Three ways to drive it

1. **Command**: type a command; it runs in the machine as the agent would.
2. **Replay**: replays a recorded episode into a fresh machine, with a pause slider between commands.
   - *Demo tour*: a scripted 15-command walk through mkdir, cp, mv, tar, rm and ln on a small demo machine.
   - *Benchmark transcripts*: every `bash` transcript in `benchmarks/results/examples/` (the other result files keep
     only scores, not commands). The machine is rebuilt the way arm A builds it: `benchmarks/fixtures/home` copied to
     `/home/agent` and `setup_repo.sh` run to make `~/repo`. The `shop` program isn't registered, so a command that
     uses it fails, and the loopback episode's `curl` fails too because the machine has no network. Outputs can differ
     a little from the recording, since the recordings ran on the Python port (arm A) or real bash (arm C).
3. **Live agent**: start the server with `OPENROUTER_API_KEY` set (and `MODEL` if you want something other than the
   default) and type a task. Each tool call is pushed to the page as it happens. Runs cost money on your key.

![Replaying a benchmark transcript: reads of sales_2026.csv and the new ~/out/region_totals.csv](screenshots/replay.png)

![The demo tour in dark mode: a tar arc into /tmp/project.tgz](screenshots/tour-dark.png)

## How it works

`Program.cs` holds one shared `Shell`. Before and after each command it walks the tree through the public `shell.Fs` API
(skipping `/proc`, `/sys` and `/dev`) and diffs the two walks into created, modified and deleted paths, then pushes the
result to every open page over Server-Sent Events. `index.html` draws the tree with d3 and queues the animations, so
events that arrive faster than they animate are played faster to catch up.

Reads and copy arcs can't come from a diff, so they are guessed from the command text:

- **Reads**: arguments of `cat`, `head`, `grep`, `awk`, `jq`, `wc`, `sort`, `diff` and similar programs, plus `< file`,
  when they name an existing file. A file that the same command also wrote shows as written only.
- **Arcs**: `cp`, `mv`, `ln`, `rsync` and `install` (every source to the last argument), `tar -c` (files to the
  archive), `tar -x` (archive to `-C` or the current directory), `zip` and `unzip`. When the command fails, only arcs
  whose destination exists afterwards are drawn.

These guesses can be wrong: the splitter knows quotes, `;`, `&&`, `|`, redirections, `cd` and a trailing `*` glob, but
not `$(...)`, variables other than `$HOME`, loops, functions or scripts. A pattern argument that
happens to name a file (`grep notes notes`) counts as a read. `find`, `xargs` and `git` reads aren't detected at all.
And a file changed in place with the same size within one clock tick could be missed as a write.

## Limits

Bounded on purpose: commands stop after 20 seconds; output is cut at 4,000 characters, previews at 4 KB; the server
keeps the last 300 events for pages that connect late; a walk stops at 20,000 paths; each event lists at most 500
created and deleted paths and 200 written ones; the page keeps 200 log entries.
