using System.Text;
using Avalonia;
using Warehouse.Desktop.Storage;

namespace Warehouse.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--demo"])
            return AppBuilder.Configure(() => new App(new DesktopServices(new DemoStorage().Connect, DemoStorage.Notice)))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        if (args.Length == 0) return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        if (args is not (["--provision", "sqlite" or "postgres", _] or ["--migrate", "sqlite" or "postgres"]))
        {
            Console.Error.WriteLine("Использование: --provision sqlite|postgres ЛОГИН, --migrate sqlite|postgres или --demo.");
            return 2;
        }
        try
        {
            var storage = PersistentStorage.Production();
            var mode = args[1] == "sqlite" ? StorageMode.Sqlite : StorageMode.PostgreSql;
            if (args[0] == "--migrate") storage.Migrate(mode);
            else
            {
                if (Console.IsInputRedirected) throw new IOException("Требуется терминал.");
                Console.Error.Write("Пароль первого администратора (ввод скрыт): ");
                var password = new StringBuilder();
                for (;;)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Enter) break;
                    if (key.Key == ConsoleKey.Backspace && password.Length > 0) password.Length--;
                    else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
                }
                Console.Error.WriteLine();
                storage.Provision(mode, args[2], password.ToString());
                password.Clear();
            }
            return 0;
        }
        catch (Exception)
        {
            // Provider exceptions may contain connection details. Never log the exception or arguments.
            Console.Error.WriteLine("Настройка не выполнена. Проверьте конфигурацию, права и состояние базы.");
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
