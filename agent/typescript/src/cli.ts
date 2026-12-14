#!/usr/bin/env node
// topwater-agent: checks and runs agent files. What a file may reach is said on the command line, never by the file alone.
import { readFile, realpath, writeFile } from 'node:fs/promises';
import { basename, dirname, resolve, sep } from 'node:path';
import { createInterface } from 'node:readline/promises';
import { parseArgs } from 'node:util';
import { Client, StreamableHTTPClientTransport } from '@modelcontextprotocol/client';
import type { Entry, McpClient } from './agent.js';
import { chatCompletions, readAgent, startAgent } from './index.js';

const HELP = `topwater-agent check FILE
topwater-agent run FILE "what to do" [options]

  --url URL              the model service, with the chat completions API (default https://api.openai.com/v1)
                         its key is read from $MODEL_KEY or $OPENAI_API_KEY
  --model NAME           use this model in place of the file's
  --allow SITE           let the agent reach a site it asks for: api.github.com, *.github.com or * (repeat for more)
  --secret NAME@SITE     let it use $NAME for a site it asks for (repeat for more)
  --get FILE             copy a file out of the machine into this folder when it is done (repeat for more)
  --save FILE            save the machine, as a .topwater file
`;

const { values, positionals: [action, path, text] } = parseArgs({
  allowPositionals: true,
  options: { url: { type: 'string', default: 'https://api.openai.com/v1' }, model: { type: 'string' }, allow: { type: 'string', multiple: true, default: [] }, secret: { type: 'string', multiple: true, default: [] }, get: { type: 'string', multiple: true, default: [] }, save: { type: 'string' }, help: { type: 'boolean', short: 'h' } },
});

async function connect(name: string, url: string, secret?: string): Promise<McpClient> {
  const client = new Client({ name: 'topwater-agent', version: '0.1.0' });
  await client.connect(new StreamableHTTPClientTransport(new URL(url), { requestInit: { redirect: 'error', ...secret && { headers: { authorization: `Bearer ${secret}` } } } }));
  return client as unknown as McpClient;
}

// what a model or a site wrote can't move the cursor or change the screen
const plain = (s: string) => s.replace(/[\x00-\x08\x0b-\x1f\x7f-\x9f]/g, '');
// nor can what a person is asked about look like something else
const visible = (s: string) => plain(s).replace(/[^\n\t\x20-\x7e\u00a1-\u00ac\u00ae-\u024f]/g, c => `\\u${c.charCodeAt(0).toString(16).padStart(4, '0')}`);
function show(entry: Entry) {
  if (entry.role === 'assistant') {
    if (entry.text.trim()) console.log(plain(entry.text.trim()));
    for (const call of entry.calls ?? []) console.error(`> ${plain(call.name)} ${plain(JSON.stringify(call.input)).slice(0, 500)}`);
  } else if (entry.role === 'tool') console.error(plain(entry.text).trimEnd().split('\n').slice(0, 8).map(l => `  ${l.slice(0, 200)}`).join('\n'));
  else if (entry.from) console.error(`! ${plain(entry.text)}`);
}

async function main(): Promise<number> {
  if (values.help || !action) { console.log(HELP); return values.help ? 0 : 2; }
  if (!['check', 'run'].includes(action) || !path || (action === 'run' && !text)) { console.error(HELP); return 2; }
  const file = readAgent(await readFile(path, 'utf8'));
  if (action === 'check') { console.log(`${path}: fine`); return 0; }
  if (values.model) file.model = typeof file.model === 'string' ? values.model : { ...file.model, use: values.model, fallback: undefined };
  if (typeof file.model === 'object' && file.model.fallback === undefined) delete file.model.fallback;

  const folder = await realpath(dirname(resolve(path)));
  const { agent, machine } = await startAgent(file, {
    model: chatCompletions({ url: values.url, key: process.env.MODEL_KEY ?? process.env.OPENAI_API_KEY }),
    allow: values.allow, connect,
    secret: (name, site) => values.secret.includes(`${name}@${site}`) ? process.env[name] : undefined,
    readFile: async from => {
      const real = await realpath(resolve(folder, from)); // a link out of the folder is a way out of it too
      if (!real.startsWith(folder.endsWith(sep) ? folder : folder + sep)) throw new Error(`${from} is outside the agent file's folder`);
      return readFile(real);
    },
  });
  process.once('SIGINT', () => agent.stop());

  let shown = 0;
  const { state } = agent;
  agent.send(text!);
  shown = state.log.length;
  while (['working', 'waiting'].includes(state.status)) {
    const call = agent.waitingFor;
    if (!call) await agent.step();
    else if (!process.stdin.isTTY) agent.decide(false, 'nobody is there to ask');
    else {
      const ask = createInterface({ input: process.stdin, output: process.stderr });
      const answer = await ask.question(`Run ${visible(call.name)} ${visible(JSON.stringify(call.input))}? [y/N] `);
      ask.close();
      agent.decide(/^y(es)?$/i.test(answer.trim()));
    }
    if (shown > state.log.length) shown = 0; // older messages were left out
    state.log.slice(shown).forEach(show);
    shown = state.log.length;
  }
  if (state.reason) console.error(state.reason);
  for (const name of values.get) {
    const fs = machine.shell.fs.as(machine.shell.options.user), to = basename(name);
    await writeFile(to, fs.readBytes(name.startsWith('/') ? name : `/home/${machine.shell.options.user}/${name}`), { flag: 'wx' });
    console.error(`saved ${to}`);
  }
  if (values.save) await writeFile(values.save, await machine.save(), { flag: 'wx' });
  return state.status === 'done' ? 0 : 1;
}

main().then(code => process.exit(code), e => { console.error(plain(String(e instanceof Error ? e.message : e))); process.exit(1); });
