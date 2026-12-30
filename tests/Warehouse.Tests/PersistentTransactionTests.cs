using System.Data.Common;
using Microsoft.Data.Sqlite;
using Warehouse.Storage.Postgres;
using Warehouse.Storage.Sqlite;

namespace Warehouse.Tests;

public sealed partial class PersistentTransactionTests
{
    [Fact]
    public async Task Sqlite_transactions() => await WithSqlite(async (create, connect) =>
    {
        RoundTrip(create, connect);
        await ConcurrentIssues(create);
    });

    [PostgresFact]
    public async Task Postgres_transactions() => await PostgresTestDatabase.WithSchemaAsync(async connectionString =>
    {
        IUnitOfWork Create() => new PostgresUnitOfWork(connectionString);
        ((PostgresUnitOfWork)Create()).Initialize();
        RoundTrip(Create, () => new Npgsql.NpgsqlConnection(connectionString));
        await ConcurrentIssues(Create, forceConflictingSnapshots: true);
    });

    private static async Task WithSqlite(Func<Func<IUnitOfWork>, Func<DbConnection>, Task> test, bool initialize = true)
    {
        var path = Path.Combine(Path.GetTempPath(), $"warehouse-{Guid.NewGuid():N}.sqlite3");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;
        var work = new SqliteUnitOfWork(connectionString);
        try
        {
            if (initialize) work.Initialize();
            await test(() => new SqliteUnitOfWork(connectionString), () => new SqliteConnection(connectionString));
        }
        finally { File.Delete(path); }
    }

