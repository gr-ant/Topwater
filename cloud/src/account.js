// One person's account: what they made, their secrets (encrypted, see vault.js), their sessions and what they used today.
// One Durable Object each, named by GitHub's number for them, so no query can ever mix two people up.
import { DurableObject } from 'cloudflare:workers';
import { derive, seal, secretPurpose } from './vault.js';

export const MAX = { machines: 5, agents: 5, tools: 20, records: 30, commands: 1000, web: 1000, neurons: 1500 }; // the last three a day
const SESSIONS = 10;

/** The object that runs a saved machine, and the key to its files. */
export const savedMachine = async (env, uid, id) => ({ stub: env.MACHINES.get(env.MACHINES.idFromName(`saved:${uid}:${id}`)), key: await derive(env, `machine:${uid}:${id}`) });
export const agentOf = (env, uid, id) => env.AGENTS.get(env.AGENTS.idFromName(`${uid}:${id}`));

export class Account extends DurableObject {
  get #kv() { return this.ctx.storage.kv; }
  get #uid() { return this.#kv.get('profile')?.uid; }
  #all(kind) { return this.#kv.get(kind) ?? {}; }
  #today() {
    const date = new Date().toISOString().slice(0, 10), day = this.#kv.get('today');
    return day?.date === date ? day : { date, commands: 0, web: 0, neurons: 0 };
  }

  exists() { return !!this.#uid; }

  signIn(uid, login, session, until) {
    const open = Object.entries(this.#all('sessions')).filter(([, end]) => end > Date.now()).sort((a, b) => b[1] - a[1]).slice(0, SESSIONS - 1);
    this.#kv.put('sessions', { ...Object.fromEntries(open), [session]: until });
    this.#kv.put('profile', { uid, login });
  }
  hasSession(session) { return (this.#all('sessions')[session] ?? 0) > Date.now(); }
  signOut(session) {
    const sessions = this.#all('sessions');
    delete sessions[session];
    this.#kv.put('sessions', sessions);
  }

  /** Everything the pages show. Never a secret's or a variable's value. */
  view() {
    const named = kind => Object.entries(this.#all(kind)).map(([id, it]) => ({ id, ...it }));
    return {
      login: this.#kv.get('profile').login, machines: named('machines'), agents: named('agents'), tools: named('tools'),
      records: Object.entries(this.#all('records')).map(([name, { iv, data, ...shown }]) => ({ name, ...shown })),
      today: this.#today(), max: MAX,
    };
  }

  /** Adds or changes a machine's, an agent's or a tool's settings. `names`: the secrets and variables attached to it, when they change. Returns what is wrong, or null. */
  put(kind, id, settings, names) {
    const all = this.#all(kind);
    if (!all[id] && Object.keys(all).length >= MAX[kind]) return `You can have ${MAX[kind]} ${kind}. Delete one first.`;
    if (kind === 'agents') {
      if (settings.machine && !this.#all('machines')[settings.machine]) return 'That machine is not there any more.';
      if (settings.tools.some(tool => !this.#all('tools')[tool])) return 'One of those tools is not there any more.';
    }
    if (kind === 'tools' && Object.entries(all).some(([other, tool]) => other !== id && tool.name === settings.name)) return `You already have a tool called ${settings.name}.`;
    if (names) {
      const records = this.#all('records'), missing = names.find(name => !Object.hasOwn(records, name));
      if (missing !== undefined) return `There is no secret or variable called ${missing}.`;
      for (const [name, r] of Object.entries(records)) r[kind] = [...r[kind].filter(it => it !== id), ...names.includes(name) ? [id] : []];
      this.#kv.put('records', records);
    }
    this.#kv.put(kind, { ...all, [id]: settings });
    return null;
  }
  has(kind, id) { return Object.hasOwn(this.#all(kind), id); }
  remove(kind, id) {
    const all = this.#all(kind);
    delete all[id];
    this.#kv.put(kind, all);
    if (kind === 'records') return;
    if (kind !== 'tools') {
      const records = this.#all('records');
      for (const r of Object.values(records)) r[kind] = r[kind].filter(it => it !== id);
      this.#kv.put('records', records);
    }
    if (kind === 'agents') return;
    const agents = this.#all('agents');
    for (const agent of kind === 'agents' ? [] : Object.values(agents)) {
      if (agent.machine === id) agent.machine = null;
      agent.tools = agent.tools.filter(tool => tool !== id);
    }
    this.#kv.put('agents', agents);
  }

  /** A secret or variable works `everywhere`, or only on the `machines` (for all that runs there) and for the `agents` (for their calls alone) it is attached to. */
  async putRecord(name, { secret, hosts, value, everywhere, machines, agents }) {
    const before = this.#all('records')[name];
    if (value === undefined && (!before || before.secret !== secret)) return 'Give it a value.'; // turning a secret into a variable would show it
    const sealed = value === undefined ? { iv: before.iv, data: before.data } : await seal(this.env, secretPurpose(this.#uid, name), value);
    const all = this.#all('records');
    if (!all[name] && Object.keys(all).length >= MAX.records) return `You can have ${MAX.records} secrets and variables. Delete one first.`;
    const there = (kind, ids) => ids ? ids.filter(id => this.has(kind, id)) : all[name]?.[kind] ?? [];
    this.#kv.put('records', { ...all, [name]: { secret, hosts, changed: Date.now(), everywhere: everywhere ?? all[name]?.everywhere ?? false, machines: there('machines', machines), agents: there('agents', agents), ...sealed } });
    return null;
  }

  /** All of them, and which are `usable` by a call from this machine, made by this agent or (null) by the person. */
  #records(machine, agent) { return Object.entries(this.#all('records')).map(([name, r]) => ({ name, ...r, usable: r.everywhere || r.machines.includes(machine) || (!!agent && r.agents.includes(agent)) })); }

  /** Counts whatever opens a machine, before it does. Returns why it can't go ahead, or null. */
  async useCommand() {
    const day = this.#today();
    if (day.commands >= MAX.commands) return { error: `That was today's ${MAX.commands} commands. More tomorrow (UTC).`, status: 429 };
    this.#kv.put('today', { ...day, commands: day.commands + 1 });
    if (!await this.env.GATE.get(this.env.GATE.idFromName('commands')).useCommand()) return { error: 'Everybody together has used up the commands for today. More tomorrow (UTC).', status: 429 };
    return null;
  }

  /** What a command on a machine may use. */
  async #access(id, agent) {
    if (!this.#all('machines')[id]) return { error: 'There is no such machine.', status: 404 };
    const refused = await this.useCommand();
    if (refused) return refused;
    const machine = this.#all('machines')[id], day = this.#today();
    if (!machine) return { error: 'There is no such machine.', status: 404 };
    return { uid: this.#uid, sites: machine.sites, write: machine.write, records: this.#records(id, agent), webLeft: Math.max(0, MAX.web - day.web) };
  }

  /** `tool`: see Machine.runSaved. `agent`: the one that runs it, when the person doesn't. */
  async run(id, command, tool = null, agent = null) {
    const access = await this.#access(id, agent);
    if (access.error) return access;
    const { stub, key } = await savedMachine(this.env, access.uid, id);
    const { requests = 0, ...result } = await stub.runSaved(key, command, access, tool);
    if (requests) this.useWeb(requests);
    return result;
  }

  useWeb(count) {
    const day = this.#today();
    if (count > 0 && day.web >= MAX.web) return false;
    this.#kv.put('today', { ...day, web: day.web + count });
    return true;
  }

  /** As Gate.useModel, for this person's share. */
  useModel(neurons) {
    const day = this.#today();
    if (neurons > 0 && day.neurons + neurons > MAX.neurons) return false;
    this.#kv.put('today', { ...day, neurons: Math.max(0, day.neurons + neurons) });
    return true;
  }

  /** What an agent needs for its next step, or null when it is gone. */
  agent(id) {
    const agent = this.#all('agents')[id];
    if (!agent) return null;
    const tools = this.#all('tools');
    return { agent, machine: this.#all('machines')[agent.machine] ?? null, tools: agent.tools.map(tool => tools[tool]).filter(Boolean), records: this.#records(agent.machine, id) };
  }

  /** Deletes the account and everything in it. */
  async erase() {
    const uid = this.#uid;
    await Promise.all([
      ...Object.keys(this.#all('agents')).map(id => agentOf(this.env, uid, id).erase()),
      ...Object.keys(this.#all('machines')).map(async id => (await savedMachine(this.env, uid, id)).stub.remove()),
    ]);
    await this.ctx.storage.deleteAll();
  }
}
