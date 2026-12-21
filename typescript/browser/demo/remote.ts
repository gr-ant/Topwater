// tpwtr.com/m/ADDRESS in a browser: a terminal on a machine that runs on the server (cloud/), where agents use it too.
import type { RunResult } from '../session.js';
import { terminal } from './terminal.js';

interface Answer { output: string; exitCode: number; cwd: string; callsLeft: number; serving?: true; error?: string }

const address = location.origin + location.pathname.replace(/\/$/, ''), status = document.getElementById('saved')!;

/** The machine's answer. Every answer says where the next command runs and how many calls are left. */
async function ask(init: RequestInit): Promise<Answer> {
  const answer = await (await fetch(address, { ...init, headers: { accept: 'application/json' } })).json() as Answer;
  if (answer.error) throw new Error(answer.error);
  session.cwd = answer.cwd;
  status.textContent = `${answer.callsLeft} calls left. Deleted ${answer.serving ? '30 days after its API was last used' : '10 minutes after the last command'}`;
  return answer;
}

const session = {
  user: 'agent', hostname: 'topwater', home: '/home/agent', cwd: '/home/agent',
  async run(command: string): Promise<RunResult> {
    const { output, exitCode } = await ask({ method: 'POST', body: command });
    return { stdout: output && !output.endsWith('\n') ? output + '\n' : output, stderr: '', exitCode };
  },
};
const ui = terminal(session, document.getElementById('window')!);

ask({}).then(() => {
  ui.line(`This machine is at ${address}
Agents use the same one: open that address with ?run=ls -la at the end, or curl it with -d 'ls -la'. How: ${location.origin}/help
To save a file, open the address with its name at the end, such as /report.docx. Type \`help\` to see what the machine can do.`, 'dim');
  ui.refreshPrompt(); ui.setBusy(false); ui.input.focus();
}).catch(e => {
  status.textContent = 'Not available';
  ui.line((e as Error).message, 'err');
});
