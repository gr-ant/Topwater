// Encryption at rest, and the only place a secret's value meets a request. Every record has its own key, made from
// VAULT_KEY (a Worker secret, kept apart from the stored data) and from what the record is and whose, so one person's
// record can't be opened as another's.
import { scrubBytes } from '../../typescript/src/web.js';

const utf8 = text => new TextEncoder().encode(text);

/** 32 bytes for one purpose, such as `secret:42:API_KEY`. */
export async function derive(env, purpose) {
  const master = Uint8Array.from(atob(env.VAULT_KEY ?? ''), c => c.charCodeAt(0));
  if (master.length !== 32) throw new Error('VAULT_KEY must be 32 bytes in base64');
  const base = await crypto.subtle.importKey('raw', master, 'HKDF', false, ['deriveBits']);
  return new Uint8Array(await crypto.subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256', salt: utf8('tpwtr.com v1'), info: utf8(purpose) }, base, 256));
}

const aes = async (env, purpose, use) => crypto.subtle.importKey('raw', await derive(env, purpose), 'AES-GCM', false, [use]);

export async function seal(env, purpose, text) {
  const iv = crypto.getRandomValues(new Uint8Array(12));
  return { iv, data: new Uint8Array(await crypto.subtle.encrypt({ name: 'AES-GCM', iv, additionalData: utf8(purpose) }, await aes(env, purpose, 'encrypt'), utf8(text))) };
}

export async function unseal(env, purpose, { iv, data }) {
  return new TextDecoder().decode(await crypto.subtle.decrypt({ name: 'AES-GCM', iv, additionalData: utf8(purpose) }, await aes(env, purpose, 'decrypt'), data));
}

export const secretPurpose = (uid, name) => `secret:${uid}:${name}`;

/** What a machine and a model see in place of a secret. */
export const standIn = name => `{{tpwtr:${name}}}`;
const STAND_INS = /\{\{tpwtr:([A-Z][A-Z0-9_]*)\}\}/g;

/** Whether `host` is covered by `pattern`: a name, `*.name` for its subdomains, or `*`. */
export const covers = (pattern, host) => pattern === '*' || (pattern.startsWith('*.') ? host.endsWith(pattern.slice(1)) : host === pattern);

/** A public host name on the internet, or `*.name` with at least two parts after the star. Never an address or a local name. */
export function isSite(text) {
  const name = text.replace(/^\*\./, '');
  return text.length <= 253 && /^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]([a-z0-9-]{0,61}[a-z0-9])$/.test(name) && !/\.(local|localhost|internal|intranet|lan|home|corp|arpa|test|invalid|example|onion)$/.test(name);
}

const fail = kind => Object.assign(new Error(kind), { kind });

/**
 * The way out for everything a machine or an agent sends. `records`: all the owner's secrets, still encrypted; `usable`
 * says which of them this call may use. A stand-in in a header becomes the value only for one of those, and only on the way
 * to a site it is for; every secret, usable or not, is taken out of whatever comes back. Not in the address or the body: those end up in logs and in things other people can read.
 */
export function wayOut(env, uid, records) {
  let opened;
  const open = () => opened ??= Promise.all(records.filter(r => r.secret).map(async r => ({ name: r.name, hosts: r.hosts, usable: r.usable === true, value: await unseal(env, secretPurpose(uid, r.name), r) })));

  return async ({ method, url, headers, body, maxBytes, signal }) => {
    const to = new URL(url);
    if (to.protocol !== 'https:' || to.port || to.username || !isSite(to.hostname)) throw fail('blocked');
    const secrets = await open(), hidden = secrets.flatMap(s => [s.value, btoa(s.value), encodeURIComponent(s.value)]);
    const fill = text => text.replace(STAND_INS, (whole, name) => {
      const secret = secrets.find(s => s.usable && s.name === name && s.hosts.some(h => covers(h, to.hostname)));
      return secret ? secret.value : whole;
    });
    let sent = headers.map(([name, value]) => {
      const basic = name.toLowerCase() === 'authorization' && /^Basic ([A-Za-z0-9+/=]+)$/.exec(value);
      if (!basic) return [name, fill(value)];
      let plain; // curl -u user:$TOKEN
      try { plain = atob(basic[1]); } catch { return [name, value]; }
      const filled = fill(plain);
      if (filled === plain) return [name, value];
      hidden.push(btoa(filled));
      return [name, `Basic ${btoa(filled)}`];
    });
    hidden.sort((a, b) => b.length - a.length); // a secret that starts with another is taken out whole
    if (secrets.some(s => s.hosts.some(h => covers(h, to.hostname)))) sent = sent.filter(([name]) => !/^(if-)?range$/i.test(name)); // in pieces, a secret that is echoed could slip past
    const longest = Math.max(0, ...hidden.map(h => h.length));

    let response;
    try {
      // NET: the tests' stand-in for the internet
      const target = env.NET ? env.NET + to.pathname + to.search : url;
      if (env.NET) sent.push(['x-test-host', to.hostname]);
      response = await fetch(target, { method, headers: sent, body, redirect: 'manual', cache: 'no-store', signal });
    } catch { throw fail(signal?.aborted ? 'timeout' : 'connect'); }
    const parts = [];
    let size = 0;
    try {
      for await (const part of response.body ?? []) {
        parts.push(part);
        if ((size += part.length) > maxBytes + longest) break;
      }
    } catch { throw fail(signal?.aborted ? 'timeout' : 'recv'); }
    const clean = text => hidden.reduce((t, h) => t.split(h).join('[REDACTED]'), text);
    return {
      status: response.status, reason: response.statusText,
      headers: [...response.headers].filter(([name]) => !/^content-(encoding|length)$/i.test(name)).map(([name, value]) => [name, clean(value)]), // fetch has unpacked it
      body: scrubBytes(new Uint8Array(await new Blob(parts).arrayBuffer()), hidden).subarray(0, maxBytes + 1),
    };
  };
}
