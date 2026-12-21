# SQLite in the machine

This page is about C#, where it is experimental (`TW017`) and in its own package, `Topwater.Sqlite`; the npm package has
the same command on another engine, described [at the end](#typescript). It adds one command, `sqlite3`: real SQLite
(the library, not a reimplementation), run in your process, on database files that live in the machine's in-memory
filesystem.

```csharp
using Topwater;

var shell = new Shell().AddSqlite();
```

```console
$ sqlite3 shop.db "create table orders(id integer primary key, sku text, qty int)"
$ sqlite3 shop.db ".import --csv orders.csv orders"
$ sqlite3 -header -column shop.db "select sku, sum(qty) as qty from orders group by sku"
sku   qty
----  ---
A-1   12
B-7   3
$ echo "select count(*) from orders;" | sqlite3 shop.db
15
```

A database the agent writes is a real SQLite file: `shell.Fs.ReadAllBytes("/tmp/shop.db")` (or a snapshot, or a
container export) gives a file the real `sqlite3` opens. A real SQLite file you put into the machine
(`shell.Fs.WriteAllBytes`, a mount, an archive) opens too. The tool description lists `sqlite3` among the
application's programs, so the model learns it is there.

## What works

The command line of the sqlite3 shell on Ubuntu 24.04: `sqlite3 [OPTIONS] [DATABASE [SQL]...]`. Each SQL argument
runs in turn and the first error stops the command; with none, SQL and dot-commands come from standard input, which
goes on after an error (unless `-bail`). `:memory:` or no database name gives a database that lives until the command
ends. Results print as `list` (the default), `csv`, `tabs`, `json`, `line`, `column`, `table`, `box`, `markdown` or
`quote`; the options are `-bail -batch -cmd -echo -header -noheader -newline -nullvalue -readonly -separator -version
-help` and one per mode (`-csv`, `-json`, ...). Error messages and exit codes are the real shell's
(`Error: in prepare, no such table: x`, `Parse error near line 2: ...`, exit 19 for a constraint failure in a SQL
argument). `tests/corpus/sqlite3.jsonl` holds 63 cases recorded from sqlite3 3.45.1 on Ubuntu 24.04.

The dot-commands are the ones agents use to look around, load data and export it:

| Dot-command | |
|---|---|
| `.tables`, `.schema`, `.indexes`, `.databases` | look around |
| `.headers`, `.mode`, `.separator`, `.nullvalue`, `.print` | output |
| `.import FILE TABLE` (`--csv`, `--skip N`, `--schema S`), `.read FILE` | load (a missing table is created from the first row) |
| `.dump`, `.output FILE`, `.once FILE`, `.save FILE`, `.backup FILE` | export |
| `.open FILE`, `.bail`, `.echo`, `.quit`, `.exit`, `.help` | control |
| `.shell CMD`, `.system CMD` | run a command line in this machine's bash |

`.load` is refused. The rest of the real shell's dot-commands (`.archive`, `.clone`, `.excel`, `.width`, `.timer`, ...)
are reported as unknown: they are for interactive use, or reach the host.

The SQL is the whole of SQLite, with FTS5, JSON, R*Tree and the math functions. As in the sqlite3 shell (and unlike
this SQLite build's defaults), foreign keys and recursive triggers are off until a `PRAGMA` turns them on, and
`"text"` in double quotes is a string when no column has that name.

## How it works, and why

When `sqlite3` starts, it reads the database file from the machine and loads the bytes into an in-memory database
with `sqlite3_deserialize`, on SQLite's `memdb` VFS. When it ends, it serializes the database and writes the bytes back
to the file, only if they changed. `ATTACH 'file' AS name` loads another machine file the same way, and saves it at
`DETACH` or at the end.

The alternative was a SQLite VFS over the machine's filesystem, so SQLite would read and write pages of the machine
file directly. It was not chosen:

- **Nothing to get wrong on the host side.** With `memdb`, SQLite's own I/O never reaches a file at all, and the
  temporary data (sorts, temporary tables, statement journals, `VACUUM`) stays in memory too. A VFS would need native
  callbacks for every file kind SQLite opens, journals and temporary files included, and a bug there would be a way
  out.
- **One write, after the statements.** The machine file is replaced whole, after SQLite has finished, through the same
  `WriteAllBytes` any command uses. A call that times out, is cancelled or throws never leaves a half-written file:
  what was committed before that point is kept, what was not is rolled back, exactly as when the real shell is killed.
- **Labels, approvals, mounts, permissions and the disk cap need nothing new.** The read is a read of the file (its
  label joins the command's), the write is a write (the file gets the command's label; a mount sees one change). A
  VFS would read and write pieces of a file, which the label and mount layers don't track.
- **The cost** is that the whole database is in memory while the command runs, and is copied twice. A database fits
  on the machine's disk (128 MB by default), so that is bounded; for a database much bigger than that, a VFS would be
  the better design.

**Two commands on one database.** Commands in one shell run one at a time (pipelines and `&` jobs included), so they
never overlap. When they could (two shells sharing one `ShellOptions.FileSystem`), `sqlite3` checks before it writes
that the file still holds what it loaded; if another writer got there first, it keeps that writer's version and says
`database is locked`. `.shell` saves the databases before it runs the command line and loads any that changed
afterwards, so `sqlite3` inside it sees the same file; inside an open transaction that can't happen, and the
`.shell` command's write wins.

## What is refused

Everything that could reach the host is either routed through the machine or refused:

| Way out | What happens |
|---|---|
| `ATTACH '/any/path' AS x` | loads the machine file `/any/path` (relative to the current directory), never the host's |
| `ATTACH` with a file name built by an expression, a bare word, or a `file:` URI with `vfs=` | refused (the authorizer allows only `:memory:` and the empty name SQLite uses for `VACUUM`) |
| `VACUUM INTO 'file'` | refused; use `.save FILE` |
| `load_extension()`, `.load`, `fts3_tokenizer()` | refused; extension loading is also off in the connection |
| any `PRAGMA` not on the list below | refused, whether it reads or sets |
| `.output`, `.once`, `.save`, `.backup`, `.open`, `.read`, `.import` | machine files |
| `.shell`, `.system` | the machine's own bash, with its limits, labels and audit |
| temporary files | none: the connection's VFS is `memdb` and `temp_store` is memory; a test watches the host's temp directories with an ordinary connection as the control |

**Pragmas are an allowlist.** Accepted in any form: the reporting ones and those that take a table or index name
(`table_info`, `table_xinfo`, `table_list`, `index_list`, `index_info`, `index_xinfo`, `foreign_key_list`,
`foreign_key_check`, `integrity_check`, `quick_check`, `optimize`, `incremental_vacuum`, `wal_checkpoint`,
`shrink_memory`, `database_list`, `collation_list`, `function_list`, `module_list`, `pragma_list`, `compile_options`,
`page_count`, `freelist_count`, `data_version`, `schema_version`, `stats`). Read-only: `temp_store`, `trusted_schema`,
`cell_size_check`, `writable_schema`, `mmap_size`, `soft_heap_limit`, `hard_heap_limit`, `threads`,
`journal_size_limit`. Read and set, since they change only this connection: `foreign_keys`, `recursive_triggers`,
`case_sensitive_like`, `defer_foreign_keys`, `ignore_check_constraints`, `legacy_alter_table`,
`reverse_unordered_selects`, `automatic_index`, `query_only`, `synchronous`, `auto_vacuum`, `busy_timeout`,
`analysis_limit`, `user_version`, `application_id`, `page_size`, `secure_delete`, `max_page_count`, `encoding`,
`count_changes`, `full_column_names`, `short_column_names`, `locking_mode`, `cache_spill`, `cache_size` (at most 4096 pages, or
-262144 KB: 256 MB whatever the page size) and `journal_mode` (`delete`, `truncate`, `persist`, `memory` or `off`; the database
stays in memory either way). Every other pragma, including a provider's own (SQLCipher's `cipher_*`) and those that
change process-wide state, is refused; SQLite ignores an unknown pragma, `sqlite3` here refuses it.

**Only the bundled SQLite.** `sqlite3` runs on the `e_sqlite3` library that comes with SQLitePCLRaw's bundle, the one
its lockdown was checked on. If your process set another SQLitePCLRaw provider (SQLCipher, a system SQLite), `sqlite3`
refuses to run and names it: another library can add pragmas and functions that reach the host (SQLCipher's
`cipher_profile` writes a host file) or change your own connections' defaults. Each connection's lockdown is read
back after it is set (every `db_config` setting, the limits, `temp_store`, `trusted_schema`, `cell_size_check`, the
memory counters) and the library's compile options are checked (no `SQLITE_TEMP_STORE=0`, which puts temporary
data in files whatever the pragma says, and none of `SQLITE_OMIT_AUTHORIZATION`, `OMIT_PROGRESS_CALLBACK`,
`OMIT_DESERIALIZE`); if any of it doesn't hold, `sqlite3` refuses to run. SQLitePCLRaw has one provider per process:
set yours before shells start and don't change it while a `sqlite3` command runs (a provider swapped under a running
command would be called with the other library's connection).

