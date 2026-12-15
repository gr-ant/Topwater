// What the pages at /agents, /machines, /tools and /shared call. Every request needs a session, and one that changes anything must
// come from this site's own pages.
import { agentOf, savedMachine } from './account.js';
import { AgentFileError } from '../../agent/typescript/src/check.js';
import { agentFile, MODELS } from './agent.js';
import { dashboard, dashboardPage } from './analytics.js';
import { account, HSTS, signOut, whoIs } from './auth.js';
import { covers, isSite } from './vault.js';

const MAX_BODY = 6 << 20, ID = /^[0-9a-f]{32}$/;
const headers = { 'x-content-type-options': 'nosniff', 'content-security-policy': "default-src 'none'; sandbox", 'cache-control': 'no-store', 'referrer-policy': 'no-referrer', 'strict-transport-security': HSTS };
const data = (value, status = 200) => new Response(JSON.stringify(value), { status, headers: { ...headers, 'content-type': 'application/json' } });

class Refused extends Error { constructor(message, status = 400) { super(message); this.status = status; } }
const must = (ok, message, status) => { if (!ok) throw new Refused(message, status); };
/** Passes on an object's `{ error, status }`. */
const good = result => { must(!result?.error, result?.error, result?.status); return result; };

async function bodyOf(request) {
  const parts = [];
  let size = 0;
  for await (const part of request.body ?? []) { must((size += part.length) <= MAX_BODY, 'That is too much at once: 4 MB of files is the most.', 413); parts.push(part); }
  let value;
  try { value = JSON.parse(await new Blob(parts).text()); } catch { /* said below */ }
  must(value && typeof value === 'object' && !Array.isArray(value), 'Send a JSON object.');
  return value;
}

const text = (value, what, max, min = 1) => { must(typeof value === 'string' && value.trim().length >= min && value.length <= max, `${what}: ${min ? `between ${min} and` : 'at most'} ${max} characters.`); return value.trim(); };
const list = (value, what, max) => { must(Array.isArray(value) && value.length <= max, `${what}: at most ${max}.`); return value; };
const sites = value => [...new Set(list(value, 'Sites', 50).map(s => String(s).trim().toLowerCase()))].map(s => { must(isSite(s), `"${s.slice(0, 80)}" is not a site. Use a name such as api.github.com, or *.github.com for everything under it.`); return s; });

const machineOf = body => ({ name: text(body.name, 'Name', 60), sites: sites(body.sites ?? []), write: body.write === true });

/** Runs agentFile, which says what is wrong with an agent as a whole. */
function checked(agent, machine, tools, prefix = '') {
  try { agentFile(agent, machine, tools); } catch (e) { throw e instanceof AgentFileError ? new Refused(prefix + e.problems.join('\n')) : e; }
}

function toolOf(id, body, { records, tools, agents, machines }) {
  const mcp = body.kind === 'mcp', name = text(body.name, 'Name', 30), ask = body.ask === true;
  must(mcp || body.kind === 'bash', 'Say what kind of tool it is.');
  let tool;
  if (mcp) {
    must(/^[a-z][a-z0-9-]*$/.test(name), 'An MCP server name has small letters, digits and -, such as my-notes.');
    let url;
    try { url = new URL(body.url); } catch { /* said below */ }
    must(url?.protocol === 'https:' && !url.port && !url.username && isSite(url.hostname), `${name}: the address must be a public https:// one.`);
    const secret = body.secret ? records.find(r => r.name === body.secret && r.secret) : null;
    must(secret || !body.secret, `${name}: there is no secret called ${String(body.secret).slice(0, 64)}.`);
    must(!secret || secret.hosts.some(h => covers(h, url.hostname)), `${name}: the secret ${secret?.name} is for ${secret?.hosts.join(', ')}, not for ${url.hostname}. Change that under Secrets.`);
    tool = { kind: 'mcp', name, url: url.href, secret: secret?.name ?? null, ask };
  } else {
    must(/^[a-z][a-z0-9_]*$/.test(name) && name !== 'bash', 'A tool name has small letters, digits and _, such as total_for, and is not bash.');
    const input = {};
    for (const it of list(body.inputs ?? [], 'Inputs', 20)) {
      const called = text(it?.name, 'Input name', 40);
      must(/^[a-z][a-z0-9_]*$/.test(called), `"${called}": an input name has small letters, digits and _, because it is a variable in the command.`);
      must(!Object.hasOwn(input, called), `Two inputs are called ${called}.`);
      const description = text(it.description ?? '', `${called}: description`, 1000, 0);
      input[called] = { type: it.type, ...description && { description }, ...it.optional === true && { optional: true } };
    }
    tool = { kind: 'bash', name, description: text(body.description, 'Description', 2000), input, run: text(body.run, 'Command', 20_000), sites: sites(body.sites ?? []), write: body.write === true, undo: body.undo === true, ask };
    checked({ name: 'x', instructions: '', model: 'x' }, { sites: [] }, [tool]);
  }
  // nothing that uses it may stop working, or lose a rule, without a word
  for (const agent of agents.filter(a => a.tools.includes(id))) checked(agent, machines.find(m => m.id === agent.machine), agent.tools.map(t => t === id ? tool : tools.find(x => x.id === t)), `${agent.name} uses this tool. `);
  return tool;
}

