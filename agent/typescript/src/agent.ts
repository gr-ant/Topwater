// The engine: spec/agent/README.md, step by step. It holds no model, network or machine of its own; the host gives it those.
import { matches, type AgentFile, type ToolInput, type Web } from './check.js';
import { MESSAGES } from './spec.generated.js';

/** One entry of the conversation. `call` is the id of the call a result belongs to. */
export type Entry =
  | { role: 'user'; text: string; from?: 'check' | 'engine' }
  | { role: 'assistant'; text: string; calls?: Call[] }
  | { role: 'tool'; text: string; call: string; name: string };
/** A tool the model asked for. `input` is what it sent, which may be anything. */
export interface Call { id: string; name: string; input: unknown }

export interface ModelTool { name: string; description: string; parameters: object }
export interface ModelRequest { model: string; system: string; log: readonly Entry[]; tools: ModelTool[]; maxTokens: number; temperature?: number; signal: AbortSignal }
export interface ModelReply { text?: string; calls?: { name: string; input: unknown }[]; tokens?: number }
/** Asks a model. An error with `retry: false` is not worth asking again for. */
export type Model = (request: ModelRequest) => Promise<ModelReply>;

export interface RunOptions {
  /** Run in a shell of its own on the same files, so that nothing the model defined (functions, aliases, PATH) changes what the command does. */
  own?: boolean;
  /** Variables for this run. Only with `own`. */
  env?: Record<string, string>;
  /** What it may reach: the machine's sites, nothing, or other ones. */
  web: 'machine' | 'none' | Web;
  /** Put the files back when it fails. */
  undo?: boolean;
  seconds: number;
}
export interface Machine {
  run(command: string, options: RunOptions): Promise<{ output: string; exitCode: number }>;
  /** Remembers the machine as it is, and returns what puts it back. Without it, `undo` is not there. */
  checkpoint?(): () => void;
}

/** A connected MCP server. */
export interface McpClient {
  listTools(): Promise<{ tools: { name: string; description?: string; inputSchema: unknown }[] }>;
  callTool(call: { name: string; arguments: Record<string, unknown> }): Promise<unknown>;
}

export interface Host {
  model: Model;
  machine: Machine;
  /** By the server's name in the file. */
  mcp?: Record<string, McpClient>;
  /** The most any file may use; a file can only ask for less. */
  max?: { steps?: number; minutes?: number; tokens?: number; command_seconds?: number };
  /** Anything else the model has to know about where it runs. */
  notes?: string;
  now?: () => number;
  wait?: (ms: number) => Promise<void>;
}

export type Status = 'idle' | 'working' | 'waiting' | 'done' | 'stopped' | 'failed';
export interface State {
  status: Status;
  /** Why it stopped or failed, for a person. */
  reason: string;
  log: Entry[];
  /** Since the last message from a person. */
  steps: number; ms: number; tokens: number;
  /** For ids and file names. */
  calls: number; saved: number;
  /** A person's answer to the call that waits for one. */
  answer?: { call: string; yes: boolean; why: string };
}
export const newState = (): State => ({ status: 'idle', reason: '', log: [], steps: 0, ms: 0, tokens: 0, calls: 0, saved: 0 });

interface Tool { definition: ModelTool; use: (input: Record<string, unknown>) => Promise<{ text: string; failed: boolean }> }

const fill = (text: string, values: Record<string, unknown>) => text.replace(/\{([a-z]+)\}/gi, (whole, key) => Object.hasOwn(values, key) ? String(values[key]) : whole);
const sizeOf = (value: unknown) => JSON.stringify(value).length;
const least = (...values: (number | undefined)[]) => Math.min(...values.filter(v => v !== undefined));
const why = (e: unknown) => String(e instanceof Error ? e.message : e).slice(0, 300);
const asInput = (spec: string | ToolInput): ToolInput => typeof spec === 'string' ? { type: spec as ToolInput['type'] } : spec;
const MAX_INPUT = 1_000_000, MAX_CALLS = 8, MAX_TOOLS = 100, MODEL_MS = 120_000;

export class Agent {
  private tools = new Map<string, Tool>();
  private before: { state: string; restore?: () => void }[] = [];
  private stopper = new AbortController();
  private readonly limits;

