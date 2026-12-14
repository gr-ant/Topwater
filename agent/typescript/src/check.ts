// Checks an agent file against spec/agent/agent.schema.json, and what a schema can't say. Nothing is ignored: a misspelled
// safety rule has to be an error.
import { SCHEMA } from './spec.generated.js';

export type Method = 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE';
export type InputType = 'string' | 'integer' | 'number' | 'boolean';
export interface Web { sites: string[]; methods?: Method[] }
export interface ToolInput { type: InputType; description?: string; enum?: string[]; optional?: boolean }
export interface FileTool { description: string; input?: Record<string, InputType | ToolInput>; run: string; web?: Web; on_fail?: 'keep' | 'undo' }
export interface McpServer { url: string; secret?: string; tools?: string[] }

/** An agent file, as spec/agent/agent.schema.json describes it. */
export interface AgentFile {
  topwater: 1;
  name: string;
  instructions?: string;
  model: string | { use: string; retry?: number; fallback?: string; max_tokens?: number; temperature?: number };
  bash?: boolean;
  machine?: { files?: Record<string, string | { from: string }>; setup?: string; env?: Record<string, string>; sites?: string[]; methods?: Method[]; secrets?: Record<string, string> };
  mcp?: Record<string, McpServer>;
  tools?: Record<string, FileTool>;
  before_tool?: { match: string; check?: string; ask?: true }[];
  after_tool?: { match: string; run: string }[];
  before_finish?: { check: string; otherwise?: string }[];
  long_output?: { keep?: number; save_to?: string };
  when_full?: { after?: number; do?: 'drop' | 'summarize' };
  limits?: { steps?: number; minutes?: number; tokens?: number; command_seconds?: number };
}

/** What is wrong with an agent file, each with the place it is at. */
export class AgentFileError extends Error {
  constructor(readonly problems: string[]) { super(`This agent file can't be used:\n${problems.map(p => `- ${p}`).join('\n')}`); }
}

type Schema = { [key: string]: any };
const typeOf = (v: unknown) => v === null ? 'null' : Array.isArray(v) ? 'array' : typeof v === 'number' ? (Number.isInteger(v) ? 'integer' : 'number') : typeof v;
const fits = (type: string, v: unknown) => typeOf(v) === type || (type === 'number' && typeOf(v) === 'integer');
const deref = (s: Schema): Schema => s.$ref ? { ...(SCHEMA.$defs as Schema)[s.$ref.slice('#/$defs/'.length)], ...s, $ref: undefined } : s;

/** The part of JSON Schema that agent.schema.json uses. */
function validate(raw: Schema, value: unknown, at: string, problems: string[]): void {
  const schema = deref(raw), say = (what: string) => { problems.push(`${at || 'the file'}: ${what}`); };
  if (schema.oneOf) {
    const options = (schema.oneOf as Schema[]).map(deref), same = options.filter(o => o.enum ? typeof value === 'string' : fits(o.type, value));
    if (!same.length) return say(`should be ${options.map(o => o.enum ? o.enum.join(', ') : `a${o.type === 'object' ? 'n' : ''} ${o.type}`).join(' or ')}`);
    return validate(same[0], value, at, problems); // no two options share a type
  }
  if ('const' in schema && value !== schema.const) return say(`should be ${JSON.stringify(schema.const)}`);
  if (schema.enum && !schema.enum.includes(value)) return say(`should be one of: ${schema.enum.join(', ')}`);
  if (schema.type && !fits(schema.type, value)) return say(`should be ${schema.type === 'integer' ? 'a whole number' : schema.type === 'array' ? 'a list' : schema.type === 'object' ? 'a set of settings' : schema.type === 'string' ? 'text' : schema.type === 'boolean' ? 'true or false' : 'a number'}`);
  if (typeof value === 'string') {
    if (schema.minLength > value.length) say('is empty');
    if (schema.maxLength < value.length) say(`is longer than ${schema.maxLength} characters`);
    if (schema.pattern && !new RegExp(schema.pattern).test(value)) say(`"${value.slice(0, 80)}" is not allowed here`);
  } else if (typeof value === 'number') {
    if (schema.minimum > value || schema.maximum < value) say(`should be from ${schema.minimum} to ${schema.maximum}`);
  } else if (Array.isArray(value)) {
    if (schema.minItems > value.length) say('is empty');
    if (schema.maxItems < value.length) return say(`has more than ${schema.maxItems} entries`);
    value.forEach((item, i) => validate(schema.items, item, `${at}[${i + 1}]`, problems));
  } else if (value && typeof value === 'object') {
    const keys = Object.keys(value), inside = (key: string) => at ? `${at}.${key}` : key;
    if (schema.maxProperties < keys.length) return say(`has more than ${schema.maxProperties} entries`);
    for (const key of schema.required ?? []) if (!Object.hasOwn(value, key)) say(`${key} is missing`);
    for (const key of keys) {
      const known = schema.properties && Object.hasOwn(schema.properties, key) ? schema.properties[key] : undefined;
      if (!known && !schema.additionalProperties) { say(`there is no setting called "${key.slice(0, 80)}"`); continue; }
      if (schema.propertyNames) {
        const before = problems.length;
        validate(schema.propertyNames, key, `${inside(key.slice(0, 80))} (its name)`, problems);
        if (problems.length > before) continue;
      }
      validate(known ?? schema.additionalProperties, (value as Schema)[key], inside(key), problems);
    }
  }
}

