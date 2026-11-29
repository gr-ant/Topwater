# Telemetry (.NET)

The `Topwater` package reports every `Shell.RunAsync` call (and so every `BashTool.ExecuteAsync` and `AsAIFunction`
call) through the runtime's own `System.Diagnostics` types: an `ActivitySource` and a `Meter`, both named
`Topwater`. It takes no OpenTelemetry dependency. With no listener attached it does no work: a call checks
`ActivitySource.HasListeners()` and `Instrument.Enabled` and goes on as if the code were not there.

## Wiring it to OpenTelemetry

```csharp
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

using var tracing = Sdk.CreateTracerProviderBuilder()
    .AddSource("Topwater")
    .AddOtlpExporter()
    .Build();
using var metrics = Sdk.CreateMeterProviderBuilder()
    .AddMeter("Topwater")
    .AddOtlpExporter()
    .Build();
```

In an ASP.NET Core or Aspire app, the same two calls go in `AddOpenTelemetry().WithTracing(t => t.AddSource("Topwater"))`
and `.WithMetrics(m => m.AddMeter("Topwater"))`.
[`examples/AspireAgent`](../examples/AspireAgent/README.md) is a complete Aspire app: an Agent Framework agent on a
Topwater shell whose agent, model, tool and shell spans show in the Aspire dashboard, offline with a scripted model.

## The span

One span per call, of kind `Internal`, named `execute_tool bash`. Its parent is whatever span is current when the
call starts, such as your agent's turn. The names follow the OpenTelemetry GenAI conventions for running a tool;
the rest are Topwater's own, under `topwater.shell`.

| Attribute | Value |
|---|---|
| `gen_ai.operation.name` | `execute_tool` |
| `gen_ai.tool.name` | `bash` |
| `gen_ai.tool.type` | `function` |
| `process.exit.code` | the call's exit code |
| `topwater.shell.command.size` | the command line's length in UTF-8 bytes |
| `topwater.shell.stdout.size`, `topwater.shell.stderr.size` | the output's length in UTF-8 bytes |
| `topwater.shell.limit` | the safety limit that stopped the call, when one did (below) |
| `error.type` | the limit's name, or the exception's type name when the call threw or the interpreter failed; the span's status is then `Error` |
| `gen_ai.tool.call.arguments` | the command line, only with `EnableSensitiveTelemetryData` |
| `gen_ai.tool.call.result` | the tool output (`ShellResult.ToToolOutput()`), only with `EnableSensitiveTelemetryData` |

A command that fails is not a failed tool: exit code 1 from `grep` sets `process.exit.code`, not `error.type`.

The limit names are `loop_iterations`, `nesting`, `string_size` (`MaxStringBytes`), `regex_timeout` and
`call_duration` (`MaxCallDuration`). A full disk and the archive limits fail the one command, not the call, and are
not reported.

Events on the span:

- `topwater.shell.limit`, with `topwater.shell.limit`, when a limit stopped the call.
- `topwater.shell.truncated`, with `topwater.shell.truncated.by`, when something was cut short: `tool_output` when
  the output is longer than `ToToolOutput()` shows by default, `curl` or `wget` for a response past the web policy's
  size limit, or the `RegisterApi` program's name for a response past its endpoint's limit.
- `topwater.shell.label_violation` (C#, experimental), when data would reach a sink that doesn't accept its
  [label](labels.md#dry-run): `topwater.label.sink`, `topwater.label.data` (`private`, `untrusted` or both),
  `topwater.label.action` (`logged` in dry run, `refused` or `asked`), and `topwater.label.source` (a path, URL or
  program) only with `EnableSensitiveTelemetryData`.

If your agent framework also traces tool calls (Microsoft.Extensions.AI's `FunctionInvokingChatClient` with
`UseOpenTelemetry`), its `execute_tool bash` span is the parent of Topwater's: the outer one is the model's tool
call, the inner one what the shell did.

## Metrics

| Instrument | Type | Unit | Attributes |
|---|---|---|---|
| `gen_ai.execute_tool.duration` | histogram | `s` | `gen_ai.tool.name`, and `error.type` when the call failed |
| `topwater.shell.limit_hits` | counter | `{hit}` | `topwater.shell.limit` |

The histogram's count is the number of calls. On .NET 9 and later it suggests the GenAI conventions' bucket
boundaries (10 ms to 60 s).

## What stays private

The command line and the output are what the agent read and wrote, so they are left off unless you ask for them:

```csharp
var shell = new Shell(new ShellOptions { EnableSensitiveTelemetryData = true });
```

Even then a credential your `RegisterApi` endpoints or web policy send is not on any span or metric: the output is
scrubbed of it before the span sees it, as it is before the model does, and no attribute holds a header.

## Errors only the host sees

For some failures the model gets a short message and nothing more: your credential callback threw (for `api`,
`curl` or `wget`), a mounted source failed, a command you registered threw, the interpreter hit a bug, an `api`
request failed. The exception behind it, with details that may name a secret or your infrastructure and its stack
trace, goes to one callback, never to the model or the telemetry:

```csharp
var shell = new Shell(new ShellOptions
{
    OnHostError = e => logger.LogWarning(e, "Topwater call hit a host error"),
});
```

It is called on the thread running the call; an exception it throws is ignored.
