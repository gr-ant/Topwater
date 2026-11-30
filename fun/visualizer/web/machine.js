// Copyright (c) Grant Miller. Licensed under the MIT License.

// The static visualizer's machine: a port of Machine and Heuristics in ../Program.cs to the TypeScript port of Topwater.
// It takes the library as an argument (`T`, the module topwater.js exports) so worker.js and selftest.mjs can each
// load it from where they find it. Keep it in step with Program.cs: the events it returns have the server's shape.

const MaxOutput = 4000, MaxPreview = 4000, MaxNodes = 20_000, CallMs = 20_000;
const SKIP = new Set(['/proc', '/sys', '/dev']);   // Generated on the fly; not part of the map.
const READERS = new Set(['cat', 'head', 'tail', 'less', 'more', 'grep', 'egrep', 'fgrep', 'rg', 'wc', 'jq', 'awk', 'sed', 'sort', 'uniq', 'cut', 'diff', 'cmp', 'md5sum', 'sha1sum', 'sha256sum', 'file', 'to-markdown', 'nl', 'tac', 'od', 'xxd', 'column', 'paste', 'join', 'comm', 'base64', 'source', '.', 'bash', 'sh', 'yq', 'csvlook', 'strings']);
const COPIERS = new Set(['cp', 'mv', 'ln', 'rsync', 'install']);
const PREFIXES = new Set(['sudo', 'env', 'time', 'nice', 'xargs', 'command', 'exec']);
const ordinal = (a, b) => (a < b ? -1 : a > b ? 1 : 0);
const clip = (s, max) => (s.length <= max ? s : s.slice(0, max) + `\n... [${s.length - max} more characters]`);

export function createMachine(T) {
  const V = T.VirtualFileSystem;
  let shell, seq = 0;

  function demo() {
    const sh = new T.Shell({ hostname: 'sandbox', maxCallDurationMs: CallMs });
    const fs = sh.fs;
    fs.mkdir('/home/agent/project/src', true);
    fs.mkdir('/home/agent/project/docs', true);
    fs.writeText('/home/agent/project/README.md', '# Demo project\n\nA tiny tree to watch the agent work in.\n');
    fs.writeText('/home/agent/project/src/main.py', "print('hello from the virtual machine')\n");
    fs.writeText('/home/agent/project/src/util.py', 'def add(a, b):\n    return a + b\n');
    fs.writeText('/home/agent/project/docs/notes.txt', 'todo: ship the visualizer\n');
    fs.writeText('/home/agent/todo.txt', '1. look around\n2. change things\n');
    fs.setOwner('/home/agent', 'agent', true);
    fs.mkdir('/work');   // A scratch area the agent may write to, outside its home.
    fs.setOwner('/work', 'agent');
    return sh;
  }

  /** The benchmark's arm A machine from the exported fixture: files as [relative path, base64], and setup_repo.sh. */
  async function bench(fixture) {
    const sh = new T.Shell({ hostname: 'sandbox', maxCallDurationMs: CallMs });
    const fs = sh.fs;
    for (const [rel, b64] of fixture.files) {
      const path = '/home/agent/' + (rel.endsWith('.log.txt') ? rel.slice(0, -4) : rel);   // As the benchmark does.
      fs.mkdir(V.getParent(path), true);
      fs.writeBytes(path, Uint8Array.from(atob(b64), c => c.charCodeAt(0)));
    }
    fs.setOwner('/home/agent', 'agent', true);
    fs.mkdir('/work');
    fs.setOwner('/work', 'agent');
    if (fixture.setup) await sh.run('(\n' + fixture.setup + ')');
    return sh;
  }

  /** Every path under / (except the generated ones) with what is needed to spot a change. */
  function walk() {
    const fs = shell.fs;   // shell.fs is the unrestricted view, like AsRoot() in C#.
    const map = new Map([['/', { dir: true, size: 0, modified: 0 }]]);
    const stack = ['/'];
    while (stack.length && map.size < MaxNodes) {   // shortcut: a machine bigger than MaxNodes is cut off, as in Program.cs.
      const dir = stack.pop();
      let names;
      try { names = fs.list(dir); } catch { continue; }
      for (const name of names) {
        const path = dir === '/' ? '/' + name : dir + '/' + name;
        if (SKIP.has(path)) continue;
        let st;
        try { st = fs.stat(path, false); } catch { continue; }
        map.set(path, { dir: st.isDirectory, size: st.isDirectory ? 0 : st.size, modified: st.modified });
        if (st.isDirectory) stack.push(path);
      }
    }
    return map;
  }

  return {
    async reset(fixture) { shell = fixture ? await bench(fixture) : demo(); },

    tree() {
      return { seq, cwd: shell.cwd, nodes: [...walk()].map(([p, e]) => [p, e.dir ? 1 : 0, e.size]) };
    },

    preview(path) {
      try {
        const fs = shell.fs;
        if (fs.isDirectory(path)) return fs.list(path).slice(0, 200).join('\n');
        const bytes = fs.readBytes(path);
        const text = new TextDecoder().decode(bytes.subarray(0, MaxPreview));
        return text.includes('\0') ? `(binary, ${bytes.length} bytes)` : text + (bytes.length > MaxPreview ? `\n... (${bytes.length - MaxPreview} more bytes)` : '');
      } catch (e) { return '(' + e.message + ')'; }
    },

    /** Runs one command, diffs the tree around it and returns the event the server would publish. */
    async run(command, source) {
      const before = walk();
      const cwdBefore = shell.cwd;
      const result = await shell.run(command);   // the shell's own time limit (CallMs) stops runaway commands
      const output = result.toToolOutput(MaxOutput);
      const after = walk();
      const created = [...after.keys()].filter(p => !before.has(p)).sort(ordinal);
      const deleted = [...before.keys()].filter(p => !after.has(p)).sort(ordinal);
      const modified = [...after].filter(([p, e]) => {
        const b = before.get(p);
        return !e.dir && b && (b.dir !== e.dir || b.size !== e.size || b.modified !== e.modified);
      }).map(([p]) => p).sort(ordinal);
      const { reads, arcs } = guess(V, command, cwdBefore, shell.environment.get('HOME') ?? '/home/agent', before, after, result.exitCode === 0);
      const shownReads = reads.filter(p => !created.includes(p) && !modified.includes(p));
      return {
        kind: 'command', seq: ++seq, source,
        command: clip(command, 2000), output, exit: result.exitCode, cwdBefore, cwd: shell.cwd,
        created: created.slice(0, 500).map(p => ({ path: p, dir: after.get(p).dir, size: after.get(p).size })),
        createdMore: Math.max(0, created.length - 500),
        modified: modified.slice(0, 200), deleted: deleted.slice(0, 500),
        reads: shownReads.slice(0, 50), arcs: arcs.slice(0, 50),
      };
    },
  };
}

