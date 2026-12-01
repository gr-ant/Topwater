# Topwater.Python

`python3` for a [Topwater](https://github.com/gr-ant/Topwater) shell: real CPython 3.14, compiled to WebAssembly and
run in-process with Wasmtime, that reads and writes the machine's virtual files and nothing else. No host files,
sockets, processes or network. Experimental (`TW018`).

```bash
dotnet add package Topwater.Python --prerelease
```

```csharp
using Topwater;
using Topwater.Python;

#pragma warning disable TW018 // experimental
var shell = new Shell().RegisterPython();   // or RegisterPython(new PythonOptions { MaxMemory = 128L << 20 })
var r = await shell.RunAsync("python3 -c 'import json; print(json.dumps({\"ok\": True}))'");
```

The interpreter is [bashkit](https://github.com/everruns/bashkit)'s CPython build (MIT), carried in this assembly and
checked against pinned SHA-256 hashes before use. It runs on [Wasmtime](https://www.nuget.org/packages/Wasmtime) over
Topwater's own WASI implementation, never Wasmtime's, which maps real directories. The first `RegisterPython` in a
process compiles it (seconds); set `PythonOptions.CacheDirectory` to keep the compiled code between processes. Each
call then costs a few milliseconds.

Limits, the security model and the differences from Ubuntu's `python3` are in
[docs/python.md](https://github.com/gr-ant/Topwater/blob/main/docs/python.md). The interpreter's notices (CPython,
zlib, SQLite, libmpdec, Expat, HACL*, wasi-libc) are in the package's `THIRD-PARTY-NOTICES.md`.