  constructor(readonly file: AgentFile, private readonly host: Host, readonly state: State = newState()) {
    const { limits = {} } = file, { max = {} } = host;
    this.limits = {
      steps: least(limits.steps ?? 25, max.steps), ms: least(limits.minutes ?? 10, max.minutes) * 60_000,
      tokens: least(limits.tokens, max.tokens, Infinity), seconds: least(limits.command_seconds ?? 30, max.command_seconds),
    };
  }

  /** Makes the tools ready. Call it once, before anything else. Throws when a rule or a list names a tool that isn't there. */
  async open(): Promise<this> {
    const { file, host } = this, add = (tool: Tool) => {
      if (this.tools.has(tool.definition.name)) throw new Error(`there are two tools called ${tool.definition.name}`);
      this.tools.set(tool.definition.name, tool);
    };
    if (file.bash !== false) add({
      definition: { name: 'bash', description: MESSAGES.tool.bash, parameters: { type: 'object', properties: { command: { type: 'string', description: MESSAGES.tool.command } }, required: ['command'] } },
      use: ({ command }) => this.run(command as string, { web: 'machine' }),
    });
    for (const [name, tool] of Object.entries(file.tools ?? {})) {
      const inputs = Object.entries(tool.input ?? {}).map(([key, spec]) => [key, asInput(spec)] as const);
      add({
        definition: {
          name, description: tool.description,
          parameters: { type: 'object', properties: Object.fromEntries(inputs.map(([key, { optional, ...schema }]) => [key, schema])), required: inputs.filter(([, s]) => !s.optional).map(([key]) => key) },
        },
        use: input => this.run(tool.run, { own: true, env: Object.fromEntries(Object.entries(input).map(([k, v]) => [k, String(v)])), web: tool.web ?? 'machine', undo: tool.on_fail === 'undo' }),
      });
    }
    for (const [server, { tools: only }] of Object.entries(file.mcp ?? {})) {
      const client = host.mcp?.[server];
      if (!client) throw new Error(`the MCP server ${server} is not connected`);
      const offered = (await client.listTools()).tools;
      for (const name of only ?? []) if (!offered.some(t => t.name === name)) throw new Error(`mcp.${server}.tools: the server has no tool called ${name}`);
      for (const tool of offered.filter(t => !only || only.includes(t.name))) add({
        definition: { name: `${server}__${tool.name}`.replace(/[^A-Za-z0-9_-]/g, '_').slice(0, 64), description: (tool.description ?? '').slice(0, 1000), parameters: tool.inputSchema as object },
        use: async input => {
          try {
            const { content = [], isError = false } = await client.callTool({ name: tool.name, arguments: input }) as { content?: { type: string; text?: string }[]; isError?: boolean };
            const text = content.map(c => c.type === 'text' ? c.text : `[${c.type}, not shown]`).join('\n');
            return { text: isError ? fill(MESSAGES.tool.failed, { why: text }) : text || MESSAGES.tool.empty, failed: isError };
          } catch (e) { return { text: fill(MESSAGES.tool.failed, { why: why(e) }), failed: true }; }
        },
      });
    }
    if (this.tools.size > MAX_TOOLS) throw new Error(`there are more than ${MAX_TOOLS} tools; list the ones you need under mcp.NAME.tools`);
    for (const rule of [...(file.before_tool ?? []), ...(file.after_tool ?? [])])
      if (![...this.tools.keys()].some(name => matches(rule.match, name))) throw new Error(`the rule for "${rule.match}" matches no tool this agent has`);
    return this;
  }

  /** The agent's last words. */
  get answer(): string { const last = this.state.log.at(-1); return last?.role === 'assistant' ? last.text : ''; }
  /** The call a person has to agree to, while `status` is waiting. */
  get waitingFor(): Call | undefined { return this.state.status === 'waiting' ? this.pending()[0] : undefined; }

  /** A message from a person. `step` or `work` does the work. */
  send(text: string): void {
    if (['working', 'waiting'].includes(this.state.status)) throw new Error('the agent is still busy');
    Object.assign(this.state, { status: 'working', reason: '', steps: 0, ms: 0, tokens: 0 });
    this.state.log.push({ role: 'user', text });
    this.stopper = new AbortController();
  }

