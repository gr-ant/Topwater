# Topwater.PowerShell

A `pwsh` program for a [Topwater](https://github.com/gr-ant/Topwater) shell. The agent's PowerShell scripts run inside
the machine: on its files and mounts, with its programs, under its limits, labels, approvals and audit trail. Nothing
reaches the host.

```bash
dotnet add package Topwater.PowerShell --prerelease
```

```csharp
using Topwater;
using Topwater.PowerShell;

var shell = new Shell().RegisterPowerShell();   // experimental: TW016
```

What the agent types:

```console
pwsh -c 'Get-ChildItem /data -Recurse -File | Where-Object Length -gt 1000 | Select-Object -ExpandProperty FullName'
pwsh -c '$rows = Get-Content people.json -Raw | ConvertFrom-Json; $rows | Sort-Object Age | Select-Object -First 3'
pwsh ./report.ps1 -Year 2026
```

PowerShell's own parser reads the script (the `System.Management.Automation` package); Topwater runs a subset of the
language and about thirty common cmdlets itself. `using module`, `using assembly`, `using namespace` and `configuration`
are refused before the parser sees the script, since PowerShell's parser resolves them against the host while parsing. No PowerShell runspace is opened, so there are no .NET types beyond
basic ones, no modules and no `Add-Type`; any other command name runs a program of the machine. With the bash tool,
`TopwaterSkillScriptRunner` (Topwater.Agents) then runs `.ps1` skill scripts too.

See the [PowerShell guide](https://tpwtr.com/docs/powershell/) for what is supported and what isn't, and the
[design notes](https://github.com/gr-ant/Topwater/blob/main/docs/design/powershell.md) for why it is built this way and
how each way out is closed.
