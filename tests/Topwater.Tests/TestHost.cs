// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater.Tests;

internal static class TestHost
{
    /// <summary>
    /// Runs <paramref name="run"/> on the thread pool and times it there.
    /// </summary>
    /// <remarks>
    /// xunit resumes an awaiting test on its own few threads (one per core), which tests that block synchronously can hold for
    /// many seconds. Timed from the test, a 1 s call limit measured 14-37 s on 2 cores, though the call itself took 1.03 s.
    /// </remarks>
    internal static Task<(T Result, TimeSpan Took)> Timed<T>(Func<Task<T>> run) => Task.Run(async () =>
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await run();
        return (result, watch.Elapsed);
    });

    // Many tests block a pool thread on a synchronous Run() while xunit runs classes in parallel. On a 2-core runner the
    // pool then grows by about one thread every half second, which would delay the pool work that Timed measures. Starting
    // with enough threads makes timing tests measure Topwater, not thread-pool growth.
    [ModuleInitializer]
    internal static void RaiseThreadPoolMinimum()
    {
        ThreadPool.GetMinThreads(out var worker, out var io);
        ThreadPool.SetMinThreads(Math.Max(worker, 64), Math.Max(io, 64));
    }
}
