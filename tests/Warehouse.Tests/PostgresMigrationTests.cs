using Npgsql;
using Warehouse.Storage.Postgres;

namespace Warehouse.Tests;

internal static class PostgresTestDatabase
{
    public static string? ConnectionString => Environment.GetEnvironmentVariable("WAREHOUSE_PG");

    // Каждый тест получает пустую схему и подключение, у которого она единственная в search_path.
    public static void WithSchema(Action<NpgsqlConnection> test)
    {
        var baseString = ConnectionString!;
        var schema = "t_" + Guid.NewGuid().ToString("N");
        Run(baseString, $"CREATE SCHEMA {schema}");
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(baseString) { SearchPath = schema, Pooling = false };
            using var connection = new NpgsqlConnection(builder.ConnectionString);
            connection.Open();
            test(connection);
        }
        finally
        {
            Run(baseString, $"DROP SCHEMA {schema} CASCADE");
        }
    }

    public static async Task WithSchemaAsync(Func<string, Task> test)
    {
        var baseString = ConnectionString!;
        var schema = "t_" + Guid.NewGuid().ToString("N");
        Run(baseString, $"CREATE SCHEMA {schema}");
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(baseString) { SearchPath = schema, Pooling = false };
            await test(builder.ConnectionString);
        }
        finally
        {
            Run(baseString, $"DROP SCHEMA {schema} CASCADE");
        }
    }

    private static void Run(string connectionString, string sql)
    {
        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (PostgresTestDatabase.ConnectionString is null)
            Skip = "Задайте переменную окружения WAREHOUSE_PG, чтобы запустить тесты PostgreSQL.";
    }
}

public sealed class PostgresMigrationTests
{
    [PostgresFact]
    public void Migrations_create_schema_and_repeat_run_changes_nothing() =>
        PostgresTestDatabase.WithSchema(connection =>
        {
            Migrator.Apply(connection);
            var version = Migrator.ReadVersion(connection);
            Migrator.Apply(connection);

            Assert.True(version >= 1);
            Assert.Equal(version, Migrator.ReadVersion(connection));

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = current_schema() " +
                                  "AND table_name IN ('products','stock','movements','inventory_locks')";
            Assert.Equal(4L, command.ExecuteScalar());
        });

    [PostgresFact]
    public void Audit_rows_cannot_be_changed() =>
        PostgresTestDatabase.WithSchema(connection =>
        {
            Migrator.Apply(connection);
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO audit (id, action, occurred_at) VALUES (gen_random_uuid(), 'a', 1)";
            insert.ExecuteNonQuery();

            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE audit SET action = 'b'";
            Assert.Throws<PostgresException>(() => update.ExecuteNonQuery());
        });
}
