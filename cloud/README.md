# A Topwater machine over HTTP

A small Cloudflare Worker that gives anyone with `curl` a simulated Linux machine, at <https://tpwtr.com/help>.

```sh
M=$(curl -s https://tpwtr.com/new)                  # a machine of your own; commands need one
curl $M -d 'echo hi > a.txt'
curl $M -d 'cat a.txt'
curl $M --data-binary @script.sh                   # a longer one, up to 1 MB
curl -o a.txt $M/a.txt                             # copy a file out
curl -X DELETE $M
```

A tool that can only open URLs puts the command in the URL instead:

```
https://tpwtr.com/new
https://tpwtr.com/m/ADDRESS?run=cat a.txt
```

`/help` explains all of this as plain text.

A person who opens `/new` or a machine's address in a browser gets a terminal on that machine, the same one agents use. The page
is `typescript/browser/demo/remote.html`, part of the site; it talks to the machine as any program does, with JSON.

To run it on your own computer (Node 22.19 or later), use `npm install` and `npm run dev`, which serves
`http://localhost:8787/help`. For the terminal, build the site (`npm run build:browser` in `typescript/`), serve
`typescript/browser/dist` on port 8000 and add `-- --var SITE:http://127.0.0.1:8000` to `npm run dev`. `npm test` starts the simulator and checks all of this, with hostile input too.

`npx wrangler deploy` puts it online, on the route in `wrangler.jsonc`. Nothing deploys it by itself.

A program can ask for JSON:

```sh
curl https://tpwtr.com/m/ADDRESS -H 'Accept: application/json' -H 'Content-Type: application/json' -d '{"command":"ls"}'
{"output":"a.txt\n","exitCode":0,"cwd":"/home/agent","callsLeft":197}
```

## MCP

`https://tpwtr.com/mcp` is a remote MCP server (Streamable HTTP, no sign-in) with one tool, `bash`. The first command starts a
machine and the answer says what to send as `machine` with the next ones, since MCP has had no sessions since its 2026-07-28
version. Clients on earlier versions work the same way. The code is in `src/mcp.js`, on the official SDK.

## Word, Excel and PowerPoint files

`office create FILE SOURCE` makes them from Markdown (Word, PowerPoint), CSV (Excel) or JSON, and prints what the new file
reads like:

```sh
curl $M -d "printf 'Item,Cost\nNets,340\nTotal,=SUM(B2:B2)\n' | office create budget.xlsx -"
curl -o budget.xlsx $M/budget.xlsx
```

It is in `src/office.js`, on the MIT-licensed [office-open](https://github.com/DemoMacro/office-open) library, whose
version is pinned. It only writes documents; `to-markdown` reads them.

## An API from a folder

A machine can answer other programs. A folder holds a SQLite file and an `api.json` that gives each endpoint one SQL statement:

```json
{ "database": "data.db",
  "endpoints": {
    "GET /orders": { "sql": "select * from orders where sku = :sku" },
    "POST /orders": { "sql": "insert into orders(sku, qty) values (:sku, :qty)" } } }
```

```sh
curl $M -d 'api serve shop'
curl -d '{"sku":"net","qty":3}' $M/api/orders
curl "$M/api/orders?sku=net"
```

It is in `src/serve.js`, on the shell's own `sqlite3` engine. What keeps it safe:

- **What a caller sends is only ever a value.** It is bound to `:name` in SQL that the machine's author wrote, and never becomes part of the text.
- An endpoint is one statement: a `select` for GET, a `select`, `insert`, `update` or `delete` for POST. Nothing else is accepted, and a GET opens the file read-only.
- An error changes nothing. An answer is always JSON, at most 2 MB, with the headers that keep a browser from running it.
- **The address is still the whole machine's password.** Whoever can call the API can also run commands, so it is for programs you trust.

## Accounts: agents, saved machines and secrets

`/agents`, `/machines`, `/tools` and `/shared` (Secrets) are pages of the site (`typescript/browser/demo/account.*`) over the API in `src/api.js`.

- **Sign-in** (`src/auth.js`) is GitHub's, with no permissions asked for, `state` and PKCE. GitHub's token is revoked once it
  has said who it is. Only the hash of a session is stored.
- **One Durable Object per person** (`src/account.js`) holds their settings, and one per agent its conversation.
- **A saved machine** is the same machine as behind a link, but only its owner's requests and agents reach it. It can start with
  files and commands, reach the sites its owner lists (https, public names only), and is deleted after 60 days without a command.
- **Secrets** (`src/vault.js`) are encrypted with AES-256-GCM, each with its own key made from `VAULT_KEY`. A machine and a model
  see `{{tpwtr:NAME}}`. `wayOut` puts the value in, in headers only, for the sites the secret is for, and takes it (and its
  base64 and URL-encoded forms) out of the answer. Whoever runs the Worker could decrypt them: it is not end-to-end encryption.
  A record lists the machines and agents it is attached to, or is `everywhere`; `Account.#records` marks which are `usable` by a call, and only
  those are filled in. All of them are still taken out of answers.
- **An agent** (`src/agent.js`) is an [agent file](../docs/agents.md) run by the engine in `../agent/typescript`, one step per alarm, at most 25 a
  message. The form gives its name, model, machine and which of the account's tools it uses (commands
  and MCP servers, saved once for all agents); "Rules" is the rest of the file, in YAML. MCP servers are remote ones, with
  a bearer token from a secret or no sign-in.
