import { Shell, ShellSnapshot, VirtualFileSystem, type ShellOptions, type WebPolicy } from 'topwater';
import type { Machine, RunOptions } from './agent.js';
import type { AgentFile, Web } from './check.js';

export interface ShellMachineOptions {
  /** For every shell of this machine. */
  shell?: Partial<ShellOptions>;
  /** Adds the host's own programs to a shell. Called for every one, so it must do the same each time. */
  programs?: (shell: Shell) => void;
  /** A secret's value, for the site it is sent to. Undefined refuses it. */
  secret?: (name: string, site: string) => string | undefined;
  /** Sends the requests instead of the network. */
  transport?: WebPolicy['transport'];
  /** Reads a file beside the agent file. */
  readFile?: (path: string) => Promise<Uint8Array>;
}

/** A Topwater shell as an agent's machine. */
export class ShellMachine implements Machine {
  readonly shell: Shell;

  private constructor(private readonly file: AgentFile, private readonly options: ShellMachineOptions, snapshot?: ShellSnapshot) {
    this.shell = this.make();
    snapshot?.restore(this.shell);
    this.allow(this.shell, 'machine');
  }

  /** A machine with the file's files, before `setup`. */
  static async create(file: AgentFile, options: ShellMachineOptions = {}): Promise<ShellMachine> {
    const machine = new ShellMachine(file, options), { shell } = machine, fs = shell.fs.as(shell.options.user), home = `/home/${shell.options.user}`;
    for (const [path, content] of Object.entries(file.machine?.files ?? {})) {
      if (typeof content !== 'string' && !options.readFile) throw new Error(`machine.files.${path}: this program can't read files beside the agent file`);
      const data = typeof content === 'string' ? new TextEncoder().encode(content) : await options.readFile!(content.from);
      if (path.includes('/')) fs.mkdir(`${home}/${path.slice(0, path.lastIndexOf('/'))}`, true);
      fs.writeBytes(`${home}/${path}`, data);
    }
    return machine;
  }

  /** A machine from `save`. */
  static async load(file: AgentFile, saved: Uint8Array, options: ShellMachineOptions = {}): Promise<ShellMachine> {
    return new ShellMachine(file, options, await ShellSnapshot.load(saved, options.shell));
  }

  save(): Promise<Uint8Array> { return ShellSnapshot.capture(this.shell).save(); }

  checkpoint(): () => void { const snapshot = ShellSnapshot.capture(this.shell); return () => snapshot.restore(this.shell); }

  async run(command: string, { own, env = {}, web, undo, seconds }: RunOptions): Promise<{ output: string; exitCode: number }> {
    const shell = own ? this.make(this.shell.fs, env) : this.shell;
    if (own && web !== 'none') this.allow(shell, web);
    shell.options.maxCallDurationMs = seconds * 1000;
    const back = undo ? this.checkpoint() : undefined, result = await shell.run(command);
    if (result.exitCode !== 0) back?.();
    return { output: result.toToolOutput(shell.options.maxStringBytes), exitCode: result.exitCode };
  }

  private make(fileSystem?: VirtualFileSystem, env: Record<string, string> = {}): Shell {
    const shell = new Shell({ ...this.options.shell, ...fileSystem && { fileSystem } });
    this.options.programs?.(shell);
    for (const [name, value] of Object.entries({ ...this.file.machine?.env, ...env })) shell.environment.set(name, value);
    return shell;
  }

  private allow(shell: Shell, web: 'machine' | Web): void {
    const { sites = [], methods = ['GET'] } = web === 'machine' ? this.file.machine ?? {} : web;
    if (!sites.length) return;
    const credentials = Object.fromEntries(Object.entries(this.file.machine?.secrets ?? {}).filter(([site]) => sites.includes(site)).map(([site, name]) => [site, () => {
      const value = this.options.secret?.(name, site);
      if (!value) throw new Error('not available');
      return `Bearer ${value}`;
    }]));
    shell.allowWeb({ domains: sites, methods, credentials, transport: this.options.transport });
  }
}
