# Accounts on tpwtr.com

[Machines](https://tpwtr.com/machines/), [agents](https://tpwtr.com/agents/), [tools](https://tpwtr.com/tools/) and [secrets](https://tpwtr.com/shared/) on tpwtr.com need a GitHub sign-in. This page says what they can
do, what is stored about you, and how safe that is. It is a free preview, without any promise that it stays up. Don't keep your only copy of something there.

## What is stored

| What | How it is kept |
|---|---|
| Your GitHub user name and number | As they are. GitHub gives us nothing else: we ask for no permissions, and cancel the token from the sign-in at once |
| Your sign-ins | Only a fingerprint (hash) of each, for 30 days |
| Secrets and variables | Encrypted, each with its own key |
| The files and session of a machine | Encrypted |
| An agent's conversation | Encrypted |
| Names, sites, instructions, rules, and your tools with their commands and MCP addresses | Not encrypted by us, so put no secrets in them |
| How much you used today | As counts |
| Usage events, kept 90 days | See below |

There are two cookies, one while you sign in and one that keeps you signed in. There are no ads, no tracking scripts and no
third-party trackers.

To see how the site is used and find problems, the server writes a usage event for each page view and request, sign-in,
agent run and model call. An event holds what kind of thing happened (such as "page /docs/agents/" or "machine run"),
whether it worked or which limit stopped it, how long it took, your country, the kind of program that asked (browser,
curl, ...) and the site that linked to the page. When you are signed in it also holds a stand-in for your account, a
code made from your GitHub number with a key only the server has, so people can be counted without their names. An event
never holds a machine's address, a command, a file or its name, a secret, a message or an IP address. Events are kept in
Cloudflare's Analytics Engine for 90 days. The server's error log records where in the code an error happened, never
what was sent.

Everything is at Cloudflare, which runs the service. What you tell an agent, and what its tools answer, goes to a model at
Cloudflare Workers AI. Requests your machines and agents make go to the sites you chose, from Cloudflare's network.

## How secrets are protected

- The encryption is AES-256-GCM. The main key is kept apart from the stored data.
- Machines and models get a stand-in, not the value. The value goes into a request's headers as it leaves our server, over https, and only to
  the sites you chose for that secret. If a site repeats it in its answer, it is taken out.
- A secret works only where you attach it: on a machine, for every call made from it, or for an agent, for its own calls only. You can also choose
  everything. An MCP server gets the one secret chosen for it.
- A secret is never shown again, not even to you.

What this doesn't protect against:

- **It is not end-to-end encryption.** The server has to open a secret to use it. Whoever controls the server could read it.
- A site you chose receives the real value, and could send it back in a form we don't recognize. Choose only sites you trust with it.
- Agents that share a machine can change what runs there, so one could get another's command to use the other's secret at its sites. Give an agent with an
  important secret a machine of its own.
- An agent can use a secret at its sites for anything the secret allows. Text it reads, such as a web page, may try to talk it into that.

So use a token made for this, with the fewest permissions that do the job, and one you can cancel. Let a person approve what matters, with
[`ask: true`](agents.md#write-safe-tools).

## Deleting

You can delete each machine, agent, tool and secret in its settings, and the whole account under your name in the sidebar. A machine is also deleted after
60 days without a command. Cloudflare keeps a recovery copy of stored data for up to 30 days after that.

## Limits

| For each person | |
|---|---|
| Machines, agents, tools, secrets and variables | 5, 5, 20 and 30 |
| A machine's files | 5 MB |
| A day (UTC) | 1,000 commands, 1,000 web requests, and a share of the free models |
| One message to an agent | 25 steps |

The free models have a daily amount for everybody together, so an agent may have to wait until tomorrow. Sites and MCP servers have to be public, over https.

## Questions and problems

[Open an issue](https://github.com/gr-ant/Topwater/issues). For a security problem, see [SECURITY.md](../SECURITY.md) first.
