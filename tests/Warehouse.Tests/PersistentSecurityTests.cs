using Microsoft.Data.Sqlite;
using Npgsql;
using Warehouse.Desktop.Storage;
using Warehouse.Desktop.ViewModels;
using Warehouse.Storage.Postgres;

namespace Warehouse.Tests;

public sealed class PersistentSecurityTests
{
    [Fact]
    public void PasswordsUseArgon2idAndVerifyAnIndependentVector()
    {
        var hasher = new ArgonPasswords();
        // Produced by libsodium crypto_pwhash(..., ALG_ARGON2ID13), salt bytes 0..15.
        const string vector = "$argon2id$v=19$m=19456,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$Hv2wdWoJZBuXrnz4ouK8zKY8qIr6kN6q6moJAzmEhPE";
        Assert.True(hasher.Verify("warehouse-vector", vector));
        Assert.False(hasher.Verify("other", vector));
        var one = hasher.Hash("пароль");
        var two = hasher.Hash("пароль");
        Assert.NotEqual(one.Split('$')[4], two.Split('$')[4]);
        Assert.True(new ArgonPasswords().Verify("пароль", one));
        Assert.False(hasher.Verify("пароль", vector.Replace("19456", "999999999")));
        Assert.False(hasher.Verify("пароль", one.Replace('$', ':')));
        Assert.False(hasher.Verify("пароль", Convert.ToBase64String(new byte[48])));
    }

