using System.Globalization;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Forecast;

/// <summary>The monthly sales forecast per product, and the employee sales a manager uploads (checked and previewed row by row; saved only when every row is valid).</summary>
public sealed class ForecastService(IForecastStore store, TimeProvider clock)
{
    public const int MaxItems = 500, MaxRows = 5000;
    public const decimal MaxAmount = 100_000_000_000m;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static DateOnly MonthOf(DateOnly d) => new(d.Year, d.Month, 1);
    private DateOnly ThisMonth => MonthOf(DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime));

    // ---- forecast
    public async Task<AdminResult<ForecastResult>> SetForecastAsync(SetForecastRequest r, SalesCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManageForecast) return Fail<ForecastResult>(AdminError.Forbidden, "Only a manager sets the forecast.");
        var period = MonthOf(r.Period);
        if (period < ThisMonth.AddMonths(-1) || period > ThisMonth.AddMonths(24)) return Fail<ForecastResult>(AdminError.Invalid, "Pick a month from last month to two years ahead.");
        var items = r.Items ?? [];
        if (items.Count == 0 || items.Count > MaxItems) return Fail<ForecastResult>(AdminError.Invalid, $"Send from 1 to {MaxItems} products.");
        if (items.Any(i => i.Quantity is null or < 0 or > 100_000_000)) return Fail<ForecastResult>(AdminError.Invalid, "A quantity is a whole number of 0 or more.");
        if (items.Any(i => (i.ProductId is null) == string.IsNullOrWhiteSpace(i.ProductCode))) return Fail<ForecastResult>(AdminError.Invalid, "Name each product by id or by code.");
        var found = await store.ProductsAsync(items.Where(i => i.ProductId is not null).Select(i => i.ProductId!.Value).ToList(),
            items.Where(i => i.ProductId is null).Select(i => i.ProductCode!.Trim()).ToList(), ct);
        var resolved = new List<(Guid, int)>();
        foreach (var i in items)
        {
            var p = i.ProductId is { } id ? found.FirstOrDefault(x => x.Id == id) : found.FirstOrDefault(x => string.Equals(x.Code, i.ProductCode!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (p is null || !p.Active) return Fail<ForecastResult>(AdminError.Invalid, $"Unknown or inactive product {(i.ProductCode ?? i.ProductId.ToString())}.");
            resolved.Add((p.Id, i.Quantity!.Value));
        }
        if (resolved.Select(x => x.Item1).Distinct().Count() != resolved.Count) return Fail<ForecastResult>(AdminError.Invalid, "A product appears twice.");
        var (created, updated) = await store.UpsertForecastAsync(period, resolved, who.UserId, new AuditRecord(who.UserId, "forecast.set", "forecast", period.ToString("yyyy-MM-dd"), AfterJson: Json(new { period, products = resolved.Count }), Ip: ip), ct);
        return AdminResult<ForecastResult>.Ok(new(period, created, updated));
    }

    public async Task<AdminResult<IReadOnlyList<ForecastRow>>> ForecastAsync(DateOnly from, DateOnly to, Guid? productId, SalesCaller who, CancellationToken ct = default)
    {
        if (!who.CanViewForecast && !who.CanManageForecast) return Fail<IReadOnlyList<ForecastRow>>(AdminError.Forbidden, "No access to the forecast.");
        if (to < from || to.DayNumber - from.DayNumber > 800) return Fail<IReadOnlyList<ForecastRow>>(AdminError.Invalid, "Give a period of at most two years.");
        return AdminResult<IReadOnlyList<ForecastRow>>.Ok(await store.ListForecastAsync(MonthOf(from), MonthOf(to), productId, ct));
    }

    // ---- employee sales
    private static bool InScope(SalesEmployee e, SalesCaller who) => who.Scopes.Contains("global") || e.Areas.Any(a => OrderDeskService.InScope(a, who.Scopes));

    internal static IReadOnlyList<SalesUploadRow> ParseCsv(string csv, out List<(int Line, string Error)> errors)
    {
        errors = [];
        var rows = new List<SalesUploadRow>();
        var lines = csv.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var head = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
        if (head is null) return rows;
        var cols = SplitLine(head).Select(c => c.Trim().ToLowerInvariant().TrimStart('﻿')).ToList();
        int Col(string n) => cols.IndexOf(n);
        int e = Col("employee_email"), m = Col("month"), p = Col("product_code"), q = Col("quantity"), a = Col("amount");
        if (e < 0 || m < 0 || a < 0) { errors.Add((1, "The header needs employee_email, month and amount.")); return rows; }
        var start = Array.IndexOf(lines, head) + 1; var n = 1;
        for (var i = start; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            n = i + 1;
            var f = SplitLine(lines[i]);
            string? At(int c) => c >= 0 && c < f.Count && !string.IsNullOrWhiteSpace(f[c]) ? f[c].Trim() : null;
            int? qty = null; decimal? amt = null;
            if (At(q) is { } qs) { if (int.TryParse(qs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var qv)) qty = qv; else { errors.Add((n, "Quantity is not a number.")); qty = -1; } }
            if (At(a) is { } asx) { if (decimal.TryParse(asx, NumberStyles.Number, CultureInfo.InvariantCulture, out var av)) amt = av; else { errors.Add((n, "Amount is not a number.")); amt = -1; } }
            rows.Add(new SalesUploadRow(At(e), At(m), At(p), qty, amt, n));
        }
        return rows;
    }

    private static List<string> SplitLine(string line)
    {
        var res = new List<string>(); var sb = new System.Text.StringBuilder(); var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted) { if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else if (c == '"') quoted = false; else sb.Append(c); }
            else if (c == '"') quoted = true;
            else if (c == ',') { res.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        res.Add(sb.ToString());
        return res;
    }

    private static bool TryMonth(string? s, out DateOnly m)
    {
        m = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        if (DateOnly.TryParseExact(s, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) || DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) { m = MonthOf(d); return true; }
        return false;
    }

    public async Task<AdminResult<SalesPreview>> PreviewSalesAsync(SalesUploadRequest r, SalesCaller who, CancellationToken ct = default)
    {
        if (!who.CanManageSales) return Fail<SalesPreview>(AdminError.Forbidden, "Only a manager uploads employee sales.");
        List<(int Line, string Error)> parseErrors = [];
        var rows = r.Csv is not null ? ParseCsv(r.Csv, out parseErrors) : r.Rows ?? [];
        if (parseErrors.Any(e => e.Line == 1 && e.Error.StartsWith("The header"))) return Fail<SalesPreview>(AdminError.Invalid, parseErrors[0].Error);
        if (rows.Count == 0) return Fail<SalesPreview>(AdminError.Invalid, "The file has no rows.");
        if (rows.Count > MaxRows) return Fail<SalesPreview>(AdminError.Invalid, $"At most {MaxRows} rows per upload.");
        var emails = rows.Select(x => x.EmployeeEmail?.Trim()).Where(e => !string.IsNullOrEmpty(e)).Distinct(StringComparer.OrdinalIgnoreCase).Select(e => e!).ToList();
        var emps = new Dictionary<string, SalesEmployee>(await store.FindEmployeesAsync(emails, ct), StringComparer.OrdinalIgnoreCase);
        var codes = rows.Select(x => x.ProductCode?.Trim()).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.OrdinalIgnoreCase).Select(c => c!).ToList();
        var prods = (await store.ProductsAsync([], codes, ct)).ToDictionary(p => p.Code, StringComparer.OrdinalIgnoreCase);
        var months = rows.Select(x => TryMonth(x.Month, out var m) ? (DateOnly?)m : null).Where(m => m is not null).Select(m => m!.Value).Distinct().ToList();
        var existing = await store.ExistingSalesAsync(emps.Values.Select(e => e.Id).Distinct().ToList(), months, ct);
        var seen = new HashSet<(Guid, DateOnly, Guid?)>();
        var parseByLine = parseErrors.GroupBy(e => e.Line).ToDictionary(g => g.Key, g => g.First().Error);
        var list = new List<SalesPreviewRow>();
        for (var i = 0; i < rows.Count; i++)
        {
            var x = rows[i]; var line = x.Line ?? i + 1; var email = x.EmployeeEmail?.Trim();
            string? err = parseByLine.GetValueOrDefault(line); Guid? empId = null, prodId = null; DateOnly? month = null; var replaces = false;
            if (err is null)
            {
                if (string.IsNullOrEmpty(email)) err = "Employee email is missing.";
                else if (!emps.TryGetValue(email, out var emp) || !emp.Active || !InScope(emp, who)) err = "Employee not found.";
                else empId = emp.Id;
            }
            if (err is null) { if (!TryMonth(x.Month, out var mo)) err = "Month must be yyyy-MM."; else if (mo > ThisMonth) err = "The month is in the future."; else month = mo; }
            if (err is null && !string.IsNullOrWhiteSpace(x.ProductCode)) { if (prods.TryGetValue(x.ProductCode.Trim(), out var p) && p.Active) prodId = p.Id; else err = "Unknown or inactive product."; }
            if (err is null && x.Quantity is < 0 or > 1_000_000_000) err = "Quantity is a whole number of 0 or more.";
            if (err is null && x.Quantity is not null && prodId is null) err = "A quantity needs a product.";
            if (err is null) { if (x.Amount is null) err = "Amount is missing."; else if (x.Amount < 0 || x.Amount > MaxAmount || decimal.Round(x.Amount.Value, 2) != x.Amount) err = "Amount must be zero or more with at most two decimals."; }
            if (err is null) { if (!seen.Add((empId!.Value, month!.Value, prodId))) err = "The same employee, month and product appear twice in the file."; else replaces = existing.Contains((empId.Value, month.Value, prodId)); }
            list.Add(new SalesPreviewRow(line, email, month, x.ProductCode?.Trim(), x.Quantity, x.Amount, empId, prodId, replaces, err));
        }
        return AdminResult<SalesPreview>.Ok(new(list, list.Count(l => l.Error is null), list.Count(l => l.Error is not null), list.Count(l => l.Error is null && l.Replaces)));
    }

    /// <summary>Saves the upload only when every row is valid; figures already set for the same employee, month and product are replaced.</summary>
    public async Task<AdminResult<SalesImportResult>> UploadSalesAsync(SalesUploadRequest r, SalesCaller who, string? ip, CancellationToken ct = default)
    {
        var pv = await PreviewSalesAsync(r, who, ct);
        if (!pv.Succeeded) return Fail<SalesImportResult>(pv.Error!.Value, pv.Message!);
        if (pv.Value!.Invalid > 0) return Fail<SalesImportResult>(AdminError.Invalid, $"{pv.Value.Invalid} row(s) have errors; fix them and upload again.");
        var name = string.IsNullOrWhiteSpace(r.FileName) ? null : r.FileName.Trim()[..Math.Min(255, r.FileName.Trim().Length)];
        var rows = pv.Value.Rows.Select(l => new NewSalesRow(l.EmployeeId!.Value, l.Month!.Value, l.ProductId, l.Quantity, l.Amount!.Value)).ToList();
        var id = await store.SaveSalesAsync(name, rows, who.UserId, new AuditRecord(who.UserId, "employee_sales.upload", "employee_sales_import", null, AfterJson: Json(new { file = name, rows = rows.Count, replaced = pv.Value.Replaces }), Ip: ip), ct);
        return AdminResult<SalesImportResult>.Ok(new(id, rows.Count, pv.Value.Replaces));
    }

    public async Task<AdminResult<IReadOnlyList<SalesLine>>> SalesAsync(DateOnly? from, DateOnly? to, Guid? employeeId, SalesCaller who, CancellationToken ct = default)
    {
        if (!who.CanManageSales) return Fail<IReadOnlyList<SalesLine>>(AdminError.Forbidden, "Only a manager reads employee sales.");
        var f = new SalesFilter(OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)));
        return AdminResult<IReadOnlyList<SalesLine>>.Ok(await store.ListSalesAsync(from is null ? null : MonthOf(from.Value), to is null ? null : MonthOf(to.Value), employeeId, f, ct));
    }

    public async Task<AdminResult<IReadOnlyList<SalesImportView>>> ImportsAsync(SalesCaller who, CancellationToken ct = default) =>
        who.CanManageSales ? AdminResult<IReadOnlyList<SalesImportView>>.Ok(await store.ImportsAsync(50, ct)) : Fail<IReadOnlyList<SalesImportView>>(AdminError.Forbidden, "Only a manager reads uploads.");
}
