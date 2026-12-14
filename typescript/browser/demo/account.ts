// tpwtr.com/agents, /machines, /tools and /shared: one script for the four, over the API in cloud/src/api.js. The list, the
// conversation or the terminal is the page; every form slides in over it. What a machine, an agent or a web page said is
// only ever shown as text.
import type { RunResult } from '../session.js';
import { save, terminal } from './terminal.js';

interface Machine { id: string; name: string; sites: string[]; write: boolean }
interface Agent { id: string; name: string; instructions: string; model: string; machine: string | null; tools: string[]; rules: string }
type InputType = 'string' | 'integer' | 'number' | 'boolean';
interface Command { kind: 'bash'; id: string; name: string; ask: boolean; description: string; input: Record<string, { type: InputType; description?: string; optional?: boolean }>; run: string; sites: string[]; write: boolean; undo: boolean }
interface Server { kind: 'mcp'; id: string; name: string; ask: boolean; url: string; secret: string | null }
type Tool = Command | Server;
/** Works `everywhere`, or on these machines (for all that runs there) and for these agents (their calls alone). */
interface Stored { name: string; secret: boolean; hosts: string[]; changed: number; everywhere: boolean; machines: string[]; agents: string[] }
interface Me {
  login: string; machines: Machine[]; agents: Agent[]; tools: Tool[]; records: Stored[]; models: { id: string; name: string; note: string }[];
  today: { commands: number; web: number; neurons: number }; max: { machines: number; agents: number; tools: number; records: number; commands: number; web: number; neurons: number };
}
interface Call { id: string; name: string; input: string }
interface Talk { status: 'idle' | 'working' | 'waiting' | 'done' | 'stopped' | 'failed'; reason: string; steps: number; waiting: Call | null; log: { role: 'user' | 'assistant' | 'tool'; text: string; from?: 'check' | 'engine'; call?: string; calls?: Call[] }[] }

const PAGES = {
  agents: ['Agents', 'An agent does jobs for you with a free model, a machine to work on and the tools you give it.'],
  machines: ['Machines', 'Simulated Linux machines that keep their files. You and your agents use the same ones.'],
  tools: ['Tools', 'What agents can use besides their machine: commands you write, and MCP servers.'],
  shared: ['Secrets', 'Saved once, encrypted, and attached to the machines and agents that need them.'],
} as const;
type Page = keyof typeof PAGES;
const pageOf = (path: string) => path.split('/')[1] as Page;
const app = document.getElementById('app')!, rail = document.querySelector('.rail')!;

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
const button = (label: string, onclick: (e: Event) => void, kind = '') => h<HTMLButtonElement>(`button${kind}`, { type: 'button', onclick }, label);
const option = (value: string, text: string, selected: boolean) => h('option', { value, selected }, text);

/** Draws the page. `work`: it fills the window and scrolls inside, as a conversation does. */
function show(title: string, lead: Child, actions: Child[], work: boolean, ...children: Child[]) {
  document.querySelector('h1')!.textContent = title;
  document.querySelector('.lead')!.replaceChildren(...lead ? [lead] : []);
  document.getElementById('actions')!.replaceChildren(...actions.filter((c): c is Node => !!c));
  document.title = `${title} - Topwater`;
  document.body.classList.toggle('work', work);
  app.replaceChildren(...children.filter((c): c is Node | string => !!c));
}
/** What a model asked for, with invisible and direction-changing characters written out, so it can't look like something else. */
const visible = (text: string) => text.replace(/[\u0000-\u0008\u000b-\u001f\u007f-\u009f\u00ad\u034f\u061c\u115f\u1160\u17b4\u17b5\u180b-\u180f\u200b-\u200f\u2028-\u202e\u2060-\u206f\u3164\ufe00-\ufe0f\ufeff\uffa0\ufff0-\uffff]|\udb40[\udc00-\udfff]/g, c => [...Array(c.length)].map((_, i) => `\\u${c.charCodeAt(i).toString(16).padStart(4, '0')}`).join(''));
const lines = (text: string) => text.split(/[\s,]+/).filter(Boolean);

let fields = 0;
function field(label: string, input: HTMLElement, note?: Child, control: HTMLElement = input) {
  control.id ||= `f${++fields}`;
  return h('div.field', {}, h('label', { for: control.id }, label), input, note && h('p.note', {}, note));
}
const tick = (input: HTMLElement, label: string, note?: string | false) => h('label.check', {}, input, h('span', {}, label, note && h('small', {}, note)));

/** Slides in from the right. Returns how to close it. `leave` can refuse. */
function panel(title: string, inside: (close: () => void) => HTMLElement, leave = () => true) {
  const d = h<HTMLDialogElement>('dialog.sheet', { 'aria-label': title }), close = () => d.close(), ask = () => { if (leave()) close(); };
  const box = inside(ask);
  box.prepend(h('div.title', {}, h('h2', {}, title), h('button.plain', { type: 'button', onclick: ask, 'aria-label': 'Close' }, '×')));
  d.append(box);
  d.addEventListener('cancel', e => { if (e.target === d) { e.preventDefault(); ask(); } }); // a file picker's comes by here too
  // a press outside closes it; one that only ends outside, as when selecting text, doesn't
  d.addEventListener('pointerdown', e => { if (e.target === d) ask(); });
  d.addEventListener('close', () => d.remove());
  document.body.append(d);
  d.showModal();
  return close;
}
/** A form in a panel. It says what went wrong in place, can't be sent twice, and isn't lost by a stray click. */
function sheet(title: string, send: string, act: () => Promise<unknown>, remove: HTMLElement | null, ...children: Child[]) {
  const error = h('p.error', { role: 'alert' }), go = h<HTMLButtonElement>('button', { type: 'submit' }, send);
  let changed = false, warned = false;
  const close = panel(title, leave => h('form', {
    oninput: () => { changed = true; warned = false; },
    onsubmit: async (e: Event) => {
      e.preventDefault();
      go.disabled = true; error.textContent = '';
      try { await act(); close(); } catch (x) { if (x instanceof SignedOut) signedOut(); else error.textContent = (x as Error).message; }
      go.disabled = false;
    },
  }, h('div.body', {}, ...children), h('div.end', {}, error, go, button('Cancel', leave, '.plain'), remove)), () => {
    if (!changed || warned) return true;
    warned = true; error.textContent = 'This is not saved. Close it again to leave it.';
    return false;
  });
}
/** Two clicks rather than a dialog. */
function remove(label: string, act: () => Promise<unknown>) {
  let sure = false;
  const b = button(label, async () => {
    if (!sure) { sure = true; b.textContent = 'Click again to delete'; setTimeout(() => { sure = false; b.textContent = label; }, 4000); return; }
    b.disabled = true;
    try { await act(); } catch (e) { b.disabled = false; b.textContent = (e as Error).message; }
  }, '.danger');
  return b;
}
const closeAll = () => document.querySelectorAll<HTMLDialogElement>('dialog[open]').forEach(d => d.close());
/** What deleting something does next: no form for it stays open, and a page of its own gives way to the list. */
const gone = (path: string, to?: Page) => async () => { await api('DELETE', path); closeAll(); if (to) visit(`/${to}/`); else await load(); };

