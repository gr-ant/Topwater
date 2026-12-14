// wrangler.jsonc without the model, which would need a Cloudflare sign-in: for tests, and for running without one.
import { readFileSync, writeFileSync } from 'node:fs';

/** Writes it to `file` and returns the arguments that make wrangler use it. `vars`: for the Worker's `env`. */
export function localConfig(file, vars = {}) {
  const here = new URL('.', import.meta.url).pathname, text = readFileSync(`${here}wrangler.jsonc`, 'utf8');
  const config = text.replace('"main": "', `"main": "${here}`).replace('"./node_modules/', `"${here}node_modules/`).replace(/^\s*"ai": .*\n/m, `  "vars": ${JSON.stringify(vars)},\n`);
  if (config.includes('"ai"') || !config.includes('"vars"')) throw new Error('wrangler.jsonc: no "ai" line to replace');
  writeFileSync(file, config);
  return ['--config', file];
}
