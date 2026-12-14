// tpwtr.com/agents, /machines and /shared: one script for the three, over the API in cloud/src/api.js. What a machine, an
// agent or a web page said is only ever shown as text.
import type { RunResult } from '../session.js';
import { terminal } from './terminal.js';

interface Machine { id: string; name: string; sites: string[]; write: boolean }
interface Server { name: string; url: string; secret: string | null }
interface Agent { id: string; name: string; instructions: string; model: string; machine: string | null; mcp: Server[]; rules: string }
interface Stored { name: string; secret: boolean; hosts: string[]; changed: number }
interface Me {
  login: string; machines: Machine[]; agents: Agent[]; records: Stored[]; models: { id: string; name: string; note: string }[];
  today: { commands: number; web: number; neurons: number }; max: { machines: number; agents: number; commands: number; web: number; neurons: number };
}
interface Call { id: string; name: string; input: string }
interface Talk { status: 'idle' | 'working' | 'waiting' | 'done' | 'stopped' | 'failed'; reason: string; steps: number; waiting: Call | null; log: { role: 'user' | 'assistant' | 'tool'; text: string; from?: 'check' | 'engine'; call?: string; calls?: Call[] }[] }

const page = document.body.dataset.page as 'agents' | 'machines' | 'shared', app = document.getElementById('app')!;
for (const a of document.querySelectorAll('.tabs a')) if (a.getAttribute('href') === `/${page}/`) a.setAttribute('aria-current', 'page');

class SignedOut extends Error { constructor(readonly open = true) { super('Sign in first.'); } }
async function api<T = object>(method: string, path: string, body?: object): Promise<T> {
  const r = await fetch(`/api/${path}`, { method, ...body && { body: JSON.stringify(body), headers: { 'content-type': 'application/json' } } });
  if (r.status === 401) throw new SignedOut(((await r.json().catch(() => ({}))) as { open?: boolean }).open);
  const answer = await r.json().catch(() => ({ error: 'That did not work. Try again in a minute.' })) as T & { error?: string };
  if (answer.error) throw new Error(answer.error);
  return answer;
}

type Child = Node | string | false | null | undefined;
/** An element: h('p.note', { id: 'x', onclick }, 'text', child). Text is always text. */
function h<T extends HTMLElement = HTMLElement>(name: string, props: object = {}, ...children: Child[]): T {
  const [tag, ...classes] = name.split('.'), e = document.createElement(tag) as T;
  if (classes.length) e.className = classes.join(' ');
  for (const [k, v] of Object.entries(props)) if (k.includes('-') || k === 'for') e.setAttribute(k, v as string); else (e as unknown as Record<string, unknown>)[k] = v;
  e.append(...children.filter((c): c is Node | string => !!c));
  return e;
}
const show = (...children: Child[]) => app.replaceChildren(...children.filter((c): c is Node | string => !!c));
/** What a model asked for, with invisible and direction-changing characters written out, so it can't look like something else. */
const visible = (text: string) => text.replace(/[\u0000-\u0008\u000b-\u001f\u007f-\u009f\u00ad\u034f\u061c\u115f\u1160\u17b4\u17b5\u180b-\u180f\u200b-\u200f\u2028-\u202e\u2060-\u206f\u3164\ufe00-\ufe0f\ufeff\uffa0\ufff0-\uffff]|\udb40[\udc00-\udfff]/g, c => [...Array(c.length)].map((_, i) => `\\u${c.charCodeAt(i).toString(16).padStart(4, '0')}`).join(''));
const lines = (text: string) => text.split(/[\s,]+/).filter(Boolean);

