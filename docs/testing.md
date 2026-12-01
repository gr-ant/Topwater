# Running tests

The C# tests need a .NET 10 SDK. If the default `dotnet` is older, point `DOTNET_ROOT` at a .NET 10 install first (here:
`export DOTNET_ROOT=$HOME/.dotnet10 PATH=$HOME/.dotnet10:$PATH`).

## Before a commit (about PRECOMMIT_TIME)

```sh
dotnet test -c Release -f net10.0 --filter "Category!=Slow&(FullyQualifiedName~CorpusTests|FullyQualifiedName~CommandSpecTests|FullyQualifiedName~LimitTests)" \
  && python3 tools/spec-gen/gen.py --check && python3 tools/check_layout.py && dotnet format Topwater.sln --verify-no-changes
```

That is the corpus (real-bash recordings), the command spec and the limit tests, which is where most changes break
something. CI runs everything.

## Everything

```sh
dotnet test -c Release                      # net8.0 and net10.0
python3 tools/spec-gen/gen.py --check && python3 tools/spec-gen/test_gen.py
python3 tools/check_layout.py
dotnet format Topwater.sln --verify-no-changes
```

`--filter "Category!=Slow"` leaves out the tests that keep a wall-clock bound (see below). Try a loaded machine with
`taskset -c 0,1 dotnet test ...`.

## How the tests treat time and memory

- **A limit is tested by its outcome, not by a stopwatch.** A test that says "the call stops at its time limit" asserts exit
  code 124 and the `[stopped: ...]` trailer. To make the limit trip at once, set the internal
  `ShellOptions.DeadlineReadsBeforeTrip` (the deadline passes after that many reads of the deadline clock; 0 means at the first
  read). Real timers and `Task.Delay` are for simulating slow servers, not for measuring.
- **"It is not slow or quadratic" is a wall-clock bound** with at least 10 times the normal run time, marked
  `[Trait("Category", "Slow")]`.
- **Waits have a timeout.** Await a listener, a background task or a call through `TestHost.WaitAsync` (it reports what it was
  waiting for); wait for an event with `TestHost.UntilAsync` rather than a fixed `Task.Delay`. `TestHost.Timed` already has
  the guard.
- **Process-wide counters need the Alone collection.** A class that calls `GC.GetTotalMemory` or `GC.GetTotalAllocatedBytes`
  carries `[Collection(AloneCollection.Name)]` (the same name in Topwater.Tests and Topwater.PowerShell.Tests; the browser
  project's single `browser` collection is non-parallel too). `NonParallelCollectionTests` fails when one does not. Where
  the work stays on one thread, use `GC.GetAllocatedBytesForCurrentThread` instead.
