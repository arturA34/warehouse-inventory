using QuestPDF.Infrastructure;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Warehouse.Application;
using Warehouse.Desktop.Reports;
using Warehouse.Desktop.ViewModels;

namespace Warehouse.Tests;

public sealed class DesktopPdfTests
{
    [Fact]
    public void DeliveryUsesOriginalPostedAmountsAfterReversal()
    {
        var world = new World();
        world.Catalog.UpdateProduct(world.P.Id, "00123", world.P.Barcode, "Лента упаковочная", "шт.");
        var document = world.Receipt(2.5m, 3m);
        world.Documents.Reverse(document.Id);
        var forms = new PrintFormService(world.Work, world.Identity, world.Clock);

        var report = forms.Delivery(document.Id, new("ООО «Север»", "ООО «Маяк»", "Заказ № 42", "Без НДС", "Анна Орлова", "Лев Егоров"));

        Assert.Equal(new[] { "1", "00123", "Лента упаковочная", "шт.", "2.5", "3", "7.5" }, Assert.Single(report.Rows));
        Assert.Equal("7.5", report.Totals![6]);
        Assert.Contains(report.Details, detail => detail.Contains("Сторнирован"));
        var file = new PdfReportExporter(LicenseType.Community).Export(report, ExportFormat.Pdf);
        Assert.Equal("ТОРГ-12.pdf", file.Name);
        var pdf = ReadPdf(file);
        Assert.Equal(1, pdf.Pages);
        foreach (var value in new[] { "Лента упаковочная", "Сторнирован", "ООО «Север»", "ООО «Маяк»", "Заказ № 42", "Без НДС", "Анна Орлова", "Лев Егоров", "Подпись", "7.5" })
            Assert.Contains(value, pdf.Text);
    }

    [Fact]
    public void InventoryFormUsesActualPostedValuesAndSeparatedDiscrepancies()
    {
        var world = new World();
        world.Receipt(4m, 2.5m);
        var inventory = world.Inventories.Start(world.A.Id, [world.P.Id, world.Q.Id]);
        world.Inventories.Count(inventory.Id, world.P.Id, 2.5m);
        world.Inventories.Count(inventory.Id, world.Q.Id, 2.5m, 4.5m);
        world.Inventories.Complete(inventory.Id);
        var forms = new PrintFormService(world.Work, world.Identity, world.Clock);

        var report = forms.Reconciliation(inventory.Id, new("ООО «Маяк»", "Приказ № 7", "Анна Орлова\r\n\r\nЛев Егоров"));

        Assert.Equal("1.5", report.Rows[0][8]);
        Assert.Equal("3.75", report.Rows[0][9]);
        Assert.Equal("2.5", report.Rows[1][6]);
        Assert.Equal("11.25", report.Rows[1][7]);
        Assert.Equal("11.25", report.Totals![7]);
        Assert.Equal("3.75", report.Totals[9]);
        var file = new PdfReportExporter(LicenseType.Community).Export(report, ExportFormat.Pdf);
        Assert.Equal("ИНВ-19.pdf", file.Name);
        Assert.Equal(3, report.Signatures.Count);
        var pdf = ReadPdf(file);
        foreach (var value in new[] { "ООО «Маяк»", "Приказ № 7", "Анна Орлова", "Лев Егоров", "Материально ответственное лицо", "11.25", "3.75" })
            Assert.Contains(value, pdf.Text);
    }

    [Fact]
    public void PdfExporterGeneratesEmptyAndLongCyrillicReports()
    {
        var pdf = new PdfReportExporter(LicenseType.Community);
        var empty = new ReportTable("Остатки", ["Наименование", "Количество"], []) { NumericColumns = [1] };
        IReadOnlyList<string>[] rows = Enumerable.Range(1, 140)
            .Select(index => (IReadOnlyList<string>)new[] { $"Товар {index} — Ёж", "2.5" }).ToArray();

        var emptyPdf = ReadPdf(pdf.Export(empty, ExportFormat.Pdf));
        Assert.Equal(1, emptyPdf.Pages);
        Assert.Contains("Нет данных", emptyPdf.Text);
        var longPdf = ReadPdf(pdf.Export(empty with { Rows = rows }, ExportFormat.Pdf));
        Assert.True(longPdf.Pages > 1);
        Assert.Contains("Товар 1 — Ёж", longPdf.Text);
        Assert.Contains("Товар 140 — Ёж", longPdf.Text);
    }

    [Fact]
    public async Task Client_uses_the_preview_for_pdf_and_invalidates_it_when_manual_fields_change()
    {
        var world = new World();
        var first = world.Receipt(2.5m, 3m);
        var second = world.Receipt(1m, 6m);
        var exporter = new PdfReportExporter(LicenseType.Community);
        var forms = new PrintFormService(world.Work, world.Identity, world.Clock);
        var model = new ReportsViewModel(world.Reports, world.Catalog, world.Inventories, exporter, forms, world.Documents);
        model.RefreshSources();
        model.SelectedReport = model.Choices.Single(choice => choice.Kind == ReportKind.DeliveryForm);
        model.SelectedDocument = model.Documents.Single(document => document.Id == first.Id);
        model.PrintFields.Supplier = "ООО «Север»";
        await model.GenerateAsync();

        Assert.Contains("Поставщик · ООО «Север»", model.Details);
        Assert.False(model.HasExcel);
        ReportFile? written = null;
        await model.SaveAsync(ExportFormat.Pdf, file =>
        {
            written = file;
            return Task.FromResult(true);
        });
        Assert.Contains("ООО «Север»", ReadPdf(Assert.IsType<ReportFile>(written)).Text);

        model.PrintFields.Supplier = "ООО «Юг»";
        Assert.Null(model.Table);
        await model.SaveAsync(ExportFormat.Pdf, _ => throw new InvalidOperationException("Stale PDF should not be saved."));
        model.SelectedDocument = model.Documents.Single(document => document.Id == second.Id);
        Assert.Null(model.PrintFields.Supplier);
    }

    private static (int Pages, string Text) ReadPdf(ReportFile file)
    {
        Assert.Equal(PdfReportExporter.ContentType, file.ContentType);
        using var pdf = PdfDocument.Open(file.Content.ToArray());
        return (pdf.NumberOfPages, string.Join('\n', pdf.GetPages().Select(page => ContentOrderTextExtractor.GetText(page))));
    }
}