  /** A person's answer about `waitingFor`. */
  decide(yes: boolean, why = ''): void {
    const call = this.waitingFor;
    if (!call) throw new Error('nothing is waiting for an answer');
    Object.assign(this.state, { status: 'working', answer: { call: call.id, yes, why: why.slice(0, 2000) } });
  }

  /** Ends the work. A tool that is running finishes first. */
  stop(): void { this.stopper.abort(); this.end('stopped', MESSAGES.stop.person); }

  /** Works until it is done, waits for a person or stops. */
  async work(): Promise<State> { while (this.state.status === 'working') await this.step(); return this.state; }

  /** Sends `text` and works until it is done, waits for a person or stops. */
  ask(text: string): Promise<State> { this.send(text); return this.work(); }

  /** Takes back the last step: the machine's files and the conversation, but not what was sent to other systems. False when there is none. */
  undo(): boolean {
    if (this.state.status === 'working') throw new Error('the agent is still busy');
    const last = this.before.pop();
    if (!last) return false;
    last.restore?.();
    for (const key of Object.keys(this.state)) delete (this.state as any)[key];
    Object.assign(this.state, JSON.parse(last.state), { status: 'idle' });
    return true;
  }

  /** One answer from the model and the tools it asks for. */
  async step(): Promise<void> {
    const { state, host, limits } = this;
    if (state.status !== 'working') return;
    const now = host.now ?? Date.now, from = now(), { signal } = this.stopper;
    try {
      if (!this.pending().length) {
        if (state.steps >= limits.steps) return this.end('stopped', fill(MESSAGES.stop.steps, { count: limits.steps }));
        if (state.ms >= limits.ms) return this.end('stopped', fill(MESSAGES.stop.minutes, { count: limits.ms / 60_000 }));
        if (state.tokens >= limits.tokens) return this.end('stopped', fill(MESSAGES.stop.tokens, { count: state.tokens }));
        if (host.machine.checkpoint) {
          this.before.push({ state: JSON.stringify(state), restore: host.machine.checkpoint() });
          if (this.before.length > 100) this.before.shift();
        }
        state.steps++;
        let reply: ModelReply;
        try {
          await this.makeRoom();
          reply = await this.model(state.log, [...this.tools.values()].map(t => t.definition), this.briefing());
        } catch (e) { if (!signal.aborted) this.end('failed', fill(MESSAGES.stop.model, { why: why(e) })); return; }
        if (signal.aborted) return;
        const calls = (reply.calls ?? []).slice(0, MAX_CALLS).map(({ name, input }) => ({ id: `c${++state.calls}`, name: String(name).slice(0, 100), input }));
        if (!calls.length && !reply.text?.trim()) return this.end('failed', MESSAGES.stop.empty);
        state.log.push({ role: 'assistant', text: reply.text ?? '', ...calls.length && { calls } });
        if (!calls.length) return await this.finish();
      }
      for (const call of this.pending()) {
        const text = await this.use(call);
        if (signal.aborted && text === null) return this.skipRest();
        if (text === null) { state.status = 'waiting'; return; }
        state.log.push({ role: 'tool', text, call: call.id, name: call.name });
        if (signal.aborted) return this.skipRest();
      }
    } finally { state.ms += now() - from; }
  }

  // ---------- the model ----------

  private briefing(): string {
    const { file, host } = this, t = MESSAGES.briefing, { sites = [], methods = ['GET'], secrets = {} } = file.machine ?? {};
    const own = Object.keys(secrets).filter(s => sites.includes(s));
    return [
      fill(t.intro, { name: file.name, date: new Date((host.now ?? Date.now)()).toISOString().slice(0, 10) }),
      ...file.bash === false ? [] : [t.machine, sites.length ? fill(t.sites, { sites: sites.join(', '), methods: methods.join(', ') }) : t.noSites, ...own.length ? [fill(t.secrets, { sites: own.join(', ') })] : []],
      ...host.notes ? [host.notes] : [], t.untrusted,
      ...file.instructions?.trim() ? [fill(t.instructions, { text: file.instructions.trim() })] : [],
    ].join('\n\n');
  }