let fields = 0;
function field(label: string, input: HTMLElement, note?: Child) {
  input.id ||= `f${++fields}`;
  return h('div.field', {}, h('label', { for: input.id }, label), input, note && h('p.note', {}, note));
}
/** A form that says what went wrong in place, and can't be sent twice. */
function form(title: string, send: string, act: () => Promise<unknown>, cancel: (() => void) | null, ...children: Child[]) {
  const error = h('p.error', { role: 'alert' }), button = h<HTMLButtonElement>('button', { type: 'submit' }, send);
  return h('form.card', {
    onsubmit: async (e: Event) => {
      e.preventDefault();
      button.disabled = true; error.textContent = '';
      try { await act(); } catch (x) { if (x instanceof SignedOut) signedOut(); else error.textContent = (x as Error).message; }
      button.disabled = false;
    },
  }, h('h2', {}, title), ...children, error, h('div.row', {}, button, cancel && h('button.plain', { type: 'button', onclick: cancel }, 'Cancel')));
}
/** Two clicks rather than a dialog. */
function remove(label: string, act: () => Promise<unknown>) {
  const b = h<HTMLButtonElement>('button.danger', { type: 'button' }, label);
  let sure = false;
  b.onclick = async () => {
    if (!sure) { sure = true; b.textContent = 'Click again to delete for good'; setTimeout(() => { sure = false; b.textContent = label; }, 4000); return; }
    b.disabled = true;
    try { await act(); } catch (e) { b.disabled = false; b.textContent = (e as Error).message; }
  };
  return b;
}

let me: Me;
/** Bumped whenever the view changes, so an answer that comes late doesn't draw over the new one. */
let view = 0;

function signedOut(open = true) {
  view++;
  document.getElementById('who')!.replaceChildren();
  if (!open) { show(h('p', {}, 'Accounts open soon. Until then, ', h('a', { href: '/new' }, 'a new machine'), ' needs no sign-in.')); return; }
  show(h('p', {}, h('a.button', { href: `/auth/login?to=/${page}/` }, 'Sign in with GitHub')),
    h('p.note', {}, 'GitHub only tells us your user name and number. We ask for no access to your code, and keep no GitHub token. ', h('a', { href: '/docs/accounts/' }, 'What we store, and how safe it is')));
}

async function load() {
  const mine = ++view;
  try { me = await api<Me>('GET', 'me'); } catch (e) {
    if (e instanceof SignedOut) signedOut(e.open); else show(h('p.error', {}, (e as Error).message));
    return;
  }
  if (mine !== view) return;
  document.getElementById('who')!.replaceChildren(h('span.name', {}, me.login),
    h('form', { method: 'post', action: '/api/logout' }, h('button', { type: 'submit' }, 'Sign out')));
  const id = location.hash.slice(1);
  if (page === 'shared') shared();
  else if (page === 'machines') { const m = me.machines.find(x => x.id === id); if (m) await openMachine(m); else machines(); }
  else { const a = me.agents.find(x => x.id === id); if (a) await openAgent(a); else agents(); }
}
const home = () => { if (location.hash) location.hash = ''; else void load(); };
addEventListener('hashchange', () => void load());

// ---- machines ----
const siteText = (m: Machine) => m.sites.length ? `${m.sites.join(', ')}${m.write ? '' : ' (read only)'}` : 'No internet access';

function machines() {
  show(h('div.head', {}, h('h2', {}, `${me.machines.length} of ${me.max.machines} machines`), h('button', { type: 'button', onclick: () => editMachine() }, 'New machine')),
    me.machines.length ? h('ul.list', {}, ...me.machines.map(m => h('li', {}, h('div', {}, h('a', { href: `#${m.id}` }, m.name), h('p', {}, siteText(m)))))) : h('p.note', {}, 'None yet. A machine keeps its files until you delete it, or until 60 days pass without a command.'),
    h('p.note', {}, `Today: ${me.today.commands} of ${me.max.commands} commands, ${me.today.web} of ${me.max.web} web requests.`));
}

const base64 = async (file: File) => {
  const bytes = new Uint8Array(await file.arrayBuffer());
  let s = '';
  for (let i = 0; i < bytes.length; i += 32768) s += String.fromCharCode(...bytes.subarray(i, i + 32768));
  return btoa(s);
};

