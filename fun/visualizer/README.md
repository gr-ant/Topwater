# Machine visualizer (for fun)

A live map of a virtual Topwater machine. The directory tree is drawn as a map, a little agent marker sits on the
current directory, and every command lights up what it touched as it runs. This is a toy, not an official example: it
isn't in `Topwater.sln` and nothing depends on it.

![Replaying a saved agent run: the pin on the current directory, the command it is running, and the activity list](screenshots/replay.png)

**Try it in your browser: <https://tpwtr.com/visualizer/>**. That copy needs no server: the
TypeScript port of the shell runs in your tab (see [The static version](#the-static-version)).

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
  most 40 children until you click "+N more". Drag to pan, scroll to zoom, and press **Fit to view** to see the whole tree.
- **The marker** glides to the new directory on `cd`. A tooltip shows the command it is running.
- **Actions**, animated in order after each command: blue pulse = read, purple arc = copy / move / archive (source to
  destination), green pulse = created, orange = written, red = deleted (the node fades out). New nodes appear on the
  map. **Follow** pans to wherever the action is, and fits the whole tree when a run finishes.
- **Activity** on the right lists each command, its output folded away (cut at 4,000 characters), and tags for what changed;
  hover over a chip to see the paths.

## Three ways to drive it

1. **Command**: type a command; it runs in the machine as the agent would.
2. **Replay**: replays a recorded episode into a fresh machine, with a pause slider between commands.
   - *Demo tour*: a scripted 15-command walk through mkdir, cp, mv, tar, rm and ln on a small demo machine.
   - *Saved agent runs*: each file in `fun/visualizer/episodes/` is a live agent run saved as its commands and final
     answer, replayed on the demo machine. One marked `"autoplay": true` starts by itself when the static page opens.
   - *Benchmark transcripts*: every `bash` transcript in `benchmarks/results/examples/` (the other result files keep
     only scores, not commands). The machine is rebuilt the way arm A builds it: `benchmarks/fixtures/home` copied to
     `/home/agent` and `setup_repo.sh` run to make `~/repo`. The `shop` program isn't registered, so a command that
     uses it fails, and the loopback episode's `curl` fails too because the machine has no network. Outputs can differ
     a little from the recording, since the recordings ran on the Python port (arm A) or real bash (arm C).
3. **Live agent**: start the server with `OPENROUTER_API_KEY` set (and `MODEL` if you want something other than the
   default) and type a task. Each tool call is pushed to the page as it happens. Runs cost money on your key.

![Dark mode, after the replay finished](screenshots/dark.png)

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

## The static version

The GitHub Pages site serves the same `index.html` in a static mode. `typescript/scripts/build-browser.mjs` copies it to
`visualizer/` with a `<meta name="topwater-mode" content="static">` tag, and the page then talks to `web/static.js`
instead of the server. That runs a Topwater shell from `topwater.js` (the TypeScript port, built by the same script) in
a Web Worker, and `web/machine.js` does what `Program.cs` does there: the tree walk and diff, the read and copy guesses,
the demo machine and the benchmark machine. The tour, the benchmark transcripts and the fixture with `setup_repo.sh` are
exported to `episodes.json` at build time by `web/episodes.mjs`. To build and check it:

```sh
cd typescript && npm ci && npm run build:browser      # writes browser/dist, with browser/dist/visualizer
node ../fun/visualizer/web/selftest.mjs               # SelfTest.cs's checks against the static machine
```

The site's landing page shows this page in a frame. There a plain scroll or one-finger drag moves the landing page;
Ctrl+scroll or a pinch zooms the map.

What works there: the map, typed commands, every replay, file previews and **New machine**. What doesn't:

- **No live agent.** The page has no model and asks for no key; run the server locally for that tab.
- **The TypeScript port instead of C#.** Outputs can differ a little between the ports. A command that runs too long is
  stopped by the shell's own limits (20 seconds, or the loop limit), which print their own message instead of
  `[stopped after 20 seconds]`. Stop ends a replay after its current command, not during it. If the worker ever fails
  to answer within 30 seconds, the page replaces it with a fresh machine and says so.
- **Your own machine.** Each tab has its own machine, kept only in memory; a reload starts over. Nothing is sent to a server.

The tour's commands are listed twice, in `Program.cs` and `web/episodes.mjs`; change both together.

![The static page on GitHub Pages, after the autoplayed replay](screenshots/pages.png)
