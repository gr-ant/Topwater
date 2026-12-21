// A Topwater machine behind a URL, for anything that can make an HTTP request. The Worker reads the request; each machine
// is one Durable Object, which runs the command in the TypeScript shell and keeps an encrypted snapshot.
import { DurableObject } from 'cloudflare:workers';
import { Shell, ShellSnapshot } from '../../typescript/src/index.js';
import { addSqlite } from '../../typescript/src/sqlite/index.js';
import { serveApi } from './api.js';
import { trackRequest } from './analytics.js';
import { pseudonym, serveAuth, signedUid } from './auth.js';
import { mcpGuide, serveMcp } from './mcp.js';
import { registerOffice } from './office.js';
import { API_CALLS, SQL_MEMORY_MB, callApi, registerApi, servedFolder } from './serve.js';
import { secretPurpose, standIn, unseal, wayOut } from './vault.js';

export { Account } from './account.js';
export { Agent } from './agent.js';

const MB = 1 << 20;
const DISK = 5 * MB; // more, full of binary files, gets near the 128 MB of memory a Worker has
const MAX_SAVED = 7.5 * MB; // a stored value is at most 8 MB, and one value is one billed write
const MAX_FILES = 2000; // files and folders with the system's own 300: saving costs about half a millisecond each
const MAX_COMMAND = 1 * MB, MAX_TOOL_OUTPUT = 500_000, MAX_HISTORY = 100_000; // characters
const KEEP_MS = 10 * 60_000; // after the last command
const KEEP_SERVING_MS = 30 * 86_400_000; // after the last use of a machine that serves an API (serve.js)
const KEEP_SAVED_MS = 60 * 86_400_000; // the same for a machine somebody saved in their account
// What one machine, one network and everyone together can use: with these the bill has a ceiling, whoever calls.
const MAX_CALLS = 200, NEW_PER_NETWORK = 50, NEW_PER_DAY = 2000;
// Assistants on the web call from their maker's servers, so many people share a network there: a wider limit, and a share of the day's machines.
const MCP_PER_NETWORK = 200, MCP_PER_DAY = 500;
// Cloudflare gives 10,000 neurons of model use a day for free and bills what is over: stop well before
const MODEL_PER_DAY = 9000, NEW_ACCOUNTS_PER_DAY = 200;
// on all saved machines: at 3 seconds of computing each, the most there can be, a day costs little more than a dollar
const COMMANDS_PER_DAY = 20_000;
// everyone's API calls together cost about a dollar a day at 3 seconds of computing each
const API_CALLS_PER_DAY = 20_000, SERVED_PER_DAY = 200, SERVED_PER_NETWORK = 10, SERVED_PER_NETWORK_MCP = 50;
const LIMITS = { maxFileSystemBytes: DISK, maxStringBytes: 2 * MB, maxExtractBytes: DISK, maxExtractEntries: MAX_FILES, maxCallDurationMs: 10_000 };
const ADDRESS = /^[0-9a-f]{32}$/;
const GONE = 'There is no machine at this address. Machines are deleted 10 minutes after their last command, or 30 days after the last use of one that serves an API. Open /new for a new one.';

/** How to use a machine, for the simplest reader there is: with its own address in every example once it has one. */
function guide(origin, address, callsLeft) {
  const at = address ? `${origin}/m/${address}` : 'ADDRESS';
  return `${address ? `This is a Topwater machine, a Linux-style shell you can use from here. It is simulated: no real programs, no internet
access.` : `A Linux-style machine for anything that can open a URL or run curl. It is simulated: no real programs, no internet
access.

FIRST, GET A MACHINE
Open ${origin}/new and it answers with your machine's address. Use that wherever it says ADDRESS.`}

RUN A COMMAND
Open its address with ?run= and the command:
  ${at}?run=ls -la
  ${at}?run=echo hi > a.txt; cat a.txt
Or send it with POST, up to 1 MB, such as a whole script or a long document:
  curl ${at} -d 'echo hi > a.txt; cat a.txt'
  curl ${at} --data-binary @script.sh

GET A FILE OUT
A link that a person can open too:
  ${at}/a.txt

MAKE A WORD, EXCEL OR POWERPOINT FILE
  curl ${at} -d "printf '# Q3 review\\n\\n- Nets\\n- Fuel\\n' | office create report.docx -"
  ${at}?run=printf '%23 Q3 review\\n\\n- Nets\\n- Fuel\\n' | office create report.docx -
Then give out the link ${at}/report.docx

SERVE AN API
Put a SQLite file and an api.json in a folder and run \`api serve FOLDER\`. Programs then call ${at}/api/...
to read and add data, up to 1,000 calls a day, and ${at}/api/ lists what it offers.
The machine is then kept for 30 days after its last use. How to, with an example:
  ${at}?run=api --help

GOOD TO KNOW
- Files, variables and the current folder stay between commands. You start in /home/agent.
- ${callsLeft === undefined ? `A machine takes ${MAX_CALLS} calls` : `${callsLeft} of ${MAX_CALLS} calls are left. The machine`}${callsLeft === undefined ? ', and' : ''} is deleted 10 minutes after its last command unless it serves an API, so copy out what you
  want to keep.
- It holds ${DISK / MB} MB or about 1,700 files. Files can't be uploaded.
- In a URL, write & as %26, # as %23, + as %2B and % as %25. If your tool remembers pages, add &n=2, &n=3 and so on to run
  the same command again.
- With curl, the exit code is in the X-Exit-Code header. Programs can ask for JSON with the header Accept: application/json,
  and send a command as {"command": "ls"} with Content-Type: application/json.
- A person who opens the machine's address in a browser gets a terminal on the same machine.
- For an assistant that takes MCP servers: ${origin}/mcp
- List every command: ${at}?run=help    How to use one: ${at}?run=grep --help
- Anyone with the address can use the machine, and a link to a file contains it. Share links only with people you trust,
  and don't put secrets in the machine.
${address ? `- Delete it now: curl -X DELETE ${at}\n` : ''}`;
}

