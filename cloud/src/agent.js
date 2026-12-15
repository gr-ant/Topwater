// An agent: the engine in ../../agent/typescript, one step per alarm of this object, so a long job is many short ones and
// nothing waits in between. The models, the limits and the way out to the internet are this file's.
import { DurableObject } from 'cloudflare:workers';
import { Client, StreamableHTTPClientTransport } from '@modelcontextprotocol/client';
import { Agent as Engine, newState } from '../../agent/typescript/src/agent.js';
import { AgentFileError, checkAgent } from '../../agent/typescript/src/check.js';
import { chatMessages, chatReply, chatTools } from '../../agent/typescript/src/model.js';
import { parseYaml } from '../../agent/typescript/src/read.js';
import { reasonOf, track } from './analytics.js';
import { account, pseudonym } from './auth.js';
import { isSite, seal, standIn, unseal, wayOut } from './vault.js';

/** Cloudflare's own models. `in` and `out`: neurons per million tokens, from its price list. */
export const MODELS = [
  { id: '@cf/openai/gpt-oss-120b', name: 'GPT-OSS 120B', note: 'quicker and more accurate', in: 31818, out: 68182 },
  { id: '@cf/zai-org/glm-4.7-flash', name: 'GLM 4.7 Flash', note: 'slower, a second opinion', in: 5500, out: 36400 },
];
const MAX = { steps: 25, minutes: 20, command_seconds: 30 }, MAX_ANSWER = 4000, MODEL_MS = 90_000;
/** What a person can write about an agent in YAML. The rest of the file comes from the form, its machine, its tools and the secrets. */
const RULES = ['bash', 'tools', 'before_tool', 'after_tool', 'before_finish', 'long_output', 'when_full', 'limits'];

/** A saved tool as the agent file has it. */
const fileTool = ({ description, input, run, sites, write, undo }) => ({ description, input, run, ...sites.length && { web: { sites, methods: write ? ['GET', 'POST', 'PUT', 'PATCH', 'DELETE'] : ['GET'] } }, ...undo && { on_fail: 'undo' } });

/** The agent as an agent file (spec/agent), with its saved `tools`. Throws AgentFileError. */
export function agentFile(agent, machine, tools) {
  const rules = agent.rules?.trim() ? parseYaml(agent.rules) : {};
  if (!rules || typeof rules !== 'object' || Array.isArray(rules)) throw new AgentFileError(['Rules: should be a set of settings, such as `before_finish:`']);
  const other = Object.keys(rules).find(key => !RULES.includes(key));
  if (other !== undefined) throw new AgentFileError([`Rules: there is no setting called "${other.slice(0, 80)}" here. There are: ${RULES.join(', ')}`]);
  const commands = tools.filter(tool => tool.kind === 'bash'), servers = tools.filter(tool => tool.kind === 'mcp');
  const twice = commands.find(tool => Object.hasOwn(Object(rules.tools), tool.name));
  if (twice) throw new AgentFileError([`Rules: there is already a tool called "${twice.name}" among this agent's tools`]);
  const ask = tools.filter(tool => tool.ask).map(tool => ({ match: tool.kind === 'mcp' ? `${tool.name}__*` : tool.name, ask: true }));
  for (const key of ['before_tool', 'tools']) if (key in rules && typeof rules[key] !== 'object') throw new AgentFileError([`${key}: should be a ${key === 'tools' ? 'set of settings' : 'list'}`]);
  if (!machine && commands.length) throw new AgentFileError([`${commands[0].name} runs on a machine, so choose one`]);
  if (!machine && Object.keys(rules).some(key => ['tools', 'before_tool', 'after_tool', 'before_finish'].includes(key))) throw new AgentFileError(['Rules run on a machine, so choose one']);
  const file = checkAgent({
    ...rules, topwater: 1, name: agent.name, instructions: agent.instructions, model: { use: agent.model, retry: 1, max_tokens: MAX_ANSWER },
    ...machine ? { machine: { sites: machine.sites, methods: machine.write ? ['GET', 'POST', 'PUT', 'PATCH', 'DELETE'] : ['GET'] } } : { bash: false },
    ...commands.length && { tools: { ...rules.tools, ...Object.fromEntries(commands.map(tool => [tool.name, fileTool(tool)])) } },
    ...ask.length && { before_tool: [...rules.before_tool ?? [], ...ask] },
    mcp: Object.fromEntries(servers.map(({ name, url, secret }) => [name, { url, ...secret && { secret } }])),
  });
  for (const [name, tool] of Object.entries(file.tools ?? {})) for (const site of tool.web?.sites ?? []) if (!isSite(site)) throw new AgentFileError([`tools.${name}.web.sites: ${site} is not a public site`]);
  // a long conversation could cost a whole day's share in one step
  file.when_full = { ...file.when_full, after: Math.min(file.when_full?.after ?? 40_000, 60_000) };
  file.long_output = { ...file.long_output, keep: Math.min(file.long_output?.keep ?? 8000, 20_000) };
  return file;
}

