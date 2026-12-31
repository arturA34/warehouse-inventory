using Warehouse.Storage.Postgres;

namespace Warehouse.Tests;

public sealed partial class PersistentTransactionTests
{
    [Fact]
    public Task Sqlite_search_keeps_ordinal_paging_and_count() =>
        WithSqlite((create, _) => CheckSearch(create()));

    [Fact]
    public Task Sqlite_catalog_reads_committed_snapshot_during_reserved_writer() =>
        WithSqlite((create, connect) =>
        {
            var fixture = new Fixture(create());
            using var holder = (Microsoft.Data.Sqlite.SqliteConnection)connect();
            holder.Open();
            using var tx = holder.BeginTransaction(deferred: false);
            using var cmd = holder.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE products SET name='uncommitted'";
            cmd.ExecuteNonQuery();
            var reader = new Warehouse.Storage.Sqlite.SqliteUnitOfWork(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(holder.ConnectionString) { DefaultTimeout = 1 }.ToString());
            var catalog = new CatalogService(reader, fixture, fixture);
            Assert.Equal(fixture.First.Name, catalog.FindByBarcode(fixture.First.Barcode).Name);
            Assert.Empty(catalog.Search("uncommitted").Items);
            return Task.CompletedTask;
        });

    [PostgresFact]
    public Task Postgres_search_keeps_ordinal_paging_and_count() =>
        PostgresTestDatabase.WithSchemaAsync(cs =>
        {
            var work = new PostgresUnitOfWork(cs);
            work.Initialize();
            return CheckSearch(work);
        });

    static Task CheckSearch(IUnitOfWork work)
    {
        var products = new[]
        {
            new Product(Guid.NewGuid(), "b-09","AAa-09", "Ёж-09%_\\", "шт", true),
            new Product(Guid.NewGuid(), "A-09","B-09", "Мёд-09", "кг", true),
            new Product(Guid.NewGuid(), "Ю-09","Archived", "Ёж-09", "шт", false),
            new Product(Guid.NewGuid(), "ячейка","C", "Шкаф", "шт", true)
        };
        work.Execute(s =>
        {
            foreach (var p in products) s.Products.Add(p);
            foreach (var q in new[] { "", "-09", "ёЖ", "Ё", "ю-09", "шкАф", "АА", "AAa", "aaa", "%_\\", "none" })
            foreach (var archived in new[] { false, true })
            foreach (var skip in new[] { 0, 1, int.MaxValue })
            {
                var expected = products.Where(p => (archived || p.IsActive) &&
                    (p.Sku.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                     p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                     p.Barcode.Contains(q, StringComparison.Ordinal)))
                    .OrderBy(p => p.Sku, StringComparer.Ordinal).ThenBy(p => p.Id).ToList();
                var result = s.Products.Search(q, archived, skip, 2);
                Assert.Equal(expected.Count, result.Total);
                Assert.Equal(expected.Skip(skip).Take(2).Select(p => p.Id), result.Items.Select(p => p.Id));
            }
            return true;
        });
        return Task.CompletedTask;
    }
}