/** An answer. Never HTML: what a machine holds was written by a stranger, and it is served from the site's own origin. */
function reply(body, status = 200, headers = {}) {
  return new Response(typeof body === 'string' && body && !body.endsWith('\n') ? body + '\n' : body, {
    status,
    headers: { 'content-type': 'text/plain; charset=utf-8', 'x-content-type-options': 'nosniff', 'content-security-policy': "default-src 'none'; sandbox", 'cache-control': 'no-store', 'referrer-policy': 'no-referrer', 'x-robots-tag': 'noindex, nofollow', ...headers },
  });
}

const FINDABLE = { 'x-robots-tag': 'all' }; // search engines may list the guides, never a machine
const data = (value, status = 200, headers = {}) => reply(JSON.stringify(value), status, { ...headers, 'content-type': 'application/json' });

// where the pages of tpwtr.com come from: GitHub Pages, or a local copy when SITE is set
const page = (env, path) => fetch((env.SITE ?? 'https://tpwtr.com') + path);

/** The on-screen terminal for a machine. A fixed page of the site's own: it asks for the machine's output as JSON and shows it as text. */
async function terminalPage(env) {
  const found = await page(env, '/m/').catch(() => null);
  return found?.ok ? reply(found.body, 200, { 'content-type': 'text/html; charset=utf-8', 'content-security-policy': "frame-ancestors 'none'" }) : null; // the rest of its policy is in the page
}

/** The request's body, or null when it is over `max` bytes, whatever its Content-Length says. */
async function readBody(request, max) {
  const parts = [];
  let size = 0;
  for await (const part of request.body ?? []) {
    if ((size += part.length) > max) return null;
    parts.push(part);
  }
  return new Uint8Array(await new Blob(parts).arrayBuffer());
}

const sha256 = async text => new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text)));
const hex = bytes => [...bytes].map(b => b.toString(16).padStart(2, '0')).join('');

/** Who a limit counts: an IPv4 address, or an IPv6 /64, which is what one customer gets. */
function caller(request) {
  const ip = request.headers.get('cf-connecting-ip') ?? '';
  if (!ip.includes(':')) return ip;
  const [head, tail] = ip.split('::').map(s => s ? s.split(':') : []);
  return (tail ? [...head, ...Array(8 - head.length - tail.length).fill('0'), ...tail] : head).slice(0, 4).join(':');
}

// Crawlers and link previews open every URL they see, so they get no machines. An agent fetching a page because somebody
// asked it to says so (ChatGPT-User, Claude-User, ...) and is welcome.
const CRAWLER = /bot\b|crawl|spider|slurp|externalhit|externalagent|preview|archiver|scrapy/i, ASKED = /-User\b/i;

/** Whether nobody meant this request: a crawler, a browser loading ahead, or another site's page using its visitors. */
function unasked(request) {
  const h = name => request.headers.get(name) ?? '';
  return (CRAWLER.test(h('user-agent')) && !ASKED.test(h('user-agent'))) || /prefetch|prerender/.test(h('sec-purpose') + h('purpose'))
    || (h('sec-fetch-site') === 'cross-site' && h('sec-fetch-mode') !== 'navigate');
}

