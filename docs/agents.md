# Agents in a file

An agent file says everything about an agent: its model, the machine it works on, its tools, and the rules it runs by. Most
frameworks put those in code. Here the tools and the rules are bash in a YAML file, and a small engine runs it.

It is new and may still change. The engine is written in TypeScript and is not on npm yet. The agents on
[tpwtr.com](https://tpwtr.com/agents/) run on it. An engine in another language has to pass
[the same cases](../spec/agent/README.md).

```yaml
topwater: 1
name: Catch reporter
model: gpt-5-mini
instructions: You write short reports about fishing trips.

machine:
  files:
    catch.csv: { from: catch.csv }      # a file beside this one

tools:
  total_for:
    description: The total catch of one lake, in kg.
    input: { lake: string }
    run: awk -F, -v lake="$lake" '$1 == lake { kg += $3 } END { print kg + 0 }' catch.csv

before_finish:
  - check: test -s report.md
    otherwise: report.md is missing. Write it.

limits: { steps: 15 }
```

`before_finish` is the part to start with. A model may say "I saved the report" when it didn't. With a check, it is told what is
missing and goes on, and if the check never passes, the agent ends as stopped and not as done.

There are three complete files in [agent/examples](../agent/examples): a report with checked totals, GitHub issues with comments a
person approves, and a log search that keeps card numbers from the model.

## Run one

From a copy of the repository, with Node 22.3 or newer:

```bash
(cd typescript && npm ci && npm run build)
cd agent/typescript && npm ci && npm run build
node dist/cli.js check ../examples/catch-report.yaml
OPENAI_API_KEY=... node dist/cli.js run ../examples/catch-report.yaml "Write report.md with each lake's total" --get report.md
```

`--url` takes any service with the chat completions API, such as OpenRouter or Ollama, and `--model` another model than the file's. Or in code:

```ts
import { chatCompletions, startAgent } from 'topwater-agent';

const { agent, machine } = await startAgent(yaml, {
  model: chatCompletions({ url: 'https://api.openai.com/v1', key }),
  allow: ['api.github.com'],
  secret: (name, site) => name === 'GITHUB_TOKEN' && site === 'api.github.com' ? token : undefined,
});
const { status, reason } = await agent.ask('Look at owner/repo');
if (status === 'waiting') { agent.decide(await askSomebody(agent.waitingFor)); await agent.work(); }
console.log(agent.answer);
agent.undo();   // the last step: its files and its part of the conversation
```

`agent.state` and `machine.save()` are all there is to keep, and `resume` goes on from them.

## The settings

| Setting | What it is |
|---|---|
| `topwater` | The format's version: `1` |
| `name`, `instructions` | Who the agent is and how it should work |
| `model` | A name, or `{ use, retry, fallback, max_tokens, temperature }` |
| `bash` | `false` leaves the model only the tools in the file |
| `machine.files` | Files to start with: text, or `{ from: path }` beside the agent file |
| `machine.setup` | Commands to run once, at the start |
| `machine.env` | Variables. The model can read them |
| `machine.sites`, `machine.methods` | The only sites `curl` and `wget` reach, and how. `GET` by default |
| `machine.secrets` | `site: NAME`. The site gets the secret as a bearer token; the machine and the model never see it |
| `tools.NAME` | `description`, `input`, `run`, and optionally `web: { sites, methods }` and `on_fail: undo` |
| `mcp.NAME` | `url`, and optionally `secret` and the `tools` to offer. They are called `NAME__tool` |
| `before_tool` | `match` a tool, then `check` (bash that has to succeed), `ask: true` (a person has to agree), or both |
| `after_tool` | `match` a tool, then `run`: what it prints takes the place of `$RESULT` |
| `before_finish` | `check`, and `otherwise`: what the model is told when it fails |
| `long_output` | `keep` this many characters of a result, and `save_to` a folder the whole of it |
| `when_full` | `after` this many characters of conversation, `do: drop` or `do: summarize` the older part |
| `limits` | `steps` (25), `minutes` (10), `tokens` and `command_seconds` (30), for each message |

An editor can complete and check these: put `# yaml-language-server: $schema=https://tpwtr.com/agent.schema.json` on the first line.

## Write safe tools

**Inputs are variables.** `input: { lake: string }` gives `run` a variable `$lake`. It is never put into the command's text, so quote it as in any
script: `"$lake"`. A value can still be a strange path or part of an address, so check its form when that matters:

```bash
[[ $repo =~ ^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$ ]] || { echo "repo is owner/name"; exit 1; }
```

**Give a permission to a tool, not to the model.** With `bash` on, the model can do whatever `machine.methods` allows, and a rule about one tool doesn't stop
it from doing the same with `curl`. Leave the machine at `GET` and give `web: { methods: [POST] }` to the one tool that sends.
A rule with `ask: true` on that tool then covers every way to send.

**What you wrote can't be changed by the model.** Tools, checks and rules run in a new shell on the same files. A function or alias the model
made in its own shell isn't there. Its files are, so don't `source` one or run a script it could have written.

**Don't read the model's command to judge it.** A `check` that looks for `rm` in `$COMMAND` catches accidents, not somebody who wants to get around it: bash has too many
ways to write the same thing. Use `bash: false` and tools when it has to hold.

## What the file can't do

The program that runs the file says which sites and secrets it may use, and the most steps, time and tokens. A file that asks
for more doesn't start. So a file from somebody else can't reach a site you didn't name, or send your token to another site than the one it is for.
Look at it all the same: on the sites you do allow, it acts with your token.

## Limits

- The machine is simulated. It runs the [programs Topwater has](machine.md), not `npm`, compilers or other software. A tool that needs
  those has to be an MCP server, or a program your application adds.
- Undo puts back files and the conversation. It can't take back what was sent to a site or an MCP server.
- MCP servers are remote ones (Streamable HTTP), without sign-in or with a bearer token.
- One agent, one machine. There are no teams of agents and no schedules.
