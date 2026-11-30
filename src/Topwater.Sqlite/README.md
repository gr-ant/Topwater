# Topwater.Sqlite

Adds `sqlite3` to a [Topwater](https://github.com/gr-ant/Topwater) shell: real SQLite, run in your process, on database
files that live in the machine's in-memory filesystem. A database the agent writes is a real SQLite file you can
export and open anywhere, and a real SQLite file you put into the machine opens. Nothing reaches the host disk.

```bash
# Not on NuGet yet: dotnet add reference path/to/Topwater/src/Topwater.Sqlite
```

```csharp
using Topwater;

#pragma warning disable TW017 // experimental
var shell = new Shell().AddSqlite();
```

What the agent types:

```console
sqlite3 shop.db "create table orders(id integer primary key, sku text, qty int)"
sqlite3 shop.db ".import --csv orders.csv orders"
sqlite3 -header -column shop.db "select sku, sum(qty) from orders group by sku"
echo "select count(*) from orders;" | sqlite3 shop.db
```

The shell's limits, labels, effect approvals and audit trail apply to the files `sqlite3` reads and writes. See
[docs/sqlite.md](https://github.com/gr-ant/Topwater/blob/main/docs/sqlite.md) for what works, what is refused and the
limits.
