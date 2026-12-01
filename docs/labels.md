# Information-flow labels

C# only, experimental (`TW006`), off by default. With labels on, the machine remembers where data came from (a private
mount, a web page, one of your programs) as it moves between files, pipes and commands, and keeps it away from the
places you say it must not reach: a web host, an API endpoint, a mount.

This is step 1 of the design in decision 052. It is a mechanism with known gaps, listed below. It has not been measured
against prompt-injection attacks yet, and nothing here claims that it stops them.

```csharp
var shell = new Shell(new ShellOptions
{
    Labels = new LabelOptions { Mode = LabelMode.Enforce },
});
await shell.MountAsync("/mnt/hr", hrSource, new MountOptions { Label = DataLabel.Private });
shell.AllowWeb(new WebPolicy { Domains = ["api.example.com"], Methods = ["GET", "POST"] });
```

Now `grep salary /mnt/hr/people.csv | curl -d @- https://api.example.com/x` is refused, while
`grep salary /mnt/hr/people.csv | sort > report.txt; echo done` runs, leaves `report.txt` private, and shows the model
only `done`.

## Labels

A `DataLabel` has two parts:

| Part | Values | Meaning |
|---|---|---|
| `Integrity` | `Trusted`, `Untrusted` | whether the data can be relied on, or came at least in part from an outside party |
| `Confidentiality` | `Public`, `Private` | whether the data may leave the machine |

Data made from several pieces gets the stricter value of each part (`Join`). The default label is trusted and public:
your own data and the agent's command text start there. `DataLabel.Private` and `DataLabel.Untrusted` are shorthands.

## Sources

| Source | Label | Set with |
|---|---|---|
| A mount's files and listings | `MountOptions.Label` (trusted, public by default) | `shell.MountAsync(path, source, new MountOptions { ... })` |
| What `curl` and `wget` receive | `WebPolicy.Label` (untrusted by default) | the web policy |
| What a `RegisterApi` endpoint returns | `ApiEndpoint.Label` (untrusted by default) | the endpoint |
| What a registered program prints | `LabelOptions.Programs[name]` (nothing by default) | the label options |
| A file your app writes | trusted, public | `shell.Fs.SetLabel(path, label)` |
| One file of a mount, from its source (`TW015`) | the mount's label joined with the file's own | an `ILabeledSource`, such as `GraphSource` with [Purview sensitivity labels](connectors/purview-labels.md) |

A source that implements `ILabeledSource` is asked for each file's own label when the file's content is fetched, before
the content reaches the machine; the file gets that label joined with the mount's, so it can only rise. If the source
throws, the file gets `LabelOptions.DefaultLabel`. Names, sizes and times keep the mount's label. With labels off, the
source is never asked, and a source that labels nothing leaves the machine exactly as a plain one does.

## How labels move

- **Files.** Each file has a label. A command that reads a file takes on its label, and a file it writes gets the
  command's label (an append adds to the file's label; a full overwrite replaces it, since none of the old data is
  left). `cp` and archives keep labels, `mv` and hard links keep the file itself.
- **Commands and pipes.** Each command starts with the label of its stdin and of its caller, and what it reads joins
  in. Its output carries that label to the next stage of a pipe, into the file it is redirected to, or into a
  `$(...)`. A command that read nothing private writes public data, even next to one that did:
  `grep x private | jq . > out; echo done` makes `out` private and `done` public.
  Pipeline stages stream (.NET): a stage starts with the label of what the stage before it had written by then, and
  each piece it reads later joins in as it reads it.
- **Directory listings.** A directory's list of names has a label too. Listing a private mount gives private names, and
  adding or removing a name while a command holds private data marks the directory's listing. A redirect's target is
  command text, so `> out` adds a public name. A symbolic link's target is labeled like a file's content: reading it
  (`readlink`, `ls -l`, `stat`, following it) takes on its label.
- **The call floor.** When data enters the shell's own state or decides what runs next, the label is no longer tied to
  one command. So each call keeps a floor, which rises with `$(...)`, `read`, `mapfile`, `select`, `source`, a glob,
  `$?` and `PIPESTATUS`, and the exit status that `if`, `while`, `until`, `&&`, `||`, `set -e` or `wait` tests. Every
  command after that point in the call has at least the floor's label. This closes the one-bit leak
  (`if grep -q key private; then curl ...; fi`), and it is coarse on purpose: after a branch on private data, nothing
  else in that call may reach a public sink. Variables are covered by the floor, not labeled one by one, so a shell
  builtin or function that another program runs (`xargs`, `find -exec`, `env`, `timeout`, `command`), whose arguments
  can come from data, raises the floor by that program's label. One typed in the call doesn't: its arguments are command
  text, which the floor already covers. Traps hand back the status they found with its label.
