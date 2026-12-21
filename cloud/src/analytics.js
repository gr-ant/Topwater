// What people do on tpwtr.com, for the dashboard at /api/admin: one event in Workers Analytics Engine per request and
// per sign-in, model call and agent run. An event says what kind of thing happened, how long it took and how it ended.
// It never holds a machine's address, a command, a file, a secret, a message or an IP address: routes are written with
// their ids taken out, and a refusal is one of the labels below, never its text.

const CRAWLER = /bot\b|crawl|spider|slurp|externalhit|externalagent|preview|archiver|scrapy/i;

/** Why something was refused, as a short label. Messages can hold file or secret names, so only these are kept. */
const REASONS = [
  [/machines are all given out/, 'limit: machines per day'], [/network has had its machines/, 'limit: machines per network'],
  [/Too many new machines/, 'limit: new machines per minute'], [/Too many requests/, 'limit: requests per minute'],
  [/new accounts are all given out/, 'limit: accounts per day'], [/your share of the free model/, 'limit: model, one person'],
  [/used the free model up/, 'limit: model, everybody'], [/today's \d+ commands/, 'limit: commands, one person'], [/used up the commands/, 'limit: commands, everybody'],
  [/Sign in first/, 'not signed in'], [/did not confirm the sign-in|did not say who you are|were not signed in/, 'sign-in failed'],
  [/not set up yet/, 'not set up'], [/too much computing time or memory/, 'stopped: computing time or memory'],
  [/too long/, 'too long'], [/too much at once/, 'too big'], [/not there any more|nothing at this address|not a machine/i, 'gone'],
  [/calls for today/, 'limit: API calls per day'], [/needs https/, 'needs https'], [/crawlers or previews/, 'crawler'], [/other sites|this site's own pages/, 'other site'],
  [/took too long/, 'model: too slow'], [/ran out of room/, 'model: answer too long'], [/did not answer/, 'model: no answer'],
  [/went wrong on our side|did not work/, 'server error'],
];

export const reasonOf = message => REASONS.find(([pattern]) => pattern.test(message ?? ''))?.[1] ?? (message ? 'other' : '');

/** The kind of program that asked, from its User-Agent. */
export function clientOf(request) {
  const agent = request.headers.get('user-agent') ?? '';
  if (/-User\b/.test(agent)) return 'agent fetch';
  if (CRAWLER.test(agent)) return 'crawler';
  if (/^curl\//.test(agent)) return 'curl';
  if (/python|aiohttp|httpx/i.test(agent)) return 'python';
  if (/node|undici|axios/i.test(agent)) return 'node';
  if (/^Mozilla\//.test(agent)) return 'browser';
  return agent ? 'other' : 'none';
}

const PAGE = /^\/[a-z0-9/._-]{0,120}$/; // the site's own pages; anything else is counted as one

/**
 * What a request was, with no ids: `page /docs/agents/`, `new`, `machine run`, `api agents/ID/send`. Null for files the
 * pages load (scripts, styles, images), which are not counted.
 */
export function routeOf(request) {
  const url = new URL(request.url), { method } = request, parts = url.pathname.slice(1).split('/');
  if (parts.length > 1 && !parts.at(-1)) parts.pop();
  if (parts[0] === 'm' || parts[0] === '~') {
    if (parts.length < 2 || !parts[1]) return 'machine page';
    if (parts.length > 2) return parts[2] === 'api' ? 'machine api' : 'machine file';
    return `machine ${method === 'POST' || url.searchParams.get('run') !== null ? 'run' : method === 'DELETE' ? 'delete' : 'state'}`;
  }
  if (parts[0] === 'api') {
    const [, kind = '', id, action] = parts;
    return `api ${method} ${kind}${id === undefined ? '' : '/ID'}${action === undefined ? '' : '/' + action}`.slice(0, 60);
  }
  if (parts[0] === 'auth') return `auth ${parts[1] ?? ''}`.slice(0, 30);
  if (['new', 'help', 'mcp'].includes(parts[0]) && parts.length === 1) return parts[0];
  if (request.headers.get('sec-fetch-dest') !== 'document' && !/text\/html/.test(request.headers.get('accept') ?? '')) return null;
  if (/\.(?!html?$)[a-z0-9]+$/i.test(url.pathname)) return null; // a file, such as an image opened on its own
  return `page ${PAGE.test(url.pathname) ? url.pathname : 'other'}`;
}

/**
 * One event. blob1 event, blob2 route, blob3 detail, blob4 country, blob5 client, blob6 who, blob7 model, blob8 referrer;
 * double1 status, double2 milliseconds, double3 a count (neurons, steps).
 */
export function track(env, event, { route = '', detail = '', country = '', client = '', who = '', model = '', from = '', status = 0, ms = 0, n = 0 } = {}) {
  try {
    env.EVENTS?.writeDataPoint({ indexes: [event], blobs: [event, route, detail, country, client, who, model, from].map(b => String(b).slice(0, 120)), doubles: [status, ms, n] });
  } catch { /* analytics never breaks a request */ }
}

/** The request event, sent once the answer is known. */
export async function trackRequest(env, request, response, started, who) {
  const route = routeOf(request);
  if (!route) return;
  let detail = '';
  if (response.status >= 400) {
    const text = await response.clone().text().catch(() => '');
    try { detail = reasonOf(JSON.parse(text).error); } catch { detail = reasonOf(text); }
  }
  let from = '';
  try { const r = new URL(request.headers.get('referer') ?? ''); from = r.hostname === new URL(request.url).hostname ? '' : r.hostname; } catch { /* none */ }
  track(env, route.startsWith('page ') ? 'page' : 'request', {
    route, detail, country: request.cf?.country ?? '', client: clientOf(request), who, from, status: response.status, ms: Date.now() - started,
  });
}

// ---------- the dashboard ----------

const DATASET = 'topwater_events';

async function sql(env, query) {
  const response = await fetch(env.ANALYTICS_SQL ?? `https://api.cloudflare.com/client/v4/accounts/${env.CF_ACCOUNT_ID}/analytics_engine/sql`, {
    method: 'POST', headers: { authorization: `Bearer ${env.ANALYTICS_TOKEN}` }, body: query,
  });
  const text = await response.text();
  if (!response.ok) throw new Error(`analytics query failed (${response.status}): ${text.slice(0, 300)}`);
  return JSON.parse(text).data ?? [];
}

const escape = value => String(value ?? '').replace(/[&<>"']/g, c => `&#${c.charCodeAt(0)};`);
const number = value => Math.round(Number(value) || 0).toLocaleString('en-US');
const table = (title, rows, columns) => `<h2>${escape(title)}</h2>${rows.length ? `<table><tr>${columns.map(([name]) => `<th>${escape(name)}</th>`).join('')}</tr>${rows.map(row => `<tr>${columns.map(([, key, kind]) => `<td${kind === 'n' ? ' class="n"' : ''}>${kind === 'n' ? number(row[key]) : escape(row[key])}</td>`).join('')}</tr>`).join('')}</table>` : '<p>Nothing yet.</p>'}`;

/** The dashboard as one page, for the last `days` days (UTC). Counts are weighted by Analytics Engine's sampling. */
export async function dashboard(env, days) {
  if (!env.ANALYTICS_TOKEN || !env.CF_ACCOUNT_ID) return '<p>The dashboard needs ANALYTICS_TOKEN and CF_ACCOUNT_ID.</p>';
  const since = `timestamp > NOW() - INTERVAL '${days}' DAY`, count = 'SUM(_sample_interval)';
  const q = (select, where, group, order, limit = 50) => sql(env, `SELECT ${select} FROM ${DATASET} WHERE ${since}${where ? ` AND ${where}` : ''}${group ? ` GROUP BY ${group}` : ''} ORDER BY ${order} LIMIT ${limit} FORMAT JSON`);
  const [daily, people, pages, routes, problems, agents, models, countries, clients, referrers] = await Promise.all([
    q(`toStartOfDay(timestamp) AS day, blob1 AS event, ${count} AS n`, '', 'day, event', 'day DESC', 1000),
    q(`toStartOfDay(timestamp) AS day, COUNT(DISTINCT blob6) AS people`, "blob6 != ''", 'day', 'day DESC', 100),
    q(`blob2 AS route, ${count} AS n`, "blob1 = 'page' AND blob5 != 'crawler'", 'route', 'n DESC', 30),
    q(`blob2 AS route, ${count} AS n, SUM(_sample_interval * double2) / SUM(_sample_interval) AS ms, quantileExactWeighted(0.95)(double2, _sample_interval) AS p95`, "blob1 = 'request'", 'route', 'n DESC', 40),
    q(`blob2 AS route, double1 AS status, blob3 AS detail, ${count} AS n, MAX(timestamp) AS last`, 'double1 >= 400', 'route, status, detail', 'n DESC', 40),
    q(`blob3 AS outcome, ${count} AS n, SUM(_sample_interval * double3) / SUM(_sample_interval) AS steps`, "blob1 = 'agent'", 'outcome', 'n DESC', 20),
    q(`blob7 AS model, blob3 AS outcome, ${count} AS n, SUM(_sample_interval * double3) AS neurons, SUM(_sample_interval * double2) / SUM(_sample_interval) AS ms`, "blob1 = 'model'", 'model, outcome', 'n DESC', 20),
    q(`blob4 AS country, ${count} AS n`, "blob4 != ''", 'country', 'n DESC', 20),
    q(`blob5 AS client, ${count} AS n`, '', 'client', 'n DESC', 20),
    q(`blob8 AS site, ${count} AS n`, "blob1 = 'page' AND blob8 != ''", 'site', 'n DESC', 20),
  ]);
  const events = ['page', 'request', 'signup', 'signin', 'agent', 'model'], byDay = new Map();
  for (const { day, event, n } of daily) byDay.set(day, { ...byDay.get(day), day: String(day).slice(0, 10), [event]: n });
  for (const { day, people: p } of people) byDay.set(day, { ...byDay.get(day), day: String(day).slice(0, 10), people: p });
  return [
    table('By day', [...byDay.values()].sort((a, b) => b.day.localeCompare(a.day)), [['Day (UTC)', 'day'], ['Page views', 'page', 'n'], ['Signed-in people', 'people', 'n'], ['Sign-ups', 'signup', 'n'], ['Sign-ins', 'signin', 'n'], ['Server requests', 'request', 'n'], ['Agent runs', 'agent', 'n'], ['Model calls', 'model', 'n']].filter(([, key]) => key === 'day' || key === 'people' || events.includes(key))),
    table('Pages (people, not crawlers)', pages, [['Page', 'route'], ['Views', 'n', 'n']]),
    table('Problems', problems, [['Route', 'route'], ['Status', 'status', 'n'], ['Why', 'detail'], ['Times', 'n', 'n'], ['Last (UTC)', 'last']]),
    table('Server routes', routes, [['Route', 'route'], ['Requests', 'n', 'n'], ['Mean ms', 'ms', 'n'], ['95th percentile ms', 'p95', 'n']]),
    table('How agent runs ended', agents, [['Outcome', 'outcome'], ['Runs', 'n', 'n'], ['Mean steps', 'steps', 'n']]),
    table('Models', models, [['Model', 'model'], ['Outcome', 'outcome'], ['Calls', 'n', 'n'], ['Neurons', 'neurons', 'n'], ['Mean ms', 'ms', 'n']]),
    table('Countries', countries, [['Country', 'country'], ['Requests', 'n', 'n']]),
    table('Clients', clients, [['Client', 'client'], ['Requests', 'n', 'n']]),
    table('Referring sites', referrers, [['Site', 'site'], ['Page views', 'n', 'n']]),
  ].join('\n');
}

export function dashboardPage(body, days) {
  const style = 'body{font:14px/1.45 system-ui,sans-serif;margin:2rem auto;max-width:1100px;padding:0 1rem;color:#111;background:#fff}h1{font-size:1.4rem}h2{font-size:1.05rem;margin-top:2rem}table{border-collapse:collapse;width:100%}th,td{text-align:left;padding:.3rem .6rem;border-bottom:1px solid #e5e5e5}td.n{text-align:right;font-variant-numeric:tabular-nums}nav a{margin-right:1rem}@media(prefers-color-scheme:dark){body{background:#111;color:#eee}th,td{border-color:#333}a{color:#8ab4ff}}';
  return `<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex"><title>Analytics - Topwater</title><style>${style}</style></head><body><h1>tpwtr.com analytics, last ${days} days</h1><nav>${[1, 7, 30, 90].map(d => `<a href="?days=${d}">${d} days</a>`).join('')}</nav>${body}<p>Counts are estimates where Analytics Engine sampled. Events hold no addresses, commands, files, secrets or messages.</p></body></html>`;
}
