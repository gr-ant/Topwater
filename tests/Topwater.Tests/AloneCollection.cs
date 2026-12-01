// Copyright (c) Grant Miller. Licensed under the MIT License.

namespace Topwater.Tests;

/// <summary>
/// The one collection for tests that need the process to themselves: they read a process-wide counter
/// (<c>GC.GetTotalMemory</c>, <c>GC.GetTotalAllocatedBytes</c>, SQLite's memory counter) and other tests running in parallel would add to it. A
/// test class opts in with <c>[Collection(AloneCollection.Name)]</c>; <c>NonParallelCollectionTests</c> in Topwater.Tests
/// fails when a class reads such a counter without it.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AloneCollection
{
    /// <summary>
    /// The collection's name.
    /// </summary>
    public const string Name = "Alone";
}
