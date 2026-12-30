using System.Data.Common;
using Microsoft.Data.Sqlite;
using Npgsql;
using Warehouse.Storage.Postgres;
using Warehouse.Storage.Sqlite;

namespace Warehouse.Tests;

public sealed partial class PersistentTransactionTests
{
    [Fact]
    public Task Sqlite_position_lock_races_and_lifecycle() =>
        WithSqlite((create, connect) => CheckPositionLocks(create, connect, false));

    [PostgresFact]
    public Task Postgres_position_lock_races_and_lifecycle() => PostgresTestDatabase.WithSchemaAsync(cs =>
    {
        new PostgresUnitOfWork(cs).Initialize();
        return CheckPositionLocks(() => new PostgresUnitOfWork(cs), () => new NpgsqlConnection(cs), true);
    });

    private static async Task CheckPositionLocks(Func<IUnitOfWork> create, Func<DbConnection> connect, bool postgres)
    {
        var f = new Fixture(create());
        var a = f.Warehouse.Id;
        var p = f.First.Id;
        var q = f.Second.Id;
        InventoryService Inventory(IUnitOfWork work) => new(work, f, f);
        var inventory = Inventory(create());
        var documents = f.Documents(create());
        var wip = documents.Create(DocumentKind.Receipt, a, [new(p, 3m, 4m)]);
        ErrorCode? Capture(Action act)
        {
            try { act(); return null; }
            catch (WarehouseException error) { return error.Code; }
        }

        // Separate connections. In PostgreSQL pin both first snapshots before either
        // changes the DB; SQLite takes its single writer lock on BeginTransaction,
        // so its start barrier must be outside the transactions.
        async Task<ErrorCode?[]> Race(Action<IUnitOfWork> left, Action<IUnitOfWork> right)
        {
            using var start = new Barrier(2);
            using var snapshots = new Barrier(2);
            return await Task.WhenAll(new[] { left, right }.Select(action => Task.Run(() =>
            {
                var caller = new ObservedWork(create(), postgres ? snapshots : null, f.Key);
                Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(15)));
                return Capture(() => action(caller));
            })));
        }

        void Start(IUnitOfWork work) => Inventory(work).Start(a, [p]);
        var starts = await Race(Start, Start);
        Assert.Single(starts, e => e is null);
        Assert.Single(starts, e => e == ErrorCode.InventoryLocked);
        var first = Assert.Single(inventory.List());
        Assert.Equal(0m, Assert.Single(first.Lines).BookQuantity);
        Assert.Equal(first.Id, LockOwner(connect, f.Key));
        Assert.Single(create().Execute(s => s.Audit.All()), e => e.Action == "InventoryStarted");
        inventory.Cancel(first.Id);
        Assert.Null(LockOwner(connect, f.Key));

        var race = await Race(Start, work => f.Documents(work).Post(wip.Id));
        Assert.Null(race[0]);
        var second = Assert.Single(inventory.List(), i => i.Status == InventoryStatus.Active);
        var line = Assert.Single(second.Lines);
        Assert.Equal(second.Id, LockOwner(connect, f.Key));
        if (race[1] == ErrorCode.InventoryLocked)
        {
            Assert.Equal((0m, 0m), (line.BookQuantity, line.BookValue));
            Assert.Equal(DocumentStatus.Draft, documents.GetDocument(wip.Id).Status);
            Assert.Empty(create().Execute(s => s.Movements.All()));
            Assert.Null(create().Execute(s => s.Stock.Find(f.Key)));
        }
        else
        {
            Assert.Null(race[1]);
            Assert.Equal((3m, 12m), (line.BookQuantity, line.BookValue));
            Assert.Equal(DocumentStatus.Posted, documents.GetDocument(wip.Id).Status);
            Assert.Single(create().Execute(s => s.Movements.All()));
        }
        inventory.Cancel(second.Id);
        if (race[1] is not null) documents.Post(wip.Id);

        var b = new WarehouseSite(Guid.NewGuid(), "Destination");
        create().Execute(s => { s.Warehouses.Add(b); return true; });
        var transfer = documents.Create(DocumentKind.Transfer, a, [new(p, 1)], b.Id);
        var target = new StockKey(b.Id, p);
        var other = inventory.Start(b.Id, [q]);

        // Read AFTER each attempted operation via fresh connections. In particular a
        // locked destination is checked after the source movement in PostInSession.
        var source = inventory.Start(a, [p]);
        var independent = documents.Create(DocumentKind.Receipt, a, [new(q, 4, 1)]);
        documents.Post(independent.Id);
        var sameProductElsewhere = documents.Create(DocumentKind.Receipt, b.Id, [new(p, 1, 4)]);
        documents.Post(sameProductElsewhere.Id);
        var before = SnapshotState();
        Check.Error(ErrorCode.InventoryLocked, () => documents.Post(transfer.Id));
        Assert.Equal(before, SnapshotState());
        inventory.Cancel(source.Id);
        Assert.Null(LockOwner(connect, f.Key));

        var lockedTarget = inventory.Start(b.Id, [p]);
        inventory.Count(lockedTarget.Id, p, 2); // one unit of surplus, adjustment at completion
        before = SnapshotState();
        Check.Error(ErrorCode.InventoryLocked, () => documents.Post(transfer.Id));
        Assert.Equal(before, SnapshotState());
        Check.Error(ErrorCode.InventoryLocked, () => documents.Reverse(sameProductElsewhere.Id));
        Assert.Equal(before, SnapshotState());

        // The act is posted before the completion timestamp is validated. Even a
        // failure this late must roll back docs, movements, balance, audit and number.
        var earlier = new InventoryService(create(), f, new FrozenClock(f.UtcNow.AddSeconds(-1)));
        Check.Error(ErrorCode.Validation, () => earlier.Complete(lockedTarget.Id));
        Assert.Equal(before, SnapshotState());
        Assert.Equal(InventoryStatus.Active, Inventory(create()).GetInventory(lockedTarget.Id).Status);
        Assert.Equal(lockedTarget.Id, LockOwner(connect, target));
        Check.Error(ErrorCode.InventoryLocked, () => f.Documents(create()).Post(transfer.Id));

        var finished = inventory.Complete(lockedTarget.Id);
        Assert.Single(finished.AdjustmentDocumentIds);
        Assert.Null(LockOwner(connect, target));
        Assert.Equal(other.Id, LockOwner(connect, new StockKey(b.Id, q)));
        documents.Post(transfer.Id);
        Assert.Equal(2m, create().Execute(s => s.Stock.Find(f.Key)!.Quantity));
        Assert.Equal(3m, create().Execute(s => s.Stock.Find(target)!.Quantity));
        inventory.Cancel(other.Id);
        Assert.Null(LockOwner(connect, new StockKey(b.Id, q)));

        object SnapshotState()
        {
            var state = create().Execute(s => new
            {
                Source = s.Stock.Find(f.Key), Destination = s.Stock.Find(target),
                Documents = s.Documents.All().Count, Status = s.Documents.Find(transfer.Id)!.Status,
                Movements = s.Movements.All().Count, Audit = s.Audit.All().Count
            });
            using var connection = connect(); connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM counters WHERE name='document_number'";
            return (state, (long)command.ExecuteScalar()!);
        }
    }

    private sealed record FrozenClock(DateTimeOffset UtcNow) : IClock;

    private static Guid? LockOwner(Func<DbConnection> connect, StockKey key)
    {
        using var connection = connect(); connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT inventory_id FROM inventory_locks WHERE warehouse_id=@w AND product_id=@p";
        foreach (var (name, value) in new[] { ("w", key.WarehouseId), ("p", key.ProductId) })
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        using var reader = command.ExecuteReader();
        return reader.Read() ? reader.GetGuid(0) : null;
    }

    [Fact]
    public Task Sqlite_upgrade_restores_only_active_owners() => WithSqlite((create, connect) =>
    {
        CheckUpgrade(create, connect, () => ((SqliteUnitOfWork)create()).Initialize(), false);
        return Task.CompletedTask;
    }, initialize: false);

    [PostgresFact]
    public Task Postgres_upgrade_restores_only_active_owners() => PostgresTestDatabase.WithSchemaAsync(cs =>
    {
        CheckUpgrade(() => new PostgresUnitOfWork(cs), () => new NpgsqlConnection(cs),
            () => new PostgresUnitOfWork(cs).Initialize(), true);
        return Task.CompletedTask;
    });

    [PostgresFact]
    public Task Postgres_upgrade_waits_for_in_flight_v2_revision() => PostgresTestDatabase.WithSchemaAsync(async cs =>
    {
        DbConnection Connect() => new NpgsqlConnection(cs);
        CreateV2Schema(Connect, true);
        var f = new Fixture(new PostgresUnitOfWork(cs));
        var revision = Guid.NewGuid();
        await using var old = new NpgsqlConnection(cs);
        await old.OpenAsync();
        await using var transaction = await old.BeginTransactionAsync();
        await using (var write = new NpgsqlCommand("""
            INSERT INTO inventories(id,warehouse_id,status,started_at) VALUES(@id,@w,0,0);
            INSERT INTO inventory_lines(inventory_id,product_id,book_quantity,book_value) VALUES(@id,@p,0,0)
            """, old, transaction))
        {
            write.Parameters.AddWithValue("id", revision);
            write.Parameters.AddWithValue("w", f.Key.WarehouseId);
            write.Parameters.AddWithValue("p", f.Key.ProductId);
            await write.ExecuteNonQueryAsync();
        }

        // Do not guess when the new client reaches the migration: only release the
        // old writer once PostgreSQL itself shows that it blocks the upgrade.
        var app = "upgrade_" + Guid.NewGuid().ToString("N");
        var upgradeCs = new NpgsqlConnectionStringBuilder(cs) { ApplicationName = app }.ConnectionString;
        var upgrading = Task.Run(() => new PostgresUnitOfWork(upgradeCs).Initialize());
        bool waiting = false;
        try
        {
            await using var observer = new NpgsqlConnection(cs); await observer.OpenAsync();
            await using var query = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM pg_stat_activity
                              WHERE application_name=@app AND @writer=ANY(pg_blocking_pids(pid)))
                """, observer);
            query.Parameters.AddWithValue("app", app);
            query.Parameters.AddWithValue("writer", old.ProcessID);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!waiting && timer.Elapsed < TimeSpan.FromSeconds(15) && !upgrading.IsCompleted)
            {
                waiting = (bool)(await query.ExecuteScalarAsync())!;
                if (!waiting) await Task.Delay(20);
            }
        }
        finally
        {
            await transaction.CommitAsync();
            await upgrading.WaitAsync(TimeSpan.FromSeconds(15));
        }
        Assert.True(waiting, "The migration did not wait for the in-flight legacy writer.");
        Assert.Equal(revision, LockOwner(Connect, f.Key));
    });

    private static void CreateV2Schema(Func<DbConnection> connect, bool postgres)
    {
        // Build a real v2 DB from its shipped DDL, before the lock-maintenance triggers exist.
        using (var c = connect())
        {
            c.Open();
            using var command = c.CreateCommand();
            var provider = postgres ? typeof(PostgresUnitOfWork) : typeof(SqliteUnitOfWork);
            foreach (var name in new[] { "migrations.001_init.sql", "migrations.002_line_positions.sql" })
            {
                using var reader = new StreamReader(provider.Assembly.GetManifestResourceStream(name)!);
                command.CommandText = reader.ReadToEnd();
                command.ExecuteNonQuery();
            }
            command.CommandText = postgres
                ? "CREATE TABLE schema_migrations(version integer PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now()); INSERT INTO schema_migrations(version) VALUES(1),(2)"
                : "PRAGMA user_version=2";
            command.ExecuteNonQuery();
        }
    }

    private static void CheckUpgrade(Func<IUnitOfWork> create, Func<DbConnection> connect, Action migrate, bool postgres)
    {
        CreateV2Schema(connect, postgres);
        var f = new Fixture(create());
        var inventory = new InventoryService(create(), f, f);
        var a = f.Warehouse.Id;
        var old = inventory.Start(a, [f.Second.Id]);
        inventory.Cancel(old.Id);
        var current = inventory.Start(a, [f.First.Id]);
        Assert.Null(LockOwner(connect, f.Key));
        migrate();
        migrate();
        Assert.Equal(current.Id, LockOwner(connect, f.Key));
        Assert.Null(LockOwner(connect, new StockKey(a, f.Second.Id)));
        var docs = f.Documents(create());
        var draft = docs.Create(DocumentKind.Receipt, a, [new(f.First.Id, 1m, 3m)]);
        Check.Error(ErrorCode.InventoryLocked, () => docs.Post(draft.Id));
        inventory.Cancel(current.Id);
        docs.Post(draft.Id);
    }
}
