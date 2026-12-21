# Topwater

A simulated Linux shell for LLM agents: a bash prompt with no computer behind it. Files are in memory, the programs are
interpreted, and there are no real processes. Use a machine on tpwtr.com now, or put the shell inside a .NET, Python or
TypeScript app. Open source, MIT license, in preview.

This is https://tpwtr.com/ for agents: what the page says, without its demos.

## Use a machine on tpwtr.com, without signing in

1. Open https://tpwtr.com/new. The answer is your machine's address, ADDRESS below.
2. Run a command: `curl ADDRESS -d 'echo hi > a.txt; cat a.txt'`, or open `ADDRESS?run=ls -la` if you can only open URLs.
3. Copy a file out: ADDRESS/a.txt, a link that a person can open too.

Full instructions: https://tpwtr.com/help. List the commands with `ADDRESS?run=help`.

- **What it has:** the usual command-line tools, git on local repositories, jq and sqlite3. No Python, package installation or
  internet access.
- **Serve an API:** put a SQLite file and an `api.json` in a folder and run `api serve FOLDER`. Programs then call
  ADDRESS/api/... to read and add data, up to 1,000 calls a day, and ADDRESS/api/ lists the endpoints. `api --help` has a
  complete example.
- **Make Word, Excel and PowerPoint files:** `office create report.docx notes.md`, then give out ADDRESS/report.docx.
- **MCP:** https://tpwtr.com/mcp is a remote MCP server with the same machines and one tool, `bash`.
- **For a person:** a machine's address opened in a browser is a terminal on that machine.
- **Limits:** 5 MB and 200 calls for each machine. It is deleted 10 minutes after its last command, or 30 days after its last
  use while it serves an API.
- **Safety:** anyone who has the address can use the machine. Share it only with people and programs you trust, and keep
  secrets out of it.

## With a GitHub sign-in, by a person in a browser

- [Agents](https://tpwtr.com/agents/): an agent with a free model, a machine, tools and rules about what needs approval
- [Machines](https://tpwtr.com/machines/): machines that keep their files and reach only the sites on their list, deleted after 60
  days without a command
- [Tools](https://tpwtr.com/tools/): commands in bash and MCP servers for those agents
- [Secrets](https://tpwtr.com/shared/): saved encrypted, sent only to the chosen sites, never shown to the model

[What is stored, and the limits](https://tpwtr.com/docs/accounts/)

## Put the shell in an app

| For | Install |
|---|---|
| .NET 8 or later | `dotnet add package Topwater --prerelease` |
| Python 3.10 or later | `pip install --pre topwater` |
| Node 22.3 or later | `npm install topwater@next` |
| Command line, macOS and Linux | `curl -fsSL https://tpwtr.com/install.sh \| sh` |
| Command line, Windows PowerShell | `irm https://tpwtr.com/install.ps1 \| iex` |
| MCP server over stdio, after the command line | `claude mcp add topwater -- topwater mcp` |
| Docker | `docker run -i --rm ghcr.io/gr-ant/topwater:preview mcp` |

- [Your functions as commands](https://tpwtr.com/docs/programs/): the model finds them with `help`; HTTP APIs and MCP servers work
  the same way, and it never sees their credentials
- [Web access](https://tpwtr.com/docs/web/): none until you list the sites and methods
- [Folders](https://tpwtr.com/docs/mounts/): a real folder, read-only, or with changes held until you approve them
- [SharePoint and OneDrive](https://tpwtr.com/docs/sharepoint-onedrive/): a library as a folder, in .NET
- [Snapshots and recordings](https://tpwtr.com/docs/snapshots-and-recordings/): go back to any turn, and replay a run as a test
- [Limits](https://tpwtr.com/docs/limits/): time, loops, memory, disk and output are capped from the start

## More

- [Everything on this site, as a list](https://tpwtr.com/llms.txt)
- [Documentation](https://tpwtr.com/docs/)
- [Source code](https://github.com/gr-ant/Topwater)
- [Compared with just-bash, Mirage and containers](https://tpwtr.com/docs/compare/)
