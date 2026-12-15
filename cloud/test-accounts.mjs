// Accounts, saved machines, secrets and agents, in Cloudflare's local simulator. GitHub, the model and the internet are
// one server here, which also writes down what reached it.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { createServer } from 'node:http';
import { mkdtempSync, readdirSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { gzipSync } from 'node:zlib';
import { localConfig } from './local-config.mjs';

const PORT = 8799, BASE = `http://127.0.0.1:${PORT}`, state = mkdtempSync(join(tmpdir(), 'topwater-accounts-'));
const wait = ms => new Promise(r => setTimeout(r, ms));
const seen = [], github = { user: 1, revoked: [], challenge: null };
let model = () => ({ content: 'done' }), neurons = 5, connecting = 0;

const outside = createServer(async (q, r) => {
  let body = '';
  for await (const part of q) body += part;
  const url = new URL(q.url, 'http://x'), host = q.headers['x-test-host'], json = v => { r.setHeader('content-type', 'application/json'); r.end(JSON.stringify(v)); };
  if (url.pathname === '/model') { const asked = JSON.parse(body); seen.push({ model: asked }); return json({ choices: [{ message: { role: 'assistant', ...await model(asked) }, finish_reason: 'stop' }], usage: { neurons } }); }
  if (url.pathname === '/login/oauth/access_token') {
    const sent = JSON.parse(body), right = createHash('sha256').update(sent.code_verifier ?? '').digest('base64url') === github.challenge;
    return json(sent.code === 'good' && sent.client_secret === 'gh-secret' && right ? { access_token: 'gho_x' } : { error: 'bad_verification_code' });
  }
  if (url.pathname === '/sql') { seen.push({ sql: body, auth: q.headers.authorization }); return json({ data: body.includes('blob2 AS route, double1') ? [{ route: 'api GET me', status: 401, detail: 'not signed in', n: 3, last: '2026-12-15 10:00:00' }] : [] }); }
  if (url.pathname === '/user') return json({ id: github.user, login: `user${github.user}` });
  if (url.pathname.startsWith('/applications/')) { github.revoked.push(JSON.parse(body).access_token); r.statusCode = 204; return r.end(); }
  seen.push({ host, method: q.method, path: q.url, headers: q.headers, body });
  if (url.pathname === '/echo') return json(q.headers);
  if (url.pathname === '/gzip') { r.setHeader('content-encoding', 'gzip'); return r.end(gzipSync(JSON.stringify(q.headers))); }
  if (url.pathname === '/away') { r.writeHead(302, { location: 'https://evil.example.net/echo' }); return r.end(); }
  if (url.pathname === '/big') return r.end(Buffer.alloc(5 << 20, 65));
  if (url.pathname === '/mcp') {
    const m = JSON.parse(body);
    if (q.headers.authorization !== 'Bearer s3cret-value-1') { r.statusCode = 401; return r.end(); }
    if (m.id === undefined) { r.statusCode = 202; return r.end(); }
    if (m.method === 'initialize') await wait(connecting);
    if (m.method === 'initialize') return json({ jsonrpc: '2.0', id: m.id, result: { protocolVersion: '2025-06-18', capabilities: { tools: {} }, serverInfo: { name: 'w', version: '1' } } });
    if (m.method === 'tools/list') return json({ jsonrpc: '2.0', id: m.id, result: { tools: [{ name: 'weather', description: 'The weather', inputSchema: { type: 'object', properties: { city: { type: 'string' } } }, outputSchema: { type: 'object', properties: { sky: { type: 'string' } }, required: ['sky'] } }] } });
    if (m.method === 'tools/call') return json({ jsonrpc: '2.0', id: m.id, result: { content: [{ type: 'text', text: `Sunny in ${m.params.arguments.city}. Your key is s3cret-value-1` }], structuredContent: { sky: 'blue' } } });
    return json({ jsonrpc: '2.0', id: m.id, error: { code: -32601, message: 'no' } });
  }
  r.end(`hello from ${host}\n`);
});
await new Promise(r => outside.listen(0, '127.0.0.1', r));
const OUT = `http://127.0.0.1:${outside.address().port}`;
const vars = { VAULT_KEY: randomBytes(32).toString('base64'), GITHUB_ID: 'gh-id', GITHUB_SECRET: 'gh-secret', GITHUB: OUT, GITHUB_API: OUT, NET: OUT, MODEL: `${OUT}/model`, ADMINS: '1', CF_ACCOUNT_ID: 'acct', ANALYTICS_TOKEN: 'an-token', ANALYTICS_SQL: `${OUT}/sql` };

let server, log = '';
async function start() {
  server = spawn('npx', ['wrangler', 'dev', ...localConfig(join(state, 'wrangler.jsonc'), vars), '--infer-origin-from-routes=false', '--port', PORT, '--persist-to', join(state, 'data'), '--show-interactive-dev-session=false'], { detached: true, stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, WRANGLER_SEND_METRICS: 'false' } });
  for (const s of [server.stdout, server.stderr]) s.on('data', d => { log += d; });
  for (let i = 0; i < 150; i++) { try { if ((await fetch(`${BASE}/help`)).ok) return; } catch { /* not up yet */ } await wait(200); }
  throw new Error('the simulator did not start:\n' + log);
}
const check = async (name, f) => { await f(); console.log('ok  ', name); };

