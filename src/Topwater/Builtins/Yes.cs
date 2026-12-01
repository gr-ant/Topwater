// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Linq;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// The <c>yes</c> program (C# only). It prints until something stops it: the reader of its pipe going away (status 141),
/// the call's time limit, the output limit, or a full disk.
/// </summary>
internal static class Yes
{
    public static void Register(Shell shell) => shell.Register("yes", RunAsync);

    private static async Task<int> RunAsync(CommandContext ctx)
    {
        var a = Args.Parse(ctx.Args, CommandSpec.Of("yes"));
        var line = (a.Positional.Count == 0 ? "y" : string.Join(' ', a.Positional)) + "\n";
        var block = string.Concat(Enumerable.Repeat(line, Math.Max(1, 8192 / line.Length))); // A buffer's worth per write, as GNU yes does.
        while (true)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            await ctx.Stdout.WriteAsync(block).ConfigureAwait(false); // Waits while the pipe is full.
        }
    }
}
