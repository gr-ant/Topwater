import { parseDocument } from 'yaml';
import { AgentFileError, checkAgent, type AgentFile } from './check.js';

const MAX_FILE = 4 << 20;

/** YAML or JSON, as plain values. Tags, anchors and repeated keys are errors: a reader could take them for something else. */
export function parseYaml(text: string): unknown {
  if (text.length > MAX_FILE) throw new AgentFileError(['the file is longer than 4 MB']);
  const doc = parseDocument(text, { version: '1.2', schema: 'core', uniqueKeys: true, stringKeys: true, logLevel: 'silent' });
  const wrong = [...doc.errors, ...doc.warnings];
  if (wrong.length) throw new AgentFileError(wrong.slice(0, 5).map(e => e.message.split('\n')[0]));
  try { return doc.toJS({ maxAliasCount: 0 }); } catch { throw new AgentFileError(['anchors and aliases (& and *) are not allowed']); }
}

/** Reads and checks an agent file. Throws AgentFileError. */
export const readAgent = (text: string): AgentFile => checkAgent(parseYaml(text));
