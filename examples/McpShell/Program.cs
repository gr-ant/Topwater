// Copyright (c) Grant Miller. Licensed under the MIT License.

// A terminal on the simulated machine, optionally with one MCP server mounted as a command.
//
//   dotnet run --project examples/McpShell
//   dotnet run --project examples/McpShell -- NAME COMMAND [ARGS...]     (COMMAND starts a stdio MCP server)
//
// Then type what an agent would: `help`, `NAME --help`, `NAME some-tool --arg value | jq .`.
using System;
using System.Linq;
using System.Threading.Tasks;
using Topwater;
using Topwater.Mcp;

if (args.Length == 1)
{
    Console.Error.WriteLine("usage: McpShell [NAME COMMAND [ARGS...]]");
    return 2;
}

// A server's destructive tools (destructiveHint: true) only mount with an approver: here, you answer on the terminal.
// With input from a pipe or file there is nobody to ask, so those calls are refused.
#pragma warning disable TW005 // Effect approvals are experimental.
var shell = new Shell(new ShellOptions
{
    EffectApprover = (request, ct) =>
    {
        if (Console.IsInputRedirected)
        {
            return ValueTask.FromResult(new EffectDecision(false, "no one at the terminal to approve it"));
        }

        Console.Error.Write($"{request.Program} wants to {request.Method} {request.Target} {request.BodyPreview}\nAllow? [y/N] ");
        var yes = Console.ReadLine()?.Trim() is "y" or "Y" or "yes";
        return ValueTask.FromResult(yes ? new EffectDecision(true) : new EffectDecision(false, "the user said no"));
    },
});
#pragma warning restore TW005
McpMount? mount = null;
if (args.Length >= 2)
{
    // You type every command yourself here, so no tool waits for an approval.
    mount = await shell.MountMcpAsync(args[0], args[1], args.Skip(2), new McpMountOptions { RequiresApproval = _ => false });
    Console.Error.WriteLine($"Mounted {mount.Tools.Count} tools as `{args[0]}`. Try `{args[0]} --help`.");
}

while (true)
{
    if (!Console.IsInputRedirected)
    {
        Console.Write("agent@topwater:~$ ");
    }

    if (Console.ReadLine() is not { } line)
    {
        break;
    }

    if (line.Trim().Length > 0)
    {
        Console.Write(await BashTool.ExecuteAsync(shell, line));
    }
}
if (mount is not null)
{
    await mount.DisposeAsync();
}

return 0;
