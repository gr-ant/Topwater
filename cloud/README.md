# A Topwater machine over HTTP

A small Cloudflare Worker that gives anyone with `curl` a simulated Linux machine. **Not deployed**: it runs on your own
computer only.

```sh
npm install
npm run dev          # needs Node 22.19 or later; serves http://localhost:8787/~
```

```sh
M=$(curl -s localhost:8787/~/new)                  # a machine of your own; commands need one
curl $M -d 'echo hi > a.txt'
curl $M -d 'cat a.txt'
curl $M --data-binary @script.sh                   # a longer one, up to 1 MB
curl -o a.txt $M/a.txt                             # copy a file out
curl -X DELETE $M
```

A tool that can only open URLs puts the command in the URL instead:

```
http://localhost:8787/~/new
http://localhost:8787/~/ADDRESS?run=cat a.txt
```

`/~/help` explains all of this as plain text. `npm test` starts the simulator and checks all of this, with hostile input too.

## Word, Excel and PowerPoint files

`office create FILE SOURCE` makes them from Markdown (Word, PowerPoint), CSV (Excel) or JSON, and prints what the new file
reads like:

```sh
curl $M -d "printf 'Item,Cost\nNets,340\nTotal,=SUM(B2:B2)\n' | office create budget.xlsx -"
curl -o budget.xlsx $M/budget.xlsx
```

It is in `src/office.js`, on the MIT-licensed [office-open](https://github.com/DemoMacro/office-open) library, whose
version is pinned. It only writes documents; `to-markdown` reads them.

## How it works

- `src/index.js` is the service. The commands are the TypeScript shell's (`../typescript/src`), so there is nothing here to
  write for each one.
- **One Durable Object per machine.** It runs a machine's calls one at a time and keeps one compressed, encrypted
  snapshot of it (files, variables, functions, current folder), the same format as a `.topwater` file.
- **The address is the password.** It is 128 random bits. The object's name and the encryption key are made from it by
  SHA-256, and the address itself is not stored. Request logs would hold it, so they are off in `wrangler.jsonc`.
- **A machine is deleted 10 minutes after its last command.** Copying a file out doesn't extend that.

## Limits

| | |
|---|---|
| Files | 5 MB, about 1,700 files |
| One command | 3 s of computing, 10 s in all, 1 MB of text in (POST; a URL holds about 16 KB), 2 MB of output |
| One machine | 200 calls |
| Per IP address (IPv6: per /64) | 60 calls and 5 new machines a minute, 50 new machines a day |
| Everyone together | 2,000 new machines a day |

Files can't be uploaded: there is only what commands write. Crawlers, link previews, prefetching browsers and other sites'
pages are turned away; fetch tools that act for a person (`ChatGPT-User`, `Claude-User`) are let in.

While a Worker computes, Cloudflare's clock stands still, so the shell's own time limit only notices waiting (`sleep`).
Deployed, `limits.cpu_ms` stops a runaway command; the Worker then answers 503 and the machine stays as it was. The local
simulator does not enforce `cpu_ms`, so that path has not been run.

A command that leaves more on the machine than the limits allow still prints its output, followed by `Not saved`.
