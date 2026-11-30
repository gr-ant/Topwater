# Roadmap

After `0.1.0-preview.5` Topwater leads with C#, aimed at the Microsoft stack; Python and TypeScript are frozen at their
current features. The Microsoft Graph connector is now on `main` in C# ([docs/connectors/graph.md](docs/connectors/graph.md)).
The work below is either on a branch or only an idea. Nothing on this page is in a release.

## Parked on branches

### `parked/connectors`: Notion and Microsoft Graph mount sources

[Mounted sources](docs/mounts.md) for two hosted stores, written as Python reference implementations:

- **Notion:** a page tree as Markdown files and folders, databases as directories of row files.
- **Microsoft Graph:** OneDrive and SharePoint document libraries, SharePoint lists and subsites.
- A shared client (paging, rate limits, retries), front matter and naming rules both use; fakes of both APIs and
  shared cases in `tests/connectors/`; examples that restructure a Notion page tree and a SharePoint site.
- Design notes for the C# and TypeScript ports in `docs/connectors/`.
- It forks from `main` before `0.1.0-preview.5`: rebase it first (`README.md` and `CHANGELOG.md` will conflict) and run
  all three suites again.

The Graph source is ported to C# on `main`, where the Python one is no longer needed. What is left on the branch is
the Notion source, in Python only; a C# port would run against `tests/connectors/notion/cases.json` there.

Next steps for Graph in C#: the live write tests (scratch folders and list items) and the source's `Note()` shown to the
host before a change set applies.

### `parked/python3`: the Python and TypeScript ports of `python3`

`python3` is on `main` for .NET (`Topwater.Python`, [docs/python.md](docs/python.md)), without network access. The
branch also holds the frozen ports' versions (`topwater[python]`, `topwater-python`) and an HTTP bridge through the
shell's web policy; neither is planned while those ports are frozen. The branch's ports still give two hard-link
names of one file opened at once separate buffers; `main` fixed that in C#.

## Ideas not started

| Idea | What it would be |
|---|---|
| Approval steps for mounts | Rules that decide which staged or live changes apply on their own and which wait for a person |
| Rollback journal for mounts | Undo of applied changes through the store's own version history or trash |
| `SKILL.md` generation | A skill file describing the registered commands, MCP tools and mounts, for agents that read skills |
| AgentVFS compatibility | Mount sources that follow the [AgentVFS](https://agentvfs.org) interface, and the other way round |
| Corpus for other shells | Run Topwater's [corpus](tests/corpus/README.md) of real-bash cases against other virtual shells |
| Document search | Embedding search over the machine's documents, as a command |
| Agent runner | A small loop that runs a model against a shell, records it and reports, beyond the examples |
| Simulated network | Hosts and services inside the machine, so `curl` can reach something without real web access |

Smaller gaps between the ports are listed where they apply: the tables in [README.md](README.md) and
[docs/](docs/README.md) mark what Python or TypeScript does not have yet.
