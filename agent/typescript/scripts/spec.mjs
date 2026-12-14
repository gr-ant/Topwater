// Writes src/spec.generated.ts from spec/agent, so the package reads no files at run time. --check: fails when it is out of date.
import { readFileSync, writeFileSync } from 'node:fs';

const spec = new URL('../../../spec/agent/', import.meta.url), out = new URL('../src/spec.generated.ts', import.meta.url);
const read = name => JSON.stringify(JSON.parse(readFileSync(new URL(name, spec), 'utf8')), null, 2);
const text = `// Generated from spec/agent by scripts/spec.mjs. Do not edit.\nexport const SCHEMA = ${read('agent.schema.json')};\n\nexport const MESSAGES = ${read('messages.json')};\n`;
if (!process.argv.includes('--check')) writeFileSync(out, text);
else if (readFileSync(out, 'utf8') !== text) { console.error('src/spec.generated.ts is out of date: npm run spec'); process.exit(1); }
