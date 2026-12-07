using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Reports;
using AxilRep.Application.Sync;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Reports;
using AxilRep.Infrastructure.Sync;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class FakeSyncStore : ISyncStore
{
    public Dictionary<Guid, (Guid User, string Kind, string? Result)> Ops { get; } = [];
    public Task<long> HeadAsync(CancellationToken ct = default) => Task.FromResult(0L);
    public Task<IReadOnlyList<ChangeEntry>> ChangesAsync(long since, long upTo, IReadOnlyCollection<string>? entities, int take, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ChangeEntry>>([]);
    public Task<StoredOperation?> OperationAsync(Guid clientId, CancellationToken ct = default) =>
        Task.FromResult(Ops.TryGetValue(clientId, out var o) ? new StoredOperation(o.User, o.Kind, o.Result) : null);
    public Task<bool> SaveOperationAsync(Guid clientId, Guid userId, string kind, string? resultJson, CancellationToken ct = default)
    {
        var added = Ops.TryAdd(clientId, (userId, kind, resultJson)); return Task.FromResult(added);
    }
}

public class SyncServiceTests
{
    private readonly FakeSyncStore _store = new();
    private SyncService Svc() => new(_store);
    private static OpOutcome Ok(object body) => new(200, JsonSerializer.SerializeToElement(body));

    [Fact]
    public async Task An_operation_runs_once_and_a_retry_returns_the_first_result()
    {
        var user = Guid.NewGuid(); var cid = Guid.NewGuid(); var runs = 0;
        Task<OpOutcome> Work() { runs++; return Task.FromResult(Ok(new { n = runs })); }
        var first = await Svc().RunOnceAsync(user, cid, "reminder.add", Work);
        var again = await Svc().RunOnceAsync(user, cid, "reminder.add", Work);
        Assert.Equal((1, false, true), (runs, first.Replayed, again.Replayed));
        Assert.Equal(1, again.Body!.Value.GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task A_failed_operation_is_not_remembered_and_another_users_id_is_refused()
    {
        var user = Guid.NewGuid(); var cid = Guid.NewGuid(); var runs = 0;
        Task<OpOutcome> Fail() { runs++; return Task.FromResult(new OpOutcome(400, null)); }
        await Svc().RunOnceAsync(user, cid, "reminder.add", Fail);
        await Svc().RunOnceAsync(user, cid, "reminder.add", Fail);
        Assert.Equal(2, runs);                                  // an error can be fixed and sent again with the same id
        await Svc().RunOnceAsync(user, cid, "reminder.add", () => Task.FromResult(Ok(new { })));
        Assert.Equal(409, (await Svc().RunOnceAsync(Guid.NewGuid(), cid, "reminder.add", () => Task.FromResult(Ok(new { })))).Status);   // someone else's id
        Assert.Equal(409, (await Svc().RunOnceAsync(user, cid, "other.kind", () => Task.FromResult(Ok(new { })))).Status);                // another kind
        Assert.Equal(400, (await Svc().RunOnceAsync(user, Guid.Empty, "reminder.add", () => Task.FromResult(Ok(new { })))).Status);
    }
}

public class SyncReportDbTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }
    private static async Task<Guid> UserAsync(Guid? area = null)
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'U {Tag()}', '{id:N}@t.com', true)");
        if (area is { } a) await ExecAsync($"INSERT INTO rep_area (rep_id, area_id) VALUES ('{id}', '{a}')");
        return id;
    }
    private static async Task<Guid> AreaAsync()
    {
        var a = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{a}', 'R{Tag()}', 'Area {Tag()}', 'أ')");
        return a;
    }
    private static async Task<(Guid Id, string Code)> ProductAsync()
    {
        var line = Guid.NewGuid(); var p = Guid.NewGuid(); var code = $"P{Tag()}";
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'L', 'ل')");
        await ExecAsync($"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{p}', '{code}', '{line}', 'P', 'ص', 10, 12)");
        return (p, code);
    }
    private static async Task<Guid> PharmacyAsync(Guid area)
    {
        var ph = Guid.NewGuid();
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, area_id) VALUES ('{ph}', 'SP{ph:N}', 'Ph {Tag()}', '{area}')");
        return ph;
    }
    private static ReportCaller Mgr(Guid area) => new(Guid.NewGuid(), true, [$"area:{area}"]);
    private ReportService Reports() => new(new EfReportStore(NewDb()), _clock);

    [PgFact]
    public async Task Pull_returns_the_newest_change_of_each_row_in_pages_and_marks_deletes()
    {
        var svc = new SyncService(new EfSyncStore(NewDb()));
        var since = (await svc.PullAsync(0, null, 1)).Value!.Head;
        var d1 = Guid.NewGuid(); var d2 = Guid.NewGuid(); var d3 = Guid.NewGuid();
        foreach (var d in new[] { d1, d2, d3 }) await ExecAsync($"INSERT INTO doctor (id, full_name) VALUES ('{d}', 'Dr {Tag()}')");
        await ExecAsync($"UPDATE doctor SET phone = '1' WHERE id = '{d1}'");
        await ExecAsync($"UPDATE doctor SET phone = '2' WHERE id = '{d1}'");
        await ExecAsync($"DELETE FROM doctor WHERE id = '{d3}'");

        var all = new List<ChangeEntry>(); var cursor = since; bool more;
        do
        {
            var page = (await svc.PullAsync(cursor, "doctor", 2)).Value!;
            all.AddRange(page.Changes); cursor = page.NextSeq; more = page.HasMore;
        } while (more);
        Assert.Single(all, c => c.EntityId == d1);                                    // three changes, one entry
        Assert.Equal("upsert", all.Single(c => c.EntityId == d2).Op);
        Assert.Equal("delete", all.Single(c => c.EntityId == d3).Op);
        Assert.True(cursor >= all.Max(c => c.Seq));
        Assert.Empty((await svc.PullAsync(cursor, "doctor", 50)).Value!.Changes.Where(c => c.EntityId == d1));   // nothing new after the cursor
        Assert.Equal(AdminError.Invalid, (await svc.PullAsync(-1, null, 1)).Error);
        Assert.Equal(AdminError.Invalid, (await svc.PullAsync(0, "bad name!", 1)).Error);
        Assert.Empty((await svc.PullAsync(long.MaxValue / 2, null, 5)).Value!.Changes);   // a phone ahead of the database is told to restart from the head
    }

    [PgFact]
    public async Task The_operation_record_is_kept_once_in_the_database()
    {
        var user = await UserAsync(); var cid = Guid.NewGuid(); var store = new EfSyncStore(NewDb());
        Assert.True(await store.SaveOperationAsync(cid, user, "reminder.add", """{"status":200,"body":{"a":1}}"""));
        Assert.False(await new EfSyncStore(NewDb()).SaveOperationAsync(cid, user, "reminder.add", """{"status":200,"body":{"a":2}}"""));
        var svc = new SyncService(new EfSyncStore(NewDb())); var runs = 0;
        var r = await svc.RunOnceAsync(user, cid, "reminder.add", () => { runs++; return Task.FromResult(new OpOutcome(200, null)); });
        Assert.Equal((0, true, 1), (runs, r.Replayed, r.Body!.Value.GetProperty("a").GetInt32()));
    }

    [PgFact]
    public async Task Sales_visits_flagged_not_visited_and_stock_reports_are_scoped_and_export_to_csv()
    {
        var area = await AreaAsync(); var otherArea = await AreaAsync(); var rep = await UserAsync(area); var p = await ProductAsync(); var ph = await PharmacyAsync(area); var phOther = await PharmacyAsync(otherArea);
        foreach (var (pharmacy, qty) in new[] { (ph, 3), (phOther, 9) })
        {
            var o = Guid.NewGuid();
            await ExecAsync($"INSERT INTO customer_order (id, pharmacy_id, status, payment_method, gross_total, net_total) VALUES ('{o}', '{pharmacy}', 'requested', 'cash', {qty * 10}, {qty * 10})");
            await ExecAsync($"INSERT INTO order_line (order_id, product_id, qty_requested, qty_accepted, unit_price, unit_net_price) VALUES ('{o}', '{p.Id}', {qty}, {qty}, 10, 10)");
            foreach (var st in new[] { "accepted", "preparing", "ontheway", "delivered" }) await ExecAsync($"UPDATE customer_order SET status = '{st}' WHERE id = '{o}'");
            await ExecAsync($"INSERT INTO order_status_history (order_id, from_status, to_status) VALUES ('{o}', 'ontheway', 'delivered')");
        }
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var mgr = Mgr(area);
        var byProduct = (await Reports().SalesAsync(today.AddDays(-1), today.AddDays(1), "product", mgr, default)).Value!;
        var row = byProduct.Rows.Single(r => (string?)r[0] == p.Code);
        Assert.Equal((1, 3L, 30m), ((int)row[2]!, (long)row[3]!, (decimal)row[4]!));      // only the manager's area counts
        var byArea = (await Reports().SalesAsync(today.AddDays(-1), today.AddDays(1), "area", mgr, default)).Value!;
        Assert.Single(byArea.Rows); Assert.Equal(30m, (decimal)byArea.Rows[0][4]!);
        Assert.Equal(30m, (decimal)(await Reports().SalesAsync(today.AddDays(-1), today.AddDays(1), null, mgr, default)).Value!.Rows.Single()[4]!);
        Assert.Equal(AdminError.Invalid, (await Reports().SalesAsync(today, today, "colour", mgr, default)).Error);
        Assert.Equal(AdminError.Invalid, (await Reports().SalesAsync(today, today.AddDays(-1), "month", mgr, default)).Error);
        Assert.Equal(AdminError.Forbidden, (await Reports().SalesAsync(today, today, "month", new(Guid.NewGuid(), false, []), default)).Error);

        var doc = Guid.NewGuid(); var doc2 = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name, area_id) VALUES ('{doc}', 'Dr Seen', '{area}'), ('{doc2}', '=Dr Never', '{area}')");
        await ExecAsync($"INSERT INTO visit (rep_id, doctor_id, client_visit_id, latitude, longitude, within_zone, mock_location, reason, status) VALUES ('{rep}', '{doc}', '{Guid.NewGuid()}', 30, 31, true, false, NULL, 'checked_in')");
        await ExecAsync($"INSERT INTO visit (rep_id, doctor_id, client_visit_id, latitude, longitude, within_zone, mock_location, reason, status) VALUES ('{rep}', '{doc}', '{Guid.NewGuid()}', 30, 31, false, true, 'far away today', 'checked_in')");
        var visits = (await Reports().VisitsAsync(today.AddDays(-1), today.AddDays(1), mgr, default)).Value!;
        Assert.Equal((2, 0, 1, 1), ((int)visits.Rows.Single()[1]!, (int)visits.Rows.Single()[2]!, (int)visits.Rows.Single()[3]!, (int)visits.Rows.Single()[4]!));
        Assert.Single((await Reports().FlaggedAsync(today.AddDays(-1), today.AddDays(1), mgr, default)).Value!.Rows);
        Assert.Empty((await Reports().VisitsAsync(today.AddDays(-1), today.AddDays(1), Mgr(otherArea), default)).Value!.Rows);

        var nv = (await Reports().NotVisitedAsync("doctor", 30, mgr, default)).Value!;
        Assert.DoesNotContain(nv.Rows, r => (string?)r[1] == "Dr Seen");
        Assert.Contains(nv.Rows, r => (string?)r[1] == "=Dr Never");
        var csv = ReportService.ToCsv(nv);
        Assert.Contains("'=Dr Never", csv);                                                // a formula is not left live in the export
        Assert.StartsWith("code,name,area,last_visit,days_since\r\n", csv);

        var batch = Guid.NewGuid();
        await ExecAsync($"INSERT INTO stock_batch (id, product_id, batch_no, expiry_date) VALUES ('{batch}', '{p.Id}', 'B{Tag()}', current_date + 20)");
        await ExecAsync($"INSERT INTO stock_movement (batch_id, type, units) VALUES ('{batch}', 'receipt', 40)");
        Assert.Contains((await Reports().StockAsync(null, mgr, default)).Value!.Rows, r => (string?)r[0] == p.Code && (int)r[4]! == 40);
        Assert.Contains((await Reports().StockAsync(30, mgr, default)).Value!.Rows, r => (string?)r[0] == p.Code);
        Assert.DoesNotContain((await Reports().StockAsync(5, mgr, default)).Value!.Rows, r => (string?)r[0] == p.Code);
    }

    [Fact]
    public void Csv_quotes_commas_and_quotes_and_writes_booleans_and_decimals_plainly()
    {
        var csv = ReportService.ToCsv(new("t", ["a", "b", "c", "d"], [["x,y", "say \"hi\"", true, 12.50m], [null, "+1", false, 3m]]));
        Assert.Equal("a,b,c,d\r\n\"x,y\",\"say \"\"hi\"\"\",true,12.5\r\n,'+1,false,3\r\n", csv);
    }
}