function editMachine(m?: Machine) {
  view++;
  const name = h<HTMLInputElement>('input', { value: m?.name ?? '', maxLength: 60, required: true });
  const sites = h<HTMLTextAreaElement>('textarea.mono', { value: m?.sites.join('\n') ?? '', placeholder: 'api.github.com\n*.wikipedia.org', spellcheck: false });
  const write = h<HTMLInputElement>('input', { type: 'checkbox', checked: m?.write ?? false });
  const files = h<HTMLInputElement>('input', { type: 'file', multiple: true }), setup = h<HTMLTextAreaElement>('textarea.mono', { placeholder: 'git init notes\ncurl -sO https://raw.githubusercontent.com/...', spellcheck: false });
  const settings = () => ({ name: name.value, sites: lines(sites.value), write: write.checked });
  show(form(m ? `Settings for ${m.name}` : 'New machine', m ? 'Save' : 'Create', async () => {
    if (m) { await api('PUT', `machines/${m.id}`, settings()); await load(); return; }
    const picked = [...files.files!];
    if (picked.reduce((n, f) => n + f.size, 0) > 4 << 20) throw new Error('The files are over 4 MB together.');
    const made = await api<{ id: string; setup: { output?: string; exitCode?: number; error?: string } | null }>('POST', 'machines', { ...settings(), setup: setup.value, files: await Promise.all(picked.map(async f => ({ path: f.name, data: await base64(f) }))) });
    if (made.setup) setupSaid.set(made.id, made.setup.error ?? `${made.setup.output ?? ''}${made.setup.exitCode ? `[exit code ${made.setup.exitCode}]` : ''}`);
    location.hash = made.id;
  }, () => void load(),
  field('Name', name),
  field('Sites it may reach', sites, 'One on each line. *.example.com means everything under example.com, but not example.com itself. Leave it empty for no internet access.'),
  h('div.field', {}, h('label.check', {}, write, 'It may also send data to these sites (POST, PUT, PATCH, DELETE)')),
  !m && field('Files to start with', files, 'Up to 4 MB together. They go in the home folder.'),
  !m && field('Commands to run first', setup, 'Optional. They run once, and can download from the sites above.')));
  name.focus();
}
const setupSaid = new Map<string, string>();

async function openMachine(m: Machine) {
  const status = h('span', { role: 'status' }, 'Starting…'), log = h('div', { role: 'log', 'aria-live': 'polite', 'aria-label': 'Terminal output' });
  const root = h('div.window', {}, h('div.bar', {}, status), h('section.term', { 'aria-label': 'Terminal', 'data-busy': 'true' }, log,
    h('form.line', {}, h('label.prompt', { for: 'cmd' }, 'agent@topwater:~$'), h('textarea', { id: 'cmd', rows: 1, spellcheck: false, autocapitalize: 'off', 'aria-label': 'Command' }))));
  show(h('div.head', {}, h('h2', {}, m.name), h('div.row', {}, h('button.plain', { type: 'button', onclick: home }, 'All machines'), h('button.plain', { type: 'button', onclick: () => editMachine(m) }, 'Settings'),
    remove('Delete', async () => { await api('DELETE', `machines/${m.id}`); home(); }))), root, saveFile(m));
  const session = {
    user: 'agent', hostname: 'topwater', home: '/home/agent', cwd: '/home/agent',
    async run(command: string): Promise<RunResult> {
      const r = await api<{ output: string; exitCode: number; cwd: string }>('POST', `machines/${m.id}/run`, { command });
      session.cwd = r.cwd;
      return { stdout: r.output && !r.output.endsWith('\n') ? r.output + '\n' : r.output, stderr: '', exitCode: r.exitCode };
    },
  };
  const ui = terminal(session, root);
  try {
    session.cwd = (await api<{ cwd: string }>('GET', `machines/${m.id}`)).cwd;
    status.textContent = siteText(m);
    const said = setupSaid.get(m.id);
    if (said !== undefined) { setupSaid.delete(m.id); ui.line(`The first commands said:\n${said || '(nothing)'}`, 'dim'); }
    const names = me.records.map(r => `$${r.name}`);
    if (names.length) ui.line(`Set from Shared: ${names.join(', ')}`, 'dim');
    ui.refreshPrompt(); ui.setBusy(false); ui.input.focus();
  } catch (e) { status.textContent = 'Not available'; ui.line((e as Error).message, 'err'); }
}

