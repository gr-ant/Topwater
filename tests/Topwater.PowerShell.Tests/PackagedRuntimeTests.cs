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
/// Checks that the PowerShell files Topwater.PowerShell packs for this OS are all the parser needs: it parses a script
/// with type names (which load PowerShell's type table) in a load context that sees only those files and .NET itself.
/// The files come from the same list the package is made from (pwsh-runtime/ in the output, from the project file).
/// </summary>
public class PackagedRuntimeTests
{
    private const string Script = "param([switch]$s, [int]$n) [pscustomobject]@{ a = [math]::Round(1.5) }; [xml]'<a/>'; $x -as [string]";

    private static string PackedDir => Path.Combine(AppContext.BaseDirectory, "pwsh-runtime", OperatingSystem.IsWindows() ? "win" : "unix");

    /// <summary>
    /// Loads assemblies from one folder, and from the .NET shared framework; anything else fails as it would for a
    /// consumer whose package lacks the file.
    /// </summary>
    private sealed class PackedContext(string dir, string? leaveOut) : AssemblyLoadContext("packed-pwsh", isCollectible: true)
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

            throw new FileNotFoundException($"{name.Name} is not among the files the package carries.");
        }
    }

    private static Exception? Parse(string? leaveOut)
    {
        var context = new PackedContext(PackedDir, leaveOut);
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
    public void ThePackedFilesAreEnoughForTheParser()
    {
        Assert.True(Directory.Exists(PackedDir), $"{PackedDir} is missing: the project file's PowerShellRuntimeFile list wasn't copied.");
        Assert.Contains("System.Management.Automation.dll", Directory.GetFiles(PackedDir).Select(Path.GetFileName));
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
