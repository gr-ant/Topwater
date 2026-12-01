// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;

namespace Topwater.Tests;

/// <summary>
/// sqlite3 (Topwater.Sqlite, TW017): real SQLite on machine files, and every way out of the machine shut. The recorded
/// behaviour of the real shell is in tests/corpus/sqlite3.jsonl.
/// </summary>
public class SqliteTests
{
    private static async Task<Shell> MakeAsync(ShellOptions? options = null)
    {
        var sh = new Shell(options ?? new ShellOptions()).AddSqlite();
        await sh.RunAsync("mkdir -p /tmp/w && cd /tmp/w");
        return sh;
    }

    private static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";

    /// <summary>
    /// A host path that does not exist yet, for checking that nothing creates it.
    /// </summary>
    private static string HostPath(string suffix = ".db") => Path.Combine(Path.GetTempPath(), $"topwater-sqlite-{Guid.NewGuid():N}{suffix}");

    /// <summary>
    /// Runs SQL on a host file with an ordinary SQLite connection (the default VFS), as a host app would.
    /// </summary>
    private static List<string> HostQuery(string path, string sql, string? vfs = null)
    {
        Batteries_V2.Init();
        Assert.Equal(raw.SQLITE_OK, raw.sqlite3_open_v2(path, out var db, raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_CREATE, vfs));
        var rows = new List<string>();
        using (db)
        {
            string rest = sql;
            while (rest.Trim().Length > 0)
            {
                Assert.Equal(raw.SQLITE_OK, raw.sqlite3_prepare_v2(db, rest, out var stmt, out string tail));
                using (stmt)
                {
                    int rc;
                    while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                    {
                        rows.Add(raw.sqlite3_column_text(stmt, 0).utf8_to_string());
                    }

                    Assert.Equal(raw.SQLITE_DONE, rc);
                }

                rest = tail;
            }
        }

        return rows;
    }

    private static byte[] ValidDatabase()
    {
        string host = HostPath();
        try
        {
            HostQuery(host, "create table t(a integer primary key, b text, c blob); create index tb on t(b);"
                + "with recursive c(x) as (select 1 union all select x+1 from c where x < 300) insert into t select x, 'row ' || x, randomblob(50) from c");
            return File.ReadAllBytes(host);
        }
        finally
        {
            File.Delete(host);
        }
    }

    // ---- what works ----

    [Fact]
    public async Task CreatesARealDatabaseFileAndReadsItBackInALaterCallAsync()
    {
        var sh = await MakeAsync();
        var r = await sh.RunAsync("sqlite3 d.db 'create table t(a, b); insert into t values(1, \"x\"), (2, \"y\")'");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("", r.Stderr);
        var bytes = sh.Fs.ReadAllBytes("/tmp/w/d.db");
        Assert.Equal("SQLite format 3\0", Encoding.ASCII.GetString(bytes, 0, 16));
        r = await sh.RunAsync("sqlite3 -header -csv d.db 'select * from t order by a'");
        Assert.Equal("a,b\n1,x\n2,y\n", r.Stdout);
    }

    [Fact]
    public async Task PipesSqlAndDotCommandsInOnStdinAsync()
    {
        var sh = await MakeAsync();
        var r = await sh.RunAsync("printf '.mode json\\ncreate table t(x);\\ninsert into t values(42);\\nselect * from t;\\n' | sqlite3 d.db");
        Assert.Equal("[{\"x\":42}]\n", r.Stdout);
        r = await sh.RunAsync("echo 'select 6*7;' | sqlite3");
        Assert.Equal("42\n", r.Stdout);
        r = await sh.RunAsync("sqlite3 :memory: 'select 1+1'; ls");
        Assert.Equal("2\nd.db\n", r.Stdout); // :memory: makes no file
    }

    [Fact]
    public async Task AFileWrittenHereOpensWithSqliteOnTheHostAndTheOtherWayRoundAsync()
    {
        var sh = await MakeAsync();
        await sh.RunAsync("sqlite3 d.db 'create table t(x); insert into t values(\"from the machine\")'");
        string host = HostPath();
        try
        {
            File.WriteAllBytes(host, sh.Fs.ReadAllBytes("/tmp/w/d.db"));
            Assert.Equal(["ok"], HostQuery(host, "pragma integrity_check"));
            Assert.Equal(["from the machine"], HostQuery(host, "select x from t"));

            HostQuery(host, "create table u(y); insert into u values('from the host')");
            sh.Fs.WriteAllBytes("/tmp/w/h.db", File.ReadAllBytes(host));
            var r = await sh.RunAsync("sqlite3 h.db 'select y from u' 'pragma integrity_check'");
            Assert.Equal("from the host\nok\n", r.Stdout);
        }
        finally
        {
            File.Delete(host);
        }
    }

