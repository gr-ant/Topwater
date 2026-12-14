// The terminal on a page, over a TopwaterSession: output and history, then uploads and downloads for the pages that have
// them. Everything is looked up inside `root`, so a page can hold more than one terminal.
import type { PutResult } from '../protocol.js';
import type { RunResult, TopwaterSession } from '../session.js';

const UPLOAD_MAX_BYTES = 24 << 20, UPLOAD_MAX_FILES = 2000;

const $ = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;
/** Hands a file to the person: the browser saves it. */
export function save(name: string, data: Uint8Array) {
  const url = URL.createObjectURL(new Blob([data as BlobPart]));
  const a = document.createElement('a');
  a.href = url; a.download = name.split('/').pop() || 'download';
  document.body.append(a); a.click(); a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10_000);
}

export function terminal(session: Pick<TopwaterSession, 'user' | 'hostname' | 'home' | 'cwd' | 'run'>, root: HTMLElement) {
  const term = root.querySelector<HTMLElement>('.term')!, out = term.querySelector<HTMLElement>('[role="log"]')!, input = term.querySelector('textarea')!, promptEl = term.querySelector<HTMLElement>('.prompt')!;

  // ---- output helpers (always textContent: output is untrusted) ----
  function span(text: string, cls = '', parent: HTMLElement = out) {
    const s = document.createElement('span');
    s.textContent = text; if (cls) s.className = cls;
    parent.append(s); return s;
  }
  const toBottom = () => { term.scrollTop = term.scrollHeight; };
  function line(text: string, cls = '') { span(text + '\n', cls); toBottom(); }

  function promptText() {
    const cwd = session.cwd === session.home ? '~' : session.cwd.startsWith(session.home + '/') ? '~' + session.cwd.slice(session.home.length) : session.cwd;
    return `${session.user}@${session.hostname}:${cwd}${session.user === 'root' ? '#' : '$'}`;
  }
  const refreshPrompt = () => { promptEl.textContent = promptText(); };

  // ---- running commands ----
  const history: string[] = [];
  let hIdx = 0, draft = '', busy = false;
  const setBusy = (b: boolean) => { busy = b; term.dataset.busy = String(b); };

  function growInput() { input.rows = Math.min(10, input.value.split('\n').length); }

  async function runCommand(cmd: string, focus = true): Promise<RunResult | undefined> {
    if (busy || !cmd.trim()) return;
    if (history[history.length - 1] !== cmd) history.push(cmd);
    hIdx = history.length; draft = ''; input.value = ''; growInput();
    if (cmd.trim() === 'clear') { out.textContent = ''; return; }
    setBusy(true);
    const block = document.createElement('div');
    out.append(block);
    span(promptText() + ' ', 'p', block); span(cmd + '\n', '', block);
    const body = span('', '', block);
    toBottom();
    let r: RunResult | undefined;
    try {
      r = await session.run(cmd, (text, stream) => { span(text, stream === 'stderr' ? 'err' : '', body); toBottom(); });
      body.textContent = ''; // the stream was a preview; the result is authoritative
      if (r.stdout) span(r.stdout, '', body);
      if (r.stderr) span(r.stderr, 'err', body);
      for (const [text, cls] of [[r.exitCode !== 0 && `[exit code ${r.exitCode}]`, 'dim'], [r.trailer, 'trailer']] as const)
        if (text) span(text + '\n', cls, block);
    } catch (e) {
      span(`error: ${(e as Error).message}\n`, 'err', block);
    }
    refreshPrompt(); setBusy(false); toBottom();
    if (focus) input.focus({ preventScroll: true });
    return r;
  }

  // ---- input ----
  input.addEventListener('input', growInput);
  input.addEventListener('keydown', e => {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); void runCommand(input.value); }
    else if (e.key === 'l' && e.ctrlKey) { e.preventDefault(); out.textContent = ''; }
    else if ((e.key === 'ArrowUp' || e.key === 'ArrowDown') && !e.shiftKey && !e.altKey && !e.ctrlKey) {
      const multi = input.value.includes('\n'); // let the caret move inside a multi-line entry
      if (multi && (e.key === 'ArrowUp' ? input.selectionStart > input.value.indexOf('\n') : input.selectionEnd <= input.value.lastIndexOf('\n'))) return;
      e.preventDefault();
      if (hIdx === history.length) draft = input.value;
      hIdx = Math.max(0, Math.min(history.length, hIdx + (e.key === 'ArrowUp' ? -1 : 1)));
      input.value = hIdx === history.length ? draft : history[hIdx]; growInput();
      input.setSelectionRange(input.value.length, input.value.length);
    }
  });
  term.addEventListener('click', () => { if (!getSelection()?.toString()) input.focus(); });

  /** Commands to click, in the list at the terminal's lower edge. */
  function suggest(commands: string[]) {
    const list = root.querySelector('.chips')!;
    list.replaceChildren();
    for (const cmd of commands) {
      const b = document.createElement('button');
      b.type = 'button'; b.textContent = cmd;
      b.addEventListener('click', () => { input.value = cmd; void runCommand(cmd); });
      const li = document.createElement('li'); li.append(b); list.append(li);
    }
    fit();
  }
  /** Shows only the suggestions that fit on one row. */
  function fit() {
    const items = [...root.querySelectorAll<HTMLElement>('.chips li')];
    for (const li of items) li.hidden = false;
    const top = items[0]?.offsetTop, wrapped = items.filter(li => li.offsetTop !== top);
    for (const li of wrapped) li.hidden = true;
  }
  new ResizeObserver(fit).observe(root);
  void document.fonts.ready.then(fit); // the widths change when the font arrives

  return { term, line, runCommand, refreshPrompt, setBusy, suggest, input };
}

