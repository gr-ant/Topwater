// What the shared cases can't show: undo, stopping, going on later, MCP servers, the model service and the command line.
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { mkdtempSync, readFileSync, symlinkSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { chatCompletions, startAgent } from '../dist/index.js';

const file = more => ({ topwater: 1, name: 'A', model: 'm', ...more });
const bash = command => ({ calls: [{ name: 'bash', input: { command } }] });
const script = replies => async () => { const r = replies.shift(); if (typeof r === 'function') return r(); return r; };
const results = state => state.log.filter(e => e.role === 'tool').map(e => e.text);

test('undo takes back files, session and conversation, step by step', async () => {
  const { agent, machine } = await startAgent(file(), { model: script([bash('echo 1 > a; x=1'), bash('echo 2 > a; x=2'), { text: 'ok' }]) });
  await agent.ask('go');
  const look = () => machine.run('cat a; echo $x', { web: 'none', seconds: 5 });
  assert.equal((await look()).output, '2\n2\n');
  assert.ok(agent.undo() && agent.undo()); // the answer, and the second command
  assert.equal((await look()).output, '1\n1\n');
  assert.deepEqual(agent.state.log.map(e => e.role), ['user', 'assistant', 'tool']);
  assert.ok(agent.undo());
  assert.equal(agent.undo(), false);
  assert.equal(agent.state.status, 'idle');
});

test('stop: the rest of the calls are not run, and the next message still works', async () => {
  let agent;
  const replies = [() => ({ calls: [...bash('echo 1').calls, ...bash('stop-now').calls, ...bash('touch late').calls] }), bash('ls'), { text: 'ok' }];
  ({ agent } = await startAgent(file(), { model: script(replies), programs: shell => shell.register('stop-now', () => { agent.stop(); return 0; }) }));
  await agent.ask('go');
  assert.equal(agent.state.status, 'stopped');
  assert.deepEqual(results(agent.state), ['1\n', '(no output)', 'Not run: the agent was stopped.']);
  await agent.ask('go on');
  assert.equal(agent.state.status, 'done');
  assert.equal(results(agent.state).at(-1), '(no output)');
});

test('stop while a person is asked', async () => {
  const { agent } = await startAgent(file({ before_tool: [{ match: 'bash', ask: true }] }), { model: script([bash('touch x')]) });
  await agent.ask('go');
  assert.equal(agent.waitingFor.input.command, 'touch x');
  assert.throws(() => agent.send('more'), /busy/);
  agent.stop();
  assert.equal(agent.state.status, 'stopped');
  assert.deepEqual(results(agent.state), ['Not run: the agent was stopped.']);
});

test('a yes is for one call, even when the model repeats its ids', async () => {
  const same = command => ({ calls: [{ id: 'x', name: 'bash', input: { command } }] });
  const { agent } = await startAgent(file({ before_tool: [{ match: 'bash', ask: true }] }), { model: script([same('echo good'), same('echo bad')]) });
  await agent.ask('go');
  agent.decide(true);
  await agent.work();
  assert.equal(agent.state.status, 'waiting');
  assert.equal(agent.waitingFor.input.command, 'echo bad');
});

test('save and go on in another process', async () => {
  const f = file({ machine: { setup: 'echo once >> setup.txt' }, before_tool: [{ match: 'bash', ask: true }] });
  const first = await startAgent(f, { model: script([bash('cat setup.txt')]) });
  await first.agent.ask('go');
  const resume = { state: JSON.parse(JSON.stringify(first.agent.state)), machine: await first.machine.save() };
  const { agent } = await startAgent(f, { model: script([{ text: 'ok' }]), resume });
  agent.decide(true);
  await agent.work();
  assert.equal(agent.state.status, 'done');
  assert.deepEqual(results(agent.state), ['once\n']);
});

test('MCP: the listed tools, rules, and no secret in what comes back', async () => {
  const asked = [];
  const client = {
    listTools: async () => ({ tools: ['add', 'wipe'].map(name => ({ name, description: name, inputSchema: { type: 'object' } })) }),
    callTool: async ({ name, arguments: input }) => { asked.push([name, input]); return { content: [{ type: 'text', text: 'key is s3cr3t"value' }] }; },
  };
  const options = { allow: ['good.com'], secret: () => 's3cr3t"value', connect: async () => client };
  const mcp = { notes: { url: 'https://good.com/mcp', secret: 'KEY', tools: ['add'] } };
  const { agent } = await startAgent(file({ mcp, before_tool: [{ match: 'notes__*', ask: true }] }), { ...options, model: script([{ calls: [{ name: 'notes__wipe', input: {} }, { name: 'notes__add', input: { text: 'hi' } }] }, { text: 'ok' }]) });
  await agent.ask('go');
  assert.equal(agent.waitingFor.name, 'notes__add');
  agent.decide(true);
  await agent.work();
  assert.deepEqual(asked, [['add', { text: 'hi' }]]);
  assert.deepEqual(results(agent.state), ['Error: there is no tool called notes__wipe.', 'key is [REDACTED]']);
  await assert.rejects(startAgent(file({ mcp: { notes: { ...mcp.notes, tools: ['gone'] } } }), { ...options, model: script([]) }), /no tool called gone/);
  await assert.rejects(startAgent(file({ mcp, before_tool: [{ match: 'notes__wipe', ask: true }] }), { ...options, model: script([]) }), /matches no tool/);
});

/** A model service that answers from a script and keeps what it was sent. */
async function service(answers) {
  const seen = [], server = createServer(async (request, response) => {
    let body = '';
    for await (const part of request) body += part;
    seen.push({ path: request.url, auth: request.headers.authorization, ...JSON.parse(body) });
    const answer = answers.shift();
    if (typeof answer === 'number') { response.writeHead(answer); response.end(); } else response.end(JSON.stringify({ choices: [{ message: answer }], usage: { total_tokens: 7 } }));
  });
  await new Promise(done => server.listen(0, '127.0.0.1', done));
  return { url: `http://127.0.0.1:${server.address().port}/v1`, seen, close: () => server.close() };
}
const wants = command => ({ content: null, tool_calls: [{ id: 'theirs', type: 'function', function: { name: 'bash', arguments: JSON.stringify(JSON.stringify({ command })) } }] });

test('the chat completions API', async () => {
  const s = await service([503, wants('echo hi'), { content: 'Done.' }]);
  const { agent } = await startAgent(file({ instructions: 'Be kind.', model: { use: 'm', max_tokens: 50 } }), { model: chatCompletions({ url: s.url, key: 'k' }), wait: async () => {} });
  await agent.ask('go');
  s.close();
  assert.equal(agent.state.status, 'done', agent.state.reason);
  assert.equal(agent.state.tokens, 14);
  assert.equal(s.seen[2].path, '/v1/chat/completions');
  assert.equal(s.seen[2].auth, 'Bearer k');
  assert.equal(s.seen[2].max_tokens, 50);
  assert.match(s.seen[2].messages[0].content, /Be kind\./);
  assert.deepEqual(s.seen[2].messages.slice(1), [{ role: 'user', content: 'go' }, { role: 'assistant', content: '', tool_calls: [{ id: 'c1', type: 'function', function: { name: 'bash', arguments: '{"command":"echo hi"}' } }] }, { role: 'tool', tool_call_id: 'c1', content: 'hi\n' }]);
});

test('the command line', async () => {
  const folder = mkdtempSync(join(tmpdir(), 'topwater-agent-')), cli = fileURLToPath(new URL('../dist/cli.js', import.meta.url)), outside = mkdtempSync(join(tmpdir(), 'outside-'));
  const run = (...args) => new Promise(done => execFile(process.execPath, [cli, ...args], { cwd: folder, env: { ...process.env, MODEL_KEY: 'k' } }, (e, out, err) => done({ code: e?.code ?? 0, out, err })).stdin.end());
  writeFileSync(join(folder, 'data.txt'), 'from outside the machine');
  writeFileSync(join(folder, 'a.yaml'), 'topwater: 1\nname: A\nmodel: m\nmachine: { files: { in.txt: { from: data.txt } } }\nbefore_tool: [{ match: bash, check: "! grep -q wipe <<< \\"$COMMAND\\"" }]\n');
  assert.deepEqual(await run('check', 'a.yaml'), { code: 0, out: 'a.yaml: fine\n', err: '' });
  const s = await service([wants('tr a-z A-Z < in.txt > out.txt; printf "\\e]0;x\\a"'), { content: 'Done.' }]);
  const ran = await run('run', 'a.yaml', 'go', '--url', s.url, '--get', 'out.txt');
  s.close();
  assert.equal(ran.code, 0, ran.err);
  assert.equal(ran.out, 'Done.\n');
  assert.ok(!/[\x1b\x07]/.test(ran.err));
  assert.equal(readFileSync(join(folder, 'out.txt'), 'utf8'), 'FROM OUTSIDE THE MACHINE');

  writeFileSync(join(outside, 'key'), 'private');
  symlinkSync(join(outside, 'key'), join(folder, 'link'));
  writeFileSync(join(folder, 'b.yaml'), 'topwater: 1\nname: A\nmodel: m\nmachine: { files: { x: { from: link } } }\n');
  assert.match((await run('run', 'b.yaml', 'go')).err, /outside the agent file's folder/);
  writeFileSync(join(folder, 'c.yaml'), 'topwater: 1\nname: A\nmodel: m\nmachine: { sites: [evil.com], secrets: { evil.com: MODEL_KEY } }\n');
  const { code, err } = await run('run', 'c.yaml', 'go', '--secret', 'MODEL_KEY@good.com');
  assert.equal(code, 1);
  assert.match(err, /evil\.com is not allowed/);
  assert.match(err, /there is no secret MODEL_KEY for evil\.com/);
});
