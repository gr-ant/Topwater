// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Provides the single tool definition to give the model. Wire its <c>command</c> input to <see cref="Shell.RunAsync(string, CancellationToken)"/>.
/// </summary>
public static partial class BashTool
{
    /// <summary>
    /// The tool's name, <c>bash</c>.
    /// </summary>
    public const string Name = "bash";

    /// <summary>
    /// The tool's description for the model.
    /// </summary>
    public const string Description =
        "Run a command in a sandboxed Linux shell (bash). The working directory, environment variables and files persist between calls. " +
        "Standard command-line tools are available (ls, cat, grep, sed, awk, jq, find, sort, diff, git, ...); git works on local repositories. " +
        "Python, network access and package installation are not. " +
        "Read Word, Excel, PowerPoint and HTML files with `to-markdown FILE`. " +
        "Other programs on this machine are live interfaces to this application's systems, so their actions are real: " +
        "run `help` to list them and `<program> --help` for usage.";

    /// <summary>
    /// Gets <see cref="Description"/> without its last sentence, which is about the app's own programs, for a server whose
    /// machines have none (<c>topwater mcp</c> and Topwater.Mcp.Server without host setup).
    /// </summary>
    internal static string NoProgramsDescription { get; } =
        Description[..Description.IndexOf("Other programs", StringComparison.Ordinal)] + "Run `help` to list the commands and `<command> --help` for usage.";

    private const string OverflowSentence =
        " Output longer than the tool shows is saved in full under `/tmp/.output/`; the cut note names the file, so read it with `head`, `grep` or `sed` instead of running the command again.";

    private const string NoNetwork = "Python, network access and package installation are not. ";

    /// <summary>
    /// Gets the <see cref="Description"/> tailored to a shell.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When the shell has web access (<see cref="Shell.AllowWeb(WebPolicy)"/>), the text names the sites (the first 20) and methods
    /// that <c>curl</c> and <c>wget</c> can reach instead of saying there is no network.
    /// </para>
    /// <para>
    /// It then names the programs the host registered (the first 20), says what each mounted folder is (its source's kind and
    /// description, cleaned and cut to 150 characters) and, when <c>/VFS.md</c> or <c>/SKILL.md</c> exists, tells the model to
    /// read it. These additions take at most 1,500 characters; what doesn't fit is counted. A shell with none of them gets
    /// <see cref="Description"/> unchanged. The text is fixed when the tool is created, so mount and register first.
    /// </para>
    /// <para>
    /// With <see cref="ShellOptions.OutputOverflow"/> set, a last sentence says that cut output is saved under <c>/tmp/.output</c>.
    /// </para>
    /// </remarks>
    /// <param name="shell">The shell the description is for.</param>
    /// <returns>The tool description for <paramref name="shell"/>.</returns>
    public static string DescriptionFor(Shell shell)
    {
        var text = Description;
        if (shell.Web is { IsReplay: false, Policy: var p } && !ReferenceEquals(p, WebSession.NoNetwork) && p.Domains.Count > 0)
        {
            var sites = string.Join(", ", p.Domains.Take(20).Select(d => d.Trim())) + (p.Domains.Count > 20 ? $", and {p.Domains.Count - 20} more" : "");
            var methods = string.Join(", ", p.Methods.Concat(p.ApprovalMethods).Select(m => m.ToUpperInvariant()).Distinct());
            if (p.ApprovalMethods.Count > 0)
            {
                methods += $"; {string.Join(", ", p.ApprovalMethods.Select(m => m.ToUpperInvariant()))} need the user's approval";
            }

            text = text.Replace(NoNetwork, $"Python and package installation are not; `curl` and `wget` reach only these sites (methods: {methods}): {sites}. ");
        }
        return text + Additions(shell) + (shell.Options.OutputOverflow is null ? "" : OverflowSentence);
    }