    private static void RoundTrip(Func<IUnitOfWork> create, Func<DbConnection> connect)
    {
        var work = create();
        var fixture = new Fixture(work);
        var documents = fixture.Documents(work);
        var receipt = documents.Post(documents.Create(DocumentKind.Receipt, fixture.Warehouse.Id,
            [new(fixture.First.Id, 2.5m, 1.2345678901234567890123456789m)]).Id);
        var draft = documents.Create(DocumentKind.Issue, fixture.Warehouse.Id,
            [new(fixture.First.Id, 1m), new(fixture.Second.Id, 1m)]);
        var savedAudit = work.Execute(s => s.Audit.All().Count);

        Check.Error(ErrorCode.InsufficientStock, () => documents.Post(draft.Id));

        var reopened = create();
        var reader = fixture.Documents(reopened);
        Assert.Equal(DocumentStatus.Draft, reader.GetDocument(draft.Id).Status);
        Assert.Equal(draft.Lines, reader.GetDocument(draft.Id).Lines);
        Assert.Equal(receipt.Lines, reader.GetDocument(receipt.Id).Lines);
        Assert.Equal(2.5m, reopened.Execute(s => s.Stock.Find(fixture.Key)!.Quantity));
        Assert.Single(reopened.Execute(s => s.Movements.All()));
        Assert.Equal(savedAudit, reopened.Execute(s => s.Audit.All().Count));

        var issued = reader.Post(draft.Id, [new(fixture.First.Id, 1m)]);
        Assert.Equal(receipt.Number!.Value + 1, issued.Number);
        var reversed = reader.Reverse(issued.Id);
        Assert.Equal(DocumentStatus.Reversed, documents.GetDocument(issued.Id).Status);
        Assert.Equal(reversed.ReversedAt, documents.GetDocument(issued.Id).ReversedAt);
        Assert.Equal(2.5m, work.Execute(s => s.Stock.Find(fixture.Key)!.Quantity));
        var movements = reopened.Execute(s => s.Movements.All()).Where(m => m.DocumentId == issued.Id).ToArray();
        var original = Assert.Single(movements, m => m.ReversesMovementId is null);
        Assert.Equal(original.Id, Assert.Single(movements, m => m.ReversesMovementId is not null).ReversesMovementId);
        Assert.Single(reopened.Execute(s => s.Audit.All()), a => a.Action == "DocumentPosted" && a.EntityId == issued.Id);
        Assert.Single(reopened.Execute(s => s.Audit.All()), a => a.Action == "DocumentReversed" && a.EntityId == issued.Id);

        var inventories = new InventoryService(work, fixture, fixture);
        var inventory = inventories.Start(fixture.Warehouse.Id, [fixture.First.Id, fixture.Second.Id]);
        inventories.Count(inventory.Id, fixture.First.Id, 1m);
        inventories.Count(inventory.Id, fixture.Second.Id, 1m, 2.75m);
        var completed = inventories.Complete(inventory.Id);
        var restored = new InventoryService(reopened, fixture, fixture).GetInventory(inventory.Id);
        Assert.Equal(InventoryStatus.Completed, restored.Status);
        Assert.Equal(completed.Lines, restored.Lines);
        Assert.Equal(completed.AdjustmentDocumentIds, restored.AdjustmentDocumentIds);

        using var connection = connect();
        connection.Open();
        foreach (var statement in new[] { "UPDATE movements SET value=value", "DELETE FROM audit" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = statement;
            Assert.ThrowsAny<DbException>(() => command.ExecuteNonQuery());
        }
    }

    private static async Task ConcurrentIssues(Func<IUnitOfWork> create, bool forceConflictingSnapshots = false)
    {
        var work = create();
        var fixture = new Fixture(work);
        var documents = fixture.Documents(work);
        var receipt = documents.Post(documents.Create(DocumentKind.Receipt, fixture.Warehouse.Id, [new(fixture.First.Id, 1m, 9.5m)]).Id);
        var drafts = Enumerable.Range(0, 2).Select(_ => documents.Create(DocumentKind.Issue, fixture.Warehouse.Id, [new(fixture.First.Id, 1m)])).ToArray();
        using var start = new Barrier(2);
        using var snapshots = new Barrier(2);
        var callers = drafts.Select(_ => new ObservedWork(create(), forceConflictingSnapshots ? snapshots : null, fixture.Key)).ToArray();
        var results = await Task.WhenAll(drafts.Select((draft, index) => Task.Run(() =>
        {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(15)));
            try { fixture.Documents(callers[index]).Post(draft.Id); return (ErrorCode?)null; }
            catch (WarehouseException error) { return error.Code; }
        })));
        Assert.Single(results, result => result is null);
        Assert.Single(results, result => result == ErrorCode.InsufficientStock);
        if (forceConflictingSnapshots) Assert.Equal(1, callers.Sum(caller => caller.Conflicts));
        Assert.Equal(0m, work.Execute(s => s.Stock.Find(fixture.Key)!.Quantity));
        var ids = drafts.Select(draft => draft.Id).ToHashSet();
        Assert.Equal(receipt.Number!.Value + 1, Assert.Single(documents.List(), d => ids.Contains(d.Id) && d.Status == DocumentStatus.Posted).Number);
        Assert.Single(work.Execute(s => s.Movements.All()), movement => ids.Contains(movement.DocumentId));
        Assert.Single(work.Execute(s => s.Audit.All()), audit => audit.Action == "DocumentPosted" && audit.EntityId is { } id && ids.Contains(id));
    }

    private sealed class ObservedWork(IUnitOfWork work, Barrier? snapshots, StockKey key) : IUnitOfWork
    {
        private bool first = true;
        public int Conflicts { get; private set; }

        public T Execute<T>(Func<IWarehouseSession, T> operation)
        {
            try
            {
                return work.Execute(session =>
                {
                    if (first && snapshots is not null)
                    {
                        first = false;
                        session.Stock.Find(key);
                        Assert.True(snapshots.SignalAndWait(TimeSpan.FromSeconds(15)));
                    }
                    return operation(session);
                });
            }
            catch (ConcurrencyConflictException)
            {
                Conflicts++;
                throw;
            }
        }
    }

    private sealed class Fixture : ICurrentUser, IClock
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public DateTimeOffset UtcNow { get; } = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(123);
        public WarehouseSite Warehouse { get; } = new(Guid.NewGuid(), $"Склад {Guid.NewGuid():N}");
        public Product First { get; } = NewProduct("Первая позиция");
        public Product Second { get; } = NewProduct("Последняя позиция");
        public StockKey Key => new(Warehouse.Id, First.Id);

        public Fixture(IUnitOfWork work) => work.Execute(s =>
        {
            s.Users.Add(new UserAccount(UserId!.Value, Guid.NewGuid().ToString("N"), "test-hash", Role.Administrator));
            s.Warehouses.Add(Warehouse);
            s.Products.Add(First);
            s.Products.Add(Second);
            return true;
        });

        public DocumentService Documents(IUnitOfWork work) => new(work, this, this);

        private static Product NewProduct(string name) => new(Guid.NewGuid(), Guid.NewGuid().ToString("N"), $"00{Guid.NewGuid():N}", name, "шт.");
    }
}
