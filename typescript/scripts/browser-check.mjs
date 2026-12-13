// Builds the demo and checks it in headless Chromium: commands run and stream, an upload shows up in `ls`, the
// interpreter's own time limit answers with a trailer, and a call that can't be interrupted (a catastrophically
// backtracking regex) is hard-stopped by the page, which restarts the worker with the files it had. The site is served
// from a sub-path, as on GitHub Pages.
// Usage: node scripts/browser-check.mjs [screenshot-dir]
import { execFileSync } from 'node:child_process';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { extname, join, normalize } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';

const root = fileURLToPath(new URL('..', import.meta.url));
const shots = process.argv[2];
execFileSync(process.execPath, [join(root, 'scripts/build-browser.mjs')], { stdio: 'inherit' });

const site = join(root, 'browser/dist');
const types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml', '.png': 'image/png' };
// served under a sub-path, as GitHub Pages serves it (/Topwater/), so an absolute asset path fails the check
const base = '/Topwater';
const server = createServer(async (req, res) => {
  const pathname = decodeURIComponent(new URL(req.url, 'http://x').pathname);
  if (!pathname.startsWith(base + '/')) { res.writeHead(404).end(); return; }
  const path = normalize(join(site, pathname.slice(base.length).replace(/\/$/, '/index.html')));
  if (!path.startsWith(site)) { res.writeHead(403).end(); return; }
  try { const body = await readFile(path); res.writeHead(200, { 'content-type': types[extname(path)] ?? 'application/octet-stream' }).end(body); }
  catch { res.writeHead(404).end(); }
});
await new Promise(r => server.listen(0, '127.0.0.1', r));
const origin = `http://127.0.0.1:${server.address().port}${base}`;

let failures = 0;
const check = (ok, what) => { console.log(`${ok ? 'ok  ' : 'FAIL'} ${what}`); if (!ok) failures++; };

