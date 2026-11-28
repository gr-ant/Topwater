// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Topwater;

/// <summary>
/// Runs the work behind the public async entry points.
/// </summary>
/// <remarks>
/// When the caller's thread has a synchronization context (WinForms, WPF, MAUI, Avalonia), the work moves to the thread pool,
/// so that a host blocking on the task does not deadlock, the interpreter does not freeze the UI, and host commands do not
/// capture the context. Without a context, the work runs as it is.
/// </remarks>
internal static class OffContext
{
    private static bool OnContext => SynchronizationContext.Current is not null || TaskScheduler.Current != TaskScheduler.Default;

    public static Task<T> Run<T>(Func<Task<T>> body) => OnContext ? Task.Run(body) : body();
    public static Task Run(Func<Task> body) => OnContext ? Task.Run(body) : body();
}
