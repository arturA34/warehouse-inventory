using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Warehouse.Desktop.Storage;
using Warehouse.Desktop.ViewModels;
using Warehouse.Desktop.Views;
using Warehouse.Domain;

namespace Warehouse.Tests;

public sealed class DesktopDocumentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleDraftCannotReplaceAnotherUsersEdit(bool post)
    {
        var world = new World();
        var draft = world.Documents.Create(DocumentKind.Receipt, world.A.Id, [new(world.P.Id, 1m, 4m)]);
        var model = OpenWorkspace(world, "keeper").Documents;
        model.Selected = Assert.Single(model.Entries);
        Assert.Single(model.Lines).Quantity = 2m;
        world.Documents.Edit(draft.Id, [new(world.P.Id, 1m, 5m)]);
        var command = post ? model.Post : model.Save;

        command.Execute(null);

        Assert.Contains("изменён", model.Error);
        Assert.True(model.CanEdit);
        Assert.Equal(2m, Assert.Single(model.Lines).Quantity);
        var stored = world.Documents.GetDocument(draft.Id);
        Assert.Equal(DocumentStatus.Draft, stored.Status);
        Assert.Equal(new DocumentLine(world.P.Id, 1m, 5m), Assert.Single(stored.Lines));
        Assert.Empty(world.Reports.DocumentMovements(draft.Id));
        Assert.Equal(0m, world.Stock().Quantity);

        model.Refresh.Execute(null);
        Assert.False(model.CanSave);
        Assert.False(model.CanPost);
        Assert.Equal(2m, Assert.Single(model.Lines).Quantity);
        Assert.Equal(4m, Assert.Single(model.Lines).UnitCost);
        Assert.Equal(5m, Assert.Single(Assert.IsType<DocumentDraftConflict>(model.DraftConflict).Lines).UnitCost);
        Assert.Single(model.Lines).UnitCost = 5m;
        model.KeepDraftEdits.Execute(null);
        Assert.True(model.CanPost);
        Assert.Equal(DocumentStatus.Draft, world.Documents.GetDocument(draft.Id).Status);
        model.Post.Execute(null);
        Assert.Equal(10m, world.Stock().Value);
    }

    [Fact]
    public void RefreshKeepsUnsavedLinesUntilTheUserChoosesThePostedVersion()
    {
        var world = new World();
        var draft = world.Documents.Create(DocumentKind.Receipt, world.A.Id, [new(world.P.Id, 1m, 4m)]);
        var model = OpenWorkspace(world, "keeper").Documents;
        model.Selected = Assert.Single(model.Entries);
        Assert.Single(model.Lines).Quantity = 2m;
        model.Refresh.Execute(null);
        Assert.Null(model.DraftConflict);
        Assert.Equal(2m, Assert.Single(model.Lines).Quantity);

        world.Documents.Post(draft.Id);
        model.Refresh.Execute(null);
        var conflict = Assert.IsType<DocumentDraftConflict>(model.DraftConflict);
        Assert.False(conflict.CanKeepEdits);
        Assert.Equal(1m, Assert.Single(conflict.Lines).Quantity);
        model.KeepDraftEdits.Execute(null);
        Assert.Equal(2m, Assert.Single(model.Lines).Quantity);
        Assert.False(model.CanSave);

        model.UseSavedVersion.Execute(null);
        Assert.Null(model.DraftConflict);
        Assert.False(model.CanEdit);
        Assert.Equal(1m, Assert.Single(model.Lines).Quantity);
        Assert.Equal(4m, Assert.Single(model.History).Value);
    }

    [AvaloniaFact]
    public void DocumentScreenShowsBothVersionsWhenRefreshed()
    {
        var world = new World();
        var draft = world.Documents.Create(DocumentKind.Receipt, world.A.Id, [new(world.P.Id, 1m, 4m)]);
        var model = OpenWorkspace(world, "keeper").Documents;
        var view = new DocumentsView { DataContext = model };
        var window = new Window { Content = view, Width = 1100, Height = 750 };
        try
        {
            window.Show();
            var journal = view.GetVisualDescendants().OfType<ListBox>().Single(x => x.ItemsSource == model.Entries);
            journal.SelectedIndex = 0;
            Assert.Single(model.Lines).Quantity = 2m;
            world.Documents.Edit(draft.Id, [new(world.P.Id, 3m, 5m)]);
            model.Refresh.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2m, Assert.Single(model.Lines).Quantity);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                block => block.IsEffectivelyVisible && block.Text == "Сохранённая версия");
            Assert.Contains(view.GetVisualDescendants().OfType<Button>(),
                button => button.IsEffectivelyVisible && button.Command == model.KeepDraftEdits);
            Assert.Contains(view.GetVisualDescendants().OfType<ItemsControl>(),
                control => control.IsEffectivelyVisible && control.ItemsSource == model.DraftConflict?.Lines);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void InventoryActsRefreshTheListWithoutDiscardingReceiptEdits()
    {
        var world = new World();
        world.Receipt(2m, 4m, productId: world.Q.Id);
        var workspace = OpenWorkspace(world, "admin");
        var documents = workspace.Documents;
        documents.Source = world.A;
        documents.Picker.Selected = world.P;
        documents.AddLine.Execute(null);
        var line = Assert.Single(documents.Lines);
        line.Quantity = 1m;
        line.UnitCost = 3m;
        documents.Save.Execute(null);
        var draft = Assert.IsType<DocumentListItem>(documents.Selected);
        Assert.Equal(DocumentStatus.Draft, draft.Document.Status);
        Assert.Single(documents.Lines).Quantity = 2.5m;

        var inventory = workspace.Inventories;
        inventory.Warehouse = world.A;
        inventory.Planned.Add(world.Q);
        inventory.Start.Execute(null);
        inventory.CurrentRow = Assert.Single(inventory.Rows);
        inventory.Actual = 0;
        inventory.SaveCount.Execute(null);
        inventory.Complete.Execute(null);

        var act = Assert.Single(inventory.Acts);
        Assert.Contains(documents.Entries, entry => entry.Document.Id == act.Id);
        Assert.Equal(draft.Document.Id, documents.Selected?.Document.Id);
        Assert.Equal(2.5m, Assert.Single(documents.Lines).Quantity);
        Assert.Equal(1m, Assert.Single(world.Documents.GetDocument(draft.Document.Id).Lines).Quantity);

        documents.Post.Execute(null);
        var posted = Assert.IsType<DocumentListItem>(documents.Selected).Document;
        Assert.NotNull(posted.Number);
        Assert.Contains($"Проведён · № {posted.Number}", documents.Heading);
        Assert.False(documents.CanEdit);
        Assert.Equal(7.5m, Assert.Single(documents.History).Value);
        Assert.Equal(2.5m, Assert.Single(workspace.Catalog.VisibleBalances, b => b.Key.ProductId == world.P.Id).Quantity);

        documents.Reverse.Execute(null);
        Assert.Contains($"Сторнирован · № {posted.Number}", documents.Heading);
        Assert.False(documents.CanReverse);
        Assert.Equal([7.5m, -7.5m], documents.History.Select(row => row.Value));
        Assert.Equal(0m, Assert.Single(workspace.Catalog.VisibleBalances, b => b.Key.ProductId == world.P.Id).Quantity);
    }

    [Fact]
    public void FailedHistoryReadKeepsThePostedDocumentLockedUntilRefresh()
    {
        var world = new World();
        world.Documents.Create(DocumentKind.Receipt, world.A.Id, [new(world.P.Id, 1m, 4m)]);
        var model = new DocumentsViewModel(world.Documents, world.Catalog, world.Reports,
            true, true, () => world.Work.FailCommit = true);
        model.Selected = Assert.Single(model.Entries);

        model.Post.Execute(null);

        Assert.NotEmpty(model.Error);
        Assert.Equal(DocumentStatus.Posted, model.Selected?.Document.Status);
        Assert.False(model.CanEdit);
        Assert.False(model.CanPost);
        Assert.Empty(model.History);
        world.Work.FailCommit = false;
        model.Refresh.Execute(null);
        Assert.Empty(model.Error);
        Assert.Equal(4m, Assert.Single(model.History).Value);
        Assert.Equal(1m, world.Stock().Quantity);
    }

    [Fact]
    public void KeeperCannotReverseOrChangeAPostedReceipt()
    {
        var world = new World();
        var receipt = world.Receipt(3m, 5m);
        var documents = OpenWorkspace(world, "keeper").Documents;
        documents.Selected = Assert.Single(documents.Entries);
        Assert.False(documents.CanEdit);
        Assert.False(documents.CanReverse);

        documents.RemoveLine.Execute(Assert.Single(documents.Lines));
        documents.Reverse.Execute(null);

        Assert.Single(documents.Lines);
        Assert.Equal(DocumentStatus.Posted, world.Documents.GetDocument(receipt.Id).Status);
        Assert.Equal(3m, world.Stock().Quantity);
        Assert.Single(world.Reports.DocumentMovements(receipt.Id));
    }

    private static WorkspaceViewModel OpenWorkspace(World world, string login)
    {
        var session = new DesktopSession(new StorageConnection(world.Work, world.Passwords, world.Exporter));
        return new WorkspaceViewModel(session.SignIn(login, "password"), new(StorageMode.Sqlite, "Тест"),
            null, session, () => { });
    }

    [Fact]
    public void TransferValidatesWarehousesAndRefreshesHistoryOnPostAndReversal()
    {
        var world = new World();
        world.Receipt(5m, 2m);
        var balanceRefreshes = 0;
        var model = new DocumentsViewModel(world.Documents, world.Catalog, world.Reports, true, true, () => balanceRefreshes++);
        model.Kind = model.Kinds.Single(kind => kind.Kind == DocumentKind.Transfer);
        model.Source = model.Warehouses.Single(site => site.Id == world.A.Id);
        model.Destination = model.Source;
        model.Picker.Selected = world.P;
        model.AddLine.Execute(null);
        var row = Assert.Single(model.Lines);
        row.Quantity = 2m;

        model.Save.Execute(null);
        Assert.Equal("Выберите два разных действующих склада.", model.Error);
        Assert.Same(row, Assert.Single(model.Lines));

        model.Destination = model.Warehouses.Single(site => site.Id == world.B.Id);
        model.Save.Execute(null);
        Assert.True(model.CanPost);

        model.Post.Execute(null);
        Assert.False(model.CanEdit);
        Assert.True(model.CanReverse);
        Assert.NotNull(model.Selected?.Document.Number);
        Assert.Equal(2, model.History.Count);
        Assert.Equal(2m, world.Stock(world.B.Id).Quantity);

        model.Reverse.Execute(null);
        Assert.Equal(DocumentStatus.Reversed, model.Selected?.Document.Status);
        Assert.Equal(4, model.History.Count);
        Assert.Equal(0m, world.Stock(world.B.Id).Quantity);
        Assert.Equal(2, balanceRefreshes);
    }

    [Fact]
    public void PostingAnEditedDraftKeepsUserInputAndStoredDraftOnStockFailure()
    {
        var world = new World();
        world.Receipt(3m, 2m);
        var draft = world.Documents.Create(DocumentKind.Issue, world.A.Id, [new DocumentLine(world.P.Id, 1m)]);
        var model = new DocumentsViewModel(world.Documents, world.Catalog, world.Reports, true, false, () => { });
        model.Selected = model.Entries.Single(item => item.Document.Id == draft.Id);
        var row = Assert.Single(model.Lines);
        row.Quantity = 4m;

        model.Post.Execute(null);

        Assert.Equal("На складе недостаточно товара.", model.Error);
        Assert.Same(row, Assert.Single(model.Lines));
        Assert.Equal(4m, row.Quantity);
        Assert.Equal(1m, Assert.Single(world.Documents.GetDocument(draft.Id).Lines).Quantity);
        Assert.Equal(3m, world.Stock().Quantity);

        row.Quantity = 2m;
        model.Post.Execute(null);
        Assert.Equal(1m, world.Stock().Quantity);
        Assert.Equal(-2m, Assert.Single(model.History).Quantity);
        Assert.False(model.CanReverse);
    }
}
