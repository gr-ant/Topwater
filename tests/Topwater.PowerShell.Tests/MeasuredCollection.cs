// Copyright (c) Grant Miller. Licensed under the MIT License.

using Xunit;

namespace Topwater.PowerShell.Tests;

/// <summary>
/// Runs the tests that measure the process's allocations (GC.GetTotalAllocatedBytes) on their own: other tests running in
/// parallel would add to the count.
/// </summary>
[CollectionDefinition("Measured", DisableParallelization = true)]
public sealed class MeasuredCollection;
