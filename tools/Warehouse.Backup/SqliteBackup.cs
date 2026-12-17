using Microsoft.Data.Sqlite;

namespace Warehouse.Backup;

internal static class SqliteBackup
{
    public static void Copy(string source, string destination) => BackupFiles.Publish(destination, staging =>
    {
        using var origin = Open(source, SqliteOpenMode.ReadOnly);
        using var copy = Open(staging, SqliteOpenMode.ReadWrite);
        origin.BackupDatabase(copy);
        using var command = copy.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException("SQLite integrity check failed.");
        command.CommandText = "PRAGMA foreign_key_check";
        using var violations = command.ExecuteReader();
        if (violations.Read()) throw new InvalidDataException("SQLite foreign key check failed.");
    });

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var options = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(path), Mode = mode, Pooling = false };
        var connection = new SqliteConnection(options.ConnectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
