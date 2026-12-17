using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Warehouse.Backup;

internal sealed partial class PostgresBackup(string? binaryDirectory = null, IReadOnlyDictionary<string, string>? environment = null)
{
    private readonly string? binaries = binaryDirectory ?? Environment.GetEnvironmentVariable("WAREHOUSE_PG_BIN");

    public void Create(string archive)
    {
        if (string.IsNullOrWhiteSpace(Variable("PGSERVICE")) && string.IsNullOrWhiteSpace(Variable("PGDATABASE")))
            throw new InvalidOperationException("Select the PostgreSQL source with PGSERVICE or PGDATABASE.");
        BackupFiles.Publish(archive, staging => Run("pg_dump", "--no-password", "--format=custom", "--file", staging));
    }

    public void Restore(string archive, string database)
    {
        if (!DatabaseName().IsMatch(database)) throw new ArgumentException("Use a new database name of 1–63 lowercase ASCII letters, digits or underscores, starting with a letter.");
        archive = Path.GetFullPath(archive);
        if (!File.Exists(archive)) throw new FileNotFoundException("PostgreSQL backup was not found.", archive);

        Run("pg_restore", ["--list", archive], discardOutput: true);
        Run("createdb", "--no-password", "--maintenance-db=postgres", "--template=template0", database);
        Run("pg_restore", "--no-password", "--single-transaction", "--exit-on-error", "--no-owner", "--no-privileges",
            "--dbname", database, archive);
    }

    private void Run(string program, params string[] arguments) => Run(program, arguments, discardOutput: false);

    private string? Variable(string name) => environment?.GetValueOrDefault(name) ?? Environment.GetEnvironmentVariable(name);

    private void Run(string program, string[] arguments, bool discardOutput)
    {
        var executable = OperatingSystem.IsWindows() ? program + ".exe" : program;
        var options = new ProcessStartInfo
        {
            FileName = string.IsNullOrEmpty(binaries) ? executable : Path.Combine(binaries, executable),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = discardOutput
        };
        foreach (var argument in arguments) options.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (name, value) in environment) options.Environment[name] = value;

        using var process = Process.Start(options) ?? throw new InvalidOperationException($"Unable to start {program}.");
        if (discardOutput) process.StandardOutput.BaseStream.CopyTo(Stream.Null);
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException($"{program} failed with exit code {process.ExitCode}.");
    }

    [GeneratedRegex("\\A[a-z][a-z0-9_]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseName();
}
