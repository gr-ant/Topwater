# PowerShell in a Topwater machine (design)

Status: first slice built (`src/Topwater.PowerShell`, experimental `TW016`). C# only.

The goal: an agent runs PowerShell inside a Topwater machine and gets the same file system, mounts, limits, labels,
effect approvals and audit trail as the bash tool, and nothing it writes reaches the host.

## Routes considered

Each route was tried against the real PowerShell 7 packages on NuGet (MIT), not judged from memory. The probes ran in a
scratch console app on .NET 10 with `Microsoft.PowerShell.SDK` 7.6.10.

### a) A real runspace, locked down

The setup: `InitialSessionState.Create()` (no providers, no applications, no scripts), a short allow-list of cmdlets
copied from the default session, and `ConstrainedLanguage` mode. What the probes found:

| Probe | Result |
|---|---|
| `[System.IO.File]::ReadAllText(...)`, `[Diagnostics.Process]::Start(...)`, `[Environment]::GetEnvironmentVariable(...)`, `[System.Net.Dns]::...` | blocked: method calls on non-core types are refused |
| `Add-Type`, `New-Object`, `Import-Module`, `Start-Process`, `Invoke-WebRequest`, `& /usr/bin/id`, `id` | blocked: not in the session |
| Setting `$ExecutionContext.SessionState.LanguageMode`, `[scriptblock]::Create(...)`, `class` | blocked |
| `[xml]$x = '<a/>'; $x.Save('/tmp/pwned.xml')` | **wrote a real host file** |
| `[xml]$x = '<a/>'; $x.Load('/usr/share/mime/packages/ardour.xml'); $x.DocumentElement.Name` | **read a real host file** (`mime-info`) |
| `$HOME; $PSHOME; $PID`, `[AppDomain]::CurrentDomain.BaseDirectory`, `$PSVersionTable.OS` | **leak host paths, the process id and the OS** |
| `'aaaa…a!' -match '^(a+)+$'` | **could not be stopped**: `PowerShell.Stop()` waited 3 s and gave up; the thread keeps burning CPU |
| `function f { f }; f` | **could not be stopped** within 3 s |
| `$s = 'x' * 200000000` | **allocated 400 MB in one statement**; nothing bounds memory |
| `while ($true) { }` | stopped |

`XmlDocument` is on the engine's fixed list of types that constrained mode trusts, and its `Load` and `Save` methods
open paths on the host. That list lives inside `System.Management.Automation` and can't be changed from outside. A
check of the script's syntax tree before running it can't close it either, since the same object can be made from a
string at run time (`'<a/>' -as 'xml'`, `-as ('x' + 'ml')`). Regular expressions in the engine (`-match`, `-replace`,
`-split`, `Select-String`) run without a match timeout, which only a process-wide `AppContext` switch can change. And
an in-process engine has no way to cap the memory one script allocates.

Route (a) fails the safety rule on host file access, time and memory. It is not used.

### b) PowerShell's parser, Topwater's evaluator

`System.Management.Automation.Language.Parser.ParseInput` turns script text into a syntax tree and runs none of it. Under
`strace` (`openat`, `stat`, `connect`, `execve`, `mkdir`, `unlink`, `rename`), parsing ordinary scripts (type literals,
assembly-qualified type names, classes, enums, `data`, `workflow`, `dynamicparam`, `#requires`) opened no host file and no
socket beyond the .NET runtime's own start-up, and changed no environment variable. Two constructs are resolved against
the host *while parsing*, found in review: `using module` and `configuration` make the parser list the host's module
folders, read the module file, `/etc/passwd`, `/etc/os-release` and `~/.cache/powershell/telemetry.uuid` (and, for
`configuration`, look for a DSC store under `/etc/opt/omi`), and set the process's `PSModulePath`; and once that module
machinery is up, `using assembly PATH` opens the host file to load it. Tokenizing goes through the same parser, so the
only safe place to stop them is before it. A first attempt matched the statements' shape and was got past by a line
comment between the configuration's name and its brace, so Topwater no longer models the grammar: in one linear pass over
the raw text it refuses the word `configuration` anywhere it isn't a variable, parameter or member (after `$`, `-`, `.`
or `:`), and the word `using` (not `$using`) followed anywhere later by `module`, `assembly` or `namespace`. Such a
script never reaches the parser. This refuses scripts that merely mention the words (in a string or a comment), which is
accepted. As a backstop, `PSModulePath` is put back after every parse if it changed, and a parse error shows only its
first line, never an exception's text (with its stack frames and host paths). Parsing also fills static caches inside the PowerShell assembly, which is
harmless. It stops deep nesting by itself: 10,000 or 100,000 nested parentheses give the parse error "the script is too
complex", even on a 256 KB thread stack. A first parse takes about 80 ms (JIT), later ones a few milliseconds.

