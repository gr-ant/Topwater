# Agent files

One file describes an agent: its model, its machine, its tools and the rules it runs by. An engine in any language runs it.
How to write one is in [docs/agents.md](../../docs/agents.md); this page is for who writes an engine.

| File | What is in it |
|---|---|
| `agent.schema.json` | Every setting, as JSON Schema |
| `messages.json` | Every text an engine gives a model or a person. `{name}` is filled in once, from left to right |
| `cases/*.json` | What an engine has to do: an agent file, the model's scripted answers, and the conversation and files that must come out |

The first engine is [`agent/typescript`](../../agent/typescript). An engine is done when it passes every case.

## What the file can't decide

The program that runs an agent (the host) says which sites it may reach, which secrets it may use and where each may be
sent, which MCP servers it may connect to, and the most steps, time and tokens. A file that asks for a site or a secret it
isn't given is refused before anything runs. A file can be downloaded from a stranger, so nothing in it may widen what the host allows.

## Reading a file

1. YAML 1.2 (core schema) or JSON. Repeated keys, tags, anchors and aliases are errors.
2. Every setting is checked against the schema. An unknown setting is an error, never ignored.
3. Also errors: a rule that says neither `check` nor `ask`; a rule whose `match` fits no tool (for MCP tools, known once the server is connected); a tool
   called `bash`; a secret for a site that isn't itself listed under `sites` of the machine or a tool; an `enum` on an input that isn't text; an MCP
   address with a port, a user name or no public host name.

## The machine

- A Topwater shell. The model's `bash` commands share one session: folder, variables and functions stay between them.
- **Everything the file's author wrote runs in a new shell on the same files**: each tool's `run`, each `check`, each `after_tool`.
  It starts in the home folder with only `env` and the variables named below. The model can define a function called `curl` or
  `test` in its own session, and it must change nothing there.
- `setup` runs in the model's session, once, before the first message. If it fails, the agent doesn't start.
- A tool's inputs are variables and are never put into the text of the command.
- A tool reaches `web.sites` with `web.methods` when it has them, and the machine's otherwise. Rules and checks reach nothing.
- A site's secret is added to the request outside the machine and taken out of the answer ([web access](../../docs/web.md)).
- `on_fail: undo` puts the files back when `run` ends with another code than 0.

## A step

A message from a person sets `steps`, the time and the tokens to 0, and the status to `working`. While it is `working`, the engine does this:

1. If the last answer asked for tools that have no result yet, go to 6.
2. Stop when `steps`, `minutes` or `tokens` is used up, in that order.
3. Remember the machine and the conversation, so that this step can be undone.
4. If the conversation is longer than `when_full.after`, shorten it: the newest entries that fit in half of that stay, a result
   stays with its call, and one message takes the place of the rest.
5. Ask the model. If that fails, ask again `retry` times, waiting 1, 2, 4... seconds, and then `fallback` once. An error that asking again can't
   mend goes straight to `fallback`. If nothing answers, the status is `failed`. No tool calls: go to 7.
6. For each call, in order (the first 8; each gets an id from the engine, since a model may repeat its own):
   1. An unknown tool or a wrong input is an error the model gets as the result.
   2. Every `before_tool` rule that matches and has a `check` runs it, with `$TOOL`, `$INPUT` (JSON) and, for `bash`, `$COMMAND`. One that
      fails ends the call: the model gets what it printed.
   3. If a matching rule has `ask` and no person has answered for this call yet, the status is `waiting` and the engine returns. A yes goes on from here and counts for this call only.
   4. The tool runs.
   5. Every matching `after_tool` rule gets the result as `$RESULT`, and what it prints takes its place. If it fails, the model gets no result.
   6. A result longer than `long_output.keep` keeps its first 80% and its last 20%. With `save_to`, the whole of it goes to `save_to/N.txt` first.
7. Run each `before_finish` check with `$ANSWER`. At the first that fails, the model is told (`otherwise`, then what the check printed), and the next step begins.
   When all pass, the status is `done`. An agent that runs out of steps is `stopped`, never `done`.

Characters are counted in UTF-16 units. A conversation's length is that of its JSON, so it may differ a little between engines.

## A case

```json
{
  "name": "what it shows",
  "agent": { "topwater": 1, "name": "A", "model": "m" },
  "allow": ["api.good.com"], "secrets": { "TOKEN@api.good.com": "s3cr3t-value" },
  "web": { "GET https://api.good.com/x": "body" },
  "model": [{ "calls": [{ "name": "bash", "input": { "command": "ls" } }] }, { "text": "Done." }, { "error": "down" }],
  "send": "do it", "decide": [true, "why not"],
  "expect": { "status": "done", "log": [], "files": { "a.txt": "text" }, "requests": ["GET https://api.good.com/x Bearer s3cr3t-value"] }
}
```

`model` is used up from the front. `decide` answers each question: `true`, or the reason for a no. `log` is the conversation after `send` and the
model's own words: every tool result and every message from the engine, in order. `error` in place of `expect`: starting has to fail with this text in the message.
