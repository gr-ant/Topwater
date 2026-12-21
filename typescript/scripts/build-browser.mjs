// Builds the browser artifacts:
//   dist-browser/topwater.js   the library as one ES module for browsers (same API as the Node package)
//   dist-browser/worker.js     a ready-made Web Worker that runs a shell (see browser/session.ts)
//   browser/dist/              the demo (terminal and recording viewer): a folder of static files that works from any static host
//   browser/dist/docs/         the documentation, from the Markdown in ../docs (see build-docs.mjs)
//   browser/dist/visualizer/   the machine visualizer from fun/visualizer, in its static mode (the shell runs in the tab)
import { build } from 'esbuild';
import { cpSync, mkdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { buildDocs } from './build-docs.mjs';

const root = fileURLToPath(new URL('..', import.meta.url));
const common = { bundle: true, format: 'esm', platform: 'browser', target: 'es2022', minify: true, legalComments: 'none', logLevel: 'warning' };

rmSync(`${root}dist-browser`, { recursive: true, force: true });
rmSync(`${root}browser/dist`, { recursive: true, force: true });
await build({ ...common, entryPoints: { topwater: `${root}src/index.ts`, worker: `${root}browser/worker.ts` }, outdir: `${root}dist-browser` });
await build({ ...common, entryPoints: { main: `${root}browser/demo/main.ts`, machine: `${root}browser/demo/machine.ts`, remote: `${root}browser/demo/remote.ts`, account: `${root}browser/demo/account.ts`, worker: `${root}browser/worker.ts`, replay: `${root}browser/demo/replay.ts`, 'replay-worker': `${root}browser/replay-worker.ts` }, outdir: `${root}browser/dist` });

const site = `${root}browser/dist`;
// indexnow.txt is public on purpose: it shows search engines that whoever reports a change here owns the site
for (const f of ['index.html', 'index.md', 'style.css', 'home.css', 'replay.html', 'replay.css', 'robots.txt', 'sitemap.xml', 'llms.txt', 'indexnow.txt', 'share.png']) cpSync(`${root}browser/demo/${f}`, `${site}/${f}`);
cpSync(`${root}../spec/agent/agent.schema.json`, `${site}/agent.schema.json`);
// the same page at both: /~/ was its first address. Its machine is kept per site, so it is the same one too
for (const path of ['shell', '~']) {
  mkdirSync(`${site}/${path}`);
  cpSync(`${root}browser/demo/machine.html`, `${site}/${path}/index.html`);
}
// the terminal for a machine on the server: the Worker in ../cloud sends it for /m/ADDRESS
mkdirSync(`${site}/m`);
cpSync(`${root}browser/demo/remote.html`, `${site}/m/index.html`);
// the account pages: one page and one script, over the API in ../cloud
cpSync(`${root}browser/demo/account.css`, `${site}/account.css`);
const accountPage = readFileSync(`${root}browser/demo/account.html`, 'utf8');
for (const [page, title, lead] of [
  ['agents', 'Agents', 'An agent does jobs for you with a free model, a machine to work on and the tools you give it.'],
  ['machines', 'Machines', 'Simulated Linux machines that keep their files. You and your agents use the same ones.'],
  ['tools', 'Tools', 'What agents can use besides their machine: commands you write, and MCP servers.'],
  ['shared', 'Secrets', 'Saved once, encrypted, and attached to the machines and agents that need them.'],
]) {
  mkdirSync(`${site}/${page}`);
  writeFileSync(`${site}/${page}/index.html`, accountPage.replaceAll('{{page}}', page).replaceAll('{{title}}', title).replaceAll('{{lead}}', lead).replaceAll('{{description}}', lead));
}
cpSync(`${root}browser/demo/fonts`, `${site}/fonts`, { recursive: true });
cpSync(`${root}browser/demo/samples`, `${site}/samples`, { recursive: true });
mkdirSync(`${site}/brand`, { recursive: true });
for (const f of ['topwater_lockup.svg', 'topwater_lockup_dark.svg', 'topwater_mark.svg', 'topwater_icon_512.svg', 'favicon_32.svg', 'favicon_32.png', 'topwater_icon_128.png'])
  cpSync(`${root}../assets/brand/${f}`, `${site}/brand/${f}`);
// the lockups lose their solid background, so the landing page's sky shows behind them
for (const f of ['topwater_lockup.svg', 'topwater_lockup_dark.svg']) {
  const svg = readFileSync(`${site}/brand/${f}`, 'utf8'), clear = svg.replace(/<rect width="537" height="160"[^>]*\/>/, '');
  if (clear === svg) throw new Error(`assets/brand/${f}: no background to remove`);
  writeFileSync(`${site}/brand/${f}`, clear);
}

buildDocs(site);

// The machine visualizer: its page marked static, the in-tab backend, the library it runs and the replay episodes.
const vis = `${site}/visualizer`, visSrc = `${root}../fun/visualizer`;
mkdirSync(vis, { recursive: true });
const page = readFileSync(`${visSrc}/index.html`, 'utf8');
if (!page.includes('<meta charset="utf-8">')) throw new Error('fun/visualizer/index.html: no <meta charset="utf-8"> to mark static');
writeFileSync(`${vis}/index.html`, page.replace('<meta charset="utf-8">', '$&\n<meta name="topwater-mode" content="static">'));
for (const f of ['static.js', 'worker.js', 'machine.js']) cpSync(`${visSrc}/web/${f}`, `${vis}/${f}`);
cpSync(`${root}dist-browser/topwater.js`, `${vis}/topwater.js`);
const { exportEpisodes } = await import(pathToFileURL(`${visSrc}/web/episodes.mjs`).href);
writeFileSync(`${vis}/episodes.json`, JSON.stringify(exportEpisodes(`${root}..`)));

const kb = p => (statSync(p).size / 1024).toFixed(0) + ' KB';
console.log(`dist-browser/topwater.js ${kb(`${root}dist-browser/topwater.js`)}, browser/dist/worker.js ${kb(`${site}/worker.js`)}, browser/dist/main.js ${kb(`${site}/main.js`)}, browser/dist/replay-worker.js ${kb(`${site}/replay-worker.js`)}, visualizer/episodes.json ${kb(`${vis}/episodes.json`)}`);