/** Guesses reads and copy/move arcs from the command text; the tree diff gives the rest. */
export function guess(V, command, cwd, home, before, after, ok) {
  const reads = [], arcs = [];
  const resolve = p => V.normalize(cwd, p === '~' ? home : p.startsWith('~/') ? home + p.slice(1) : p.replaceAll('$HOME', home));
  const addRead = p => { const e = before.get(p) ?? after.get(p); if (e && !e.dir) reads.push(p); };
  // Paths a word names: resolved, with a * or ? in its last part matched against the directory before the command.
  const expand = word => {
    const p = resolve(word), name = V.getName(p);
    if (!name.includes('*') && !name.includes('?')) return [p];
    const dir = V.getParent(p), re = simpleExpression(name);
    return [...before.keys()].filter(k => V.getParent(k) === dir && re.test(V.getName(k))).sort(ordinal).slice(0, 50);
  };
  const tar = args => {
    let flags = args[0].replace(/^-+/, ''), archive = null, target = cwd;
    const files = [];
    for (let i = 0; i < args.length; i++) {
      const a = args[i];
      if (i === 0 || a.startsWith('-')) {
        const f = a.replace(/^-+/, '');
        if (a.startsWith('--file=')) archive = resolve(a.slice(7));
        else if (!a.startsWith('--') && f.endsWith('f') && i + 1 < args.length) archive = resolve(args[++i]);
        else if (a === '-C' && i + 1 < args.length) target = resolve(args[++i]);
        flags += i === 0 ? '' : f;
      } else files.push(...expand(a));
    }
    if (archive === null) return;
    if (flags.includes('c') || flags.includes('r')) files.forEach(s => arcs.push([s, archive, 'tar']));
    else if (flags.includes('x')) arcs.push([archive, target, 'untar']);
    else if (flags.includes('t')) addRead(archive);
  };

  for (const words of simpleCommands(command)) {
    let k = 0;
    while (k < words.length && words[k].includes('=') && !words[k].startsWith('-') && !words[k].startsWith('=')) k++;
    let w = words.slice(k);
    while (w.length && PREFIXES.has(w[0])) w.shift();
    // Input redirections read a file whatever the command is.
    for (let i = 0; i < w.length; i++) if (w[i] === '<' && i + 1 < w.length) addRead(resolve(w[i + 1]));
    w = strip(w);
    if (!w.length) continue;
    const name = w[0], args = w.slice(1);
    const plain = args.filter(a => !a.startsWith('-')).flatMap(expand);
    if (name === 'cd') cwd = args.length === 0 ? home : args[0] === '-' ? cwd : resolve(args[0]);
    else if (READERS.has(name)) plain.forEach(addRead);
    else if (COPIERS.has(name) && plain.length >= 2) {
      const dest = plain[plain.length - 1];
      for (const src of plain.slice(0, -1)) {
        const target = after.get(dest)?.dir && src !== dest ? dest + '/' + V.getName(src) : dest;
        arcs.push([src, target, name === 'install' ? 'cp' : name]);
      }
    } else if (name === 'tar' && args.length) tar(args);
    else if (name === 'zip' && plain.length >= 2) plain.slice(1).forEach(s => arcs.push([s, plain[0], 'zip']));
    else if (name === 'unzip' && plain.length >= 1) {
      const d = args.indexOf('-d');
      arcs.push([plain[0], d >= 0 && d + 1 < args.length ? resolve(args[d + 1]) : cwd, 'unzip']);
    }
  }

  // Only arcs that look real: after a failure, only those whose target exists; a later step of the line may delete it.
  const seen = new Set();
  return {
    reads: [...new Set(reads)],
    arcs: arcs.filter(a => { const k = a.join('\0'); return !seen.has(k) && seen.add(k); })
      .filter(([from, to]) => (ok ? before.has(from) || after.has(from) : after.has(to)))
      .map(([from, to, op]) => ({ from, to, op })),
  };
}

