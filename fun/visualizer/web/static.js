// Copyright (c) Grant Miller. Licensed under the MIT License.

// The static backend of ../index.html (GitHub Pages): the same calls the .NET server answers, served by a Topwater shell
// running in a Web Worker in this tab. Replays read episodes.json, exported at build time by episodes.mjs.
const HardStopMs = 30_000;   // the shell stops a command itself at 20 s; past this the worker is stuck and gets replaced
const MaxOutput = 4000;
const clip = (s, max) => (s.length <= max ? s : s.slice(0, max) + `\n... [${s.length - max} more characters]`);
const STOP = new Error('Stopped.');

class Stuck extends Error {}

export async function create() {
  const res = await fetch(new URL('episodes.json', import.meta.url));
  if (!res.ok) throw new Error(`episodes.json: ${res.status}`);
  const { fixture: benchFixture, episodes } = await res.json();
  let listener = () => {}, worker, nextId = 0, chain = Promise.resolve(), fixture = null, job = { cancelled: true };
  const pending = new Map();
  const emit = e => listener(e);
  const note = (source, text) => emit({ kind: 'note', source, text: clip(text, MaxOutput) });

  function start() {
    worker = new Worker(new URL('worker.js', import.meta.url), { type: 'module' });
    worker.onmessage = e => { const p = pending.get(e.data.id); pending.delete(e.data.id); p?.(e.data); };
  }
  function call(op, arg) {
    return new Promise((resolve, reject) => {
      const id = ++nextId;
      const timer = setTimeout(() => { pending.delete(id); worker.terminate(); reject(new Stuck()); }, HardStopMs);
      pending.set(id, m => { clearTimeout(timer); m.error !== undefined ? reject(new Error(m.error)) : resolve(m.value); });
      worker.postMessage({ id, op, arg });
    });
  }
  // One call at a time, like the server's gate. A stuck worker is replaced by a fresh machine of the same kind.
  function serial(op, arg) {
    const p = chain.then(() => call(op, arg)).catch(async err => {
      if (!(err instanceof Stuck)) throw err;
      start();
      await call('reset', fixture);
      emit({ kind: 'reset' });
      note('system', `The command didn't stop within ${HardStopMs / 1000} seconds, so the machine was rebuilt.`);
      throw err;
    });
    chain = p.catch(() => {});
    return p;
  }

  async function run(command, source) {
    const e = await serial('run', { command, source });
    emit(e);
    return e.output;
  }
  function stop() { job.cancelled = true; job.wake?.(); }
  const wait = (ms, j) => new Promise(r => { const t = setTimeout(r, ms); j.wake = () => { clearTimeout(t); r(); }; });

  /** Stops any running replay, rebuilds the machine (demo, or the benchmark fixture), then runs the job in the background. */
  async function startJob(fn, f) {
    stop();
    const j = job = { cancelled: false };
    fixture = f;
    await serial('reset', f);
    emit({ kind: 'reset' });
    (async () => {
      try { await fn(j); }
      catch (err) { note('system', err === STOP ? 'Stopped.' : 'Error: ' + err.message); }
    })();
  }

  start();
  await serial('reset', null);
  return {
    info: async () => ({
      episodes: episodes.map((e, i) => ({ id: i, title: e.title, prompt: e.prompt, steps: e.commands.length, autoplay: !!e.autoplay })),
      agent: false, model: '', static: true,
    }),
    tree: () => serial('tree'),
    file: async path => ({ path, text: await serial('preview', path) }),
    run: command => run(command, 'you').catch(() => {}),
    reset: () => startJob(async () => {}, null),
    stop,
    replay: (id, delayMs) => {
      const episode = episodes[id];
      if (!episode) return;
      const delay = Math.min(Math.max(delayMs, 0), 10_000);
      return startJob(async j => {
        note('replay', `Replaying: ${episode.title}\n${episode.prompt}`);
        for (const command of episode.commands) {
          await wait(delay, j);
          if (j.cancelled) throw STOP;
          await run(command, 'replay');
        }
        note('replay', 'Replay finished. Final answer:\n' + episode.answer);
      }, episode.fixture ? benchFixture : null);
    },
    agent: async () => ({ ok: false, text: 'The live agent needs the local server.' }),
    listen: cb => { listener = cb; },
  };
}
