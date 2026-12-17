using System.Globalization;
using ClosedXML.Excel;
using Warehouse.Application;

namespace Warehouse.Desktop.Reports;

public sealed class ExcelReportExporter : IReportExporter
{
    private const int HeaderRow = 3;
    private const int MaxCellLength = 32767;
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public ReportFile Export(ReportTable report, ExportFormat format)
    {
        if (format != ExportFormat.Excel) throw new ArgumentOutOfRangeException(nameof(format));
        var footerRows = report.Totals is null ? 0 : 1;
        if (report.Columns.Count == 0 || report.Columns.Count > XLHelper.MaxColumnNumber ||
            report.Rows.Count > XLHelper.MaxRowNumber - HeaderRow - footerRows)
            throw new InvalidDataException("Таблица не помещается на лист Excel.");

        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Отчёт");
        sheet.Cell(1, 1).Value = CellText(report.Title);
        sheet.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(16);
        var headings = sheet.Range(HeaderRow, 1, HeaderRow, report.Columns.Count);
        headings.Style.Fill.BackgroundColor = XLColor.FromHtml("#EDF2F7");
        headings.Style.Font.Bold = true;
        headings.Style.Alignment.WrapText = true;
        for (var column = 0; column < report.Columns.Count; column++)
            sheet.Cell(HeaderRow, column + 1).Value = CellText(report.Columns[column]);

        var numeric = report.NumericColumns.ToHashSet();
        var hasExactText = false;
        void WriteRow(int rowNumber, IReadOnlyList<string> row)
        {
            if (row.Count != report.Columns.Count) throw new InvalidDataException("Число ячеек не совпадает с заголовком.");
            for (var column = 0; column < row.Count; column++)
            {
                var value = row[column];
                if (value.Length == 0) continue;
                var cell = sheet.Cell(rowNumber, column + 1);
                if (numeric.Contains(column))
                {
                    if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var number))
                        throw new InvalidDataException("Некорректное число в столбце отчёта.");
                    // ClosedXML сохраняет числовую ячейку с 15 значащими цифрами.
                    var stored = ((double)number).ToString("G15", CultureInfo.InvariantCulture);
                    if (decimal.TryParse(stored, NumberStyles.Float, CultureInfo.InvariantCulture, out var roundTrip) &&
                        roundTrip == number)
                    {
                        cell.Value = number;
                    }
                    else
                    {
                        cell.Value = value;
                        hasExactText = true;
                    }
                }
                else
                {
                    cell.Value = CellText(value);
                }
            }
        }

        var last = HeaderRow;
        foreach (var row in report.Rows) WriteRow(++last, row);
        if (last > HeaderRow) sheet.Range(HeaderRow, 1, last, report.Columns.Count).SetAutoFilter();
        if (report.Totals is { } totals)
        {
            WriteRow(++last, totals);
            var footer = sheet.Range(last, 1, last, report.Columns.Count);
            footer.Style.Font.Bold = true;
            footer.Style.Fill.BackgroundColor = headings.Style.Fill.BackgroundColor;
        }
        if (hasExactText)
            sheet.Cell(2, 1).Value = "Числа за пределами точности Excel сохранены как текст. Формулы могут пропускать эти ячейки.";
        foreach (var column in numeric)
            sheet.Column(column + 1).Style.NumberFormat.Format = "0.############################";
        for (var column = 1; column <= report.Columns.Count; column++)
            sheet.Column(column).AdjustToContents(HeaderRow, Math.Min(last, HeaderRow + 120), 14, 45);
        sheet.SheetView.FreezeRows(HeaderRow);
        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return new ReportFile("Складской отчёт.xlsx", ContentType, output.ToArray());
    }

    private static string CellText(string value) => value.Length <= MaxCellLength ? value :
        throw new InvalidDataException("Текст ячейки превышает ограничение Excel в 32 767 символов.");
}
