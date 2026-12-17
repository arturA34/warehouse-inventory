using System.Diagnostics;
using Warehouse.Backup;

try
{
    var started = DateTimeOffset.UtcNow;
    var elapsed = Stopwatch.StartNew();
    switch (args)
    {
        case ["sqlite", "backup", var source, var directory]:
            var sqliteArchive = BackupFiles.DailyPath(directory, "warehouse-sqlite", ".sqlite3", started);
            SqliteBackup.Copy(source, sqliteArchive);
            Console.WriteLine(sqliteArchive);
            break;
        case ["sqlite", "restore", var archive, var target]:
            SqliteBackup.Copy(archive, target);
            Console.WriteLine(Path.GetFullPath(target));
            break;
        case ["postgres", "backup", var directory]:
            var postgresArchive = BackupFiles.DailyPath(directory, "warehouse-postgres", ".dump", started);
            new PostgresBackup().Create(postgresArchive);
            Console.WriteLine(postgresArchive);
            break;
        case ["postgres", "restore", var archive, var newDatabase]:
            new PostgresBackup().Restore(archive, newDatabase);
            Console.WriteLine(newDatabase);
            break;
        default:
            Console.Error.WriteLine("""
                Warehouse.Backup sqlite backup <source.sqlite3> <backup-directory>
                Warehouse.Backup sqlite restore <backup.sqlite3> <new.sqlite3>
                Warehouse.Backup postgres backup <backup-directory>
                Warehouse.Backup postgres restore <backup.dump> <new-database>
                """);
            return 2;
    }
    Console.WriteLine(FormattableString.Invariant($"started_utc={started:O} elapsed_seconds={elapsed.Elapsed.TotalSeconds:F3}"));
    return 0;
}
catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or
    UnauthorizedAccessException or System.ComponentModel.Win32Exception or Microsoft.Data.Sqlite.SqliteException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
