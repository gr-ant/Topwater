# PowerShell

`pwsh` lets an agent run PowerShell inside the machine. Scripts work on the machine's files and mounts and can call its
programs, under the same limits, labels, approvals and audit trail as the bash tool. Nothing a script does reaches your
computer.

It is a subset of PowerShell, not the full product: PowerShell's own parser reads the script, and Topwater runs it. .NET
only, experimental (`TW016`), in its own package, `Topwater.PowerShell`.

- [Enabling it](#enabling-it)
- [What works](#what-works)
- [What doesn't](#what-doesnt)
- [Safety](#safety)
- [Package size](#package-size)

## Enabling it

```bash
dotnet add package Topwater.PowerShell --prerelease
```

```csharp
#pragma warning disable TW016 // experimental
using Topwater;
using Topwater.PowerShell;

var shell = new Shell().RegisterPowerShell();   // adds the pwsh program to the machine
```

The agent still has one tool, `bash`, and runs PowerShell through it:

```console
$ pwsh -c '$rows = Get-Content people.json -Raw | ConvertFrom-Json; $rows | Sort-Object Age | Select-Object -First 2'

Name Age
---- ---
Bo    29
Ada   36

$ pwsh ./report.ps1 -Min 36 | sort -r
Cy is 51
Ada is 36
```

`pwsh` takes `-Command` or `-c` (a script, or `-` for standard input), and `-File` or `-f`, or a first argument that names
a file, with the script's arguments after it. With no script it reads one from standard input. `-NoProfile`,
`-NonInteractive`, `-NoLogo` and `-ExecutionPolicy` are accepted and ignored.

With `Topwater.PowerShell` registered, [Agent Skills](agent-skills.md) scripts ending in `.ps1` run too.

## What works

| Area | Supported |
|---|---|
| Language | variables, arrays, hashtables, `if`, `for`, `foreach`, `while`, `do`, functions, `param`, script blocks, `try`/`catch`, expandable strings, pipelines, dot-sourcing a file of the machine |
| Operators | comparison, `-like`, `-match`, `-replace`, `-split`, `-join`, `-contains`, `-in`, `-f`, `..`, arithmetic |
| Types | `int`, `long`, `double`, `string`, `bool`, `char`, arrays of those, `hashtable`, `ordered`, `pscustomobject`, and the static members of `math` |
| Files | `Get-ChildItem`, `Get-Item`, `Get-Content`, `Set-Content`, `Add-Content`, `Out-File`, `New-Item`, `Remove-Item`, `Copy-Item`, `Move-Item`, `Test-Path`, `Join-Path`, `Split-Path`, `Get-Location`, `Set-Location` |
| Data | `Where-Object`, `ForEach-Object`, `Select-Object`, `Sort-Object`, `Group-Object`, `Measure-Object`, `Select-String`, `ConvertTo-Json`, `ConvertFrom-Json` |
| Output | `Write-Output`, `Write-Host`, `Write-Error`, `Write-Warning`, `Write-Verbose`, `Write-Debug`, `Out-Null`, `Out-String`, `Format-Table`, `Format-List` |

The usual aliases work (`gci`, `gc`, `?`, `%`, `select`, `sls`, ...). Any other command name runs a program of the machine, so
`Get-Content log.txt | grep -c ERROR` mixes both.

## What doesn't

A script that uses something unsupported stops with a message that names it, such as `pwsh: 'switch' is not supported
(line 1).`

- **.NET types** beyond the basic ones above: `[System.IO.File]`, `New-Object`, `Add-Type`, reflection.
- **Modules:** `Import-Module`, `using module`, and every cmdlet not in the table, `Get-Date` and `Invoke-WebRequest`
  among them. For web requests, use the machine's `curl` under your [web policy](web.md).
- **Language features:** `switch`, `trap`, classes, enums, workflows, jobs, remoting, `Invoke-Expression`.
- **Exact table layout.** `Format-Table` and `Format-List` print a simple table or list. A script that depends on exact
  text should use `Select-Object -ExpandProperty`, `-join` or `ConvertTo-Json`.
- **Streaming.** Each stage of a PowerShell pipeline finishes before the next starts.
- **Environment changes.** A script sees its own changes to `$env:`, but the programs it runs do not.

Scripts that mention `using module`, `using assembly`, `using namespace` or `configuration` are refused before they are
parsed, even when the words are only in a string or a comment. PowerShell's parser looks those up on the host, so
Topwater stops them first.

## Safety

No PowerShell engine is started: no runspace, no providers, no .NET method calls. Topwater reads the parsed script and
runs only the statements, cmdlets and methods it implements, and those work only on the machine's files and programs.

Loops, memory, regular expressions and nesting are all bounded, as they are for bash ([limits](limits.md)). Memory is counted
by what a script creates during a call, not by what it holds at one moment, so a script that copies a large array
hundreds of times can be stopped even though real PowerShell would finish it. Split that work across calls, or write to
a file.

The [design notes](design/powershell.md) list each way out that was considered, how it is closed and the test that
covers it.

## Package size

The package depends on `System.Management.Automation`, PowerShell's own assembly (MIT), for the parser. An app published
for Linux x64 grows by about 11 MB. The first script in a process takes about 80 ms longer while the parser loads.
PowerShell's assembly doesn't support trimming or native AOT, so leave the package out of apps published that way. The
`topwater` command line doesn't include it.