/** Whether a tool's name fits a rule's `match`. */
export function matches(pattern: string, name: string): boolean {
  const parts = pattern.split('*');
  if (parts.length === 1) return pattern === name;
  const last = parts.pop()!, first = parts.shift()!;
  if (!name.startsWith(first) || !name.endsWith(last) || name.length < first.length + last.length) return false;
  let at = first.length;
  for (const part of parts) { const found = name.indexOf(part, at); if (found < 0) return false; at = found + part.length; }
  return at <= name.length - last.length;
}

/** Whether `pattern` (a host, `*.name` or `*`) covers `site`, which may itself be a `*.name`. */
export const covers = (pattern: string, site: string) => pattern === '*' || pattern === site || (pattern.startsWith('*.') && site.replace(/^\*/, '').endsWith(pattern.slice(1)));

/** Every site the file asks for, with the place that asks. */
export function sitesOf(file: AgentFile): [site: string, at: string][] {
  return [
    ...(file.machine?.sites ?? []).map(s => [s, 'machine.sites'] as [string, string]),
    ...Object.entries(file.tools ?? {}).flatMap(([name, t]) => (t.web?.sites ?? []).map(s => [s, `tools.${name}.web.sites`] as [string, string])),
    ...Object.entries(file.mcp ?? {}).map(([name, s]) => [new URL(s.url).hostname, `mcp.${name}.url`] as [string, string]),
  ];
}

/** The file, checked. Throws AgentFileError with everything that is wrong. */
export function checkAgent(value: unknown): AgentFile {
  const problems: string[] = [];
  validate(SCHEMA, value, '', problems);
  if (problems.length) throw new AgentFileError(problems.slice(0, 20));
  const file = value as AgentFile;

  const host = new RegExp(SCHEMA.$defs.host.pattern);
  for (const [name, server] of Object.entries(file.mcp ?? {})) {
    let url: URL | undefined;
    try { url = new URL(server.url); } catch { /* said below */ }
    if (!url || url.port || url.username || url.password || !host.test(url.hostname)) problems.push(`mcp.${name}.url: should be a public https:// address without a port`);
  }
  if (!problems.length) {
    const reached = sitesOf({ ...file, mcp: {} }).map(([site]) => site);
    for (const site of Object.keys(file.machine?.secrets ?? {}))
      if (!reached.includes(site)) problems.push(`machine.secrets.${site}: list ${site} itself under sites, in the machine or a tool`);
  }
  for (const [i, rule] of (file.before_tool ?? []).entries())
    if (!rule.check && !rule.ask) problems.push(`before_tool[${i + 1}]: say what it does, with check or ask`);
  if (file.tools && Object.hasOwn(file.tools, 'bash')) problems.push('tools.bash: that name is taken. Use `bash: false` to leave it out');
  for (const [name, tool] of Object.entries(file.tools ?? {}))
    for (const [input, spec] of Object.entries(tool.input ?? {}))
      if (typeof spec === 'object' && spec.enum && spec.type !== 'string') problems.push(`tools.${name}.input.${input}: enum is for text`);
  // an MCP server's tools are only known once it is connected; Agent.open checks those
  const servers = Object.keys(file.mcp ?? {}), known = [...file.bash === false ? [] : ['bash'], ...Object.keys(file.tools ?? {})];
  for (const [i, rule] of [...(file.before_tool ?? []), ...(file.after_tool ?? [])].entries())
    if (!known.some(n => matches(rule.match, n)) && !(servers.length && (rule.match.includes('__') || rule.match.includes('*'))))
      problems.push(`${i < (file.before_tool?.length ?? 0) ? 'before' : 'after'}_tool: "${rule.match}" matches no tool this agent has`);
  if (problems.length) throw new AgentFileError(problems.slice(0, 20));
  return file;
}
