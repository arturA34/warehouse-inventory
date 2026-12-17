using System.Globalization;
using System.Reflection;
using Npgsql;

namespace Warehouse.Storage.Postgres;

internal static class Migrator
{
    private const string Folder = "migrations.";
    // Общая блокировка на всю базу: два клиента не накатывают миграции одновременно.
    private const string Lock = "SELECT pg_advisory_lock(7214001)";
    private const string Unlock = "SELECT pg_advisory_unlock(7214001)";

    public static void Apply(NpgsqlConnection connection)
    {
        Execute(connection, Lock);
        try
        {
            Execute(connection, "CREATE TABLE IF NOT EXISTS schema_migrations (" +
                "version integer PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())");
            var current = ReadVersion(connection);
            var assembly = Assembly.GetExecutingAssembly();
            var migrations = assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith(Folder, StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal))
                .Select(name => (Name: name, Version: ParseVersion(name)))
                .OrderBy(item => item.Version)
                .ToArray();

            foreach (var (name, version) in migrations.Where(item => item.Version > current))
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                using var reader = new StreamReader(stream);
                var sql = reader.ReadToEnd();

                // DDL в PostgreSQL транзакционный: при ошибке миграция откатывается целиком.
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.ExecuteNonQuery();
                command.CommandText = "INSERT INTO schema_migrations (version) VALUES (@version)";
                command.Parameters.AddWithValue("version", version);
                command.ExecuteNonQuery();
                transaction.Commit();
            }
        }
        finally
        {
            Execute(connection, Unlock);
        }
    }

    public static int ReadVersion(NpgsqlConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void Execute(NpgsqlConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static int ParseVersion(string resourceName)
    {
        // migrations.001_init.sql -> 1
        var file = resourceName[Folder.Length..];
        return int.Parse(file[..file.IndexOf('_', StringComparison.Ordinal)], CultureInfo.InvariantCulture);
    }
}