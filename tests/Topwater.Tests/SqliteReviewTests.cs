// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SQLitePCL;

namespace Topwater.Tests;

/// <summary>
/// Review of TW017 (sqlite3): reproductions of the problems found. Each test states the behaviour that should hold; the
/// ones marked "fails on 1dd9810" show the problem.
/// </summary>
[Collection(AloneCollection.Name)] // run alone: the memory cases measure SQLite's process-wide counter
public class SqliteReviewTests
{
    private static async Task<Shell> MakeAsync(ShellOptions? options = null)
    {
        var sh = new Shell(options ?? new ShellOptions()).AddSqlite();
        await sh.RunAsync("mkdir -p /tmp/w && cd /tmp/w");
        return sh;
    }

    private const string Blobs = "insert into t select zeroblob(30000000) || 'x' from (select 1 union all select 2 union all select 3 union all select 4 union all select 5 union all select 6);";

    /// <summary>
    /// Fails on 1dd9810: every ATTACH of a machine file (and every reload after .shell) moves the memory ceiling to
    /// "now + 256 MB", so attach/detach cycles grow SQLite memory without bound.
    /// </summary>
    [Fact]
    public async Task AttachDetachCyclesDoNotResetTheMemoryBudgetAsync()
    {
        var sh = await MakeAsync();
        string cycles = string.Concat(Enumerable.Range(0, 6).Select(i => $"attach 'f{i}.db' as a;\n{Blobs}\ndetach a;\n"));
        raw.sqlite3_memory_highwater(1);
        var r = await sh.RunAsync($"sqlite3 :memory: <<'EOF'\ncreate temp table t(x);\n{Blobs}\n{cycles}select count(*) from t;\nEOF");
        long peakMb = raw.sqlite3_memory_highwater(0) >> 20;
        Assert.True(r.Stderr.Contains("used more than 256 MB", StringComparison.Ordinal), $"no memory stop; SQLite peaked at {peakMb} MB; stdout {r.Stdout}");
    }

    /// <summary>
    /// Fails on 1dd9810: the budget is checked against the process-wide counter, so a shell that uses 30 MB is stopped
    /// because another shell holds 230 MB.
    /// </summary>
    [Fact]
    public async Task OneShellsMemoryDoesNotStopAnothersSmallQueryAsync()
    {
        var b = await MakeAsync();
        var a = await MakeAsync();
        var tb = b.RunAsync("sqlite3 :memory: <<'EOF'\n.shell sleep 3\ncreate temp table t(x);\n"
            + "insert into t select randomblob(1000) from (with recursive c(i) as (select 1 union all select i+1 from c where i<30000) select i from c);\nselect 'B ok';\nEOF");
        await Task.Delay(500);
        var ta = a.RunAsync("sqlite3 :memory: <<'EOF'\ncreate temp table t(x);\n"
            + "insert into t select zeroblob(33000000)||'x' from (select 1 union all select 2 union all select 3 union all select 4 union all select 5 union all select 6 union all select 7);\n"
            + "select 'A holding';\n.shell sleep 6\nEOF");
        var rb = await tb;
        var ra = await ta;
        Assert.Equal("A holding\n", ra.Stdout);
        Assert.Equal("", rb.Stderr);
        Assert.Equal("B ok\n", rb.Stdout);
    }

