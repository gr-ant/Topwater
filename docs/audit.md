# Audit trail (.NET, experimental)

C# only, experimental (`TW007`), off by default. With an audit trail on, each call to `Shell.RunAsync`, and so each
`bash` tool call through any adapter or the MCP server, writes one record to a sink your application owns. Records are
chained: each one carries the MAC of the one before, so `AuditLog.Verify` can show that each shell's chain in a log is
whole, or name the first line where a record was edited, removed, moved or duplicated. Whole chains are a different
matter (see [Checking a log](#checking-a-log)).

It is the record a security or compliance reviewer asks for: who the agent acted for, what it ran, what it sent out,
which requests a person approved or refused, which data the labels kept in, and a digest of exactly what the model was
shown. The agent never sees the sink or the key.

## Turning it on

```csharp
#pragma warning disable TW007 // experimental
using var file = File.AppendText("agent-audit.jsonl");
file.AutoFlush = true;
var log = TextWriter.Synchronized(file); // Shells may run at the same time; one line must not cut into another.

var shell = new Shell(new ShellOptions
{
    Audit = new AuditOptions
    {
        Sink = line => log.WriteLine(line),
        Key = auditKey,                  // at least 16 bytes, for example a secret from Azure Key Vault
        Principal = "entra:TENANT:OBJECT", // who the agent acts for
    },
});
```

| Option | Default | What it does |
|---|---|---|
| `Sink` | (required) | Receives each record as one line of ASCII JSON, without a line ending, after the call ends |
| `Key` | `null` | HMAC-SHA256 key for the chain; without one, plain SHA-256 (see below) |
| `Principal` | `null` | Written into every record |
| `IncludeSensitiveData` | `false` | Also write the command text and full URLs (query and fragment) |
| `StopOnSinkFailure` | `false` | After the sink throws, refuse calls without running them until a record gets through |

The sink is called on the thread running the call, once per call, never concurrently for one shell, and in the order
of the records' numbers; don't run the shell from inside it. Shells run at the same time, so a sink several shells
share must be thread-safe. Send the lines
wherever your logs go: a file a log shipper collects, Azure Monitor's Logs Ingestion API (and from there Microsoft
Sentinel), or your own store. Each shell starts its own chain (`Shell.AuditChain`); a fork or a shell restored from a
snapshot is a new shell and starts a new chain. Many shells may write to one log.

With the HTTP MCP server, set it per caller in `CreateOptions`, which receives the principal:

```csharp
options.CreateOptions = principal => new ShellOptions
{
    Audit = new AuditOptions { Sink = auditSink, Key = auditKey, Principal = principal },
};
```

## What a record holds

```json
{"v":1,"chain":"6f0c...","seq":7,"time":"2026-11-29T03:12:45.118Z","principal":"entra:TENANT:OBJECT",
 "command_sha256":"...","exit":0,"stdout_bytes":12,"stdout_sha256":"...","stderr_bytes":0,"stderr_sha256":"...",
 "tool_output_sha256":"...",
 "web":[{"method":"POST","url":"https://api.example.com/tickets","status":201}],
 "effects":[{"kind":"web","program":"curl","method":"POST","target":"https://api.example.com/tickets",
             "body_sha256":"...","body_bytes":41,"approved":true}],
 "labels":[{"sink":"api.example.com","data":"private","action":"refused"}],
 "prev":"...","mac":"..."}
```

(Wrapped here; a real record is one line.)

| Field | Meaning |
|---|---|
| `v` | Record format version, 1 |
| `chain`, `seq` | The shell's chain id and the record's number in it, from 1 |
| `time` | When the record was written, real UTC time (also on a shell with a virtual clock) |
| `principal` | `AuditOptions.Principal`, when set |
| `tool` | For `Topwater.Agents`' file store (`file_store`) and `apply_mount_changes`, which work without a command line: the tool's name |
| `command_sha256` | SHA-256 of the command line as the model sent it; `command` holds the text with `IncludeSensitiveData`. For a `tool` record, the action instead: the file store's operation and path (`Write notes/a.md`), or the function's name and mount |
| `exit` | The exit code; absent with `cancelled: true` when the call threw or was cancelled. A `tool` record has `exit: 1` when the tool threw, or when `apply_mount_changes` didn't apply every change |
| `refused` | `true` when `StopOnSinkFailure` refused the call and nothing ran |
| `stdout_*`, `stderr_*` | Size and SHA-256 of the call's output |
| `tool_output_sha256` | SHA-256 of `ShellResult.ToToolOutput()`, the text most adapters hand the model (`Topwater.Agents`' `run_shell` formats its own) |
| `limit`, `fault` | The safety limit that stopped the call, or the interpreter bug that ended it |
| `web` | Each `curl`/`wget` request: method, URL, status (0 for none), and `error` when it failed (`refused` for an approver's no) |
| `effects` | Each [effect approval](web.md#approving-writes): kind (`web`, `api`, `tool`), program, method, target, body digest and length, `approved`, the approver's `reason`, and `repeat: true` when the same effect was refused again without asking |
| `labels` | Each [label](labels.md) violation: the sink, the data's label and the action (`refused`, `asked` or `logged` in dry run) |
| `prev`, `mac` | The previous record's MAC (64 zeros for the first) and this record's |

Every list shows at most 64 entries, and stops early once the record reaches 48 KB; it counts the rest in
`web_dropped`, `effects_dropped` or `labels_dropped`. Every string is escaped and cut at 256 characters (command text at
4,096), and the record is ASCII, so nothing the agent types can break a line, forge a field or make a record too long
to verify (a record stays under about 128 KB). Without `IncludeSensitiveData`, URLs keep only their scheme, host, port and
path. A credential your web policy or `RegisterApi` endpoint adds never appears.

## Checking a log

```csharp
var result = AuditLog.Verify(File.ReadLines("agent-audit.jsonl"), auditKey);
if (!result.IsValid)
{
    Console.WriteLine($"line {result.FirstBadLine}: {result.Problem}");
}
```

`Verify` checks each record's MAC, that its `seq` follows the last one of its chain, and that its `prev` is that
record's MAC. Chains of several shells may be interleaved. It reads lines of at most 1 MB and blank lines are skipped.

What it shows depends on the key:

- **With a key**, nobody without the key can edit, remove, reorder or insert a record inside a chain without `Verify`
  finding it.
- **Whole chains** are not covered by the chain itself: a chain removed entirely, or a whole chain from another log
  written with the same key, still verifies, and so does a different order between chains. Keep each shell's
  `Shell.AuditChain` with its latest `Shell.AuditHead` somewhere the log's writer can't change, and compare that set with
  `result.Heads`: a missing, extra or older entry is the sign.
- **Without a key**, anyone can recompute the chain from the start, so it shows accidental damage, not a deliberate
  rewrite. Use a key, or anchor the head (below).
- **A cut-off tail** verifies, because what is left is a whole chain. Store `Shell.AuditHead` (the newest record's MAC)
  somewhere the log's writer can't change, and compare it with `result.Heads[chainId]`.
- **A chain must start at record 1**, so verify a rotated log with its earlier files first.

## When the sink fails

An exception from the sink goes to `ShellOptions.OnHostError`. The chain still moves on, so the lost record shows as a
break when the log is verified. With `StopOnSinkFailure`, the next call doesn't run: the model gets exit code 1 and
`bash: the host's audit log is unavailable, so this command was not run; retrying will not help until the host fixes
it`, and the refusal is itself written to the sink. Once a record gets through, calls run again.

## What it doesn't record

- What a `Topwater.Agents` file store read or wrote, or what `apply_mount_changes` changed, beyond the action, its
  result's digest (a read's text, the function's answer to the model) and its exit code (1 when it threw). These
  tools are refused like a call while `StopOnSinkFailure` holds, with an `IOException`. Reviewing the changes
  (`ReviewAsync`) writes no record.
- In a replay, effect decisions come from the recording and are not listed.
- Requests that registered programs (`RegisterApi`) make without needing approval, reads by mounts and MCP tools that
  need no approval, and the details of a mount's change set. They show in the call's digests and exit code only.
- The model's reasoning or the conversation; record those in your agent framework.
- What host programs (`RegisterHostCommand`) do outside the machine.

Topwater makes no claim that a log satisfies any particular law, regulation or standard; that is for your auditors.