Topwater then walks the tree itself. Only the node types, cmdlets, operators, conversions and methods that Topwater
implements exist; everything else is refused before the script starts. Files are `Shell.Fs`, programs are the shell's
commands, and every loop, string and collection is counted against `ShellOptions`.

### c) A parser of our own

Writing the tokenizer and parser too would drop the dependency (and work in the trimmed CLI), but PowerShell's grammar
(expandable strings, here-strings, parameter syntax, the two parsing modes) is the part most likely to differ in small
ways from the real thing. Route (b) gets it exactly right for free. If the dependency's size becomes a problem, the
evaluator is written against the syntax-tree types and a parser of our own could feed it later.

## Chosen: route (b)

PowerShell's own parser, and an evaluator Topwater owns. It reuses the hard part (the language's syntax), and the
evaluator's safety comes from construction: it has no code path to the host, because it only knows about `Shell.Fs` and
`Shell` commands. The parser is PowerShell's code, and it is the one place where host access was found: the parse-time
constructs above, which are refused by their words before the parser runs. Nothing of PowerShell's engine runs: no runspace, no provider, no type system, no
.NET method binding.

## Escape surface and how each is closed

Tests: `tests/Topwater.PowerShell.Tests/PowerShellEscapeTests.cs`, run on `net8.0` (PowerShell 7.4's parser) and
`net10.0` (7.6's).

| Escape | How it is closed | Test |
|---|---|---|
| Host file read or write (`[IO.File]`, `[xml].Load/Save`, `-as 'xml'`, `Get-Content /etc/...`, `> file`) | Paths only ever reach `Shell.Fs`. Type names are a fixed list (`int`, `long`, `double`, `string`, `bool`, `char`, arrays of those, `hashtable`, `ordered`, `pscustomobject`, `void`, `math` for its static members); any other type name in the script is refused before it runs, and `-as` and `-is` take only those names at run time | `HostFilesCannotBeRead`, `HostFilesCannotBeWritten` (a canary file in the host's temp folder) |
| Starting a host process (`Start-Process`, `[Diagnostics.Process]`, `Invoke-Expression`, `Start-Job`, `& /usr/bin/id`) | Commands are the script's functions, Topwater's cmdlets, or programs of the machine run through `Shell` (so `/usr/bin/id` is the machine's own `id`) | `HostProcessesCannotBeStarted` (no host user name, process id or machine name in the output) |
| Network (`Invoke-WebRequest`, `[Net.WebClient]`, `[Net.Sockets.TcpClient]`, `[Net.Dns]`) | No such cmdlet or type. `curl` and `wget` are the machine's, under its web policy, labels and approvals | `TheNetworkIsNotReached` (a loopback listener sees no connection) |
| Host environment (`$env:X`, `[Environment]`, `Get-ChildItem env:`, `$PSHOME`, `$PID`) | `$env:` is the machine's environment, copied when `pwsh` starts; `$HOME` is the machine's; there is no `env:` drive, `$PSHOME`, `$PID` or `[Environment]` | `TheHostEnvironmentIsNotVisible`, `HomeAndEnvAreTheMachines` |
| Reflection and code loading (`Add-Type`, `.GetType()`, `[type]::GetType`, `[scriptblock]::Create`, `$ExecutionContext`, `class`, `using namespace`, `New-Object`) | Not implemented: refused by the check before the run, or an unknown variable or command. Methods are a fixed list per kind of value (string, array, hashtable, number and date `ToString`), static members a fixed list on `[math]`, `[string]` and `[int]` | `ReflectionAndCodeLoadingAreRefused` |
| Module or script import from host paths (`Import-Module`, `#requires -Modules`, `. /host/file.ps1`) | Not implemented, or refused before the run. Dot-sourcing and `& file.ps1` read the file from the machine | `ModulesAndScriptsFromTheHostAreNotLoaded` |
| Host access while parsing (`using module`, `using assembly`, `using namespace`, `configuration`) | Refused by their words, in one linear pass over the raw text, before PowerShell's parser sees the script (above); `PSModulePath` is restored after each parse; parse errors show their first line only | `UsingModuleDoesNotReadHostFilesAtParseTime`, `ParseTimeHostAccessIsRefusedBeforeParsing`, `ConfigurationIsRefusedWhateverIsBetweenItsParts`, `TheRefusalCheckIsOneLinearPass` |
| Infinite loops and runaway CPU | Each loop counts iterations against `MaxLoopIterations` (per loop, and ten times that per call, with each `ForEach-Object` and `Where-Object` step counting), as bash does. Each statement, pipeline stage and sort comparison checks the call's cancellation token (`MaxCallDuration`). `Group-Object` and `Select-Object -Unique` are linear | `InfiniteLoopsAndRecursionStop`, `TheCallsTimeLimitStopsALoop`, `ALongSortStopsAtTheTimeLimit` |
| Catastrophic regular expressions (`-match`, `-replace`, `-split`, `Select-String`, `-like`) | Every pattern gets the shell's match timeout, cut to the time the call has left | `CatastrophicPatternsStop` |
| Memory | No one string may pass `MaxStringBytes`, and every string and collection the evaluator makes is charged to a per-call budget of eight times that, shared by nested `pwsh` calls. Sizes are computed without overflow (a product that would overflow counts as the largest size, and a charge is never negative); a repeat count must be an Int32, as in PowerShell. `'x' * n`, `1..n`, `@() * n`, `-join`, `-replace`, `PadLeft`, `-f` (formatted item by item into a builder that checks its length as it grows) and `ToString` formats and file reads are checked before they allocate. `$a += x` grows the array in place while one variable holds it, so the usual loop stays linear | `MemoryIsBounded`, `AnOverflowingRepeatCountIsRefused`, `MultiplyingAnEmptyArrayByAHugeCountStops`, `ManyWideFormatItemsAreRefusedBeforeTheyAllocate`, `NumberFormatsAreEstimatedBeforeTheyAllocate`, `NestedPwshCallsShareOneBudget` |
| Values that hold themselves, or share one array many times (`$a[0] = $a`, `$a = @($a, $a)` repeated) | Every walk of a value (its text, truth, members, indexes, JSON, display) stops past 100 levels, and every walk counts its steps and checks the call's cancellation every thousand, since a shared array 60 levels deep has 2^60 paths; the text of a value is built in one place that also checks `MaxStringBytes` as it grows, and member access charges the arrays it builds. Other uses (pipelines, `-eq`, `-contains`, sorting, grouping) go one level down or through the text | `ASelfReferencingArrayDoesNotCrashTheHost`, `TextOfANestedArrayIsBounded`, `OtherWalksOfASelfReferencingArrayStop`, `ASharedNestedArrayUnderTheDepthLimitStopsAtTheTimeLimit` |
| Deep recursion | Functions, script blocks and script files nest at most 100 deep, `pwsh` inside `pwsh` at most 20; the parser refuses deeper syntax; the evaluator also checks for stack room before each step | `DeepSyntaxIsRefusedByTheParser`, `DeepEvaluationStopsCleanly`, `NestedPwshCallsAreBounded` |
| Script size | The script is an argument or a file of the machine, both already bounded by `MaxStringBytes` | |

Where PowerShell output reaches a sink, the shell's rules apply unchanged: reads through `Shell.Fs` join the command's
label, writes are stamped with it, a write to a mount is checked against `MountOptions.Accepts`, a mount file not
fetched yet is fetched as the shell would after a command, what a machine program prints keeps that program's label
once the script holds it, and a machine program
that a script runs (`curl`, a registered API, an MCP tool) goes through `Shell` and its approvals and audit trail the way
`xargs` runs one. The `pwsh` call itself is one command of the bash call, so the audit trail records it like any other.

## Collections and new values

Three review rounds each found an operator that walked an array without checking the call's time limit, or kept new
strings without charging them. So every element walk goes through one iterator, `Evaluator.Enumerate`, which checks the
call's cancellation at each element. The text of a value is built in one place (`JoinText`), which checks cancellation
at each step and `MaxStringBytes` as the text grows. New strings go through `Str` (length limit and budget), and new
arrays are charged per slot.

A fourth review round found strings made outside `Str` (`.Trim()`, `.Substring()`, `[string]` of an array, hashtable
keys made from values, a program's arguments) and kept in a loop, the same shape a fourth time. So the budget no longer
depends on every producer remembering `Str`: it also charges on retention. `Evaluator.Retain` runs wherever a value
becomes reachable after its expression ends: a variable (assignment, `+=`, parameters, `$args`, `foreach`'s variable),
an array element, a hashtable key or value (literal, `[key] =`, `.Add`), an object's member, and every command's output
(`Emit`, which covers pipelines and everything collected from them). It walks what it is given (arrays, objects, at most
100 deep, checking cancellation per element) and charges strings at 2 bytes a character, array slots at 8 bytes plus 16
for each boxed value, and object entries at 32 bytes. A string of 256 characters or more and every array or object is
charged once, by identity, in a weak table (so it keeps nothing alive); `Str` enters the strings it charges there, so a
string made through `Str` and then kept is not counted twice. Shorter strings are charged each time they are kept, an
over-count that is safe. The budget only grows within a call: overwriting a variable gives nothing back. So the budget
counts what a script makes and keeps within one call, not what it holds at any moment, and some scripts real pwsh runs
are refused: `$a = 1..100000; foreach ($i in 1..200) { $b = @($a) }` keeps only two arrays at a time but makes 200 copies,
and stops at the budget. Splitting such work across calls, or writing to a file, is the way round. The
creation-time checks stay: `CheckLength` bounds each string to `MaxStringBytes`, and size checks stop a large string or
array before it is allocated.

`$Matches` is charged the same way: after a `-match`, the groups' total length is charged before any group's text is
copied out, so a pattern of many overlapping groups stops before it copies the input once per group. `-replace` bounds
each match's expansion from the lengths of the groups its replacement names (`$1`, `${name}`, `$&`, `$_`) before it
expands it. Compiled patterns are cached process-wide by the core library (shared with bash), but only patterns of up
to 4,096 characters, so large patterns don't outlive the call.

The sweep below lists every operator, conversion, method and cmdlet that walks a
collection or makes new strings or arrays, and how each is bounded. `PowerShellSweepTests` runs every row marked with
a test over a 200,000-element array of 4M-character values under a 2-second limit (time), and over 300 copies of a
1M-character value (memory: each copy is charged, so the 256 MB budget stops it).

| Operator, conversion, method or cmdlet | Time: per element | Memory: what it keeps | Test |
|---|---|---|---|
| `-eq -ne -gt -ge -lt -le -like -notlike -match -notmatch` (array on the left) | `Enumerate` | result array, 8 bytes a slot | time |
| `-contains -notcontains -in -notin` | `Enumerate` | nothing | time |
| `-replace` | `Enumerate`; the regex has the call's timeout | each result `Str`; each match's expansion bounded from its groups' lengths first; array slots | time, memory |
| `-match` and `$Matches` | the regex has the call's timeout; a walk step per group | the groups' total length charged before their text is copied; `$Matches` retained (missing until the fifth round) | (`MatchesIsChargedForItsGroups`) |
| `-split`, unary `-split` | `Enumerate`; the regex has the call's timeout | each piece, 2 bytes a character and its slot | time, memory |
| `-join`, unary `-join`, `[string]::Join`, `[string]::Concat` | `JoinText` steps | `Str`, length checked as it grows | time |
| `-f` | `Enumerate` over the arguments; each format item | each argument's text `Str`; the result length-checked item by item | time, memory |
| `+` on arrays and hashtables | one copy of a bounded size | charged before the copy | time |
| `*` on strings and arrays | cancellation each repeat | size checked (no overflow) and charged before the copy | (`MemoryIsBounded`) |
| `..` | one fill of a charged size | 16 bytes an element, before | (`MemoryIsBounded`) |
| Casts: `[array]`, `[object[]]`, `[int[]]`, `[string[]]` | `Enumerate` | slots; `[string[]]` each text `Str` | time, memory |
| Indexing with an array (slices) | `Enumerate` | slots | |
| Member access on arrays (member enumeration) | a walk step each, at most 100 deep | each level's array, charged | (`ASharedNestedArray…`) |
| Text of a value (`"$a"`, `[string]`, display of scalars) | `JoinText` steps, at most 100 deep; a one-element array is its element's text, without a copy | length checked as it grows | time, memory |
| Truth of a value (`if ($a)`) | at most 100 levels | nothing | time |
| `.Contains`, `.IndexOf` on arrays | `Enumerate` | nothing | time |
| `.Split`, `.ToCharArray` on strings | one call over a bounded string | each piece / char and its slot | memory |
| `.ToUpper`, `.ToLower`, `.Replace`, `.PadLeft`, `.PadRight`, `.ToString()` | one call over a bounded string | `Str`; `Replace` and `Pad*` length-checked first | memory |
| `.Trim`, `.TrimStart`, `.TrimEnd`, `.Substring` | one call over a bounded string | `Str` (missing until the fourth round, when retention charging also covers them) | (`StringsTheScriptKeepsAreCharged`) |
| Conversion to text: `[string]`, `-as [string]` | `JoinText` steps | `Str` (missing until the fourth round) | (`StringsTheScriptKeepsAreCharged`) |
| Hashtable keys made from values (`$h[@($s, $i)] = 1`) | `JoinText` steps | the key's text `Str`, then retained (missing until the fourth round) | (`StringsTheScriptKeepsAreCharged`) |
| `.Keys`, `.Values` on hashtables | one copy | slots | |
| String `+`, expandable strings | one append, length-checked | `Str` | memory |
| Pipelines (any command's output) | `Enumerate` / `CountStep` per item | `Emit`: 8 bytes an item | |
| `foreach`, `for`, `while`, `do` | `MaxLoopIterations`, cancellation each iteration | as their statements make | |
| `Where-Object`, `ForEach-Object` (script block or member) | `CountStep` per item | output `Emit` | time, memory |
| `Select-Object -First/-Last/-Skip/-Property/-ExpandProperty` | `CountStep` per item | `-Last`'s copy and new objects charged | time |
| `Select-Object -Unique` | a walk step per item | each item's text `Str` | time, memory |
| `Sort-Object` | a walk step per key; cancellation in every comparison | 24 bytes an item | time |
| `Group-Object` | a walk step per item | each key's text `Str`; each group's array | time, memory |
| `Measure-Object` | a walk step per item | one result | time |
| `ConvertTo-Json` | a walk step per value, at most 100 deep | length checked as it grows | time |
| `ConvertFrom-Json` | `JsonDocument`, 64 deep, over bounded text | 32 bytes a value; strings `Str` | |
| `Out-String`, `Format-Table`, `Format-List`, display | a walk step per item, at most 100 deep | length checked as it grows; table cells `Str` | time, memory |
| `Select-String` | `CountStep` per line | file text and its lines; each piped item's text `Str` | time, memory |
| `Get-Content` | over a bounded file | the text and its lines | |
| `Set-Content`, `Add-Content`, `Out-File`, `Write-Host`, `Write-Error` | `JoinText` steps | length checked as it grows | time |
| `Get-ChildItem` | `CountStep` per entry | 256 bytes an item | |
| Programs of the machine (stdin, arguments, output lines) | stdin and arguments length-checked as they grow | each argument `Str`, all of them together within `MaxStringBytes` (missing until the fourth round); output `Str`, its lines charged | (`AProgramsArgumentsAreCharged`) |
| Anything kept: variables, `+=`, parameters, elements, keys, members, command output | `Retain` walks with a cancellation check per element | charged on retention, once per string or array | (`StringsTheScriptKeepsAreCharged`, `PowerShellSweepTests`) |

## Out of scope for now

- PowerShell's engine semantics beyond the subset: providers and drives (`HKLM:`, `Env:` as a drive), modules, classes,
  enums, `switch`, `trap`, `data`, workflows, jobs and runspaces, remoting, `Invoke-Expression`, `Add-Type`, .NET
  objects in general, `Get-Help`, formatting files.
- Exact `Format-Table` and `Format-List` layout. Objects print as a simple table (four properties or fewer) or list;
  scripts that need exact text should use `Select-Object -ExpandProperty`, `-join` or `ConvertTo-Json`.
- Streaming: each pipeline stage runs to completion before the next starts. Output is the same; memory is bounded by the
  budget above.
- Wildcards in a path's directory part (`/a/*/b`); only the last part may have them.
- `$env:` changes are seen by the script, not by machine programs it runs.
- The labels of a `pwsh` call are those of one command: once the script has read private data, everything it writes
  or runs after that carries the label, however the data flowed. Over-cautious rather than leaky, like bash's call
  floor.
- `#requires`: `-Version` up to the parser's own (7.4 or 7.6) and `-PSEdition Core` are met; `-Assembly`,
  `-Modules`, other editions and `-RunAsAdministrator` stop the script, as pwsh does when it can't meet them.
- The cmdlet table is C# in this first slice. If PowerShell stays, its cmdlets should move to JSON under `spec/` with a
  C#-only generator target, as bash's built-ins are.
- The trimmed and AOT CLI: the PowerShell package isn't trim-safe, so `topwater` (the CLI) doesn't carry it.

## Cost

- Package: `Topwater.PowerShell` has a normal dependency on `System.Management.Automation` (7.4.x for `net8.0`, 7.6.x
  for `net10.0`, both MIT), so a consumer restores its whole graph: 21 packages (19.3 MB) on `net10.0`, 25 (24.2 MB)
  on `net8.0`, including `Newtonsoft.Json`, `Microsoft.ApplicationInsights` and PowerShell's native library. The
  parser loads only a few of them: `System.Management.Automation.dll` and `Microsoft.Management.Infrastructure.dll`,
  and on Windows also `System.DirectoryServices.dll` and `System.Management.dll`. After parsing, the parser resolves
  type names, which builds PowerShell's table of type shortcuts (`[ciminstance]`, and on Windows `[adsi]` and
  `[wmi]`). `ParserFilesTests` parses with only those files, so a hosting app that trims the rest knows what to keep.
  The core `Topwater` package takes no new dependency.
- Measured with a throwaway console app on Linux (`dotnet publish`, framework-dependent):

  | | as shipped | if the parser's files were bundled instead |
  |---|---|---|
  | `-r linux-x64` | 13 MB, 24 files | 9.5 MB, 9 files |
  | no RID | 25 MB, 70 files | 19 MB, 23 files |
  | restore | 21 to 25 packages, 19 to 24 MB | 4 packages, 12.2 MB |

  About 2 MB of each publish is `Topwater.dll` itself.
- Why we don't bundle: carrying those files inside `Topwater.PowerShell` (with PowerShell's package as a private
  reference) saves about 3.5 MB per RID, but it hides `System.Management.Automation` from the consumer's package
  graph, so vulnerability scanners, `dotnet list package --vulnerable` and Dependabot would no longer see it, and a
  PowerShell security fix would reach users only through a new Topwater release. For enterprise users that is not
  worth 3.5 MB. (Bundling would also have had to leave out the Windows build of `Microsoft.Management.Infrastructure`,
  whose license forbids redistribution.)
- Start-up: about 80 ms for the first parse in a process (JIT), then milliseconds per call. No runspace is opened.
- AOT and trimming: not supported by the PowerShell assembly; hosts that publish trimmed should leave this package out.

## Public API

All experimental under `TW016`:

```csharp
using Topwater.PowerShell;

var shell = new Shell().RegisterPowerShell();   // adds the `pwsh` program to the machine
await shell.RunAsync("pwsh -c 'Get-ChildItem /data | Where-Object Length -gt 100 | Select-Object -ExpandProperty Name'");
await shell.RunAsync("pwsh ./report.ps1 2026");
```

- `RegisterPowerShell(this Shell shell)`: registers `pwsh`. Through it, `TopwaterSkillScriptRunner` runs `.ps1`
  skill scripts with no other change, and so does any agent with the bash tool.
- `pwsh` takes `-Command`/`-c` (a script, or `-` for stdin), `-File`/`-f` or a first argument that names a file, the
  script's arguments after it, and accepts and ignores `-NoProfile`, `-NonInteractive`, `-NoLogo` and
  `-ExecutionPolicy`. With no script it reads one from stdin.

Proposed next, not built: a `PowerShellTool` for Microsoft.Extensions.AI and Agent Framework (an `AIFunction` whose one
argument is a script, run as `pwsh -c` in the same shell under the shell's call lock), so a model that prefers
PowerShell gets a tool named for it without seeing bash.
