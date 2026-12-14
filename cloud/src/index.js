// A Topwater machine behind a URL, for anything that can make an HTTP request. The Worker reads the request; each machine
// is one Durable Object, which runs the command in the TypeScript shell and keeps an encrypted snapshot.
import { DurableObject } from 'cloudflare:workers';
import { Shell, ShellSnapshot } from '../../typescript/src/index.js';
import { registerOffice } from './office.js';

const MB = 1 << 20;
const DISK = 5 * MB; // more, full of binary files, gets near the 128 MB of memory a Worker has
const MAX_SAVED = 7.5 * MB; // a stored value is at most 8 MB, and one value is one billed write
const MAX_FILES = 2000; // files and folders with the system's own 300: saving costs about half a millisecond each
const MAX_COMMAND = 1 * MB, MAX_HISTORY = 100_000; // characters
const KEEP_MS = 10 * 60_000; // after the last command
// What one machine, one network and everyone together can use: with these the bill has a ceiling, whoever calls.
const MAX_CALLS = 200, NEW_PER_NETWORK = 50, NEW_PER_DAY = 2000;
const LIMITS = { maxFileSystemBytes: DISK, maxStringBytes: 2 * MB, maxExtractBytes: DISK, maxExtractEntries: MAX_FILES, maxCallDurationMs: 10_000 };
const ADDRESS = /^[0-9a-f]{32}$/;
const GONE = 'There is no machine at this address. Machines are deleted 10 minutes after their last command. Open /~/new for a new one.';

/** How to use a machine, for the simplest reader there is: with its own address in every example once it has one. */
function guide(base, address, callsLeft) {
  const at = address ? `${base}/${address}` : 'ADDRESS';
  return `${address ? `This is a Topwater machine, a Linux-style shell you can use from here. It is simulated: no real programs, no internet
access.` : `A Linux-style machine for anything that can open a URL or run curl. It is simulated: no real programs, no internet
access.

FIRST, GET A MACHINE
Open ${base}/new and it answers with your machine's address. Use that wherever it says ADDRESS.`}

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
- With curl, the exit code is in the X-Exit-Code header.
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
    const url = new URL(request.url), { method } = request, bare = url.origin === 'http://tpwtr.com', base = `${bare ? 'https://tpwtr.com' : url.origin}/~`;
    const [, root, address = '', ...rest] = url.pathname.split('/');
    if (root !== '~') return reply('Not found', 404);
    const reading = method === 'GET' || method === 'HEAD';
    const asked = method === 'GET' ? url.searchParams.get('run') : null; // for tools that can only open a URL
    const html = request.headers.get('accept')?.includes('text/html'); // a browser, or a fetch tool that reads pages
    // `curl tpwtr.com/~/new` comes without https and curl doesn't follow redirects, so it gets its answer, which has the
    // https address. Commands and files only go over https.
    if (bare && (html || !reading || asked !== null || rest.length || !['', 'new', 'help'].includes(address))) {
      url.protocol = 'https:';
      return reply('Nothing was done: that needs https://. Use the address as /~/new gave it.', 308, { location: url.href });
    }
    if (address === 'help' && !rest.length) return reply(guide(base));
    if (!address && reading && asked === null) {
      // people get the site's own page, the machine in their browser
      return html ? fetch('https://tpwtr.com/~/') : reply(guide(base));
    }
    const how = `Commands need a machine. Get one, then use the address it answers with:\n\n  curl ${base}/new\n  curl ADDRESS -d 'echo hello'\n\nOr open ADDRESS?run=echo hello. More: ${base}/help`;
    if (!address) return reply(how, 401);
    if (unasked(request)) return reply(`Machines are for agents and people, not for crawlers or previews. See ${base}/help`, 403);
    if (!(await env.CALLS.limit({ key: caller(request) })).success) return reply('Too many requests from your network. Wait a minute and try again.', 429, { 'retry-after': '60' });

    try {
      if (address === 'new' && !rest.length) {
        if (!reading && method !== 'POST') return reply('Use GET or POST.', 405, { allow: 'GET, POST' });
        if (method === 'HEAD') return reply(null);
        if (!(await env.NEW_MACHINES.limit({ key: caller(request) })).success) return reply('Too many new machines from your network. Wait a minute and try again.', 429, { 'retry-after': '60' });
        const full = await env.GATE.get(env.GATE.idFromName('gate')).enter(caller(request));
        if (full) return reply(full, 429);
        const made = hex(crypto.getRandomValues(new Uint8Array(16)));
        const { stub } = await machine(env, made);
        await stub.create();
        return reply(html ? `${base}/${made}\n\n${guide(base, made, MAX_CALLS)}` : `${base}/${made}`); // curl gets just the address: M=$(curl -s .../new)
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
      if (asked?.trim()) return ran(await stub.run(key, asked), true);
      if (method === 'POST') {
        const command = await readBody(request, MAX_COMMAND);
        return command ? ran(await stub.run(key, new TextDecoder().decode(command))) : reply('That command is too long: 1 MB is the most.', 413);
      }
      if (method === 'DELETE') return await stub.remove() ? reply('Deleted.') : reply(GONE, 404);
      if (reading) {
        const left = await stub.callsLeft();
        return left === null ? reply(GONE, 404) : reply(guide(base, address, left));
      }
      return reply('Use POST to run a command, or DELETE to delete the machine.', 405, { allow: 'GET, POST, DELETE' });
    } catch {
      // the object was stopped: over the computing time or memory a call may use. Nothing it did was saved.
      return reply('Stopped: that used too much computing time or memory. Nothing was saved; a machine is as it was before.', 503, { 'x-exit-code': '137' });
    }
  },
};

/** `tell`: say in the text what a tool that only opens URLs can't see, an exit code or that there was no output. */
function ran({ error, status, output, exitCode }, tell = false) {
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
    if (meta.calls >= MAX_CALLS) return { error: `This machine has had its ${MAX_CALLS} calls. Open /~/new for a new one.`, status: 429 };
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

  run(key, command) {
    return this.#turn(async () => {
      const refused = this.#count(true);
      if (refused) return refused;
      const shell = await this.#open(key), result = await runIn(shell, command);
      if (!await this.#save(shell, key)) result.output += '\nNot saved: the machine would hold too much, so it is as it was before this command.\n';
      return result;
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
    const due = (this.ctx.storage.kv.get('meta')?.used ?? 0) + this.#keepMs;
    if (Date.now() < due) await this.ctx.storage.setAlarm(due);
    else await this.remove();
  }
}

/** Counts the day's new machines, for everyone and per network. One object, so the count is exact. */
export class Gate extends DurableObject {
  async enter(network) {
    const { kv } = this.ctx.storage, date = new Date().toISOString().slice(0, 10);
    let day = kv.get('day');
    if (day?.date !== date) {
      await this.ctx.storage.deleteAll();
      day = { date, total: 0, salt: hex(crypto.getRandomValues(new Uint8Array(16))) };
    }
    // the address is kept as a hash that nobody can match up after the day is over
    const key = `network:${hex(await sha256(day.salt + network))}`, count = kv.get(key) ?? 0;
    if (day.total >= (Number(this.env.NEW_PER_DAY) || NEW_PER_DAY)) return "Today's machines are all given out. Try again tomorrow (UTC).";
    if (count >= (Number(this.env.NEW_PER_NETWORK) || NEW_PER_NETWORK)) return 'Your network has had its machines for today. Try again tomorrow (UTC).';
    kv.put('day', { ...day, total: day.total + 1 });
    kv.put(key, count + 1);
    return null;
  }
}
