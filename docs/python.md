# Python (opt-in, .NET)

`python3` runs real CPython 3.14, compiled to WebAssembly, inside the machine. It reads and writes the machine's files
and nothing else: no host file, socket, process or thread. It is off unless your application turns it on, and the
interpreter comes in its own package, `Topwater.Python`, so the core packages stay small and free of native code.
.NET only, experimental (`TW018`); the Python and TypeScript packages don't have it.

- [Enabling it](#enabling-it)
- [What works](#what-works)
- [Differences from python3 on Ubuntu](#differences-from-python3-on-ubuntu)
- [Limits](#limits)
- [Cost](#cost)
- [Security model](#security-model)
- [Mounts, labels, snapshots and recordings](#mounts-labels-snapshots-and-recordings)
- [How it is built](#how-it-is-built)

## Enabling it

```bash
dotnet add package Topwater.Python --prerelease
```

```csharp
using Topwater;
using Topwater.Python;

#pragma warning disable TW018 // experimental
var shell = new Shell().RegisterPython();   // or RegisterPython(new PythonOptions { MaxMemory = 128L << 20 })
await shell.RunAsync("printf 'name,qty\\nbolt,3\\nnut,5\\n' > /tmp/parts.csv");
var r = await shell.RunAsync("""python3 -c 'import csv; print(sum(int(r["qty"]) for r in csv.DictReader(open("/tmp/parts.csv"))))'""");
Console.WriteLine(r.Stdout);   // 8
```

`RegisterPython` loads the interpreter the first time a process uses it and keeps it for every shell after that. It
throws `PythonUnavailableException` in your code, not in front of the agent, when the interpreter can't be loaded
(Wasmtime has no native library for the platform, or the embedded files don't match their pinned hashes).

| `PythonOptions` | Default | |
|---|---|---|
| `MaxMemory` | 256 MB | WebAssembly memory for one call (64 MB to 4 GB). The interpreter starts at about 40 MB; past the limit a program gets `MemoryError` |
| `CacheDirectory` | none | A folder of yours where the compiled interpreter is kept between processes, so only the first process compiles it ([Cost](#cost)). It holds machine code: give it the same trust as your own program files ([Security model](#security-model)) |

Until `RegisterPython` is called, `python3` is `command not found`, as on a fresh Ubuntu image. There is no `python`
alias (Ubuntu has none without `python-is-python3`), no `pip` and no interactive prompt. Once registered, the bash
tool's description lists `python3` among the application's programs, so the model knows it is there.

[Agent Skills](agent-skills.md) scripts written in Python run through it: `TopwaterSkillScriptRunner` runs a `.py`
script with `python3` when the shell has one.

## What works

- `python3 -c CODE`, `python3 FILE`, `python3 -m MODULE` (`json.tool`, `zipfile`, `base64`, your own module in the
  current directory), a program on stdin (`python3`, `python3 -`), `sys.argv`, exit statuses (`sys.exit`; an uncaught
  exception is exit 1 with the traceback on stderr), `#!/usr/bin/env python3` scripts, pipelines, redirections and
  `$(...)`.
- The standard library that makes sense without processes or sockets: `json`, `csv`, `re`, `pathlib`, `os.walk`,
  `shutil`, `tempfile`, `glob`, `argparse`, `sqlite3`, `zlib`, `gzip`, `zipfile`, `hashlib`, `decimal`, `fractions`,
  `statistics`, `datetime`, `xml.etree`, `configparser`, `tomllib`, `textwrap`, `dataclasses`, `asyncio` and the other
  pure-Python modules.
- Files: `open`, `os`, `pathlib` and `shutil` work on the machine's files as the agent's user, with its permissions,
  umask and disk cap. A file the program leaves open is saved when it ends, as a real process's is.
- The environment holds the shell's exported variables and `PWD`, nothing of the host's; `os.getcwd()` is the shell's
  directory.

Not there, and failing with an exception rather than hanging: `pip` and third-party packages; processes
(`subprocess` raises `OSError`; `os.system`, `os.fork` and `os.exec*` don't exist, so `AttributeError`); threads
(`RuntimeError`); sockets (`OSError`; `socket.create_connection` fails with `AttributeError`, there is no
`getaddrinfo`); `ctypes`, `ssl`, `multiprocessing` (`ModuleNotFoundError`). The network: `urllib.request`,
`http.client`, and the small `requests` and `httpx` look-alikes built into the interpreter fail with their usual
connection error (`URLError`, `ConnectionError`, `ConnectError`) and the reason `python3 has no network access in this
machine`, even in a shell whose [web policy](web.md) lets `curl` through; nothing is sent, and no
[effect approver](web.md#approving-writes) is asked. Nothing is kept between calls: each call starts from the same freshly
started interpreter.

These standard modules fail to import (`ModuleNotFoundError`), besides the Windows-only ones that fail on Ubuntu too:
`antigravity`, `bdb`, `bz2`, `cProfile`, `cmd`, `compileall`, `ctypes`, `curses`, `dbm`, `doctest`, `ensurepip`,
`fcntl`, `ftplib`, `grp`, `idlelib`, `imaplib`, `lzma`, `mailbox`, `mmap`, `modulefinder`, `multiprocessing`, `netrc`,
`pickletools`, `plistlib`, `poplib`, `profile`, `pstats`, `pty`, `pwd`, `pyclbr`, `pydoc`, `pydoc_data`, `readline`,
`resource`, `rlcompleter`, `shelve`, `smtplib`, `socketserver`, `ssl`, `syslog`, `tabnanny`, `termios`, `this`,
`tkinter`, `trace`, `tty`, `turtle`, `turtledemo`, `unittest`, `venv`, `wave`, `webbrowser`, `wsgiref`, `xmlrpc` and
`zipapp`.

## Differences from python3 on Ubuntu

Ubuntu 24.04 has Python 3.12; this is 3.14. The [corpus](../tests/corpus/README.md) area `python` (82 cases: files,
`csv`, `json`, `re`, `pathlib`, `os.walk`, `argparse`, tracebacks, exit codes, stdin, `zipfile`, `gzip`, `sqlite3` and
more) was recorded from `python3` on ubuntu:24.04 and passes, except the `sys.executable` case below. Beyond the version:

| | Ubuntu | Topwater |
|---|---|---|
| `python3 --version` | `Python 3.12.3` | `Python 3.14.8` |
| `--help`, `-h` | CPython's help | a short help of our own (`spec/commands/python3.json`) |
| Error numbers | Linux's (`[Errno 2] No such file or directory`) | WASI's (`[Errno 44] No such file or directory`); the names (`FileNotFoundError`) and texts match |
| `sys.platform`, `sys.executable` | `linux`, `/usr/bin/python3` | `wasi`, empty |
| `isatty()` | depends on the terminal | always false: stdio is a pipe, as in a tool call |
| Output | streamed | collected and written when the program ends, in the order it was written, so `2>&1` interleaves stdout and stderr as Ubuntu does |
| File modes | `os.chmod`, `os.stat().st_mode` permission bits | `st_mode` holds only the file type; `os.chmod` does nothing; the `mode` of `os.open` is ignored (new files get the shell's `umask`); `os.access` answers only whether the file exists |
| Interpreter | reads `PYTHONPATH` and the other `PYTHON*` variables | isolated: those variables are passed on but ignored. The common standard modules are already loaded when the program starts, so a `json.py` beside the program doesn't shadow `json` (a module of its own name still imports) |
| Time zone | `TZ` and `/etc/localtime` | always UTC |
| Descriptors and devices | `/dev/stdin`, `/dev/urandom`, `/dev/fd/N`, `<(...)` | only descriptors 0 to 2 are inherited; those paths can't be opened (read `sys.stdin`; use `os.urandom`) |
| Two writers at once | writes to different parts of one file both land | each `python3` reads a file when it opens it and writes it back whole when it closes it, so two shells sharing one file system and writing one file at the same moment don't merge: the later close wins |
| Reading a mounted file the command did not name | — | fetched from the source while the program waits ([mounts](#mounts-labels-snapshots-and-recordings)) |
| `os.getuid()` and other process calls | the real ids | absent, as in any WASI build of Python |
| `random`, `time` | — | real randomness (fresh in every call) and the shell's clock, so a shell with a virtual `StartTime` shows its time |

## Limits

| Limit | Default | What happens |
|---|---|---|
| Time | the call's limit (`MaxCallDuration`, 120 s), or `timeout N`, or the caller's cancellation token | the program is stopped: exit 124 under `timeout`, or the call ends with the usual time-limit note. A busy loop is interrupted by WebAssembly epochs (every 10 ms); `time.sleep` wakes at the deadline |
| Memory | 256 MB (`MaxMemory`, 64 MB to 4 GB) | `MemoryError` inside Python; the next call starts fresh |
| Recursion | Python's own limit (1,000) | `RecursionError`. C-level recursion past the 2 MB WebAssembly stack (a raised `sys.setrecursionlimit`, a deeply nested `json.loads`) ends the program with `python3: fatal error: the interpreter ran out of stack` (exit 1); the host goes on |
| Files | the disk cap (`MaxFileSystemBytes`, 128 MB) | `OSError: [Errno 51] No space left on device` at the write that would pass it, as for a zip bomb's `extractall` |
| Open-file buffers | `MaxMemory` in all, 2 GB for one file | `No space left on device`; `File too large` past 2 GB |
| Output | `MaxStringBytes` (32 MB), stdout and stderr together | the call ends with the usual "output too large" note |
| Open files | 1,024 descriptors | `OSError: [Errno 33]` |

## Cost

Measured on an 8-core Linux x64 machine that was also running other test suites (load average about 50), so the
numbers are upper bounds:

| | Time |
|---|---|
| The first `RegisterPython` in a process, compiling the 17 MB module with Cranelift | 12 to 15 s on that loaded machine; a few seconds on a quiet one |
| The first `RegisterPython` with a filled `CacheDirectory` (loads the 42 MB compiled module) | about 3 s loaded |
| The first call after that | 0.5 to 1 s (the process touches the module's code for the first time) |
| Each later `python3 -c 'print(1)'` | 4 ms at best, 10 to 30 ms median under that load (`echo 1`: 2 to 18 ms) |

Each call instantiates the module afresh: the interpreter was pre-initialized at build time with
[Wizer](https://github.com/bytecodealliance/wizer), so a call copies an already-running interpreter instead of
starting one, and nothing a program does reaches the next call.

Sizes: the `Topwater.Python` package is 10 MB (the interpreter, gzipped, and the standard library zip, embedded in its
assembly). It depends on the [`Wasmtime`](https://www.nuget.org/packages/Wasmtime) package (Apache-2.0 WITH
LLVM-exception, 52 MB, native libraries for linux, osx and win on x64 and arm64). A published app carries one native
library per runtime identifier: `dotnet publish -r linux-x64` adds 40 MB (`libwasmtime.so` 30 MB, `Topwater.Python.dll`
10 MB), win-x64 32 MB, osx-arm64 34 MB; a publish without `-r` carries all six.

## Security model

Isolation comes from the WebAssembly boundary, not from Python. The program can call only the WASI preview1
functions that Topwater implements itself (`src/Topwater.Python/Wasi.cs`) and two HTTP functions that always refuse;
it has no way to name a host file, socket, process or thread.

- **Files** are the machine's virtual files, reached through the same filesystem calls every command makes, as the
  agent's user: read-only mounts and root-owned files refuse writes with `PermissionError`, staged mounts record the
  writes as pending changes, and `..` stops at `/`, which is the whole machine. Topwater never uses Wasmtime's own
  WASI, which maps real host directories: the guest's one preopened directory, `/`, is the machine's root.
- **The standard library** is served from memory at `/usr/local/lib/python314.zip`, read-only (writes, renames,
  removal and links fail). Shell commands don't see it.
- **The network** is not there. WASI preview1 has no socket creation, the socket functions answer `ENOTSUP`, and the
  interpreter's HTTP bridge is answered with a refusal. Topwater's web policy and approvals are never consulted
  because nothing is ever sent.
- **The environment** is the shell's exported variables and `PWD`; the host process's environment never reaches it.
- **The interpreter** files are checked against pinned SHA-256 hashes every time a process loads them. A compiled
  module from `CacheDirectory` is native code that is not compiled again, so it is checked another way:
  - The folder holds a secret, `cache.key` (32 random bytes, made on first use, mode 0600). Each cache file starts with
    an HMAC-SHA256 of the rest under that secret, the pinned module hash and the Wasmtime version, so only someone who
    can read the secret can make a file that loads. A file whose HMAC doesn't match is compiled afresh and replaced.
  - On Linux and macOS, the folder must be a real folder (not a link) owned by the user the process runs as, with no
    group or other write permission; otherwise the cache is not used at all (no read, no write). The key file and the
    cache file must be regular files, not links, owned by that user and writable by nobody else, which Topwater checks
    on the open handle it then reads them from. Topwater creates the folder 0700 and its files 0600. A key file of the
    wrong size, or one that fails those checks, is replaced with a new secret, so the cache is compiled again once.
  - Not covered: the folder is checked by its path, then its files are opened by path, so only someone who can rename
    the folder or a folder above it (its owner, a parent's owner, or root) could swap it in between. Keep the cache in
    your own home or application data folder.
  - On Windows the folder's owner and access list are not checked: put the cache in a folder only your user can reach,
    such as one under `%LOCALAPPDATA%`, never a shared one.

  This keeps out stale files and files planted by other users; not a program running as your own user (or as root),
  which could change your code anyway.
- **Hostile programs** fail inside Python or end the program, never the host; `tests/Topwater.Tests/PythonTests.cs`
  covers each: host paths through `open`, `os.open`, `os.listdir`, `pathlib`, `io.FileIO`, `importlib` and `sys.path`
  (not found; a write lands in the machine), `/proc/self/*`, `..` and symbolic links out of the root, writing,
  renaming, truncating or replacing the standard library and paths through it, the host's environment, `subprocess`,
  `os.system`, `os.fork`, `os.exec*`, threads, sockets, `ctypes`, `ssl`, HTTP with a permissive web policy, a busy
  loop, `time.sleep`, cancellation, `bytearray` and string bombs, deep recursion with the limit lifted, a file that
  fills the disk, a 1 GB zip bomb (`extractall` and `read`), an output flood, writes that repeat one buffer, closing
  and exhausting descriptors.

## Mounts, labels, snapshots and recordings

`python3` is a command like any other: the call lock, limits, [labels](labels.md), approvals and the
[audit trail](audit.md) apply to it. Reading a private file makes what the program writes private, and printing it
makes the session private, as with `cat`.

A mounted file the command names (`python3 /mnt/notes/report.py`) is fetched before the program starts, like for any
command. One the program finds by itself (`open("/mnt/notes/plan.md")`, `os.listdir` of a folder not listed yet) is
fetched while the program waits, within the call's time; other commands say "run the command again" instead. `timeout`
and the caller's cancellation end that wait, as they end any command's fetch, and the program goes on only after the
fetch has stopped.

A change the program makes in a `live` mount is applied when the program has ended, as for any command: if the source
refuses it, the program has already seen its write succeed, and the refusal is printed after its output. `python3`'s
exit status stays the program's, as `echo x > /mnt/live/f` keeps 0.

`python3` keeps nothing between calls, so snapshots and forks need nothing new: a fork keeps the command. To replay a
recording that ran `python3`, register it in the replay's configure callback:
`await recording.ShellAtAsync(n, s => s.RegisterPython())`.

## How it is built

The interpreter is [bashkit](https://github.com/everruns/bashkit)'s CPython 3.14.8 build for `wasm32-wasip1` (MIT),
copied unchanged into `assets/python-wasm` and pinned by SHA-256: `PROVENANCE` names the bashkit commit, `MANIFEST`
the hashes, and bashkit's `guest/build.sh` rebuilds it from pinned sources (CPython 3.14.8, WASI SDK 24, zlib 1.3.1,
SQLite 3.50.4, pre-initialized with Wizer). .NET reads no xz, so the package embeds the same module gzipped,
`python.wasm.gz`, written reproducibly from `python.wasm.xz` by `tools/python_wasm_gz.py` (`--check` verifies it);
it checks the decompressed module's hash when it loads it. CPython's own WASI build (`Tools/wasm/wasi`, tier 2, and
the `python-3.x-wasi_sdk` builds published from it) is the alternative; it is a plain command module that starts the
interpreter on every call, where bashkit's snapshot starts already running.

<!-- site:skip -->
The guest contract: instantiate the module with only `wasi_snapshot_preview1` and `bashkit` imports, call
`_initialize` if exported, then `bashkit_run() -> i32` (the exit status, unless `proc_exit` ends it first). argv is
`python3` and the arguments. Exactly one preopen, `/`, at fd 3: the snapshot cached it. Files open as whole buffers
and are written back on close, `fd_sync` and exit; filesystem errors map to WASI errnos by their text.

The command's text (summary, help, messages) is in `spec/commands/python3.json` (`enabledBy: RegisterPython`), and the
licences of CPython and the libraries built into it are in [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md).

To update the interpreter: copy the four files from a newer bashkit commit into `assets/python-wasm`, change the
commit in `PROVENANCE`, the hashes in `MANIFEST`, `tools/python_wasm_gz.py` and `Wasi.cs`, run
`python3 tools/python_wasm_gz.py`, change the `spec/commands/python3.json` version, and run the tests.

<!-- /site:skip -->