function agentSettings(body, { machines, tools }) {
  must(MODELS.some(m => m.id === body.model), 'Choose a model from the list.');
  must(!body.machine || ID.test(body.machine), 'That is not a machine.');
  const used = [...new Set(list(body.tools ?? [], 'Tools', 20))].map(id => tools.find(t => t.id === id));
  must(used.every(Boolean), 'One of those tools is not there any more.');
  must(used.filter(t => t.kind === 'mcp').length <= 5, 'An agent can use at most 5 MCP servers.');
  const agent = { name: text(body.name, 'Name', 60), instructions: text(body.instructions ?? '', 'Instructions', 8000, 0), model: body.model, machine: body.machine || null, tools: used.map(t => t.id), rules: text(body.rules ?? '', 'Rules', 20_000, 0) };
  const machine = machines.find(m => m.id === agent.machine);
  must(machine || !agent.machine, 'That machine is not there any more.');
  checked(agent, machine, used);
  return agent;
}

const ids = value => value === undefined ? undefined : [...new Set(list(value, 'Attached to', 10).map(String))];
/** The names of the secrets and variables to attach, or undefined to leave them as they are. */
const attached = body => body.secrets === undefined ? undefined : [...new Set(list(body.secrets, 'Secrets', 30).map(s => String(s).slice(0, 64)))];

function recordOf(name, body) {
  must(/^[A-Z][A-Z0-9_]{0,63}$/.test(name), 'A name has capital letters, digits and _, such as GITHUB_TOKEN.');
  must(!/^(PATH|HOME|USER|PWD|OLDPWD|SHELL|IFS|LANG|TERM|HOSTNAME|LOGNAME|SHLVL|UID|EUID|PPID|RANDOM|SECONDS|PS[0-4]|BASH.*|LC_.*)$/.test(name), `${name} already means something in a shell. Choose another name.`);
  must(typeof body.secret === 'boolean', 'Say whether it is a secret.');
  const hosts = body.secret ? list(body.hosts ?? [], 'Sites', 20).map(h => String(h).trim().toLowerCase()) : [];
  must(!body.secret || hosts.length, 'Say which sites the secret is for, such as *.github.com.');
  for (const h of hosts) must(h === '*' || isSite(h), `"${h.slice(0, 80)}" is not a site. Use a name such as api.github.com, *.github.com for everything under it, or * for every site a machine may reach.`);
  const { value } = body;
  if (value !== undefined) {
    if (body.secret) must(typeof value === 'string' && /^[\x21-\x7e]([\x20-\x7e]{6,8190}[\x21-\x7e])$/.test(value), 'A secret is 8 to 8,192 plain characters on one line.');
    else must(typeof value === 'string' && value.length <= 8192 && !value.includes('\0'), 'A variable is at most 8,192 characters.');
  }
  must([undefined, true, false].includes(body.everywhere), 'everywhere: true or false.');
  return { secret: body.secret, hosts, value, everywhere: body.everywhere, machines: ids(body.machines), agents: ids(body.agents) };
}

const filesOf = value => list(value ?? [], 'Files', 200).map(f => {
  const path = text(f?.path, 'File name', 300);
  must(!path.includes('\0') && path.split('/').every(p => p && p !== '.' && p !== '..'), `"${path.slice(0, 80)}" is not a file name.`);
  try { return { path, data: Uint8Array.from(atob(f.data), c => c.charCodeAt(0)) }; } catch { throw new Refused(`${path}: could not be read.`); }
});

export async function serveApi(request, env, parts) {
  try { return await answer(request, env, parts); } catch (e) {
    if (e instanceof Refused) return data({ error: e.message }, e.status);
    console.error('api error:', e?.name, e?.stack?.split('\n')[1]?.trim() ?? ''); // no message: it can hold what somebody sent
    return data({ error: 'That did not work. Try again.' }, 500);
  }
}

