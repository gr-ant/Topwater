// Web Worker entry: runs one Topwater shell off the page's thread. The page can terminate this worker at any moment
// (a call that overruns its time limit), so after every call it receives a snapshot to start a fresh worker from.
import { Shell, ShellError, ShellSnapshot } from '../src/index.js';
import { PretendSite } from './pretend-site.js';
import type { FromWorker, PutResult, Snapshot, ToWorker } from './protocol.js';

/** Where the agent can write; everything else is the read-only system image every new Shell recreates. */
const SNAPSHOT_ROOTS = ['/home', '/tmp', '/var/tmp'];
const SNAPSHOT_MAX_BYTES = 32 << 20; // past this a snapshot per call gets slow; a hard stop then resets the session

let shell: Shell, libraryPath = '', library: PretendSite | null = null;
const post = (m: FromWorker, transfer: Transferable[] = []) => (self as unknown as Worker).postMessage(m, transfer);

function snapshot(): Snapshot | null {
  const fs = shell.fs;
  if (fs.usedBytes > SNAPSHOT_MAX_BYTES) return null;
  const entries: Snapshot['entries'] = [];
  const walk = (path: string) => {
    for (const name of fs.list(path)) {
      const p = `${path}/${name}`;
      const st = fs.stat(p);
      entries.push(st.isDirectory ? [p, 'd', st.mode, st.owner, st.modified] : [p, 'f', st.mode, st.owner, st.modified, fs.readBytes(p)]);
      if (st.isDirectory) walk(p);
    }
  };
  for (const root of SNAPSHOT_ROOTS) if (fs.isDirectory(root)) walk(root);
  return {
    entries, cwd: shell.cwd, env: [...shell.environment], aliases: [...shell.aliases],
    functions: [...shell.functions].map(([name, f]) => `${name} () \n${f.source}`), history: [...shell.history],
  };
}

async function restore(s: Snapshot) {
  const fs = shell.fs;
  for (const root of SNAPSHOT_ROOTS) if (fs.isDirectory(root)) for (const name of fs.list(root)) fs.delete(`${root}/${name}`, true);
  for (const [p, kind, mode, owner, , data] of s.entries) {
    if (kind === 'd') fs.mkdir(p, true); else fs.writeBytes(p, data!);
    fs.chmod(p, mode);
    fs.setOwner(p, owner);
  }
  for (const [p, , , , mtime] of [...s.entries].reverse()) fs.setModifiedTime(p, mtime); // children first: writing them touched their parents
  if (s.functions.length) await shell.run(s.functions.join('\n'));
  shell.environment = new Map(s.env);
  shell.aliases = new Map(s.aliases);
  try { shell.cwd = s.cwd; } catch { /* the directory is gone; stay home */ }
  shell.history.length = 0;
  shell.history.push(...s.history);
  shell.lastExitCode = 124; // the call that was stopped
}

/** What the page keeps after a call: the machine, and the library when there is one. */
function report() {
  if (library) post({ t: 'library', tree: library.tree() });
  post({ t: 'snapshot', snapshot: snapshot() });
}

