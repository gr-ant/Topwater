# Working on Topwater

Rules for anyone changing this repository, human or AI agent. Topwater has three implementations, C# (`src/`),
Python (`python/`) and TypeScript (`typescript/`). C# leads: new features (connectors, integrations, limits) go into C#
only. Python and TypeScript are frozen: they keep passing their suites and get fixes, but no new features, and where
they already share a behaviour with C# they must keep matching it. `sqlite3` is an exception: TypeScript has it too, with
its own SQL engine (`typescript/src/sqlite/`), because tpwtr.com's machines run on it; its fixes go there. The agent file (`spec/agent/`) is another: its first
engine is TypeScript, in its own package (`agent/typescript/`), because tpwtr.com's agents run on it. A change starts in
`spec/agent/` (schema, wording, a case), then `npm run spec` there; security rules get a hostile case.

## Commands are specified in JSON first

Every built-in command, subcommand, option and message is described in [`spec/`](spec/README.md) before any port
implements it:

1. Write `spec/commands/<name>.json` (schema: `spec/command.schema.json`). If the schema can't express what the
   command needs, extend the schema and `tools/spec-gen/gen.py` first.
2. Run `python3 tools/spec-gen/gen.py` to regenerate the tables for all three ports.
3. Implement the command in each port against the generated table. No port hard-codes a summary, help text,
   option table or message.
4. Record its behaviour from real Ubuntu in `tests/corpus/` with `tests/corpus/record.py`, then run all three suites.

When ports disagree, real bash on ubuntu:24.04 decides. The full checklist is in
[spec/README.md](spec/README.md#adding-or-changing-a-command).

## Clean room

- Write every help text, summary, option description and doc in your own words. Never copy GNU, bash or other GPL
  code or prose, not even temporarily in a commit. Short error messages that real programs print (observable
  behaviour) may match.
- Third-party code or text under a permissive licence needs an entry in the root `THIRD-PARTY-NOTICES.md`. Edit only
  that file, then run `python3 tools/sync_notices.py` to regenerate the copies in `python/` and `typescript/` (CI runs
  it with `--check`; the packaging tests also compare them).

## Safety

- The agent's `bash` tool must never reach the host: no real files, processes, network or container export/import.
  Anything that touches the host is opt-in by the host application.
- Everything an agent or a loaded file controls is untrusted: bound its size, time and depth, and test hostile input.

## Checking against real bash

Run probes with a time limit and without container logs. A runaway probe once filled the disk:

```sh
timeout 60 docker run --rm --log-driver none ubuntu:24.04 bash -c 'timeout 5 ...'
```

## Source layout

Python and TypeScript are frozen mirrors of each other: the same files, sections and command order, mapped in
[docs/architecture.md](docs/architecture.md) and enforced by `tools/check_layout.py` against `tools/layout.json`. C# is
bound only where a row exists in all three ports (then its sections and registrations must match too); a C#-only row,
file or split (a package, a refactor of the `Shell` partials) needs no mirror and no `layout.json` change. What C# must
keep is a home for every shared command. Details in [architecture.md §1 and §8](docs/architecture.md).

## C# style

The C# code follows the conventions of Microsoft's .NET agent libraries (Semantic Kernel, Agent Framework). The rules
live in the root [`.editorconfig`](.editorconfig); `dotnet format` applies them, the src/ projects report them as
build warnings, and CI fails when `dotnet format --verify-no-changes` would change anything. Run `dotnet format
Topwater.sln` before every commit. New code must already match; don't add suppressions to get around a rule.

- Every `.cs` file starts with `// Copyright (c) Grant Miller. Licensed under the MIT License.` and a blank line.
  Topwater is not a Microsoft product: never put Microsoft's name in a header, package metadata or doc as the owner.
- One file-scoped `namespace` per file. Usings go above it, `System.*` first, and are written out: `ImplicitUsings`
  is off.
- Braces on their own lines (Allman), and a braced block for every `if`, `else`, `for`, `foreach`, `while` and
  `using` body, even a one-liner.
- Every member says its accessibility (`private`, `internal`, ...); interface members excepted.
- Instance members are reached through `this.` (`this._count`, `this.Run()`).
- Names: private fields `_camelCase`, private static fields `s_camelCase`, constants (fields and locals)
  `PascalCase`, methods marked `async` end in `Async`. A public name never changes just to satisfy a rule: package
  validation guards the public API.
- `int`, `string`, `object` rather than `Int32`, `String`, `Object`.
- Every public type and member has an XML doc comment.
- Library code (everything in src/ but the CLI) awaits with `.ConfigureAwait(false)`.
- Classes nobody derives from are `sealed`.

## Tests

| Port | Command |
|---|---|
| C# | `dotnet test -c Release` |
| Python | `cd python && python -m pytest -q` |
| TypeScript | `cd typescript && npm ci && npx vitest run && npm run typecheck` |
| Spec | `python3 tools/spec-gen/gen.py --check && python3 tools/spec-gen/test_gen.py` |
| Agent engine | `cd typescript && npm ci && npm run build && cd ../agent/typescript && npm ci && npm test` |
| tpwtr.com | `cd cloud && npm ci && npm test` |
| Layout | `python3 tools/check_layout.py` |
| C# style | `dotnet format Topwater.sln --verify-no-changes` |

How to run them in a minute, and the conventions the C# tests follow for time and memory, are in
[docs/testing.md](docs/testing.md).

## Commits

Plain messages in the style of `git log`. No AI attribution trailers (`Co-Authored-By`, session links).
