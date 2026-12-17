using System.Globalization;

namespace Warehouse.Backup;

internal static class BackupFiles
{
    public static string DailyPath(string directory, string prefix, string extension, DateTimeOffset started) =>
        Path.GetFullPath(Path.Combine(directory, prefix + "-" + started.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture) + extension));

    public static void Publish(string target, Action<string> write)
    {
        var path = Path.GetFullPath(target);
        if (File.Exists(path)) throw new IOException($"Destination already exists: {path}");
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!).FullName;
        var staging = Path.Combine(directory, $".{Guid.NewGuid():N}.partial");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (new FileStream(staging, options)) { }
        try
        {
            write(staging);
            if (new FileInfo(staging).Length == 0) throw new InvalidDataException("The backup contains no data.");
            using (var file = new FileStream(staging, FileMode.Open, FileAccess.Write)) file.Flush(flushToDisk: true);
            File.Move(staging, path);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}
