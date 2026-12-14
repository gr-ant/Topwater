// Demo page: a terminal UI over TopwaterSession (the shell runs in a Web Worker).
import { TopwaterSession } from '../session.js';
import { showLibrary } from './library.js';
import { save, terminal, transfers } from './terminal.js';
import { drawSky, placeFromZone, skyTime, sunNote } from '../sky.js';

const $ = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;
const pane = $('window'), term = $('term');

const q = new URLSearchParams(location.search);
const limitS = Number(q.get('limit')) || 10;

const seed: [string, string][] = [
  ['/home/agent/notes.txt', `Welcome to Topwater.

This is a simulated Linux shell running in your browser tab. Try:
  - the commands along the bottom (ls, grep, awk ...)
  - ls, cd, cat, pipes, redirects, for loops, functions
  - Type upload (or drop files and folders on the terminal); they land in /home/agent
  - Type download and a file or folder to save it to your computer
`],
  ['/home/agent/logs/app.log', `2025-03-01 09:00:01 INFO  server started on :8080
2025-03-01 09:00:05 INFO  connected to database
2025-03-01 09:01:12 WARN  slow query (1840 ms): SELECT * FROM orders
2025-03-01 09:02:30 INFO  GET /api/orders 200
2025-03-01 09:03:44 ERROR payment gateway timeout (order 1003)
2025-03-01 09:03:45 INFO  retrying payment (order 1003)
2025-03-01 09:04:02 INFO  GET /api/orders/1003 200
2025-03-01 09:05:18 WARN  cache miss rate 41%
2025-03-01 09:06:50 ERROR failed to send email to customer 77: connection refused
2025-03-01 09:07:01 INFO  GET /health 200
2025-03-01 09:08:33 INFO  POST /api/orders 201
2025-03-01 09:09:10 ERROR unhandled exception in worker 3: null reference
`],
  ['/home/agent/data/sales.csv', `region,rep,amount
north,alice,1200
north,bob,800
south,carol,950
south,dave,1430
east,erin,700
east,frank,1100
west,grace,1650
west,heidi,420
`],
  ['/home/agent/data/orders.json', JSON.stringify([
    { id: 1001, status: 'open', total: 59.9, customer: 'Ada' },
    { id: 1002, status: 'shipped', total: 120, customer: 'Grace' },
    { id: 1003, status: 'open', total: 15.25, customer: 'Linus' },
    { id: 1004, status: 'cancelled', total: 8, customer: 'Ken' },
    { id: 1005, status: 'open', total: 230.1, customer: 'Barbara' },
  ], null, 2) + '\n'],
];

const examples = [
  'help', 'ls -la', 'cat notes.txt', 'grep -n ERROR logs/app.log',
  "awk -F, '{s+=$3} END {print s}' data/sales.csv",
];
// ?fork=KEY: the recording viewer left a machine (snapshot zip, base64) in localStorage; this tab keeps it for reloads
function forkedMachine(): Uint8Array | undefined {
  const key = q.get('fork');
  if (!key || !/^[a-z0-9]{1,40}$/.test(key)) return undefined;
  try {
    const name = 'topwater-fork:' + key;
    const kept = sessionStorage.getItem(name), b64 = kept ?? localStorage.getItem(name);
    if (b64 === null) return undefined;
    const s = atob(b64), bytes = new Uint8Array(s.length);
    for (let i = 0; i < s.length; i++) bytes[i] = s.charCodeAt(i);
    // the hand-off copy goes only once this tab holds its own; if that fails it stays, so a reload still finds the machine
    if (kept === null) try { sessionStorage.setItem(name, b64); localStorage.removeItem(name); } catch { /* kept in localStorage */ }
    return bytes;
  } catch { return undefined; }
}
const fork = forkedMachine();

const session = new TopwaterSession({
  workerUrl: new URL('worker.js', import.meta.url),
  shell: { maxCallDurationMs: limitS * 1000 },
  graceMs: q.has('grace') ? Number(q.get('grace')) : 1500,
  seed: fork ? undefined : seed,
  snapshotZip: fork,
  onDownload: save,
  onUpload: folder => pick(folder),
});
(window as unknown as { topwater: TopwaterSession }).topwater = session;