    [Fact]
    public async Task DesktopSqlitePersistsFiveFailuresAcrossFreshClients()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            PersistentStorage New() => new(key => key == "WAREHOUSE_SQLITE_FILE" ? Path.Combine(dir.FullName,"stock.db") : null,
                _ => throw new InvalidOperationException());
            const string login = "a'quoted"; // bound as data in the SQL provider
            var empty = New();
            empty.Migrate(StorageMode.Sqlite);
            var view = new MainViewModel(new DesktopServices(empty.Connect));
            view.SignIn.Login = login;
            await view.SignIn.SignInAsync("demo");
            Assert.Same(view.SignIn, view.Screen);
            empty.Provision(StorageMode.Sqlite, login, "secret1");
            var good = new MainViewModel(new DesktopServices(New().Connect));
            good.SignIn.Login = login;
            await good.SignIn.SignInAsync("secret1");
            Assert.IsType<WorkspaceViewModel>(good.Screen);
            AssertLockout(() => New().Connect(StorageMode.Sqlite), login);
        }
        finally { SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }

    [PostgresFact]
    public async Task PostgresCompetingBootstrapAndLockoutPersist() =>
        await PostgresTestDatabase.WithSchemaAsync(async cs =>
        {
            new PostgresUnitOfWork(cs).Initialize();
            var tag = "warehouse-bootstrap-" + Guid.NewGuid().ToString("N");
            var writers = new NpgsqlConnectionStringBuilder(cs) { ApplicationName = tag }.ConnectionString;
            StorageConnection New() => new(new PostgresUnitOfWork(writers), new ArgonPasswords(), null!);
            // SHARE permits both empty reads but stalls both INSERTs until we observe the two writers.
            await using var holder = new NpgsqlConnection(cs);
            await holder.OpenAsync();
            await using var hold = await holder.BeginTransactionAsync();
            await using var block = new NpgsqlCommand("LOCK TABLE users IN SHARE MODE", holder, hold);
            await block.ExecuteNonQueryAsync();
            var competing = Compete(New);
            await using var observer = new NpgsqlConnection(cs);
            await observer.OpenAsync();
            await using var waiters = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE application_name = @tag AND @pid = ANY(pg_blocking_pids(pid))", observer);
            waiters.Parameters.AddWithValue("tag", tag);
            waiters.Parameters.AddWithValue("pid", holder.ProcessID);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while ((long)(await waiters.ExecuteScalarAsync())! != 2)
                {
                    Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), "Both first-admin inserts must be pending.");
                    await Task.Delay(20);
                }
            }
            finally { await hold.CommitAsync(); }
            Assert.Single(await competing, x => x);
            var owner = AssertSingleOwner(New());
            AssertLockout(New, owner.Login);
        });

    [Fact]
    public async Task SqlitePermitsExactlyOneBootstrapFromTwoClients()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var storage = new PersistentStorage(key => key == "WAREHOUSE_SQLITE_FILE" ? Path.Combine(dir.FullName,"race.db") : null,
                _ => throw new InvalidOperationException());
            storage.Migrate(StorageMode.Sqlite);
            StorageConnection New() => storage.Connect(StorageMode.Sqlite);
            Assert.Single(await Compete(New), x => x);
            AssertSingleOwner(New());
        }
        finally { SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }

    private static async Task<bool[]> Compete(Func<StorageConnection> open)
    {
        // Rendezvous before opening writer transactions; never wait inside SQLite's single-writer region.
        using var start = new Barrier(2);
        return await Task.WhenAll(new[] { "ownerA", "ownerB" }.Select(login => Task.Run(() =>
        {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            try { PersistentStorage.SeedFirstAdministrator(open(), login, "secret1"); return true; }
            catch (Exception ex) when (ex is ConcurrencyConflictException or InvalidOperationException) { return false; }
        })));
    }

    private static UserAccount AssertSingleOwner(StorageConnection storage)
    {
        var owner = Assert.Single(storage.Work.Execute(s => s.Users.All()));
        Assert.Equal(Role.Administrator, owner.Role);
        var audit = Assert.Single(storage.Work.Execute(s => s.Audit.All()));
        Assert.Equal("InitialAdministratorCreated", audit.Action);
        Assert.Equal(owner.Id, audit.ActorId);
        return owner;
    }

    private static void AssertLockout(Func<StorageConnection> open, string login)
    {
        AccountService Fresh()
        {
            var storage = open();
            return new AccountService(storage.Work, new TestIdentity(), new TestClock(), storage.Passwords);
        }
        Assert.Equal(ErrorCode.InvalidCredentials, Assert.Throws<WarehouseException>(() => Fresh().SignIn("not-the-login", "secret1")).Code);
        var first = Fresh();
        for (int i = 0; i < 4; i++)
            Assert.Equal(ErrorCode.InvalidCredentials, Assert.Throws<WarehouseException>(() => first.SignIn(login,"no")).Code);
        Assert.Equal(ErrorCode.AccountLocked, Assert.Throws<WarehouseException>(() => Fresh().SignIn(login,"no")).Code);
        Assert.Equal(ErrorCode.AccountLocked, Assert.Throws<WarehouseException>(() => Fresh().SignIn(login,"secret1")).Code);
        Assert.Equal(5, open().Work.Execute(s => s.Users.ByLogin(login)!.FailedAttempts));
    }

    [Fact]
    public void NetworkConfigurationRejectsSocketHostsAndMissingSecrets()
    {
        var settings = new Dictionary<string,string> { ["WAREHOUSE_PG_HOST"] = "/tmp", ["WAREHOUSE_PG_DATABASE"] = "stock", ["WAREHOUSE_PG_USER"] = "worker" };
        var storage = new PersistentStorage(settings.GetValueOrDefault, _ => "");
        Assert.Throws<IOException>(() => storage.Connect(StorageMode.PostgreSql));
        settings["WAREHOUSE_PG_HOST"] = "localhost";
        Assert.Throws<IOException>(() => storage.Connect(StorageMode.PostgreSql));
    }

    [SecurityFixtureFact("WAREHOUSE_TLS_TEST_CA")]
    public void RealTlsAndLeastPrivilege()
    {
        var cfg = new Dictionary<string,string> {
            ["WAREHOUSE_PG_HOST"] = "localhost", ["WAREHOUSE_PG_PORT"] = Environment.GetEnvironmentVariable("WAREHOUSE_TLS_TEST_PORT")!,
            ["WAREHOUSE_PG_DATABASE"] = "warehouse_security", ["WAREHOUSE_PG_USER"] = "inventory_client",
            ["WAREHOUSE_PG_CA"] = Environment.GetEnvironmentVariable("WAREHOUSE_TLS_TEST_CA")!
        };
        var storage = new PersistentStorage(cfg.GetValueOrDefault, _ => "fixture-database-password");
        using var conn = new NpgsqlConnection(storage.PostgresSettings());
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()";
        Assert.Equal(true, cmd.ExecuteScalar());
        cmd.CommandText = "CREATE TABLE forbidden_ddl(id integer)";
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Assert.Throws<PostgresException>(() => cmd.ExecuteNonQuery()).SqlState);
        // Fixture has been migrated with an owner; ordinary desktop login uses DML only.
        const string login = "runtime'admin";
        var connection = storage.Connect(StorageMode.PostgreSql);
        PersistentStorage.SeedFirstAdministrator(connection, login, "secret1");
        var actor = new TestIdentity();
        var clock = new TestClock();
        var account = new AccountService(connection.Work, actor, clock, connection.Passwords).SignIn(login, "secret1");
        Assert.Equal(Role.Administrator, account.Role);
        actor.UserId = account.UserId;
        var catalog = new CatalogService(connection.Work, actor, clock);
        var site = catalog.CreateWarehouse("TLS fixture");
        var product = catalog.CreateProduct("TLS-1", "00001", "Товар", "шт.");
        var revisions = new InventoryService(connection.Work, actor, clock);
        var revision = revisions.Start(site.Id, [product.Id]);
        revisions.Count(revision.Id, product.Id, 2, 5);
        var completed = revisions.Complete(revision.Id);
        Assert.Equal(InventoryStatus.Completed, completed.Status);
        Assert.Equal(2, connection.Work.Execute(s => s.Stock.Find(new StockKey(site.Id, product.Id))!.Quantity));

        cfg["WAREHOUSE_PG_HOST"] = "127.0.0.1"; // fixture certificate has only DNS:localhost
        using var wrongName = new NpgsqlConnection(storage.PostgresSettings());
        Assert.Throws<NpgsqlException>(wrongName.Open);
        cfg["WAREHOUSE_PG_HOST"] = "localhost";
        cfg.Remove("WAREHOUSE_PG_CA"); // ephemeral CA is not in the host trust store
        using var untrusted = new NpgsqlConnection(storage.PostgresSettings());
        Assert.Throws<NpgsqlException>(untrusted.Open);
    }

    [SecurityFixtureFact("WAREHOUSE_SECRET_TEST_TARGET")]
    public void LinuxVaultReadsOnlyTheIsolatedFixture()
    {
        var target = Environment.GetEnvironmentVariable("WAREHOUSE_SECRET_TEST_TARGET")!;
        Assert.Equal("fixture-only-database-password", OsSecrets.Read(target));
        Assert.Throws<IOException>(() => OsSecrets.Read(target + "-missing"));
    }
}

public sealed class SecurityFixtureFactAttribute : FactAttribute
{
    public SecurityFixtureFactAttribute(string key)
    {
        if (Environment.GetEnvironmentVariable(key) is null) Skip = $"Set up isolated fixture ({key}); see docs/security.md.";
    }
}