/** Two commands only these pages have: hand a file or folder to the page, which saves it, and ask the page for files. */
function registerTransfers(sh: Shell) {
  sh.register('download', async ctx => {
    if (ctx.args.length !== 1 || ctx.args[0].startsWith('-')) throw new ShellError('usage: download FILE|FOLDER', 2);
    const path = ctx.resolvePath(ctx.args[0]), slash = path.lastIndexOf('/');
    let name = path.slice(slash + 1), from = path;
    const folder = ctx.fs.isDirectory(path);
    if (folder) {
      if (!name) throw new ShellError('/: choose a folder inside it');
      from = `/tmp/.download-${Date.now()}.zip`;
      const code = await ctx.invoke(['bash', '-c', 'cd "$1" && zip -qr "$2" "./$3"', 'download', path.slice(0, slash) || '/', from, name]);
      if (code !== 0) { if (ctx.fs.isFile(from)) ctx.fs.delete(from); throw new ShellError(`${ctx.args[0]}: could not be zipped`); }
      name += '.zip';
    }
    const data = ctx.fs.readBytes(from); // the agent's permissions apply
    if (folder) ctx.fs.delete(from);
    const size = data.length;
    post({ t: 'download', name, data }, [data.buffer as ArrayBuffer]);
    ctx.stdout.write(`download: sent ${name} (${size} bytes) to your browser\n`);
    return 0;
  }, 'Save a file, or a folder as a zip, from this machine to your computer', 'download FILE|FOLDER');
  sh.register('upload', ctx => {
    const folder = ctx.args[0] === '--folder';
    if (ctx.args.length > (folder ? 1 : 0)) throw new ShellError('usage: upload [--folder]', 2);
    post({ t: 'upload', folder });
    ctx.stdout.write(`upload: choose ${folder ? 'a folder' : 'files'} in the window your browser opens; they go to ~\n`);
    return 0;
  }, 'Bring files, or a folder, from your computer to this machine', 'upload [--folder]');
}

self.onmessage = async (e: MessageEvent<ToWorker>) => {
  const m = e.data;
  switch (m.t) {
    case 'init': {
      const machine = m.snapshotZip ? await ShellSnapshot.load(m.snapshotZip) : null;
      shell = new Shell(machine ? { ...m.options, user: machine.user, hostname: machine.hostname } : m.options);
      if (m.library) {
        library = new PretendSite(Object.fromEntries(Object.entries(m.library.tree).map(([p, data]) => data ? [p, data] : [p + '/', null])), 'library', Date.now());
        await shell.mount(libraryPath = m.library.path, library, 'live');
      } else registerTransfers(shell);
      machine?.restore(shell); // after registering, so /usr/bin lists the demo's commands
      if (m.snapshot) await restore(m.snapshot);
      else if (!machine) {
        const agent = shell.fs.as(shell.options.user);
        for (const [p, content] of m.seed ?? []) {
          agent.mkdir(p.slice(0, p.lastIndexOf('/')) || '/', true);
          if (typeof content === 'string') agent.writeText(p, content); else agent.writeBytes(p, content);
        }
      }
      post({ t: 'ready', user: shell.options.user, hostname: shell.options.hostname, home: `/home/${shell.options.user}`, cwd: shell.cwd });
      report();
      break;
    }
    case 'run': {
      // output is batched so a chatty loop doesn't flood the page with one message per write
      let pending: { text: string; stream: 'stdout' | 'stderr' } | null = null, last = Date.now();
      const flush = () => { if (pending) { post({ t: 'out', id: m.id, ...pending }); pending = null; } last = Date.now(); };
      const r = await shell.run(m.command, (text, stream) => {
        if (pending && pending.stream !== stream) flush();
        pending = pending ? { text: pending.text + text, stream } : { text, stream };
        if (Date.now() - last > 50 || pending.text.length > 64 << 10) flush();
      });
      flush();
      // what the site filled in, such as a new item's ID, reaches the files before the next command
      if (library && !shell.pendingChanges(libraryPath).length) await shell.refreshMount(libraryPath);
      post({ t: 'done', id: m.id, stdout: r.stdout, stderr: r.stderr, exitCode: r.exitCode, trailer: r.trailer, cwd: shell.cwd });
      report();
      break;
    }
    case 'put': {
      const home = `/home/${shell.options.user}`, fs = shell.fs.as(shell.options.user); // as the agent: its permissions and the disk cap apply
      const results = m.files.map(([name, data]): PutResult => {
        try {
          const parts = name.split('/');
          if (parts.some(p => !p || p === '.' || p === '..')) throw new ShellError('not a valid file name');
          const path = `${home}/${name}`;
          if (parts.length > 1) fs.mkdir(path.slice(0, path.lastIndexOf('/')), true);
          fs.writeBytes(path, data);
          return { name, path };
        } catch (err) { return { name, error: err instanceof Error ? err.message : String(err) }; }
      });
      post({ t: 'put', id: m.id, results });
      report();
      break;
    }
  }
};