    /// <summary>
    /// Fails on 1dd9810: .import reads the whole file, then parses all of it into a List of List&lt;string&gt; before the first
    /// insert, none of it cancellable. A 10 MB CSV of short lines allocates about 1 GB (in the review a 60 MB one peaked at
    /// 5 GB RSS and overran a 10 s limit by 21 s). The disk cap (128 MB by default) does not bound this.
    /// </summary>
    [Fact]
    public async Task ImportOfALargeCsvStaysWithinBoundsAsync()
    {
        var sh = await MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(1) });
        sh.Fs.WriteAllText("/tmp/w/big.csv", "x\n" + new StringBuilder().Insert(0, "1\n", 5_000_000));
        long before = GC.GetTotalAllocatedBytes(true);
        var (r, took) = await TestHost.Timed(() => sh.RunAsync("sqlite3 d.db '.import --csv big.csv t'"));
        long allocatedMb = (GC.GetTotalAllocatedBytes(true) - before) >> 20;
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(allocatedMb < 200, $"a 10 MB CSV allocated {allocatedMb} MB (took {took})");
    }

    /// <summary>
    /// Fails on 1dd9810: with -readonly, real sqlite3 opens attached databases read-only too (ATTACH of a new file fails
    /// "unable to open database"); here the attached file is created and written.
    /// </summary>
    [Fact]
    public async Task ReadOnlyAppliesToAttachedDatabasesAsync()
    {
        var sh = await MakeAsync();
        await sh.RunAsync("sqlite3 a.db 'create table t(x)'");
        var r = await sh.RunAsync("sqlite3 -readonly a.db \"attach 'b.db' as b\" 'create table b.t(x)'");
        Assert.NotEqual(0, r.ExitCode);
        Assert.False(sh.Fs.Exists("/tmp/w/b.db"));
    }

    /// <summary>
    /// Fails on 1dd9810: real sqlite3 says "Error: unknown database nosuch" and exits 1; here an empty file is written
    /// and the command succeeds.
    /// </summary>
    [Fact]
    public async Task BackupOfAnUnknownSchemaFailsAsync()
    {
        var sh = await MakeAsync();
        var r = await sh.RunAsync("sqlite3 :memory: '.backup nosuch out.db'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("unknown database nosuch", r.Stderr);
    }

    /// <summary>
    /// Fails on 1dd9810: .dump writes PRAGMA writable_schema for virtual tables (as the real shell does), and the machine
    /// refuses that pragma, so a dump of a database with an FTS5 table can't be loaded back. Real sqlite3 loads it.
    /// </summary>
    [Fact]
    public async Task ADumpWithAVirtualTableLoadsBackAsync()
    {
        var sh = await MakeAsync();
        await sh.RunAsync("sqlite3 a.db 'create virtual table f using fts5(a)' \"insert into f values('hello')\"");
        var r = await sh.RunAsync("sqlite3 a.db .dump > d.sql; sqlite3 b.db < d.sql; sqlite3 b.db \"select * from f where f match 'hello'\"");
        Assert.Equal("", r.Stderr);
        Assert.Equal("hello\n", r.Stdout);
    }

    /// <summary>
    /// Holds on 1dd9810 (kept as a regression check): a hostile database whose views and triggers call refused functions
    /// does nothing when loaded, dumped or queried.
    /// </summary>
    [Fact]
    public async Task AHostileSchemaRunsNothingRefusedAsync()
    {
        string host = Path.Combine(Path.GetTempPath(), $"topwater-review-{Guid.NewGuid():N}.db");
        try
        {
            Batteries_V2.Init();
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_open(host, out var db));
            using (db)
            {
                Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(db,
                    "create table t(x); create view v as select load_extension('/lib/x86_64-linux-gnu/libc.so.6') as y; "
                    + "create view w as select fts3_tokenizer('simple') as z; "
                    + "create trigger tr after insert on t begin select load_extension('/lib/x86_64-linux-gnu/libc.so.6'); end;"));
            }

            var sh = await MakeAsync();
            sh.Fs.WriteAllBytes("/tmp/w/h.db", File.ReadAllBytes(host));
            var r = await sh.RunAsync("sqlite3 h.db .schema .dump 'select * from v' 'select * from w' 'insert into t values(1)'");
            Assert.NotEqual(0, r.ExitCode);
            Assert.Contains("unsafe use of load_extension()", r.Stderr); // trusted_schema is off
            Assert.Equal("0\n", (await sh.RunAsync("sqlite3 h.db 'select count(*) from t'")).Stdout);
        }
        finally
        {
            File.Delete(host);
        }
    }

    // ---- second round, against 07913ce ----

    /// <summary>
    /// Fails on 07913ce: RecordReader collects every field of a record before anything is checked, and with no table
    /// the header becomes a CREATE TABLE of all of them. One 10 MB line of commas allocates gigabytes and can't be
    /// cancelled (a 60 MB one: 12.8 GB allocated, 37 s against a 2 s limit; 110 MB: 16.5 GB peak RSS, 94 s).
    /// </summary>
    [Fact]
    public async Task ImportOfOneHugeRecordStaysWithinBoundsAsync()
    {
        var sh = await MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(2) });
        sh.Fs.WriteAllText("/tmp/w/wide.csv", new string(',', 10_000_000));
        long before = GC.GetTotalAllocatedBytes(true);
        var (r, took) = await TestHost.Timed(() => sh.RunAsync("sqlite3 d.db '.import --csv wide.csv t'"));
        long allocatedMb = (GC.GetTotalAllocatedBytes(true) - before) >> 20;
        Assert.NotEqual(0, r.ExitCode);
        Assert.True(allocatedMb < 300, $"a 10 MB one-line CSV allocated {allocatedMb} MB (took {took})");
    }

    /// <summary>
    /// Fails on 07913ce: the budget subtracts each loaded file's original size from the connection's count, so a loaded
    /// image that shrinks (DELETE, VACUUM) leaves a credit, and attaching one file several times multiplies it. Here four
    /// copies of a 60 MB file give about 240 MB of credit: a temporary table grows to the 1 GB backstop instead of
    /// stopping at 256 MB. (memdb also keeps the shrunk image's allocation, which the count no longer sees.)
    /// </summary>
    [Fact]
    public async Task AShrunkLoadedFileLeavesNoCreditInTheBudgetAsync()
    {
        var sh = await MakeAsync();
        var r = await sh.RunAsync("sqlite3 big.db 'create table t(x)' "
            + "'insert into t select randomblob(1000) from (with recursive c(i) as (select 1 union all select i+1 from c where i<60000) select i from c)'");
        Assert.Equal("", r.Stderr);
        string attach = string.Concat(Enumerable.Range(1, 4).Select(i => $" \"attach 'big.db' as a{i}\" 'delete from a{i}.t' 'vacuum a{i}'"));
        raw.sqlite3_memory_highwater(1);
        long start = raw.sqlite3_memory_used();
        r = await sh.RunAsync("sqlite3 :memory:" + attach + " 'create temp table h(x)' "
            + "'insert into h select randomblob(1000) from (with recursive c(i) as (select 1 union all select i+1 from c where i<900000) select i from c)'");
        long grewMb = (raw.sqlite3_memory_highwater(0) - start) >> 20;
        Assert.Contains("used more than 256 MB", r.Stderr);
        Assert.True(grewMb < 240 + 256 + 150, $"SQLite grew by {grewMb} MB: 240 MB loaded, 256 MB budget");
    }

    // ---- third round, against 64c795a ----

    /// <summary>
    /// Fails on 64c795a: a memdb image keeps its allocation when it shrinks, but the budget counts its current size. Grow
    /// an image by 200 MB, delete and VACUUM it, and the 200 MB is still held but no longer counted; three attached
    /// schemas and a temporary table hold about 950 MB with no stop (the 1 GB backstop is the only limit).
    /// </summary>
    [Fact]
    public async Task AGrownThenShrunkImageStillCountsAsync()
    {
        var sh = await MakeAsync();
        const string Fill = "(with recursive c(i) as (select 1 union all select i+1 from c where i<200000) select i from c)";
        string grow = string.Concat(Enumerable.Range(1, 3).Select(i =>
            $" \"attach 'f{i}.db' as a{i}\" 'create table a{i}.t(x)' 'insert into a{i}.t select randomblob(1000) from {Fill}' 'delete from a{i}.t' 'vacuum a{i}'"));
        raw.sqlite3_memory_highwater(1);
        long start = raw.sqlite3_memory_used();
        var r = await sh.RunAsync("sqlite3 :memory:" + grow + $" 'create temp table h(x)' 'insert into h select randomblob(1000) from {Fill}' \"select 'survived'\"");
        long grewMb = (raw.sqlite3_memory_highwater(0) - start) >> 20;
        Assert.True(r.Stderr.Contains("used more than 256 MB", StringComparison.Ordinal), $"no budget stop; SQLite grew by {grewMb} MB; stdout {r.Stdout}");
    }
}