export default {
  async fetch(request, env, ctx) {
    const started = Date.now(), accept = request.headers.get('accept') ?? '';
    // a browser, or a fetch tool that reads pages; and a program that asked for JSON
    const html = accept.includes('text/html'), json = !html && accept.includes('application/json');
    let response = await answer(request, env, { html, json });
    // every mistake is said in the same shape
    if (json && response.status >= 400 && response.headers.get('content-type')?.startsWith('text/plain')) response = data({ error: (await response.text()).trim() }, response.status, Object.fromEntries(response.headers));
    ctx?.waitUntil(signedUid(request, env).then(uid => pseudonym(env, uid)).catch(() => '').then(who => trackRequest(env, request, response, started, who)).catch(() => {}));
    return response;
  },
};

async function answer(request, env, { html, json }) {
  const url = new URL(request.url), { method } = request, site = url.hostname === 'tpwtr.com', bare = site && url.protocol === 'http:';
  const origin = bare ? 'https://tpwtr.com' : url.origin;
  // /new, /help, /mcp and /m/ADDRESS/file. The first links had all of that under /~/, and still work.
  const parts = url.pathname.slice(1).split('/'), ours = ['m', '~'].includes(parts[0]);
  if (ours) parts.shift();
  if (parts.length > 1 && !parts.at(-1)) parts.pop(); // a slash at the end
  const [address = '', ...rest] = parts;
  if (!ours && ['api', 'auth'].includes(address)) {
    if (bare) return reply('That needs https://.', 403);
    if (!(await env.ACCOUNT_CALLS.limit({ key: caller(request) })).success) return reply('Too many requests from your network. Wait a minute and try again.', 429, { 'retry-after': '60' });
    return address === 'api' ? serveApi(request, env, rest) : rest.length === 1 ? serveAuth(request, env, rest[0]) : reply('Not found', 404);
  }
  if (!ours && (rest.length || !['new', 'help', 'mcp'].includes(address))) { // the site's own pages
    // the front page as Markdown, for a program that asks for that; browsers don't
    if (method === 'GET' && url.pathname === '/' && /\btext\/markdown\b/.test(request.headers.get('accept') ?? '')) {
      const md = await page(env, '/index.md').catch(() => null);
      if (md?.ok) return reply(md.body, 200, { ...FINDABLE, 'content-type': 'text/markdown; charset=utf-8', vary: 'accept' });
    }
    return site ? fetch(request) : env.SITE ? page(env, url.pathname) : reply('Not found', 404);
  }
  const reading = method === 'GET' || method === 'HEAD';
  // a browser showing a page to somebody; tools that only fetch one don't send this
  const person = html && method === 'GET' && request.headers.get('sec-fetch-dest') === 'document';
  const asked = method === 'GET' ? url.searchParams.get('run') : null; // for tools that can only open a URL
  // `curl tpwtr.com/new` comes without https and curl doesn't follow redirects, so it gets its answer, which has the
  // https address. Commands and files only go over https.
  if (bare && (html || !reading || asked !== null || rest.length || !['', 'new', 'help'].includes(address))) {
    url.protocol = 'https:';
    return reply('Nothing was done: that needs https://. Use the address as /new gave it.', 308, { location: url.href });
  }
  if (address === 'help') return reply(guide(origin), 200, FINDABLE);
  if (!address && reading && asked === null) {
    // people get the site's own page, the machine in their browser
    return html ? page(env, '/~/') : reply(guide(origin));
  }
  const how = `Commands need a machine. Get one, then use the address it answers with:\n\n  curl ${origin}/new\n  curl ADDRESS -d 'echo hello'\n\nOr open ADDRESS?run=echo hello. More: ${origin}/help`;
  if (!address) return reply(how, 401);
  if (unasked(request)) return reply(`Machines are for agents and people, not for crawlers or previews. See ${origin}/help`, 403);
  if (address === 'mcp') {
    if (reading && !request.headers.get('accept')?.includes('text/event-stream')) return reply(mcpGuide(origin), 200, FINDABLE);
    const from = request.headers.get('origin');
    if (from && from !== origin) return reply('This server is not for use by other sites\' pages.', 403);
    return serveMcp(request, (wanted, command) => runTool(request, env, origin, wanted, command));
  }
  if (!(await env.CALLS.limit({ key: caller(request) })).success) return reply('Too many requests from your network. Wait a minute and try again.', 429, { 'retry-after': '60' });

  try {
    if (address === 'new') {
      if (!reading && method !== 'POST') return reply('Use GET or POST.', 405, { allow: 'GET, POST' });
      if (method === 'HEAD') return reply(null);
      const { error, made } = await create(request, env, env.NEW_MACHINES);
      if (error) return reply(error, 429, { 'retry-after': '60' });
      const at = `${origin}/m/${made}`;
      if (json) return data({ address: at });
      if (person) return reply(at, 303, { location: at }); // so that loading the page again keeps the machine
      return reply(html ? `${at}\n\n${guide(origin, made, MAX_CALLS)}` : at); // curl gets just the address: M=$(curl -s .../new)
    }
    if (!ADDRESS.test(address)) return reply(`There is nothing at this address. ${how}`, 404);

    const { stub, key } = await machine(env, address);
    let path;
    try { path = decodeURIComponent(rest.join('/')); } catch { return reply('That path is not valid.', 400); }
    if (path) {
      if (path.includes('\0') || path.split('/').some(p => !p || p === '.' || p === '..')) return reply('That path is not valid. It is taken from the home folder, such as docs/plan.md.', 400);
      const api = /^api(?=\/|$)/.test(path), none = "\nThis machine serves no API. To start one: api --help";
      if (api && (reading || method === 'POST')) {
        const body = reading ? null : await readBody(request, MAX_COMMAND);
        if (!reading && !body) return data({ error: 'That is too long: 1 MB is the most.' }, 413);
        const text = reading ? url.search.slice(1) : new TextDecoder().decode(body);
        const said = await stub.api(key, reading ? 'GET' : 'POST', path.slice(3) || '/', text, request.headers.get('content-type') ?? '');
        if (said) return reply(method === 'HEAD' ? null : said.body, said.status, { 'content-type': 'application/json' });
        if (!reading) return reply(none.trim(), 404);
      } else if (api) return reply('Use GET or POST for an API.', 405, { allow: 'GET, POST' });
      if (reading) {
        const { error, status, data } = await stub.download(key, path);
        return error ? reply(error + (api && status === 404 && error !== GONE ? none : ''), status) : reply(method === 'HEAD' ? null : data, 200, { 'content-type': 'application/octet-stream', 'content-disposition': 'attachment' });
      }
      return reply('Files can only be copied out, with GET. To make one, run a command that writes it.', 405, { allow: 'GET' });
    }
    if (asked?.trim()) return ran(await stub.run(key, asked, caller(request)), { tell: true, json });
    if (method === 'POST') {
      const body = await readBody(request, MAX_COMMAND);
      if (!body) return reply('That command is too long: 1 MB is the most.', 413);
      let command = new TextDecoder().decode(body);
      if (/^application\/json\b/i.test(request.headers.get('content-type') ?? '')) {
        try { command = JSON.parse(command).command; } catch { command = undefined; }
        if (typeof command !== 'string') return reply('With Content-Type: application/json, send {"command": "ls"}.', 400);
      }
      return ran(await stub.run(key, command, caller(request)), { json });
    }
    if (method === 'DELETE') {
      if (!await stub.remove()) return reply(GONE, 404);
      return json ? data({ deleted: true }) : reply('Deleted.');
    }
    if (reading) {
      if (json) {
        const { error, status, ...state } = await stub.state(key);
        return error ? reply(error, status) : data(state);
      }
      const shown = person && await terminalPage(env);
      if (shown) return shown;
      const left = await stub.callsLeft();
      return left === null ? reply(GONE, 404) : reply(guide(origin, address, left));
    }
    return reply('Use POST to run a command, or DELETE to delete the machine.', 405, { allow: 'GET, POST, DELETE' });
  } catch (e) {
    console.error('machine call stopped:', e?.name, e?.stack?.split('\n')[1]?.trim() ?? ''); // no message: it can hold a command
    return reply(STOPPED, 503, { 'x-exit-code': '137' });
  }
}

