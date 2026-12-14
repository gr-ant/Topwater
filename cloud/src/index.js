// A Topwater machine behind a URL, for anything that can make an HTTP request. The Worker reads the request; each machine
// is one Durable Object, which runs the command in the TypeScript shell and keeps an encrypted snapshot.
import { DurableObject } from 'cloudflare:workers';
import { Shell, ShellSnapshot } from '../../typescript/src/index.js';
import { mcpGuide, serveMcp } from './mcp.js';
import { registerOffice } from './office.js';

const MB = 1 << 20;
const DISK = 5 * MB; // more, full of binary files, gets near the 128 MB of memory a Worker has
const MAX_SAVED = 7.5 * MB; // a stored value is at most 8 MB, and one value is one billed write
const MAX_FILES = 2000; // files and folders with the system's own 300: saving costs about half a millisecond each
const MAX_COMMAND = 1 * MB, MAX_HISTORY = 100_000; // characters
const KEEP_MS = 10 * 60_000; // after the last command
// What one machine, one network and everyone together can use: with these the bill has a ceiling, whoever calls.
const MAX_CALLS = 200, NEW_PER_NETWORK = 50, NEW_PER_DAY = 2000;
// Assistants on the web call from their maker's servers, so many people share a network there: a wider limit, and a share of the day's machines.
const MCP_PER_NETWORK = 200, MCP_PER_DAY = 500;
const LIMITS = { maxFileSystemBytes: DISK, maxStringBytes: 2 * MB, maxExtractBytes: DISK, maxExtractEntries: MAX_FILES, maxCallDurationMs: 10_000 };
const ADDRESS = /^[0-9a-f]{32}$/;
const GONE = 'There is no machine at this address. Machines are deleted 10 minutes after their last command. Open /new for a new one.';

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

GOOD TO KNOW
- Files, variables and the current folder stay between commands. You start in /home/agent.
- ${callsLeft === undefined ? `A machine takes ${MAX_CALLS} calls` : `${callsLeft} of ${MAX_CALLS} calls are left. The machine`}${callsLeft === undefined ? ', and' : ''} is deleted 10 minutes after its last command, so copy out what you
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
  async fetch(request, env) {
    const accept = request.headers.get('accept') ?? '';
    // a browser, or a fetch tool that reads pages; and a program that asked for JSON
    const html = accept.includes('text/html'), json = !html && accept.includes('application/json');
    const response = await answer(request, env, { html, json });
    // every mistake is said in the same shape
    if (!json || response.status < 400 || !response.headers.get('content-type')?.startsWith('text/plain')) return response;
    return data({ error: (await response.text()).trim() }, response.status, Object.fromEntries(response.headers));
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
  if (!ours && (rest.length || !['new', 'help', 'mcp'].includes(address))) return site ? fetch(request) : env.SITE ? page(env, url.pathname) : reply('Not found', 404); // the site's own pages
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
      if (reading) {
        const { error, status, data } = await stub.download(key, path);
        return error ? reply(error, status) : reply(method === 'HEAD' ? null : data, 200, { 'content-type': 'application/octet-stream', 'content-disposition': 'attachment' });
      }
      return reply('Files can only be copied out, with GET. To make one, run a command that writes it.', 405, { allow: 'GET' });
    }
    if (asked?.trim()) return ran(await stub.run(key, asked), { tell: true, json });
    if (method === 'POST') {
      const body = await readBody(request, MAX_COMMAND);
      if (!body) return reply('That command is too long: 1 MB is the most.', 413);
      let command = new TextDecoder().decode(body);
      if (/^application\/json\b/i.test(request.headers.get('content-type') ?? '')) {
        try { command = JSON.parse(command).command; } catch { command = undefined; }
        if (typeof command !== 'string') return reply('With Content-Type: application/json, send {"command": "ls"}.', 400);
      }
      return ran(await stub.run(key, command), { json });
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
  } catch {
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
    const { stub, key } = await machine(env, id), { error, status, output } = await stub.run(key, command, true);
    if (error) return { text: status === 404 ? 'That machine is gone, with its files: machines are deleted 10 minutes after their last command. Leave out `machine` to start a new, empty one.' : error, failed: true };
    return { address: `${origin}/m/${id}`, isNew: !wanted, text: output };
  } catch {
    return { text: STOPPED, failed: true };
  }
}

