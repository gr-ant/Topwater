// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Topwater.Replay;

/// <summary>
/// The exception that <see cref="Replay.AssertMatches"/> throws when a replay does not match its recording.
/// </summary>
/// <remarks>
/// The exception's message is the replay report.
/// </remarks>
/// <param name="report">The replay report that found the mismatch.</param>
/// <param name="message">The message, made from the replay report.</param>
public sealed class ReplayMismatchException(ReplayReport report, string message) : Exception(message)
{
    /// <summary>
    /// Gets the replay report the message was made from.
    /// </summary>
    public ReplayReport Report { get; } = report;
}

/// <summary>
/// Runs recorded sessions as regression tests.
/// </summary>
/// <remarks>
/// It works with any test framework, because a mismatch throws.
/// </remarks>
public static class Replay
{
    /// <summary>
    /// The name of the environment variable that makes <see cref="AssertMatches"/> record again instead of comparing.
    /// Set it to 1 after an intended change.
    /// </summary>
    public const string RerecordVariable = "TOPWATER_RERECORD";

    /// <summary>
    /// Replays the recording at <paramref name="path"/> on a fresh Topwater shell and throws
    /// <see cref="ReplayMismatchException"/> if any call returns something different.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A relative path is resolved against the calling source file's folder, so recordings can sit next to the tests
    /// without being copied to the output folder.
    /// </para>
    /// <para>
    /// A deterministic recording is compared exactly. Any other recording is compared with
    /// <see cref="ReplayNormalizers.Volatile"/>, unless <paramref name="options"/> says otherwise.
    /// </para>
    /// <para>
    /// When <c>TOPWATER_RERECORD=1</c> is set, the file is rewritten with what this Topwater returns instead.
    /// </para>
    /// </remarks>
    /// <param name="path">The path of the recording, absolute or relative to the calling source file.</param>
    /// <param name="configure">A callback that registers the app's commands on the shell, or <see langword="null"/>.</param>
    /// <param name="options">The replay options, or <see langword="null"/> to choose them from the recording.</param>
    /// <param name="callerFile">The path of the calling source file, filled in by the compiler.</param>
    /// <returns>A task that completes when the replay matches or the recording has been rewritten.</returns>
    /// <exception cref="ReplayMismatchException">A replayed call returned something different from the recording.</exception>
    public static Task AssertMatches(string path, Action<Shell>? configure = null, ReplayOptions? options = null, [CallerFilePath] string callerFile = "") =>
        OffContext.Run(() => AssertMatchesCoreAsync(path, configure, options, callerFile));

    private static async Task AssertMatchesCoreAsync(string path, Action<Shell>? configure, ReplayOptions? options, string callerFile)
    {
        if (!Path.IsPathRooted(path) && callerFile.Length > 0)
        {
            path = Path.Combine(Path.GetDirectoryName(callerFile)!, path);
        }

        var recording = Recording.Load(path);
        if (Environment.GetEnvironmentVariable(RerecordVariable) is "1" or "true")
        {
            var target = new ShellTarget(recording.CreateShell(configure));
            await using var targetDisposal = target.ConfigureAwait(false);
            // Write it back as a .topwater file, whatever format the old one had (Load tells the formats apart by their content).
            (await recording.RerecordAsync(target).ConfigureAwait(false)).Save(path);
            return;
        }
        options ??= new ReplayOptions { Normalize = recording.IsDeterministic ? null : ReplayNormalizers.Volatile };
        var report = await recording.ReplayAsync(options, configure).ConfigureAwait(false);
        if (!report.Matches)
        {
            throw new ReplayMismatchException(report, $"{Path.GetFileName(path)}: {report}\nIf the change is intended, run the test again with {RerecordVariable}=1 to update the recording.");
        }
    }
}
