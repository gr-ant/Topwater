// Copyright (c) Grant Miller. Licensed under the MIT License.

// The static machine's version of ../SelfTest.cs: the same checks against machine.js on the TypeScript port.
//   cd typescript && npm run build:browser && node ../fun/visualizer/web/selftest.mjs
import * as T from '../../../typescript/dist-browser/topwater.js';
import { createMachine, simpleCommands } from './machine.js';
import { exportEpisodes } from './episodes.mjs';

const machine = createMachine(T);
await machine.reset(null);
let failures = 0;
const check = (ok, what) => { console.log((ok ? 'ok    ' : 'FAIL  ') + what); failures += ok ? 0 : 1; };
const paths = (e, name) => e[name].map(x => (typeof x === 'string' ? x : x.path));
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);

let e = await machine.run('mkdir -p /work/a && echo hi > /work/a/x.txt && cp /work/a/x.txt /tmp/ && cd /work/a && rm /tmp/x.txt', 'test');
check(same(paths(e, 'created'), ['/work/a', '/work/a/x.txt']), 'created /work/a and x.txt');
check(e.deleted.length === 0, 'the copy made and removed in one line leaves no deletion');
check(e.arcs.some(a => a.to === '/tmp/x.txt'), 'cp arc to /tmp/x.txt');
check(e.cwd === '/work/a', 'cwd follows cd');

e = await machine.run('cat x.txt ~/todo.txt | wc -l; echo more >> x.txt', 'test');
check(same(e.modified, ['/work/a/x.txt']), 'append is a write');
check(same(e.reads, ['/home/agent/todo.txt']), 'cat reads todo.txt (x.txt counts as written)');

e = await machine.run('mv x.txt y.txt && cp nothere.txt /tmp/', 'test');
check(e.arcs.length === 1, 'failed cp draws no arc, mv still does');
check(same(e.deleted, ['/work/a/x.txt']) && same(paths(e, 'created'), ['/work/a/y.txt']), 'mv is a delete plus a create');

e = await machine.run('cd ~ && tar -czf /tmp/p.tgz project && mkdir -p /work/r && tar -xzf /tmp/p.tgz -C /work/r', 'test');
check(e.arcs.some(a => a.op === 'tar') && e.arcs.some(a => a.op === 'untar'), 'tar and untar arcs');
check(paths(e, 'created').includes('/work/r/project/src/main.py'), 'extracted files appear');

const words = simpleCommands('a \'b c\' "d\\"e" > f 2>&1 | g; h && i # j');
check(words.length === 4 && same(words[0], ['a', 'b c', 'd"e', '>', 'f', '2>&1']), 'splitting and quoting');

// The static extras: the exported episodes and the benchmark machine built from them.
const data = exportEpisodes(new URL('../../..', import.meta.url).pathname);
const saved = data.episodes.filter(x => !x.fixture), bench = data.episodes.filter(x => x.fixture);
check(bench.length === 4 && bench.every(x => x.commands.length), 'four benchmark episodes export');
check(saved[0].title.startsWith('Demo tour') && saved.filter(x => x.autoplay).length === 1, 'the tour and one autoplayed saved run export');
await machine.reset(data.fixture);
e = await machine.run('git -C ~/repo log --oneline | wc -l; ls ~/logs', 'test');
check(e.output.startsWith('9\napp.log'), 'the benchmark machine has its repository and fixtures');

console.log(failures === 0 ? 'all passed' : `${failures} failed`);
process.exit(failures === 0 ? 0 : 1);
