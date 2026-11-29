// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Describes a tool by its name and a JSON Schema for its arguments, the shape that MCP and function calling use.
/// </summary>
/// <param name="Name">The tool's name.</param>
/// <param name="Description">What the tool does, or <see langword="null"/> when it has no description.</param>
/// <param name="InputSchema">The JSON Schema of the tool's arguments.</param>
public sealed record ToolSpec(string Name, string? Description, JsonElement InputSchema)
{
    /// <summary>
    /// Gets a value indicating whether each call waits for <see cref="ShellOptions.EffectApprover"/> to approve it.
    /// </summary>
    /// <remarks>
    /// The approver sees the tool's name and its arguments as JSON. A no is final for the rest of the call. Registering such a
    /// tool in a shell without an approver fails. MCP mounts set this from the tool's <c>destructiveHint</c>.
    /// </remarks>
    [Experimental("TW005")]
    public bool RequiresApproval { get; init; }
}

/// <summary>
/// Represents what a tool call returned. An error goes to standard error and makes the command exit with status 1.
/// </summary>
/// <param name="Text">The text the tool returned.</param>
/// <param name="IsError">Whether the text is an error.</param>
public sealed record ToolResult(string Text, bool IsError = false);

/// <summary>
/// Calls a tool by its original name with the arguments parsed from the command line.
/// </summary>
/// <param name="tool">The tool's original name.</param>
/// <param name="arguments">The arguments parsed from the command line.</param>
/// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
/// <returns>What the tool returned.</returns>
public delegate Task<ToolResult> ToolInvoker(string tool, JsonObject arguments, CancellationToken cancellationToken);

/// <summary>
/// Provides <see cref="RegisterTools"/>, which gives the agent a set of tools as one program.
/// </summary>
public static class ToolCommandExtensions
{
    /// <summary>
    /// Exposes a set of tools described by schemas as one program with a subcommand per tool.
    /// </summary>
    /// <remarks>
    /// <c>program</c> lists the tools, <c>program TOOL --help</c> documents one, and <c>program TOOL --some-arg value</c> calls it.
    /// The options come from the tool's JSON Schema.
    /// </remarks>
    /// <param name="shell">The shell to register the program in.</param>
    /// <param name="program">The program's name.</param>
    /// <param name="tools">The tools the program offers.</param>
    /// <param name="invoke">The callback that calls a tool.</param>
    /// <param name="description">The program's summary, or <see langword="null"/> for one that counts the tools.</param>
    /// <returns>The same <paramref name="shell"/>, so calls can be chained.</returns>
    /// <exception cref="ArgumentException">
    /// A tool has <see cref="ToolSpec.RequiresApproval"/> set and <see cref="ShellOptions.EffectApprover"/> is not set.
    /// </exception>
    public static Shell RegisterTools(this Shell shell, string program, IEnumerable<ToolSpec> tools, ToolInvoker invoke, string? description = null)
    {
        var list = tools.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        if (shell.Options.EffectApprover is null && list.Where(t => t.RequiresApproval).Select(t => t.Name).ToList() is { Count: > 0 } needing)
        {
            throw new ArgumentException($"These tools require approval but ShellOptions.EffectApprover is not set: {string.Join(", ", needing)}.", nameof(tools));
        }

        var group = new ToolGroup(program, description, list, invoke);
        return shell.Register(program, group.RunAsync, description ?? $"{list.Count} tools; run `{program} --help`", $"{program} TOOL [--option value]...");
    }
}

internal sealed class ToolGroup(string program, string? description, List<ToolSpec> tools, ToolInvoker invoke)
{
    /// <summary>
    /// One parameter of a tool, read from its JSON Schema.
    /// </summary>
    /// <param name="Schema">The property as declared, with its description and default.</param>
    /// <param name="Shape">The same property after following $ref and unwrapping Optional[T], with its type, items and enum.</param>
    private sealed record Param(string Name, string Flag, string Type, string? ItemType, bool Required, JsonElement Schema, JsonElement Shape);

    private sealed class HelpRequested : Exception;

