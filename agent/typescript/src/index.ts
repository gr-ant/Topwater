import { Agent, newState, type Host, type McpClient, type State } from './agent.js';
import { AgentFileError, checkAgent, covers, sitesOf, type AgentFile } from './check.js';
import { ShellMachine, type ShellMachineOptions } from './machine.js';
import { readAgent } from './read.js';

export * from './agent.js';
export { AgentFileError, checkAgent, type AgentFile } from './check.js';
export { ShellMachine, type ShellMachineOptions } from './machine.js';
export { chatCompletions } from './model.js';
export { readAgent } from './read.js';

export interface StartOptions extends Omit<Host, 'machine' | 'mcp'>, ShellMachineOptions {
  /** The sites agent files may ask for, such as `api.github.com`, `*.github.com` or `*`. None by default. */
  allow?: string[];
  /** Connects to an MCP server whose site is allowed. `secret` is the value to send, when the file names one. */
  connect?: (name: string, url: string, secret?: string) => Promise<McpClient>;
  /** Go on from `agent.state` and `machine.save()` instead of starting over. */
  resume?: { state: State; machine: Uint8Array };
}

/** The server's answers without the secret, should it send that back. */
const hiding = (client: McpClient, secret?: string): McpClient => {
  if (!secret) return client;
  const clean = <T>(value: T): T => JSON.parse(JSON.stringify(value).split(JSON.stringify(secret).slice(1, -1)).join('[REDACTED]'));
  return {
    listTools: async () => clean(await client.listTools()),
    callTool: async call => { try { return clean(await client.callTool(call)); } catch (e) { throw new Error(clean(String(e instanceof Error ? e.message : e))); } },
  };
};

/** Starts an agent from its file (YAML, JSON or the parsed value). What the file asks for and `options` doesn't allow is an error. */
export async function startAgent(source: string | AgentFile, options: StartOptions): Promise<{ agent: Agent; machine: ShellMachine }> {
  const file = typeof source === 'string' ? readAgent(source) : checkAgent(structuredClone(source)), { allow = [], secret, connect, resume } = options;
  const problems = sitesOf(file).filter(([site]) => !allow.some(a => covers(a, site))).map(([site, at]) => `${at}: ${site} is not allowed by the program that runs this agent`);
  const value = (name: string, site: string, at: string) => { const v = secret?.(name, site); if (!v) problems.push(`${at}: there is no secret ${name} for ${site}`); return v; };
  for (const [site, name] of Object.entries(file.machine?.secrets ?? {})) value(name, site, `machine.secrets.${site}`);
  const servers = Object.entries(file.mcp ?? {}).map(([name, s]) => ({ name, url: s.url, secret: s.secret && value(s.secret, new URL(s.url).hostname, `mcp.${name}.secret`) }));
  if (servers.length && !connect) problems.push('mcp: the program that runs this agent does not connect to MCP servers');
  if (problems.length) throw new AgentFileError(problems);

  const machine = resume ? await ShellMachine.load(file, resume.machine, options) : await ShellMachine.create(file, options);
  const mcp: Record<string, McpClient> = {};
  for (const s of servers) mcp[s.name] = hiding(await connect!(s.name, s.url, s.secret), s.secret);
  const agent = await new Agent(file, { ...options, machine, mcp }, resume ? structuredClone(resume.state) : newState()).open();
  if (!resume && file.machine?.setup) {
    const { output, exitCode } = await machine.run(file.machine.setup, { web: 'machine', seconds: Math.min(file.limits?.command_seconds ?? 30, options.max?.command_seconds ?? Infinity) });
    if (exitCode !== 0) throw new Error(`machine.setup failed:\n${output.slice(0, 2000)}`);
  }
  return { agent, machine };
}