// the object was stopped: over the computing time or memory a call may use. Nothing it did was saved.
const STOPPED = 'Stopped: that used too much computing time or memory. Nothing was saved; a machine is as it was before.';

/** A new machine, or why there is none. `perMinute`: the rate limit that counts it. */
async function create(request, env, perMinute, mcp = false) {
  if (!(await perMinute.limit({ key: caller(request) })).success) return { error: 'Too many new machines from your network. Wait a minute and try again.' };
  const error = await env.GATE.get(env.GATE.idFromName('gate')).enter(caller(request), mcp);
  if (error) return { error };
  const made = hex(crypto.getRandomValues(new Uint8Array(16)));
  await (await machine(env, made)).stub.create();
  return { made };
}

/** One use of the MCP tool. `wanted`: the machine the agent sent, as its address or only the last part. */
async function runTool(request, env, origin, wanted, command) {
  if (command.length > MAX_COMMAND) return { text: 'That command is too long: 1 MB is the most.', failed: true };
  try {
    let id = wanted?.match(/(?:^|\/)([0-9a-f]{32})\/?$/)?.[1];
    if (wanted && !id) return { text: 'There is no such machine. Send `machine` exactly as the first answer gave it, or leave it out for a new, empty one.', failed: true };
    if (!id) {
      const { error, made } = await create(request, env, env.NEW_MCP, true);
      if (error) return { text: error, failed: true };
      id = made;
    }
    const { stub, key } = await machine(env, id), { error, status, output } = await stub.run(key, command, caller(request), true);
    if (error) return { text: status === 404 ? 'That machine is gone, with its files: machines are deleted 10 minutes after their last command, or 30 days after the last use of one that serves an API. Leave out `machine` to start a new, empty one.' : error, failed: true };
    return { address: `${origin}/m/${id}`, isNew: !wanted, text: output };
  } catch {
    return { text: STOPPED, failed: true };
  }
}

