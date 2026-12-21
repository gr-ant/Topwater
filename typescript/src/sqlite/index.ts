import type { Shell } from '../shell.js';
import { specOf } from '../command.js';
import { SqliteCommand } from './command.js';

/** Options for `addSqlite`. */
export interface SqliteOptions {
  /** The most memory one tool call's `sqlite3` may use, the database included, in megabytes. Default 256. */
  maxMemoryMb?: number;
}

/**
 * Adds `sqlite3`: SQL on SQLite database files that live in the machine, by an engine written in TypeScript. A file is
 * read into memory when the command starts and written back when it ends, only if it changed. Nothing the SQL does
 * reaches the host. See docs/sqlite.md. Returns the shell.
 */
export function addSqlite(shell: Shell, options: SqliteOptions = {}): Shell {
  const { maxMemoryMb = 256 } = options;
  if (!Number.isInteger(maxMemoryMb) || maxMemoryMb < 16 || maxMemoryMb > 2048) throw new RangeError('maxMemoryMb must be a whole number from 16 to 2048');
  const spec = specOf('sqlite3'), budget = { used: 0 }; // shared, so that a run inside another (.shell) stays inside the same limit
  return shell.register(spec.name, ctx => SqliteCommand.run(ctx, { maxMemoryMb, budget }), spec.summary, spec.help ?? undefined);
}
