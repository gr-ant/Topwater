// Runs the Worker in Cloudflare's local simulator and talks to it as a stranger would. Nothing leaves this computer.
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { mkdtempSync, readdirSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { Client as NewClient, StreamableHTTPClientTransport as NewTransport } from '@modelcontextprotocol/client';
import { Client as OldClient } from '@modelcontextprotocol/sdk/client/index.js';
import { StreamableHTTPClientTransport as OldTransport } from '@modelcontextprotocol/sdk/client/streamableHttp.js';

import { localConfig } from './local-config.mjs';

const PORT = 8798, BASE = `http://127.0.0.1:${PORT}`, state = mkdtempSync(join(tmpdir(), 'topwater-cloud-'));
let server;
async function start(...args) {
  server = spawn('npx', ['wrangler', 'dev', ...localConfig(join(state, 'wrangler.jsonc')), ...args.some(a => a.startsWith('--infer')) ? [] : ['--infer-origin-from-routes=false'], '--port', PORT, '--persist-to', state, '--show-interactive-dev-session=false', ...args], { detached: true, stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, WRANGLER_SEND_METRICS: 'false' } });
  let log = '';
  for (const s of [server.stdout, server.stderr]) s.on('data', d => { log += d; });
  for (let i = 0; i < 150; i++) {
    try { if ((await fetch(`${BASE}/help`)).ok) return; } catch { /* not up yet */ }
    await wait(200);
  }
  throw new Error('the simulator did not start:\n' + log);
}
async function stop() { const gone = new Promise(r => server.once('exit', r)); process.kill(-server.pid, 'SIGTERM'); await gone; }
const wait = ms => new Promise(r => setTimeout(r, ms));
const call = async (url, method = 'GET', body, headers = {}) => {
  const r = await fetch(url, { method, body, headers: { 'cf-connecting-ip': `203.0.113.${++calls % 200}`, ...headers }, duplex: 'half' });
  return { status: r.status, text: await r.text(), exit: r.headers.get('x-exit-code'), headers: r.headers };
};
let calls = 0;
const run = (url, command) => call(url, 'POST', command);
const create = async () => (await call(`${BASE}/new`)).text.trim();
const check = async (name, f) => { await f(); console.log('ok  ', name); };

// stands in for the site, which has the terminal's page at /m/
let up = true;
const site = createServer((q, r) => { r.statusCode = up && ['/m/', '/index.md'].includes(q.url) ? 200 : 404; r.end(q.url === '/index.md' ? '# Topwater' : 'the terminal'); });
await new Promise(r => site.listen(0, '127.0.0.1', r));

// one left from a run that was cut off would be tested instead of this code
assert.equal(await fetch(BASE).then(() => 'in use', () => 'free'), 'free', `port ${PORT}: stop what listens there first`);

