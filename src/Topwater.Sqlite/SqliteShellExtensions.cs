// Copyright (c) Grant Miller. Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using Topwater.Sqlite;

namespace Topwater;

/// <summary>
/// Adds the <c>sqlite3</c> command to a shell.
/// </summary>
[Experimental("TW017")]
public static class SqliteShellExtensions
{
    /// <summary>
    /// Adds <c>sqlite3</c>: real SQLite, run in this process on database files that live in the machine. A database file
    /// is loaded into memory when the command starts and written back when it ends, only if it changed, so it is a real
    /// SQLite file the host can export, and a real SQLite file put into the machine opens. Nothing the SQL or the
    /// dot-commands do reaches the host disk, and the shell's limits, labels, approvals and audit trail apply to the
    /// files the command reads and writes. See docs/sqlite.md.
    /// </summary>
    /// <param name="shell">The shell to add the command to.</param>
    /// <returns>The shell, for chaining.</returns>
    public static Shell AddSqlite(this Shell shell)
    {
        var spec = CommandSpec.Of("sqlite3");
        return shell.Register(spec.Name, SqliteCommand.RunAsync, spec.Summary, spec.Help);
    }
}