The connection also runs in SQLite's defensive mode, with schemas untrusted (`trusted_schema` off), cell size checks on,
and the limits below.

## Limits

| Limit | Value | What the agent sees |
|---|---|---|
| Time | the call's (`MaxCallDuration`, 120 s), and the caller's cancellation, checked every 100 SQLite instructions | the call's `[stopped: ...]` trailer; with a cancelled call, `query stopped: the call's time limit passed` |
| Memory | 256 MB of SQLite memory for one tool call's `sqlite3` runs together, beyond the database files they loaded | `query stopped: it used more than 256 MB of memory; work on less data at a time`, exit 1 |
| Memory, backstop | SQLite in the whole process may grow by 1 GB during the call | `query stopped: SQLite in this whole process grew by more than 1024 MB during this call (the limit for all SQLite in the process); ...`, exit 1 |
| One string or blob, one statement | `MaxStringBytes` (32 MB) | `string or blob too big`, `statement too long` |
| Expression depth, trigger depth, attached databases, worker threads | 200, 100, 10, 0 | SQLite's own errors |
| A database file | the machine's disk (`MaxFileSystemBytes`) | `Error: could not save /path: ... No space left on device`; the old file stays |
| Output | the shell's output limit; `column`, `table`, `box` and `markdown` hold the whole result until the end, so they stop at `MaxStringBytes` | `output too large` |
| `.read` nesting | 20 | `Error: .read is nested more than 20 deep` |

**How memory is counted.** Each connection counts what it holds itself: its page cache (temporary tables live
there), schemas and prepared statements (`sqlite3_db_status`), plus the size of every database file image loaded into
it. The budget is that count, over the `sqlite3` commands of one tool call together (a `sqlite3` that `.shell` runs
inside another counts with it), minus the bytes of the files they loaded: loading a big file doesn't use the budget,
growing it does, and shrinking it (DELETE, VACUUM) frees nothing to spend elsewhere, since SQLite keeps an image's
largest allocation: each database image counts at the largest size it has reached, minus its loaded size, until it is
detached. The ceiling is never moved to "now plus 256 MB", so attaching, detaching or reloading doesn't reset
it. It is checked every 1,000 SQLite instructions, before each statement and every 1,000 rows of `.import` (which keeps
at most one field more than the table has of any record, and only counts the rest). `.import` refuses a header row
with a column name over 4,096 characters, and reports a row whose field is over `MaxStringBytes` and leaves it out, so one
statement can overshoot by a few values of at most `MaxStringBytes`. Another shell's use, and your app's own SQLite,
don't count against it.

What a connection can't see is memory SQLite takes while it works: a sort's buffers, a value being built. For that
there is a backstop on SQLite's process-wide counter (`sqlite3_memory_used()`), taken when the call's first `sqlite3`
starts: if SQLite in the whole process grows by more than 1 GB after that, every query of this call stops, with a
message that names this limit. Exactly because the counter is process-wide:

- any SQLite memory in the process counts: other shells' `sqlite3` runs and your app's own SQLite use. While another
  call holds close to a gigabyte, this call's queries stop even if they are small;
- each call measures from its own start, so several calls running at once can together take more than 1 GB;
- memory this call frees (another call finishing) gives room back.

A process-wide `sqlite3_hard_heap_limit64` would be firmer, but it would also apply to your app's own SQLite use, so
Topwater doesn't set it. Set it yourself if `sqlite3` is the only SQLite user in the process.

## Hostile database files

A database file in the machine may come from the agent or from outside, so it is untrusted. SQLite is built to read
corrupt files safely; on top of that, defensive mode and `cell_size_check` are on, the time and memory limits apply to
every statement (`PRAGMA integrity_check` included), and a header that claims more pages than the file holds is
bounded by the file's real size. The tests run truncated, garbage and deliberately corrupted files and 150 randomly
mutated databases through queries, updates, `VACUUM` and `.dump`: each ends with an error or a result, never a hang or
a crash.

## Differences from the real shell

- A file that is not a database fails at its first statement, even `select 1` (the real shell opens lazily and only
  fails once a table is read).
- `Parse error` messages don't show the statement with a caret under the error.
- `.dump` writes a virtual table (FTS5, R*Tree) as its `CREATE VIRTUAL TABLE` and its rows, so the dump loads back
  here; the real shell writes the shadow tables through `PRAGMA writable_schema`, which is refused here. A contentless
  FTS5 table (`content=''`) has no rows to write.
- `.dump` leaves out `sqlite_stat*` tables, and text that already holds `\n` is written back with a newline there.
- `-help` prints this command's own help (to stderr, exit 1, as the real shell does).
- The library is the one the package ships (3.53.4 at the time of writing; `sqlite3 -version` says which). Numbers with
  many digits in `quote`, `json` and `.dump` output follow that library's `printf`, which may differ in the last
  digits from 3.45.1's.

## Package and size

`Topwater.Sqlite` depends on `Topwater` and `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5, which brings the native library
for about 30 platforms. The managed part adds about 160 KB (Topwater.Sqlite 70 KB, SQLitePCLRaw 95 KB); the `Topwater.Sqlite` package itself is 86 KB, and the native `SQLite` package it pulls in is a 27.5 MB download. The native library is 1.5 to 2 MB for one platform
(1.4 MB `linux-x64`, 1.7 MB `osx-arm64`, 1.9 MB `win-x64`); a framework-dependent app published without a runtime
identifier carries all of them, about 52 MB. It is a separate package so that the core `Topwater` package stays free
of native code, and so that an app that already uses SQLite chooses whether to add it. An app that uses
Microsoft.Data.Sqlite with the same bundle shares the provider, which is fine; one that uses another provider (such as
SQLCipher) can't run `sqlite3` (see above).

