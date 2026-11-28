// Copyright (c) Grant Miller. Licensed under the MIT License.

using System.Collections.Generic;

namespace Topwater;

internal static partial class Builtins
{
    /// <summary>
    /// Registers <c>to-markdown</c>, which converts documents in the virtual file system to Markdown (see
    /// <see cref="MarkdownConverter"/>).
    /// </summary>
    private static void RegisterDocumentCommands(Shell shell)
    {
        shell.Register("to-markdown", ctx =>
        {
            var a = Args.Parse(ctx.Args, CommandSpec.Of("to-markdown"));
            if (a.Positional.Count == 0)
            {
                throw new ShellException(CommandSpec.Message("to-markdown", "missingOperand"));
            }

            int code = 0;
            var parts = new List<string>();
            foreach (var f in a.Positional)
            {
                string md;
                try { md = MarkdownConverter.ToMarkdown(ctx.Fs.ReadAllBytes(ctx.ResolvePath(f)), f); }
                catch (ShellException e)
                {
                    // File system errors carry the absolute path ("/abs/x: No such file..."), so show the name as typed instead.
                    var msg = e.Message.StartsWith('/') ? e.Message[(e.Message.LastIndexOf(": ") + 2)..] : e.Message;
                    ctx.Stderr.WriteLine($"{ctx.Name}: " + CommandSpec.Message("to-markdown", "convertFailed", ("file", f), ("reason", msg)));
                    code = 1;
                    continue;
                }
                if (md.Length > 0 && !md.EndsWith('\n'))
                {
                    md += "\n";
                }

                parts.Add(a.Positional.Count > 1 ? $"# {f}\n\n{md}" : md);
            }
            var text = string.Join("\n", parts);
            if (a.Value('o') is { } output)
            {
                ctx.Fs.WriteAllText(ctx.ResolvePath(output), text);
            }
            else
            {
                ctx.Stdout.Write(text);
            }

            return code;
        });
    }
}