/** Uploads and downloads, for a page with the file pickers and buttons these ids name. */
export function transfers(session: TopwaterSession, { term, line, runCommand, refreshPrompt }: ReturnType<typeof terminal>) {
  const drop = term.querySelector<HTMLElement>('.drop')!;

  /** Files with their paths: `docs/plan.md` for one that came in a folder. Over the limits, nothing is read. */
  async function upload(files: [name: string, file: Blob][]): Promise<PutResult[]> {
    const total = files.reduce((n, [, f]) => n + f.size, 0), fail = (error: string): PutResult[] => files.map(([name]) => ({ name, error }));
    const results = total > UPLOAD_MAX_BYTES ? fail(`too big: at most ${UPLOAD_MAX_BYTES >> 20} MB at a time`)
      : files.length > UPLOAD_MAX_FILES ? fail(`too many: at most ${UPLOAD_MAX_FILES} files at a time`)
      : await session.put(await Promise.all(files.map(async ([name, f]): Promise<[string, Uint8Array]> => [name, new Uint8Array(await f.arrayBuffer())])));
    const ok = results.filter(r => r.path), bad = results.filter(r => r.error);
    if (ok.length) line(ok.length === 1 ? `uploaded: ${ok[0].name} → ${ok[0].path}` : `uploaded: ${ok.length} files to ${session.home}`, 'dim');
    for (const r of bad.slice(0, 5)) line(`upload failed: ${r.name}: ${r.error}`, 'err');
    if (bad.length > 5) line(`upload failed: ${bad.length - 5} more`, 'err');
    refreshPrompt();
    return results;
  }
  const picked = (files: Iterable<File>) => upload([...files].map(f => [f.webkitRelativePath || f.name, f]))
    .catch(e => line(`upload failed: ${(e as Error).message}`, 'err'));
  /** Opens the browser's picker; it only does that right after a click or a key. */
  const pick = (folder: boolean) => $(folder ? 'folder' : 'file').click();
  for (const id of ['file', 'folder']) {
    const picker = $<HTMLInputElement>(id);
    picker.addEventListener('change', () => { void picked([...picker.files!]); picker.value = ''; });
  }
  $('upload').addEventListener('click', () => pick(false));
  document.getElementById('upload-folder')?.addEventListener('click', () => pick(true));
  $('download').addEventListener('click', () => void runCommand('download ~'));

  /** Every file in what was dropped, folders included. */
  async function dropped(entries: FileSystemEntry[]): Promise<[string, File][]> {
    const found: [string, File][] = [];
    for (const e of entries) {
      if (found.length > UPLOAD_MAX_FILES) break; // upload() refuses these, so stop looking
      if (e.isFile) found.push([e.fullPath.slice(1), await new Promise<File>((ok, no) => (e as FileSystemFileEntry).file(ok, no))]);
      else {
        const reader = (e as FileSystemDirectoryEntry).createReader();
        // a reader hands out a folder in batches, and an empty one ends it
        for (let batch; (batch = await new Promise<FileSystemEntry[]>((ok, no) => reader.readEntries(ok, no))).length && found.length <= UPLOAD_MAX_FILES;) found.push(...await dropped(batch));
      }
    }
    return found;
  }
  let dragDepth = 0;
  const isFiles = (e: DragEvent) => e.dataTransfer?.types.includes('Files');
  const showDrop = (on: boolean) => { drop.hidden = !on; term.classList.toggle('over', on); };
  term.addEventListener('dragenter', e => { if (isFiles(e)) { e.preventDefault(); dragDepth++; showDrop(true); } });
  term.addEventListener('dragover', e => { if (isFiles(e)) e.preventDefault(); });
  term.addEventListener('dragleave', () => { if (--dragDepth <= 0) { dragDepth = 0; showDrop(false); } });
  term.addEventListener('drop', e => { e.preventDefault(); dragDepth = 0; showDrop(false); 
    const entries = [...e.dataTransfer?.items ?? []].map(i => i.webkitGetAsEntry()).filter(x => x !== null); // only readable during the event
    if (entries.length) dropped(entries).then(upload).catch(err => line(`upload failed: ${(err as Error).message}`, 'err'));
  });
  // a file dropped outside the terminal must not navigate away from the page
  for (const t of ['dragover', 'drop'] as const) window.addEventListener(t, e => { if (!term.contains(e.target as Node)) e.preventDefault(); });

  return { upload, pick };
}
