// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Topwater.Tests;

/// <summary>
/// Drift checks against spec/commands/*.json (read here directly, so a stale generated table fails too): the built-ins
/// are exactly the spec's, and their help listing, --help, --version, options and usage errors come from it.
/// The Python and TypeScript ports run the same checks (test_command_spec.py, command-spec.test.ts).
/// </summary>
public class CommandSpecTests
{
    private static readonly string s_dir = Path.Combine(AppContext.BaseDirectory, "spec");

    private static readonly Dictionary<string, JsonElement> s_all = Directory.GetFiles(Path.Combine(s_dir, "commands"), "*.json")
        .Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement)
        .Where(c => !c.TryGetProperty("ports", out var p) || p.EnumerateArray().Any(x => x.GetString() == "cs"))
        .ToDictionary(c => c.GetProperty("name").GetString()!);

    // What every shell has; the rest exist once the host turns them on (enabledBy: python3's RegisterPython).
    private static readonly Dictionary<string, JsonElement> s_spec = s_all.Where(c => !c.Value.TryGetProperty("enabledBy", out _)).ToDictionary();

    private static readonly JsonElement s_defaults = JsonDocument.Parse(File.ReadAllText(Path.Combine(s_dir, "shell.json"))).RootElement.GetProperty("defaults");

    public static IEnumerable<object[]> Names() => s_spec.Keys.Order(StringComparer.Ordinal).Select(n => new object[] { n });

    private static string? Str(JsonElement c, string key) => c.TryGetProperty(key, out var v) ? v.GetString() : null;
    private static bool Bool(JsonElement c, string key, bool fallback) => c.TryGetProperty(key, out var v) ? v.GetBoolean() : fallback;
    private static string Lines(JsonElement a, string name, string summary) =>
        string.Concat(a.EnumerateArray().Select(l => l.GetString()!.Replace("{name}", name).Replace("{summary}", summary) + "\n"));
    private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";

    private static string TryHelp(JsonElement c)
    {
        var shown = Str(c, "reportsAs") ?? Str(c, "name")!;
        return Lines(c.TryGetProperty("tryHelp", out var t) ? t : s_defaults.GetProperty("tryHelp"), shown, "");
    }

    private static IEnumerable<(string Arg, bool Valued)> Options(JsonElement c)
    {
        if (!c.TryGetProperty("options", out var opts))
        {
            yield break;
        }

        foreach (var o in opts.EnumerateArray())
        {
            if (o.TryGetProperty("ports", out var p) && !p.EnumerateArray().Any(x => x.GetString() == "cs"))
            {
                continue;
            }

            bool valued = o.TryGetProperty("arg", out _);
            if (Str(o, "short") is { } s)
            {
                yield return ("-" + s, valued);
            }

            if (o.TryGetProperty("long", out var longs))
            {
                foreach (var l in longs.EnumerateArray())
                {
                    yield return ("--" + l.GetString(), valued);
                }
            }
        }
    }

    [Fact]
    public void BuiltinsAreExactlyTheSpecCommands()
    {
        var registered = new Shell().Commands.Keys.ToHashSet();
        Assert.Empty(s_spec.Keys.Where(n => !registered.Contains(n)));   // In the spec, but not registered.
        Assert.Empty(registered.Where(n => !s_spec.ContainsKey(n)));     // Registered, but not in the spec: add it, or mark the port missing.
    }

    /// <summary>
    /// A shell with an opt-in command turned on by its spec's enabledBy call.
    /// </summary>
    private static Shell Enabled(string enabledBy) => enabledBy switch
    {
        "RegisterPython" => Python.PythonShellExtensions.RegisterPython(new Shell()),
        "AddSqlite" => new Shell().AddSqlite(),
        _ => throw new InvalidOperationException($"add {enabledBy} to Enabled"),
    };

    [Fact]
    public async Task OptInCommandsExistOnlyOnceEnabledAsync()
    {
        var optIn = s_all.Keys.Where(n => !s_spec.ContainsKey(n)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["python3", "sqlite3"], optIn); // a new one needs its enabling call in Enabled
        foreach (var name in optIn)
        {
            var spec = s_all[name];
            Assert.DoesNotContain(name, new Shell().Commands.Keys);
            var cmd = Enabled(Str(spec, "enabledBy")!).Commands[name];
            Assert.Equal(Str(spec, "summary"), cmd.Description);
            Assert.Equal(Lines(spec.GetProperty("help"), name, Str(spec, "summary")!), cmd.Usage);
        }

        var sh = Enabled("RegisterPython");
        var c = s_all["python3"];
        var help = Lines(c.GetProperty("help"), "python3", Str(c, "summary")!);
        Assert.Equal(Str(c, "summary"), sh.Commands["python3"].Description);
        Assert.Equal(help, (await sh.RunAsync("python3 --help")).Stdout);
        Assert.Equal(Str(c, "version") + "\n", (await sh.RunAsync("python3 --version")).Stdout);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task HelpAndVersionComeFromTheSpecAsync(string name)
    {
        var c = s_spec[name];
        var cmd = new Shell().Commands[name];
        var summary = Str(c, "summary")!;
        var help = c.TryGetProperty("help", out var h) ? Lines(h, name, summary) : null;
        Assert.Equal(summary, cmd.Description);
        Assert.Equal(help, cmd.Usage);
        if (!Bool(c, "standardOptions", true))
        {
            return;
        }

        var sh = new Shell();
        var r = await sh.RunAsync($"{Q(name)} --help");
        Assert.Equal(help ?? Lines(s_defaults.GetProperty("help"), name, summary), r.Stdout);
        r = await sh.RunAsync($"{Q(name)} --version");
        Assert.Equal((Str(c, "version") ?? Str(s_defaults, "version")!.Replace("{name}", name)) + "\n", r.Stdout);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task OptionsAndUsageErrorsComeFromTheSpecAsync(string name)
    {
        var c = s_spec[name];
        if (Str(c, "parser") != "args")
        {
            return;
        }

        foreach (var (arg, valued) in Options(c))
        {
            var r = await new Shell().RunAsync($"cd /tmp && {Q(name)} {arg}{(valued ? " 1" : "")} </dev/null");
            Assert.DoesNotContain("invalid option", r.Stderr);
            Assert.DoesNotContain("unrecognized option", r.Stderr);
        }
        var bad = await new Shell().RunAsync($"{Q(name)} --no-such-option </dev/null");
        if (Bool(c, "shellBuiltin", false)) { Assert.Contains("unrecognized option '--no-such-option'", bad.Stderr); return; }
        Assert.Equal($"{Str(c, "reportsAs") ?? name}: unrecognized option '--no-such-option'\n{TryHelp(c)}", bad.Stderr);
        Assert.Equal(c.TryGetProperty("usageExitCode", out var code) ? code.GetInt32() : 1, bad.ExitCode);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task OptionsOutsideTheSpecAreRejectedAsync(string name)
    {
        var c = s_spec[name];
        if (Str(c, "parser") != "args")
        {
            return;
        }

        var accepted = Options(c).Select(o => o.Arg).ToHashSet();
        var candidates = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ".Select(ch => "-" + ch).ToHashSet();
        foreach (var o in c.GetProperty("options").EnumerateArray())   // Includes the ones listed for other ports only.
        {
            if (Str(o, "short") is { } s)
            {
                candidates.Add("-" + s);
            }

            if (o.TryGetProperty("long", out var longs))
            {
                foreach (var l in longs.EnumerateArray())
                {
                    candidates.Add("--" + l.GetString());
                }
            }
        }
        var sh = new Shell();
        foreach (var arg in candidates.Where(a => !accepted.Contains(a)).Order(StringComparer.Ordinal))
        {
            var r = await sh.RunAsync($"cd /tmp && {Q(name)} {arg} </dev/null");
            Assert.True(r.Stderr.Contains("invalid option") || r.Stderr.Contains("unrecognized option"), $"{name} {arg}: {r.Stderr}");
        }
    }

    public static IEnumerable<object[]> Subcommands() =>
        s_spec.Values.Where(c => c.TryGetProperty("subcommands", out _))
            .SelectMany(c => c.GetProperty("subcommands").EnumerateObject()
                .Where(s => !s.Value.TryGetProperty("ports", out var p) || p.EnumerateArray().Any(x => x.GetString() == "cs"))
                .Select(s => new object[] { c.GetProperty("name").GetString()!, s.Name }))
            .OrderBy(x => (string)x[0], StringComparer.Ordinal).ThenBy(x => (string)x[1], StringComparer.Ordinal);

    /// <summary>
    /// The generated table's entry for a subcommand (internal to the library, so read by reflection).
    /// </summary>
    private static (string Summary, string Help) Table(string name, string sub)
    {
        var spec = typeof(Shell).Assembly.GetType("Topwater.CommandSpec")!;
        var commands = (System.Collections.IDictionary)spec.GetField("Commands", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var entry = commands[name]!;
        var subs = (System.Collections.IDictionary)entry.GetType().GetProperty("Subcommands")!.GetValue(entry)!;
        var s = subs[sub]!;
        return ((string)s.GetType().GetProperty("Summary")!.GetValue(s)!, (string)s.GetType().GetProperty("Help")!.GetValue(s)!);
    }

    [Theory]
    [MemberData(nameof(Subcommands))]
    public async Task SubcommandsComeFromTheSpecAsync(string name, string sub)
    {
        var s = s_spec[name].GetProperty("subcommands").GetProperty(sub);
        var (summary, help) = Table(name, sub);
        Assert.Equal(Str(s, "summary"), summary);
        var sh = new Shell();
        Assert.Equal(help, (await sh.RunAsync($"{Q(name)} help {sub}")).Stdout);
        Assert.Equal(help, (await sh.RunAsync($"{Q(name)} {sub} --help")).Stdout);
        if (Bool(s, "unsupported", false))
        {
            var u = await sh.RunAsync($"{Q(name)} {sub}");
            Assert.Equal(128, u.ExitCode);
            Assert.StartsWith("fatal: ", u.Stderr);
            return;
        }
        foreach (var (arg, valued) in Options(s))
        {
            var r = await new Shell().RunAsync($"cd /tmp && {Q(name)} init -q r && cd r && {Q(name)} {sub} {arg}{(valued ? " 1" : "")} </dev/null");
            Assert.False(r.Stderr.Contains("unknown option") || r.Stderr.Contains("unknown switch"), $"{sub} {arg}: {r.Stderr}");
        }
        if (sub is "help" or "version" or "rev-parse" or "stash")
        {
            return;  // These read their own arguments.
        }

        var bad = await new Shell().RunAsync($"cd /tmp && {Q(name)} init -q r && cd r && {Q(name)} {sub} --no-such-option </dev/null");
        Assert.Equal($"error: unknown option `no-such-option'\n{help}", bad.Stderr);
        Assert.Equal(129, bad.ExitCode);
    }
}
