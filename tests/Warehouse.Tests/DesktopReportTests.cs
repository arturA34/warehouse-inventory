using ClosedXML.Excel;
using Warehouse.Application;
using Warehouse.Desktop.Reports;
using Warehouse.Desktop.ViewModels;

namespace Warehouse.Tests;

public sealed class DesktopReportTests
{
    [Theory]
    [InlineData("9007199254740990", "3", "9007199254740993", XLDataType.Number)]
    [InlineData("100000000000000.01", "1", "100000000000001.01", XLDataType.Text)]
    public async Task ExcelKeepsExactValuesWhenNumericCellsWouldRoundThem(
        string first, string second, string expected, XLDataType firstCellType)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var world = new World();
        world.Receipt(1m, decimal.Parse(first, culture));
        world.Receipt(1m, decimal.Parse(second, culture), productId: world.Q.Id);
        var model = CreateReportModel(world);
        await model.GenerateAsync();

        Assert.Equal(expected, model.Table?.Totals?[4]);
        var file = await CaptureExcel(model);
        using var book = new XLWorkbook(new MemoryStream(file.Content.ToArray()));
        var sheet = book.Worksheet(1);
        Assert.Equal(firstCellType, sheet.Cell(4, 5).DataType);
        if (firstCellType == XLDataType.Text) Assert.Equal(first, sheet.Cell(4, 5).GetString());
        Assert.Equal(XLDataType.Number, sheet.Cell(5, 5).DataType);
        Assert.Equal(XLDataType.Text, sheet.Cell(6, 5).DataType);
        Assert.Equal(expected, sheet.Cell(6, 5).GetString());
        Assert.Contains("сохранены как текст", sheet.Cell(2, 1).GetString());
        Assert.Equal(5, sheet.AutoFilter.Range!.LastRow().RowNumber());
    }

    [Fact]
    public async Task InterruptedSaveKeepsThePreviousWorkbookAndAllowsRetry()
    {
        var directory = Directory.CreateTempSubdirectory("warehouse-report-");
        try
        {
            var path = Path.Combine(directory.FullName, "Остатки.xlsx");
            var world = new World();
            world.Receipt(2m, 4m);
            var model = CreateReportModel(world);
            await model.GenerateAsync();
            async Task<bool> Save(ReportFile file)
            {
                await ReportFileWriter.SaveAsync(path, stream => stream.WriteAsync(file.Content));
                return true;
            }
            await model.SaveAsync(ExportFormat.Excel, Save);
            var previous = await File.ReadAllBytesAsync(path);
            world.Receipt(1m, 4m);
            await model.GenerateAsync();

            await model.SaveAsync(ExportFormat.Excel, async file =>
            {
                await ReportFileWriter.SaveAsync(path, async stream =>
                {
                    await stream.WriteAsync(file.Content[..10]);
                    throw new IOException("Прервана запись отчёта.");
                });
                return true;
            });

            Assert.NotEmpty(model.Error);
            Assert.Empty(model.Status);
            Assert.Equal(previous, await File.ReadAllBytesAsync(path));
            Assert.Single(directory.GetFiles());
            await model.SaveAsync(ExportFormat.Excel, Save);
            Assert.Empty(model.Error);
            Assert.NotEmpty(model.Status);
            using var book = new XLWorkbook(path);
            Assert.Equal(12d, book.Worksheet(1).Cell(5, 5).GetDouble());
            Assert.Single(directory.GetFiles());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(ReportKind.Balances, 5, "Стоимость 8.5")]
    [InlineData(ReportKind.Movements, 6, "Стоимость 8.5")]
    [InlineData(ReportKind.Turnover, 10, "Конечная стоимость 8.5")]
    [InlineData(ReportKind.Reconciliation, 3, "Учётная стоимость 8.5")]
    public async Task ExcelTotalsMatchTheDisplayedSnapshotOutsideTheFilter(ReportKind kind, int column, string expected)
    {
        var world = new World();
        world.Receipt(2.5m, 3m);
        world.Receipt(1.25m, 2m, productId: world.Q.Id);
        world.Issue(0.5m);
        var inventory = world.Inventories.Start(world.A.Id, [world.P.Id, world.Q.Id]);
        world.Inventories.Count(inventory.Id, world.P.Id, 0);
        var model = CreateReportModel(world);
        model.RefreshSources();
        model.SelectedReport = model.Choices.Single(choice => choice.Kind == kind);
        model.From = model.Until = world.Clock.UtcNow.ToLocalTime();
        await model.GenerateAsync();

        Assert.Contains(expected, model.Totals);
        var preview = Assert.IsType<ReportTable>(model.Table);
        Assert.Equal("8.5", preview.Totals![column - 1]);
        world.Inventories.Cancel(inventory.Id);
        world.Receipt(1m, 50m);
        var file = await CaptureExcel(model);
        using var book = new XLWorkbook(new MemoryStream(file.Content.ToArray()));
        var sheet = book.Worksheet(1);
        var lastDataRow = 3 + preview.Rows.Count;
        Assert.Equal(lastDataRow, sheet.AutoFilter.Range!.LastRow().RowNumber());
        Assert.Equal("Итого", sheet.Cell(lastDataRow + 1, 1).GetString());
        Assert.Equal(XLDataType.Number, sheet.Cell(lastDataRow + 1, column).DataType);
        Assert.Equal(8.5, sheet.Cell(lastDataRow + 1, column).GetDouble());
        Assert.Equal(8.5, sheet.Range(4, column, lastDataRow, column).Cells().Sum(cell => cell.GetDouble()));
    }

    [Fact]
    public async Task TurnoverSeparatesOpeningReceiptsIssuesAndClosingValues()
    {
        var world = new World();
        world.Receipt(2m, 5m);
        world.Clock.UtcNow = world.Clock.UtcNow.AddDays(1);
        world.Receipt(1.5m, 5m);
        world.Issue(0.5m);
        var model = CreateReportModel(world);
        model.SelectedReport = model.Choices.Single(choice => choice.Kind == ReportKind.Turnover);
        model.From = model.Until = world.Clock.UtcNow.ToLocalTime();
        await model.GenerateAsync();
        var file = await CaptureExcel(model);
        using var book = new XLWorkbook(new MemoryStream(file.Content.ToArray()));
        var totals = book.Worksheet(1).Row(5);
        Assert.Equal([10d, 7.5d, 2.5d, 15d], new[] { 4, 6, 8, 10 }.Select(i => totals.Cell(i).GetDouble()));
    }

    [Fact]
    public async Task ReconciliationPreservesZeroMissingCountsAndSignedDifferences()
    {
        var world = new World();
        world.Receipt(1.25m, 2m);
        var inventory = world.Inventories.Start(world.A.Id, [world.P.Id, world.Q.Id]);
        world.Inventories.Count(inventory.Id, world.P.Id, 0);
        var model = CreateReportModel(world);
        model.RefreshSources();
        model.SelectedReport = model.Choices.Single(choice => choice.Kind == ReportKind.Reconciliation);
        await model.GenerateAsync();
        var file = await CaptureExcel(model);
        using var book = new XLWorkbook(new MemoryStream(file.Content.ToArray()));
        var sheet = book.Worksheet(1);
        Assert.Equal(0d, sheet.Cell(4, 4).GetDouble());
        Assert.Equal(-1.25d, sheet.Cell(4, 5).GetDouble());
        Assert.True(sheet.Cell(5, 4).IsEmpty());
        Assert.True(sheet.Cell(5, 5).IsEmpty());
    }

    [Fact]
    public async Task UnrepresentableTotalDoesNotHideTheUnderlyingRows()
    {
        var world = new World();
        world.Receipt(1m, 10m);
        world.Receipt(1m, 0.0000000000000000000000000001m, productId: world.Q.Id);
        var model = CreateReportModel(world);
        await model.GenerateAsync();

        Assert.Equal(2, model.Table!.Rows.Count);
        Assert.Empty(model.Totals);
        Assert.Contains("итоговую сумму", Assert.Single(model.Details));
        var file = await CaptureExcel(model);
        using var book = new XLWorkbook(new MemoryStream(file.Content.ToArray()));
        Assert.Equal(1e-28, book.Worksheet(1).Cell(5, 5).GetDouble());
    }

    [Fact]
    public async Task OversizedCellReportsAnErrorWithoutOpeningTheSaveDialog()
    {
        var world = new World();
        world.Catalog.UpdateProduct(world.P.Id, "P", "00123", new string('Я', 32768), "шт.");
        world.Receipt(1m, 1m);
        var model = CreateReportModel(world);
        await model.GenerateAsync();

        await model.SaveAsync(ExportFormat.Excel, _ => throw new InvalidOperationException("Unexpected file write."));

        Assert.Contains("Excel", model.Error);
        Assert.True(model.HasExcel);
        Assert.False(model.Busy);
        Assert.Empty(model.Status);
    }

    [Theory]
    [InlineData(ReportKind.Balances, 5)]
    [InlineData(ReportKind.Movements, 6)]
    [InlineData(ReportKind.Turnover, 6)]
    [InlineData(ReportKind.Reconciliation, 3)]
    public async Task WorkbookUsesThePreviewAndPreservesNumericCells(ReportKind kind, int valueColumn)
    {
        var world = new World();
        world.Catalog.UpdateProduct(world.P.Id, "00123", world.P.Barcode, "Коробка Ё", "шт.");
        world.Receipt(2.5m, 3m);
        var audit = world.Inventories.Start(world.A.Id, [world.P.Id]);
        var model = CreateReportModel(world);
        model.RefreshSources();
        model.SelectedReport = model.Choices.Single(choice => choice.Kind == kind);
        model.From = model.Until = world.Clock.UtcNow.ToLocalTime();
        model.SelectedInventory = Assert.Single(model.Inventories, inventory => inventory.Id == audit.Id);
        await model.GenerateAsync();
        var snapshot = Assert.IsType<ReportTable>(model.Table);
        Assert.Contains(Assert.Single(snapshot.Rows), cell => cell.Contains("Коробка Ё"));

        if (kind == ReportKind.Reconciliation) world.Inventories.Count(audit.Id, world.P.Id, 0);
        var file = await CaptureExcel(model);
        using var book = new XLWorkbook(new MemoryStream(file.Content.ToArray()));
        var sheet = book.Worksheet(1);
        Assert.Equal(snapshot.Title, sheet.Cell(1, 1).GetString());
        Assert.Equal(snapshot.Columns[valueColumn - 1], sheet.Cell(3, valueColumn).GetString());
        Assert.Equal(XLDataType.Number, sheet.Cell(4, valueColumn).DataType);
        Assert.Equal(7.5, sheet.Cell(4, valueColumn).GetDouble());
        if (kind == ReportKind.Balances) Assert.Equal("00123", sheet.Cell(4, 2).GetString());
        if (kind == ReportKind.Reconciliation) Assert.True(sheet.Cell(4, 4).IsEmpty());
    }

    [Fact]
    public async Task EmptySelectionStillExportsHeadings()
    {
        var world = new World();
        var model = CreateReportModel(world);
        await model.GenerateAsync();
        Assert.Empty(model.Table!.Rows);
        var file = await CaptureExcel(model);
        using var book = new XLWorkbook(new MemoryStream(file.Content.ToArray()));
        Assert.Equal("Склад", book.Worksheet(1).Cell(3, 1).GetString());
        Assert.True(book.Worksheet(1).Cell(4, 1).IsEmpty());
    }

    private static ReportsViewModel CreateReportModel(World world) =>
        new(world.Reports, world.Catalog, world.Inventories, new ExcelReportExporter(),
            new PrintFormService(world.Work, world.Identity, world.Clock), world.Documents);

    private static async Task<ReportFile> CaptureExcel(ReportsViewModel model)
    {
        ReportFile? output = null;
        await model.SaveAsync(ExportFormat.Excel, file =>
        {
            output = file;
            return Task.FromResult(true);
        });
        return Assert.IsType<ReportFile>(output);
    }
}