    [Fact]
    public async Task AQueryThatChangesNothingLeavesTheFileAloneAsync()
    {
        var sh = await MakeAsync();
        await sh.RunAsync("sqlite3 d.db 'create table t(x)'");
        var before = sh.Fs.Stat("/tmp/w/d.db").Modified;
        await sh.RunAsync("sleep 1");
        Assert.Equal("0\n", (await sh.RunAsync("sqlite3 d.db 'select count(*) from t' 'begin; insert into t values(1); rollback'")).Stdout);
        Assert.Equal(before, sh.Fs.Stat("/tmp/w/d.db").Modified);
    }

    [Fact]
    public async Task ShellCommandsSeeTheSameFileAndAConflictingWriteIsNotLostSilentlyAsync()
    {
        var sh = await MakeAsync();
        await sh.RunAsync("sqlite3 d.db 'create table t(x)'");
        var r = await sh.RunAsync("sqlite3 d.db 'insert into t values(1)' \".shell sqlite3 d.db 'insert into t values(2)'\" 'insert into t values(3)' 'select group_concat(x) from t'");
        Assert.Equal("1,2,3\n", r.Stdout);
        Assert.Equal("1,2,3\n", (await sh.RunAsync("sqlite3 d.db 'select group_concat(x) from t'")).Stdout);

        // Inside a transaction the file can't be handed over, so a write from .shell meanwhile wins and sqlite3 says so.
        r = await sh.RunAsync("sqlite3 d.db 'begin; insert into t values(4)' \".shell sqlite3 d.db 'insert into t values(5)'\" 'commit'");
        Assert.Contains("database is locked", r.Stderr);
        Assert.Equal("1,2,3,5\n", (await sh.RunAsync("sqlite3 d.db 'select group_concat(x) from t'")).Stdout);
    }

