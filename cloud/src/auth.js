// Sign in with GitHub, only to learn who somebody is: no permissions are asked for, and GitHub's token is revoked as soon
// as it has answered that. The browser gets a random session token; only its hash is stored.
import { track } from './analytics.js';
import { derive } from './vault.js';

export const HSTS = 'max-age=31536000';
const DAYS = 30, PAGES = ['/agents/', '/machines/', '/tools/', '/shared/'];
const encoder = new TextEncoder();
const hex = bytes => [...new Uint8Array(bytes)].map(b => b.toString(16).padStart(2, '0')).join('');
const url64 = bytes => btoa(String.fromCharCode(...new Uint8Array(bytes))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
const random = () => url64(crypto.getRandomValues(new Uint8Array(32)));
export const hash = async text => hex(await crypto.subtle.digest('SHA-256', encoder.encode(text)));

/** A stable stand-in for an account, so people can be counted without their GitHub id. */
export async function pseudonym(env, uid) {
  if (!uid || !env.VAULT_KEY) return '';
  const key = await crypto.subtle.importKey('raw', await derive(env, 'analytics'), { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  return [...new Uint8Array(await crypto.subtle.sign('HMAC', key, new TextEncoder().encode(uid)))].slice(0, 8).map(b => b.toString(16).padStart(2, '0')).join('');
}

export const account = (env, uid) => env.ACCOUNTS.get(env.ACCOUNTS.idFromName(uid));

// Only over https (a local copy has none), only this host, and only to the paths this Worker answers: the rest of the site is
// GitHub Pages, which has no business seeing a session.
const PATHS = { session: '/api', login: '/auth' };
const cookieName = (url, name) => (url.protocol === 'https:' ? '__Secure-' : '') + name;
const cookie = (url, name, value, seconds) => `${cookieName(url, name)}=${value}; Path=${PATHS[name]}; HttpOnly; SameSite=Lax; Max-Age=${seconds}${url.protocol === 'https:' ? '; Secure' : ''}`;
const readCookie = (request, url, name) => request.headers.get('cookie')?.split('; ').find(c => c.startsWith(cookieName(url, name) + '='))?.split('=')[1];

/** Signed, so that a made-up token is refused before anything is looked up. */
async function sign(env, text) {
  const key = await crypto.subtle.importKey('raw', await derive(env, 'session'), { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  return url64(await crypto.subtle.sign('HMAC', key, encoder.encode(text)));
}

/** The account a session cookie was made for, if its signature holds: no lookup, so it may have been signed out since. */
async function signed(request, env) {
  const [uid, secret, signature] = readCookie(request, new URL(request.url), 'session')?.split('.') ?? [];
  if (!/^\d{1,15}$/.test(uid ?? '') || !secret || !signature || !env.VAULT_KEY) return null;
  const expected = encoder.encode(await sign(env, `${uid}.${secret}`)), given = encoder.encode(signature);
  return given.length === expected.length && crypto.subtle.timingSafeEqual(given, expected) ? { uid, secret } : null;
}

/** For analytics: who asked, as a stand-in, or ''. */
export const signedUid = async (request, env) => (await signed(request, env))?.uid ?? '';

/** Who is signed in, as `{ uid, session }` (the session's hash), or null. */
export async function whoIs(request, env) {
  const { uid, secret } = await signed(request, env) ?? {};
  if (!uid) return null;
  const session = await hash(secret);
  return await account(env, uid).hasSession(session) ? { uid, session } : null;
}

const page = (text, status, headers = {}) => new Response(text + '\n', { status, headers: { 'content-type': 'text/plain; charset=utf-8', 'cache-control': 'no-store', 'referrer-policy': 'no-referrer', 'strict-transport-security': HSTS, ...headers } });
const go = (to, cookies) => new Response(null, { status: 303, headers: [['location', to], ['cache-control', 'no-store'], ['referrer-policy', 'no-referrer'], ['strict-transport-security', HSTS], ...cookies.map(c => ['set-cookie', c])] });

/** For serveApi, which has checked where the request comes from: the session's cookie only goes there. */
export async function signOut(request, env, who) {
  await account(env, who.uid).signOut(who.session);
  return go('/machines/', [cookie(new URL(request.url), 'session', '', 0)]);
}

export async function serveAuth(request, env, action) {
  const url = new URL(request.url), github = env.GITHUB ?? 'https://github.com', api = env.GITHUB_API ?? 'https://api.github.com';
  if (request.method !== 'GET') return page('Use GET.', 405);
  if (!env.GITHUB_ID || !env.GITHUB_SECRET || !env.VAULT_KEY) return page('Sign-in is not set up yet.', 503);
  const back = `${url.origin}/auth/callback`;

  if (action === 'login') {
    const to = PAGES.includes(url.searchParams.get('to')) ? url.searchParams.get('to') : '/machines/', state = random(), verifier = random();
    const challenge = url64(await crypto.subtle.digest('SHA-256', encoder.encode(verifier)));
    const ask = new URLSearchParams({ client_id: env.GITHUB_ID, redirect_uri: back, state, code_challenge: challenge, code_challenge_method: 'S256' });
    return go(`${github}/login/oauth/authorize?${ask}`, [cookie(url, 'login', `${state}.${verifier}.${PAGES.indexOf(to)}`, 600)]);
  }
  if (action !== 'callback') return page('Not found', 404);

  const [state, verifier, to] = readCookie(request, url, 'login')?.split('.') ?? [], code = url.searchParams.get('code');
  const again = why => page(`${why} Go back to ${url.origin}/machines/ and sign in again.`, 400, { 'set-cookie': cookie(url, 'login', '', 0) });
  if (!code || !state || state !== url.searchParams.get('state')) return again('You were not signed in.');
  const given = await (await fetch(`${github}/login/oauth/access_token`, {
    method: 'POST', headers: { accept: 'application/json', 'content-type': 'application/json' },
    body: JSON.stringify({ client_id: env.GITHUB_ID, client_secret: env.GITHUB_SECRET, code, redirect_uri: back, code_verifier: verifier }),
  })).json().catch(() => ({}));
  if (!given.access_token) return again('GitHub did not confirm the sign-in.');
  const headers = { accept: 'application/vnd.github+json', 'user-agent': 'tpwtr.com' };
  const user = await (await fetch(`${api}/user`, { headers: { ...headers, authorization: `Bearer ${given.access_token}` } })).json().catch(() => ({}));
  await fetch(`${api}/applications/${env.GITHUB_ID}/token`, { method: 'DELETE', headers: { ...headers, authorization: `Basic ${btoa(`${env.GITHUB_ID}:${env.GITHUB_SECRET}`)}` }, body: JSON.stringify({ access_token: given.access_token }) }).catch(() => {});
  if (!Number.isSafeInteger(user.id) || user.id <= 0) return again('GitHub did not say who you are.');

  const uid = String(user.id), secret = random(), there = account(env, uid), known = await there.exists();
  if (!known && !await env.GATE.get(env.GATE.idFromName('accounts')).newAccount()) return page('Today\'s new accounts are all given out. Try again tomorrow (UTC).', 429);
  track(env, known ? 'signin' : 'signup', { who: await pseudonym(env, uid), country: request.cf?.country ?? '' });
  await there.signIn(uid, String(user.login).slice(0, 60), await hash(secret), Date.now() + DAYS * 86_400_000);
  return go(PAGES[to] ?? PAGES[1], [cookie(url, 'login', '', 0), cookie(url, 'session', `${uid}.${secret}.${await sign(env, `${uid}.${secret}`)}`, DAYS * 86_400)]);
}
