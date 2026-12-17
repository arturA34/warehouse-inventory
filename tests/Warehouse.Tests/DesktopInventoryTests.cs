using Warehouse.Desktop.ViewModels;
using Warehouse.Domain;

namespace Warehouse.Tests;

public sealed class DesktopInventoryTests
{
    [Fact]
    public void PendingManualZeroCannotBeOverwrittenByScanOrIgnoredByCompletion()
    {
        var world = new World();
        world.Receipt(3m, 4m);
        var session = world.Inventories.Start(world.A.Id, [world.P.Id]);
        world.Inventories.Count(session.Id, world.P.Id, 3m);
        var model = Open(world, _ => { });
        model.Selected = Assert.Single(model.Entries);
        model.CurrentRow = Assert.Single(model.Rows);
        model.Actual = 0;
        model.Barcode = "00123";

        model.Scan.Execute(null);
        Assert.Contains("Сохраните", model.Error);
        Assert.Equal("00123", model.Barcode);
        Assert.Equal(0m, model.Actual);
        model.Complete.Execute(null);
        Assert.Contains("Сохраните", model.Error);
        var stored = world.Inventories.GetInventory(session.Id);
        Assert.Equal(InventoryStatus.Active, stored.Status);
        Assert.Equal(3m, Assert.Single(stored.Lines).ActualQuantity);
        Assert.Equal(3m, world.Stock().Quantity);

        model.SaveCount.Execute(null);
        model.Scan.Execute(null);
        Assert.Equal(1m, model.Actual);
        model.Complete.Execute(null);
        Assert.Equal(1m, world.Stock().Quantity);
        Assert.Equal(-2m, Assert.Single(model.Rows).Line.Difference);
    }

    [Fact]
    public void SwitchingActiveInventoriesClearsThePreviousWarehouseBarcode()
    {
        var world = new World();
        var first = world.Inventories.Start(world.A.Id, [world.P.Id]);
        var second = world.Inventories.Start(world.B.Id, [world.P.Id]);
        var model = Open(world, _ => { });
        model.Selected = model.Entries.Single(entry => entry.Inventory.Id == first.Id);
        model.Barcode = "00123";

        model.Selected = model.Entries.Single(entry => entry.Inventory.Id == second.Id);
        model.Scan.Execute(null);

        Assert.Equal("", model.Barcode);
        Assert.Contains("штрихкод", model.Error);
        Assert.Null(Assert.Single(world.Inventories.GetInventory(second.Id).Lines).ActualQuantity);
    }

    [Fact]
    public void SurplusNeedsPriceAndBothActsOpenFromTheCompletedStatement()
    {
        var world = new World();
        world.Receipt(1m, 4m);
        var opened = new List<Guid>();
        var model = Open(world, opened.Add);
        model.Warehouse = world.A;
        model.Planned.Add(world.P);
        model.Planned.Add(world.Q);
        model.Start.Execute(null);
        model.CurrentRow = model.Rows.Single(row => row.Product.Id == world.P.Id);
        model.Actual = 0;
        model.SaveCount.Execute(null);
        model.Barcode = "00456";
        model.Scan.Execute(null);
        model.Complete.Execute(null);
        Assert.Contains("цену", model.Error);
        Assert.True(model.CanEdit);
        Assert.Empty(model.Acts);
        Assert.Equal(1m, world.Stock().Quantity);

        model.Cost = 2.75m;
        model.SaveCount.Execute(null);
        model.Complete.Execute(null);
        Assert.Empty(model.Error);
        Assert.Equal(InventoryStatus.Completed, model.Selected?.Inventory.Status);
        Assert.Equal([-1m, 1m], model.Rows.Select(row => row.Line.Difference));
        Assert.Equal(2.75m, world.Stock(productId: world.Q.Id).Value);
        foreach (var act in model.Acts)
        {
            model.SelectedAct = act;
            model.OpenAct.Execute(null);
        }
        Assert.Equal([DocumentKind.InventorySurplus, DocumentKind.InventoryShortage],
            opened.Select(id => world.Documents.GetDocument(id).Kind));
    }

    [Fact]
    public void ScanPreservesLeadingZeroAndAccumulatesWhileManualZeroIsDistinct()
    {
        var world = new World();
        world.Receipt(3m, 4m);
        world.Receipt(2m, 1m, productId: world.Q.Id);
        var opened = Guid.Empty;
        var model = Open(world, id => opened = id);
        model.Warehouse = world.A;
        model.Planned.Add(world.P);
        model.Planned.Add(world.Q);
        model.Start.Execute(null);
        Assert.All(model.Rows, row => Assert.Equal("Не пересчитано", row.Actual));

        model.Complete.Execute(null);
        Assert.Contains("Пересчитайте все позиции", model.Error);
        foreach (var barcode in new[] { "00123", "00123" })
        {
            model.Barcode = barcode;
            model.Scan.Execute(null);
            Assert.Equal("", model.Barcode);
        }
        Assert.Equal(2m, model.CurrentRow?.Line.ActualQuantity);
        model.CurrentRow = model.Rows.Single(x => x.Product.Id == world.Q.Id);
        model.Actual = 0;
        model.SaveCount.Execute(null);
        Assert.Equal("0", model.CurrentRow?.Actual);

        model.Complete.Execute(null);
        Assert.False(model.CanEdit);
        Assert.Equal(InventoryStatus.Completed, model.Selected?.Inventory.Status);
        var act = Assert.Single(model.Acts);
        model.OpenAct.Execute(null);
        Assert.Equal(act.Id, opened);
        Assert.Equal(DocumentKind.InventoryShortage, world.Documents.GetDocument(opened).Kind);
        Assert.Equal(2m, world.Stock().Quantity);
        Assert.Equal(0m, world.Stock(productId: world.Q.Id).Quantity);
    }

    [Fact]
    public void ConcurrentRevisionShowsLockAndCancellingFreesPosition()
    {
        var world = new World();
        var first = world.Inventories.Start(world.A.Id, [world.P.Id]);
        var model = Open(world, _ => { });
        model.Warehouse = world.A;
        model.Planned.Add(world.P);
        model.Start.Execute(null);
        Assert.Contains("блокирует незавершённая ревизия", model.Error);
        Assert.Single(model.Planned);

        model.Selected = model.Entries.Single(x => x.Inventory.Id == first.Id);
        model.Cancel.Execute(null);
        Assert.Equal(InventoryStatus.Cancelled, model.Selected?.Inventory.Status);
        model.New.Execute(null);
        model.Start.Execute(null);
        Assert.True(model.CanEdit);
    }

    private static InventoryViewModel Open(World world, Action<Guid> open) =>
        new(world.Inventories, world.Catalog, world.Documents, world.Reports, true, () => { }, open);
}
