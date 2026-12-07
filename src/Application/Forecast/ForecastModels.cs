using AxilRep.Application.Admin;

namespace AxilRep.Application.Forecast;

public sealed record SalesCaller(Guid UserId, bool CanManageForecast, bool CanViewForecast, bool CanManageSales, IReadOnlyList<string> Scopes);

// ---- forecast
public sealed record ForecastItem(Guid? ProductId, string? ProductCode, int? Quantity);
public sealed record SetForecastRequest(DateOnly Period, IReadOnlyList<ForecastItem>? Items);
public sealed record ForecastRow(DateOnly Period, Guid ProductId, string ProductCode, string NameEn, string NameAr, int Quantity);
public sealed record ForecastResult(DateOnly Period, int Created, int Updated);
public sealed record ProductRef(Guid Id, string Code, bool Active);

// ---- employee sales
public sealed record SalesUploadRow(string? EmployeeEmail, string? Month, string? ProductCode, int? Quantity, decimal? Amount, int? Line = null);
/// <summary>Rows as JSON, or the text of a CSV file (header employee_email,month,product_code,quantity,amount; product_code and quantity may be empty).</summary>
public sealed record SalesUploadRequest(string? FileName, IReadOnlyList<SalesUploadRow>? Rows, string? Csv);
public sealed record SalesPreviewRow(int Line, string? EmployeeEmail, DateOnly? Month, string? ProductCode, int? Quantity, decimal? Amount, Guid? EmployeeId, Guid? ProductId, bool Replaces, string? Error);
public sealed record SalesPreview(IReadOnlyList<SalesPreviewRow> Rows, int Valid, int Invalid, int Replaces);
public sealed record SalesEmployee(Guid Id, string Name, bool Active, IReadOnlyList<Guid> Areas);
public sealed record NewSalesRow(Guid EmployeeId, DateOnly Month, Guid? ProductId, int? Quantity, decimal Amount);
public sealed record SalesLine(Guid EmployeeId, string EmployeeName, string Email, DateOnly Month, string? ProductCode, int? Quantity, decimal Amount);
public sealed record SalesImportView(Guid Id, string? FileName, int RowCount, string? UploadedByName, DateTimeOffset CreatedAt);
public sealed record SalesImportResult(Guid ImportId, int Rows, int Replaced);
public sealed record SalesFilter(IReadOnlyList<Guid>? Areas);

public interface IForecastStore
{
    Task<IReadOnlyList<ProductRef>> ProductsAsync(IReadOnlyCollection<Guid> ids, IReadOnlyCollection<string> codes, CancellationToken ct = default);
    Task<(int Created, int Updated)> UpsertForecastAsync(DateOnly period, IReadOnlyList<(Guid ProductId, int Quantity)> items, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<ForecastRow>> ListForecastAsync(DateOnly from, DateOnly to, Guid? productId, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, SalesEmployee>> FindEmployeesAsync(IReadOnlyList<string> emails, CancellationToken ct = default);
    Task<ISet<(Guid Employee, DateOnly Month, Guid? Product)>> ExistingSalesAsync(IReadOnlyList<Guid> employees, IReadOnlyList<DateOnly> months, CancellationToken ct = default);
    Task<Guid> SaveSalesAsync(string? fileName, IReadOnlyList<NewSalesRow> rows, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<SalesLine>> ListSalesAsync(DateOnly? from, DateOnly? to, Guid? employeeId, SalesFilter f, CancellationToken ct = default);
    Task<IReadOnlyList<SalesImportView>> ImportsAsync(int take, CancellationToken ct = default);
}
