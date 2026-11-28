// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Text.RegularExpressions;

namespace Topwater;

/// <summary>
/// Looks up entries in the generated command tables (Generated/CommandSpec.g.cs, built from spec/; see spec/README.md).
/// </summary>
internal static partial class CommandSpec
{
    private static readonly Regex s_placeholder = new(@"\{([A-Za-z]\w*)(?::([\w-]+))?\}");

    /// <summary>
    /// Gets the spec entry for a built-in command.
    /// </summary>
    /// <param name="name">The command's name.</param>
    /// <returns>The command's entry in the generated table.</returns>
    internal static Entry Of(string name) => Commands[name];

    /// <summary>
    /// Fills the placeholders in a message template.
    /// </summary>
    /// <remarks>
    /// <c>{x}</c> is replaced with the value as given, <c>{x:shell}</c> and <c>{x:shell-always}</c> with the value
    /// shell-quoted, and <c>{x:locale}</c> with the value in ‘curly quotes’. A placeholder with no matching value is left as it is.
    /// </remarks>
    /// <param name="template">The template to fill.</param>
    /// <param name="values">The named values for the placeholders.</param>
    /// <returns>The filled-in text.</returns>
    internal static string Format(string template, params (string Name, string Value)[] values) =>
        s_placeholder.Replace(template, m =>
        {
            var v = Array.Find(values, x => x.Name == m.Groups[1].Value).Value;
            if (v is null)
            {
                return m.Value;
            }

            return m.Groups[2].Value switch
            {
                "shell" => Builtins.Quote(v),
                "shell-always" => Builtins.QuoteAlways(v),
                "locale" => Builtins.QuoteL(v),
                _ => v,
            };
        });

    /// <summary>
    /// Gets the command's message <paramref name="key"/>, or the shared default when the command has none, filled in.
    /// </summary>
    /// <param name="command">The command's name.</param>
    /// <param name="key">The message key.</param>
    /// <param name="values">The named values for the placeholders.</param>
    /// <returns>The filled-in message.</returns>
    internal static string Message(string command, string key, params (string Name, string Value)[] values) =>
        Format(Commands.TryGetValue(command, out var e) && e.Messages.TryGetValue(key, out var t) ? t : DefaultMessages[key], values);

    /// <summary>
    /// Gets a subcommand's message <paramref name="key"/>, falling back to the command's and then to the shared default,
    /// filled in.
    /// </summary>
    /// <param name="command">The command's name.</param>
    /// <param name="sub">The subcommand's name.</param>
    /// <param name="key">The message key.</param>
    /// <param name="values">The named values for the placeholders.</param>
    /// <returns>The filled-in message.</returns>
    internal static string SubMessage(string command, string sub, string key, params (string Name, string Value)[] values) =>
        Commands[command].Subcommands is { } subs && subs.TryGetValue(sub, out var s) && s.Messages.TryGetValue(key, out var t)
            ? Format(t, values) : Message(command, key, values);
}