try {
  await start('--var', `SITE:http://127.0.0.1:${site.address().port}`);
  await check('plain curl: help, a new machine, files in and out', async () => {
    const curl = (...a) => execFileSync('curl', ['-s', ...a], { encoding: 'utf8' });
    assert.match(curl(`${BASE}/help`), /simulated/);
    const m = curl(`${BASE}/new`).trim();
    assert.match(m, /^http:\/\/127\.0\.0\.1:\d+\/m\/[0-9a-f]{32}$/);
    curl(m, '-d', 'echo "a&b = 100%" > a.txt');
    assert.equal(curl(m, '-d', 'cat a.txt'), 'a&b = 100%\n');
    assert.equal(curl(`${m}/a.txt`), 'a&b = 100%\n');
  });

  await check('a tool that can only open URLs', async () => {
    const open = async url => (await fetch(url, { headers: { accept: 'text/html,*/*' } })).text(); // as many of them ask
    assert.match(await open(`${BASE}/help`), /FIRST, GET A MACHINE/);
    const welcome = await open(`${BASE}/new`), m = welcome.split('\n')[0];
    assert.ok(welcome.includes(`${m}?run=ls`), 'the guide comes with the address');
    assert.equal(await open(`${m}?run=echo "hello world"`), 'hello world\n');
    assert.equal(await open(`${m}/?run=echo "a%26b %23 %2B 100%25"`), 'a&b # + 100%\n');
    assert.equal(await open(`${m}?run=echo x; exit 3`), 'x\n[exit code 3]\n');
    assert.equal(await open(`${m}?run=echo hi > a.txt; echo '//x/../y?z=1' >> a.txt`), '[done, no output]\n');
    assert.equal(await open(`${m}?run=cat a.txt&n=2`), 'hi\n//x/../y?z=1\n');
    assert.equal(await open(`${m}/a.txt`), 'hi\n//x/../y?z=1\n');
    const page = await open(m);
    assert.ok(page.includes(`${m}?run=ls`) && page.includes(`${m}/a.txt`) && /19\d of 200 calls/.test(page) && !page.includes('ADDRESS'), page);
    assert.equal(await open(`${m}?run=`), page, 'no command: the guide again');
    assert.equal((await fetch(`${m}?run=rm a.txt`, { method: 'HEAD' })).status, 200);
    assert.match(await open(`${m}?run=ls`), /a\.txt/, 'HEAD runs nothing');
    assert.equal((await fetch(`${BASE}/m/${'0'.repeat(32)}?run=ls`)).status, 404);
  });

  const a = await create(), b = await create();
  await check('files, variables, functions and the folder stay; machines are apart', async () => {
    await run(a, 'mkdir -p docs && cd docs && echo hi > "my file" && X=5 && f() { echo "f $1"; }');
    assert.equal((await run(a, 'pwd; cat "my file"; echo $X; f 1')).text, '/home/agent/docs\nhi\n5\nf 1\n');
    assert.equal((await run(b, 'pwd; ls; echo "[$X]"')).text, '/home/agent\n[]\n');
  });
  await check('output order, exit codes and errors', async () => {
    const r = await run(a, 'echo one; ls /nope; echo two; exit 3');
    assert.match(r.text, /^one\n.*nope.*\ntwo\n$/s);
    assert.equal(r.exit, '3');
    assert.equal((await run(a, 'echo "unclosed')).exit, '2');
    assert.equal((await run(a, '')).status, 200);
  });
  await check('no command without a machine', async () => {
    for (const r of [await run(`${BASE}/m`, 'echo ran'), await run(`${BASE}/m/`, 'echo ran'), await call(`${BASE}/~?run=echo ran`), await call(`${BASE}/~/?run=echo ran`)]) {
      assert.equal(r.status, 401);
      assert.match(r.text, /\/new/);
      assert.doesNotMatch(r.text, /^ran/m);
    }
  });
  await check('calls at the same time take turns', async () => {
    await Promise.all(Array.from({ length: 20 }, (_, i) => run(b, `echo ${i} >> n`)));
    assert.equal((await run(b, 'sort -n n | uniq | wc -l')).text.trim(), '20');
  });
  await check('binary files come out byte for byte', async () => {
    const bytes = Uint8Array.from({ length: 5000 }, (_, i) => (i * 7) % 256);
    await run(b, `mkdir -p deep/er; echo ${Buffer.from(bytes).toString('base64')} | base64 -d > deep/er/x.bin`);
    const r = await fetch(`${b}/deep/er/x.bin`);
    assert.deepEqual(new Uint8Array(await r.arrayBuffer()), bytes);
    assert.equal((await call(`${b}/none`)).status, 404);
    assert.equal((await call(`${b}/deep`)).status, 404);
  });
  await check('paths stay in the home folder', async () => {
    for (const p of ['..%2f..%2fetc%2fpasswd', 'a%2f..%2fb', '%2fetc%2fpasswd', 'a%00b', '%zz']) {
      assert.equal((await call(`${b}/${p}`)).status, 400, p);
    }
  });
  await check('nothing is served as a page', async () => {
    await run(b, `echo '<script>alert(1)</script>' > x.html`);
    for (const r of [await call(`${b}/x.html`), await run(b, 'cat x.html')]) {
      assert.doesNotMatch(r.headers.get('content-type'), /html/);
      assert.equal(r.headers.get('x-content-type-options'), 'nosniff');
      assert.match(r.headers.get('content-security-policy'), /sandbox/);
    }
  });
  await check('no internet from inside', async () => {
    const r = await run(b, `curl -sS https://example.com; echo "code $?"; curl -sS ${BASE}/help; echo "code $?"`);
    assert.doesNotMatch(r.text, /Example Domain|simulated|code 0/);
  });
  await check('runaway commands end, and the machine still works', async () => {
    const t = Date.now();
    for (const c of ['while true; do :; done', ':(){ :|:& };:', 'x=aaaaaaaaaa; while true; do x=$x$x; done', 'yes', 'sleep 1000', 'f() { f; }; f', 'cat /dev/zero | tr "\\0" a', 'seq 1 99999999 > big']) {
      const t1 = Date.now(), r = await run(b, c);
      console.log('      ', c.slice(0, 40).padEnd(40), r.status, 'exit', r.exit, `${Date.now() - t1} ms`, r.text.length, 'characters');
      assert.ok(Date.now() - t1 < 25_000, c);
      assert.equal((await run(b, 'echo fine')).text, 'fine\n', c);
    }
    assert.ok(Date.now() - t < 120_000);
  });
  await check('a full machine still loads', async () => {
    const full = await create();
    assert.equal((await run(full, 'seq 1 290000 > 1; cp 1 2; ls | wc -l')).text, '2\n');
    assert.match((await run(full, 'cp 1 3')).text, /space/);
    assert.equal((await run(full, 'rm -f 3; sha256sum 1 2 | cut -d" " -f1 | uniq | wc -l')).text, '1\n');
    const many = await create();
    assert.equal((await run(many, 'for i in $(seq 1 1600); do echo $i > f$i; done; ls | wc -l')).text, '1600\n');
    assert.match((await run(many, 'for i in $(seq 1 12000); do : > g$i; done')).text, /Not saved/);
    assert.equal((await run(many, 'ls | wc -l')).text, '1600\n', 'as it was before');
    const vars = await create();
    const wide = 'é€😀'.repeat(900);
    for (const c of ['x=$(seq 1 250000); echo ${#x}', `y='${wide}'; for i in 1 2 3 4 5 6; do y=$y$y; done`, 'for i in $(seq 1 5000); do a[$i]=$i; done', 'for i in $(seq 1 3000); do eval "v$i=1; f$i() { :; }"; done', 'd=/tmp; for i in $(seq 1 300); do d=$d/d; mkdir $d || break; done', 'ln -s loop loop; ln -s / root; touch "$(printf "a\\nb")"', 'trap "echo bye" EXIT; set -- a b; alias ll="ls -l"; cd /tmp; rm -rf ~'])
      { await run(vars, c); assert.match((await run(vars, 'echo loads')).text, /^loads\n/, c.slice(0, 50)); }
    const noisy = () => Buffer.from(crypto.getRandomValues(new Uint8Array(7_500))).toString('hex');
    for (let i = 0; i < 150; i++) await run(vars, `: ${noisy()}`); // the longest commands there can be
    assert.equal((await run(vars, 'echo saved > /tmp/s; cat /tmp/s')).text, 'saved\n', 'old commands do not fill the machine');
  });
  await check('unknown addresses and wrong methods', async () => {
    assert.equal((await run(`${BASE}/m/${'0'.repeat(32)}`, 'ls')).status, 404);
    assert.equal((await call(`${BASE}/m/${'0'.repeat(32)}/x`)).status, 404);
    for (const p of ['admin', 'NEW', 'a'.repeat(31)]) assert.equal((await run(`${BASE}/m/${p}`, 'ls')).status, 404);
    assert.equal((await call(a, 'PATCH', 'x')).status, 405);
    assert.equal((await run(a, 'x'.repeat(1_100_000))).status, 413);
    const long = Array.from({ length: 12_000 }, (_, i) => `line ${i} of a long document, with words and more words on it`).join('\n'); // 700 KB
    assert.equal((await run(a, `cat > long.txt <<'END'\n${long}\nEND\nwc -l < long.txt; tail -c 5 long.txt`)).text, '12000\nn it\n');
    assert.equal((await call(`${a.trim()}/docs/long.txt`)).text.length, long.length + 1);
  });
  await check('Word, Excel and PowerPoint files', async () => {
    const m = await create(), magic = async f => { const r = await fetch(`${m}/${f}`); return [r.headers.get('content-disposition'), new TextDecoder().decode((await r.arrayBuffer()).slice(0, 2))].join(); };
    const made = await run(m, "printf '# Q3 review\\n\\nUp **12%%**.\\n\\n- Nets\\n\\n| a | b |\\n|---|---|\\n| 1 | 2 |\\n' | office create r.docx -");
    assert.match(made.text, /^Created r\.docx .*# Q3 review.*\*\*12%\*\*.*- Nets.*\| 1 \| 2 \|/s);
    assert.match((await run(m, "printf 'Item,Cost,Zip\\nNets,340,01234\\nTotal,=SUM(B2:B2),\\n' > b.csv; office create b.xlsx b.csv")).text, /\| Nets \| 340 \| 01234 \|.*=SUM\(B2:B2\)/s);
    assert.match((await call(`${m}?run=printf '%23 Trip\\n\\n- Boat\\n%23%23 Costs\\n\\n$700\\n' | office create t.pptx -`)).text, /Trip.*- Boat.*Slide 2.*Costs.*\$700/s);
    for (const f of ['r.docx', 'b.xlsx', 't.pptx']) assert.equal(await magic(f), 'attachment,PK', f);
    // a bare value in the JSON counts, and mistakes are said
    assert.match((await run(m, `echo '{"worksheets":[{"name":"B","rows":[["Nets",340]]}]}' | office create j.xlsx -`)).text, /Nets \| 340/);
    for (const [c, said] of [['echo "{" | office create x.docx -', /not valid JSON/], [`echo '{"sections":[{"children":[{"para":1}]}]}' | office create x.docx -`, /Unknown/], ['office create x.odt b.csv', /has to end in/], ['office create x.docx none.md', /No such file/], ['office create x.docx - < /dev/null', /nothing in it/], ['office create /etc/x.docx b.csv', /Permission denied/]]) {
      const r = await run(m, c);
      assert.match(r.text, said, c);
      assert.notEqual(r.exit, '0', c);
    }
    assert.equal((await run(m, 'ls x* 2>/dev/null | wc -l; seq 1 200000 | office create long.docx - | head -c 30')).text.slice(0, 2), '0\n', 'nothing half made');
    assert.match((await run(m, 'seq 1 500 | sed "s/^/# /" | office create t.pptx -')).text, /too many/);
    assert.equal((await run(m, 'echo fine')).text, 'fine\n');
  });
  await check('no uploads', async () => {
    for (const m of ['PUT', 'POST', 'PATCH']) assert.equal((await call(`${b}/up.txt`, m, 'x')).status, 405, m);
    assert.equal((await call(`${b}/up.txt`)).status, 404);
    assert.doesNotMatch((await call(`${BASE}/help`)).text, /-T /);
  });
  await check('crawlers, previews and other sites get nothing; agents do', async () => {
    const status = async headers => (await call(`${BASE}/new`, 'GET', undefined, headers)).status;
    for (const ua of ['Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)', 'GPTBot/1.2', 'Mozilla/5.0 (compatible; ClaudeBot/1.0)', 'CCBot/2.0', 'Bytespider', 'facebookexternalhit/1.1', 'Slackbot-LinkExpanding 1.0', 'Twitterbot/1.0', 'meta-externalagent/1.1']) {
      assert.equal(await status({ 'user-agent': ua }), 403, ua);
      assert.equal((await call(`${b}?run=touch crawled`, 'GET', undefined, { 'user-agent': ua })).status, 403);
    }
    assert.equal(await status({ 'sec-purpose': 'prefetch;prerender' }), 403);
    for (const ua of ['curl/8.5.0', 'python-requests/2.32', 'Mozilla/5.0; compatible; ChatGPT-User/1.0; +https://openai.com/bot', 'Claude-User/1.0', 'axios/1.7']) assert.equal(await status({ 'user-agent': ua }), 200, ua);
    const asBrowser = mode => execFileSync('curl', ['-s', '-o', '/dev/null', '-w', '%{http_code}', '-H', 'sec-fetch-site: cross-site', '-H', `sec-fetch-mode: ${mode}`, '-H', 'cf-connecting-ip: 198.51.100.9', `${BASE}/new`], { encoding: 'utf8' }); // fetch sets these itself
    assert.equal(asBrowser('no-cors'), '403', 'a page elsewhere');
    assert.equal(asBrowser('navigate'), '200', 'a person following a link');
  });
  await check('the first addresses, under /~/, still work', async () => {
    const m = (await call(`${BASE}/~/new`)).text.trim(), old = m.replace('/m/', '/~/');
    assert.equal((await run(old, 'echo hi > f; cat f')).text, 'hi\n');
    assert.equal((await call(`${old}/f`)).text, 'hi\n');
    assert.match((await call(`${BASE}/~/help`)).text, /FIRST, GET A MACHINE/);
    assert.match((await call(`${BASE}/~`)).text, /FIRST, GET A MACHINE/);
    for (const p of ['', '/newsletter', '/new/x', '/help/x', '/machine.js']) assert.equal((await call(BASE + p)).status, 404, `${p} is the site's`);
  });
  await check('the front page comes as Markdown to a program that asks for it', async () => {
    const md = await call(`${BASE}/`, 'GET', undefined, { accept: 'text/markdown, text/html, */*' });
    assert.deepEqual([md.status, md.text, md.headers.get('content-type'), md.headers.get('vary')], [200, '# Topwater', 'text/markdown; charset=utf-8', 'accept']);
    assert.equal((await call(`${BASE}/`, 'GET', undefined, { accept: 'text/html,*/*;q=0.8' })).status, 404, 'a browser gets the site\'s own');
  });
  await check('a person\'s browser gets a terminal, and nothing else does', async () => {
    const browser = { accept: 'text/html,*/*', 'sec-fetch-dest': 'document', 'sec-fetch-mode': 'navigate', 'sec-fetch-site': 'none' };
    const r = await fetch(`${BASE}/new`, { headers: { ...browser, 'cf-connecting-ip': '203.0.113.251' }, redirect: 'manual' }), m = r.headers.get('location');
    assert.equal(r.status, 303);
    assert.match(m, /\/m\/[0-9a-f]{32}$/);
    const shown = await call(m, 'GET', undefined, browser);
    assert.equal(shown.text, 'the terminal');
    assert.match(shown.headers.get('content-type'), /^text\/html/);
    assert.equal(shown.headers.get('referrer-policy'), 'no-referrer');
    assert.match(shown.headers.get('x-robots-tag'), /noindex/);
    assert.match(shown.headers.get('content-security-policy'), /frame-ancestors 'none'/);
    // what a stranger wrote never comes as a page, whoever asks
    await run(m, 'echo "<script>alert(1)</script>" > x.html');
    for (const at of [`${m}/x.html`, `${m}?run=cat x.html`]) assert.doesNotMatch((await call(at, 'GET', undefined, browser)).headers.get('content-type'), /html/, at);
    for (const headers of [{}, { accept: 'text/html,*/*' }]) assert.match((await call(m, 'GET', undefined, headers)).text, /RUN A COMMAND/);
    up = false; // without the site there is still the guide
    assert.match((await call(m, 'GET', undefined, browser)).text, /RUN A COMMAND/);
    up = true;
  });
  await check('JSON for programs', async () => {
    const j = async (url, method, body, more) => { const r = await call(url, method, body, { accept: 'application/json', ...more }); assert.match(r.headers.get('content-type'), /^application\/json/); return [r.status, JSON.parse(r.text)]; };
    const [, { address: m }] = await j(`${BASE}/new`, 'POST');
    assert.deepEqual(await j(m, 'POST', 'printf hi; exit 3'), [200, { output: 'hi', exitCode: 3, cwd: '/home/agent', callsLeft: 199 }]);
    assert.deepEqual(await j(m, 'POST', JSON.stringify({ command: 'echo "é"' }), { 'content-type': 'application/json' }), [200, { output: 'é\n', exitCode: 0, cwd: '/home/agent', callsLeft: 198 }]);
    assert.deepEqual(await j(`${m}?run=mkdir d; cd d; echo hi`), [200, { output: 'hi\n', exitCode: 0, cwd: '/home/agent/d', callsLeft: 197 }]);
    assert.deepEqual(await j(m), [200, { cwd: '/home/agent/d', callsLeft: 196 }]);
    for (const bad of ['ls', '{}', 'null', '{"command":1}']) assert.equal((await j(m, 'POST', bad, { 'content-type': 'application/json' }))[0], 400, bad);
    const [status, { error }] = await j(`${m}/none`);
    assert.ok(status === 404 && /none/.test(error), error);
    assert.deepEqual(await j(m, 'DELETE'), [200, { deleted: true }]);
    assert.equal((await j(m, 'POST', 'ls'))[0], 404);
  });
  for (const [name, Client, Transport] of [['MCP', NewClient, NewTransport], ['MCP, an older client', OldClient, OldTransport]]) await check(name, async () => {
    const client = new Client({ name: 'test', version: '1' }, name === 'MCP' ? { versionNegotiation: { mode: 'auto' } } : undefined);
    await client.connect(new Transport(new URL(`${BASE}/mcp`), { requestInit: { headers: { 'cf-connecting-ip': '203.0.113.250' } } }));
    if (name === 'MCP') assert.equal(client.getNegotiatedProtocolVersion(), '2026-07-28');
    const { tools } = await client.listTools();
    assert.deepEqual(tools.map(t => [t.name, t.inputSchema.required]), [['bash', ['command']]]);
    const bash = async args => { const r = await client.callTool({ name: 'bash', arguments: args }); return [!!r.isError, r.content[0].text]; };
    const [failed, first] = await bash({ command: 'mkdir d; cd d; echo hi > a.txt; cat a.txt' });
    const machine = first.match(/machine: "([^"]+)"/)?.[1];
    assert.ok(!failed && first.startsWith('hi') && machine.startsWith(`${BASE}/m/`), first);
    assert.deepEqual(await bash({ command: 'pwd; cat a.txt', machine }), [false, '/home/agent/d\nhi\n']);
    assert.match((await bash({ command: 'cat none; exit 4', machine: machine.slice(-32) }))[1], /No such file.*exit code 4/s);
    assert.equal((await call(`${machine}/d/a.txt`)).text, 'hi\n');
    assert.ok((await bash({ command: 'seq 1 200000', machine }))[1].length < 100_000, 'shortened for a model');
    assert.match((await bash({ command: 'ls', machine: 'x' })).join(), /^true,There is no such machine/);
    assert.match((await bash({ command: 'ls', machine: '0'.repeat(32) })).join(), /^true,That machine is gone/);
    await client.close();
  });
  await check('MCP: people, other sites, crawlers and broken requests', async () => {
    assert.match((await call(`${BASE}/mcp`)).text, /remote \(Streamable HTTP\) MCP server/);
    const body = JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: 'bash', arguments: { command: 'ls' } } });
    const headers = { 'content-type': 'application/json', accept: 'application/json, text/event-stream' };
    assert.equal((await call(`${BASE}/mcp`, 'POST', body, { ...headers, origin: 'https://elsewhere.example' })).status, 403);
    assert.equal((await call(`${BASE}/mcp`, 'POST', body, { ...headers, 'user-agent': 'GPTBot/1.2' })).status, 403);
    for (const bad of ['', '{', '[]', '{"jsonrpc":"2.0"}', 'x'.repeat(3 << 20)]) { const { status } = await call(`${BASE}/mcp`, 'POST', bad, headers); assert.ok(status >= 400 && status < 500, `${bad.slice(0, 20)} ${status}`); }
    assert.equal((await call(`${BASE}/mcp`, 'GET', undefined, { accept: 'text/event-stream' })).status, 405);
  });
  await check('sqlite3 and api serve: an API from a folder', async () => {
    const m = await create(), j = async (path, method, body, headers) => { const r = await call(`${m}/api${path}`, method, body, headers); assert.match(r.headers.get('content-type'), /^application\/json/, r.text); assert.equal(r.headers.get('x-content-type-options'), 'nosniff'); return [r.status, JSON.parse(r.text)]; };
    const config = { database: 'data.db', endpoints: {
      'GET /orders': { sql: 'select * from orders where sku = :sku' }, 'GET /all': { sql: 'select * from orders' }, 'POST /orders': { sql: 'insert into orders(sku, qty) values (:sku, :qty)' },
      'POST /gone': { sql: 'delete from orders where id = :id returning sku' }, 'GET /big/one': { sql: "select 9007199254740993 b, 1.5 r, x'6869' x, null n, 9e999 i" }, 'GET /long': { sql: "with recursive c(n) as (select 1 union all select n + 1 from c where n < 5000) select n, printf('%1000d', n) t from c" } } };
    await run(m, "mkdir shop; sqlite3 shop/data.db 'create table orders(id integer primary key, sku text not null unique, qty integer check (qty > 0)); create table secret(s); insert into secret values(42)'");
    assert.match((await call(`${m}/api/orders?sku=net`)).text, /serves no API/);
    assert.equal((await call(`${m}/api/orders`, 'POST', '{}')).status, 404);
    await run(m, `cat > shop/api.json <<'END'\n${JSON.stringify(config)}\nEND`);
    const said = await run(m, 'api serve shop');
    assert.ok(said.exit === '0' && /Serving 6 endpoints/.test(said.text) && /POST \/orders +takes sku, qty/.test(said.text), said.text);
    assert.deepEqual(await j('/orders', 'POST', '{"sku":"net","qty":3}', { 'content-type': 'application/json' }), [200, { changes: 1, lastInsertRowid: 1 }]);
    assert.deepEqual(await j('/orders', 'POST', '{"sku":"rod","qty":1}', { 'content-type': 'application/x-www-form-urlencoded' }), [200, { changes: 1, lastInsertRowid: 2 }], 'as curl -d sends it');
    assert.deepEqual(await j('/orders', 'POST', 'sku=a+b%26c&qty=7'), [200, { changes: 1, lastInsertRowid: 3 }]);
    assert.deepEqual(await j('/orders?sku=net&n=2'), [200, [{ id: 1, sku: 'net', qty: 3 }]]);
    assert.deepEqual(await j('/orders/?sku=a%20b%26c'), [200, [{ id: 3, sku: 'a b&c', qty: 7 }]]);
    assert.deepEqual(await j('/gone', 'POST', '{"id":3}'), [200, [{ sku: 'a b&c' }]]);
    assert.deepEqual(await j('/big/one'), [200, [{ b: '9007199254740993', r: 1.5, x: 'aGk=', n: null, i: null }]]);
    assert.equal((await run(m, "sqlite3 shop/data.db 'select count(*) from orders'")).text, '2\n', 'the same file from inside');
    assert.deepEqual((await j('/'))[1].endpoints[0], { method: 'GET', path: '/orders', values: ['sku'] });
    assert.ok((await call(m, 'GET', undefined, { accept: 'application/json' })).text.includes('"serving":true'));

    // what callers send is only ever a value
    const all = async () => (await j('/all'))[1], before = await all();
    for (const evil of ["' or 1=1 --", "'; drop table orders; --", "net' union select 1, s, 2 from secret --", '" or ""="', ':qty', "x'6e6574'", 'net\0', '%', '\\', "');attach 'x' as y;--"]) {
      assert.deepEqual(await j(`/orders?sku=${encodeURIComponent(evil)}`), [200, []], evil);
      const [status, { lastInsertRowid: id }] = await j('/orders', 'POST', JSON.stringify({ sku: evil, qty: 1 }));
      assert.equal(status, 200, evil);
      assert.deepEqual(await j(`/orders?sku=${encodeURIComponent(evil)}`), [200, [{ id, sku: evil, qty: 1 }]], 'kept as it was sent');
      assert.equal((await j('/gone', 'POST', JSON.stringify({ id })))[0], 200);
    }
    for (const [body, status] of [['{"sku":"net","qty":1}', 409], ['{"sku":"z","qty":-1}', 409], ['{"sku":null,"qty":1}', 409], ['{"qty":1}', 400], ['', 400], ['[1]', 400], ['{', 400], ['{"sku":{"a":1},"qty":1}', 400], ['{"sku":["a"],"qty":1}', 400], ['{"__proto__":{"sku":"p","qty":1}}', 400], ['{"SKU":"p","qty":1}', 400], [`{"sku":"${'x'.repeat(1_100_000)}","qty":1}`, 413], ['{"sku":' + '['.repeat(50_000), 400]]) {
      assert.equal((await j('/orders', 'POST', body, { 'content-type': 'application/json' }))[0], status, body.slice(0, 40));
    }
    for (const p of ['/none', '/orders/x', '/constructor', '/__proto__', '/ORDERS']) assert.equal((await j(p))[0], 404, p);
    assert.equal((await j('/gone'))[0], 405);
    for (const p of ['/..%2f..%2fetc%2fpasswd', '/../shop/api.json%00']) assert.notEqual((await call(`${m}/api${p}`)).status, 200, p);
    assert.equal((await call(`${m}/api/orders`, 'DELETE')).status, 405);
    assert.equal((await j('/long'))[0], 503);
    assert.deepEqual(await all(), before, 'none of it changed anything');
    assert.equal((await call(`${m}/shop/api.json`)).status, 200, 'files still come out');

    // what api.json may hold
    const refused = async (endpoints, why, database = 'data.db') => {
      await run(m, `cat > shop/api.json <<'END'\n${typeof endpoints === 'string' ? endpoints : JSON.stringify({ database, endpoints })}\nEND`);
      const r = await run(m, 'api serve shop');
      assert.ok(r.exit === '1' && why.test(r.text), `${JSON.stringify(endpoints)}: ${r.text}`);
      assert.ok((await j('/all'))[0] >= 400);
    };
    const get = sql => ({ 'GET /all': { sql } });
    for (const sql of ['delete from orders', 'insert into orders(sku) values(1)', 'drop table orders', "attach 'x.db' as x", 'pragma user_version', 'create table x(a)', 'begin', 'vacuum', 'with x as (select 1) delete from orders']) await refused(get(sql), /can only run a select/);
    await refused({ 'POST /all': { sql: 'drop table orders' } }, /can only run/);
    await refused(get('select 1; drop table orders'), /one SQL statement/);
    await refused(get('select 1; select'), /syntax|incomplete/);
    await refused(get('select ?'), /name/);
    await refused(get('select * from nosuch'), /no such table/);
    await refused(get(''), /no SQL/);
    await refused({ 'PUT /x': { sql: 'select 1' } }, /not an endpoint/);
    await refused({ 'GET /../x': 1 }, /not an endpoint|needs "sql"/);
    await refused({}, /from 1 to/);
    await refused('{', /not valid JSON/);
    await refused('[]', /needs "database"/);
    await refused(get('select 1'), /no database/, 'none.db');
    await refused(get('select * from orders'), /not a database/, 'api.json');
    await run(m, `cat > shop/api.json <<'END'\n${JSON.stringify(config)}\nEND`);
    assert.deepEqual(await all(), before);

    assert.match((await run(m, 'api')).text, /^Serving \/home\/agent\/shop/);
    assert.match((await run(m, 'api stop')).text, /^Stopped/);
    assert.equal((await call(`${m}/api/all`)).status, 404);
    assert.equal((await run(m, 'api serve')).exit, '2');
    assert.match((await call(`${m}?run=api --help`)).text, /usage: api serve FOLDER/);
  });
  await check('the example in api --help works as it is written', async () => {
    const m = await create(), help = (await run(m, 'api --help')).text;
    const steps = help.slice(help.indexOf('  mkdir shop'), help.indexOf('Then:')).replaceAll(/^  /gm, '');
    assert.equal((await run(m, steps)).exit, '0');
    const [post, get] = help.match(/^  curl .*$/gm);
    const curl = line => execFileSync('sh', ['-c', line.replace('curl', 'curl -s').replace('ADDRESS', m)], { encoding: 'utf8' });
    assert.equal(curl(post), '{"changes":1,"lastInsertRowid":1}\n');
    assert.equal(curl(get), '[{"id":1,"sku":"net","qty":3}]\n');
    const url = help.match(/ADDRESS(\?run=sqlite3 .*)$/m)[1]; // for a tool that can only open URLs
    assert.equal((await call(m + url)).text, '[done, no output]\n');
    assert.equal(JSON.parse(curl(get)).length, 2);
    // what it says besides
    await run(m, `sqlite3 shop/data.db 'create table notes(id integer primary key, "order" integer references orders(id), text)'
cat > shop/api.json <<'END'
${JSON.stringify({ database: 'data.db', endpoints: { 'GET /some': { sql: "select id from orders where :sku = '' or sku = :sku" }, 'POST /notes': { sql: 'insert into notes("order", text) values (:order, :text)' }, 'POST /drop': { sql: 'delete from orders where id = :id' } } })}
END`);
    const api = async (path, body) => { const r = await call(`${m}/api${path}`, body ? 'POST' : 'GET', body); return [r.status, r.text]; };
    assert.deepEqual(await api('/some?sku='), [200, '[{"id":1},{"id":2}]\n']);
    assert.deepEqual(await api('/some?sku=x'), [200, '[]\n']);
    assert.equal((await api('/some'))[0], 400);
    assert.equal((await api('/notes', '{"order":1,"text":"a"}'))[0], 200);
    assert.deepEqual(await api('/notes', '{"order":99,"text":"a"}'), [409, '{"error":"FOREIGN KEY constraint failed"}\n']);
    assert.equal((await api('/drop', '{"id":1}'))[0], 409, 'a row that others refer to');
    assert.match((await api('/drop', '{"id":77}'))[1], /"changes":0/);
  });
  await check('a machine takes 200 calls', async () => {
    const m = await create();
    await run(m, 'echo x > f');
    for (let i = 0; i < 99; i++) { await run(m, 'true'); await call(`${m}/f`); }
    assert.equal((await run(m, 'echo last')).text, 'last\n');
    assert.equal((await run(m, 'echo over')).status, 429);
    assert.equal((await call(`${m}/f`)).status, 429);
  });
  await check('delete', async () => {
    assert.equal((await call(b, 'DELETE')).text, 'Deleted.\n');
    assert.equal((await run(b, 'ls')).status, 404);
    assert.equal((await call(b, 'DELETE')).status, 404);
  });
  await check('what is stored gives away neither files nor addresses', async () => {
    await run(a, 'echo FINDME-plain > ~/secret');
    const id = a.slice(-32);
    for (const f of readdirSync(join(state, 'v3/do'), { // the simulator's own request log is elsewhere, and only here
      recursive: true, withFileTypes: true })) {
      if (!f.isFile()) continue;
      const data = readFileSync(join(f.parentPath, f.name)).toString('latin1');
      assert.ok(!data.includes('FINDME') && !data.includes(id) && !f.name.includes(id), f.name);
    }
  });
  await check('limits per network', async () => {
    const from = { 'cf-connecting-ip': '2001:db8:1:2::1' }, codes = [];
    await wait(Math.max(0, Date.now() % 60_000 - 50_000) && 60_000 - Date.now() % 60_000); // the count starts over with each minute
    for (let i = 0; i < 8; i++) codes.push((await call(`${BASE}/new`, 'GET', undefined, { 'cf-connecting-ip': `2001:db8:1:2::${i + 1}` })).status);
    assert.equal(codes.filter(c => c === 429).length, 3, codes.join());
    assert.equal((await call(`${BASE}/new`, 'GET', undefined, { 'cf-connecting-ip': '2001:db8:1:3::1' })).status, 200);
    assert.equal((await call(a, 'POST', 'ls', from)).status, 200);
  });

  await stop();
  await start();
  await check('machines survive a restart', async () => assert.equal((await run(a, 'cat ~/secret')).text, 'FINDME-plain\n'));

  await stop();
  await start('--infer-origin-from-routes=true'); // the Worker then sees http://tpwtr.com, as from `curl tpwtr.com/new`
  await check('without https: a machine, but no commands or files', async () => {
    const bare = (path, method, body, headers) => fetch(`${BASE}${path}`, { method, body, redirect: 'manual', headers: { 'cf-connecting-ip': '192.0.2.77', ...headers } });
    const made = (await (await bare('/new')).text()).trim();
    assert.match(made, /^https:\/\/tpwtr\.com\/m\/[0-9a-f]{32}$/);
    assert.match(await (await bare('/help')).text(), /https:\/\/tpwtr\.com\/new/);
    const at = made.slice('https://tpwtr.com'.length);
    for (const r of [await bare(at, 'POST', 'echo hi'), await bare(`${at}?run=ls`), await bare(`${at}/a.txt`), await bare(at), await bare('/new', 'GET', undefined, { accept: 'text/html' })]) {
      assert.equal(r.status, 308); // the simulator rewrites Location, so where it points can only be seen online
      assert.match(await r.text(), /^Nothing was done/);
    }
  });

  await stop();
  await start('--var', 'KEEP_MS:3000', '--var', 'KEEP_SERVING_MS:12000', '--var', 'API_CALLS:12', '--var', 'NEW_PER_NETWORK:3', '--var', 'NEW_PER_DAY:70', '--var', 'MCP_PER_DAY:5');
  await check('a machine past its time is refused before its alarm deletes it', async () => {
    await wait(3000); // its alarm is still minutes away
    assert.equal((await run(a, 'cat ~/secret')).status, 404);
    assert.equal((await call(`${a}/secret`)).status, 404);
  });
  await check('an unused machine is deleted', async () => {
    const c = await create();
    for (let i = 0; i < 4; i++) { await wait(1200); assert.equal((await run(c, 'echo used')).text, 'used\n'); } // use keeps it
    await wait(6500);
    assert.equal((await run(c, 'echo used')).status, 404);
  });
  await check('a machine that serves an API is kept longer, and has its own limit', async () => {
    const m = (await call(`${BASE}/mcp`, 'POST', JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: 'bash', arguments: { command: `mkdir s; sqlite3 s/d.db 'create table t(a)'; echo '{"database":"d.db","endpoints":{"GET /t":{"sql":"select count(*) n from t"},"POST /t":{"sql":"insert into t values(:a)"}}}' > s/api.json; api serve s` } } }), { 'content-type': 'application/json', accept: 'application/json, text/event-stream', 'cf-connecting-ip': '198.51.100.19' })).text.match(/http[^"\\]*\/m\/[0-9a-f]{32}/)[0];
    await wait(5000);
    assert.equal((await call(`${m}/api/t`)).status, 200, 'past the 3 seconds of other machines');
    assert.equal((await call(`${m}/api/t`, 'POST', '{"a":1}')).status, 200);
    for (let i = 0; i < 3; i++) { await wait(5000); assert.equal((await call(`${m}/api/t`)).text, '[{"n":1}]\n', 'use keeps it'); }
    for (let i = 0; i < 7; i++) assert.equal((await call(`${m}/api/t`)).status, 200);
    assert.equal((await call(`${m}/api/t`)).status, 429);
    await wait(14_000);
    assert.equal((await call(`${m}/api/t`)).status, 404);
  });
  await check('limits per day', async () => {
    // three of MCP's five went to the checks above
    const tool = async ip => (await call(`${BASE}/mcp`, 'POST', JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: 'bash', arguments: { command: 'echo ran' } } }), { 'content-type': 'application/json', accept: 'application/json, text/event-stream', 'cf-connecting-ip': ip })).text;
    assert.match(await tool('198.51.100.20'), /ran/);
    assert.match(await tool('198.51.100.21'), /ran/);
    assert.match(await tool('198.51.100.22'), /all given out/, 'the share of MCP');
    const codes = [], make = async ip => (await call(`${BASE}/new`, 'GET', undefined, { 'cf-connecting-ip': ip })).status;
    for (let i = 0; i < 4; i++) codes.push(await make('198.51.100.7'));
    assert.deepEqual(codes, [200, 200, 200, 429], 'one network');
    let last, made = 0;
    for (let i = 0; i < 71 && (last = await make(`198.51.101.${i}`)) === 200; i++) made++;
    assert.equal(last, 429, 'everyone');
    console.log('       made before the day was full:', made);
  });
  console.log('all checks passed');
} finally {
  await stop().catch(() => {});
  site.close();
  rmSync(state, { recursive: true, force: true });
}
