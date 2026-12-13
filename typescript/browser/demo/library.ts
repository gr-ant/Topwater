// The SharePoint section: a terminal beside a pretend site with a document library and a list. The site is a live mount
// (pretend-site.ts), so the commands go through the same mount code as any other; only the store is made up.
import { parseItem, renderItem } from '../list-item.js';
import type { LibraryTree } from '../protocol.js';
import { TopwaterSession } from '../session.js';
import { terminal } from './terminal.js';

const ROOT = '/mnt/sp', LIBRARY = '/Documents', LIST = '/Project Tracker', LIST_COLUMNS = ['Status', 'Owner', 'DueDate', 'Budget'];
const item = (ID: number, Status: string, Owner: string | null, DueDate: string | null, Budget: number | null) => renderItem({ ID, Status, Owner, DueDate, Budget, 'Created By': 'Team' });
const FILES: Record<string, string | null> = {
  [`${LIBRARY}/Budget.csv`]: 'item,amount\nDock repair,1200\nNew nets,340\nFuel,615\n',
  [`${LIBRARY}/Inbox/invoice-2024-03.txt`]: 'Invoice 2024-03\nBoat rental: $480\n',
  [`${LIBRARY}/Inbox/invoice-2024-11.txt`]: 'Invoice 2024-11\nLures, 12 boxes: $216\n',
  [`${LIBRARY}/Inbox/invoice-2026-08.txt`]: 'Invoice 2026-08\nGuide, two days: $700\n',
  [`${LIBRARY}/Plans/Spring trip.md`]: '# Spring trip\n\nDraft. Meet at the north dock at 5:30.\n',
  [`${LIBRARY}/Welcome.md`]: '# Team documents\n\nA pretend library. Change anything you like.\n',
  [`${LIST}/Dock repair.md`]: item(1, 'In progress', 'Sam', '2027-01-15', 1200),
  [`${LIST}/Order lures.md`]: item(2, 'Blocked', 'Lee', '2026-12-20', 216),
  [`${LIST}/Spring trip.md`]: item(3, 'Not started', null, '2027-03-28', 700),
};
const CD_LIBRARY = `cd ${ROOT}${LIBRARY}`, CD_LIST = `cd "${ROOT}${LIST}"`;
const COMMANDS: Record<string, string[]> = {
  [LIBRARY]: ['mkdir Archive', 'mv Inbox/*2024* Archive/', 'touch today.md', CD_LIST, "sed -i 's/Draft/Final/' Plans/*.md", 'rm Budget.csv'],
  [LIST]: ['sed -i s/Blocked/Done/ *.md', 'cp "Dock repair.md" Paint.md', 'grep Status *.md', CD_LIBRARY],
};

