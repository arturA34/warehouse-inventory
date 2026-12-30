using System.Globalization;
using Microsoft.Data.Sqlite;
using Npgsql;
using QuestPDF.Infrastructure;
using Warehouse.Application;
using Warehouse.Desktop.Reports;
using Warehouse.Domain;
using Warehouse.Storage.Postgres;
using Warehouse.Storage.Sqlite;

namespace Warehouse.Desktop.Storage;

internal sealed class PersistentStorage(Func<string,string?> setting, Func<string,string> secret)
{
    internal static PersistentStorage Production() => new(Environment.GetEnvironmentVariable, OsSecrets.Read);

    public StorageConnection Connect(StorageMode mode) => Open(mode, provision: false);

    private StorageConnection Open(StorageMode mode, bool provision)
    {
        IUnitOfWork work;
        if (mode == StorageMode.Sqlite)
        {
            var path = setting("WAREHOUSE_SQLITE_FILE") ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WarehouseInventory", "warehouse.sqlite");
            if (!Path.IsPathFullyQualified(path)) throw new IOException("Укажите полный путь к базе SQLite.");
            var directory = Path.GetDirectoryName(path) ?? throw new IOException("Некорректный путь к базе SQLite.");
            if (!OperatingSystem.IsWindows())
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else Directory.CreateDirectory(directory);
            var local = new SqliteUnitOfWork(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = provision ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite
            }.ConnectionString);
            local.Initialize();
            work = local;
        }
        else if (mode == StorageMode.PostgreSql)
        {
            var network = new PostgresUnitOfWork(PostgresSettings());
            if (provision) network.Initialize(); // Never run DDL as the ordinary client.
            work = network;
        }
        else throw new ArgumentOutOfRangeException(nameof(mode));
        return new(work, new ArgonPasswords(), new DesktopReportExporter(new ExcelReportExporter(), new PdfReportExporter(LicenseType.Community)));
    }

    internal string PostgresSettings()
    {
        string Required(string key) => !string.IsNullOrWhiteSpace(setting(key)) ? setting(key)! : throw new IOException("Не заданы параметры PostgreSQL.");
        var host = Required("WAREHOUSE_PG_HOST");
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || host.Contains(',') || host.StartsWith('/'))
            throw new IOException("Укажите одно DNS-имя или IP-адрес PostgreSQL.");
        var database = Required("WAREHOUSE_PG_DATABASE");
        var user = Required("WAREHOUSE_PG_USER");
        if (!int.TryParse(setting("WAREHOUSE_PG_PORT") ?? "5432", NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            throw new IOException("Некорректный порт PostgreSQL.");
        var target = $"warehouse-inventory/{host.ToLowerInvariant()}:{port}/{Uri.EscapeDataString(database)}/{Uri.EscapeDataString(user)}";
        var password = secret(target);
        if (string.IsNullOrEmpty(password)) throw new IOException("Отсутствует секрет подключения.");
        return new NpgsqlConnectionStringBuilder {
            Host = host, Port = port, Database = database, Username = user, Password = password,
            GssEncryptionMode = GssEncryptionMode.Disable, SslMode = SslMode.VerifyFull, RootCertificate = setting("WAREHOUSE_PG_CA"),
            PersistSecurityInfo = false, IncludeErrorDetail = false, LogParameters = false,
            SearchPath = "public"
        }.ConnectionString;
    }

    internal void Migrate(StorageMode mode) => Open(mode, provision: true);

    // Only the explicit provisioning command calls this. Never bootstrap from a GUI sign-in.
    internal void Provision(StorageMode mode, string login, string password)
    {
        var storage = Open(mode, provision: true);
        SeedFirstAdministrator(storage, login, password);
    }

    internal static void SeedFirstAdministrator(StorageConnection storage, string login, string password)
    {
        var account = new UserAccount(Guid.NewGuid(), Rules.Text(login), storage.Passwords.Hash(
            !string.IsNullOrWhiteSpace(password) ? password : throw new ArgumentException("Нужен пароль.")), Role.Administrator);
        storage.Work.Execute(session =>
        {
            // Serializable in both providers; two competing inserts cannot both commit.
            if (session.Users.All().Count != 0) throw new InvalidOperationException("База уже содержит пользователей.");
            session.Users.Add(account);
            session.Audit.Add(new AuditEntry(Guid.NewGuid(), account.Id, "InitialAdministratorCreated", account.Id, DateTimeOffset.UtcNow));
            return true;
        });
    }
}
