namespace Warehouse.Desktop.Reports;

internal static class ReportFileWriter
{
    public static async Task SaveAsync(string path, Func<Stream, ValueTask> write)
    {
        var target = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(target) ?? throw new IOException("Не указан каталог отчёта.");
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.partial");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var stream = new FileStream(temporary, options);
        try
        {
            await using (stream)
            {
                await write(stream);
                if (stream.Length == 0) throw new InvalidDataException("Пустой файл отчёта.");
            }
            // Старая версия остаётся на месте до успешного закрытия нового файла.
            if (File.Exists(target)) File.Replace(temporary, target, null);
            else File.Move(temporary, target);
        }
        finally { File.Delete(temporary); }
    }
}
