// Runs spec/agent/cases, the cases every engine has to pass.
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import test from 'node:test';
import { startAgent } from '../dist/index.js';

const folder = new URL('../../../spec/agent/cases/', import.meta.url);
for (const file of readdirSync(folder)) for (const c of JSON.parse(readFileSync(new URL(file, folder), 'utf8'))) test(`${file}: ${c.name}`, async () => {
  const replies = [...c.model], models = [], requests = [];
  const start = () => startAgent(c.yaml ?? c.agent, {
    allow: c.allow, max: c.max, wait: async () => {}, secret: (name, site) => c.secrets?.[`${name}@${site}`],
    model: async ({ model }) => {
      models.push(model);
      const reply = replies.shift();
      if (!reply) throw Object.assign(new Error('the script is used up'), { retry: false });
      if (reply.error) throw Object.assign(new Error(reply.error), { retry: !reply.final });
      return reply;
    },
    transport: async ({ method, url, headers }) => {
      const auth = headers.find(([k]) => k.toLowerCase() === 'authorization')?.[1];
      requests.push(`${method} ${url}${auth ? ` ${auth}` : ''}`);
      return { status: 200, reason: 'OK', headers: [], body: new TextEncoder().encode(c.web[`${method} ${url}`]) };
    },
  });
  if (c.error) return assert.rejects(start, e => e.message.includes(c.error) || assert.fail(`"${c.error}" is not in: ${e.message}`));
  const { agent, machine } = await start(), { state } = agent, decide = [...c.decide ?? []];
  await agent.ask(c.send);
  while (state.status === 'waiting') {
    assert.ok(decide.length, 'a person was asked one time too many');
    const answer = decide.shift();
    agent.decide(answer === true, answer === true ? '' : answer.trim());
    await agent.work();
  }
  assert.equal(decide.length, 0);
  const log = state.log.filter(e => e.role === 'tool' || e.from).map(e => e.text);
  if (c.expect.log) assert.deepEqual(log, c.expect.log);
  c.expect.contains?.forEach((text, i) => assert.ok(log[i].includes(text), `${log[i]} has no ${text}`));
  assert.equal(state.status, c.expect.status, state.reason);
  if (c.expect.reason) assert.equal(state.reason, c.expect.reason);
  if (c.expect.models) assert.deepEqual(models, c.expect.models);
  if (c.expect.requests) assert.deepEqual(requests, c.expect.requests);
  for (const [name, text] of Object.entries(c.expect.files ?? {})) assert.equal(machine.shell.fs.readText(`/home/agent/${name}`), text);
});

test('the examples', async t => {
  const examples = new URL('../../examples/', import.meta.url), bash = command => ({ calls: [{ name: 'bash', input: { command } }] });
  const run = (name, replies, more) => startAgent(readFileSync(new URL(name, examples), 'utf8'), { model: async () => replies.shift(), readFile: async p => readFileSync(new URL(p, examples)), ...more }).then(async s => { await s.agent.ask('go'); return s.agent; });
  const said = agent => agent.state.log.filter(e => e.role === 'tool' || e.from).map(e => e.text);

  const report = await run('catch-report.yaml', [{ calls: [{ name: 'total_for', input: { lake: 'Elk' } }] }, { text: 'Done' }, bash('echo "Elk 7.0, Moss 4.8" > report.md'), { text: 'Done' }, bash('echo "Elk 8, Moss 4.8" > report.md'), { text: 'Done' }]);
  assert.equal(report.state.status, 'done');
  assert.deepEqual(said(report), ['8\n', 'report.md is missing. Write it.', '(no output)', 'A total in report.md is wrong or missing.\n\nThe check printed:\nElk should have 8 kg', '(no output)']);

  const triage = await run('issue-triage.yaml', [{ calls: [{ name: 'comment', input: { repo: 'a/b/../../user', number: 1, text: 'hi' } }, { name: 'comment', input: { repo: 'a/b', number: 1, text: 'word '.repeat(121) } }, { name: 'comment', input: { repo: 'a/b', number: 1, text: 'Which version?' } }] }, { text: 'ok' }], {
    allow: ['api.github.com'], secret: () => 'a-github-token',
    transport: async ({ method, url, body, headers }) => ({ status: 201, reason: 'Created', headers: [], body: new TextEncoder().encode(JSON.stringify({ html_url: `${method} ${url} ${new TextDecoder().decode(body)} ${headers.some(([, v]) => v === 'Bearer a-github-token')}` })) }),
  });
  for (let i = 0; i < 2; i++) { assert.equal(triage.state.status, 'waiting'); triage.decide(true); await triage.work(); }
  const [path, long, posted] = said(triage);
  assert.match(path, /repo is owner\/name/);
  assert.match(long, /Keep it under 120 words/);
  assert.match(posted, /^POST https:\/\/api\.github\.com\/repos\/a\/b\/issues\/1\/comments .*Which version\?.* true/s);

  const logs = await run('log-detective.yaml', [bash('cat logs/app.log'), { text: 'ok' }]);
  assert.match(said(logs)[0], /user \[address\][\s\S]*card \[card\]/);
});