function saveFile(m: Machine) {
  const path = h<HTMLInputElement>('input.mono', { placeholder: 'report.docx', 'aria-label': 'File to download, from the home folder' }), error = h('p.error', { role: 'alert' });
  return h('form', {
    onsubmit: async (e: Event) => {
      e.preventDefault(); error.textContent = '';
      const r = await fetch(`/api/machines/${m.id}/files/${path.value.trim().replace(/^~\//, '').split('/').map(encodeURIComponent).join('/')}`);
      if (!r.ok) { error.textContent = ((await r.json().catch(() => ({}))) as { error?: string }).error ?? 'That did not work.'; return; }
      const a = h<HTMLAnchorElement>('a', { href: URL.createObjectURL(await r.blob()), download: path.value.split('/').pop() });
      a.click(); setTimeout(() => URL.revokeObjectURL(a.href), 10_000);
    },
  }, h('h2', {}, 'Download a file'), h('div.say', {}, path, h('button.plain', { type: 'submit' }, 'Download')), error);
}

// ---- agents ----
const machineName = (a: Agent) => me.machines.find(m => m.id === a.machine)?.name;

function agents() {
  show(h('div.head', {}, h('h2', {}, `${me.agents.length} of ${me.max.agents} agents`), h('button', { type: 'button', onclick: () => editAgent() }, 'New agent')),
    me.agents.length ? h('ul.list', {}, ...me.agents.map(a => h('li', {}, h('div', {}, h('a', { href: `#${a.id}` }, a.name),
      h('p', {}, [machineName(a) ? `on ${machineName(a)}` : 'no machine', me.models.find(x => x.id === a.model)?.name, a.mcp.length && `${a.mcp.length} MCP`].filter(Boolean).join(' · ')))))) : h('p.note', {}, 'None yet.'),
    h('p.note', {}, `You have used ${Math.round(me.today.neurons / me.max.neurons * 100)}% of your free model use for today. It starts again at midnight UTC.`));
}

const RULES_EXAMPLE = `tools:
  total_for:
    description: The total catch of one lake, in kg
    input: { lake: string }
    run: awk -F, -v l="$lake" '$1==l {s+=$3} END {print s+0}' catch.csv

before_tool:
  - { match: bash, check: '! grep -qw rm <<< "$COMMAND"' }

before_finish:
  - check: test -s report.docx
    otherwise: report.docx is missing. Make it.`;

