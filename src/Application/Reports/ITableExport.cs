namespace AxilRep.Application.Reports;

/// <summary>Writes a report table as a real .xlsx workbook.</summary>
public interface ITableExport
{
    byte[] Xlsx(ReportTable table, string lang);
}
