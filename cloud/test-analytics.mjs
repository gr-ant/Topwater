// What an analytics event may hold: routes without ids, refusals as labels, and nothing a person typed.
import assert from 'node:assert/strict';
import { clientOf, reasonOf, routeOf, track, trackRequest } from './src/analytics.js';

const req = (path, { method = 'GET', headers = {} } = {}) => new Request(`https://tpwtr.com${path}`, { method, headers });
const doc = { 'sec-fetch-dest': 'document', accept: 'text/html' };
const address = '0123456789abcdef0123456789abcdef';

for (const [path, method, headers, want] of [
  [`/m/${address}`, 'POST', {}, 'machine run'],
  [`/m/${address}?run=cat%20secret.txt`, 'GET', {}, 'machine run'],
  [`/m/${address}/docs/plan.md`, 'GET', {}, 'machine file'],
  [`/~/${address}`, 'DELETE', {}, 'machine delete'],
  [`/m/${address}`, 'GET', doc, 'machine state'],
  ['/api/agents/a1b2c3/send', 'POST', {}, 'api POST agents/ID/send'],
  ['/api/records/GITHUB_TOKEN', 'PUT', {}, 'api PUT records/ID'],
  ['/auth/callback?code=x&state=y', 'GET', {}, 'auth callback'],
  ['/new', 'GET', {}, 'new'],
  ['/docs/agents/', 'GET', doc, 'page /docs/agents/'],
  ['/docs/%3Cscript%3E', 'GET', doc, 'page other'],
  ['/brand/topwater.svg', 'GET', {}, null],
  ['/brand/topwater.svg', 'GET', doc, null],
  ['/docs/index.html', 'GET', doc, 'page /docs/index.html'],
]) assert.equal(routeOf(req(path, { method, headers })), want, path);

assert.equal(reasonOf('docs/secret-plans.md: could not be read.'), 'other', 'a file name never gets through');
assert.equal(reasonOf('GITHUB_TOKEN: there is no secret called MY_KEY.'), 'other');
assert.equal(reasonOf("Today's machines are all given out. Try again tomorrow (UTC)."), 'limit: machines per day');
assert.equal(reasonOf("That was today's 500 commands. More tomorrow (UTC)."), 'limit: commands, one person');
assert.equal(reasonOf(''), '');

assert.equal(clientOf(req('/', { headers: { 'user-agent': 'curl/8.5.0' } })), 'curl');
assert.equal(clientOf(req('/', { headers: { 'user-agent': 'Mozilla/5.0; compatible; ChatGPT-User/1.0' } })), 'agent fetch');
assert.equal(clientOf(req('/', { headers: { 'user-agent': 'Mozilla/5.0 (compatible; Googlebot/2.1)' } })), 'crawler');

// the whole event, for a refused command that named a file
const points = [], env = { EVENTS: { writeDataPoint: p => points.push(p) } };
const refused = new Response(JSON.stringify({ error: 'notes/salary.xlsx: could not be read.' }), { status: 400 });
await trackRequest(env, req(`/m/${address}?run=cat%20notes/salary.xlsx`, { headers: { referer: 'https://news.example.com/item?id=9', 'user-agent': 'curl/8' } }), refused, Date.now() - 5, 'ab12');
assert.equal(points.length, 1);
const text = JSON.stringify(points[0]);
for (const never of [address, 'salary', 'cat', 'id=9']) assert(!text.includes(never), `${never} in ${text}`);
assert.deepEqual(points[0].blobs.slice(0, 6), ['request', 'machine run', 'other', '', 'curl', 'ab12']);
assert.equal(points[0].blobs[7], 'news.example.com');
assert.equal(points[0].doubles[0], 400);

// no dataset, or a failing one: the request goes on
track({}, 'x');
track({ EVENTS: { writeDataPoint() { throw new Error('down'); } } }, 'x');
console.log('all analytics checks passed');