function editAgent(a?: Agent) {
  view++;
  const name = h<HTMLInputElement>('input', { value: a?.name ?? '', maxLength: 60, required: true });
  const instructions = h<HTMLTextAreaElement>('textarea', { value: a?.instructions ?? '', maxLength: 8000, placeholder: 'What it is for, and how you like things done' });
  const option = (value: string, text: string, selected: boolean) => h('option', { value, selected }, text);
  const model = h<HTMLSelectElement>('select', {}, ...me.models.map(m => option(m.id, `${m.name}, ${m.note}`, m.id === a?.model)));
  const machine = h<HTMLSelectElement>('select', {}, option('', 'None', !a?.machine), ...me.machines.map(m => option(m.id, m.name, a ? m.id === a.machine : me.machines[0] === m)));
  const rules = h<HTMLTextAreaElement>('textarea.mono.tall', { value: a?.rules ?? '', maxLength: 20_000, spellcheck: false, placeholder: RULES_EXAMPLE });
  const servers = h('div'), secrets = me.records.filter(r => r.secret);
  const addServer = (s?: Server) => {
    const row = h('div.server', {}, h('input', { value: s?.name ?? '', placeholder: 'my-notes', 'aria-label': 'MCP server name', maxLength: 30 }), h('input', { value: s?.url ?? '', placeholder: 'https://example.com/mcp', 'aria-label': 'MCP server address', type: 'url' }),
      h('select', { 'aria-label': 'Secret to sign in with' }, option('', 'No sign-in', !s?.secret), ...secrets.map(r => option(r.name, r.name, r.name === s?.secret))), h('button.plain', { type: 'button', onclick: () => row.remove() }, 'Remove'));
    servers.append(row);
  };
  a?.mcp.forEach(addServer);
  show(form(a ? `Settings for ${a.name}` : 'New agent', a ? 'Save' : 'Create', async () => {
    const mcp = [...servers.children].map(row => { const [n, u, s] = [...row.querySelectorAll<HTMLInputElement | HTMLSelectElement>('input, select')].map(x => x.value.trim()); return { name: n, url: u, secret: s || null }; });
    const settings = { name: name.value, instructions: instructions.value, model: model.value, machine: machine.value || null, mcp, rules: rules.value };
    if (a) { await api('PUT', `agents/${a.id}`, settings); await load(); } else location.hash = (await api<{ id: string }>('POST', 'agents', settings)).id;
  }, () => void load(),
  field('Name', name), field('Instructions', instructions),
  field('Model', model, 'Both run on Cloudflare and are free, up to a daily amount.'),
  field('Machine', machine, me.machines.length ? 'Where its files are and its commands run. Agents can share one.' : h('span', {}, 'You have none yet. ', h('a', { href: '/machines/' }, 'Create a machine'), ' first if it should work with files or the web.')),
  h('fieldset', {}, h('legend', {}, 'MCP servers'), servers, h('button.plain', { type: 'button', onclick: () => addServer() }, 'Add a server'),
    h('p.note', {}, 'Remote servers (Streamable HTTP). A secret from ', h('a', { href: '/shared/' }, 'Shared'), ' is sent as "Authorization: Bearer …". The agent can use every tool a server has, so add only ones you trust.')),
  field('Tools and rules', rules, h('span', {}, 'Optional, in YAML: tools written in bash, what a person has to allow, and checks that have to pass before the agent can say it is done. ', h('a', { href: '/docs/agents/' }, 'How to write them')))));
  name.focus();
}