let me: Me;
/** Bumped whenever the view changes, so an answer that comes late doesn't draw over the new one. */
let view = 0;

function mark() { for (const a of rail.querySelectorAll('.menu-main a')) if (a.getAttribute('href') === `/${pageOf(location.pathname)}/`) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current'); }
function signedOut(open = true) {
  const page = pageOf(location.pathname), [title, lead] = PAGES[page];
  view++; closeAll();
  for (const e of [document.getElementById('who')!, document.getElementById('use')!, ...rail.querySelectorAll('.count')]) e.replaceChildren();
  show(title, lead, [], false, h('div.empty', {}, ...open ? [
    h('h2', {}, 'Sign in to start'), h('p', {}, 'GitHub only tells us your user name and number. We ask for no access to your code, and keep no GitHub token.'),
    h('a.button', { href: `/auth/login?to=/${page}/` }, 'Sign in with GitHub'), h('p', {}, h('a', { href: '/docs/accounts/' }, 'What we store, and how safe it is')),
  ] : [h('h2', {}, 'Accounts open soon'), h('p', {}, 'Until then, ', h('a', { href: '/new' }, 'a new machine'), ' needs no sign-in.')]));
}

/** Asks the server again what there is. */
async function refresh() {
  me = await api<Me>('GET', 'me');
  for (const c of rail.querySelectorAll<HTMLElement>('.count')) c.textContent = String(me[c.dataset.count as 'agents'].length || '');
  const used = Math.round(me.today.neurons / me.max.neurons * 100);
  document.getElementById('use')!.replaceChildren(h('div', {}, h('span', {}, 'Free model today'), h('span', {}, `${used}%`)), h('progress', { max: 100, value: used, 'aria-label': 'Free model used today' }));
  document.getElementById('who')!.replaceChildren(button(me.login, accountPanel));
}
async function load() {
  const mine = ++view;
  mark();
  try { await refresh(); } catch (e) {
    if (mine !== view) return;
    if (e instanceof SignedOut) signedOut(e.open); else app.replaceChildren(h('p.error', {}, (e as Error).message));
    return;
  }
  if (mine !== view) return;
  const id = location.hash.slice(1).split('/')[0], page = pageOf(location.pathname);
  const machine = page === 'machines' && me.machines.find(x => x.id === id), agent = page === 'agents' && me.agents.find(x => x.id === id);
  if (machine) await openMachine(machine); else if (agent) await openAgent(agent); else ({ agents, machines, tools, shared })[page]();
}
/** To another of the four pages without loading it anew. */
function visit(to: string) { closeAll(); history.pushState(null, '', to); void load(); }
addEventListener('popstate', () => { closeAll(); void load(); });
document.addEventListener('click', e => {
  const a = (e.target as Element).closest?.('a');
  if (!a || a.origin !== location.origin || !Object.hasOwn(PAGES, pageOf(a.pathname)) || e.button || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
  e.preventDefault(); visit(a.pathname + a.hash);
});

function list(kind: Page, count: number, max: number, add: string, make: () => void, rows: HTMLElement[], none: Child[], ...more: Child[]) {
  const [title, lead] = PAGES[kind];
  show(title, lead, count ? [count >= max ? h('span.note', {}, `${count} of ${max}`) : null, button(add, make)] : [], false,
    count ? h('ul.list', {}, ...rows) : h('div.empty', {}, ...none, button(add, make)), ...more);
}
/** A row that opens `to`, a page or a form. */
const row = (name: string, to: string | (() => void), about: string, ...more: Child[]) => h('li', {}, h('div', {},
  typeof to === 'string' ? h('a.open', { href: to }, name) : h('button.open.mono', { type: 'button', onclick: to }, name), h('p', {}, about)), ...more);
const many = (n: number, what: string) => `${n} ${what}${n === 1 ? '' : 's'}`;

function accountPanel() {
  const { today, max } = me;
  panel(me.login, () => h('div', {}, h('div.body', {},
    h('h2', {}, 'Used today'), h('p', {}, `${today.commands} of ${max.commands} commands, ${today.web} of ${max.web} web requests and ${Math.round(today.neurons / max.neurons * 100)}% of your share of the free models. It starts again at midnight UTC.`),
    h('p', {}, h('a', { href: '/docs/accounts/', target: '_blank' }, 'What we store, and how safe it is')),
    h('form', { method: 'post', action: '/api/logout' }, h('button.plain', { type: 'submit' }, 'Sign out')),
    h('div.about', {}, h('h2', {}, 'Delete the account'), h('p', {}, 'This deletes your machines, agents, conversations, tools, secrets and variables.'), remove('Delete my account', async () => { await api('DELETE', 'me'); location.href = '/'; })))));
}

// ---- machines ----
const siteText = (m: { sites: string[]; write: boolean }) => m.sites.length ? `${m.sites.join(', ')}${m.write ? '' : ' (read only)'}` : 'No internet access';

function machines() {
  list('machines', me.machines.length, me.max.machines, 'New machine', () => editMachine(), me.machines.map(m => row(m.name, `/machines/#${m.id}`, siteText(m), button('Settings', () => editMachine(m), '.plain'))),
    [h('h2', {}, 'No machines yet'), h('p', {}, 'A machine starts with the files you give it and reaches only the sites you allow. It keeps its files until you delete it, or until 60 days pass without a command.')]);
}

const base64 = async (file: File) => {
  const bytes = new Uint8Array(await file.arrayBuffer());
  let s = '';
  for (let i = 0; i < bytes.length; i += 32768) s += String.fromCharCode(...bytes.subarray(i, i + 32768));
  return btoa(s);
};

/** The secrets and variables to attach to a machine or an agent, as a list to tick. */
function secretPicker(kind: 'machines' | 'agents', id?: string) {
  const on = new Set(me.records.filter(r => id && r[kind].includes(id)).map(r => r.name)), pick = h('div.pick');
  const draw = () => pick.replaceChildren(...me.records.map(r => tick(h('input', { type: 'checkbox', checked: r.everywhere || on.has(r.name), disabled: r.everywhere, onchange: (e: Event) => { if ((e.target as HTMLInputElement).checked) on.add(r.name); else on.delete(r.name); } }),
    r.name, `${recordText(r)}${r.everywhere ? ' · works everywhere' : ''}`)));
  draw();
  return { names: () => [...on], element: h('fieldset', {}, h('legend', {}, 'Secrets and variables'), pick, button('New secret', () => editRecord(undefined, name => { on.add(name); draw(); }), '.plain'),
    h('p.note', {}, kind === 'machines' ? 'For everything that runs on this machine: your commands and every agent\'s.' : 'For this agent\'s calls only. It also has those of its machine. Agents that share a machine can change what runs there, so give one with an important secret a machine of its own.')) };
}

const SITES = 'One on each line. *.example.com means everything under example.com, but not example.com itself.';
/** What came out of a new machine's first commands, until its terminal shows it. */
const setupSaid = new Map<string, string>();

/** `made` gets a new one's id, when another form asked for it. */
function editMachine(m?: Machine, made?: (id: string) => void) {
  const name = h<HTMLInputElement>('input', { value: m?.name ?? '', maxLength: 60, required: true, autofocus: true });
  const sites = h<HTMLTextAreaElement>('textarea.mono', { value: m?.sites.join('\n') ?? '', placeholder: 'api.github.com\n*.wikipedia.org', spellcheck: false });
  const write = h<HTMLInputElement>('input', { type: 'checkbox', checked: m?.write ?? false });
  const files = h<HTMLInputElement>('input', { type: 'file', multiple: true }), setup = h<HTMLTextAreaElement>('textarea.mono', { placeholder: 'git init notes\ncurl -sO https://raw.githubusercontent.com/...', spellcheck: false });
  const secrets = secretPicker('machines', m?.id), settings = () => ({ name: name.value, sites: lines(sites.value), write: write.checked, secrets: secrets.names() });
  sheet(m ? `Settings for ${m.name}` : 'New machine', m ? 'Save' : 'Create', async () => {
    if (m) { await api('PUT', `machines/${m.id}`, settings()); await load(); return; }
    const picked = [...files.files!];
    if (picked.reduce((n, f) => n + f.size, 0) > 4 << 20) throw new Error('The files are over 4 MB together.');
    const { id, setup: said } = await api<{ id: string; setup: { output?: string; exitCode?: number; error?: string } | null }>('POST', 'machines', { ...settings(), setup: setup.value, files: await Promise.all(picked.map(async f => ({ path: f.name, data: await base64(f) }))) });
    if (said) setupSaid.set(id, said.error ?? `${said.output ?? ''}${said.exitCode ? `[exit code ${said.exitCode}]` : ''}`);
    if (made) { await refresh(); made(id); } else visit(`/machines/#${id}`);
  }, m ? remove('Delete', gone(`machines/${m.id}`, 'machines')) : null,
  field('Name', name),
  field('Sites it may reach', sites, `${SITES} Leave it empty for no internet access.`),
  h('div.field', {}, tick(write, 'It may also send data to these sites', 'POST, PUT, PATCH and DELETE. Without this it can only read.')),
  secrets.element,
  !m && field('Files to start with', files, 'Up to 4 MB together. They go in the home folder.'),
  !m && field('Commands to run first', setup, 'Optional. They run once, and can download from the sites above.'));
}

interface HomeFile { path: string; size: number; modified: number }
interface Beside { cwd: string; history: string[]; files: HomeFile[]; moreFiles: boolean }
const sizeText = (n: number) => n < 1000 ? `${n} B` : n < 1e6 ? `${(n / 1000).toFixed(1)} KB` : `${(n / 1e6).toFixed(1)} MB`;
function ago(when: number) {
  const minutes = Math.floor((Date.now() - when) / 60_000);
  return minutes < 1 ? 'just now' : minutes < 60 ? `${minutes} min ago` : minutes < 1440 ? `${Math.floor(minutes / 60)} h ago` : new Date(when).toLocaleDateString();
}

const covers = (pattern: string, site: string) => pattern === '*' || pattern === site || (pattern.startsWith('*.') && site.replace(/^\*/, '').endsWith(pattern.slice(1)));
/** The sites of a machine where a secret is put in. */
const usedAt = (m: Machine, r: Stored) => [...new Set(r.hosts.flatMap(host => m.sites.flatMap(site => covers(host, site) ? [site] : covers(site, host) ? [host] : [])))];

const recordText = (r: Stored) => r.secret ? `For ${r.hosts.includes('*') ? 'every site a machine may reach' : r.hosts.join(', ')}` : 'Variable, which can be read';
/** Where it works, in words. */
const placeText = (r: Stored) => r.everywhere ? 'Works everywhere' : [...me.machines.filter(m => r.machines.includes(m.id)), ...me.agents.filter(a => r.agents.includes(a.id))].map(x => x.name).join(', ') || 'Not attached to anything yet';
const recordRow = (r: Stored, about = `${recordText(r)} · ${placeText(r)}`) => row(r.name, () => editRecord(r), about, h('span.tag', {}, r.secret ? 'Secret' : 'Variable'));
const agentRow = (a: Agent) => row(a.name, `/agents/#${a.id}`, agentText(a), button('Settings', () => editAgent(a), '.plain'));

/** A machine's page: its terminal, files, history, secrets and agents, one at a time. The terminal goes on while another shows. */
async function openMachine(m: Machine) {
  const mine = view, log = h('div', { role: 'log', 'aria-live': 'polite', 'aria-label': 'Terminal output' });
  const root = h('div.window', {}, h('section.term', { 'aria-label': 'Terminal', 'data-busy': 'true' }, log,
    h('form.line', {}, h('label.prompt', { for: 'cmd' }, 'agent@topwater:~$'), h('textarea', { id: 'cmd', rows: 1, spellcheck: false, autocapitalize: 'off', 'aria-label': 'Command' }))));
  const files = h('div'), past = h('div'), users = me.agents.filter(a => a.machine === m.id);
  const here = me.records.filter(r => r.everywhere || r.machines.includes(m.id)), theirs = me.records.filter(r => !here.includes(r) && users.some(a => r.agents.includes(a.id)));
  const secretList = (records: Stored[], also: (r: Stored) => string) => h('ul.list', {}, ...records.map(r => { const at = usedAt(m, r); return recordRow(r, `${!r.secret ? 'Variable, which can be read' : at.length ? `Works at ${at.join(', ')}` : `No use yet: this machine can't reach ${r.hosts.join(', ')}`}${also(r)}`); }));
  const secrets = h('div', {}, h('div.bar', {}, h('p.note', {}, 'Anything that runs on this machine can use these: your commands and every agent\'s.'), button('Attach secrets', () => attachTo(m), '.plain')),
    here.length ? secretList(here, r => r.everywhere ? ' · attached everywhere' : '') : h('div.empty', {}, h('h2', {}, 'No secrets attached'), h('p', {}, 'Attach one, and calls from this machine can use it at the sites it is for, without seeing it.')),
    ...theirs.length ? [h('h2.more', {}, 'Only for an agent on this machine'), secretList(theirs, r => ` · only for ${users.filter(a => r.agents.includes(a.id)).map(a => a.name).join(', ')}`)] : []);
  const agentList = users.length ? h('ul.list', {}, ...users.map(agentRow)) : h('div.empty', {}, h('h2', {}, 'No agent uses this machine'), h('p', {}, 'Choose it in an agent\'s settings, and the agent works with the same files as you.'));

  const panes = { terminal: ['Terminal', root], files: ['Files', files], history: ['History', past], secrets: ['Secrets', secrets], agents: ['Agents', agentList] } as const;
  type Pane = keyof typeof panes;
  const names = Object.keys(panes) as Pane[], counts = { terminal: 0, files: 0, history: 0, secrets: here.length, agents: users.length };
  const tabs = names.map(name => h<HTMLButtonElement>('button', { type: 'button', id: `tab-${name}`, role: 'tab', 'aria-controls': `pane-${name}`, onclick: () => open(name) }, panes[name][0], h('span.count', {}, counts[name] ? String(counts[name]) : '')));
  function open(name: Pane) {
    for (const [i, n] of names.entries()) {
      tabs[i].setAttribute('aria-selected', String(n === name)); tabs[i].tabIndex = n === name ? 0 : -1;
      document.getElementById(`pane-${n}`)!.hidden = n !== name;
    }
    history.replaceState(null, '', `#${m.id}${name === 'terminal' ? '' : `/${name}`}`); // a reload or a link comes back to it
    if (name === 'terminal' && !document.querySelector('dialog[open]')) ui.input.focus();
  }
  const bar = h('div.tabs', { role: 'tablist', 'aria-label': m.name, onkeydown: (e: KeyboardEvent) => {
    const by = { ArrowRight: 1, ArrowLeft: -1 }[e.key], at = tabs.indexOf(document.activeElement as HTMLButtonElement);
    if (by && at >= 0) { const next = (at + by + names.length) % names.length; open(names[next]); tabs[next].focus(); }
  } }, ...tabs);
  show(m.name, siteText(m), [button('Refresh', () => { void look(); }, '.plain'), button('Settings', () => editMachine(m), '.plain')], true, bar,
    ...names.map(n => h('div.pane', { id: `pane-${n}`, role: 'tabpanel', 'aria-labelledby': `tab-${n}` }, panes[n][1])));

  /** The files as they were when the page opened, to tell what is new since. */
  let first: Map<string, HomeFile> | undefined, now: Beside = { cwd: '/home/agent', history: [], files: [], moreFiles: false }, folder = '';
  function drawFiles() {
    const folders = new Map<string, HomeFile[]>(), here: HomeFile[] = [];
    if (!now.files.some(f => f.path.startsWith(folder))) folder = '';
    for (const f of now.files) if (f.path.startsWith(folder)) {
      const rest = f.path.slice(folder.length), cut = rest.indexOf('/');
      if (cut < 0) here.push(f); else folders.set(rest.slice(0, cut), [...folders.get(rest.slice(0, cut)) ?? [], f]);
    }
    const go = (to: string) => () => { folder = to; drawFiles(); }, steps = folder.split('/').slice(0, -1);
    const cells = (name: HTMLElement, size: string, when: number) => h('tr', {}, h('td', {}, name), h('td', {}, size), h('td', {}, ago(when)));
    files.replaceChildren(
      h('nav.crumbs', { 'aria-label': 'Folder' }, button('Home', go('')), ...steps.flatMap((s, i) => [' / ', button(visible(s), go(`${steps.slice(0, i + 1).join('/')}/`))])),
      now.files.length ? h('table.files', {}, h('thead', {}, h('tr', {}, h('th', {}, 'Name'), h('th', {}, 'Size'), h('th', {}, 'Changed'))), h('tbody', {},
        ...[...folders].sort(([a], [b]) => a.localeCompare(b)).map(([name, inside]) => cells(button(`${visible(name)}/`, go(`${folder}${name}/`)), many(inside.length, 'file'), inside[0].modified)),
        ...here.map(f => {
          const was = first?.get(f.path), changed = !was ? 'New' : was.modified !== f.modified || was.size !== f.size ? 'Edited' : '';
          return cells(h('span', {}, button(visible(f.path.slice(folder.length)), () => openFile(m, f)), changed && h('span.tag', {}, changed)), sizeText(f.size), f.modified);
        }))) : h('div.empty', {}, h('h2', {}, 'No files yet'), h('p', {}, 'What you or an agent saves in the home folder is listed here.')),
      h('p.note', {}, now.moreFiles ? 'There are more files than are listed. These are the newest. ' : '', 'Hidden files are not listed: use ls -A in the terminal.'));
  }
  function draw(next: Beside) {
    now = next; session.cwd = now.cwd;
    first ??= new Map(now.files.map(f => [f.path, f]));
    tabs[1].lastElementChild!.textContent = now.files.length ? `${now.files.length}${now.moreFiles ? '+' : ''}` : '';
    drawFiles();
    past.replaceChildren(now.history.length ? h('ul.list.commands', {}, ...now.history.map(c => h('li', {}, h('pre', {}, visible(c)), button('Use', () => { open('terminal'); ui.input.value = c; ui.input.dispatchEvent(new Event('input')); }, '.plain'))))
      : h('div.empty', {}, h('h2', {}, 'No commands yet'), h('p', {}, 'The commands you and your agents run here are listed, newest first.')));
  }
  const session = {
    user: 'agent', hostname: 'topwater', home: '/home/agent', cwd: '/home/agent',
    async run(command: string): Promise<RunResult> {
      const r = await api<Beside & { output: string; exitCode: number }>('POST', `machines/${m.id}/run`, { command });
      draw(r);
      return { stdout: r.output && !r.output.endsWith('\n') ? r.output + '\n' : r.output, stderr: '', exitCode: r.exitCode };
    },
  };
  const ui = terminal(session, root), wanted = location.hash.split('/')[1] as Pane;
  open(names.includes(wanted) ? wanted : 'terminal');
  async function look() {
    try {
      const found = await api<Beside>('GET', `machines/${m.id}`);
      if (mine !== view) return false;
      draw(found); ui.refreshPrompt();
      return true;
    } catch (e) {
      if (mine !== view) return false;
      if (e instanceof SignedOut) signedOut(); else { open('terminal'); ui.line((e as Error).message, 'err'); }
      return false;
    }
  }
  if (!await look()) return;
  const said = setupSaid.get(m.id);
  if (said !== undefined) { setupSaid.delete(m.id); ui.line(`The first commands said:\n${said || '(nothing)'}`, 'dim'); }
  ui.setBusy(false);
}

function attachTo(m: Machine) {
  const secrets = secretPicker('machines', m.id);
  sheet(`Secrets for ${m.name}`, 'Save', async () => { await api('PUT', `machines/${m.id}`, { name: m.name, sites: m.sites, write: m.write, secrets: secrets.names() }); await load(); }, null, secrets.element);
}

/** A file of a machine: its text, when it is text, and a way to save it. */
function openFile(m: Machine, f: HomeFile) {
  const inside = h('div.body', {}, h('p.note', {}, 'Loading…')), get = h<HTMLButtonElement>('button', { type: 'button', disabled: true }, 'Download');
  panel(visible(f.path), () => h('div', {}, inside, h('div.end', {}, get)));
  void (async () => {
    const r = await fetch(`/api/machines/${m.id}/files/${f.path.split('/').map(encodeURIComponent).join('/')}`);
    if (!r.ok) throw new Error(((await r.json().catch(() => ({}))) as { error?: string }).error ?? 'That did not work.');
    const bytes = new Uint8Array(await r.arrayBuffer());
    get.onclick = () => save(f.path, bytes);
    get.disabled = false;
    let text: string | undefined;
    try { text = new TextDecoder('utf-8', { fatal: true }).decode(bytes); } catch { /* not text */ }
    const about = h('p.note', {}, `${sizeText(bytes.length)}, changed ${new Date(f.modified).toLocaleString()}`);
    inside.replaceChildren(about, text === undefined || text.includes('\0') ? h('p', {}, 'There is no preview for this kind of file. Download it to open it.')
      : text ? h('pre', {}, text.slice(0, 100_000)) : h('p', {}, 'This file is empty.'), ...text && text.length > 100_000 ? [h('p.note', {}, 'This is the start of it. Download it for the rest.')] : []);
  })().catch(e => inside.replaceChildren(h('p.error', {}, (e as Error).message)));
}

// ---- tools ----
const toolText = (t: Tool) => t.kind === 'mcp' ? t.url : t.description;
const tags = (t: Tool) => [h('span.tag', {}, t.kind === 'mcp' ? 'MCP server' : 'Command'), t.ask && h('span.tag', {}, 'Asks first')];

function tools() {
  list('tools', me.tools.length, me.max.tools, 'New tool', () => editTool(), me.tools.map(t => {
    const users = me.agents.filter(a => a.tools.includes(t.id)).length;
    return row(t.name, () => editTool(t), toolText(t), users ? h('span.note', {}, many(users, 'agent')) : null, ...tags(t));
  }), [h('h2', {}, 'No tools yet'), h('p', {}, 'Write a command an agent can call by name, or connect an MCP server. Then choose in an agent\'s settings which ones it gets.')]);
}

function editTool(t?: Tool, made?: (id: string) => void) {
  const command = t?.kind === 'bash' ? t : undefined, server = t?.kind === 'mcp' ? t : undefined;
  let mcp = !!server;
  const name = h<HTMLInputElement>('input.mono', { value: t?.name ?? '', maxLength: 30, required: true, spellcheck: false, autocomplete: 'off', autofocus: true });
  const ask = h<HTMLInputElement>('input', { type: 'checkbox', checked: t?.ask ?? false });
  const kind = (is: boolean, label: string, note: string) => tick(h('input', { type: 'radio', name: 'kind', checked: mcp === is, disabled: !!t, onchange: () => { mcp = is; draw(); } }), label, note);

  const description = h<HTMLTextAreaElement>('textarea', { value: command?.description ?? '', maxLength: 2000, placeholder: 'The total catch of one lake, in kg' });
  const run = h<HTMLTextAreaElement>('textarea.mono', { value: command?.run ?? '', maxLength: 20_000, spellcheck: false, placeholder: 'awk -F, -v l="$lake" \'$1==l {s+=$3} END {print s+0}\' catch.csv' });
  const sites = h<HTMLTextAreaElement>('textarea.mono', { value: command?.sites.join('\n') ?? '', spellcheck: false, placeholder: 'api.github.com' });
  const write = h<HTMLInputElement>('input', { type: 'checkbox', checked: command?.write ?? false }), undo = h<HTMLInputElement>('input', { type: 'checkbox', checked: command?.undo ?? false });
  const inputs = h('div.inputs');
  const addInput = (called = '', it: Partial<Command['input'][string]> = {}) => {
    const box = h('div.input', {}, h('input.mono', { value: called, placeholder: 'lake', 'aria-label': 'Input name', maxLength: 40, spellcheck: false }),
      h('select', { 'aria-label': 'Input type' }, ...([['string', 'Text'], ['integer', 'Whole number'], ['number', 'Number'], ['boolean', 'Yes or no']] as const).map(([v, label]) => option(v, label, it.type === v))),
      button('Remove', () => box.remove(), '.plain'), h('input', { value: it.description ?? '', placeholder: 'What it is, for the model', 'aria-label': 'Input description', maxLength: 1000 }),
      tick(h('input', { type: 'checkbox', checked: it.optional ?? false }), 'Optional'));
    inputs.append(box);
    return box;
  };
  Object.entries(command?.input ?? {}).forEach(([called, it]) => addInput(called, it));

  const url = h<HTMLInputElement>('input.mono', { value: server?.url ?? '', type: 'url', placeholder: 'https://example.com/mcp', spellcheck: false });
  const secret = h<HTMLSelectElement>('select');
  const secrets = (chosen?: string | null) => secret.replaceChildren(option('', 'None', !chosen), ...me.records.filter(r => r.secret).map(r => option(r.name, r.name, r.name === chosen)));
  secrets(server?.secret);

  const forCommand = h('div', {}, field('Description', description, 'The model reads this to know when to use it.'),
    h('fieldset', {}, h('legend', {}, 'Inputs'), inputs, button('Add an input', () => addInput().querySelector('input')!.focus(), '.plain')),
    field('Command', run, 'Bash. Each input is a variable, so put it in quotes: "$lake". What it prints is the answer.'),
    field('Sites it may reach', sites, `${SITES} Leave it empty to use its machine's sites.`),
    h('div.field', {}, tick(write, 'It may also send data to these sites', 'So this one tool can send, and the agent\'s other commands can\'t.')),
    h('div.field', {}, tick(undo, 'If it fails, put the files back', 'What it already sent to a site can\'t be taken back.')));
  const forServer = h('div', {}, field('Address', url, 'A remote server (Streamable HTTP). An agent gets every tool it has, so add only servers you trust.'),
    field('Secret to sign in with', h('div.with', {}, secret, button('New secret', () => editRecord(undefined, secrets), '.plain')), 'Sent as "Authorization: Bearer …" to this server. It needs no attaching for that.', secret));
  const draw = () => { forCommand.hidden = mcp; forServer.hidden = !mcp; description.required = run.required = !mcp; url.required = mcp; name.placeholder = mcp ? 'my-notes' : 'total_for'; };
  draw();
  sheet(t ? `Change ${t.name}` : 'New tool', t ? 'Save' : 'Create', async () => {
    const settings = mcp ? { kind: 'mcp', name: name.value, url: url.value, secret: secret.value || null, ask: ask.checked } : {
      kind: 'bash', name: name.value, description: description.value, run: run.value, sites: lines(sites.value), write: write.checked, undo: undo.checked, ask: ask.checked,
      inputs: [...inputs.children].map(box => { const [n, d, o] = box.querySelectorAll('input'); return { name: n.value, type: box.querySelector('select')!.value, description: d.value, optional: o.checked }; }),
    };
    const id = t ? (await api('PUT', `tools/${t.id}`, settings), t.id) : (await api<{ id: string }>('POST', 'tools', settings)).id;
    if (made) { await refresh(); made(id); } else await load();
  }, t ? remove('Delete', gone(`tools/${t.id}`)) : null,
  h('fieldset', {}, h('legend', {}, 'Kind'), h('div.kinds', {}, kind(false, 'Command', 'Bash you write, run on the agent\'s machine'), kind(true, 'MCP server', 'Tools another service offers'))),
  field('Name', name), forCommand, forServer,
  h('div.field', {}, tick(ask, 'Ask me before each use', 'The agent waits until you allow it. It asks about this tool only: the agent could do the same with a command of its own if its machine allows it.')));
}

// ---- agents ----
const machineName = (a: Agent) => me.machines.find(m => m.id === a.machine)?.name;
const agentText = (a: Agent) => [machineName(a) ?? 'No machine', me.models.find(x => x.id === a.model)?.name, a.tools.length && many(a.tools.length, 'tool')].filter(Boolean).join(' · ');

function agents() {
  list('agents', me.agents.length, me.max.agents, 'New agent', () => editAgent(), me.agents.map(agentRow),
    [h('h2', {}, 'No agents yet'), h('p', {}, 'Say what it is for, give it a machine and tools, and then give it a job. The models are free, up to a daily amount.')]);
}

const RULES_EXAMPLE = `before_finish:
  - check: test -s report.docx
    otherwise: report.docx is missing. Make it.

limits: { steps: 15 }`;

function editAgent(a?: Agent) {
  const name = h<HTMLInputElement>('input', { value: a?.name ?? '', maxLength: 60, required: true, autofocus: true });
  const instructions = h<HTMLTextAreaElement>('textarea', { value: a?.instructions ?? '', maxLength: 8000, placeholder: 'What it is for, and how you like things done' });
  const model = h<HTMLSelectElement>('select', {}, ...me.models.map(m => option(m.id, `${m.name}, ${m.note}`, m.id === a?.model)));
  const machine = h<HTMLSelectElement>('select');
  const machineList = (chosen?: string | null) => machine.replaceChildren(option('', 'None', !chosen), ...me.machines.map(m => option(m.id, m.name, m.id === chosen)));
  machineList(a ? a.machine : me.machines[0]?.id);
  const uses = new Set(a?.tools), pick = h('div.pick');
  const toolList = () => pick.replaceChildren(...me.tools.map(t => tick(h('input', { type: 'checkbox', checked: uses.has(t.id), onchange: (e: Event) => { if ((e.target as HTMLInputElement).checked) uses.add(t.id); else uses.delete(t.id); } }), t.name, `${toolText(t)}${t.ask ? ' · asks first' : ''}`)));
  toolList();
  const secrets = secretPicker('agents', a?.id), rules = h<HTMLTextAreaElement>('textarea.mono.tall', { value: a?.rules ?? '', maxLength: 20_000, spellcheck: false, placeholder: RULES_EXAMPLE });
  sheet(a ? `Settings for ${a.name}` : 'New agent', a ? 'Save' : 'Create', async () => {
    const settings = { name: name.value, instructions: instructions.value, model: model.value, machine: machine.value || null, tools: [...uses], rules: rules.value, secrets: secrets.names() };
    if (a) { await api('PUT', `agents/${a.id}`, settings); await load(); } else visit(`/agents/#${(await api<{ id: string }>('POST', 'agents', settings)).id}`);
  }, a ? remove('Delete', gone(`agents/${a.id}`, 'agents')) : null,
  field('Name', name), field('Instructions', instructions),
  field('Model', model, 'Both run on Cloudflare and are free, up to a daily amount.'),
  field('Machine', h('div.with', {}, machine, button('New machine', () => editMachine(undefined, machineList), '.plain')), 'Where its files are and its commands run. Agents can share one.', machine),
  h('fieldset', {}, h('legend', {}, 'Tools'), pick, button('New tool', () => editTool(undefined, id => { uses.add(id); toolList(); }), '.plain')),
  secrets.element,
  h('details', { open: !!a?.rules }, h('summary', {}, 'Rules'), field('Rules, in YAML', rules, h('span', {}, 'Optional: checks that have to pass before it can say it is done, checks before a tool runs, and limits. ', h('a', { href: '/docs/agents/', target: '_blank' }, 'How to write them')))));
}

/** What was typed and not sent yet, for each agent. */
const drafts = new Map<string, string>();

async function openAgent(a: Agent) {
  const mine = view, talk = h('div.talk', { role: 'log', 'aria-label': 'Conversation', tabIndex: 0 }), status = h('p.note', { role: 'status' });
  const input = h<HTMLTextAreaElement>('textarea', { rows: 1, value: drafts.get(a.id) ?? '', oninput: () => drafts.set(a.id, input.value), 'aria-label': `Message for ${a.name}`, placeholder: 'What should it do?', maxLength: 20_000 });
  const send = h<HTMLButtonElement>('button', { type: 'submit' }, 'Send'), question = h('section.question', { hidden: true, 'aria-live': 'assertive' });
  const fail = (e: unknown) => { if (mine !== view) return; if (e instanceof SignedOut) signedOut(); else { status.textContent = (e as Error).message; status.className = 'error'; } };
  const stop = button('Stop', () => { api('POST', `agents/${a.id}/stop`).then(poll).catch(fail); }, '.plain');
  let drawn = '', polling = false;
  async function poll() {
    if (polling) return;
    polling = true;
    let worked = false;
    try {
      for (;;) {
        const t = await api<Talk>('GET', `agents/${a.id}`);
        if (mine !== view) return;
        draw(t);
        if (t.status !== 'working') break;
        worked = true;
        await new Promise(f => setTimeout(f, 1500));
        if (mine !== view) return;
      }
      if (worked) await refresh(); // what it used today
    } catch (e) { fail(e); } finally { polling = false; }
  }
  const decide = (call: Call, yes: boolean) => async (e: Event) => {
    for (const b of (e.target as HTMLElement).parentElement!.querySelectorAll('button')) b.disabled = true;
    try { await api('POST', `agents/${a.id}/decide`, { call: call.id, yes }); } catch (x) { fail(x); }
    void poll();
  };
  let asked = '';
  function draw(t: Talk) {
    const working = t.status === 'working', call = t.waiting;
    send.hidden = working || !!call; stop.hidden = !working && !call;
    const atEnd = talk.scrollHeight - talk.scrollTop - talk.clientHeight < 80;
    if ((call?.id ?? '') !== asked) {
      asked = call?.id ?? '';
      question.replaceChildren(...call ? [h('h2', {}, `Allow ${visible(call.name)}?`), h('pre', {}, visible(call.name === 'bash' ? command(call.input) : pretty(call.input))),
        h('div.row', {}, button('Allow once', decide(call, true)), button('Refuse', decide(call, false), '.plain'))] : []);
    }
    question.hidden = !call;
    status.textContent = working ? `Working, step ${Math.max(1, t.steps)}…` : call ? 'Waiting for you.' : t.reason;
    status.className = t.status === 'failed' ? 'error' : 'note';
    const now = JSON.stringify(t.log);
    if (now !== drawn) { // keeps what is open open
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
      if (!t.log.length) talk.append(h('div.empty', {}, h('h2', {}, `Give ${a.name} a job`), h('p', {}, 'It works on its own until it is done, needs you, or reaches a limit. You can leave this page meanwhile.')));
    }
    if (atEnd) talk.scrollTop = talk.scrollHeight;
  }
  const say = h<HTMLFormElement>('form.say', {
    onsubmit: async (e: Event) => {
      e.preventDefault();
      const text = input.value.trim();
      if (!text || send.hidden || send.disabled) return;
      send.disabled = true;
      try { await api('POST', `agents/${a.id}/send`, { text }); input.value = ''; drafts.delete(a.id); talk.scrollTop = talk.scrollHeight; await Promise.race([poll(), new Promise(f => setTimeout(f, 500))]); } catch (x) { fail(x); }
      send.disabled = false;
    },
  }, input, send, stop);
  input.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); say.requestSubmit(); } });
  show(a.name, agentText(a), [a.machine && machineName(a) ? button('Open its machine', () => visit(`/machines/#${a.machine}`), '.plain') : null,
    button('Clear', () => { api('POST', `agents/${a.id}/clear`).then(poll).catch(fail); }, '.plain'), button('Settings', () => editAgent(a), '.plain')], true,
  h('div.chat', {}, talk, question, status, say));
  await poll();
  if (mine === view && !document.querySelector('dialog[open]')) input.focus();
}
function pretty(input: string): string { try { return JSON.stringify(JSON.parse(input), null, 2); } catch { return input; } }
function command(input: string): string {
  try { let v: unknown = input; for (let i = 0; i < 2 && typeof v === 'string'; i++) v = JSON.parse(v); return String((v as { command?: unknown }).command ?? input); } catch { return input; }
}

// ---- secrets and variables ----
function shared() {
  list('shared', me.records.length, me.max.records, 'New secret', () => editRecord(), me.records.map(r => recordRow(r)),
    [h('h2', {}, 'No secrets yet'), h('p', {}, 'Save a token once. The machines and agents you attach it to can use it at the sites you choose, without seeing it.')],
    h('details.about', { open: !me.records.length }, h('summary', {}, 'How secrets are used and kept'),
      h('p', {}, 'Attach a secret to a machine, and any call from it can use it. Attach it to an agent, and only that agent\'s calls can. There it is a variable, but with a stand-in in place of the value. Use it in a request header:'),
      h('pre', {}, h('code', {}, 'curl -H "Authorization: Bearer $GITHUB_TOKEN" https://api.github.com/user')),
      h('p', {}, 'The value goes in as the request leaves our server, and only to the sites you chose. If a site repeats it in an answer, we take it out. A site that sent it back in some other form could get past that, so choose only sites you trust with it.'),
      h('ul', {}, h('li', {}, 'Encrypted (AES-256), with a separate key for each secret. The main key is kept apart from the data.'), h('li', {}, 'Never shown again, not even to you. To change one, type a new value.'),
        h('li', {}, 'Our server has to open it to use it, so this is not end-to-end encryption. Use a token with only the permissions the job needs, and one you can cancel.'))));
}

function editRecord(r?: Stored, made?: (name: string) => void) {
  const name = h<HTMLInputElement>('input.mono', { value: r?.name ?? '', placeholder: 'GITHUB_TOKEN', required: true, readOnly: !!r, maxLength: 64, spellcheck: false, autocomplete: 'off', autofocus: !r });
  const kind = (is: boolean, label: string, note: string) => tick(h('input', { type: 'radio', name: 'kind', checked: (r?.secret ?? true) === is, disabled: !!r, onchange: () => draw(is) }), label, note);
  const value = h<HTMLInputElement>('input.mono', { autocomplete: 'off', spellcheck: false, required: !r, maxLength: 8192, autofocus: !!r });
  const hosts = h<HTMLTextAreaElement>('textarea.mono', { value: r?.hosts.join('\n') ?? '', placeholder: '*.github.com', spellcheck: false });
  const where = field('Sites it is for', hosts, 'One on each line. *.github.com means everything under github.com, but not github.com itself. A lone * means every site a machine may reach, which is riskier: any of them could keep it.');
  // where it works: not asked when another form wants it, which attaches it itself
  let everywhere = r?.everywhere ?? false, secret = r?.secret ?? true;
  const on = { machines: new Set(r?.machines), agents: new Set(r?.agents) };
  const choices = (kind: 'machines' | 'agents', label: string, note: string) => me[kind].map(x => tick(h('input', { type: 'checkbox', checked: on[kind].has(x.id), onchange: (e: Event) => { if ((e.target as HTMLInputElement).checked) on[kind].add(x.id); else on[kind].delete(x.id); } }), x.name, `${label}: ${note}`));
  const places = h('div.pick', { hidden: everywhere }, ...choices('machines', 'Machine', 'any call made from it'), ...choices('agents', 'Agent', 'only its own calls'));
  const place = (is: boolean, label: string, note: string) => tick(h('input', { type: 'radio', name: 'place', checked: everywhere === is, onchange: () => { everywhere = is; places.hidden = is; } }), label, note);
  const draw = (s: boolean) => { secret = s; where.hidden = !s; value.type = s ? 'password' : 'text'; };
  draw(secret);
  sheet(r ? `Change ${r.name}` : 'New secret or variable', 'Save', async () => {
    const called = name.value.trim();
    await api('PUT', `records/${encodeURIComponent(called)}`, { secret, hosts: secret ? lines(hosts.value) : [], ...value.value && { value: value.value }, ...!made && { everywhere, machines: [...on.machines], agents: [...on.agents] } });
    value.value = '';
    if (made) { await refresh(); made(called); } else await load();
  }, r ? remove('Delete', gone(`records/${r.name}`)) : null,
  field('Name', name),
  made ? null : h('fieldset', {}, h('legend', {}, 'Kind'), h('div.kinds', {}, kind(true, 'Secret', 'It can be used, but not seen'), kind(false, 'Variable', 'It can be read, so no passwords'))),
  field('Value', value, r && 'Leave it empty to keep the value it has.'), where,
  made ? null : h('fieldset', {}, h('legend', {}, 'Attached to'), h('div.kinds', {}, place(false, 'Chosen ones', 'The machines and agents you tick'), place(true, 'Everything', 'All machines and agents, new ones too')), places));
}

void load();
