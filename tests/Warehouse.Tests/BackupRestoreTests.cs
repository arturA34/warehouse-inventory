using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using QuestPDF.Infrastructure;
using Warehouse.Backup;
using Warehouse.Desktop.Reports;
using Warehouse.Desktop.Storage;
using Warehouse.Desktop.ViewModels;
using Warehouse.Storage.Postgres;
using Warehouse.Storage.Sqlite;
using Xunit.Abstractions;

namespace Warehouse.Tests;

public sealed class BackupRestoreTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Sqlite_backup_restores_committed_wal_data_while_client_has_an_open_write_transaction()
    {
        using var folder = new TemporaryFolder();
        var source = Path.Combine(folder.Path, "source.sqlite3");
        var archive = Path.Combine(folder.Path, "backup.sqlite3");
        var target = Path.Combine(folder.Path, "restored.sqlite3");
        var work = new SqliteUnitOfWork(SqliteString(source));
        work.Initialize();
        using var writer = new SqliteConnection(SqliteString(source));
        writer.Open();
        using var command = writer.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL";
        Assert.Equal("wal", command.ExecuteScalar());
        using var anchor = new SqliteConnection(SqliteString(source));
        anchor.Open();
        using var readSnapshot = anchor.BeginTransaction(deferred: true);
        using var anchorRead = anchor.CreateCommand();
        anchorRead.Transaction = readSnapshot;
        anchorRead.CommandText = "SELECT count(*) FROM stock";
        Assert.Equal(0L, anchorRead.ExecuteScalar());
        var fixture = new Fixture(work);
        var expected = Capture(work);
        Assert.True(File.Exists(source + "-wal"));
        using var pending = writer.BeginTransaction();
        command.Transaction = pending;
        command.CommandText = "UPDATE stock SET quantity='7'";
        Assert.Equal(1, command.ExecuteNonQuery());

        var snapshot = DateTimeOffset.UtcNow;
        SqliteBackup.Copy(source, archive);
        Assert.Throws<IOException>(() => SqliteBackup.Copy(source, archive));
        var recovery = Stopwatch.StartNew();
        SqliteBackup.Copy(archive, target);
        var restored = new SqliteUnitOfWork(SqliteString(target));
        await Verify(restored, expected, fixture, StorageMode.Sqlite, snapshot, recovery);
    }

    [PostgresFact]
    public async Task Postgres_dump_restores_to_a_new_database_and_opens_the_client()
    {
        using var folder = new TemporaryFolder();
        var archive = Path.Combine(folder.Path, "warehouse.dump");
        var source = "backup_source_" + Guid.NewGuid().ToString("N");
        var target = "backup_restore_" + Guid.NewGuid().ToString("N");
        var config = new NpgsqlConnectionStringBuilder(PostgresTestDatabase.ConnectionString!) { Pooling = false };
        await using var control = new NpgsqlConnection(config.ConnectionString);
        await control.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {source} TEMPLATE template0", control);
        await create.ExecuteNonQueryAsync();
        try
        {
            config.Database = source;
            var work = new PostgresUnitOfWork(config.ConnectionString);
            work.Initialize();
            var fixture = new Fixture(work);
            var expected = Capture(work);
            var backup = new PostgresBackup(Environment.GetEnvironmentVariable("WAREHOUSE_TEST_PG_BIN"), new Dictionary<string, string>
            {
                ["PGHOST"] = config.Host!, ["PGPORT"] = config.Port.ToString(CultureInfo.InvariantCulture), ["PGDATABASE"] = source,
                ["PGUSER"] = config.Username!, ["PGPASSWORD"] = config.Password!, ["PGCONNECT_TIMEOUT"] = "10"
            });
            var snapshot = DateTimeOffset.UtcNow;
            backup.Create(archive);
            var recovery = Stopwatch.StartNew();
            backup.Restore(archive, target);
            config.Database = target;
            var restored = new PostgresUnitOfWork(config.ConnectionString);
            await Verify(restored, expected, fixture, StorageMode.PostgreSql, snapshot, recovery);
        }
        finally
        {
            await using var dropTarget = new NpgsqlCommand($"DROP DATABASE IF EXISTS {target}", control);
            await dropTarget.ExecuteNonQueryAsync();
            await using var dropSource = new NpgsqlCommand($"DROP DATABASE {source}", control);
            await dropSource.ExecuteNonQueryAsync();
        }
    }

    private async Task Verify(IUnitOfWork restored, string expected, Fixture fixture, StorageMode mode, DateTimeOffset snapshot, Stopwatch recovery)
    {
        Assert.Equal(expected, Capture(restored));
        var exporter = new PdfReportExporter(LicenseType.Community);
        var client = new MainViewModel(new DesktopServices(_ => new StorageConnection(restored, fixture, exporter)));
        client.SignIn.SelectedMode = client.SignIn.Modes.Single(choice => choice.Mode == mode);
        client.SignIn.Login = Fixture.Login;
        await client.SignIn.SignInAsync(Fixture.Password);
        Assert.Equal(fixture.UserId, Assert.IsType<WorkspaceViewModel>(client.Screen).Account.UserId);
        recovery.Stop();
        var age = DateTimeOffset.UtcNow - snapshot;
        Assert.InRange(age, TimeSpan.Zero, TimeSpan.FromHours(24));
        Assert.InRange(recovery.Elapsed, TimeSpan.Zero, TimeSpan.FromHours(4));
        output.WriteLine(FormattableString.Invariant($"{mode}: snapshot_age_seconds={age.TotalSeconds:F3}; restore_to_workspace_seconds={recovery.Elapsed.TotalSeconds:F3}"));
    }

    private static string Capture(IUnitOfWork work) => work.Execute(session => JsonSerializer.Serialize(new
    {
        Documents = session.Documents.All().OrderBy(item => item.Id),
        Stock = session.Stock.All().OrderBy(item => item.Key.WarehouseId).ThenBy(item => item.Key.ProductId),
        Movements = session.Movements.All().OrderBy(item => item.Id),
        Audit = session.Audit.All().OrderBy(item => item.Id)
    }));

    private static string SqliteString(string file) => new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString;

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("warehouse-backup-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class Fixture : ICurrentUser, IClock, IPasswordHasher
    {
        public const string Login = "restore-check";
        public const string Password = "temporary-fixture";
        public Guid? UserId { get; } = Guid.NewGuid();
        public DateTimeOffset UtcNow { get; } = DateTimeOffset.UtcNow;

        public Fixture(IUnitOfWork work)
        {
            var warehouse = new WarehouseSite(Guid.NewGuid(), "Основной склад");
            var product = new Product(Guid.NewGuid(), "00123", "000123", "Упаковка", "шт.");
            work.Execute(session =>
            {
                session.Users.Add(new UserAccount(UserId!.Value, Login, Hash(Password), Role.Administrator));
                session.Warehouses.Add(warehouse);
                session.Products.Add(product);
                return true;
            });
            var documents = new DocumentService(work, this, this);
            var receipt = documents.Create(DocumentKind.Receipt, warehouse.Id, [new(product.Id, 3.75m, 5.125m)]);
            documents.Post(receipt.Id);
            var issue = documents.Create(DocumentKind.Issue, warehouse.Id, [new(product.Id, 1.25m)]);
            documents.Post(issue.Id);
            documents.Reverse(issue.Id);
        }

        public string Hash(string password) => $"fixture:{password}";
        public bool Verify(string password, string hash) => Hash(password) == hash;
    }
}
