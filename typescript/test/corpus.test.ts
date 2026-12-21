// The shared corpus (../../tests/corpus/*.jsonl, recorded from real bash and GNU tools; see its README).
// Cases this port cannot pass yet are listed with a reason in tests/corpus/skip/typescript.json.
import { describe, it, expect } from 'vitest';
import { readFileSync, readdirSync } from 'node:fs';
import { Shell } from '../src/index.js';
import { addSqlite } from '../src/sqlite/index.js';

const dir = new URL('../../tests/corpus/', import.meta.url).pathname;
type Case = { id: string; script: string; setup?: string; stdout?: string; toolOutput?: string; exitCode?: number | null; quiet?: boolean | null };
const areas: Record<string, Case[]> = {};
for (const f of readdirSync(dir).filter(f => f.endsWith('.jsonl')).sort())
  areas[f.replace(/\.jsonl$/, '')] = readFileSync(dir + f, 'utf8').split('\n').filter(l => l.trim()).map(l => JSON.parse(l));
const skips: Record<string, string> = JSON.parse(readFileSync(dir + 'skip/typescript.json', 'utf8'));

// Commands this port does not have, from spec/commands: `ports` without "ts", or opt-in (`enabledBy`); sqlite3 is turned on for its own area.
const specDir = new URL('../../spec/commands/', import.meta.url).pathname;
const absent = new Set<string>();
for (const f of readdirSync(specDir).filter(f => f.endsWith('.json'))) {
  const d = JSON.parse(readFileSync(specDir + f, 'utf8'));
  if ((d.ports && !d.ports.includes('ts')) || (d.enabledBy && d.name !== 'sqlite3')) absent.add(d.name);
}
// words that may precede the command word of a simple command
const wrappers = new Set(['!', 'if', 'then', 'do', 'else', 'elif', 'while', 'until', 'time', 'exec', 'sudo', 'xargs', 'env', 'nohup', 'timeout']);
const shebang = /#!(?:\/\S*\/)?(?:env\s+)?([\w.+-]+)/g;
const simple = /(?:^|[;&|(){}`\n]|\$\()[ \t]*([^\s;&|(){}`]+(?:[ \t]+[^\s;&|(){}`]+)*)/g;

/** The first command of the case's setup or script that this port lacks, or undefined. A rough read of the text: it only
 *  counts a word that starts a command (after `;`, `|`, `&&`, `$(`, a newline, ... and wrappers like `xargs`), or a `#!` interpreter. */
function absentCommand(c: Case): string | undefined {
  for (const text of [c.setup ?? '', c.script]) {
    for (const m of text.matchAll(shebang)) if (absent.has(m[1])) return m[1];
    for (const m of text.matchAll(simple)) {
      const words = m[1].split(/\s+/);
      while (words.length && (wrappers.has(words[0]) || /^\w+=/.test(words[0]) || /^\d/.test(words[0]))) words.shift();
      if (words.length && absent.has(words[0])) return words[0];
    }
  }
  return undefined;
}

it('the skip list names only real cases or areas', () => {
  const ids = new Set(Object.values(areas).flat().map(c => c.id));
  expect(Object.keys(skips).filter(k => !ids.has(k) && !(k in areas))).toEqual([]);
});

for (const [area, cases] of Object.entries(areas)) {
  describe(area, () => {
    for (const c of cases) {
      const name = `${c.id} ${c.script.slice(0, 60).replace(/\n/g, '\\n')}`;
      const cmd = absentCommand(c);
      const reason = skips[c.id] ?? skips[area] ?? (cmd ? `${cmd} is not in this port (spec ports/enabledBy)` : undefined);
      if (reason) { it.skip(`${name} [skipped: ${reason}]`, () => {}); continue; }
      it(name, async () => {
        const sh = new Shell();
        if (area === 'sqlite3') addSqlite(sh);
        await sh.run('mkdir -p /tmp/w && cd /tmp/w && hash -r');
        if (c.setup != null) await sh.run(c.setup);
        const r = await sh.run(c.script);
        if (c.toolOutput != null) return expect(r.toToolOutput()).toBe(c.toolOutput);
        expect(r.stdout).toBe(c.stdout);
        if (typeof c.exitCode === 'number') expect(r.exitCode, `stderr: ${r.stderr}`).toBe(c.exitCode);
        if (typeof c.quiet === 'boolean') expect(r.stderr.length === 0, `bash ${c.quiet ? 'wrote nothing to' : 'wrote to'} stderr; this shell wrote: ${r.stderr}`).toBe(c.quiet);
      }, 30_000);
    }
  });
}