/** `tell`: say in the text what a tool that only opens URLs can't see, an exit code or that there was no output. */
function ran({ error, status, output, exitCode, cwd, callsLeft, serving }, { tell = false, json = false } = {}) {
  if (json && !error) return data({ output, exitCode, cwd, callsLeft, serving });
  if (tell && exitCode) output += `${output && !output.endsWith('\n') ? '\n' : ''}[exit code ${exitCode}]`;
  else if (tell && !output) output = '[done, no output]';
  return error ? reply(error, status) : reply(output, 200, { 'x-exit-code': String(exitCode) });
}

/** The owner's variables (not the secrets), as [name, value]. */
const variables = (env, uid, records) => Promise.all(records.filter(r => !r.secret && r.usable).map(async r => [r.name, await unseal(env, secretPurpose(uid, r.name), r)]));

/** The object behind an address, and the key to its snapshot. Both come from the address, which is stored nowhere. */
async function machine(env, address) {
  const name = hex(await sha256(`name:${address}`));
  return { stub: env.MACHINES.get(env.MACHINES.idFromName(name)), key: await sha256(`key:${address}`) };
}

/** The commands that a machine has beyond the shell's own. */
function equip(shell) {
  registerOffice(shell);
  return addSqlite(shell, { maxMemoryMb: SQL_MEMORY_MB });
}

async function runIn(shell, command) {
  let output = '';
  const r = await shell.run(command, text => { output += text; }); // as it came, stdout and stderr together
  if (r.trailer) output += (output && !output.endsWith('\n') ? '\n' : '') + r.trailer;
  return { output, exitCode: r.exitCode };
}

/** What the page shows besides the terminal: the last commands, newest first, and the files in the home folder by when they
 * changed. Not the hidden ones, and links are not followed. A machine can hold more than is worth looking through. */
function beside(shell) {
  const fs = shell.fs.as(shell.options.user), home = `/home/${shell.options.user}`, files = [], folders = [''];
  let looked = 0;
  while (folders.length && looked < 5000) {
    const folder = folders.shift();
    let names;
    try { names = fs.list(`${home}/${folder}`); } catch { continue; } // one it may not read
    for (const name of names) {
      if (name.startsWith('.')) continue;
      if (++looked > 5000) break;
      const path = folder + name, { isDirectory, isSymlink, size, modified } = fs.stat(`${home}/${path}`, false);
      if (isDirectory) folders.push(`${path}/`); else if (!isSymlink) files.push({ path, size, modified });
    }
  }
  files.sort((a, b) => b.modified - a.modified);
  return { history: shell.history.slice(-100).reverse(), files: files.slice(0, 1000), moreFiles: files.length > 1000 || looked > 5000 };
}

export class Machine extends DurableObject {
  #last = Promise.resolve();

