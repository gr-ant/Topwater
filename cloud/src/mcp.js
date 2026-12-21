// The machines as an MCP server: one `bash` tool. MCP's 2026-07-28 version has no sessions, so the agent is told its
// machine's address and sends it along with each command; that works the same for clients on the versions before it.
import { createMcpHandler, McpServer } from '@modelcontextprotocol/server';
import * as z from 'zod/v4';

const DESCRIPTION = `Run a command in a private, simulated Linux machine (bash). \
The first time, leave out \`machine\`: a new machine starts, and the answer says what to send as \`machine\` from then on, \
so that files, variables and the current folder are still there. \
It has the usual command-line tools (ls, cat, grep, sed, awk, jq, find, sort, diff, git on local repositories, ...), \
but no Python, internet access or package installation. \
Make Word, Excel and PowerPoint files with \`office create FILE SOURCE\` from Markdown, CSV or JSON (see \`office --help\`), \
and read them with \`to-markdown FILE\`. \
It has \`sqlite3\`, and \`api serve FOLDER\` turns a folder with a SQLite file and an api.json into an API that programs \
can call at the machine's address + /api/ (see \`api --help\`). \
A file can be given to a person as a link. A machine is deleted 10 minutes after its last command, \
or 30 days after its last use while it serves an API.`;

export const mcpGuide = origin => `This address is an MCP server: a private, simulated Linux machine for your assistant, with one tool, bash.

Add it in your assistant's settings as a remote (Streamable HTTP) MCP server, without sign-in:
  ${origin}/mcp

In Claude Code:
  claude mcp add --transport http topwater ${origin}/mcp

Without MCP, the same machines work with curl or by opening links: ${origin}/help
`;

/** `run(address or undefined, command)` gives `{ address, isNew, text, failed }`; `address` is a machine's full URL. */
export function serveMcp(request, run) {
  return createMcpHandler(() => {
    const server = new McpServer({ name: 'topwater', title: 'Topwater machine', version: '1.0.0', websiteUrl: 'https://tpwtr.com' });
    server.registerTool('bash', {
      title: 'Run a command',
      description: DESCRIPTION,
      inputSchema: z.object({
        command: z.string().describe('The bash command to run.'),
        machine: z.string().optional().describe('The machine from the first answer. Leave it out only to start a new, empty machine.'),
      }),
      annotations: { readOnlyHint: false, destructiveHint: false, openWorldHint: false },
    }, async ({ command, machine }) => {
      const { address, isNew, text, failed } = await run(machine?.trim() || undefined, command);
      const note = isNew ? `\n\n[This is a new machine. Send machine: "${address}" with every next command. A file in its home folder, such as a.txt, can be downloaded at ${address}/a.txt]` : '';
      return { content: [{ type: 'text', text: text + note }], isError: !!failed };
    });
    return server;
  }, { responseMode: 'json', maxRequestBodySize: 2 << 20 }).fetch(request);
}