const ui = terminal(session, pane), { line, runCommand, refreshPrompt, setBusy, suggest, input } = ui, { pick } = transfers(session, ui);

suggest(examples);

// ---- install commands and the setup prompt ----
function copies(b: HTMLElement, from: HTMLElement) {
  const label = b.querySelector('span')!, icon = b.querySelector('use'), text = label.textContent;
  b.addEventListener('click', async () => {
    try { await navigator.clipboard.writeText(from.textContent!); label.textContent = 'Copied'; icon?.setAttribute('href', '#i-check'); }
    catch { label.textContent = 'Copy failed'; }
    setTimeout(() => { label.textContent = text; icon?.setAttribute('href', '#i-copy'); }, 1500);
  });
}
copies($('copy-prompt'), $('setup-prompt'));
for (const code of document.querySelectorAll<HTMLElement>('.install code')) {
  const b = document.createElement('button');
  b.type = 'button'; b.className = 'icon copy'; b.title = 'Copy';
  b.innerHTML = '<svg><use href="#i-copy"/></svg><span class="sr">Copy</span>';
  code.after(b); copies(b, code);
}

// ---- tabs: click, or arrow keys, Home and End ----
for (const list of document.querySelectorAll('[role="tablist"]')) {
  const tabs = [...list.querySelectorAll<HTMLButtonElement>('[role="tab"]')];
  const select = (t: HTMLButtonElement) => {
    for (const x of tabs) {
      x.setAttribute('aria-selected', String(x === t)); x.tabIndex = x === t ? 0 : -1;
      $(x.getAttribute('aria-controls')!).hidden = x !== t;
    }
  };
  tabs.forEach((t, i) => {
    t.addEventListener('click', () => select(t));
    t.addEventListener('keydown', e => {
      const to = { ArrowLeft: i - 1, ArrowRight: i + 1, Home: 0, End: -1 }[e.key];
      if (to === undefined) return;
      e.preventDefault();
      const next = tabs.at(to % tabs.length)!;
      select(next); next.focus();
    });
  });
}
// The water meets the terminal 35% of the way down: the same number is in home.css.
// ---- the fishing line: under "strings attached", over to the right edge, down to the lure on the waterline ----
function cast() {
  const o = term.closest('main')!.getBoundingClientRect(), w = $('strings').getBoundingClientRect(), t = pane.getBoundingClientRect();
  const content = document.querySelector('.get')!.getBoundingClientRect().right;
  const x0 = w.left - o.left, x1 = w.right - o.left, y = w.bottom - o.top - w.height * 0.02;
  const x = content - o.left + Math.min(28, (o.right - content) / 2), surface = t.top - o.top + t.height * 0.35;
  $('cast-line').setAttribute('d', `M${x0},${y} H${x1} C${x1 + (x - x1) * 0.4},${y} ${x},${y - 110} ${x},${y + 130} V${surface - 4}`);
  $('lure').setAttribute('transform', `translate(${x},${surface - 5})`);
  paintSky();
}

// ---- the sky over the visitor, looking north, down to the waterline: night on the dark theme, day on the light one ----
let place = placeFromZone(Intl.DateTimeFormat().resolvedOptions().timeZone);
let ahead = 0; // ms from now to the moment shown: kept while that moment suits the theme, so the sky only ever moves on at its real speed
function paintSky() {
  const box = pane.getBoundingClientRect(), width = document.documentElement.clientWidth, height = Math.round(box.top + scrollY + box.height * 0.35 + 5);
  const night = getComputedStyle(document.documentElement).colorScheme === 'dark', now = Date.now();
  if (skyTime(now + ahead, place, night) !== now + ahead) ahead = skyTime(now, place, night) - now;
  const t = now + ahead;
  const at = new Date(t).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
  drawSky($<HTMLCanvasElement>('sky'), width, height, night, t, place);
  const when = ahead ? `at ${at}` : 'right now';
  const text = night ? `Behind this page: the real stars looking north from ${place.name}, ${when}.`
    : `Behind this page: the real sky looking north from ${place.name}, ${when}. The sun is ${sunNote(width, height, t, place)}.`;
  if ($('sky-text').textContent !== text) $('sky-text').textContent = text;
}
const locate = $<HTMLButtonElement>('locate');
locate.addEventListener('click', () => {
  locate.disabled = true; locate.textContent = 'Locating…';
  navigator.geolocation.getCurrentPosition(p => { // used here and forgotten: nothing is stored or sent
    place = { lat: p.coords.latitude, lon: p.coords.longitude, name: 'where you are' };
    locate.hidden = true; ahead = 0; paintSky();
  }, () => { locate.textContent = 'Location not available'; }, { maximumAge: 3_600_000, timeout: 15_000 });
});
// The sky turns a quarter of a degree a minute, some 0.04 pixels a second: a step that small can't be seen. Only
// while the page is on screen and not scrolled past the sky.
setInterval(() => { if (!document.hidden && $('sky').getBoundingClientRect().bottom > 0) paintSky(); }, 1000);
matchMedia('(prefers-color-scheme: dark)').addEventListener('change', paintSky);