const quote = (s: string) => /^[\w./-]+$/.test(s) ? s : `'${s.replace(/'/g, `'\\''`)}'`;
const same = (a: Uint8Array | null | undefined, b: Uint8Array | null) => a === b || (!!a && !!b && a.length === b.length && a.every((x, i) => x === b[i]));

export async function showLibrary() {
  const section = document.getElementById('sharepoint')!, find = (s: string) => section.querySelector<HTMLElement>(s)!;
  const crumbs = find('.crumbs'), head = find('thead tr'), rows = section.querySelector('tbody')!, note = find('.note');
  let tree: LibraryTree = {}, folder = LIBRARY, suggested = '';
  const changed = new Set<string>(); // paths the visitor's commands made or edited

  const encoder = new TextEncoder(), decoder = new TextDecoder();
  const session = new TopwaterSession({
    workerUrl: new URL('worker.js', import.meta.url),
    shell: { maxCallDurationMs: 10_000, maxFileSystemBytes: 4 << 20 },
    library: { path: ROOT, tree: Object.fromEntries(Object.entries(FILES).map(([p, text]) => [p, text === null ? null : encoder.encode(text)])) },
    onLibrary: next => {
      const fresh = new Set<string>();
      if (Object.keys(tree).length) for (const [p, data] of Object.entries(next)) if (!(p in tree) || !same(tree[p], data)) { fresh.add(p); changed.add(p); }
      const gone = Object.keys(tree).filter(p => !(p in next));
      for (const p of gone) changed.delete(p);
      if (fresh.size || gone.length) note.textContent = [fresh.size && `${fresh.size} added or changed`, gone.length && `${gone.length} removed or moved`].filter(Boolean).join(', ');
      tree = next;
      follow(); draw(fresh);
    },
  });
  const ui = terminal(session, find('.window'));
  const go = (command: string) => void ui.runCommand(command);

  /** The page shows the folder the shell is in, or the nearest one that still exists. */
  function follow() {
    if (session.cwd === ROOT || session.cwd.startsWith(ROOT + '/')) folder = session.cwd.slice(ROOT.length);
    while (folder && tree[folder] !== null) folder = folder.slice(0, folder.lastIndexOf('/'));
    const commands = COMMANDS[folder] ? folder : '';
    if (commands !== suggested) { suggested = commands; ui.suggest(COMMANDS[folder] ?? [CD_LIBRARY, CD_LIST, 'ls']); }
  }
  function button(text: string, act: () => void) {
    const b = document.createElement('button');
    b.type = 'button'; b.textContent = text; b.addEventListener('click', act);
    return b;
  }
  function icon(id: string) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg'), use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
    use.setAttribute('href', id); svg.append(use); svg.setAttribute('aria-hidden', 'true');
    return svg;
  }
  function draw(fresh: Set<string>) {
    const parts = folder.split('/').slice(1), list = folder === LIST;
    for (const b of section.querySelectorAll<HTMLElement>('.site button')) b.setAttribute('aria-current', String(parts[0] === b.dataset.in));
    crumbs.replaceChildren(...(folder ? parts : ['Team site']).map((name, i) => button(name, () => go(`cd ${quote([ROOT, ...parts.slice(0, i + 1)].join('/'))}`))));
    head.replaceChildren(...(list ? ['Title', 'Status', 'Owner', 'Due', 'Budget'] : ['Name', 'Modified', 'Modified by']).map(text => {
      const th = document.createElement('th');
      th.scope = 'col'; th.textContent = text;
      return th;
    }));
    const here = Object.keys(tree).filter(p => p.startsWith(folder + '/') && !p.slice(folder.length + 1).includes('/'));
    here.sort((a, b) => Number(tree[a] !== null) - Number(tree[b] !== null) || a.localeCompare(b)); // folders first
    rows.replaceChildren(...here.map(p => {
      const name = p.slice(folder.length + 1), data = tree[p], row = document.createElement('tr');
      if (fresh.has(p)) row.className = 'fresh';
      const open = () => go(`${data === null ? 'cd' : 'cat'} ${quote(ROOT + p)}`);
      if (list) {
        row.insertCell().append(button(name.replace(/\.md$/, ''), open));
        const fields = data && parseItem(decoder.decode(data));
        for (const column of LIST_COLUMNS) {
          const value = fields?.get(column) ?? '', cell = row.insertCell(), text = column === 'Budget' && value !== '' ? `$${Number(value).toLocaleString('en-US')}` : String(value);
          if (column !== 'Status') { cell.textContent = text; continue; }
          const pill = document.createElement('span');
          pill.className = 'pill'; pill.dataset.status = text; pill.textContent = text; cell.append(pill);
        }
      } else {
        row.insertCell().append(icon(p === LIST ? '#i-list' : data === null ? '#i-dir' : '#i-doc'), button(name, open));
        row.insertCell().textContent = changed.has(p) ? 'Just now' : 'Last week';
        row.insertCell().textContent = changed.has(p) ? 'You' : 'Team';
      }
      return row;
    }));
    if (!here.length) rows.insertRow().insertCell().textContent = list ? 'This list is empty' : 'This folder is empty';
  }

  for (const b of section.querySelectorAll<HTMLElement>('.site button')) b.addEventListener('click', () => go(b.dataset.in === LIST.slice(1) ? CD_LIST : CD_LIBRARY));
  await session.start();
  ui.refreshPrompt(); ui.setBusy(false);
  await ui.runCommand(CD_LIBRARY, false);
  await ui.runCommand('ls', false);
}