    /// <summary>
    /// The most characters <see cref="DescriptionFor"/> adds for programs, mounts and the VFS.md pointer.
    /// </summary>
    internal const int MaxAdditions = 1500;
    private const int MaxPrograms = 20, MaxProgramsLength = 600, MaxLine = 150;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._+:@-]{0,39}$")]
    private static partial Regex PlainName();

    /// <summary>
    /// Builds the sentences about the host's programs, the mounts (see docs/mounts.md) and the AgentVFS files, within
    /// <see cref="MaxAdditions"/>. Everything from a host, source or server is cleaned like VFS.md text first.
    /// </summary>
    private static string Additions(Shell shell)
    {
        var sb = new StringBuilder();
        var programs = shell.AppCommandNames().ToList();
        if (programs.Count > 0)
        {
            var names = new List<string>();
            int length = 0;
            foreach (var n in programs.Where(n => PlainName().IsMatch(n)))
            {
                if (names.Count == MaxPrograms || length + n.Length + 4 > MaxProgramsLength)
                {
                    break;
                }

                names.Add($"`{n}`");
                length += n.Length + 4;
            }

            int rest = programs.Count - names.Count;
            sb.Append(names.Count == 0 ? $" This application has {rest} programs; run `help` to list them."
                : $" This application's programs: {string.Join(", ", names)}" + (rest > 0 ? $", and {rest} more; run `help` to list them." : "."));
        }

        string pointer;
        using (shell.Fs.AsRoot())
        {
            bool vfs = shell.Fs.IsFile("/VFS.md"), skill = shell.Fs.IsFile("/SKILL.md");
            pointer = (vfs, skill) switch
            {
                (true, true) => " Read `/VFS.md` for what each folder holds and `/SKILL.md` for the commands.",
                (true, false) => " Read `/VFS.md` for what each folder holds.",
                (false, true) => " Read `/SKILL.md` for the commands.",
                _ => "",
            };
        }

        var mounts = shell.Mounts.OrderBy(m => m.Path, StringComparer.Ordinal).ToList();
        const string More = " {0} more folders from outside; run `mount` to list them.";
        for (int i = 0; i < mounts.Count; i++)
        {
            var line = MountSentence(mounts[i]);
            bool last = i == mounts.Count - 1;
            int reserve = pointer.Length + (last ? 0 : More.Length + 4);
            if (sb.Length + line.Length + reserve > MaxAdditions)
            {
                sb.Append(string.Format(CultureInfo.InvariantCulture, More, mounts.Count - i));
                break;
            }

            sb.Append(line);
        }

        return sb.Append(pointer).ToString();
    }

    private static string MountSentence(MountInfo m)
    {
        static string Code(string s) => AgentVfsExtensions.Clean(s, 4096, cell: false).Replace('`', '\''); // Host-chosen; the total cap bounds it.
        var what = Code(m.Type);
        if (m.Description is { } d && AgentVfsExtensions.Clean(d, MaxLine, cell: false) is { Length: > 0 } c)
        {
            what += ": " + c;
        }

        var path = Code(m.Path);
        return m.Mode switch
        {
            MountMode.ReadOnly => $" `{path}` is a folder from outside ({what}), read-only.",
            MountMode.Staged => $" `{path}` is a folder from outside ({what}); your changes there are reviewed before they are saved (`mount --changes`).",
            _ => $" `{path}` is a folder from outside ({what}); your changes there are saved to it after each command.",
        };
    }

    /// <summary>
    /// The tool's input schema: one required string property, <c>command</c>.
    /// </summary>
    public const string InputSchemaJson = """
        {
          "type": "object",
          "properties": {
            "command": { "type": "string", "description": "The bash command to run." }
          },
          "required": ["command"]
        }
        """;

    /// <summary>
    /// Runs the model's command and returns the text to send back as the tool result.
    /// </summary>
    /// <remarks>
    /// Calls on one shell run one at a time, in the order they arrive, together with the calls that Topwater.AI and
    /// Topwater.Agents make on it. Calls made with <see cref="Shell.RunAsync(string, CancellationToken)"/> directly are not serialized.
    /// </remarks>
    /// <param name="shell">The shell that runs the command.</param>
    /// <param name="command">The command line the model asked to run.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The command's output, formatted as a tool result.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<string> ExecuteAsync(Shell shell, string command, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => shell.RunGatedAsync(async () => (await shell.RunAsync(command, cancellationToken).ConfigureAwait(false)).ToShownText(), cancellationToken));
}
