// Copyright (c) Grant Miller. Licensed under the MIT License.

// Build time (Node): exports the replay episodes for the static visualizer, as Episodes.Load and Machine.Bench in
// ../Program.cs read them: the demo tour, every benchmark transcript that used the bash tool, and the benchmark fixture
// (benchmarks/fixtures/home as [relative path, base64]) with setup_repo.sh. Called by typescript/scripts/build-browser.mjs.
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

// Keep in step with the tour in Program.cs.
const TOUR = {
  title: 'Demo tour: create, copy, move, archive, delete', prompt: 'A scripted walk through the common file actions.',
  commands: [
    'ls -la ~',
    'cat ~/project/README.md ~/todo.txt',
    'mkdir -p /work/a && echo hi > /work/a/x.txt',
    'cp /work/a/x.txt /tmp/',
    'cd /work/a',
    'rm /tmp/x.txt',
    'cp -r ~/project /work/project-copy',
    "echo 'print(add(2, 3))' >> /work/project-copy/src/main.py",
    'grep -rn add ~/project/src',
    'mv /work/project-copy/docs/notes.txt /work/a/',
    'cd ~ && tar -czf /tmp/project.tgz project',
    'mkdir -p /work/restore && tar -xzf /tmp/project.tgz -C /work/restore',
    'rm -rf /work/project-copy',
    'ln -s ~/todo.txt /work/a/todo-link',
    'cd /work/restore/project && wc -l src/*.py',
  ],
  answer: '(scripted)', fixture: false,
};

const files = dir => readdirSync(dir, { withFileTypes: true, recursive: true }).filter(d => d.isFile())
  .map(d => join(d.parentPath ?? d.path, d.name)).sort();

export function exportEpisodes(repo) {
  const episodes = [TOUR];
  // Saved live agent runs, replayed on the demo machine. One marked "autoplay" starts when the page opens.
  const saved = join(repo, 'fun/visualizer/episodes');
  if (existsSync(saved)) {
    for (const file of files(saved).filter(f => f.endsWith('.json'))) {
      const e = JSON.parse(readFileSync(file, 'utf8'));
      episodes.push({ title: e.title, prompt: e.prompt, commands: e.commands, answer: e.answer, fixture: false, autoplay: !!e.autoplay });
    }
  }
  const dir = join(repo, 'benchmarks/results/examples'), home = join(repo, 'benchmarks/fixtures/home');
  if (!existsSync(dir) || !existsSync(home)) return { fixture: null, episodes };
  for (const file of files(dir).filter(f => f.endsWith('.json'))) {
    try {
      const root = JSON.parse(readFileSync(file, 'utf8'));
      const commands = [];
      let answer = '';
      for (const m of root.messages) {
        if (Array.isArray(m.tool_calls)) {
          for (const call of m.tool_calls) {
            const c = call.function.name === 'bash' ? JSON.parse(call.function.arguments ?? '{}').command : undefined;
            if (c !== undefined) commands.push(c ?? '');
          }
        } else if (m.role === 'assistant' && typeof m.content === 'string') answer = m.content;
      }
      if (commands.length) episodes.push({ title: root.key ?? file, prompt: root.prompt ?? '', commands, answer, fixture: true });
    } catch { /* not a transcript: skipped, as the server does */ }
  }
  const setup = join(repo, 'benchmarks/fixtures/setup_repo.sh');
  return {
    fixture: {
      files: files(home).map(f => [f.slice(home.length + 1).replaceAll('\\', '/'), readFileSync(f).toString('base64')]),
      setup: existsSync(setup) ? readFileSync(setup, 'utf8') : null,
    },
    episodes,
  };
}