  /** One call at a time, so two can't save over each other. */
  #turn(work) {
    const result = this.#last.then(work);
    this.#last = result.catch(() => {});
    return result;
  }

  get #keepMs() { return Number(this.env.KEEP_MS) || KEEP_MS; } // KEEP_MS: only the tests set it

  /** When a machine is deleted if nobody uses it. */
  #due(meta) { return meta.used + (meta.saved ? KEEP_SAVED_MS : meta.serving ? Number(this.env.KEEP_SERVING_MS) || KEEP_SERVING_MS : this.#keepMs); }

  /** Nothing once the machine is past its time: Cloudflare holds alarms back while a spending limit is reached, so the deletion can be late. */
  #meta() {
    const meta = this.ctx.storage.kv.get('meta');
    return meta && Date.now() < this.#due(meta) ? meta : undefined;
  }

  /** Counts a call before it runs, so one that is stopped counts too. Returns why it can't go ahead, or null. */
  #count(command) {
    const { kv } = this.ctx.storage, meta = this.#meta();
    if (!meta) return { error: GONE, status: 404 };
    if (!meta.saved && meta.calls >= MAX_CALLS) return { error: `This machine has had its ${MAX_CALLS} calls. Open /new for a new one.`, status: 429 };
    kv.put('meta', { ...meta, calls: meta.calls + 1, used: command ? Date.now() : meta.used });
    return null;
  }

  /** The machine as last saved. shortcut: read and unpacked on every call, keep the shell in memory if that gets slow */
  async #open(key, limits = LIMITS) {
    const saved = this.ctx.storage.kv.get('machine'), shell = new Shell(limits);
    equip(shell);
    if (saved) {
      const zip = await crypto.subtle.decrypt({ name: 'AES-GCM', iv: saved.iv }, await this.#key(key), saved.data);
      (await ShellSnapshot.load(new Uint8Array(zip), LIMITS)).restore(shell);
    }
    return shell;
  }

  /** Saves the machine. Returns false, leaving the last save, when it is too big or could not be opened again. */
  async #save(shell, key) {
    let from = shell.history.length;
    for (let room = MAX_HISTORY; from > 0 && (room -= shell.history[from - 1].length) >= 0;) from--;
    shell.history.splice(0, from); // files written by commands would otherwise stay in here for good
    const zip = await ShellSnapshot.capture(shell).save();
    if (zip.length > MAX_SAVED) return false;
    try { (await ShellSnapshot.load(zip, LIMITS)).restore(new Shell(LIMITS)); } catch { return false; }
    const iv = crypto.getRandomValues(new Uint8Array(12));
    const data = new Uint8Array(await crypto.subtle.encrypt({ name: 'AES-GCM', iv }, await this.#key(key), zip));
    this.ctx.storage.kv.put('machine', { iv, data });
    return true;
  }

  #key(raw) { return crypto.subtle.importKey('raw', raw, 'AES-GCM', false, ['encrypt', 'decrypt']); }

  async create() {
    this.ctx.storage.kv.put('meta', { used: Date.now(), calls: 0 });
    await this.ctx.storage.setAlarm(Date.now() + this.#keepMs);
  }

  /** A machine in somebody's account: only its owner's requests and agents get here, and it has the account's limits instead. */
  async createSaved(key, files) {
    return this.#turn(async () => {
      const shell = new Shell(LIMITS), fs = shell.fs.as(shell.options.user), home = `/home/${shell.options.user}`;
      equip(shell);
      try {
        for (const { path, data } of files) {
          if (path.includes('/')) fs.mkdir(`${home}/${path.slice(0, path.lastIndexOf('/'))}`, true);
          fs.writeBytes(`${home}/${path}`, data);
        }
      } catch (e) { return { error: `The files do not fit on the machine: ${e.message}`, status: 400 }; }
      if (!await this.#save(shell, key)) return { error: 'The files do not fit on the machine.', status: 400 };
      this.ctx.storage.kv.put('meta', { used: Date.now(), calls: 0, saved: true });
      await this.ctx.storage.setAlarm(Date.now() + KEEP_SAVED_MS);
      return {};
    });
  }

  /**
   * A command on a saved machine. `access`: `{ uid, sites, write, records, webLeft }`, the sites it may reach and its
   * owner's secrets and variables, still encrypted. The shell gets the usable variables, and a stand-in for each usable secret.
   * `tool`: how an agent's engine wants it run (RunOptions in ../../agent/typescript/src/agent.ts), when one does.
   */
  runSaved(key, command, access, tool = null) {
    return this.#turn(async () => {
      const refused = this.#count(true);
      if (refused) return { error: 'This machine was deleted after 60 days without a command. Delete it from your list.', status: 404 };
      const limits = { ...LIMITS, maxCallDurationMs: Math.min(30, tool?.seconds ?? 30) * 1000 }, main = await this.#open(key, limits);
      // what the agent's author wrote gets a shell of its own on the same files: nothing the model defined can change what it does
      const shell = tool?.own ? new Shell({ ...limits, fileSystem: main.fs }) : main;
      if (shell !== main) equip(shell);
      const web = tool && tool.web !== 'machine' ? (tool.web === 'none' ? { sites: [] } : tool.web) : { sites: access.sites, methods: access.write ? ['GET', 'POST', 'PUT', 'PATCH', 'DELETE'] : ['GET'] };
      const given = [...access.records.filter(r => r.secret && r.usable).map(r => [r.name, standIn(r.name)]), ...await variables(this.env, access.uid, access.records)];
      for (const [name, value] of [...given, ...shell === main ? [] : Object.entries(tool.env ?? {})]) shell.environment.set(name, value);
      let requests = 0;
      if (web.sites.length) {
        const send = wayOut(this.env, access.uid, access.records);
        shell.allowWeb({
          domains: web.sites, methods: web.methods ?? ['GET'],
          maxResponseBytes: 2 * MB, maxRequestsPerCall: Math.min(20, access.webLeft), timeoutMs: 20_000, maxRedirects: 5,
          transport: request => { requests++; return send(request); },
        });
      }
      let result;
      if (tool) { const ran = await shell.run(command); result = { output: ran.toToolOutput(MAX_TOOL_OUTPUT), exitCode: ran.exitCode }; } else result = await runIn(shell, command);
      let { cwd } = main, now = main;
      if (tool?.undo && result.exitCode !== 0) return { ...result, cwd, requests };
      for (const [name, value] of given) if (shell.environment.get(name) === value) shell.environment.delete(name); // not kept in the machine
      if (!await this.#save(main, key)) {
        result.output += '\nNot saved: the machine would hold too much, so it is as it was before this command.\n';
        now = await this.#open(key);
        ({ cwd } = now);
      }
      return { ...result, cwd, requests, ...!tool && beside(now) };
    });
  }

  /** Null when there is no machine. */
  callsLeft() {
    const meta = this.#meta();
    return meta ? MAX_CALLS - meta.calls : null;
  }

  /** `forTool`: the output as the Topwater package gives it to a model, shortened and with the exit code in it. */
  run(key, command, network, forTool = false) {
    return this.#turn(async () => {
      const refused = this.#count(true);
      if (refused) return refused;
      const shell = await this.#open(key);
      registerApi(shell);
      const result = forTool ? { output: (await shell.run(command)).toToolOutput() } : await runIn(shell, command);
      let { cwd } = shell;
      if (!await this.#save(shell, key)) {
        result.output += '\nNot saved: the machine would hold too much, so it is as it was before this command.\n';
        ({ cwd } = await this.#open(key));
      } else result.output += await this.#serve(servedFolder(shell) !== null, network, forTool);
      return { ...result, cwd, callsLeft: this.callsLeft(), ...this.#meta()?.serving && { serving: true } };
    });
  }

  /** After a command: starts or ends the longer life of a machine that serves an API. Returns what to say when it can't. */
  async #serve(serving, network, mcp) {
    const { kv } = this.ctx.storage, meta = kv.get('meta');
    if (serving === !!meta.serving) return '';
    if (serving) {
      const refused = await this.env.GATE.get(this.env.GATE.idFromName('gate')).serve(network, mcp);
      if (refused) return `\nNot serving yet: ${refused}\n`;
    }
    kv.put('meta', { ...meta, serving });
    if (!serving) await this.ctx.storage.setAlarm(Date.now() + this.#keepMs);
    return '';
  }

  /** One call of the API that the machine serves, or null when it serves none. Its own limits: it doesn't use up the machine's calls. */
  api(key, method, path, text, type) {
    return this.#turn(async () => {
      const meta = this.#meta(), date = new Date().toISOString().slice(0, 10), said = (status, error) => ({ status, body: JSON.stringify({ error }) });
      if (!meta?.serving) return null;
      const calls = meta.apiDay === date ? meta.apiCalls : 0;
      if (calls >= (Number(this.env.API_CALLS) || API_CALLS)) return said(429, `This API has had its ${API_CALLS} calls for today. Try again tomorrow (UTC).`);
      if (!await this.env.GATE.get(this.env.GATE.idFromName('gate')).useApi()) return said(429, 'All APIs together have had their calls for today. Try again tomorrow (UTC).');
      this.ctx.storage.kv.put('meta', { ...meta, apiDay: date, apiCalls: calls + 1, used: Date.now() });
      const shell = await this.#open(key), { status, body, changed } = callApi(shell, servedFolder(shell), method, path, text, type);
      if (changed && !await this.#save(shell, key)) return said(507, 'Not saved: the machine would hold too much.');
      return { status, body };
    });
  }

  /** What a terminal shows before the first command. Counts as a call: the machine is opened for it. */
  state(key) {
    return this.#turn(async () => this.#count(false) ?? { cwd: (await this.#open(key)).cwd, callsLeft: this.callsLeft(), ...this.#meta()?.serving && { serving: true } });
  }
  /** The same for a saved machine, with what its page shows besides the terminal. */
  stateSaved(key) {
    return this.#turn(async () => {
      const refused = this.#count(false);
      if (refused) return refused;
      const shell = await this.#open(key);
      return { cwd: shell.cwd, ...beside(shell) };
    });
  }

  download(key, path) {
    return this.#turn(async () => {
      const refused = this.#count(false);
      if (refused) return refused;
      const shell = await this.#open(key);
      try { return { data: shell.fs.as(shell.options.user).readBytes(`/home/${shell.options.user}/${path}`) }; } catch (e) { return { error: e.message, status: 404 }; }
    });
  }

  remove() {
    return this.#turn(async () => {
      const there = this.callsLeft() !== null;
      await this.ctx.storage.deleteAll();
      return there;
    });
  }

  /** Deletes an unused machine. One used since the alarm was set gets a new alarm, so a call costs one write, not two. */
  async alarm() {
    const meta = this.ctx.storage.kv.get('meta'), due = meta ? this.#due(meta) : 0;
    if (Date.now() < due) await this.ctx.storage.setAlarm(due);
    else await this.remove();
  }
}

