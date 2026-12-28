using AxilRep.Application.Print;
using AxilRep.Application.Reports;
using ClosedXML.Excel;

namespace AxilRep.Infrastructure.Export;

/// <summary>One sheet: translated headings and the rows; right to left in Arabic. Text is written as a value, never as a formula.</summary>
public sealed class ExcelTableExport : ITableExport
{
    public byte[] Xlsx(ReportTable table, string lang)
    {
        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add("Report");
        sheet.RightToLeft = lang == "ar";
        sheet.Cell(1, 1).Value = table.Title;
        sheet.Cell(1, 1).Style.Font.Bold = true;
        for (var c = 0; c < table.Columns.Count; c++) sheet.Cell(3, c + 1).Value = PrintDocuments.Label(table.Columns[c], lang);
        sheet.Row(3).Style.Font.Bold = true;
        for (var r = 0; r < table.Rows.Count; r++)
            for (var c = 0; c < table.Rows[r].Count; c++)
                sheet.Cell(r + 4, c + 1).Value = table.Rows[r][c] switch
                {
                    null => Blank.Value,
                    int i => i,
                    long l => l,
                    decimal d => d,
                    double x => x,
                    var other => other.ToString()
                };
        for (var c = 1; c <= table.Columns.Count; c++) sheet.Column(c).Width = c == 1 ? 32 : 18;
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return stream.ToArray();
    }
}
