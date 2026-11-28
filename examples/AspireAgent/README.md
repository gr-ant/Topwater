# AspireAgent

A Microsoft Agent Framework agent that does its work in a Topwater shell (`TopwaterShellExecutor`, the `run_shell`
tool), run under [Aspire](https://aspire.dev) so its traces, metrics and logs show in the Aspire dashboard. It runs
offline: a scripted chat client plays the model, so no API key and no model credit are needed.

| Project | What it is |
|---|---|
| `AspireAgent.AppHost` | the Aspire AppHost (Aspire 17.0.0, a plain `Microsoft.NET.Sdk` project, no workload) |
| `AspireAgent` | the agent: three tasks in one session, then it exits |
| `AspireAgent.ServiceDefaults` | the OpenTelemetry wiring, the `AddSource`/`AddMeter` calls below |

## Run it

With the .NET 10 SDK:

```sh
dotnet run --project examples/AspireAgent/AspireAgent.AppHost
```

The first run downloads the Aspire CLI bundle (the dashboard and orchestrator) from NuGet. Open the dashboard link
it prints (`http://localhost:15000/login?t=...`). Stop it with Ctrl+C.

The agent alone, without Aspire, prints its spans and metrics to the console instead:

```sh
dotnet run --project examples/AspireAgent/AspireAgent
```

With `OPENAI_API_KEY` set (and optionally `OPENAI_MODEL`, default `gpt-5-mini`), a real model answers instead of the
script. The AppHost passes the key to the agent as a secret parameter; neither project prints it.

## What you'll see

The **agent** resource runs for a few seconds and finishes. Under **Traces**, one trace per task:

```text
invoke_agent shell-agent          Agent Framework: the agent's run
├─ chat scripted                  Microsoft.Extensions.AI: the model call that asks for the tool
├─ execute_tool run_shell         Microsoft.Extensions.AI: the model's tool call
│  └─ execute_tool bash           Topwater: what the shell did (exit code, output sizes)
└─ chat scripted                  the model call that writes the answer
```

The third task ("Count to infinity.") runs a loop that never ends. Topwater's loop limit stops it, so its
`execute_tool bash` span is an error with `error.type` and `topwater.shell.limit` set to `loop_iterations`, and a
`topwater.shell.limit` event. Under **Metrics**, the `Topwater` meter has `gen_ai.execute_tool.duration` and
`topwater.shell.limit_hits`; the AI meters have the model calls' durations.

The command lines and outputs are left off the spans. To see them, create the shell with
`new Shell(new ShellOptions { EnableSensitiveTelemetryData = true })`, and the chat client and agent with
`UseOpenTelemetry(configure: o => o.EnableSensitiveData = true)`.

## The wiring

`AspireAgent.ServiceDefaults/Extensions.cs` listens to three sources, each of which is also a meter:

```csharp
tracing.AddSource("Topwater", "Experimental.Microsoft.Agents.AI", "Experimental.Microsoft.Extensions.AI");
metrics.AddMeter("Topwater", "Experimental.Microsoft.Agents.AI", "Experimental.Microsoft.Extensions.AI");
```

`Program.cs` turns on the Agent Framework and Microsoft.Extensions.AI spans with `UseOpenTelemetry()` on the chat
client and on the agent. Topwater needs nothing more than the listener. See [docs/telemetry.md](../../docs/telemetry.md)
for every attribute.