/** Counts the day's new machines, for everyone and per network. One object, so the count is exact. */
export class Gate extends DurableObject {
  #today(name) {
    const date = new Date().toISOString().slice(0, 10), day = this.ctx.storage.kv.get(name);
    return day?.date === date ? day : { date, count: 0 };
  }

  newAccount() {
    const day = this.#today('accounts');
    if (day.count >= NEW_ACCOUNTS_PER_DAY) return false;
    this.ctx.storage.kv.put('accounts', { ...day, count: day.count + 1 });
    return true;
  }

  useCommand() {
    const day = this.#today('commands');
    if (day.count >= (Number(this.env.COMMANDS_PER_DAY) || COMMANDS_PER_DAY)) return false;
    this.ctx.storage.kv.put('commands', { ...day, count: day.count + 1 });
    return true;
  }

  useApi() {
    const day = this.#today('api');
    if (day.count >= API_CALLS_PER_DAY) return false;
    this.ctx.storage.kv.put('api', { ...day, count: day.count + 1 });
    return true;
  }

  /** Counts a machine that starts to serve an API, since those are kept for long. Returns why it can't, or null. */
  async serve(network, mcp) {
    const { kv } = this.ctx.storage, day = this.#today('served');
    const key = hex(await sha256((day.salt ??= hex(crypto.getRandomValues(new Uint8Array(16)))) + network)), mine = day.networks?.[key] ?? 0;
    if (day.count >= SERVED_PER_DAY || mine >= (mcp ? SERVED_PER_NETWORK_MCP : SERVED_PER_NETWORK)) return 'too many APIs were started today. Run a command here tomorrow (UTC) to try again, or api stop to drop it.';
    kv.put('served', { ...day, count: day.count + 1, networks: { ...day.networks, [key]: mine + 1 } });
    return null;
  }

  /** Sets aside what a model call could cost at most; `neurons` is negative to give back what it didn't. False when the day's free allowance could run out. */
  useModel(neurons) {
    const day = this.#today('model');
    if (neurons > 0 && day.count + neurons > (Number(this.env.MODEL_PER_DAY) || MODEL_PER_DAY)) return false;
    this.ctx.storage.kv.put('model', { ...day, count: Math.max(0, day.count + neurons) });
    return true;
  }

  async enter(network, mcp = false) {
    const { kv } = this.ctx.storage, date = new Date().toISOString().slice(0, 10);
    let day = kv.get('day');
    if (day?.date !== date) {
      await this.ctx.storage.deleteAll();
      day = { date, total: 0, salt: hex(crypto.getRandomValues(new Uint8Array(16))) };
    }
    // the address is kept as a hash that nobody can match up after the day is over
    const key = `${mcp ? 'mcp' : 'network'}:${hex(await sha256(day.salt + network))}`, count = kv.get(key) ?? 0;
    if (day.total >= (Number(this.env.NEW_PER_DAY) || NEW_PER_DAY) || (mcp && (day.mcp ?? 0) >= (Number(this.env.MCP_PER_DAY) || MCP_PER_DAY))) return "Today's machines are all given out. Try again tomorrow (UTC).";
    if (count >= (mcp ? MCP_PER_NETWORK : Number(this.env.NEW_PER_NETWORK) || NEW_PER_NETWORK)) return 'Your network has had its machines for today. Try again tomorrow (UTC).';
    kv.put('day', { ...day, total: day.total + 1, mcp: (day.mcp ?? 0) + (mcp ? 1 : 0) });
    kv.put(key, count + 1);
    return null;
  }
}