- **The models** are Workers AI's. `Gate.useModel` sets aside the most a call could cost before it is made, and refuses at 9,000
  neurons a day for everyone (1,500 a person), under the 10,000 that are free.

It needs three secrets (`npx wrangler secret put NAME`): `GITHUB_ID` and `GITHUB_SECRET` from a GitHub OAuth app whose callback is
`https://tpwtr.com/auth/callback`, and `VAULT_KEY`, from `openssl rand -base64 32`. **Keep a copy of `VAULT_KEY` somewhere safe:
without it every saved machine, conversation and secret is unreadable.** `npm run dev` needs a Cloudflare sign-in for the models;
the tests use a stand-in (`local-config.mjs`).

| Per person | |
|---|---|
| Machines, agents, secrets and variables | 5, 5 and 30 |
| A day | 1,000 commands, 1,000 web requests, 1,500 neurons |
| New accounts | 200 a day for everyone |
| Commands on saved machines | 20,000 a day for everyone, so many accounts can't run up the bill |

## How it works

- `src/index.js` is the service. The commands are the TypeScript shell's (`../typescript/src`), so there is nothing here to
  write for each one.
- **One Durable Object per machine.** It runs a machine's calls one at a time and keeps one compressed, encrypted
  snapshot of it (files, variables, functions, current folder), the same format as a `.topwater` file.
- **The address is the password.** It is 128 random bits. The object's name and the encryption key are made from it by
  SHA-256, and the address itself is not stored. Request logs would hold it, so `wrangler.jsonc` keeps only what the code logs, which is never a message or an address.
  Usage events for the dashboard at `/api/admin` (`src/analytics.js`) hold routes without ids and refusals as fixed labels.
- **A machine is deleted 10 minutes after its last command.** Copying a file out doesn't extend that.
  One that serves an API is deleted 30 days after its last use, a call of the API included, and `api stop` ends that.

## Limits

| | |
|---|---|
| Files | 5 MB, about 1,700 files |
| One command | 3 s of computing, 10 s in all, 1 MB of text in (POST; a URL holds about 16 KB), 2 MB of output |
| One machine | 200 calls |
| Per IP address (IPv6: per /64) | 60 calls and 5 new machines a minute, 50 new machines a day |
| Per IP address, over MCP | 30 new machines a minute, 200 a day: assistants on the web share their maker's addresses |
| Everyone together | 2,000 new machines a day, of which at most 500 over MCP |
| An API | 1,000 calls a day, not counted as the machine's 200; 20,000 a day for all APIs |
| Machines that start an API | 200 a day, 10 per IP address (50 over MCP) |

Files can't be uploaded: there is only what commands write. Crawlers, link previews, prefetching browsers and other sites'
pages are turned away; fetch tools that act for a person (`ChatGPT-User`, `Claude-User`) are let in.

While a Worker computes, Cloudflare's clock stands still, so the shell's own time limit only notices waiting (`sleep`).
Deployed, `limits.cpu_ms` stops a runaway command; the Worker then answers 503 and the machine stays as it was. The local
simulator does not enforce `cpu_ms`, so `npm test` can't cover that path; it was tried on Cloudflare on 2026-12-13.

Cloudflare counts the per-minute limits loosely, so a burst can go over. The counts per machine and per day are exact.

A command that leaves more on the machine than the limits allow still prints its output, followed by `Not saved`.