const recast = new ResizeObserver(cast); // the tabs change the height above the terminal
for (const el of [document.body, document.querySelector('.intro')!]) recast.observe(el);

// ---- the pretend SharePoint: its own machine, started when it comes into view ----
new IntersectionObserver((e, o) => { if (e.some(x => x.isIntersecting)) { o.disconnect(); void showLibrary(); } }, { threshold: 0.2 }).observe($('sharepoint'));

// ---- samples that run in the terminal, and pages in frames ----
for (const b of document.querySelectorAll<HTMLElement>('.run')) b.addEventListener('click', () => {
  term.scrollIntoView({ block: 'center' });
  void runCommand($(b.dataset.run!).textContent!);
});
const frames = new IntersectionObserver(entries => {
  for (const { target, isIntersecting } of entries) {
    const { src, title } = (target as HTMLElement).dataset;
    // the map starts playing when it loads, so it goes when it is out of sight and starts over next time
    if (!isIntersecting) { if (src === 'visualizer/') target.replaceChildren(); continue; }
    if (target.firstChild) continue;
    const view = document.createElement('iframe');
    view.title = title!; view.src = src!;
    view.addEventListener('load', themeViews);
    target.append(view);
  }
});
for (const f of document.querySelectorAll('.frame')) frames.observe(f);
function themeViews() {
  const t = document.documentElement.dataset.theme;
  for (const view of document.querySelectorAll<HTMLIFrameElement>('.frame iframe')) {
    const root = view.contentDocument?.documentElement;
    if (root) { if (t) root.dataset.theme = t; else root.removeAttribute('data-theme'); }
  }
}

// ---- theme: auto -> light -> dark ----
const themeBtn = $('theme');
const themes = ['auto', 'light', 'dark'];
function applyTheme(t: string) {
  if (t === 'auto') document.documentElement.removeAttribute('data-theme'); else document.documentElement.dataset.theme = t;
  themeBtn.title = `Theme: ${t}`; themeBtn.setAttribute('aria-label', themeBtn.title); themeBtn.dataset.theme = t;
  themeViews(); paintSky();
}
try { applyTheme(localStorage.getItem('theme') ?? 'auto'); } catch { applyTheme('auto'); }
themeBtn.addEventListener('click', () => {
  const t = themes[(themes.indexOf(themeBtn.dataset.theme!) + 1) % 3];
  applyTheme(t);
  try { localStorage.setItem('theme', t); } catch { /* storage unavailable: the choice just won't persist */ }
});

// ---- start ----
setBusy(true);
line('Topwater (TypeScript port). Type `help`, or click a command below.', 'dim');
if (fork) line(`Forked from ${q.get('from') || 'a recording'}, ${q.get('turn') === '-1' ? 'before the first turn' : `after turn ${q.get('turn') ?? '?'}`}: this is that machine, and it's yours to change.`, 'dim');
else if (q.has('fork')) line('The forked machine is no longer available here. Open the fork again from the recording viewer.', 'err');
session.start().then(() => {
  refreshPrompt(); setBusy(false); input.focus({ preventScroll: true });
  if (!q.has('fork')) void runCommand(`jq -r '.[] | select(.status=="open") | .customer' data/orders.json | sort`);
}, e => line(`could not start the shell: ${(e as Error).message}`, 'err'));