  /** Asks the file's model, again when that fails, and then the fallback. */
  private async model(log: readonly Entry[], tools: ModelTool[], system: string): Promise<ModelReply> {
    const { state, host, limits } = this, { signal } = this.stopper;
    const { use, retry = 2, fallback, max_tokens: maxTokens = 4000, temperature } = typeof this.file.model === 'string' ? { use: this.file.model } as Exclude<AgentFile['model'], string> : this.file.model;
    const wait = host.wait ?? (ms => new Promise<void>(done => setTimeout(done, ms)));
    const once = async (model: string) => {
      const reply = await host.model({ model, system, log, tools, maxTokens, ...temperature !== undefined && { temperature }, signal: AbortSignal.any([signal, AbortSignal.timeout(Math.max(1000, Math.min(MODEL_MS, limits.ms - state.ms)))]) });
      state.tokens += reply.tokens ?? 0;
      return reply;
    };
    for (let tried = 0; ; tried++) {
      try { return await once(use); } catch (e) {
        if (signal.aborted) throw e;
        if (tried >= retry || (e as { retry?: boolean })?.retry === false) { if (fallback) return once(fallback); throw e; }
        await wait(1000 * 2 ** tried);
      }
    }
  }

  /** Shortens a conversation that has grown past `when_full.after` to about half of that. */
  private async makeRoom(): Promise<void> {
    const { state } = this, { after = 200_000, do: how = 'drop' } = this.file.when_full ?? {};
    if (sizeOf(state.log) <= after) return;
    let at = state.log.length - 1;
    for (let i = at, size = 0; i > 0 && (size += sizeOf(state.log[i])) <= after / 2; i--) at = i;
    while (at > 0 && state.log[at].role === 'tool') at--; // a result stays with its call
    if (at <= 0) return;
    const old = state.log.slice(0, at), asked = state.log.findLast(e => e.role === 'user' && !e.from)?.text ?? old.find(e => e.role === 'user')?.text ?? '';
    const request = asked.slice(0, Math.floor(after / 8));
    const text = how === 'drop' ? fill(MESSAGES.full.dropped, { request })
      : fill(MESSAGES.full.summarized, { request, summary: ((await this.model([...old, { role: 'user', text: MESSAGES.full.ask, from: 'engine' }], [], this.briefing())).text ?? '').slice(0, Math.floor(after / 4)) });
    state.log.splice(0, at, { role: 'user', text, from: 'engine' });
  }

  // ---------- the tools ----------

  /** What the model asked for last and has no result yet. */
  private pending(): Call[] {
    const { log } = this.state, at = log.findLastIndex(e => e.role !== 'tool'), last = log[at];
    if (last?.role !== 'assistant' || !last.calls) return [];
    const have = new Set(log.slice(at + 1).map(e => (e as { call?: string }).call));
    return last.calls.filter(c => !have.has(c.id));
  }

  private skipRest(): void { for (const { id, name } of this.pending()) this.state.log.push({ role: 'tool', text: MESSAGES.tool.stopped, call: id, name }); }
  private end(status: 'stopped' | 'failed', reason: string): void {
    if (!['working', 'waiting'].includes(this.state.status)) return;
    const waiting = this.state.status === 'waiting';
    Object.assign(this.state, { status, reason });
    if (waiting) this.skipRest();
  }

  private async run(command: string, options: Omit<RunOptions, 'seconds'>): Promise<{ text: string; failed: boolean }> {
    try {
      const { output, exitCode } = await this.host.machine.run(command, { ...options, seconds: this.limits.seconds });
      return { text: exitCode !== 0 && options.undo ? `${output}\n${MESSAGES.tool.undone}` : output, failed: exitCode !== 0 };
    } catch (e) { return { text: fill(MESSAGES.tool.failed, { why: why(e) }), failed: true }; }
  }
  /** A rule's own command: in a shell of its own, and without a network. */
  private async rule(command: string, env: Record<string, string>) {
    const result = await this.run(command, { own: true, env, web: 'none' });
    return { ...result, printed: result.text.replace(/\n?\[exit code \d+\]$/, '') };
  }