async function openAgent(a: Agent) {
  const mine = view, talk = h('div.talk', { role: 'log', 'aria-label': 'Conversation' }), status = h('p.note', { role: 'status' });
  const input = h<HTMLTextAreaElement>('textarea', { rows: 1, 'aria-label': `Message for ${a.name}`, placeholder: 'What should it do?', maxLength: 20_000 });
  const send = h<HTMLButtonElement>('button', { type: 'submit' }, 'Send'), stop = h<HTMLButtonElement>('button.plain', { type: 'button' }, 'Stop'), question = h('section.card', { hidden: true, 'aria-live': 'assertive' });
  const fail = (e: unknown) => { if (e instanceof SignedOut) signedOut(); else status.textContent = (e as Error).message; };
  let drawn = '', polling = false;
  async function refresh() {
    if (polling) return;
    polling = true;
    try {
      for (;;) {
        const t = await api<Talk>('GET', `agents/${a.id}`);
        if (mine !== view) return;
        draw(t);
        if (t.status !== 'working') break;
        await new Promise(f => setTimeout(f, 1500));
        if (mine !== view) return;
      }
    } catch (e) { fail(e); } finally { polling = false; }
  }
  const decide = (call: Call, yes: boolean) => async (e: Event) => {
    for (const b of (e.target as HTMLElement).parentElement!.querySelectorAll('button')) b.disabled = true;
    try { await api('POST', `agents/${a.id}/decide`, { call: call.id, yes }); } catch (x) { fail(x); }
    void refresh();
  };
  let asked = '';
  function draw(t: Talk) {
    const working = t.status === 'working', call = t.waiting;
    send.hidden = working || !!call; stop.hidden = !working && !call;
    if ((call?.id ?? '') !== asked) {
      asked = call?.id ?? '';
      question.replaceChildren(...call ? [h('h2', {}, `Allow ${call.name}?`), h('pre', {}, visible(call.name === 'bash' ? command(call.input) : pretty(call.input))),
        h('div.row', {}, h('button', { type: 'button', onclick: decide(call, true) }, 'Allow once'), h('button.plain', { type: 'button', onclick: decide(call, false) }, 'Refuse'))] : []);
    }
    question.hidden = !call;
    status.textContent = working ? `Working, step ${Math.max(1, t.steps)}…` : call ? 'Waiting for you.' : t.reason;
    status.className = t.status === 'failed' ? 'error' : 'note';
    const now = JSON.stringify(t.log);
    if (now === drawn) return; // keeps what is open open
    drawn = now;
    const results = new Map(t.log.filter(m => m.role === 'tool').map(m => [m.call, m.text])), open = new Set([...talk.querySelectorAll('details')].flatMap((d, i) => d.open ? [i] : []));
    let used = 0;
    talk.replaceChildren(...t.log.flatMap(m => {
      if (m.role === 'user') return [m.from ? h('details', { open: open.has(used++) }, h('summary', {}, m.from === 'check' ? `Not done yet: ${m.text}` : 'Older messages were left out'), h('pre', {}, m.text)) : h('div.person', {}, h('p.text', {}, m.text))];
      if (m.role === 'tool') return [];
      return [...m.text ? [h('p.text', {}, m.text)] : [], ...(m.calls ?? []).map(c => {
        const i = used++;
        return h('details', { open: open.has(i) }, h('summary', {}, c.name === 'bash' ? `$ ${command(c.input)}` : `${c.name} ${c.input}`), h('pre', {}, (c.name === 'bash' ? `$ ${command(c.input)}\n` : `${c.input}\n\n`) + (results.get(c.id) ?? '')));
      })];
    }));
    if (!t.log.length) talk.append(h('p.note', {}, 'Nothing yet. Give it a job below.'));
  }
  const say = h<HTMLFormElement>('form.say', {
    onsubmit: async (e: Event) => {
      e.preventDefault();
      const text = input.value.trim();
      if (!text || send.hidden) return;
      send.disabled = true;
      try { await api('POST', `agents/${a.id}/send`, { text }); input.value = ''; await Promise.race([refresh(), new Promise(f => setTimeout(f, 500))]); } catch (x) { fail(x); }
      send.disabled = false;
    },
  }, input, send, stop);
  input.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); say.requestSubmit(); } });
  stop.onclick = () => { api('POST', `agents/${a.id}/stop`).then(refresh).catch(fail); };
  show(h('div.head', {}, h('h2', {}, a.name), h('div.row', {}, h('button.plain', { type: 'button', onclick: home }, 'All agents'),
    a.machine && machineName(a) && h('button.plain', { type: 'button', onclick: () => { location.href = `/machines/#${a.machine}`; } }, 'Open its machine'),
    h('button.plain', { type: 'button', onclick: () => api('POST', `agents/${a.id}/clear`).then(refresh).catch(fail) }, 'Clear'),
    h('button.plain', { type: 'button', onclick: () => editAgent(a) }, 'Settings'), remove('Delete', async () => { await api('DELETE', `agents/${a.id}`); home(); }))), talk, question, status, say);
  await refresh();
  if (mine === view) input.focus();
}
function pretty(input: string): string { try { return JSON.stringify(JSON.parse(input), null, 2); } catch { return input; } }
function command(input: string): string {
  try { let v: unknown = input; for (let i = 0; i < 2 && typeof v === 'string'; i++) v = JSON.parse(v); return String((v as { command?: unknown }).command ?? input); } catch { return input; }
}