/** `tell`: say in the text what a tool that only opens URLs can't see, an exit code or that there was no output. */
function ran({ error, status, output, exitCode, cwd, callsLeft }, { tell = false, json = false } = {}) {
  if (json && !error) return data({ output, exitCode, cwd, callsLeft });
  if (tell && exitCode) output += `${output && !output.endsWith('\n') ? '\n' : ''}[exit code ${exitCode}]`;
  else if (tell && !output) output = '[done, no output]';
  return error ? reply(error, status) : reply(output, 200, { 'x-exit-code': String(exitCode) });
}

/** The object behind an address, and the key to its snapshot. Both come from the address, which is stored nowhere. */
async function machine(env, address) {
  const name = hex(await sha256(`name:${address}`));
  return { stub: env.MACHINES.get(env.MACHINES.idFromName(name)), key: await sha256(`key:${address}`) };
}

async function runIn(shell, command) {
  let output = '';
  const r = await shell.run(command, text => { output += text; }); // as it came, stdout and stderr together
  if (r.trailer) output += (output && !output.endsWith('\n') ? '\n' : '') + r.trailer;
  return { output, exitCode: r.exitCode };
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

  /** Nothing once the machine is past its time: Cloudflare holds alarms back while a spending limit is reached, so the deletion can be late. */
  #meta() {
    const meta = this.ctx.storage.kv.get('meta');
    return meta && Date.now() < meta.used + this.#keepMs ? meta : undefined;
  }

  /** Counts a call before it runs, so one that is stopped counts too. Returns why it can't go ahead, or null. */
  #count(command) {
    const { kv } = this.ctx.storage, meta = this.#meta();
    if (!meta) return { error: GONE, status: 404 };
    if (meta.calls >= MAX_CALLS) return { error: `This machine has had its ${MAX_CALLS} calls. Open /new for a new one.`, status: 429 };
    kv.put('meta', { calls: meta.calls + 1, used: command ? Date.now() : meta.used });
    return null;
  }

  /** The machine as last saved. shortcut: read and unpacked on every call, keep the shell in memory if that gets slow */
  async #open(key) {
    const saved = this.ctx.storage.kv.get('machine'), shell = new Shell(LIMITS);
    registerOffice(shell);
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

  /** Null when there is no machine. */
  callsLeft() {
    const meta = this.#meta();
    return meta ? MAX_CALLS - meta.calls : null;
  }

  /** `forTool`: the output as the Topwater package gives it to a model, shortened and with the exit code in it. */
  run(key, command, forTool = false) {
    return this.#turn(async () => {
      const refused = this.#count(true);
      if (refused) return refused;
      const shell = await this.#open(key), result = forTool ? { output: (await shell.run(command)).toToolOutput() } : await runIn(shell, command);
      let { cwd } = shell;
      if (!await this.#save(shell, key)) {
        result.output += '\nNot saved: the machine would hold too much, so it is as it was before this command.\n';
        ({ cwd } = await this.#open(key));
      }
      return { ...result, cwd, callsLeft: this.callsLeft() };
    });
  }

  /** What a terminal shows before the first command. Counts as a call: the machine is opened for it. */
  state(key) {
    return this.#turn(async () => this.#count(false) ?? { cwd: (await this.#open(key)).cwd, callsLeft: this.callsLeft() });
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
    const due = (this.ctx.storage.kv.get('meta')?.used ?? 0) + this.#keepMs;
    if (Date.now() < due) await this.ctx.storage.setAlarm(due);
    else await this.remove();
  }
}

/** Counts the day's new machines, for everyone and per network. One object, so the count is exact. */
export class Gate extends DurableObject {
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