    private static bool Prop(JsonElement e, string name, out JsonElement value)
    {
        value = default;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out value);
    }

    private static string Kebab(string s) => s.Replace('_', '-').Replace('.', '-').Replace('/', '-').Replace(' ', '-');
    private static string FirstLine(string? s) => (s ?? "").Trim().Split('\n')[0].Trim();

    public async Task<int> RunAsync(CommandContext ctx)
    {
        var args = ctx.Args;
        if (args.Count == 0 || args[0] is "--help" or "-h" or "help")
        {
            ctx.Stdout.Write(this.GroupHelp());
            return 0;
        }
        var tool = tools.FirstOrDefault(t => t.Name == args[0]) ?? tools.FirstOrDefault(t => Kebab(t.Name) == Kebab(args[0]));
        if (tool is null)
        {
            ctx.Stderr.WriteLine($"{program}: unknown tool '{args[0]}'. Run `{program} --help` to list tools.");
            return 2;
        }
        var parameters = Params(tool);
        JsonObject call;
        try { call = this.Parse(tool, parameters, args.Skip(1).ToList(), ctx); }
        catch (HelpRequested)
        {
            ctx.Stdout.Write(this.ToolHelp(tool, parameters));
            return 0;
        }
        catch (FormatException e)
        {
            ctx.Stderr.WriteLine($"{program} {Kebab(tool.Name)}: {e.Message}");
            ctx.Stderr.WriteLine($"Try `{program} {Kebab(tool.Name)} --help`.");
            return 2;
        }

        if (tool.RequiresApproval)
        {
            var arguments = Encoding.UTF8.GetBytes(call.ToJsonString());
            var decision = await ctx.Shell.Effects.AskAsync(EffectGate.Request(EffectKind.Tool, program, "call", tool.Name, arguments, ctx), ctx.CancellationToken).ConfigureAwait(false);
            if (!decision.Approved)
            {
                ctx.Stderr.WriteLine($"{program} {Kebab(tool.Name)}: " + EffectGate.Refused("this call", decision.Reason));
                return 1;
            }
        }

        var result = await invoke(tool.Name, call, ctx.CancellationToken).ConfigureAwait(false);
        var text = result.Text.Length == 0 || result.Text.EndsWith('\n') ? result.Text : result.Text + "\n";
        if (!result.IsError) { ctx.Stdout.Write(text); return 0; }
        ctx.Stderr.Write(text.Length == 0 ? $"{program} {Kebab(tool.Name)}: the tool reported an error\n" : text);
        return 1;
    }

    private string GroupHelp()
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(description))
        {
            sb.Append(description.Trim()).Append("\n\n");
        }

        sb.Append($"Usage: {program} TOOL [--option value]...\n       {program} TOOL --help\n\nTools:\n");
        int width = tools.Count == 0 ? 0 : Math.Min(32, tools.Max(t => Kebab(t.Name).Length));
        foreach (var t in tools)
        {
            sb.Append("  ").Append(Kebab(t.Name).PadRight(width)).Append("  ").Append(FirstLine(t.Description)).Append('\n');
        }

        return sb.ToString();
    }

    private static List<Param> Params(ToolSpec tool)
    {
        var result = new List<Param>();
        if (tool.InputSchema.ValueKind != JsonValueKind.Object || !tool.InputSchema.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        var required = tool.InputSchema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array
            ? req.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()).ToHashSet() : [];
        foreach (var p in props.EnumerateObject())
        {
            var shape = Resolve(p.Value, tool.InputSchema);
            string type = TypeOf(shape);
            string? item = type == "array" && Prop(shape, "items", out var items) ? TypeOf(Resolve(items, tool.InputSchema)) : null;
            result.Add(new Param(p.Name, "--" + Kebab(p.Name), type, item, required.Contains(p.Name), p.Value, shape));
        }
        return result;
    }

    /// <summary>
    /// Follows a local $ref and unwraps "T or null" (how Pydantic writes Optional[T]) to the schema of T.
    /// </summary>
    private static JsonElement Resolve(JsonElement schema, JsonElement root, int depth = 0)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > 8)
        {
            return schema;
        }

        if (Prop(schema, "$ref", out var r) && r.ValueKind == JsonValueKind.String && r.GetString()!.StartsWith("#/"))
        {
            var target = root;
            foreach (var segment in r.GetString()![2..].Split('/'))
            {
                if (!Prop(target, segment.Replace("~1", "/").Replace("~0", "~"), out target))
                {
                    return schema;
                }
            }

            return Resolve(target, root, depth + 1);
        }
        foreach (var key in new[] { "anyOf", "oneOf" })
        {
            if (Prop(schema, key, out var options) && options.ValueKind == JsonValueKind.Array)
            {
                var real = options.EnumerateArray().Select(o => Resolve(o, root, depth + 1)).Where(o => TypeOf(o) != "null").ToList();
                if (real.Count == 1)
                {
                    return real[0];
                }
            }
        }

        return schema;
    }

    /// <summary>
    /// Gets the JSON Schema type of a resolved property, or "" when it is not stated or is a union of several types.
    /// </summary>
    private static string TypeOf(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        if (schema.TryGetProperty("type", out var t))
        {
            if (t.ValueKind == JsonValueKind.String)
            {
                return t.GetString()!;
            }

            if (t.ValueKind == JsonValueKind.Array)
            {
                // ["string","null"] is a string. ["integer","string"] accepts either, so the value is not type-checked here.
                var real = t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => x != "null").Distinct().ToList();
                return real.Count == 1 ? real[0] : "";
            }
        }
        return schema.TryGetProperty("enum", out var e) && e.ValueKind == JsonValueKind.Array && e.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String) ? "string" : "";
    }

    private string ToolHelp(ToolSpec tool, List<Param> parameters)
    {
        var sb = new StringBuilder();
        var usage = string.Join(" ", parameters.Where(p => p.Required).Select(p => p.Type == "boolean" ? p.Flag : $"{p.Flag} {Placeholder(p)}"));
        sb.Append($"Usage: {program} {Kebab(tool.Name)}{(usage.Length > 0 ? " " + usage : "")}{(parameters.Any(p => !p.Required) ? " [options]" : "")}\n");
        if (!string.IsNullOrWhiteSpace(tool.Description))
        {
            sb.Append('\n').Append(tool.Description.Trim()).Append('\n');
        }

        if (parameters.Count > 0)
        {
            sb.Append("\nOptions:\n");
            var left = parameters.Select(p => p.Type == "boolean" ? p.Flag : $"{p.Flag} {Placeholder(p)}").ToList();
            int width = Math.Min(34, left.Max(l => l.Length));
            for (int i = 0; i < parameters.Count; i++)
            {
                var p = parameters[i];
                var notes = new List<string>();
                if ((Prop(p.Schema, "description", out var d) || Prop(p.Shape, "description", out d)) && d.ValueKind == JsonValueKind.String)
                {
                    notes.Add(d.GetString()!.Trim().ReplaceLineEndings(" "));
                }

                if (p.Required)
                {
                    notes.Add("(required)");
                }

                if (p.Type == "array")
                {
                    notes.Add("(repeatable)");
                }

                if (Prop(p.Shape, "enum", out var e) && e.ValueKind == JsonValueKind.Array)
                {
                    notes.Add("(one of: " + string.Join(", ", e.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.GetRawText())) + ")");
                }

                if (Prop(p.Schema, "default", out var def))
                {
                    notes.Add($"(default: {(def.ValueKind == JsonValueKind.String ? def.GetString() : def.GetRawText())})");
                }

                sb.Append("  ").Append(left[i].PadRight(width)).Append("  ").Append(string.Join(" ", notes)).Append('\n');
            }
        }
        sb.Append("\n  --json JSON".PadRight(37)).Append("pass all arguments as one JSON object ('-' reads it from stdin)\n");
        return sb.ToString();
    }

    private static string Placeholder(Param p) => (p.Type == "array" ? p.ItemType : p.Type) switch
    {
        "integer" => "INT",
        "number" => "NUM",
        "object" => "JSON",
        "string" => "TEXT",
        "boolean" => "BOOL",
        _ => "VALUE",
    };

    private JsonObject Parse(ToolSpec tool, List<Param> parameters, List<string> args, CommandContext ctx)
    {
        // --json gives the base object and named options override it, whichever comes first on the command line.
        JsonObject call = new(), fromJson = new();
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            // Help is recognized only in option position, so `--title -h` passes "-h" as the title.
            if (arg is "--help" or "-h" && !parameters.Any(x => x.Flag == "--help"))
            {
                throw new HelpRequested();
            }

            if (!arg.StartsWith("--") || arg.Length == 2)
            {
                throw new FormatException($"unexpected argument '{arg}'; arguments are passed as --name value");
            }

            string flag = arg, inline = "";
            bool hasInline = false;
            int eq = arg.IndexOf('=');
            if (eq > 0) { flag = arg[..eq]; inline = arg[(eq + 1)..]; hasInline = true; }

            string Next() => hasInline ? inline : ++i < args.Count ? args[i] : throw new FormatException($"option {flag} needs a value");

            if (flag == "--json" && !parameters.Any(x => x.Flag == "--json"))
            {
                string raw = Next();
                if (raw == "-")
                {
                    raw = ctx.StdinText;
                }

                JsonNode? node;
                try { node = JsonNode.Parse(raw); } catch (JsonException e) { throw new FormatException($"--json is not valid JSON: {e.Message}"); }
                if (node is not JsonObject obj)
                {
                    throw new FormatException("--json must be a JSON object");
                }

                foreach (var kv in obj.ToList()) { obj.Remove(kv.Key); fromJson[kv.Key] = kv.Value; }
                continue;
            }

            var p = parameters.FirstOrDefault(x => x.Flag == flag || "--" + x.Name == flag);
            bool negated = false;
            if (p is null && flag.StartsWith("--no-") && parameters.FirstOrDefault(x => x.Type == "boolean" && x.Flag == "--" + flag[5..]) is { } neg)
            { p = neg; negated = true; }
            if (p is null)
            {
                var known = parameters.Count == 0 ? "this tool takes no options" : "options are " + string.Join(", ", parameters.Select(x => x.Flag));
                throw new FormatException($"unknown option {flag}; {known}");
            }

            if (p.Type == "boolean")
            {
                bool value = !negated;
                // A following true or false is taken as the value, so `--flag false` works as well as `--no-flag`.
                if (hasInline)
                {
                    value = ParseBool(inline, flag) ^ negated;
                }
                else if (!negated && i + 1 < args.Count && args[i + 1] is "true" or "false")
                {
                    value = args[++i] == "true";
                }

                call[p.Name] = value;
            }
            else if (p.Type == "array")
            {
                string raw = Next();
                var array = call[p.Name] as JsonArray ?? [];
                if (raw.TrimStart().StartsWith('[') && TryJson(raw) is JsonArray whole)
                {
                    foreach (var item in whole.ToList()) { whole.Remove(item); array.Add(item); }
                }
                else
                {
                    array.Add(Convert(raw, p.ItemType ?? "", flag));
                }

                call[p.Name] = array;
            }
            else
            {
                call[p.Name] = Convert(Next(), p.Type, flag);
            }
        }

        foreach (var kv in call.ToList()) { call.Remove(kv.Key); fromJson[kv.Key] = kv.Value; }
        call = fromJson;
        var missing = parameters.Where(p => p.Required && !call.ContainsKey(p.Name)).Select(p => p.Flag).ToList();
        if (missing.Count > 0)
        {
            throw new FormatException("missing required option" + (missing.Count > 1 ? "s " : " ") + string.Join(", ", missing));
        }

        return call;
    }

    private static bool ParseBool(string s, string flag) => s.ToLowerInvariant() switch
    {
        "true" or "1" or "yes" => true,
        "false" or "0" or "no" => false,
        _ => throw new FormatException($"option {flag} expects true or false, got '{s}'"),
    };

    private static JsonNode? TryJson(string raw)
    {
        try { return JsonNode.Parse(raw); } catch (JsonException) { return null; }
    }

    private static JsonNode? Convert(string raw, string type, string flag)
    {
        switch (type)
        {
            case "string": return raw;
            case "integer":
                return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l) ? l
                    : throw new FormatException($"option {flag} expects a whole number, got '{raw}'");
            case "number":
                return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) ? d
                    : throw new FormatException($"option {flag} expects a number, got '{raw}'");
            case "boolean": return ParseBool(raw, flag);
            case "object":
                return TryJson(raw) is JsonObject o ? o : throw new FormatException($"option {flag} expects a JSON object, got '{raw}'");
            default:
                // With no declared type, a value that looks like JSON (numbers, true, objects, arrays) is JSON; anything else is text.
                return raw.Length > 0 && (char.IsDigit(raw[0]) || raw[0] is '{' or '[' or '-' or '"' || raw is "true" or "false" or "null") && TryJsonValue(raw, out var node) ? node : raw;
        }
    }

    private static bool TryJsonValue(string raw, out JsonNode? node)
    {
        try { node = JsonNode.Parse(raw); return true; } catch (JsonException) { node = null; return false; }
    }
}
