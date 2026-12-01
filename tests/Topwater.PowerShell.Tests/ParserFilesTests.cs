// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// Checks which of PowerShell's files the parser needs: it parses a script with type names (which load PowerShell's
/// type table) in a load context that sees only this OS's list (parser-files/ in the output, from the project file) and
/// .NET itself. A parser update that needs more fails here rather than in a host that trimmed its output.
/// </summary>
public class ParserFilesTests
{
    private const string Script = "param([switch]$s, [int]$n) [pscustomobject]@{ a = [math]::Round(1.5) }; [xml]'<a/>'; $x -as [string]";

    private static string FilesDir => Path.Combine(AppContext.BaseDirectory, "parser-files", OperatingSystem.IsWindows() ? "win" : "unix");

    /// <summary>
    /// Loads assemblies from one folder, and from the .NET shared framework; anything else fails as it would for a
    /// host that left the file out.
    /// </summary>
    private sealed class ParserContext(string dir, string? leaveOut) : AssemblyLoadContext("pwsh-parser", isCollectible: true)
    {
        private static readonly string s_framework = RuntimeEnvironment.GetRuntimeDirectory();

        protected override Assembly? Load(AssemblyName name)
        {
            var file = Directory.GetFiles(dir, "*.dll").FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), name.Name, StringComparison.OrdinalIgnoreCase));
            if (file != null && !string.Equals(name.Name, leaveOut, StringComparison.OrdinalIgnoreCase))
            {
                return this.LoadFromAssemblyPath(file);
            }

            if (File.Exists(Path.Combine(s_framework, name.Name + ".dll")))
            {
                return null; // The shared framework, from the default context.
            }

            throw new FileNotFoundException($"{name.Name} is not among the files the parser is expected to need.");
        }
    }

    private static Exception? Parse(string? leaveOut)
    {
        var context = new ParserContext(FilesDir, leaveOut);
        try
        {
            var sma = context.LoadFromAssemblyName(new AssemblyName("System.Management.Automation"));
            var parser = sma.GetType("System.Management.Automation.Language.Parser", throwOnError: true)!;
            var parse = parser.GetMethod("ParseInput", [typeof(string), typeof(string), sma.GetType("System.Management.Automation.Language.Token[]&")!, sma.GetType("System.Management.Automation.Language.ParseError[]&")!])!;
            var args = new object?[] { Script, null, null, null };
            parse.Invoke(null, args);
            return ((Array)args[3]!).Length == 0 ? null : new InvalidOperationException("parse errors");
        }
        catch (Exception e)
        {
            return e;
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void TheListedFilesAreEnoughForTheParser()
    {
        Assert.True(Directory.Exists(FilesDir), $"{FilesDir} is missing: the test project's ParserFile list wasn't copied.");
        Assert.Contains("System.Management.Automation.dll", Directory.GetFiles(FilesDir).Select(Path.GetFileName));
        Assert.Null(Parse(leaveOut: null));
    }

    [Fact]
    public void TheCheckNoticesAMissingFile()
    {
        // Without Microsoft.Management.Infrastructure the type table can't be built, so the check above would fail.
        var e = Parse(leaveOut: "Microsoft.Management.Infrastructure");
        Assert.NotNull(e);
        Assert.Contains("Microsoft.Management.Infrastructure", e.ToString(), StringComparison.Ordinal);
    }
}