const browser = await chromium.launch();
try {
  const page = await browser.newPage({ viewport: { width: 1280, height: 900 } });
  const errors = [], foreign = [];
  page.on('console', m => { if (m.type() === 'error') errors.push(m.text()); });
  page.on('pageerror', e => errors.push(String(e)));
  page.on('request', r => { if (!r.url().startsWith(origin) && !r.url().startsWith('blob:') && !r.url().startsWith('data:')) foreign.push(r.url()); });

  await page.goto(`${origin}/?limit=2`);
  const term = page.locator('#term');
  const input = page.getByRole('textbox').first();
  const idle = () => page.waitForFunction(() => document.querySelector('[data-busy]')?.getAttribute('data-busy') === 'false', null, { timeout: 30_000 });
  const output = () => page.locator('#term [role="log"]').innerText();
  const type = async cmd => { await idle(); await input.fill(cmd); await input.press('Enter'); await page.waitForTimeout(50); await idle(); };
  await idle();

  await page.locator('#window #examples').getByRole('button', { name: 'cat notes.txt' }).click(); await page.waitForTimeout(50); await idle();
  check(/Welcome to Topwater/.test(await output()), 'clicking a command in the terminal runs it');
  await type('ls');
  check(/notes\.txt/.test(await output()), '`ls` lists the seed files');
  await type('echo hi | tr a-z A-Z; false');
  const out1 = await output();
  check(out1.includes('HI') && out1.includes('[exit code 1]'), 'pipeline output and the [exit code N] line');
  await type('for n in 8 16 32 64; do echo "2^$n = $((2**n))"; done');
  check((await output()).includes('2^64 = 0'), 'loops and 64-bit arithmetic');
  await type('tar czf /tmp/t.tgz -C ~ data && tar tzf /tmp/t.tgz | sort | head -3');
  check((await output()).includes('data/orders.json'), 'tar czf / tzf round trip (CompressionStream + inflate)');
  await type('printf abc | sha256sum; printf abc | md5sum');
  const out2 = await output();
  check(out2.includes('ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad') && out2.includes('900150983cd24fb0d6963f7d28e17f72'), 'sha256sum (Web Crypto) and md5sum');

  // history: ArrowUp brings back the last command
  await input.fill('');
  await input.press('ArrowUp');
  check((await input.inputValue()).includes('md5sum'), 'ArrowUp recalls history');
  await input.fill('');

  // upload through the real file input, binary-safe
  const bytes = Buffer.from([0, 1, 2, 255, 254, 10, 0x80, 0x41]);
  await page.locator('#file').setInputFiles({ name: 'blob.bin', mimeType: 'application/octet-stream', buffer: bytes });
  await page.waitForFunction(() => document.querySelector('[role="log"]')?.textContent?.includes('blob.bin'));
  await type('ls -la blob.bin && od -An -tx1 blob.bin');
  const out3 = await output();
  check(/ 8 .*blob\.bin/.test(out3) && out3.includes('00 01 02 ff fe 0a 80 41'), 'uploaded file appears in `ls` with its exact bytes');

  // download: `download FILE` hands the file to the browser
  const [dl] = await Promise.all([page.waitForEvent('download', { timeout: 10_000 }), type('download blob.bin')]);
  check(dl.suggestedFilename() === 'blob.bin', 'download FILE saves it in the browser');

  // the interpreter's own limit: a busy loop ends with a trailer and the shell stays up
  await type('while :; do :; done');
  check(/\[stopped: /.test(await output()), 'a busy loop is stopped by the shell with a [stopped: ...] trailer');

  // a regex match can't be interrupted from inside: the page terminates the worker and restores the last snapshot
  await type('echo keep > kept.txt; X=42');
  const t0 = Date.now();
  await type("printf 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaab\\n' | grep -E '^(a|aa)+$'");
  const waited = Date.now() - t0;
  const out4 = await output();
  check(out4.includes('restarted the shell') && waited < 10_000, `hard stop: the page restarted the worker after ${waited} ms`);
  await type('cat kept.txt; echo "X=$X"; pwd');
  const out5 = await output();
  check(out5.includes('keep') && out5.includes('X=42'), 'after the hard stop, files and variables are restored');

  check(errors.length === 0, `no console errors${errors.length ? ': ' + errors.join(' | ') : ''}`);
  check(foreign.length === 0, `no requests outside the page's origin${foreign.length ? ': ' + foreign.join(' ') : ''}`);

  // phone width: no horizontal page scroll
  // the copy buttons: an install command, and the setup prompt whose text is folded away
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  const copied = async b => { await b.click(); await page.waitForTimeout(100); return page.evaluate(() => navigator.clipboard.readText()); };
  const row = page.locator('#get-dotnet-panel li');
  check((await row.boundingBox()).height < 100 && (await row.evaluate(e => getComputedStyle(e.parentElement).listStyleType)) === 'none', 'the install rows are laid out');
  const level = async () => (await term.boundingBox()).y + await page.evaluate(() => scrollY), levels = [];
  for (const tab of await page.locator('.get [role="tab"]').all()) { await tab.click(); levels.push(await level()); }
  await page.locator('.handoff summary').click(); levels.push(await level()); await page.locator('.handoff summary').click();
  check(new Set(levels).size === 1, `the water stays level through the install tabs and the prompt (${[...new Set(levels)].join(', ')})`);
  const tip = page.locator('#locate');
  const before = await tip.isVisible(); await page.getByRole('button', { name: 'Looking north' }).hover(); await page.waitForTimeout(50);
  check(!before && await tip.isVisible(), 'pointing at "Looking north" explains the sky');
  // bright dots in the top half of the sky: stars on the dark theme, none by day
  const dots = () => page.locator('#sky').evaluate(c => { const w = c.width, d = c.getContext('2d').getImageData(0, 0, w, c.height >> 1).data; let n = 0; for (let i = 4; i < d.length; i += 4) if (Math.abs(d[i] - d[i - 4]) > 40 && i / 4 % w) n++; return n; });
  const day = await dots(), dayNote = await page.locator('#sky-text').textContent();
  await page.emulateMedia({ colorScheme: 'dark' }); await page.waitForTimeout(200);
  const night = await dots(), nightNote = await page.locator('#sky-text').textContent();
  await page.emulateMedia({ colorScheme: 'light' });
  check(night > 100 && /real stars looking north/.test(nightNote), `the dark theme has a sky full of stars (${night} edges)`);
  check(day < 60 && /The sun is (in view|behind you|just out of view)/.test(dayNote), 'the light theme has a daytime sky without stars, and says where the sun is');
  await page.locator('#get-dotnet').focus();
  await page.keyboard.press('ArrowRight');
  check(await page.locator('#get-python-panel').isVisible() && !(await page.locator('#get-dotnet-panel').isVisible()), 'the right arrow moves from the .NET tab to Python');
  check((await copied(page.locator('#get-python-panel .copy'))) === 'pip install --pre topwater', 'Copy puts the install command on the clipboard');
  await page.evaluate(() => navigator.clipboard.writeText(''));
  await page.locator('#get-python-panel .install').click({ position: { x: 20, y: 15 } }); await page.waitForTimeout(100);
  check((await page.evaluate(() => navigator.clipboard.readText())) === 'pip install --pre topwater', 'clicking anywhere on a command copies it');
  const prompt = await copied(page.locator('#copy-prompt'));
  const commands = await page.locator('#get-dotnet-panel code, #get-python-panel code, #get-node-panel code, #get-cli-panel code').allTextContents();
  check(commands.length === 6 && commands.every(c => prompt.includes(c)), 'the setup prompt has every library and CLI install command');

  // further down: the pages in frames load once scrolled to, every add-on is listed, and the sample runs in the terminal
  const framed = id => page.frameLocator(`${id} iframe`);
  check(!(await page.locator('.frame iframe').count()), 'the machine map is not loaded before it is in view');
  await page.locator('#feature-map .frame').scrollIntoViewIfNeeded();
  await framed('#feature-map').locator('#log .entry').first().waitFor({ timeout: 30_000 });
  check(true, 'scrolling to the machine map plays the saved run');
  check(foreign.splice(0).every(u => u.startsWith('https://cdnjs.cloudflare.com/ajax/libs/d3/')), 'the machine map requests nothing outside the origin but d3');
  await page.locator('#feature-timeline .frame').scrollIntoViewIfNeeded();
  await framed('#feature-timeline').locator('#viewer:not([hidden])').waitFor({ timeout: 30_000 });
  check(!(await framed('#feature-timeline').locator('header').first().isVisible()), 'the recordings section shows the viewer without its page header');
  await page.locator('#addons').scrollIntoViewIfNeeded(); await page.waitForTimeout(200);
  check(!(await page.locator('#feature-map iframe').count()), 'the machine map stops once it is out of sight');
  check((await page.locator('#addons .install code').allTextContents()).filter(c => /^dotnet add package Topwater\.\w+ --prerelease$/.test(c)).length === 8, 'all 8 .NET add-ons have an install command');
  // the pretend SharePoint: commands change the library, and the library drives the terminal
  const sp = page.locator('#sharepoint'), spRun = async c => { await sp.locator('textarea').fill(c); await sp.locator('textarea').press('Enter'); await page.waitForTimeout(80); await spIdle(); };
  const spIdle = () => page.waitForFunction(() => document.querySelector('#sharepoint .term').dataset.busy === 'false', null, { timeout: 30_000 });
  const spRows = () => sp.locator('tbody tr').evaluateAll(rows => rows.map(r => [...r.cells].map(c => c.innerText.trim()).join('|')));
  await sp.scrollIntoViewIfNeeded(); await page.waitForFunction(() => /Welcome\.md/.test(document.querySelector('#sharepoint [role="log"]').textContent)); await spIdle();
  check((await spRows()).join() === 'Inbox|Last week|Team,Plans|Last week|Team,Budget.csv|Last week|Team,Welcome.md|Last week|Team', 'SharePoint: the library opens in the folder the terminal is in');
  const cut = await page.evaluate(() => [...document.querySelectorAll('.chips')].filter(c => [...c.querySelectorAll('li:not([hidden])')].some(li => li.getBoundingClientRect().right > c.parentElement.getBoundingClientRect().right - 10) || !c.querySelector('li:not([hidden])')).length);
  check(cut === 0, 'every suggestion shown fits inside its terminal');
  for (const c of ['mkdir Archive', 'mv Inbox/*2024* Archive/', 'touch today.md']) await sp.getByRole('button', { name: c }).click().then(() => page.waitForTimeout(80)).then(spIdle);
  await spRun('rm Budget.csv');
  check((await spRows()).join() === 'Archive|Just now|You,Inbox|Last week|Team,Plans|Last week|Team,today.md|Just now|You,Welcome.md|Last week|Team', 'SharePoint: mkdir, touch and rm show in the library at once');
  await sp.locator('tbody').getByRole('button', { name: 'Archive' }).click(); await page.waitForTimeout(80); await spIdle();
  check((await spRows()).length === 2 && (await sp.locator('.crumbs').innerText()).includes('Archive') && (await sp.locator('.prompt').innerText()).endsWith('/Documents/Archive$'), 'SharePoint: clicking a folder moves the terminal there, with the files mv put in it');
  await spRun('cd ..; mkdir -p "a b/<b>c"; echo hi > "a b/it\'s.md"; cd "a b"');
  await sp.locator('tbody').getByRole('button', { name: "it's.md" }).click(); await page.waitForTimeout(80); await spIdle();
  check((await sp.locator('[role="log"]').innerText()).trim().endsWith('hi') && (await spRows()).length === 2, 'SharePoint: odd names are shown as text and quoted for the shell');
  await spRun('cd ~; rm -rf /mnt/sp/Documents/*');
  check((await spRows()).join() === 'This folder is empty', 'SharePoint: deleting everything leaves an empty library, not an error');
  await sp.getByRole('button', { name: 'Project Tracker', exact: true }).first().click(); await page.waitForTimeout(80); await spIdle();
  check((await spRows()).join() === 'Dock repair|In progress|Sam|2027-01-15|$1,200,Order lures|Blocked|Lee|2026-12-20|$216,Spring trip|Not started||2027-03-28|$700', 'SharePoint: a list shows its items and columns');
  for (const c of ['sed -i s/Blocked', 'cp "Dock']) { await sp.locator('.chips').getByRole('button', { name: c }).click(); await page.waitForTimeout(80); await spIdle(); }
  await spRun(`sed -i 's/^Owner: .*/Owner: "Ada"/' "Paint.md"; grep ID *.md`);
  check((await spRows()).join() === 'Dock repair|In progress|Sam|2027-01-15|$1,200,Order lures|Done|Lee|2026-12-20|$216,Paint|In progress|Ada|2027-01-15|$1,200,Spring trip|Not started||2027-03-28|$700'
    && (await sp.locator('[role="log"]').innerText()).includes('Paint.md:ID: 4'), 'SharePoint: editing an item changes its columns, and a copy is a new item with its own ID');
  const spSays = async c => { const n = (await sp.locator('[role="log"]').innerText()).length; await spRun(c); return (await sp.locator('[role="log"]').innerText()).slice(n); };
  check(/Status: expected one of Not started/.test(await spSays(`sed -i 's/^Status: .*/Status: "Someday"/' "Dock repair.md"`)) && (await spRows())[0].includes('In progress'), 'SharePoint: a choice the list does not have is refused, and the site keeps the old one');
  check(/ID can't be changed/.test(await spSays(`mount --discard /mnt/sp; sed -i 's/^ID: .*/ID: 9/' "Dock repair.md"`)), "SharePoint: a column SharePoint sets can't be changed");
  check(/holds items, not folders/.test(await spSays('mount --discard /mnt/sp; mkdir sub')) && /aren't created from here/.test(await spSays('mount --discard /mnt/sp; mkdir /mnt/sp/New')), 'SharePoint: no folders in a list, and no new lists');
  await spRun('mount --discard /mnt/sp; mv "Spring trip.md" "Summer trip.md"; rm "Order lures.md"');
  check((await spRows()).map(r => r.split('|')[0]).join() === 'Dock repair,Paint,Summer trip', 'SharePoint: mv renames an item and rm deletes it');
  foreign.length = 0;
  await page.locator('.run').click();
  await page.waitForTimeout(100); await idle();
  check(/going[\s\S]*loop aborted after 100000 iterations/.test((await output()).slice(-1500)), '"Run it" runs the runaway loop in the terminal');
  check(await page.evaluate(() => document.fonts.check('16px Geist') && document.fonts.check('16px "Geist Mono"')), 'the fonts load from the site itself');

  await page.setViewportSize({ width: 375, height: 800 });
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  check(overflow <= 0, `no horizontal scroll at 375 px (overflow ${overflow}px)`);

  // ---------- /~: a machine kept in the browser ----------
  const profile = await browser.newContext({ viewport: { width: 1280, height: 900 } }), mine = await profile.newPage();
  const mErrors = [];
  mine.on('console', m => { if (m.type() === 'error') mErrors.push(m.text()); });
  mine.on('pageerror', e => mErrors.push(String(e)));
  mine.on('request', r => { if (!r.url().startsWith(origin) && !r.url().startsWith('blob:') && !r.url().startsWith('data:')) foreign.push(r.url()); });
  foreign.length = 0;
  const up = p => p.waitForFunction(() => document.querySelector('[data-busy]').dataset.busy === 'false' && window.topwater, null, { timeout: 30_000 });
  const call = (p, c) => p.evaluate(c => window.topwater.run(c), c);
  await mine.goto(`${origin}/~/`); await up(mine);
  const first = await call(mine, 'mkdir -p ~/work && cd ~/work && echo kept > a.txt && printf "\\000\\377" > b.bin && export WHO=agent && hi() { echo "hi $WHO"; }; cat a.txt; ls nope');
  check(first.stdout === 'kept\n' && /No such file/.test(first.stderr) && first.exitCode === 2, '/~: topwater.run returns stdout, stderr and the exit code');
  await mine.reload(); await up(mine);
  const again = await call(mine, 'pwd; cat a.txt; od -An -tx1 b.bin; hi');
  check(again.stdout === '/home/agent/work\nkept\n 00 ff\nhi agent\n', '/~: files, folder, variables and functions are there after a reload');
  const both = await mine.evaluate(() => Promise.all([window.topwater.run('sleep 0.2; echo 1 >> n'), window.topwater.run('echo 2 >> n; cat n')]));
  check(both[1].stdout === '1\n2\n', '/~: calls made at once run in order');
  await mine.locator('#cmd').fill('echo typed > t.txt'); await mine.locator('#cmd').press('Enter');
  check((await call(mine, 'cat t.txt')).stdout === 'typed\n', '/~: a typed command and a call share the machine');
  const put = await mine.evaluate(() => window.topwater.upload({ 'docs/plan.md': 'the plan', 'docs/raw/x.bin': new Uint8Array([0, 255, 10]), '../../etc/passwd': 'no' }));
  check(put[0].path === '/home/agent/docs/plan.md' && put[2].error && (await call(mine, 'cat ~/docs/plan.md; od -An -tx1 ~/docs/raw/x.bin')).stdout === 'the plan 00 ff 0a\n', '/~: topwater.upload keeps folders and bytes, and refuses a path outside home');
  const big = await mine.evaluate(() => window.topwater.upload({ big: new Uint8Array(25 << 20) }));
  check(/too big/.test(big[0].error), '/~: an upload past the limit is refused');
  const local = await mkdtemp(join(tmpdir(), 'tw-')); await mkdir(join(local, 'trip/maps'), { recursive: true });
  await writeFile(join(local, 'trip/list.txt'), 'rod\n'); await writeFile(join(local, 'trip/maps/lake.txt'), 'deep\n');
  await mine.getByLabel('Folder to upload', { exact: true }).setInputFiles(join(local, 'trip'));
  await mine.waitForFunction(() => document.querySelector('#term [role="log"]').textContent.includes('uploaded: 2 files'));
  check((await call(mine, 'cat ~/trip/list.txt ~/trip/maps/lake.txt')).stdout === 'rod\ndeep\n', '/~: a chosen folder arrives with its subfolders');
  const [zip] = await Promise.all([mine.waitForEvent('download', { timeout: 10_000 }), mine.evaluate(() => window.topwater.download('/home/agent/trip'))]);
  await zip.saveAs(join(local, 'out.zip'));
  check(zip.suggestedFilename() === 'trip.zip' && /trip\/maps\/lake\.txt/.test(execFileSync('python3', ['-m', 'zipfile', '-l', join(local, 'out.zip')]).toString()), '/~: download gives a folder as a zip that other programs read');
  check((await call(mine, 'download ~/trip/list.txt; ls -A /tmp; cat ~/trip/list.txt')).stdout.endsWith('browser\nrod\n'), '/~: download leaves no temporary file, and the original stays');
  const [chooser] = await Promise.all([mine.waitForEvent('filechooser', { timeout: 5_000 }), mine.locator('#cmd').fill('upload').then(() => mine.locator('#cmd').press('Enter'))]);
  check(chooser.isMultiple(), '/~: typing upload opens the file picker');
  await rm(local, { recursive: true });
  const tab = await profile.newPage();
  await tab.goto(`${origin}/~/`);
  await tab.waitForFunction(() => document.querySelector('#saved').textContent.startsWith('Open in another tab'));
  check(await tab.evaluate(() => !window.topwater), '/~: a second tab waits, so the two cannot overwrite each other');
  await mine.close(); await up(tab);
  check((await call(tab, 'cat t.txt')).stdout === 'typed\n', '/~: the second tab takes over once the first closes');
  const full = await call(tab, 'seq 1 200000 > s; for i in $(seq 40); do cp s big$i || break; done');
  check(/No space left/.test(full.stderr) && (await tab.locator('#saved').innerText()) === 'Saved in this browser', '/~: a full disk says so, and the machine is still saved');
  await tab.locator('#reset').click(); await tab.locator('#reset').click();
  await tab.waitForFunction(() => document.querySelector('#term [role="log"]')?.textContent.includes('new machine')); await up(tab);
  check((await call(tab, 'ls -A ~; echo "[$WHO]"')).stdout.endsWith('[]\n') && !(await call(tab, 'ls ~')).stdout.includes('work'), '/~: Start over gives a new machine');
  await tab.setViewportSize({ width: 375, height: 800 });
  check(await tab.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), '/~: no horizontal scroll at 375 px');
  check(mErrors.length === 0 && foreign.length === 0, `/~: no console errors and no requests outside the origin${[...mErrors, ...foreign].map(x => ': ' + x).join('')}`);
  await profile.close();

  // ---------- the recording viewer, on the bundled sample (recorded with the C# API) ----------
  const viewer = await browser.newPage({ viewport: { width: 1280, height: 900 } });
  const vErrors = [];
  viewer.on('console', m => { if (m.type() === 'error') vErrors.push(m.text()); });
  viewer.on('pageerror', e => vErrors.push(String(e)));
  viewer.on('request', r => { if (!r.url().startsWith(origin) && !r.url().startsWith('blob:') && !r.url().startsWith('data:')) foreign.push(r.url()); });
  await viewer.goto(`${origin}/replay.html`);
  const pos = () => viewer.locator('#pos').innerText();
  const settled = () => viewer.waitForFunction(() => !document.querySelector('#tree[aria-busy]') && document.querySelector('#tree ul'), null, { timeout: 30_000 });
  await viewer.waitForSelector('#viewer:not([hidden])', { timeout: 30_000 });
  await settled();
  check((await viewer.locator('#timeline li').count()) === 10 && (await pos()) === 'Turn 1 of 9', 'viewer: the sample loads as a timeline of 9 turns plus the start');
  const meta = await viewer.locator('#meta').innerText();
  check(meta.includes('compute total sales amount per region') && meta.includes('the ports differ'), 'viewer: the summary shows the recorded task, and that turns re-run here may differ from the C# recording');

  await viewer.locator('body').press('ArrowRight');
  await viewer.locator('body').press('ArrowRight');
  await settled();
  const turn3 = await viewer.locator('#turn').innerText();
  check((await pos()) === 'Turn 3 of 9' && turn3.includes('north 220') && turn3.includes("recording's own snapshot"), 'viewer: arrow keys step to turn 3, which shows its output and comes from a snapshot');
  const changes3 = await viewer.locator('#changes').innerText();
  check(/added\s+\/home\/agent\/report\.txt/i.test(changes3) && (await viewer.locator('#changes pre.diff-body').first().innerText()).includes('+north 220'), 'viewer: turn 3 lists report.txt as added, with its diff');

  await viewer.getByRole('button', { name: 'Next turn' }).click();
  await settled();
  const turn4 = await viewer.locator('#turn').innerText();
  const diff4 = await viewer.locator('#changes pre.diff-body').first().innerText();
  check(turn4.includes('rebuilt by re-running') && turn4.includes('same output'), 'viewer: turn 4 is rebuilt by re-running it in the browser, and its output matches the recording');
  check(diff4.includes('+region total') && diff4.includes(' north 220') && (await viewer.locator('#changes li.change').count()) === 1, 'viewer: turn 4 shows a text diff of report.txt (a header line added) and nothing else');

  await viewer.locator('#timeline button[data-index="6"]').click();
  await settled();
  const changes7 = await viewer.locator('#changes').innerText();
  check(/added\s+\/home\/agent\/archive\.tgz/i.test(changes7) && /removed\s+\/home\/agent\/archive\/sales-2026-11-25\.csv/i.test(changes7), 'viewer: turn 7 shows archive.tgz added and the archive folder removed');
  await viewer.locator('#tree button.file[data-path="/home/agent/archive.tgz"]').click();
  await viewer.waitForFunction(() => document.querySelector('#fileview')?.textContent?.includes('Binary'));
  await viewer.locator('#tree button.file[data-path="/home/agent/report.txt"]').click();
  await viewer.waitForFunction(() => document.querySelector('#fileview pre')?.textContent?.includes('North 220'));
  check(!(await viewer.locator('#tree button.file[data-path="/home/agent/archive/sales-2026-11-25.csv"]').count()), 'viewer: the file tree at turn 7 shows the files of that moment (the archive folder is gone; report.txt has the edits)');

  await viewer.getByRole('button', { name: 'Start: before the first turn' }).click();
  await settled();
  check((await pos()).startsWith('Start') && !(await viewer.locator('#tree button.file[data-path="/home/agent/report.txt"]').count()), 'viewer: the start has no report.txt yet');
  await viewer.locator('body').press('End');
  await settled();
  check((await pos()) === 'Turn 9 of 9', 'viewer: End jumps to the last turn');

  // fork from turn 6: the terminal opens on that machine and keeps going
  await viewer.locator('#timeline button[data-index="5"]').click();
  await settled();
  const [forked] = await Promise.all([viewer.context().waitForEvent('page'), viewer.getByRole('button', { name: 'Open in a new tab' }).click()]);
  const fErrors = [];
  forked.on('pageerror', e => fErrors.push(String(e)));
  await forked.waitForFunction(() => document.querySelector('[data-busy]')?.getAttribute('data-busy') === 'false' && document.querySelector('#prompt')?.textContent?.includes('agent@topwater'), null, { timeout: 30_000 });
  const fin = forked.getByRole('textbox').first();
  await fin.fill('cat report.txt; ls; echo more >> report.txt; tail -1 report.txt');
  await fin.press('Enter');
  await forked.waitForTimeout(50);
  await forked.waitForFunction(() => document.querySelector('[data-busy]')?.getAttribute('data-busy') === 'false');
  const forkOut = await forked.locator('#term [role="log"]').innerText();
  check(forkOut.includes('Forked from') && forkOut.includes('North 220') && forkOut.includes('archive') && forkOut.includes('more') && !forkOut.includes('notes.txt'), 'viewer: "Open in a new tab" opens the terminal on the machine after turn 6, and commands run on it');
  await forked.reload();
  await forked.waitForFunction(() => document.querySelector('[data-busy]')?.getAttribute('data-busy') === 'false' && document.querySelector('#prompt')?.textContent?.includes('agent@topwater'), null, { timeout: 30_000 });
  check((await forked.locator('#term [role="log"]').innerText()).includes('Forked from'), 'viewer: the forked terminal still has its machine after a reload');

  // compare any two moments: turn 1 against turn 7
  const changesSettled = text => viewer.waitForFunction(t => !document.querySelector('#changes[aria-busy]') && document.querySelector('#changes')?.textContent?.includes(t), text, { timeout: 30_000 });
  await viewer.selectOption('#cmp-a', '0:0');
  await viewer.selectOption('#cmp-z', '0:6');
  await changesSettled('archive.tgz');
  const cmp = await viewer.locator('#changes').innerText();
  check(/added\s+\/home\/agent\/report\.txt/i.test(cmp) && /added\s+\/home\/agent\/archive\.tgz/i.test(cmp) && cmp.includes('+North 220') && /Binary or very large file \(none → binary/.test(cmp),
    'viewer: comparing turn 1 with turn 7 lists every file added or removed between them, text diffs and binary files summarized');

  // continue from turn 6: the commands typed become branch 1
  await viewer.locator('#timeline button[data-index="5"]').click();
  await settled();
  await viewer.getByRole('button', { name: 'Continue from here' }).click();
  const liveCmd = viewer.locator('#live-cmd');
  check(await liveCmd.evaluate(e => e === document.activeElement), 'viewer: "Continue from here" opens a command line and focuses it');
  const typeLive = async (cmd, pos) => { await liveCmd.fill(cmd); await liveCmd.press('Enter'); await viewer.waitForFunction(p => document.querySelector('#pos')?.textContent === p, pos, { timeout: 30_000 }); await settled(); };
  await typeLive('echo branch > b.txt; cat report.txt', 'Turn 7 of 7 · Branch 1');
  await typeLive('rm report.txt; ls', 'Turn 8 of 8 · Branch 1');
  const liveText = await viewer.locator('#live-out').innerText();
  check(liveText.includes('North 220') && liveText.includes('b.txt') && (await viewer.locator('#timeline li').count()) === 9 && (await viewer.locator('#timeline .typed').count()) === 2,
    'viewer: commands run on the machine after turn 6 and become turns 7 and 8 of a new branch');
  check(/removed\s+\/home\/agent\/report\.txt/i.test(await viewer.locator('#changes').innerText()) && (await viewer.locator('#branches li').count()) === 2, 'viewer: the branch turn shows what it changed, and the timelines list the original and branch 1');

  // switch between them, from the keyboard too
  await viewer.getByRole('button', { name: /^Original/ }).click();
  await settled();
  check((await pos()) === 'Turn 9 of 9' && (await viewer.locator('#timeline .typed').count()) === 0, 'viewer: switching to the original shows its 9 turns, unchanged');
  await viewer.getByRole('button', { name: /^Branch 1 after/ }).focus();
  await viewer.keyboard.press('Enter');
  await settled();
  check((await pos()) === 'Turn 8 of 8 · Branch 1' && await viewer.evaluate(() => document.activeElement?.matches('.branch-btn[aria-current]') && document.activeElement.textContent.startsWith('Branch 1')),
    'viewer: switching back to branch 1 with the keyboard, which stays on the chosen timeline');

  // diff across branches: the original's last turn against the branch's
  await viewer.selectOption('#cmp-a', '0:8');
  await viewer.selectOption('#cmp-z', '1:7');
  await changesSettled('b.txt');
  const across = await viewer.locator('#changes').innerText();
  check(/added\s+\/home\/agent\/b\.txt/i.test(across) && /removed\s+\/home\/agent\/report\.txt/i.test(across), 'viewer: comparing the original\'s last turn with the branch\'s shows b.txt added and report.txt removed');

  // download the branch, then open the file it saved
  const [branchDl] = await Promise.all([viewer.waitForEvent('download', { timeout: 30_000 }), viewer.getByRole('button', { name: 'Download branch 1 as a .topwater file' }).click()]);
  const branchFile = join(root, 'browser/dist/sales-report-branch-1.topwater');
  await branchDl.saveAs(branchFile);
  check(branchDl.suggestedFilename() === 'sales-report-branch-1.topwater', 'viewer: a branch downloads as a .topwater file');
  await viewer.locator('#file').setInputFiles(branchFile);
  await viewer.waitForFunction(() => document.querySelector('#pos')?.textContent === 'Turn 1 of 8', null, { timeout: 30_000 });
  await settled();
  await viewer.locator('body').press('End');
  await settled();
  const reopened = await viewer.locator('#turn').innerText();
  check(reopened.includes('rm report.txt; ls') && (await viewer.locator('#meta').innerText()).includes('6') && (await viewer.locator('#branches li').count()) === 1 &&
    !(await viewer.locator('#tree button.file[data-path="/home/agent/report.txt"]').count()) && (await viewer.locator('#tree button.file[data-path="/home/agent/b.txt"]').count()) === 1,
    'viewer: the downloaded branch opens as a recording of 8 turns, ending on the branch\'s machine');
  // a .topwater file (the cross-port fixture recorded by this port): opens from the file picker
  await viewer.locator('#file').setInputFiles(join(root, '../tests/Topwater.Tests/recordings/from-typescript.topwater'));
  await viewer.waitForFunction(() => document.querySelector('#pos')?.textContent === 'Turn 1 of 3', null, { timeout: 30_000 });
  await settled();
  await viewer.locator('#timeline button[data-index="1"]').click();
  await settled();
  const meta3 = await viewer.locator('#meta').innerText();
  check(meta3.includes('cross-port fixture') && !meta3.includes('Re-run here') && (await viewer.locator('#turn').innerText()).includes('hi you'), 'viewer: a .topwater file opens, with its turns and metadata');
  // the Changes list stops at 500 rows; a branch command that hangs can be stopped before the 60 s limit
  await viewer.locator('body').press('End');
  await settled();
  await viewer.getByRole('button', { name: 'Continue from here' }).click();
  await typeLive('mkdir m && touch m/f{1..600}', 'Turn 4 of 4 · Branch 1');
  await viewer.waitForFunction(() => document.querySelector('#changes')?.textContent?.includes('more'), null, { timeout: 30_000 });
  check((await viewer.locator('#changes li.change').count()) === 500 && (await viewer.locator('#changes').innerText()).includes('…and 101 more (showing the first 500'),
    'viewer: a turn that adds 601 entries lists the first 500 and says how many more');
  const stopped0 = Date.now();
  await liveCmd.fill("printf 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaab\\n' | grep -E '^(a|aa)+$'");
  await liveCmd.press('Enter');
  await viewer.getByRole('button', { name: 'Stop' }).click({ timeout: 10_000 });
  await viewer.waitForFunction(() => document.querySelector('#live-out')?.textContent?.includes('stopped; nothing this command did was kept'), null, { timeout: 10_000 });
  const stopWait = Date.now() - stopped0;
  check(stopWait < 10_000 && await viewer.locator('#live-stop').isHidden(), `viewer: Stop ends a hung branch command after ${stopWait} ms`);
  await typeLive('ls m | wc -l', 'Turn 5 of 5 · Branch 1');
  check((await viewer.locator('#live-out').innerText()).trimEnd().endsWith('600'), 'viewer: after Stop the branch goes on from the machine it had');

  // Stop on the first command of a new branch keeps no empty branch, and moving at once after Stop works
  await viewer.locator('#timeline button[data-index="0"]').click();
  await settled();
  await viewer.getByRole('button', { name: 'Continue from here' }).click();
  await liveCmd.fill("printf 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaab\\n' | grep -E '^(a|aa)+$'");
  await liveCmd.press('Enter');
  await viewer.getByRole('button', { name: 'Stop' }).click({ timeout: 10_000 });
  await viewer.getByRole('button', { name: 'Previous turn' }).click();
  await settled();
  check((await pos()).startsWith('Start') && (await viewer.locator('#branches li').count()) === 2 && !(await viewer.locator('#status').getAttribute('class'))?.includes('error'),
    'viewer: Stop on a new branch\'s first command leaves no empty branch, and "Previous turn" right after it works');
  await typeLive('ls m 2>&1 | head -1', 'Turn 2 of 2 · Branch 2');

  // a recording with web calls (written by the C# port): each turn lists its requests, bodies as text on demand
  await viewer.locator('#file').setInputFiles(join(root, '../tests/Topwater.Tests/recordings/web-from-csharp.topwater'));
  await viewer.waitForFunction(() => document.querySelector('#pos')?.textContent === 'Turn 1 of 3', null, { timeout: 30_000 });
  await settled();
  const web1 = viewer.locator('#turn .web-list li');
  check((await web1.count()) === 1 && /GET http:\/\/api\.test\/json\s+→ 200 OK, 26 B/.test(await web1.innerText()), 'viewer: turn 1 lists its request with method, URL, status and size');
  await web1.locator('summary').click();
  await viewer.waitForFunction(() => document.querySelector('#turn .web-list pre')?.textContent?.includes('"name":"topwater"'), null, { timeout: 30_000 });
  check(true, 'viewer: a text response body opens as text');
  await viewer.getByRole('button', { name: 'Next turn' }).click();
  await settled();
  const web2 = await viewer.locator('#turn .web-list').innerText();
  check((await viewer.locator('#turn .web-list li').count()) === 3 && web2.includes('302 Found, 0 B') && web2.includes('GET http://api.test/gzip') && (await viewer.locator('#turn').innerText()).includes('same output'),
    'viewer: turn 2 lists its redirect and two downloads, and re-running it here on the recorded answers prints the same');
  await viewer.locator('#turn .web-list li').nth(2).locator('summary').click();
  await viewer.waitForFunction(() => document.querySelectorAll('#turn .web-list li')[2]?.textContent?.includes('Binary, 31 B'), null, { timeout: 30_000 });
  check(!(await viewer.locator('#turn .web-list li').nth(2).locator('pre').count()), 'viewer: a gzip body is called binary, not shown');
  await viewer.getByRole('button', { name: 'Next turn' }).click();
  await settled();
  check(!(await viewer.locator('#turn .web-list').count()), 'viewer: a turn without requests shows no list');
  check(vErrors.length === 0 && fErrors.length === 0, `viewer: no console errors${vErrors.length + fErrors.length ? ': ' + [...vErrors, ...fErrors].join(' | ') : ''}`);
  await viewer.setViewportSize({ width: 375, height: 800 });
  const vOverflow = await viewer.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  check(vOverflow <= 0, `viewer: no horizontal scroll at 375 px (overflow ${vOverflow}px)`);
  check(foreign.length === 0, `viewer: no requests outside the page's origin${foreign.length ? ': ' + foreign.join(' ') : ''}`);

  if (shots) {
    await mkdir(shots, { recursive: true });
    for (const scheme of ['light', 'dark']) {
      const p = await browser.newPage({ viewport: { width: 1280, height: 900 }, colorScheme: scheme });
      await p.goto(`${origin}/replay.html`);
      await p.waitForSelector('#viewer:not([hidden])');
      await p.locator('#timeline button[data-index="3"]').click();
      await p.waitForFunction(() => document.querySelector('#changes pre.diff-body'));
      await p.screenshot({ path: join(shots, `replay-${scheme}.png`), fullPage: true });
      const phone = await browser.newPage({ viewport: { width: 375, height: 812 }, colorScheme: scheme, deviceScaleFactor: 2 });
      await phone.goto(`${origin}/replay.html`);
      await phone.waitForSelector('#viewer:not([hidden])');
      await phone.waitForFunction(() => document.querySelector('#tree ul'));
      await phone.evaluate(() => window.topwaterReplay.go(3));
      await phone.waitForFunction(() => document.querySelector('#changes pre.diff-body'));
      await phone.screenshot({ path: join(shots, `replay-${scheme}-phone.png`), fullPage: true });
    }
    for (const scheme of ['light', 'dark']) {
      const p = await browser.newPage({ viewport: { width: 1280, height: 900 }, colorScheme: scheme });
      await p.goto(`${origin}/`);
      await p.waitForFunction(() => document.querySelector('[data-busy]')?.getAttribute('data-busy') === 'false');
      const box = p.getByRole('textbox').first();
      for (const cmd of ['ls -la', "jq '.[] | select(.status==\"open\") | .id' data/orders.json", 'for n in 8 16 32 64; do echo "2^$n = $((2**n))"; done']) {
        await box.fill(cmd); await box.press('Enter'); await p.waitForTimeout(50);
        await p.waitForFunction(() => document.querySelector('[data-busy]')?.getAttribute('data-busy') === 'false');
      }
      await p.screenshot({ path: join(shots, `demo-${scheme}.png`), fullPage: true });
      const phone = await browser.newPage({ viewport: { width: 375, height: 812 }, colorScheme: scheme, deviceScaleFactor: 2 });
      await phone.goto(`${origin}/`);
      await phone.waitForFunction(() => document.querySelector('[data-busy]')?.getAttribute('data-busy') === 'false');
      await phone.screenshot({ path: join(shots, `demo-${scheme}-phone.png`), fullPage: true });
    }
    console.log(`screenshots in ${shots}`);
  }
} finally {
  await browser.close();
  server.close();
}
if (failures) { console.log(`${failures} check(s) failed`); process.exit(1); }
console.log('all browser checks passed');
