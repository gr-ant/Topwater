# Output overflow (.NET, experimental)

C# only, experimental (`TW010`), off by default. The bash tool shows the model at most 30,000 characters of standard
output and 5,000 of standard error, and cuts the rest with a note ([limits](limits.md)). Some output can't simply be
produced again with `| grep` or `| head`: a web response, a live mount, an MCP tool or a host program may answer
differently the next time, or cost something to ask. With output overflow on, a stream that the tool output cuts is
also saved in full to a file inside the machine, and the note names it, so the model can read the rest with the shell
it already has:

```text
1
2
...
... [output truncated, 78894 more characters; all 108894 bytes are in /tmp/.output/1.out: read it with head, grep or sed instead of running the command again]
```

There is no evidence yet that models do better with it; an A/B run is planned but not done.

## Turning it on

```csharp
#pragma warning disable TW010 // experimental
var shell = new Shell(new ShellOptions
{
    OutputOverflow = new OutputOverflowOptions { Keep = 10, MaxBytes = 1 << 20 },
});
```

| Option | Default | What it does |
|---|---|---|
| `Keep` | 10 | How many saved streams the ring holds; saving one more deletes the oldest |
| `MaxBytes` | 1 MB | The most bytes saved from one stream; a longer one is saved up to this size, and the note says "the first N of M bytes" |

Both must be at least 1, or `new Shell` throws `ArgumentException`. `BashTool.DescriptionFor` (and so `AsAIFunction`
and the Agent Framework executor's tool) adds one sentence saying that cut output is saved under `/tmp/.output/`. The
HTTP MCP server's tool description is the same for every caller, so it doesn't change; set `ToolDescription` if you
want it there.

## The ring

- Saved streams go to `/tmp/.output/N.out` (standard output) and `/tmp/.output/N.err` (standard error), with `N`
  counting up for the life of the shell (a fork goes on from its parent's number). A call whose output isn't cut
  saves nothing.
- A file holds the stream as the tool shows it, as UTF-8 text: bytes that aren't valid UTF-8 are saved as U+FFFD, as
  they are shown, so binary output isn't kept byte for byte.
- The files are written as the agent's user, as the agent would write them: they count against
  `MaxFileSystemBytes` like any other file, so the ring takes at most `Keep` × `MaxBytes` of the disk. When the disk is
  full, the agent has put a file or a symbolic link at `/tmp` or `/tmp/.output`, or a mount covers it, nothing is
  saved and the call shows the plain note, with no error.
- Only the ring's own files are deleted when it is full. A file the agent made in `/tmp/.output` is left alone, and its
  name is skipped.
- Each saved file gets the label of the stream it holds ([labels](labels.md)): reading it is reading that output, so
  data a private source printed can't leave the machine through the file either.
- Only the call the model made saves anything; a call a command handler or an approver makes from inside it does not.
- The note appears in the text that `BashTool.ExecuteAsync`, `AsAIFunction`, the HTTP MCP server and the Agent
  Framework executor (`TopwaterShellExecutor`, when its cut is the default 30,000) return.
  `ShellResult.ToToolOutput` is unchanged and never shows it; a host that formats results itself still gets the files
  but not the note.

## Snapshots, forks and recordings

While overflow is on, `/tmp/.output` belongs to the ring. The saved files are a view of output the host already has,
not the agent's work, so `Snapshot()`, `Save`, `Fork()` and recordings (their snapshots and each call's list of changed
files) leave the whole directory out; don't keep anything else there. `Restore` empties the ring and removes the
directory, so a restored machine never has notes pointing at files it doesn't hold. With overflow off, `/tmp/.output`
is an ordinary directory.

What this leaves for you to handle:

- A new shell made with `Shell.Load` numbers from 1 again. If you go on with a conversation whose earlier notes named
  ring files, those names can come back with other output in them; restore into the same `Shell` instead, which keeps
  counting.
- A recording doesn't store `OutputOverflow`, and its snapshots hold no ring, so a recorded call that read a ring
  file fails that read on replay, and a viewer that jumps to a turn shows no ring.
- The call that first creates `/tmp/.output` lists `/tmp` among the recording's changed files.

## Audit

With the [audit trail](audit.md) on, `tool_output_sha256` is the SHA-256 of the text the model was shown, so with a
saved stream it covers the note naming the file. `stdout_sha256` and `stderr_sha256` cover the full streams as before.

## Off

With `OutputOverflow` unset (the default), the tool output, the tool description, snapshots and audit records are
byte for byte what they were before the option existed.