function notesOn({ machine, records }) {
  const lines = ['Answer without Markdown: the person sees your text as it is.'];
  if (!machine) return lines[0];
  lines.push('The machine has no Python, no Node and no package installation. To make a Word, Excel or PowerPoint file, write its text to a Markdown or CSV file first, then run `office create report.docx report.md`; read such files with `to-markdown FILE`.');
  const secrets = records.filter(r => r.secret && r.usable), variables = records.filter(r => !r.secret && r.usable);
  if (secrets.length) lines.push(`These variables stand for secrets: ${secrets.map(s => `$${s.name} (for ${s.hosts.join(', ')})`).join('; ')}. Each holds a stand-in, and the real value is put in on the way to those sites, only in a request header, such as curl -H "Authorization: Bearer $${secrets[0].name}". You can't see the value, and don't need to.`);
  if (variables.length) lines.push(`These variables are set too: ${variables.map(v => `$${v.name}`).join(', ')}.`);
  return lines.join('\n\n');
}

/** An error whose message is meant for the person, and which asking again won't mend. */
const final = message => Object.assign(new Error(message), { retry: false });
const within = (promise, ms, message, signal) => {
  let timer, stopped;
  return Promise.race([promise, new Promise((_, no) => {
    timer = setTimeout(() => no(new Error(message)), ms);
    signal?.addEventListener('abort', stopped = () => no(new Error('stopped')), { once: true });
    if (signal?.aborted) stopped();
  })]).finally(() => { clearTimeout(timer); signal?.removeEventListener('abort', stopped); });
};

export class Agent extends DurableObject {
  /** The engine while a step runs. */
  #engine = null;
  get #kv() { return this.ctx.storage.kv; }
  get #purpose() { const { uid, id } = this.#kv.get('who'); return `agent:${uid}:${id}`; }
  async #state() { const sealed = this.#kv.get('state'); return sealed ? JSON.parse(await unseal(this.env, this.#purpose, sealed)) : newState(); }
  /** `run` is what the next alarm and the page need to know; the conversation is sealed. */
  async #keep(state, more = {}) {
    const sealed = await seal(this.env, this.#purpose, JSON.stringify(state));
    const who = this.#kv.get('who'), before = this.#kv.get('run')?.status;
    if (!who) return; // deleted meanwhile
    this.#kv.put('state', sealed);
    // a run ends when it stops working: done, waiting for a yes, failed or stopped
    if (before === 'working' && state.status !== 'working') track(this.env, 'agent', { detail: state.status === 'failed' ? `failed: ${reasonOf(state.reason)}` : state.status, who: await pseudonym(this.env, who.uid), n: state.steps });
    this.#kv.put('run', { status: state.status, reason: state.reason, steps: state.steps, ...more });
  }