// ---- secrets and variables ----
function shared() {
  show(h('div.head', {}, h('h2', {}, 'Secrets and variables'), h('button', { type: 'button', onclick: () => editRecord() }, 'Add')),
    me.records.length ? h('ul.list', {}, ...me.records.map(r => h('li', {}, h('div', {}, h('code', {}, `$${r.name}`), h('p', {}, r.secret ? `Secret, for ${r.hosts.includes('*') ? 'every site a machine may reach' : r.hosts.join(', ')}` : 'Variable')),
      h('button.plain', { type: 'button', onclick: () => editRecord(r) }, 'Change'), remove('Delete', async () => { await api('DELETE', `records/${r.name}`); await load(); })))) : h('p.note', {}, 'None yet.'),
    h('h2', {}, 'How a secret is used'),
    h('p', {}, 'Every machine and agent of yours has it as a variable, but with a stand-in in place of the value. Use it in a request header:'),
    h('pre', {}, h('code', {}, 'curl -H "Authorization: Bearer $GITHUB_TOKEN" https://api.github.com/user')),
    h('p', {}, 'The value goes in as the request leaves our server, and only to the sites you chose. If a site repeats it in an answer, we take it out, so the machine and the model work without ever seeing it. A site that sent it back in some other form could get past that, so choose only sites you trust with it.'),
    h('h2', {}, 'How it is kept'),
    h('ul', {}, h('li', {}, 'Encrypted (AES-256), with a separate key for each secret. The main key is kept apart from the data.'), h('li', {}, 'Never shown again, not even to you. To change one, type a new value.'),
      h('li', {}, 'Our server has to open it to use it, so this is not end-to-end encryption. Use a token with only the permissions the job needs, and one you can cancel.'),
      h('li', {}, 'A variable is kept the same way, but machines and agents can read it. Don\'t put a password in one.')),
    h('h2', {}, 'Your account'), h('p', {}, 'Deleting your account deletes your machines, agents, conversations, secrets and variables.'), remove('Delete my account', async () => { await api('DELETE', 'me'); location.href = '/'; }));
}

function editRecord(r?: Stored) {
  view++;
  const name = h<HTMLInputElement>('input.mono', { value: r?.name ?? '', placeholder: 'GITHUB_TOKEN', required: true, readOnly: !!r, maxLength: 64, spellcheck: false, autocomplete: 'off' });
  const kind = (secret: boolean, text: string) => h('label.check', {}, h('input', { type: 'radio', name: 'kind', value: String(secret), checked: (r?.secret ?? true) === secret, disabled: !!r, onchange: () => draw(secret) }), text);
  const value = h<HTMLInputElement>('input.mono', { autocomplete: 'off', spellcheck: false, required: !r, maxLength: 8192 });
  const hosts = h<HTMLTextAreaElement>('textarea.mono', { value: r?.hosts.join('\n') ?? '', placeholder: '*.github.com', spellcheck: false });
  const where = field('Sites it is for', hosts, 'One on each line. *.github.com means everything under github.com, but not github.com itself. A lone * means every site a machine may reach, which is riskier: any of them could keep it.');
  let secret = r?.secret ?? true;
  const draw = (s: boolean) => { secret = s; where.hidden = !s; value.type = s ? 'password' : 'text'; };
  draw(secret);
  show(form(r ? `Change ${r.name}` : 'New secret or variable', 'Save', async () => {
    await api('PUT', `records/${encodeURIComponent(name.value.trim())}`, { secret, hosts: secret ? lines(hosts.value) : [], ...value.value && { value: value.value } });
    value.value = '';
    await load();
  }, () => void load(),
  field('Name', name), h('fieldset', {}, h('legend', {}, 'Kind'), kind(true, 'Secret: machines and agents can use it, but not see it'), kind(false, 'Variable: machines and agents can read it')),
  field('Value', value, r && 'Leave it empty to keep the value it has.'), where));
  (r ? value : name).focus();
}

void load();
