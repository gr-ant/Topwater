// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Topwater.Tests;

/// <summary>
/// Keeps the tests that read a process-wide memory counter out of parallel runs.
/// </summary>
public sealed class NonParallelCollectionTests
{
    private static readonly Regex s_counter = new(@"GC\.(GetTotalMemory|GetTotalAllocatedBytes)\(", RegexOptions.Compiled);
    private static readonly Regex s_class = new(@"^(public |internal )?(sealed |static |abstract )*(partial )?class \w+", RegexOptions.Compiled);

    // The browser project has one collection, shared by all its classes, which does not run in parallel.
    private static readonly string[] s_allowed = ["[Collection(AloneCollection.Name)]", "[Collection(\"browser\")]"];

    /// <summary>
    /// Verifies that every test class that calls GC.GetTotalMemory or GC.GetTotalAllocatedBytes is in the non-parallel
    /// collection: other tests allocating at the same time would change what it measures.
    /// </summary>
    [Fact]
    public void ClassesReadingProcessWideMemoryCountersRunAlone()
    {
        var tests = Path.GetDirectoryName(Path.GetDirectoryName(SourceFile()))!;
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) || file.EndsWith("NonParallelCollectionTests.cs", StringComparison.Ordinal))
            {
                continue;
            }

            var lines = File.ReadAllLines(file);
            string? current = null;
            bool alone = false;
            for (int i = 0; i < lines.Length; i++)
            {
                if (s_class.IsMatch(lines[i]))
                {
                    current = lines[i];
                    alone = false;
                    for (int j = i - 1; j >= 0 && (lines[j].StartsWith('[')); j--)
                    {
                        alone |= Array.Exists(s_allowed, a => lines[j].Contains(a, StringComparison.Ordinal));
                    }
                }
                else if (s_counter.IsMatch(lines[i]) && !lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal) && !alone)
                {
                    offenders.Add($"{Path.GetRelativePath(tests, file)}:{i + 1} in {current ?? "(no class)"}");
                }
            }
        }

        Assert.True(offenders.Count == 0, "Put these classes in [Collection(AloneCollection.Name)]:\n" + string.Join("\n", offenders));
    }

    private static string SourceFile([CallerFilePath] string path = "") => path;
}
