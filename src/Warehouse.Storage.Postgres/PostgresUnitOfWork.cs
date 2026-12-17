using Npgsql;
using Warehouse.Application;

namespace Warehouse.Storage.Postgres;

public sealed class PostgresUnitOfWork : IUnitOfWork
{
    private readonly string connectionString;
    private readonly SqlUnitOfWork work;

    public PostgresUnitOfWork(string connectionString)
    {
        this.connectionString = connectionString;
        work = new SqlUnitOfWork(Connect, error => error is PostgresException sql &&
            sql.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.UniqueViolation);
    }

    public void Initialize()
    {
        using var connection = Connect();
        connection.Open();
        Migrator.Apply(connection);
    }

    public T Execute<T>(Func<IWarehouseSession, T> operation) => work.Execute(operation);

    private NpgsqlConnection Connect() => new(connectionString);
}
