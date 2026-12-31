using Microsoft.Data.Sqlite;
using Warehouse.Application;

namespace Warehouse.Storage.Sqlite;

public sealed class SqliteUnitOfWork : IUnitOfWork
{
    private readonly string connectionString;
    private readonly SqlUnitOfWork work;

    public SqliteUnitOfWork(string connectionString)
    {
        this.connectionString = new SqliteConnectionStringBuilder(connectionString) { ForeignKeys = true }.ConnectionString;
        work = new SqlUnitOfWork(Connect, error => error is SqliteException sql &&
            (sql.SqliteErrorCode is 5 or 6 || sql.SqliteExtendedErrorCode is 1555 or 2067), sqlite: true,
            beginRead: c => ((SqliteConnection)c).BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: true));
    }

    public void Initialize()
    {
        using var connection = Connect();
        connection.Open();
        Migrator.Apply(connection);
    }

    public T Execute<T>(Func<IWarehouseSession, T> operation) => work.Execute(operation);

    public T Read<T>(Func<IWarehouseSession, T> query) => work.Read(query);

    private SqliteConnection Connect() => new(connectionString);
}