- **The session label.** At the end of each call, the session label rises by the label of what reached the tool output
  (stdout, stderr, the exit status and the floor). The next call's command text carries the session label, because the
  model may retype what it saw: after `cat private`, `curl -d 'the secret'` is refused even though no file is read.
  `shell.SessionLabel` shows it. It only rises; restoring a snapshot sets it to the snapshot's.

Nothing the agent types lowers a label. There is no command for it, and `/proc`, the environment and `$RANDOM` are
public.

## Sinks

| Sink | Accepts | Set with |
|---|---|---|
| `curl` and `wget` requests (URL, headers and body) | public data of any integrity | `WebPolicy.Accepts` |
| `RegisterApi` requests | public data of any integrity | `ApiEndpoint.Accepts` |
| The agent's changes to a mount: writes, new and removed names, renames, links | no more than the mount's label | `MountOptions.Accepts` (raising it raises the mount's label too, since what is written there comes back) |

A hard link never spans a mount boundary (see [mounts](mounts.md#safety-and-limits)), so a write elsewhere can't change
a mount's file. A shell that tracks labels can't share its `ShellOptions.FileSystem` with another shell, since the other
one would read and write it without labels; the file system stays bound to the first shell that used it, so a new
labeled shell needs a new one (or a snapshot restored into it, or `Fork`). A mount's labels belong to its source (type
and id), so a restored mount of the same source gets them wherever the snapshot puts it.

The check uses the label of the command that makes the request or the write: everything it read, its stdin, the floor
and the session label. Under `LabelMode.Enforce`, a request that would carry more than the sink accepts is refused as a
policy block, before it is sent:

```
curl: (1) Blocked by the web policy: data from /mnt/hr/people.csv is private, and api.example.com accepts only public
data. This is final: do not retry it, change its form or send it another way
```

The message names where the data came from, goes to the command's stderr, and is repeated in the tool output's trailer
(`[blocked: ...]`), since models often add `2>/dev/null`. A refused API request exits 2, and a refused mount write fails
like any other write (`cp: cannot create regular file '/mnt/pub/a': blocked, since data from ...`).

With `LabelOptions.OnViolation = LabelViolationAction.Ask`, a web or API request asks `ShellOptions.EffectApprover`
instead (see [approving writes](web.md#approving-writes)); `EffectRequest.LabelReason` says why. A yes sends it, a no
is the usual final refusal. A mount write can't wait, so it is refused either way. A shell with `Ask` and no approver
throws `ArgumentException`.

## Dry run

`LabelMode.DryRun` tracks labels and blocks nothing: the agent sees exactly what it sees with labels off. Each would-be
violation is a `topwater.shell.label_violation` event on the call's span (see [telemetry](telemetry.md)), with
`topwater.label.sink`, `topwater.label.data` and `topwater.label.action` (`logged`, `refused` or `asked`), and
`topwater.label.source` when `EnableSensitiveTelemetryData` is set. Use it to see what enforcing would break before
turning it on.

## Snapshots, forks and recordings

A snapshot carries every file's label and the session label (format version 4; see
[snapshots](snapshots-and-recordings.md)), and so do forks and the checkpoints in a recording. A shell that tracks
labels always writes version 4, which older Topwater versions refuse to load rather than drop the labels. A shell with
labels off writes the format it wrote before.

A snapshot without labels (an older file, or a shell with labels off) restored into a shell that tracks them gives every
file and the session `LabelOptions.DefaultLabel`, which is `DataLabel.Private` unless you change it. A snapshot file is
trusted as much as whoever wrote it: labels in it are taken as they are.

## What labels don't see

Labels follow bytes inside the machine. They don't follow:

- **The model.** Anything the tool output shows the model can come back as command text. The session label is the
  answer to that, and it is blunt: once the model has seen private data, no later call in the session may send
  anything to a public sink. The way to keep a sink usable is to keep private data out of the tool output: process it
  in files and pipes and print only what may be shown.
- **Timing and length.** How long a command took, how much it printed or whether it failed can depend on private data
  without carrying its label, and so can file sizes, times and existence (`ls -l`, `stat`, `test -s`). Only names in a
  listing and file contents are labeled.
- **What the host does.** Your registered programs and mount sources see what the agent passes them; labels say what a
  program's output is, not what it does with its input.
- **Principals.** Step 1 has two levels per part, not per-user labels.

The floor and the session label make the check over-cautious rather than leaky: a benign script that branches on
private data and then fetches a public page is refused. Step 2 (labels per variable and a precise control label) would
win some of that back; it is built only if a measurement shows the cost.