async function answer(request, env, [kind, id, action, ...rest]) {
  const url = new URL(request.url), { method } = request, reading = method === 'GET';
  must(env.VAULT_KEY, 'Accounts are not set up yet.', 503);
  must(reading || request.headers.get('origin') === url.origin, 'Only this site\'s own pages can do that.', 403);
  must(!['cross-site', 'same-site'].includes(request.headers.get('sec-fetch-site')), 'Only this site\'s own pages can do that.', 403);
  const who = await whoIs(request, env);
  // the page says so when nobody can sign in yet
  if (!who) return data({ error: 'Sign in first.', open: !!(env.GITHUB_ID && env.GITHUB_SECRET) }, 401);
  const { uid } = who, home = account(env, uid);
  const route = `${method} ${kind}${id === undefined ? '' : '/ID'}${action === undefined ? '' : '/' + action}`;

  if (route === 'GET admin') {
    must(String(env.ADMINS ?? '').split(',').includes(uid), 'Not found', 404);
    const days = [1, 7, 30, 90].includes(Number(url.searchParams.get('days'))) ? Number(url.searchParams.get('days')) : 7;
    let body;
    try { body = await dashboard(env, days); } catch (e) { body = `<p>${String(e.message).replace(/[&<>]/g, c => `&#${c.charCodeAt(0)};`)}</p>`; }
    return new Response(dashboardPage(body, days), { headers: { ...headers, 'content-type': 'text/html; charset=utf-8', 'content-security-policy': "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'" } });
  }
  if (route === 'GET me') return data({ ...await home.view(), models: MODELS.map(({ id: model, name, note }) => ({ id: model, name, note })) });
  if (route === 'POST logout') return signOut(request, env, who);
  if (route === 'DELETE me') { await home.erase(); return data({}); }

  if (kind === 'records' && id !== undefined) {
    if (route === 'PUT records/ID') { const error = await home.putRecord(id, recordOf(id, await bodyOf(request))); must(!error, error); return data({}); }
    if (route === 'DELETE records/ID') { await home.remove('records', id); return data({}); }
  }
  if (id !== undefined) must(ID.test(id) && ['machines', 'agents', 'tools'].includes(kind) && await home.has(kind, id), 'It is not there any more.', 404);

  switch (route) {
    case 'POST machines': {
      const body = await bodyOf(request), settings = machineOf(body), files = filesOf(body.files), setup = text(body.setup ?? '', 'Setup commands', 20_000, 0);
      good(await home.useCommand());
      const made = newId(), { stub, key } = await savedMachine(env, uid, made);
      const error = await home.put('machines', made, settings, attached(body));
      must(!error, error);
      const result = await stub.createSaved(key, files);
      if (result.error) await home.remove('machines', made);
      good(result);
      // a setup that fails leaves the machine there, with what it said
      return data({ id: made, setup: setup ? await home.run(made, setup).catch(() => ({ error: 'The setup used too much computing time or memory, so nothing of it was saved.' })) : null });
    }
    case 'PUT machines/ID': { const body = await bodyOf(request), error = await home.put('machines', id, machineOf(body), attached(body)); must(!error, error); return data({}); }
    case 'DELETE machines/ID': { await home.remove('machines', id); await (await savedMachine(env, uid, id)).stub.remove(); return data({}); }
    case 'GET machines/ID': { good(await home.useCommand()); const { stub, key } = await savedMachine(env, uid, id); return data(good(await stub.stateSaved(key))); }
    case 'POST machines/ID/run': {
      const { command } = await bodyOf(request);
      must(typeof command === 'string' && command.length <= 1 << 20, 'Send a command.');
      let result;
      try { result = await home.run(id, command); } catch { throw new Refused('Stopped: that used too much computing time or memory. Nothing was saved; the machine is as it was before.', 503); }
      return data(good(result));
    }
    case 'GET machines/ID/files': {
      let path;
      try { path = rest.map(decodeURIComponent).join('/'); } catch { /* said below */ }
      must(path && !path.includes('\0') && path.split('/').every(p => p && p !== '.' && p !== '..'), 'That path is not valid.');
      good(await home.useCommand());
      const { stub, key } = await savedMachine(env, uid, id);
      return new Response(good(await stub.download(key, path)).data, { headers: { ...headers, 'content-type': 'application/octet-stream', 'content-disposition': 'attachment' } });
    }
    case 'POST tools': { const made = newId(), error = await home.put('tools', made, toolOf(made, await bodyOf(request), await home.view())); must(!error, error); return data({ id: made }); }
    case 'PUT tools/ID': { const error = await home.put('tools', id, toolOf(id, await bodyOf(request), await home.view())); must(!error, error); return data({}); }
    case 'DELETE tools/ID': await home.remove('tools', id); return data({});
    case 'POST agents': { const made = newId(), body = await bodyOf(request), error = await home.put('agents', made, agentSettings(body, await home.view()), attached(body)); must(!error, error); return data({ id: made }); }
    case 'PUT agents/ID': { const body = await bodyOf(request), error = await home.put('agents', id, agentSettings(body, await home.view()), attached(body)); must(!error, error); return data({}); }
    case 'DELETE agents/ID': { await home.remove('agents', id); await agentOf(env, uid, id).erase(); return data({}); }
    case 'GET agents/ID': return data(await agentOf(env, uid, id).view());
    case 'POST agents/ID/send': return data(good(await agentOf(env, uid, id).send(uid, id, text((await bodyOf(request)).text, 'Message', 20_000))));
    case 'POST agents/ID/decide': {
      const { call, yes, why = '' } = await bodyOf(request);
      must(typeof call === 'string' && typeof yes === 'boolean', 'Say yes or no to one call.');
      return data(good(await agentOf(env, uid, id).decide(call, yes, text(why, 'Reason', 2000, 0))));
    }
    case 'POST agents/ID/stop': await agentOf(env, uid, id).stop(); return data({});
    case 'POST agents/ID/clear': return data(good(await agentOf(env, uid, id).clear()));
    default: throw new Refused('Not found', 404);
  }
}

const newId = () => [...crypto.getRandomValues(new Uint8Array(16))].map(b => b.toString(16).padStart(2, '0')).join('');
