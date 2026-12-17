using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Warehouse.Desktop;
using Warehouse.Desktop.ViewModels;
using Warehouse.Desktop.Views;

[assembly: AvaloniaTestApplication(typeof(Warehouse.Tests.ScannerInputTests))]

namespace Warehouse.Tests;

public sealed class ScannerInputTests
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());

    [AvaloniaFact]
    public void EnterCountsEachBarcodeOnceAndTheNextScanReplacesRejectedInput()
    {
        var world = new World();
        world.Inventories.Start(world.A.Id, [world.P.Id]);
        var model = new InventoryViewModel(world.Inventories, world.Catalog, world.Documents,
            world.Reports, true, () => { }, _ => { });
        model.Selected = Assert.Single(model.Entries);
        var view = new InventoryView { DataContext = model };
        var window = new Window { Content = view, Width = 1100, Height = 750 };
        try
        {
            window.Show();
            var input = Assert.IsType<TextBox>(view.FindControl<TextBox>("Scanner"));
            Assert.True(input.Focus());

            Scan("123");
            Assert.Contains("штрихкод", model.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Null(Assert.Single(model.Rows).Line.ActualQuantity);
            Scan("00456");
            Assert.Contains("не включён", model.Error);
            Assert.Null(Assert.Single(model.Rows).Line.ActualQuantity);
            Scan("00123");
            Assert.Equal(1m, Assert.Single(model.Rows).Line.ActualQuantity);
            Scan("00123");
            Assert.Equal(2m, Assert.Single(model.Rows).Line.ActualQuantity);
            Assert.Empty(model.Error);
            Assert.Equal("", input.Text);
            Assert.True(input.IsFocused);
        }
        finally { window.Close(); }

        void Scan(string barcode)
        {
            foreach (var digit in barcode) window.KeyTextInput(digit.ToString());
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        }
    }
}