  /** One of send, decide and clear at a time, and none while a step runs. */
  async #change(act) {
    const busy = { error: 'It is still working. Wait, or stop it first.', status: 409 };
    if (this.#engine || this.#kv.get('run')?.inStep) return busy;
    return this.ctx.blockConcurrencyWhile(async () => {
      const engine = new Engine({}, {}, await this.#state()); // only to change the conversation: it has no tools and does no step
      if (engine.state.status === 'working') return busy;
      const error = act(engine);
      if (error) return { error, status: 409 };
      await this.#keep(engine.state);
      if (engine.state.status === 'working') await this.ctx.storage.setAlarm(Date.now());
      return {};
    });
  }
  async send(uid, id, text) {
    this.#kv.put('who', { uid, id });
    return this.#change(engine => engine.state.status === 'waiting' ? 'It is waiting for your answer. Allow or refuse that first, or stop it.' : void engine.send(text));
  }
  /** `call`: the one the person saw, so that a late click can't allow another. */
  async decide(call, yes, why) {
    if (!this.#kv.get('who')) return { error: 'Nothing is waiting for an answer.', status: 409 };
    return this.#change(engine => engine.waitingFor?.id !== call ? 'That is not waiting for an answer any more.' : void engine.decide(yes, why));
  }
  async clear() {
    if (!this.#kv.get('who')) return {};
    return this.#change(engine => { if (engine.state.status === 'waiting') return 'Stop it first.'; Object.assign(engine.state, newState()); });
  }
  async stop() {
    const run = this.#kv.get('run');
    if (this.#engine) { this.#engine.stop(); this.#kv.put('run', { ...run, status: 'stopped', reason: 'Stopped.' }); return; }
    if (!['working', 'waiting'].includes(run?.status)) return;
    await this.ctx.blockConcurrencyWhile(async () => { const engine = new Engine({}, {}, await this.#state()); engine.stop(); await this.#keep(engine.state, { inStep: this.#kv.get('run')?.inStep }); }); // a step that is still connecting sees it when it starts
  }
  async erase() { this.#engine?.stop(); await this.ctx.storage.deleteAlarm(); await this.ctx.storage.deleteAll(); }

  async view() {
    const { status = 'idle', reason = '', steps = 0 } = this.#kv.get('run') ?? {};
    if (!this.#kv.get('who')) return { status, reason, steps, log: [], waiting: null };
    const engine = new Engine({}, {}, await this.#state()), shown = ({ id, name, input }) => ({ id, name, input: typeof input === 'string' ? input : JSON.stringify(input) ?? '' });
    return { status, reason, steps, log: engine.state.log.map(({ role, text, from, call, calls }) => ({ role, text, from, call, calls: calls?.map(shown) })), waiting: status === 'waiting' && engine.waitingFor ? shown(engine.waitingFor) : null };
  }

  async alarm() {
    const run = this.#kv.get('run');
    if (run?.status !== 'working') { if (run?.inStep) this.#kv.put('run', { ...run, inStep: false }); return; } // stopped in a step that then crashed
    const state = await this.#state(), failed = reason => this.#keep({ ...state, status: 'failed', reason });
    // Cloudflare runs an alarm again after a crash, and what the step had already done must not be done twice
    if (run.inStep) return failed('The last step was cut off. Say "go on" to continue from there.');
    this.#kv.put('run', { ...run, steps: state.steps + 1, inStep: true });
    const clients = [];
    try {
      const { uid, id } = this.#kv.get('who'), home = account(this.env, uid), setup = await home.agent(id);
      if (!setup) throw final('This agent was deleted.');
      const file = agentFile(setup.agent, setup.machine, setup.tools), { mcp, notes } = await this.#connect(file, setup, uid, home, clients);
      const engine = new Engine(file, {
        max: MAX, mcp, notes: [notesOn(setup), notes].filter(Boolean).join('\n\n'),
        model: request => this.#ask(request, home),
        machine: { run: async (command, options) => {
          let result;
          try { result = await home.run(setup.agent.machine, command, options, id); } catch { throw new Error('that used too much computing time or memory. Nothing was saved; the machine is as it was before.'); }
          if (result.error) throw new Error(result.error);
          return result;
        } },
      }, state);
      await engine.open();
      if (this.#kv.get('run')?.status !== 'working') engine.stop(); else this.#engine = engine;
      await engine.step();
      await this.#keep(state);
      if (state.status === 'working' && this.#kv.get('who')) await this.ctx.storage.setAlarm(Date.now());
    } catch (e) {
      if (this.#kv.get('who')) await failed(e?.retry === false || e instanceof AgentFileError || /^(the rule|there are|mcp\.)/.test(e?.message) ? e.message : 'Something went wrong on our side. Try again.');
    } finally {
      this.#engine = null;
      await Promise.allSettled(clients.map(c => c.close()));
    }
  }

  async #ask({ model: wanted, system, log, tools, maxTokens, signal }, home) {
    const model = MODELS.find(m => m.id === wanted) ?? MODELS[0], body = { messages: chatMessages(system, log), max_tokens: Math.min(maxTokens, MAX_ANSWER), ...tools.length && { tools: chatTools(tools) } };
    // at most: no model here makes more than one token of two bytes
    const most = Math.ceil((new TextEncoder().encode(JSON.stringify(body)).length / 2 * model.in + MAX_ANSWER * model.out) / 1e6);
    const gate = this.env.GATE.get(this.env.GATE.idFromName('model'));
    if (!await home.useModel(most)) { track(this.env, 'model', { model: model.id, detail: 'limit: one person' }); throw final('you have used your share of the free model for today. More tomorrow (UTC).'); }
    if (!await gate.useModel(most)) { track(this.env, 'model', { model: model.id, detail: 'limit: everybody' }); await home.useModel(-most); throw final('everybody together has used the free model up for today. More tomorrow (UTC).'); }
    // MODEL: the tests' stand-in. What a failed call cost is unknown, so it stays counted.
    const asked = this.env.MODEL ? fetch(this.env.MODEL, { method: 'POST', body: JSON.stringify({ model: model.id, ...body }) }).then(r => r.json()) : this.env.AI.run(model.id, body);
    const settled = asked.then(async answer => {
      const unused = Math.floor(most - (answer.usage?.neurons ?? most));
      if (unused > 0) await Promise.all([home.useModel(-unused), gate.useModel(-unused)]);
      return answer;
    });
    settled.catch(() => {}); // when it was stopped or took too long, nobody waits for it any more
    let answer;
    const started = Date.now(), done = (detail, n = most) => track(this.env, 'model', { model: model.id, detail, n, ms: Date.now() - started });
    try { answer = await within(settled, MODEL_MS, 'late', signal); } catch (e) {
      done(e.message === 'late' ? 'too slow' : e.message === 'stopped' ? 'stopped' : 'no answer');
      throw e.message === 'late' ? final('it took too long. Try again.') : new Error('it did not answer just now. Try again in a minute.');
    }
    done(answer.choices?.[0]?.finish_reason === 'length' ? 'cut off' : 'ok', answer.usage?.neurons ?? most);
    const reply = chatReply(answer);
    if (answer.choices[0].finish_reason === 'length' && !reply.text && !reply.calls.length) throw final('it ran out of room before it answered. Ask for something smaller.');
    return reply;
  }

  /** The agent's MCP servers, through the same way out as curl. One that can't be reached is left out of `file`, and the model told. */
  async #connect(file, { tools, records }, uid, home, clients) {
    const mcp = {};
    let notes = '';
    await Promise.all(tools.filter(tool => tool.kind === 'mcp').map(async server => {
      try {
        const send = wayOut(this.env, uid, records.map(r => ({ ...r, usable: r.name === server.secret }))); // its own secret and no other
        const client = new Client({ name: 'tpwtr.com', version: '1.0.0' });
        clients.push(client);
        const transport = new StreamableHTTPClientTransport(new URL(server.url), {
          requestInit: server.secret ? { headers: { authorization: `Bearer ${standIn(server.secret)}` } } : {},
          fetch: async (url, init = {}) => {
            if ((init.method ?? 'GET') === 'GET') return new Response(null, { status: 405 }); // the optional stream of notices, which never ends
            if (!await home.useWeb(1)) throw new Error("today's web requests are used up");
            const r = await send({ method: init.method, url: String(url), headers: [...new Headers(init.headers)], body: init.body, maxBytes: 2 << 20, signal: init.signal ?? AbortSignal.timeout(60_000) });
            return new Response([101, 204, 205, 304].includes(r.status) ? null : r.body, { status: r.status, headers: r.headers });
          },
        });
        await within(client.connect(transport), 20_000, 'it took too long');
        const offered = await within(client.listTools(), 20_000, 'it took too long');
        mcp[server.name] = { listTools: async () => offered, callTool: call => within(client.callTool(call), 60_000, 'it took too long') };
      } catch (e) {
        delete file.mcp[server.name];
        file.before_tool = file.before_tool?.filter(rule => rule.match !== `${server.name}__*`); // a rule for nothing would be an error
        notes += `The MCP server "${server.name}" could not be reached (${String(e.message).slice(0, 200)}). Tell the person if you need it.\n`;
      }
    }));
    return { mcp, notes };
  }
}