    [Fact]
    public async Task AStagedMountGetsTheDatabaseAsAChangeAndAReadOnlyMountRefusesItAsync()
    {
        var sh = new Shell().AddSqlite();
        await sh.MountAsync("/mnt/s", new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "a\n" }), MountMode.Staged);
        await sh.MountAsync("/mnt/r", new MemorySource(new Dictionary<string, object?> { ["a.txt"] = "a\n" }));
        Assert.Equal(0, (await sh.RunAsync("sqlite3 /mnt/s/d.db 'create table t(x)'")).ExitCode);
        Assert.Contains(sh.PendingChanges("/mnt/s"), c => c.Path.EndsWith("d.db", StringComparison.Ordinal));
        var r = await sh.RunAsync("sqlite3 /mnt/r/d.db 'create table t(x)'");
        Assert.NotEqual(0, r.ExitCode);
        Assert.False(sh.Fs.Exists("/mnt/r/d.db"));
    }

    [Fact]
    public async Task TheAuditTrailRecordsTheCallAsync()
    {
        var log = new List<string>();
        var sh = await MakeAsync(new ShellOptions { Audit = new AuditOptions { Sink = log.Add } });
        await sh.RunAsync("sqlite3 d.db 'create table t(x)'");
        var record = JsonNode.Parse(log[^1])!.AsObject();
        Assert.Equal(0, (int)record["exit"]!);
        Assert.True(AuditLog.Verify(log).IsValid);
    }

    // ---- labels ----

    private sealed class Net : HttpMessageHandler
    {
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok\n") });
        }
    }

    [Fact]
    public async Task ReadingAPrivateDatabaseMakesTheOutputPrivateAndWritingPrivateDataLabelsTheFileAsync()
    {
        var net = new Net();
        var sh = (await MakeAsync(new ShellOptions { Labels = new LabelOptions { Mode = LabelMode.Enforce } }))
            .AllowWeb(new WebPolicy { Domains = ["api.test"], AllowHttp = true, Methods = ["GET", "POST"], Handler = net });
        await sh.RunAsync("sqlite3 priv.db 'create table s(v); insert into s values(\"secret\")'; sqlite3 pub.db 'create table t(v)'");
        sh.Fs.SetLabel("/tmp/w/priv.db", DataLabel.Private);
        sh.Fs.WriteAllText("/tmp/w/priv.csv", "v\nhidden\n");
        sh.Fs.SetLabel("/tmp/w/priv.csv", DataLabel.Private);

        // first, before the session has seen anything private
        await sh.RunAsync("sqlite3 pub.db 'select count(*) from t' > count.txt");
        Assert.Equal(default, sh.Fs.GetLabel("/tmp/w/pub.db"));
        Assert.Equal(default, sh.Fs.GetLabel("/tmp/w/count.txt"));
        await sh.RunAsync("sqlite3 pub.db '.import --csv priv.csv t'");
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/tmp/w/pub.db"));
        await sh.RunAsync("sqlite3 priv.db 'select v from s' > out.txt; echo done");
        Assert.Equal(DataLabel.Private, sh.Fs.GetLabel("/tmp/w/out.txt"));
        var r = await sh.RunAsync("sqlite3 priv.db 'select v from s' | curl -s -d @- http://api.test/x");
        Assert.Contains("private", r.ToToolOutput());
        Assert.Equal(0, net.Sent);

    }

    // ---- nothing reaches the host ----

    [Fact]
    public async Task AttachUsesMachineFilesAndNeverTheHostAsync()
    {
        string host = HostPath();
        HostQuery(host, "create table hostonly(x)");
        byte[] before = File.ReadAllBytes(host);
        try
        {
            var sh = await MakeAsync();
            var r = await sh.RunAsync($"sqlite3 :memory: \"attach '{host}' as h; select count(*) from h.sqlite_schema; create table h.t(x)\"");
            Assert.Equal("0\n", r.Stdout); // the machine has no such file, so it is a new database there
            Assert.Equal(before, File.ReadAllBytes(host));
            Assert.Equal("t\n", (await sh.RunAsync($"sqlite3 {host} .tables")).Stdout);

            foreach (var sql in new[] { $"attach '{host}' || '' as y", $"attach 'file:{host}?vfs=unix' || '' as z", "attach x as y" })
            {
                r = await sh.RunAsync($"sqlite3 :memory: {Q(sql)}");
                Assert.Equal(1, r.ExitCode);
                Assert.Contains("not available in this machine", r.Stderr);
            }

            Assert.Equal(before, File.ReadAllBytes(host));
        }
        finally
        {
            File.Delete(host);
        }
    }

    [Fact]
    public async Task VacuumIntoAndExtensionsAreRefusedAsync()
    {
        string host = HostPath();
        var sh = await MakeAsync();
        var r = await sh.RunAsync($"sqlite3 d.db 'create table t(x)' \"vacuum into '{host}'\"");
        Assert.Equal(23, r.ExitCode);
        Assert.Contains("not available in this machine", r.Stderr);
        Assert.False(File.Exists(host));
        Assert.False(sh.Fs.Exists(host));

        r = await sh.RunAsync("sqlite3 :memory: \"select load_extension('/lib/x86_64-linux-gnu/libc.so.6')\"");
        Assert.Contains("load_extension() is not available in this machine", r.Stderr);
        r = await sh.RunAsync("sqlite3 :memory: '.load /lib/x86_64-linux-gnu/libc.so.6'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("not available in this machine", r.Stderr);
        r = await sh.RunAsync("sqlite3 :memory: \"select fts3_tokenizer('simple')\"");
        Assert.Equal(1, r.ExitCode);
    }

    [Theory]
    [InlineData("pragma temp_store=FILE")]
    [InlineData("pragma temp_store_directory='/tmp'")]
    [InlineData("pragma trusted_schema=ON")]
    [InlineData("pragma writable_schema=ON")]
    [InlineData("pragma mmap_size=1000000")]
    [InlineData("pragma hard_heap_limit=1")]
    [InlineData("pragma soft_heap_limit=1")]
    [InlineData("pragma threads=4")]
    [InlineData("pragma cell_size_check=OFF")]
    [InlineData("pragma cipher_profile='/tmp/x'")]
    [InlineData("pragma cipher_default_kdf_iter=1")]
    [InlineData("pragma journal_mode=WAL")]
    [InlineData("pragma cache_size=100000000")]
    [InlineData("pragma cache_size=65536")]
    [InlineData("pragma no_such_pragma")]
    public async Task PragmasThatReachOutsideTheConnectionAreRefusedAsync(string sql)
    {
        var sh = await MakeAsync();
        var r = await sh.RunAsync($"sqlite3 :memory: {Q(sql)} 'pragma temp_store' 'pragma trusted_schema'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("not available in this machine", r.Stderr);
        Assert.Equal("2\n0\n", (await sh.RunAsync("sqlite3 :memory: 'pragma temp_store' 'pragma trusted_schema'")).Stdout);
    }

    [Fact]
    public async Task ThePragmasAgentsUseWorkAsync()
    {
        var sh = await MakeAsync();
        var r = await sh.RunAsync("sqlite3 d.db 'create table t(a, b)' 'pragma table_info(t)' 'pragma foreign_keys=ON' 'pragma foreign_keys' "
            + "'pragma cache_size=-4000' 'pragma journal_mode=memory' 'pragma user_version=7' 'pragma user_version' 'pragma integrity_check' "
            + "'select name from pragma_table_info(\"t\")'");
        Assert.Equal("", r.Stderr);
        Assert.Equal("0|a||0||0\n1|b||0||0\n1\nmemory\n7\nok\na\nb\n", r.Stdout);
    }

    [Fact]
    public async Task DotCommandsUseMachineFilesAndTheMachinesBashAsync()
    {
        string hostIn = HostPath(".sql"), hostCsv = HostPath(".csv");
        File.WriteAllText(hostIn, "select 'host file';\n");
        File.WriteAllText(hostCsv, "a\n1\n");
        var outs = Enumerable.Range(0, 5).Select(_ => HostPath()).ToArray();
        try
        {
            var sh = await MakeAsync();
            var r = await sh.RunAsync($"sqlite3 d.db 'create table t(x)' '.output {outs[0]}' 'select 1' '.once {outs[1]}' 'select 2' '.save {outs[2]}' '.backup main {outs[3]}'");
            Assert.Equal("", r.Stderr);
            r = await sh.RunAsync($"sqlite3 :memory: '.read {hostIn}'; sqlite3 :memory: '.import --csv {hostCsv} t'");
            Assert.Equal(2, r.Stderr.Split('\n').Count(l => l.StartsWith("Error: cannot open", StringComparison.Ordinal)));
            r = await sh.RunAsync($"sqlite3 :memory: '.open {outs[4]}' 'create table o(x)' '.shell cat /etc/hostname; ls /tmp/w' '.system echo $((6*7))'");
            Assert.Equal(sh.Fs.ReadAllText("/etc/hostname") + "d.db\n42\n", r.Stdout);
            Assert.All(outs, o => Assert.False(File.Exists(o), o));
            Assert.All(outs, o => Assert.True(sh.Fs.Exists(o), o));
        }
        finally
        {
            File.Delete(hostIn);
            File.Delete(hostCsv);
        }
    }

    /// <summary>
    /// SQLite names its temporary files etilqs_*, in SQLITE_TMPDIR, TMPDIR, /var/tmp, /usr/tmp, /tmp or the current
    /// directory. An ordinary connection told to spill to disk creates them (the control); sqlite3 never does.
    /// </summary>
    [Fact]
    public async Task SqliteNeverCreatesHostTemporaryFilesAsync()
    {
        var dirs = new[] { Environment.GetEnvironmentVariable("SQLITE_TMPDIR"), Environment.GetEnvironmentVariable("TMPDIR"), "/var/tmp", "/usr/tmp", "/tmp", Environment.CurrentDirectory }
            .Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d)).Distinct().ToList();
        var seen = new List<string>();
        var watchers = dirs.Select(d =>
        {
            var w = new FileSystemWatcher(d!, "etilqs_*");
            w.Created += (_, e) =>
            {
                lock (seen)
                {
                    seen.Add(e.FullPath);
                }
            };
            w.EnableRaisingEvents = true;
            return w;
        }).ToList();
        const string Heavy = "pragma cache_size=10; create temp table tt(x); "
            + "with recursive c(i) as (select 1 union all select i+1 from c where i < 60000) insert into tt select randomblob(100) from c; "
            + "select count(*) from (select x from tt order by x); create index ti on tt(x); "
            + "create table m as select * from tt; begin; update m set x = randomblob(120); savepoint a; update m set x = randomblob(50); "
            + "rollback to a; commit; vacuum; select count(*) from m";
        try
        {
            HostQuery(":memory:", "pragma temp_store=FILE; " + Heavy); // the control
            await Task.Delay(500);
            int control;
            lock (seen)
            {
                control = seen.Count;
                seen.Clear();
            }

            Assert.True(control > 0, "the watcher saw no temporary file from the control connection");
            var sh = await MakeAsync();
            var r = await sh.RunAsync($"sqlite3 d.db {Q(Heavy)}");
            Assert.Equal("", r.Stderr);
            Assert.Equal("60000\n60000\n", r.Stdout);
            await Task.Delay(500);
            lock (seen)
            {
                Assert.Empty(seen);
            }
        }
        finally
        {
            watchers.ForEach(w => w.Dispose());
        }
    }

    // ---- limits ----

    [Fact]
    public async Task SqliteLimitsHoldAsync()
    {
        var sh = await MakeAsync();
        var r = await sh.RunAsync("sqlite3 :memory: 'select " + string.Join(",", Enumerable.Repeat("1", 2001)) + "'");
        Assert.Contains("too many columns", r.Stderr);
        r = await sh.RunAsync("sqlite3 :memory: 'select " + string.Concat(Enumerable.Repeat("abs(", 300)) + "1" + new string(')', 300) + "'");
        Assert.Contains("too large (maximum depth 200)", r.Stderr);
        r = await sh.RunAsync("sqlite3 :memory: " + string.Join(" ", Enumerable.Range(0, 11).Select(i => $"\"attach ':memory:' as a{i}\"")));
        Assert.Contains("too many attached databases", r.Stderr);
        foreach (var bomb in new[] { "select length(zeroblob(100000000))", "select length(randomblob(1000000000))", "select length(printf('%.*c', 100000000, 'x'))",
            "with recursive c(s) as (select 'x' union all select s || s from c) select length(s) from c" })
        {
            var (res, took) = await TestHost.Timed(() => sh.RunAsync($"sqlite3 :memory: {Q(bomb)}"));
            Assert.Contains("string or blob too big", res.Stderr);
            Assert.True(took < TimeSpan.FromSeconds(10), $"{bomb}: {took}");
        }
    }

    [Fact]
    public async Task TheCallsTimeLimitStopsARunawayQueryAndKeepsWhatWasCommittedAsync()
    {
        var sh = await MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(1) });
        var (r, took) = await TestHost.Timed(() => sh.RunAsync(
            "sqlite3 d.db 'create table t(x); insert into t values(1)' 'with recursive c(x) as (select 1 union all select x+1 from c) select count(*) from c'"));
        Assert.True(took < TimeSpan.FromSeconds(9), $"took {took}");
        Assert.Equal(124, r.ExitCode);
        Assert.Contains("[stopped: this call exceeded the 1 s time limit", r.ToToolOutput());
        Assert.Equal("1\n", (await sh.RunAsync("sqlite3 d.db 'select count(*) from t'")).Stdout);
    }

    [Fact]
    public async Task CancellingTheCallStopsAQueryAsync()
    {
        var sh = await MakeAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var sw = Stopwatch.StartNew();
        try
        {
            await sh.RunAsync("sqlite3 :memory: 'with recursive c(x) as (select 1 union all select x+1 from c) select count(*) from c'", cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task TheMemoryBudgetStopsASortThatGrowsWithoutBoundAsync()
    {
        var sh = await MakeAsync();
        var (r, took) = await TestHost.Timed(() => sh.RunAsync(
            "sqlite3 :memory: 'create table big as with recursive c(x) as (select 1 union all select x+1 from c) select randomblob(1000) from c'"));
        Assert.Contains("used more than 256 MB of memory", r.Stderr);
        Assert.Equal(1, r.ExitCode);
        Assert.True(took < TimeSpan.FromSeconds(60), $"took {took}");
        Assert.True(raw.sqlite3_memory_used() < 64L << 20, $"{raw.sqlite3_memory_used()} bytes still held");
    }

    [Fact]
    public async Task HugeOutputHitsTheShellsOutputLimitAsync()
    {
        var sh = await MakeAsync(new ShellOptions { MaxStringBytes = 1 << 20 });
        const string Rows = "with recursive c(x) as (select 1 union all select x+1 from c) select x from c";
        foreach (var mode in new[] { "-list", "-table" })
        {
            var (r, took) = await TestHost.Timed(() => sh.RunAsync($"sqlite3 {mode} :memory: {Q(Rows)}"));
            Assert.Contains("output too large", r.ToToolOutput());
            Assert.True(took < TimeSpan.FromSeconds(20), $"{mode}: {took}");
        }
    }

    [Fact]
    public async Task ImportRefusesAHugeHeaderNameAndReportsAnOversizedFieldAsync()
    {
        var sh = await MakeAsync(new ShellOptions { MaxStringBytes = 1 << 20 });
        sh.Fs.WriteAllText("/tmp/w/head.csv", "\"" + new string('h', 10_000) + "\"\n1\n");
        var r = await sh.RunAsync("sqlite3 d.db '.import --csv head.csv t'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("longer than 4096 characters", r.Stderr);

        sh.Fs.WriteAllText("/tmp/w/big.csv", "a\nsmall\n" + new string('x', 2 << 20) + "\nafter\n");
        r = await sh.RunAsync("sqlite3 d.db '.import --csv big.csv u' 'select a from u'");
        Assert.Contains("big.csv:3: INSERT failed: string or blob too big", r.Stderr);
        Assert.Equal("small\nafter\n", r.Stdout);
    }

    [Fact]
    public async Task ARecursiveReadStopsAsync()
    {
        var sh = await MakeAsync();
        sh.Fs.WriteAllText("/tmp/w/self.sql", ".read self.sql\n");
        var r = await sh.RunAsync("sqlite3 :memory: '.read self.sql'");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains(".read is nested more than 20 deep", r.Stderr);
    }

    [Fact]
    public async Task ADatabaseLargerThanTheDiskIsNotSavedAndTheOldFileStaysAsync()
    {
        var sh = await MakeAsync(new ShellOptions { MaxFileSystemBytes = 4 << 20 });
        await sh.RunAsync("sqlite3 d.db 'create table t(x)'");
        var before = sh.Fs.ReadAllBytes("/tmp/w/d.db");
        var r = await sh.RunAsync("sqlite3 d.db 'insert into t values(randomblob(6000000))'");
        Assert.Contains("No space left on device", r.Stderr);
        Assert.Equal(before, sh.Fs.ReadAllBytes("/tmp/w/d.db"));
    }

    // ---- hostile database files ----

    [Fact]
    public async Task MalformedDatabaseFilesFailCleanlyAsync()
    {
        var sh = await MakeAsync();
        var valid = ValidDatabase();
        var hostile = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("hello, not a database\n"),
            valid[..100],
            valid[..(valid.Length / 2)],
            Encoding.ASCII.GetBytes("SQLite format 3\0").Concat(new byte[84]).ToArray(),
        };
        var hugePages = (byte[])valid.Clone();
        hugePages[28] = hugePages[29] = hugePages[30] = hugePages[31] = 0xff; // the header's page count
        hostile.Add(hugePages);
        var badPageSize = (byte[])valid.Clone();
        badPageSize[16] = 0x12; // not a power of two
        hostile.Add(badPageSize);
        var corrupt = (byte[])valid.Clone();
        for (int i = 4096 + 8; i < 4096 * 3; i += 7)
        {
            corrupt[i] ^= 0x5a; // the pages after the schema
        }

        hostile.Add(corrupt);
        foreach (var bytes in hostile)
        {
            sh.Fs.WriteAllBytes("/tmp/w/h.db", bytes);
            var r = await sh.RunAsync("sqlite3 h.db .tables 'select count(*), sum(length(c)) from t' 'pragma integrity_check' 'insert into t(b) values(1)'");
            Assert.NotEqual(0, r.ExitCode);
            Assert.DoesNotContain("Unhandled", r.Stderr);
        }
    }

    [Fact]
    public async Task FuzzedDatabaseFilesNeverHangOrCrashAsync()
    {
        var sh = await MakeAsync(new ShellOptions { MaxCallDuration = TimeSpan.FromSeconds(10) });
        var valid = ValidDatabase();
        var random = new Random(20261130);
        var sw = Stopwatch.StartNew();
        for (int n = 0; n < 150; n++)
        {
            var bytes = (byte[])valid.Clone();
            for (int k = 0, flips = random.Next(1, 40); k < flips; k++)
            {
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            }

            sh.Fs.WriteAllBytes("/tmp/w/f.db", bytes);
            var r = await sh.RunAsync("sqlite3 f.db .schema 'select count(*), max(b), sum(length(c)) from t' 'pragma integrity_check' "
                + "'update t set b = b || 1 where a % 7 = 0' 'delete from t where a % 5 = 0' 'vacuum' .dump > /dev/null");
            Assert.NotEqual(124, r.ExitCode);
        }

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(120), $"took {sw.Elapsed}");
    }
}
