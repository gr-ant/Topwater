// Copyright (c) Grant Miller. Licensed under the MIT License.

// The static visualizer's Web Worker: one Topwater shell (the TypeScript port) off the page's thread, so the page stays
// responsive while a command runs and can throw the worker away if a command ever overruns.
import * as T from './topwater.js';
import { createMachine } from './machine.js';

const machine = createMachine(T);
const ops = {
  reset: fixture => machine.reset(fixture),
  tree: () => machine.tree(),
  preview: path => machine.preview(path),
  run: ({ command, source }) => machine.run(command, source),
};

self.onmessage = async e => {
  const { id, op, arg } = e.data;
  try { self.postMessage({ id, value: await ops[op](arg) }); }
  catch (err) { self.postMessage({ id, error: err instanceof Error ? err.message : String(err) }); }
};
