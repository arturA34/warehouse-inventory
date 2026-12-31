using System.Data;
using System.Diagnostics;
using System.Data.Common;
using System.Globalization;
using Warehouse.Application;

namespace Warehouse.Storage;

internal sealed class SqlUnitOfWork(Func<DbConnection> connect, Func<DbException, bool> isConflict, bool sqlite = false,
    Func<DbConnection, DbTransaction>? beginRead = null) : IUnitOfWork
{
    public T Execute<T>(Func<IWarehouseSession, T> operation) => InTransaction(operation, readOnly: false);
    public T Read<T>(Func<IWarehouseSession, T> operation) => InTransaction(operation, readOnly: true);

    private T InTransaction<T>(Func<IWarehouseSession, T> operation, bool readOnly)
    {
        ArgumentNullException.ThrowIfNull(operation);
        try
        {
            using var connection = connect();
            connection.Open();
            using var transaction = readOnly && beginRead != null ? beginRead(connection) : connection.BeginTransaction(IsolationLevel.Serializable);
            var result = operation(new SqlSession(new SqlCommands(transaction, sqlite)));
            transaction.Commit();
            return result;
        }
        catch (DbException error) when (isConflict(error))
        {
            throw new ConcurrencyConflictException();
        }
    }
}

internal readonly record struct SqlValue(DbType Type, object? Value)
{
    public static implicit operator SqlValue(Guid? value) => new(DbType.Guid, value);
    public static implicit operator SqlValue(string value) => new(DbType.String, value);
    public static implicit operator SqlValue(bool value) => new(DbType.Boolean, value);
    public static implicit operator SqlValue(int value) => new(DbType.Int32, value);
    public static implicit operator SqlValue(long? value) => new(DbType.Int64, value);
    public static implicit operator SqlValue(decimal? value) => new(DbType.Decimal, value);
    public static implicit operator SqlValue(DateTimeOffset? value) => new(DbType.Int64, value?.UtcTicks);
}

internal sealed class SqlCommands(DbTransaction transaction, bool sqlite)
{
    private static readonly ActivitySource QuerySource = new("Warehouse.Storage.Queries");

    public List<T> Query<T>(string sql, Func<DbDataReader, T> read, params SqlValue[] values)
    {
        var result = new List<T>();
        Visit(sql, reader => result.Add(read(reader)), values);
        return result;
    }

    public void Visit(string sql, Action<DbDataReader> visit, params SqlValue[] values)
    {
        using var activity = QuerySource.StartActivity("read");
        activity?.SetTag("db.query.text", sql); // Parameterized statement, never parameter values.
        using var command = Create(sql, values);
        using var reader = command.ExecuteReader();
        while (reader.Read()) visit(reader);
    }

    public int Execute(string sql, params SqlValue[] values)
    {
        using var command = Create(sql, values);
        return command.ExecuteNonQuery();
    }

    public long Int64(string sql)
    {
        using var command = Create(sql, []);
        return command.ExecuteScalar() is long result ? result : throw new InvalidDataException("Missing counter.");
    }

    private DbCommand Create(string sql, SqlValue[] values)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var index = 0; index < values.Length; index++)
        {
            var (type, value) = values[index];
            var parameter = command.CreateParameter();
            parameter.ParameterName = "p" + index.ToString(CultureInfo.InvariantCulture);
            // SQLite stores decimals as text to preserve the full .NET decimal range and precision.
            if (sqlite && type == DbType.Decimal)
            {
                type = DbType.String;
                value = ((decimal?)value)?.ToString(CultureInfo.InvariantCulture);
            }
            parameter.DbType = type;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        return command;
    }
}

internal static class SqlReader
{
    public static Guid? NullableId(this DbDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetGuid(ordinal);
    public static long? NullableNumber(this DbDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetInt64(ordinal);
    public static decimal? NullableDecimal(this DbDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetDecimal(ordinal);
    public static DateTimeOffset Time(this DbDataReader row, int ordinal) => new(row.GetInt64(ordinal), TimeSpan.Zero);
    public static DateTimeOffset? NullableTime(this DbDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.Time(ordinal);
}