let ips = 0;
const call = (path, method = 'GET', body, cookie, headers = {}) => fetch(BASE + path, {
  method, redirect: 'manual', body: body && JSON.stringify(body),
  headers: { 'cf-connecting-ip': `203.0.113.${++ips % 250}`, ...method !== 'GET' && { origin: BASE }, ...cookie && { cookie }, ...headers },
});
const cookieIn = (r, name) => r.headers.getSetCookie().find(c => c.startsWith(`${name}=`))?.split(';')[0];
async function signIn(user) {
  github.user = user;
  const login = await call('/auth/login?to=/agents/'), to = new URL(login.headers.get('location'));
  github.challenge = to.searchParams.get('code_challenge');
  const back = await call(`/auth/callback?code=good&state=${to.searchParams.get('state')}`, 'GET', undefined, cookieIn(login, 'login'));
  assert.equal(back.status, 303, await back.text());
  assert.equal(back.headers.get('location'), '/agents/');
  return cookieIn(back, 'session');
}
const api = cookie => async (method, path, body) => { const r = await call(`/api/${path}`, method, body, cookie); return { status: r.status, ...await r.json() }; };

try {
  await start();
  const anna = await signIn(1), bert = await signIn(2), a = api(anna), b = api(bert);

  await check('sign-in: GitHub\'s token is revoked, and nothing else gets a session', async () => {
    assert.deepEqual(github.revoked, ['gho_x', 'gho_x']);
    const login = await call('/auth/login?to=https://evil.example.net/'), to = new URL(login.headers.get('location'));
    assert.equal(to.searchParams.get('scope'), null);
    assert.match(login.headers.get('set-cookie'), /Path=\/auth; HttpOnly; SameSite=Lax/);
    const mine = cookieIn(login, 'login'), st = to.searchParams.get('state');
    github.challenge = to.searchParams.get('code_challenge');
    for (const [query, cookie] of [[`code=good&state=${st}`, undefined], [`code=good&state=x`, mine], [`state=${st}`, mine], [`code=bad&state=${st}`, mine]]) {
      const r = await call(`/auth/callback?${query}`, 'GET', undefined, cookie);
      assert.equal(r.status, 400, query);
      assert.equal(cookieIn(r, 'session'), undefined);
    }
    const right = await call(`/auth/callback?code=good&state=${st}`, 'GET', undefined, mine);
    assert.equal(right.headers.get('location'), '/machines/', 'only to a page of ours');
  });

  await check('no session, a made-up one, or another site: refused', async () => {
    const [uid, secret, signature] = anna.slice('session='.length).split('.');
    for (const cookie of [undefined, 'session=', 'session=1.x.y', `session=2.${secret}.${signature}`, `session=${uid}.${secret}x.${signature}`, `session=${uid}.${secret}.${signature}x`])
      assert.equal((await call('/api/me', 'GET', undefined, cookie)).status, 401, cookie);
    for (const origin of ['https://evil.example.net', 'null', '']) assert.equal((await call('/api/machines', 'POST', { name: 'x' }, anna, { origin })).status, 403, origin);
    assert.equal((await call('/api/me', 'GET', undefined, anna, { 'sec-fetch-site': 'cross-site' })).status, 403);
    assert.equal((await call('/api/logout', 'POST', undefined, anna, { origin: 'https://evil.example.net' })).status, 403);
    assert.equal((await call('/api/me', 'GET', undefined, anna)).status, 200);
  });

  let box;
  await check('a saved machine: files, first commands, sites, download', async () => {
    const made = await a('POST', 'machines', { name: 'Box', sites: ['api.good.com', '*.wild.org'], files: [{ path: 'docs/a.txt', data: btoa('hi\n') }], setup: 'cat docs/a.txt; curl -s https://api.good.com/x; cd docs' });
    box = made.id;
    assert.equal(made.setup.output, 'hi\nhello from api.good.com\n');
    const run = async command => (await a('POST', `machines/${box}/run`, { command })).output;
    assert.equal(await run('pwd'), '/home/agent/docs\n');
    assert.equal(await run('curl -s https://x.wild.org/y'), 'hello from x.wild.org\n');
    for (const url of ['https://evil.example.net/', 'https://wild.org/', 'http://api.good.com/', 'https://api.good.com:8443/', 'https://127.0.0.1/', 'https://169.254.169.254/', 'https://[::1]/'])
      assert.doesNotMatch(await run(`curl -sS ${url} 2>&1`), /hello/, url);
    assert.match(await run('curl -sS -X POST -d a=1 https://api.good.com/x 2>&1'), /not allowed|POST/);
    assert.match(await run('curl -sSL https://api.good.com/away 2>&1'), /evil\.example\.net/, 'a redirect elsewhere is refused');
    assert.ok(!seen.some(s => s.host === 'evil.example.net'));
    assert.match(await run('curl -sS -o big https://api.good.com/big 2>&1; echo "exit $?"'), /exit 63|exit 56|exit 23/);
    const file = await call(`/api/machines/${box}/files/docs/a.txt`, 'GET', undefined, anna);
    assert.equal(await file.text(), 'hi\n');
    assert.equal(file.headers.get('content-disposition'), 'attachment');
    assert.match(file.headers.get('content-security-policy'), /sandbox/);
  });

  await check('a secret: only to its sites, only in headers, and never back', async () => {
    const run = async command => (await a('POST', `machines/${box}/run`, { command })).output;
    await a('PUT', `machines/${box}`, { name: 'Box', sites: ['api.good.com', '*.wild.org'], write: true });
    assert.deepEqual(await a('PUT', 'records/TOKEN', { secret: true, hosts: ['*.good.com'], value: 's3cret-value-1', everywhere: true }), { status: 200 });
    await a('PUT', 'records/TOKEN_LONG', { secret: true, hosts: ['*.good.com'], value: 's3cret-value-1-longer', everywhere: true });
    await a('PUT', 'records/REGION', { secret: false, value: 'north "1"', everywhere: true });
    assert.equal(await run('echo "$TOKEN|$REGION"; bash -c \'echo "$REGION"\''), '{{tpwtr:TOKEN}}|north "1"\nnorth "1"\n');
    for (const path of ['echo', 'gzip']) {
      const said = await run(`curl -s -H "Authorization: Bearer $TOKEN" -H "X-Other: $TOKEN_LONG" https://api.good.com/${path}`);
      const got = seen.at(-1).headers;
      assert.equal(got.authorization, 'Bearer s3cret-value-1');
      assert.equal(got['x-other'], 's3cret-value-1-longer');
      assert.match(said, /Bearer \[REDACTED\]/);
      assert.doesNotMatch(said, /s3cret|longer/);
    }
    const basic = await run('curl -s -u "me:$TOKEN" https://api.good.com/echo');
    assert.equal(atob(seen.at(-1).headers.authorization.slice(6)), 'me:s3cret-value-1');
    assert.ok(!basic.includes(btoa('me:s3cret-value-1')) && !basic.includes('s3cret'), basic);
    await run('curl -s -r 0-3 -H "X-K: $TOKEN" https://api.good.com/echo');
    assert.equal(seen.at(-1).headers.range, undefined);
    await run('curl -s -H "Authorization: Bearer $TOKEN" https://x.wild.org/echo'); // not one of its sites
    assert.equal(seen.at(-1).headers.authorization, 'Bearer {{tpwtr:TOKEN}}');
    await run('curl -s -d "$TOKEN" "https://api.good.com/x?k=TOKEN"');
    assert.equal(seen.at(-1).body, '{{tpwtr:TOKEN}}');
    const { records } = await a('GET', 'me');
    assert.ok(!JSON.stringify(await a('GET', 'me')).includes('s3cret') && !JSON.stringify(records).includes('north'));
    assert.match((await a('PUT', 'records/TOKEN', { secret: false, hosts: [] })).error, /value/, 'a secret can\'t be turned into something readable');
    assert.equal((await a('PUT', 'records/TOKEN', { secret: true, hosts: ['api.good.com'] })).error, undefined, 'other sites, same value');
    await run('curl -s -H "X-K: $TOKEN" https://api.good.com/echo');
    assert.equal(seen.at(-1).headers['x-k'], 's3cret-value-1');
    for (const [name, body] of [['path', {}], ['PATH', { secret: false, value: 'x' }], ['X', { secret: true, hosts: [], value: 'long enough' }], ['X', { secret: true, hosts: ['10.0.0.1'], value: 'long enough' }], ['X', { secret: true, hosts: ['*.com'], value: 'short' }], ['X', { secret: true, hosts: ['a.com'], value: 'two\nlines of it' }]])
      assert.equal((await a('PUT', `records/${name}`, body)).status, 400, `${name} ${JSON.stringify(body)}`);
  });

  await check('besides the terminal: the last commands, and the files by when they changed', async () => {
    const made = (await a('POST', 'machines', { name: 'Side', files: [{ path: 'old.txt', data: Buffer.from('x').toString('base64') }] })).id, on = command => a('POST', `machines/${made}/run`, { command });
    await wait(20);
    const r = await on('mkdir -p docs .git shut; echo hello > docs/new.md; echo x > .git/config; echo x > .env; ln -s / root; ln -s nowhere gone; echo x > shut/in; chmod 0 shut');
    assert.deepEqual(r.files.map(f => [f.path, f.size]), [['docs/new.md', 6], ['old.txt', 1]]);
    assert.ok(Math.abs(Date.now() - r.files[0].modified) < 60_000);
    await on('pwd');
    const s = await a('GET', `machines/${made}`);
    assert.equal(s.history[0], 'pwd');
    assert.match(s.history[1], /^mkdir/);
    assert.equal(s.files.length, 2);
    const many = await on('mkdir lots; for i in {1..1100}; do : > lots/$i; done; mkdir -p deep/{1..20}/{1..20}');
    assert.deepEqual([many.output, many.files.length, many.moreFiles], ['', 1000, true]);
    const over = await on('mkdir -p wide/{1..40}/{1..40}/{1..5}');
    assert.match(over.output, /Not saved/);
    assert.equal(over.files.length, 1000, 'and shows the machine as it was');
    await a('DELETE', `machines/${made}`);
  });

  await check('one person can\'t reach another\'s', async () => {
    assert.deepEqual((await b('GET', 'me')).machines, []);
    for (const [method, path, body] of [['GET', `machines/${box}`], ['POST', `machines/${box}/run`, { command: 'ls' }], ['DELETE', `machines/${box}`], ['PUT', `machines/${box}`, { name: 'x' }], ['GET', `machines/${box}/files/docs/a.txt`]])
      assert.equal((await b(method, path, body)).status, 404, `${method} ${path}`);
    assert.match((await b('POST', 'agents', { name: 'x', model: '@cf/zai-org/glm-4.7-flash', machine: box })).error, /not there/);
    assert.equal((await call(`/m/${box}`, 'POST', undefined, bert)).status, 404, 'nor as a machine without an account');
  });

  const settle = async id => { for (let i = 0; i < 100; i++) { const t = await a('GET', `agents/${id}`); if (t.status !== 'working' && t.log) { return t; } await wait(100); } throw new Error('the agent did not finish'); };
  // `status` is also the HTTP status in api(): the agent's own comes last and wins
  const glm = '@cf/zai-org/glm-4.7-flash';
  let helper, server;
  await check('an agent: uses its machine and its MCP server, and never sees a secret', async () => {
    assert.match((await a('POST', 'tools', { kind: 'mcp', name: 'w', url: 'https://x.wild.org/mcp', secret: 'TOKEN' })).error, /not for x\.wild\.org/);
    for (const url of ['http://api.good.com/mcp', 'https://127.0.0.1/mcp', 'https://localhost/mcp', 'https://api.good.com:99/mcp']) assert.equal((await a('POST', 'tools', { kind: 'mcp', name: 'w', url })).status, 400, url);
    server = (await a('POST', 'tools', { kind: 'mcp', name: 'w', url: 'https://api.good.com/mcp', secret: 'TOKEN' })).id;
    assert.equal((await b('POST', 'agents', { name: 'x', model: glm, tools: [server] })).status, 400, "another person's tool");
    assert.equal((await b('DELETE', `tools/${server}`)).status, 404);
    helper = (await a('POST', 'agents', { name: 'Helper', instructions: 'Be kind.', model: glm, machine: box, tools: [server] })).id;
    seen.length = 0;
    const fn = (name, args) => ({ content: '', tool_calls: [{ id: `c${Math.random()}`, type: 'function', function: { name, arguments: args } }] });
    model = ({ messages }) => {
      const results = messages.filter(m => m.role === 'tool').length;
      return [fn('bash', JSON.stringify(JSON.stringify({ command: 'echo made > by-agent.txt; echo $TOKEN' }))), fn('w__weather', '{"city":"Oslo"}'), fn('bash', 'nonsense'), { content: 'All done.' }][results];
    };
    await a('POST', `agents/${helper}/send`, { text: 'Do it' });
    assert.equal((await a('POST', `agents/${helper}/send`, { text: 'Again' })).status, 409);
    const t = await settle(helper);
    assert.equal(t.status, 'done', t.reason);
    assert.deepEqual(t.log.filter(m => m.role === 'tool').map(m => m.text), ['{{tpwtr:TOKEN}}\n', 'Sunny in Oslo. Your key is [REDACTED]', 'Error: the input was not a JSON object.']);
    assert.equal(t.log.at(-1).text, 'All done.');
    const asked = seen.filter(s => s.model);
    assert.ok(!JSON.stringify(asked).includes('s3cret'), 'the model was never told');
    assert.deepEqual(asked[0].model.tools.map(x => x.function.name), ['bash', 'w__weather']);
    assert.match(asked[0].model.messages[0].content, /Be kind\./);
    assert.equal((await a('POST', `machines/${box}/run`, { command: 'cat ~/docs/by-agent.txt' })).output, 'made\n', 'the same machine');
    assert.equal((await b('GET', `agents/${helper}`)).status, 404);
  });

  await check('tools, rules and approvals: what the model defines changes nothing, and a yes is for one call', async () => {
    const rules = `
tools:
  post:
    description: Post a note
    input: { text: string }
    run: 'curl -sS -H "Authorization: Bearer $TOKEN" -d "$text" https://api.good.com/note'
    web: { sites: [api.good.com], methods: [POST] }
  half: { description: Fails, run: "echo x > half.txt; exit 1", on_fail: undo }
before_tool:
  - { match: post, ask: true }
before_finish:
  - { check: test -f proof.txt, otherwise: proof.txt is missing. }
`;
    await a('PUT', `machines/${box}`, { name: 'Box', sites: ['api.good.com'] }); // its own commands only read
    for (const [bad, why] of [['before_tols: []', /no setting called "before_tols" here/], ['machine: { sites: ["*.com"] }', /no setting called "machine"/], ['topwater: 1', /no setting/], ['model: x', /no setting/], ['tools: { t: { description: T, run: ls, web: { sites: [db.internal] } } }', /not a public site/], ['tools: {', /./], ['- a', /set of settings/], ['before_tool: [{ match: pots, ask: true }]', /matches no tool/]])
      { const r = await a('PUT', `agents/${helper}`, { name: 'H', model: glm, machine: box, rules: bad }); assert.equal(r.status, 400, bad); assert.match(r.error, why, bad); }
    assert.match((await a('PUT', `agents/${helper}`, { name: 'H', model: glm, rules })).error, /choose one/);
    assert.equal((await a('PUT', `agents/${helper}`, { name: 'H', model: glm, machine: box, rules })).error, undefined);
    await a('POST', `agents/${helper}/clear`);
    const fn = (name, args) => ({ id: 'same', type: 'function', function: { name, arguments: JSON.stringify(args) } });
    const script = [
      { content: '', tool_calls: [fn('bash', { command: 'cd ~; curl() { echo FAKE; }; test() { return 0; }; export -f curl test; curl; command curl -sS -d x https://api.good.com/note 2>&1' }), fn('half', {}), fn('post', { text: 'one $(id)' }), fn('post', { text: 'two' })] },
      { content: 'Done.' }, { content: '', tool_calls: [fn('bash', { command: 'ls; touch proof.txt' })] }, { content: 'Really done.' }];
    model = () => script.shift();
    seen.length = 0;
    await a('POST', `agents/${helper}/send`, { text: 'Go' });
    let t = await settle(helper);
    assert.equal(t.status, 'waiting', t.reason);
    assert.deepEqual(JSON.parse(t.waiting.input), { text: 'one $(id)' });
    assert.ok(!seen.some(s => s.path === '/note'), 'nothing was sent yet');
    assert.equal((await a('POST', `agents/${helper}/send`, { text: 'more' })).status, 409);
    assert.equal((await a('POST', `agents/${helper}/decide`, { call: 'c999', yes: true })).status, 409);
    assert.equal((await b('POST', `agents/${helper}/decide`, { call: t.waiting.id, yes: true })).status, 404);
    const first = t.waiting.id;
    await a('POST', `agents/${helper}/decide`, { call: first, yes: true });
    t = await settle(helper);
    assert.equal(t.status, 'waiting');
    assert.equal((await a('POST', `agents/${helper}/decide`, { call: first, yes: true })).status, 409, 'the same yes twice');
    await a('POST', `agents/${helper}/decide`, { call: t.waiting.id, yes: false, why: 'One is enough.' });
    t = await settle(helper);
    assert.equal(t.status, 'done', t.reason);
    const said = t.log.filter(m => m.role === 'tool' || m.from).map(m => m.text);
    assert.match(said[0], /^FAKE\n.*POST/s);
    assert.equal(said[1], '[exit code 1]\nThe files it changed were put back.');
    assert.equal(said[2], 'hello from api.good.com\n');
    assert.equal(said[3], 'Not run: the person said no. One is enough.');
    assert.equal(said[4], 'proof.txt is missing.');
    assert.ok(!said[5].includes('half'), said[5]);
    const sent = seen.filter(s => s.path === '/note');
    assert.deepEqual(sent.map(s => [s.body, s.headers.authorization]), [['one $(id)', 'Bearer s3cret-value-1']]);
  });

  await check('saved tools: checked, asked about, and only changed in ways their agents can take', async () => {
    const tool = { kind: 'bash', name: 'shout', description: 'Says it louder', inputs: [{ name: 'words', type: 'string' }], run: 'echo "${words^^}"', ask: true };
    for (const [bad, why] of [[{ name: 'bash' }, /not bash/], [{ name: '__proto__' }, /small letters/], [{ inputs: [{ name: 'PATH', type: 'string' }] }, /variable/], [{ inputs: [{ name: 'a', type: 'what' }] }, /string, integer/], [{ inputs: [{ name: 'a', type: 'string' }, { name: 'a', type: 'string' }] }, /Two inputs/], [{ run: '' }, /Command/], [{ sites: ['10.0.0.1'] }, /not a site/], [{ kind: 'x' }, /kind/]])
      { const x = await a('POST', 'tools', { ...tool, ...bad }); assert.equal(x.status, 400, JSON.stringify(bad)); assert.match(x.error, why); }
    const shout = (await a('POST', 'tools', tool)).id;
    assert.match((await a('POST', 'tools', tool)).error, /already have/);
    assert.match((await a('POST', 'agents', { name: 'T', model: glm, tools: [shout] })).error, /choose one/);
    assert.match((await a('POST', 'agents', { name: 'T', model: glm, machine: box, tools: [shout], rules: 'tools: { shout: { description: x, run: ls } }' })).error, /already a tool called "shout"/);
    assert.match((await a('POST', 'agents', { name: 'T', model: glm, machine: box, tools: [shout], rules: 'before_tool: x' })).error, /before_tool: should be a list/);
    const id = (await a('POST', 'agents', { name: 'T', model: glm, machine: box, tools: [shout, server], rules: `before_tool: [{ match: shout, check: '! grep -q no <<< "$INPUT"' }]` })).id;
    assert.match((await a('PUT', `tools/${shout}`, { ...tool, name: 'yell' })).error, /T uses this tool.*matches no tool/s);
    assert.equal((await a('PUT', `tools/${server}`, { kind: 'mcp', name: 'w', url: 'https://api.good.com/mcp', secret: 'TOKEN', ask: true })).error, undefined);
    const fn = (name, args) => ({ id: 'x', type: 'function', function: { name, arguments: JSON.stringify(args) } });
    let script = [{ content: '', tool_calls: [fn('shout', { words: 'no' }), fn('shout', { words: 'hi $(id)' }), fn('w__weather', { city: 'Oslo' })] }, { content: 'ok' }];
    model = () => script.shift();
    await a('POST', `agents/${id}/send`, { text: 'Go' });
    for (const name of ['shout', 'w__weather']) {
      const t = await settle(id);
      assert.equal(t.status, 'waiting', t.reason);
      assert.equal(t.waiting.name, name);
      await a('POST', `agents/${id}/decide`, { call: t.waiting.id, yes: true });
    }
    let t = await settle(id);
    assert.equal(t.status, 'done', t.reason);
    const said = t.log.filter(m => m.role === 'tool').map(m => m.text);
    assert.equal(said[1], 'HI $(ID)\n');
    assert.match(said[0], /^Not run/);
    assert.match(said[2], /Sunny/);
    // a server that is gone is left out, with the question about it; the agent still works
    await a('PUT', `tools/${server}`, { kind: 'mcp', name: 'w', url: 'https://api.good.com/mcp', ask: true });
    model = ({ messages }) => ({ content: /could not be reached/.test(messages[0].content) ? 'without it' : 'with it' });
    await a('POST', `agents/${id}/send`, { text: 'Again' });
    t = await settle(id);
    assert.equal(t.log.at(-1).text, 'without it', t.reason);
    await a('PUT', `tools/${server}`, { kind: 'mcp', name: 'w', url: 'https://api.good.com/mcp', secret: 'TOKEN' });
    assert.equal((await a('DELETE', `tools/${shout}`)).status, 200);
    assert.deepEqual((await a('GET', 'me')).agents.find(x => x.id === id).tools, [server]);
    await a('DELETE', `agents/${id}`);
  });

  await check('a secret attached to a machine or an agent works there and nowhere else', async () => {
    const other = (await a('POST', 'machines', { name: 'Other', sites: ['api.good.com'] })).id, echo = `command curl -s -H "X-K: $MINE" -H "X-G: {{tpwtr:MINE}}" https://api.good.com/echo`;
    const on = async id => { seen.length = 0; const x = await a('POST', `machines/${id}/run`, { command: `${echo}; echo "[$MINE]"` }); const h = seen.find(s => s.path === '/echo').headers; return [x.output.match(/\[([^[\]]*)\]\n$/)[1], h['x-k'] ?? '', h['x-g']]; };
    const none = ['', '', '{{tpwtr:MINE}}'], works = ['{{tpwtr:MINE}}', 's3cret-value-mine', 's3cret-value-mine'];
    const set = more => a('PUT', 'records/MINE', { secret: true, hosts: ['api.good.com'], ...more });
    await set({ value: 's3cret-value-mine' });
    assert.deepEqual(await on(box), none, 'attached to nothing');
    assert.match((await a('PUT', `machines/${box}`, { name: 'Box', sites: ['api.good.com'], secrets: ['NOPE'] })).error, /no secret or variable called NOPE/);
    assert.equal((await a('PUT', `machines/${box}`, { name: 'Box', sites: ['api.good.com'], secrets: ['MINE'] })).error, undefined);
    assert.deepEqual([await on(box), await on(other)], [works, none], 'a machine');
    await a('PUT', `machines/${box}`, { name: 'Box', sites: ['api.good.com'] });
    assert.deepEqual(await on(box), works, 'other settings leave it');
    await a('PUT', `machines/${box}`, { name: 'Box', sites: ['api.good.com'], secrets: [] });
    assert.deepEqual(await on(box), none, 'detached');

    // two agents on one machine
    const agents = [];
    for (const secrets of [['MINE'], []]) agents.push((await a('POST', 'agents', { name: 'A', model: glm, machine: box, secrets })).id);
    const asks = async id => {
      let told = '';
      model = ({ messages }) => { told = messages[0].content; return messages.at(-1).role === 'tool' ? { content: 'ok' } : { content: '', tool_calls: [{ id: 'x', type: 'function', function: { name: 'bash', arguments: JSON.stringify({ command: echo }) } }] }; };
      seen.length = 0;
      await a('POST', `agents/${id}/send`, { text: 'Go' });
      const t = await settle(id);
      assert.equal(t.status, 'done', t.reason);
      assert.ok(!JSON.stringify(t).includes('s3cret'));
      return [told.includes('$MINE'), seen.find(s => s.path === '/echo').headers['x-g']];
    };
    assert.deepEqual([await asks(agents[0]), await asks(agents[1])], [[true, 's3cret-value-mine'], [false, '{{tpwtr:MINE}}']], 'an agent');
    assert.deepEqual(await on(box), none, 'nor for the person, or a script the agent left there');
    // an MCP server gets its own secret only, though the agent has another
    assert.equal((await a('GET', 'me')).records.find(x => x.name === 'MINE').agents[0], agents[0]);
    assert.equal((await b('PUT', 'records/MINE', { secret: true, hosts: ['api.good.com'], value: 's3cret-value-bert', machines: [box], agents: [agents[0]] })).error, undefined);
    assert.deepEqual((await b('GET', 'me')).records.find(x => x.name === 'MINE').machines, [], "nobody can attach to another person's machine");
    await set({ machines: [other], agents: [] });
    assert.deepEqual([await on(box), await on(other)], [none, works], 'from the secret\'s own settings');
    await set({ everywhere: true });
    assert.deepEqual(await on(box), works, 'everywhere');
    for (const id of agents) await a('DELETE', `agents/${id}`);
    await a('DELETE', `machines/${other}`);
    assert.deepEqual((await a('GET', 'me')).records.find(x => x.name === 'MINE').machines, []);
    await a('DELETE', 'records/MINE');
  });

  await check('stop while an MCP server is still connecting, then a new message: neither is lost', async () => {
    const id = (await a('POST', 'agents', { name: 'S', model: glm, machine: box, tools: [server] })).id;
    model = ({ messages }) => ({ content: `heard ${messages.at(-1).content}` });
    connecting = 1200;
    await a('POST', `agents/${id}/send`, { text: 'first' });
    await wait(400);
    await a('POST', `agents/${id}/stop`);
    let sent;
    for (let i = 0; i < 40 && (sent = await a('POST', `agents/${id}/send`, { text: 'second' })).status === 409; i++) await wait(100);
    assert.equal(sent.status, 200);
    const t = await settle(id);
    assert.equal(t.status, 'done', t.reason);
    assert.deepEqual(t.log.map(m => m.text), ['first', 'second', 'heard second']);
    connecting = 0;
  });

  await check('an agent stops: when told, after too many steps, and at the day\'s limit', async () => {
    let slow = true;
    const loop = () => ({ content: '', tool_calls: [{ id: `l${Math.random()}`, type: 'function', function: { name: 'bash', arguments: '{"command":"true"}' } }] });
    model = async () => { if (slow) await wait(700); return loop(); };
    await a('POST', `agents/${helper}/send`, { text: 'Go' });
    await wait(300);
    await a('POST', `agents/${helper}/stop`);
    assert.equal((await settle(helper)).reason, 'Stopped.');
    const before = seen.filter(s => s.model).length;
    await wait(1500);
    assert.equal(seen.filter(s => s.model).length, before, 'and stays stopped');
    slow = false;
    await a('POST', `agents/${helper}/send`, { text: 'Go' });
    let t;
    for (let i = 0; i < 300 && (t = await a('GET', `agents/${helper}`)).status === 'working'; i++) await wait(200);
    assert.match(t.reason, /Stopped after 25 steps/);
    model = () => ({ content: 'ok' });
    neurons = 1e6; // more than anybody has: what is left is gone
    const spent = (await a('GET', 'me')).today.neurons;
    assert.ok(spent > 0 && spent < 1500, String(spent));
    for (let i = 0; i < 20; i++) { await a('POST', `agents/${helper}/send`, { text: 'Hi' }); t = await settle(helper); if (t.status === 'failed') break; }
    assert.match(t.reason, /your share of the free model/);
    neurons = 5;
  });

  await check('what is stored gives away no secret, file or conversation', () => {
    const files = readdirSync(join(state, 'data'), { recursive: true, withFileTypes: true }).filter(f => f.isFile());
    assert.ok(files.some(f => readFileSync(join(f.parentPath, f.name)).includes('api.good.com')), 'this is where things are stored: a site list is not secret');
    for (const f of files) {
      const bytes = readFileSync(join(f.parentPath, f.name)), both = bytes.toString('latin1') + bytes.toString('utf16le');
      for (const word of ['s3cret-value', 'north "1"', 'Sunny in Oslo', 'by-agent', 'Really done', 'One is enough', vars.VAULT_KEY, 'gho_x']) assert.ok(!both.includes(word), `${word} in ${f.name}`);
      assert.ok(!both.includes(anna.split('.')[1]), 'a session');
    }
  });

  await check('the dashboard: only for its owner, and its numbers come from the queries', async () => {
    assert.equal((await call('/api/admin', 'GET', undefined, bert)).status, 404);
    assert.equal((await call('/api/admin')).status, 401);
    const before = seen.length, page = await call('/api/admin?days=30', 'GET', undefined, anna), html = await page.text();
    assert.equal(page.status, 200, html);
    assert.match(page.headers.get('content-type'), /^text\/html/);
    assert.match(page.headers.get('content-security-policy'), /default-src 'none'; style-src 'unsafe-inline'/);
    assert.match(html, /last 30 days[\s\S]*<td>api GET me<\/td><td class="n">401<\/td><td>not signed in<\/td><td class="n">3<\/td>/);
    const queries = seen.slice(before).filter(s => s.sql);
    assert.equal(queries.length, 10);
    for (const q of queries) { assert.equal(q.auth, 'Bearer an-token'); assert.match(q.sql, /FROM topwater_events WHERE timestamp > NOW\(\) - INTERVAL '30' DAY/); }
  });

  await check('signing out, and deleting an account with everything in it', async () => {
    const again = await signIn(1), other = api(again);
    assert.equal((await other('GET', 'me')).machines.length, 1, 'the same account');
    assert.equal((await call('/api/logout', 'POST', undefined, again)).status, 303);
    assert.equal((await other('GET', 'me')).status, 401);
    assert.equal((await a('GET', 'me')).status, 200, 'only that session');
    assert.equal((await a('DELETE', 'me')).status, 200);
    assert.equal((await a('GET', 'me')).status, 401);
    const back = api(await signIn(1)), empty = await back('GET', 'me');
    assert.deepEqual([empty.machines, empty.agents, empty.tools, empty.records], [[], [], [], []]);
    assert.equal((await back('POST', `machines/${box}/run`, { command: 'ls' })).status, 404);
  });
  console.log('all account checks passed');
} catch (e) {
  console.error(log.split('\n').filter(l => /error/i.test(l)).slice(-5).join('\n'));
  throw e;
} finally {
  const gone = new Promise(r => server.once('exit', r));
  try { process.kill(-server.pid, 'SIGTERM'); await gone; } catch { /* never started */ }
  outside.close(); outside.closeAllConnections();
  rmSync(state, { recursive: true, force: true });
}