/** A * and ? pattern (\ escapes the next character) as an anchored regex, like .NET's FileSystemName.MatchesSimpleExpression. */
function simpleExpression(pattern) {
  let re = '';
  for (let i = 0; i < pattern.length; i++) {
    const c = pattern[i];
    if (c === '*') re += '[\\s\\S]*';
    else if (c === '?') re += '[\\s\\S]';
    else re += (c === '\\' && i + 1 < pattern.length ? pattern[++i] : c).replace(/[.*+?^${}()|[\]\\/]/g, '\\$&');
  }
  return new RegExp('^' + re + '$');
}

/** Drops output redirections and their targets (the diff sees those writes). */
function strip(w) {
  const r = [];
  for (let i = 0; i < w.length; i++) {
    if (['>', '>>', '<', '2>', '2>>', '&>', '&>>', '>|'].includes(w[i])) i++;
    else if (!w[i].startsWith('2>&') && !w[i].startsWith('>&')) r.push(w[i]);
  }
  return r;
}

/**
 * Splits a command line into simple commands of words: quotes removed, split on ; && || | & newlines and subshell or
 * brace parentheses. shortcut: no $(...) nesting, loops or functions, as in Program.cs.
 */
export function simpleCommands(line) {
  const all = [];
  let words = [], word = '', inWord = false;
  const endWord = () => { if (inWord) words.push(word); word = ''; inWord = false; };
  const endCommand = () => { endWord(); if (words.length) all.push(words); words = []; };
  for (let i = 0; i < line.length && all.length < 200; i++) {
    const c = line[i];
    if (c === "'") {
      inWord = true;
      let end = line.indexOf("'", i + 1);
      if (end < 0) end = line.length;
      word += line.slice(i + 1, end);
      i = end;
    } else if (c === '"') {
      inWord = true;
      for (i++; i < line.length && line[i] !== '"'; i++) {
        if (line[i] === '\\' && i + 1 < line.length) i++;
        word += line[i];
      }
    } else if (c === '\\' && i + 1 < line.length) {
      inWord = true;
      if (line[++i] !== '\n') word += line[i];
    } else if ((';|\n(){}'.includes(c) && !('{}'.includes(c) && inWord))
      || (c === '&' && !(i + 1 < line.length && line[i + 1] === '>') && !(i > 0 && '<>'.includes(line[i - 1])))) {
      endCommand();
    } else if (c === '<' || c === '>') {
      if (word.length > 0 && word !== '2' && word !== '&') endWord();
      inWord = true;
      word += c;
      while (i + 1 < line.length && '>&|'.includes(line[i + 1]) && word.length < 3) word += line[++i];
      if (!(word.endsWith('&') && i + 1 < line.length && /[0-9]/.test(line[i + 1]))) endWord();
    } else if (/\s/.test(c)) {
      endWord();
    } else if (c === '#' && !inWord) {
      while (i + 1 < line.length && line[i + 1] !== '\n') i++;
    } else {
      inWord = true;
      word += c;
    }
  }
  endCommand();
  return all;
}