  /** A call's result for the model, or null when a person has to agree first. */
  private async use(call: Call): Promise<string | null> {
    const t = MESSAGES.tool, tool = this.tools.get(call.name), { file, state } = this;
    if (!tool) return fill(t.unknown, { name: call.name });
    const { input } = call;
    if (!input || typeof input !== 'object' || Array.isArray(input) || sizeOf(input) > MAX_INPUT) return t.notObject;
    const wrong = this.wrongInput(call.name, input as Record<string, unknown>);
    if (wrong) return wrong;

    const rules = (file.before_tool ?? []).filter(r => matches(r.match, call.name));
    const env = { TOOL: call.name, INPUT: JSON.stringify(input), ...call.name === 'bash' && { COMMAND: (input as { command: string }).command } };
    const said = state.answer?.call === call.id ? state.answer : undefined;
    if (said && !said.yes) { delete state.answer; return said.why ? fill(t.refusedWhy, { why: said.why }) : t.refused; }
    for (const { check } of rules) {
      const result = check && await this.rule(check, env);
      if (result && result.failed) return this.shorten(result.printed ? fill(t.blockedWhy, { why: result.printed }) : t.blocked);
    }
    if (!said && rules.some(r => r.ask)) return null;
    delete state.answer;

    let { text } = await tool.use(input as Record<string, unknown>);
    for (const { run } of (file.after_tool ?? []).filter(r => matches(r.match, call.name))) {
      const result = await this.rule(run, { TOOL: call.name, RESULT: text });
      if (result.failed) return t.withheld;
      text = result.text;
    }
    return this.shorten(text);
  }

  private wrongInput(name: string, input: Record<string, unknown>): string | null {
    const t = MESSAGES.tool, inputs: Record<string, ToolInput> = name === 'bash' ? { command: { type: 'string' } }
      : Object.hasOwn(this.file.tools ?? {}, name) ? Object.fromEntries(Object.entries(this.file.tools![name].input ?? {}).map(([k, s]) => [k, asInput(s)])) : {};
    if (name !== 'bash' && !Object.hasOwn(this.file.tools ?? {}, name)) return null; // an MCP server checks its own
    for (const [key, spec] of Object.entries(inputs)) {
      const value = Object.hasOwn(input, key) ? input[key] : undefined;
      if (value === undefined) { if (spec.optional) continue; return fill(t.missing, { input: key }); }
      const ok = spec.type === 'integer' ? Number.isSafeInteger(value) : spec.type === 'number' ? Number.isFinite(value) : typeof value === spec.type;
      if (!ok || (typeof value === 'string' && value.includes('\0'))) return fill(t.type, { input: key, type: { string: 'text', integer: 'a whole number', number: 'a number', boolean: 'true or false' }[spec.type] });
      if (spec.enum && !spec.enum.includes(value as string)) return fill(t.enum, { input: key, values: spec.enum.join(', ') });
    }
    const extra = Object.keys(input).find(key => !Object.hasOwn(inputs, key));
    return extra === undefined ? null : fill(t.extra, { input: extra.slice(0, 80) });
  }

  /** The start and the end of a long result, with the whole of it in a file when the agent file says so. */
  private async shorten(text: string): Promise<string> {
    const { keep = 20_000, save_to: folder } = this.file.long_output ?? {};
    if (text.length <= keep) return text;
    const head = Math.floor(keep * 0.8), count = text.length - keep;
    let path: string | undefined;
    if (folder) {
      path = `${folder}/${++this.state.saved}.txt`;
      if ((await this.rule('mkdir -p -- "$(dirname -- "$FILE")" && printf %s "$TEXT" > "$FILE"', { FILE: path, TEXT: text })).failed) path = undefined;
    }
    return text.slice(0, head) + (path ? fill(MESSAGES.tool.shortenedSaved, { count, path }) : fill(MESSAGES.tool.shortened, { count })) + text.slice(text.length - (keep - head));
  }

  /** The model says it is done: every check has to agree. */
  private async finish(): Promise<void> {
    const { state, file } = this;
    for (const { check, otherwise } of file.before_finish ?? []) {
      const result = await this.rule(check, { ANSWER: this.answer });
      if (state.status !== 'working') return;
      if (!result.failed) continue;
      const printed = result.printed && `\n\n${fill(MESSAGES.finish.printed, { output: await this.shorten(result.printed) })}`;
      state.log.push({ role: 'user', text: (otherwise ?? MESSAGES.finish.otherwise) + printed, from: 'check' });
      return;
    }
    state.status = 'done';
  }
}
