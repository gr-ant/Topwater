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
    internal static Task<(T Result, TimeSpan Took)> Timed<T>(Func<Task<T>> run) => WaitAsync(Task.Run(async () =>
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await run();
        return (result, watch.Elapsed);
    }), "a timed call");

    /// <summary>
    /// Gets how long a test waits for a listener, a background task or a call before it reports a hang. This guards against
    /// a hang; it is not a performance bound, so it is far above any normal run.
    /// </summary>
    internal static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Awaits <paramref name="task"/> for at most <paramref name="timeout"/> (<see cref="HangGuard"/> by default) and says
    /// what it was waiting for when that passes. Every await of a listener or background task in a test goes through this.
    /// </summary>
    internal static async Task<T> WaitAsync<T>(Task<T> task, string what, TimeSpan? timeout = null)
    {
        try
        {
            return await task.WaitAsync(timeout ?? HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"timed out waiting for {what}");
        }
    }

    /// <summary>
    /// Awaits <paramref name="task"/> like <see cref="WaitAsync{T}(Task{T}, string, TimeSpan?)"/>, for a task with no result.
    /// </summary>
    internal static async Task WaitAsync(Task task, string what, TimeSpan? timeout = null)
    {
        try
        {
            await task.WaitAsync(timeout ?? HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"timed out waiting for {what}");
        }
    }

    /// <summary>
    /// Polls <paramref name="condition"/> until it holds, for a wait whose end is an event (not a duration). Use it instead of
    /// a fixed <see cref="Task.Delay(int)"/> when the test needs something to have happened.
    /// </summary>
    internal static async Task UntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? HangGuard);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"timed out waiting for {what}");
            }

            await Task.Delay(10);
        }
    }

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
