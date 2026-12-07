using AxilRep.Application.Admin;
using AxilRep.Application.Forecast;
using AxilRep.Infrastructure.Forecast;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

public class ForecastTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
    private ForecastService Svc() => new(new EfForecastStore(NewDb()), _clock);
    private static SalesCaller Mgr(params string[] scopes)
    {
        var id = Guid.NewGuid();
        ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'M {Tag()}', '{id:N}@t.com', true)").GetAwaiter().GetResult();
        return new(id, true, true, true, scopes);
    }

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }
    private static async Task<(Guid Id, string Email)> EmployeeAsync(Guid? area = null)
    {
        var id = Guid.NewGuid(); var email = $"e{id:N}@t.com";
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'Emp {Tag()}', '{email}', true)");
        if (area is { } a) await ExecAsync($"INSERT INTO rep_area (rep_id, area_id) VALUES ('{id}', '{a}')");
        return (id, email);
    }
    private static async Task<Guid> AreaAsync()
    {
        var a = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{a}', 'H{Tag()}', 'A', 'أ')");
        return a;
    }
    private static async Task<(Guid Id, string Code)> ProductAsync()
    {
        var line = Guid.NewGuid(); var p = Guid.NewGuid(); var code = $"P{Tag()}";
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'L', 'ل')");
        await ExecAsync($"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{p}', '{code}', '{line}', 'P', 'ص', 10, 12)");
        return (p, code);
    }

    [PgFact]
    public async Task The_forecast_is_set_per_month_and_product_and_a_second_set_replaces_it()
    {
        var p1 = await ProductAsync(); var p2 = await ProductAsync(); var period = new DateOnly(2027, 3, 17);
        var first = (await Svc().SetForecastAsync(new(period, [new(null, p1.Code.ToLowerInvariant(), 100), new(p2.Id, null, 50)]), Mgr(), null)).Value!;
        Assert.Equal((new DateOnly(2027, 3, 1), 2, 0), (first.Period, first.Created, first.Updated));
        var second = (await Svc().SetForecastAsync(new(period, [new(p1.Id, null, 120)]), Mgr(), null)).Value!;
        Assert.Equal((0, 1), (second.Created, second.Updated));
        var rows = (await Svc().ForecastAsync(new(2027, 3, 1), new(2027, 3, 31), null, Mgr(), default)).Value!;
        Assert.Equal(120, rows.Single(r => r.ProductId == p1.Id).Quantity);
        Assert.Equal(50, rows.Single(r => r.ProductId == p2.Id).Quantity);
        Assert.Single((await Svc().ForecastAsync(new(2027, 3, 1), new(2027, 3, 31), p2.Id, Mgr(), default)).Value!);

        Assert.Equal(AdminError.Invalid, (await Svc().SetForecastAsync(new(period, [new(p1.Id, null, -1)]), Mgr(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().SetForecastAsync(new(period, [new(p1.Id, null, 1), new(null, p1.Code, 2)]), Mgr(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().SetForecastAsync(new(period, [new(null, "NOPE", 1)]), Mgr(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().SetForecastAsync(new(new DateOnly(2020, 1, 1), [new(p1.Id, null, 1)]), Mgr(), null)).Error);
        Assert.Equal(AdminError.Forbidden, (await Svc().SetForecastAsync(new(period, [new(p1.Id, null, 1)]), new(Guid.NewGuid(), false, true, false, []), null)).Error);
        Assert.Equal(AdminError.Forbidden, (await Svc().ForecastAsync(period, period, null, new(Guid.NewGuid(), false, false, false, []), default)).Error);
    }

    [PgFact]
    public async Task A_sales_upload_reports_each_bad_row_and_saves_nothing_until_every_row_is_valid()
    {
        var area = await AreaAsync(); var e1 = await EmployeeAsync(area); var e2 = await EmployeeAsync(area); var other = await EmployeeAsync(await AreaAsync()); var p = await ProductAsync();
        var mgr = Mgr($"area:{area}");
        var rows = new List<SalesUploadRow>
        {
            new(e1.Email, "2026-10", null, null, 1500.5m),          // total
            new(e1.Email, "2026-10", p.Code, 20, 800m),             // by product
            new(e2.Email.ToUpperInvariant(), "2026-11-15", null, null, 90m),
            new(other.Email, "2026-10", null, null, 10m),           // outside the manager's areas
            new("nobody@t.com", "2026-10", null, null, 10m),
            new(e1.Email, "2027-02", null, null, 10m),              // future
            new(e1.Email, "2026-10", "NOPE", null, 10m),
            new(e1.Email, "2026-10", null, 5, 10m),                 // quantity without product
            new(e1.Email, "2026-10", null, null, -3m),
            new(e1.Email, "2026-10", p.Code, 1, 1m),                // twice (employee, month, product)
        };
        var pv = (await Svc().PreviewSalesAsync(new("f.csv", rows, null), mgr, default)).Value!;
        Assert.Equal((3, 7), (pv.Valid, pv.Invalid));
        Assert.All(pv.Rows.Skip(3), r => Assert.NotNull(r.Error));
        Assert.Equal(AdminError.Invalid, (await Svc().UploadSalesAsync(new("f.csv", rows, null), mgr, null)).Error);
        Assert.Empty((await Svc().SalesAsync(null, null, e1.Id, mgr, default)).Value!);

        var good = rows.Take(3).ToList();
        var done = (await Svc().UploadSalesAsync(new("good.csv", good, null), mgr, null)).Value!;
        Assert.Equal((3, 0), (done.Rows, done.Replaced));
        Assert.Equal(2, (await Svc().SalesAsync(null, null, e1.Id, mgr, default)).Value!.Count);
        // upload again with a changed figure: replaced, not added
        var again = (await Svc().UploadSalesAsync(new("again.csv", [new(e1.Email, "2026-10", p.Code, 25, 900m)], null), mgr, null)).Value!;
        Assert.Equal(1, again.Replaced);
        var lines = (await Svc().SalesAsync(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), e1.Id, mgr, default)).Value!;
        Assert.Equal(900m, lines.Single(l => l.ProductCode == p.Code).Amount);
        Assert.Equal(2, lines.Count);
        Assert.Empty((await Svc().SalesAsync(null, null, e1.Id, Mgr($"area:{Guid.NewGuid()}"), default)).Value!);   // another area sees nothing
        Assert.True((await Svc().ImportsAsync(mgr, default)).Value!.Count >= 2);
        Assert.Equal(AdminError.Forbidden, (await Svc().PreviewSalesAsync(new(null, rows, null), new(Guid.NewGuid(), true, true, false, []), default)).Error);
    }

    [PgFact]
    public async Task A_csv_file_is_read_with_its_line_numbers_and_quoted_values()
    {
        var area = await AreaAsync(); var e = await EmployeeAsync(area); var p = await ProductAsync(); var mgr = Mgr($"area:{area}");
        var csv = $"﻿Employee_Email,Month,Product_Code,Quantity,Amount\r\n{e.Email},2026-09,,,\"1,200.50\"\r\n{e.Email},2026-09,{p.Code},7,300\r\n\r\n{e.Email},2026-09,{p.Code},x,5\r\n";
        var pv = (await Svc().PreviewSalesAsync(new("m.csv", null, csv), mgr, default)).Value!;
        Assert.Equal(3, pv.Rows.Count);
        Assert.Equal((2, 3, 5), (pv.Rows[0].Line, pv.Rows[1].Line, pv.Rows[2].Line));
        Assert.Equal(1200.50m, pv.Rows[0].Amount);
        Assert.Null(pv.Rows[0].Error); Assert.Null(pv.Rows[1].Error); Assert.NotNull(pv.Rows[2].Error);
        Assert.Equal(AdminError.Invalid, (await Svc().PreviewSalesAsync(new(null, null, "a,b\n1,2\n"), mgr, default)).Error);   // header missing columns
        Assert.Equal(AdminError.Invalid, (await Svc().PreviewSalesAsync(new(null, null, "employee_email,month,amount\n"), mgr, default)).Error);   // no rows
    }
}