## TypeScript

```ts
import { Shell } from 'topwater';
import { addSqlite } from 'topwater/sqlite';

const shell = addSqlite(new Shell(), { maxMemoryMb: 64 }); // default 256
```

The command, its options, dot-commands, output modes and messages are the ones above. The engine is not SQLite: it is
written in TypeScript, without native code, WebAssembly or a dependency, so it runs in Node, a browser and a Cloudflare
Worker. It reads and writes SQLite's file format, so files go both ways between it and any other SQLite. Its answers are
compared with those of SQLite 3.45.1 (`typescript/test/sqlite-cases.json`) and its files are checked by real SQLite.

It has the SQL agents use: every kind of join, subqueries, `WITH` (recursive too), `UNION` and the others, grouping, window
functions, `INSERT ... ON CONFLICT`, `RETURNING`, triggers, views, foreign keys, partial and expression indexes, `STRICT` and
`WITHOUT ROWID` tables, `ALTER TABLE`, savepoints, and the text, number, date and JSON functions.

It doesn't have the following, and says so when asked:

- full-text search and other virtual tables, generated columns, `EXPLAIN`, `EXCLUDE` in window frames, JSONB, `timediff()`,
  and `ORDER BY` with `LIMIT` on `UPDATE` and `DELETE`. A file that holds a virtual table or a generated column can be read,
  except for those tables, but not changed;
- pragmas about SQLite's insides. What matters to a result or to finding one's way in a schema is there; the rest is refused;
- a deferred foreign key is checked when the statement ends, not the transaction;
- `ALTER TABLE` refuses a rename or a drop while a view or trigger uses the name.

A query plan doesn't exist: joins on equality use an index made on the spot, everything else reads whole tables. It is
made for databases of some megabytes; it reads and writes about 100,000 rows a second. Everything is counted against
`maxMemoryMb`, the database included, for all the `sqlite3` runs of one tool call together, and the call's time limit is
checked every 2,000 steps.
