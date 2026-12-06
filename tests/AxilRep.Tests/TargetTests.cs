using AxilRep.Application.Admin;
using AxilRep.Application.Targets;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Targets;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class FakeTargetStore : ITargetStore
{
    public Dictionary<string, TargetRep> Reps { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<(Guid, string), decimal> Saved { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public Task<IReadOnlyDictionary<string, TargetRep>> FindRepsByEmailAsync(IReadOnlyList<string> emails, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, TargetRep>>(Reps.Where(r => emails.Contains(r.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary(r => r.Key, r => r.Value, StringComparer.OrdinalIgnoreCase));
    public Task<TargetRep?> GetRepAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Reps.Values.FirstOrDefault(r => r.Id == id));
    public Task<IReadOnlyDictionary<(Guid Rep, string Metric), decimal>> ExistingAsync(DateOnly s, DateOnly e, IReadOnlyList<Guid> reps, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<(Guid Rep, string Metric), decimal>>(Saved.Where(x => reps.Contains(x.Key.Item1)).ToDictionary(x => x.Key, x => x.Value));
    public Task<int> UpsertAsync(DateOnly s, DateOnly e, IReadOnlyList<NewTarget> t, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        foreach (var x in t) Saved[(x.RepId, x.Metric)] = x.Amount;
        Audits.Add(audit); return Task.FromResult(t.Count);
    }
    public Task<IReadOnlyList<TargetLine>> ReportAsync(DateOnly s, DateOnly e, TargetFilter f, Guid? repId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TargetLine>>(Saved.Where(x => (repId is null || x.Key.Item1 == repId) && (f.OnlyRep is null || x.Key.Item1 == f.OnlyRep))
            .Select(x => new TargetLine(x.Key.Item1, "R", x.Key.Item2, x.Value, 0, TargetService.Percent(0, x.Value))).ToList());
}

public class TargetServiceTests
{
    private static readonly DateOnly S = new(2026, 12, 1), E = new(2026, 12, 31);
    private static readonly Guid Area = Guid.NewGuid();
    private static TargetCaller Manager => new(Guid.NewGuid(), true, [$"area:{Area}"]);
    private static (TargetService Svc, FakeTargetStore Store, TargetRep Rep) Make()
    {
        var store = new FakeTargetStore(); var rep = new TargetRep(Guid.NewGuid(), "Rep", true, [Area]);
        store.Reps["rep@t.com"] = rep; return (new TargetService(store), store, rep);
    }

    [Fact]
    public async Task A_manager_sets_a_target_and_it_is_audited()
    {
        var (svc, store, rep) = Make();
        var r = await svc.SetAsync(new(S, E, rep.Id, "value", 5000m), Manager, null);
        Assert.True(r.Succeeded);
        Assert.Equal(5000m, store.Saved[(rep.Id, "value")]);
        Assert.Single(store.Audits, a => a.Action == "target.set");
    }

    [Theory]
    [InlineData("coverage", 120)]
    [InlineData("visits", 2.5)]
    [InlineData("value", -1)]
    [InlineData("other", 5)]
    public async Task Invalid_metric_or_amount_is_rejected(string metric, double amount)
    {
        var (svc, _, rep) = Make();
        Assert.Equal(AdminError.Invalid, (await svc.SetAsync(new(S, E, rep.Id, metric, (decimal)amount), Manager, null)).Error);
    }

    [Fact]
    public async Task A_rep_cannot_set_and_a_manager_cannot_reach_a_rep_outside_their_areas()
    {
        var (svc, _, rep) = Make();
        Assert.Equal(AdminError.Forbidden, (await svc.SetAsync(new(S, E, rep.Id, "value", 1), new(Guid.NewGuid(), false, []), null)).Error);
        Assert.Equal(AdminError.NotFound, (await svc.SetAsync(new(S, E, rep.Id, "value", 1), new(Guid.NewGuid(), true, [$"area:{Guid.NewGuid()}"]), null)).Error);
        Assert.Equal(AdminError.Invalid, (await svc.SetAsync(new(E, S, rep.Id, "value", 1), Manager, null)).Error);
    }

    [Fact]
    public async Task Preview_flags_bad_rows_and_counts_replacements_and_import_needs_all_rows_valid()
    {
        var (svc, store, rep) = Make();
        store.Saved[(rep.Id, "value")] = 100m;
        var rows = new List<TargetUploadRow> { new("rep@t.com", "value", 200m), new("REP@t.com", "value", 300m), new("nobody@t.com", "visits", 5m), new("rep@t.com", "visits", 40m) };
        var pv = (await svc.PreviewAsync(new(S, E, rows), Manager)).Value!;
        Assert.Equal((2, 2, 1), (pv.Valid, pv.Invalid, pv.Replaces));
        Assert.Equal(100m, pv.Rows[0].ExistingAmount);
        Assert.Equal(AdminError.Invalid, (await svc.ImportAsync(new(S, E, rows), Manager, null)).Error);
        Assert.Equal(100m, store.Saved[(rep.Id, "value")]);
        var ok = await svc.ImportAsync(new(S, E, [rows[0], rows[3]]), Manager, null);
        Assert.Equal(2, ok.Value);
        Assert.Equal(200m, store.Saved[(rep.Id, "value")]);
        Assert.Contains(store.Audits, a => a.Action == "target.upload");
    }

    [Fact]
    public async Task A_rep_reads_only_their_own_report_even_when_asking_for_another()
    {
        var (svc, store, rep) = Make(); var other = Guid.NewGuid();
        store.Saved[(rep.Id, "value")] = 10; store.Saved[(other, "value")] = 20;
        var r = (await svc.ReportAsync(S, E, other, new(rep.Id, false, []))).Value!;
        Assert.All(r.Lines, l => Assert.Equal(rep.Id, l.RepId));
        Assert.Single(r.Lines);
    }

    [Fact]
    public void Percent_is_null_without_a_target() { Assert.Null(TargetService.Percent(5, 0)); Assert.Equal(50m, TargetService.Percent(5, 10)); }
}

internal sealed class FakeExpenseStore : IExpenseStore
{
    public Dictionary<Guid, ExpenseView> Claims { get; } = [];
    public HashSet<Guid> Receipts { get; } = [];
    public Guid TypeId { get; } = Guid.NewGuid();
    public Dictionary<Guid, Guid> RepArea { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public Task<bool> ExpenseTypeActiveAsync(Guid id, CancellationToken ct = default) => Task.FromResult(id == TypeId);
    public Task<bool> ReceiptUsableAsync(Guid f, CancellationToken ct = default) => Task.FromResult(Receipts.Contains(f) && !Claims.Values.Any(c => c.ReceiptFileId == f));
    public Task<Guid?> CreateAsync(Guid rep, ExpenseInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        Claims[id] = new(id, rep, "Rep", i.ExpenseTypeId, "Fuel", "وقود", i.Amount, i.ExpenseDate, i.Description, i.ReceiptFileId, "submitted", null, null, null, DateTimeOffset.UtcNow);
        Audits.Add(audit); return Task.FromResult<Guid?>(id);
    }
    public Task<ExpenseView?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Claims.GetValueOrDefault(id));
    public Task<ExpensePage> ListAsync(ExpenseQuery q, TargetFilter f, CancellationToken ct = default)
    {
        var rows = Claims.Values.Where(c => (q.Status is null || c.Status == q.Status) && (f.OnlyRep is null || c.RepId == f.OnlyRep)).ToList();
        return Task.FromResult(new ExpensePage(rows, rows.Count, rows.Sum(r => r.Amount)));
    }
    public Task<ExpenseOutcome> DecideAsync(Guid id, bool approve, Guid by, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Claims.TryGetValue(id, out var c)) return Task.FromResult(ExpenseOutcome.NotFound);
        if (c.Status != "submitted") return Task.FromResult(ExpenseOutcome.NotSubmitted);
        Claims[id] = c with { Status = approve ? "approved" : "rejected", DecidedBy = by, RejectReason = reason };
        Audits.Add(audit); return Task.FromResult(ExpenseOutcome.Ok);
    }
    public Task<IReadOnlyList<Guid>> RepAreasAsync(Guid rep, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(RepArea.TryGetValue(rep, out var a) ? [a] : []);
}

public class ExpenseServiceTests
{
    private static readonly DateOnly Today = new(2026, 12, 7);
    private static readonly Guid Area = Guid.NewGuid();
    private static (ExpenseService Svc, FakeExpenseStore Store) Make() { var s = new FakeExpenseStore(); return (new ExpenseService(s), s); }
    private static ExpenseInput Input(FakeExpenseStore s, Guid? file = null) { var f = file ?? Guid.NewGuid(); s.Receipts.Add(f); return new(s.TypeId, 150m, Today, " taxi ", f, null); }

    [Fact]
    public async Task A_rep_submits_and_a_receipt_cannot_be_used_twice()
    {
        var (svc, s) = Make(); var rep = new TargetCaller(Guid.NewGuid(), false, []);
        var i = Input(s);
        var r = await svc.SubmitAsync(i, rep, Today, null);
        Assert.True(r.Succeeded); Assert.Equal("taxi", r.Value!.Description);
        Assert.Equal(AdminError.Invalid, (await svc.SubmitAsync(i, rep, Today, null)).Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10.123)]
    public async Task Bad_amounts_are_rejected(double amount)
    {
        var (svc, s) = Make();
        Assert.Equal(AdminError.Invalid, (await svc.SubmitAsync(Input(s) with { Amount = (decimal)amount }, new(Guid.NewGuid(), false, []), Today, null)).Error);
    }

    [Fact]
    public async Task Future_date_unknown_type_and_missing_receipt_are_rejected()
    {
        var (svc, s) = Make(); var rep = new TargetCaller(Guid.NewGuid(), false, []);
        Assert.Equal(AdminError.Invalid, (await svc.SubmitAsync(Input(s) with { ExpenseDate = Today.AddDays(5) }, rep, Today, null)).Error);
        Assert.Equal(AdminError.Invalid, (await svc.SubmitAsync(Input(s) with { ExpenseTypeId = Guid.NewGuid() }, rep, Today, null)).Error);
        Assert.Equal(AdminError.Invalid, (await svc.SubmitAsync(Input(s) with { ReceiptFileId = Guid.NewGuid() }, rep, Today, null)).Error);
    }

    [Fact]
    public async Task A_manager_in_scope_decides_once_and_rejecting_needs_a_reason()
    {
        var (svc, s) = Make(); var repId = Guid.NewGuid(); s.RepArea[repId] = Area;
        var claim = (await svc.SubmitAsync(Input(s), new(repId, false, []), Today, null)).Value!;
        var mgr = new TargetCaller(Guid.NewGuid(), true, [$"area:{Area}"]);
        Assert.Equal(AdminError.Invalid, (await svc.DecideAsync(claim.Id, new(false, "  "), mgr, null)).Error);
        Assert.Equal("rejected", (await svc.DecideAsync(claim.Id, new(false, "No receipt detail"), mgr, null)).Value!.Status);
        Assert.Equal(AdminError.Conflict, (await svc.DecideAsync(claim.Id, new(true, null), mgr, null)).Error);
    }

    [Fact]
    public async Task Visibility_is_limited_by_role_and_area_and_nobody_decides_their_own()
    {
        var (svc, s) = Make(); var repId = Guid.NewGuid(); s.RepArea[repId] = Area;
        var claim = (await svc.SubmitAsync(Input(s), new(repId, false, []), Today, null)).Value!;
        var outsider = new TargetCaller(Guid.NewGuid(), true, [$"area:{Guid.NewGuid()}"]);
        Assert.Equal(AdminError.NotFound, (await svc.DecideAsync(claim.Id, new(true, null), outsider, null)).Error);
        Assert.Equal(AdminError.NotFound, (await svc.GetAsync(claim.Id, new(Guid.NewGuid(), false, []))).Error);
        Assert.Equal(AdminError.Forbidden, (await svc.DecideAsync(claim.Id, new(true, null), new(Guid.NewGuid(), false, []), null)).Error);
        Assert.Equal(AdminError.Forbidden, (await svc.DecideAsync(claim.Id, new(true, null), new(repId, true, [$"area:{Area}"]), null)).Error);
        Assert.True((await svc.GetAsync(claim.Id, new(repId, false, []))).Succeeded);
    }
}

public class EfTargetTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }
    private static async Task<Guid> UserAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'U {Tag()}', '{id:N}@t.com', true)");
        return id;
    }
    private static async Task<Guid> FileAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO stored_file (id, owner_type, owner_id, storage_key, content_type, size_bytes, expires_at) VALUES ('{id}', 'expense_receipt', '{Guid.NewGuid()}', 'k/{id:N}', 'image/png', 10, now() + interval '1 year')");
        return id;
    }
    private static async Task<Guid> ExpenseTypeAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO expense_type (id, code, name_en, name_ar) VALUES ('{id}', 'X{Tag()}', 'Fuel', 'وقود')");
        return id;
    }

    [PgFact]
    public async Task Targets_are_replaced_in_place_and_achievement_is_computed_from_visits_and_delivered_orders()
    {
        var rep = await UserAsync(); var area = Guid.NewGuid(); var doc1 = Guid.NewGuid(); var doc2 = Guid.NewGuid(); var ph = Guid.NewGuid(); var ord = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{area}', 'T{Tag()}', 'A', 'أ')");
        await ExecAsync($"INSERT INTO rep_area (rep_id, area_id) VALUES ('{rep}', '{area}')");
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, area_id) VALUES ('{ph}', 'TP{ph:N}', 'Ph', '{area}')");
        foreach (var d in new[] { doc1, doc2 })
        {
            await ExecAsync($"INSERT INTO doctor (id, full_name) VALUES ('{d}', 'Dr {Tag()}')");
            await ExecAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{d}', '{rep}')");
            await ExecAsync($"INSERT INTO doctor_pharmacy (doctor_id, pharmacy_id) VALUES ('{d}', '{ph}')");   // the same pharmacy through two doctors counts once
        }
        await ExecAsync($"INSERT INTO visit (rep_id, doctor_id, client_visit_id, latitude, longitude, within_zone, status, completed_at) VALUES ('{rep}', '{doc1}', '{Guid.NewGuid()}', 30, 31, true, 'completed', '2031-06-10T10:00:00Z')");
        await ExecAsync($"INSERT INTO visit (rep_id, doctor_id, client_visit_id, latitude, longitude, within_zone, status, completed_at) VALUES ('{rep}', '{doc1}', '{Guid.NewGuid()}', 30, 31, true, 'completed', '2031-06-11T10:00:00Z')");
        await ExecAsync($"INSERT INTO customer_order (id, pharmacy_id, status, payment_method, net_total) VALUES ('{ord}', '{ph}', 'requested', 'cash', 750)");
        foreach (var st in new[] { "accepted", "preparing", "ontheway", "delivered" }) await ExecAsync($"UPDATE customer_order SET status = '{st}' WHERE id = '{ord}'");
        await ExecAsync($"DELETE FROM order_status_history WHERE order_id = '{ord}'");
        await ExecAsync($"INSERT INTO order_status_history (order_id, to_status, created_at) VALUES ('{ord}', 'delivered', '2031-06-12T10:00:00Z')");

        await using var db = NewDb(); var store = new EfTargetStore(db);
        DateOnly s = new(2031, 6, 1), e = new(2031, 6, 30);
        var a = new AuditRecord(rep, "target.set", "target", rep.ToString());
        await store.UpsertAsync(s, e, [new(rep, "value", 1000m), new(rep, "visits", 4m), new(rep, "coverage", 100m)], rep, a);
        await store.UpsertAsync(s, e, [new(rep, "visits", 8m)], rep, a);            // replaced, not duplicated
        var lines = (await store.ReportAsync(s, e, new([area], null), null)).Where(l => l.RepId == rep).ToDictionary(l => l.Metric);
        Assert.Equal((750m, 75m), (lines["value"].Achieved, lines["value"].Percent!.Value));
        Assert.Equal((2m, 25m), (lines["visits"].Achieved, lines["visits"].Percent!.Value));
        Assert.Equal(8m, lines["visits"].Amount);
        Assert.Equal(50m, lines["coverage"].Achieved);   // one of two assigned doctors visited
        Assert.Empty((await store.ReportAsync(s, e, new([Guid.NewGuid()], null), null)).Where(l => l.RepId == rep));
        Assert.Equal(3, (await store.ReportAsync(s, e, new(null, rep), null)).Count);
        Assert.Equal(8m, (await store.ExistingAsync(s, e, [rep])).GetValueOrDefault((rep, "visits")));
    }

    [PgFact]
    public async Task An_expense_claim_is_idempotent_by_client_id_decided_once_and_the_receipt_is_used_once()
    {
        var rep = await UserAsync(); var mgr = await UserAsync(); var type = await ExpenseTypeAsync(); var f1 = await FileAsync(); var f2 = await FileAsync();
        await using var db = NewDb(); var store = new EfExpenseStore(db);
        var cid = Guid.NewGuid();
        var input = new ExpenseInput(type, 99.5m, new DateOnly(2031, 6, 5), "taxi", f1, cid);
        var id = (await store.CreateAsync(rep, input, new(rep, "expense.submit", "expense_claim", null)))!.Value;
        Assert.Equal(id, (await store.CreateAsync(rep, input, new(rep, "expense.submit", "expense_claim", null)))!.Value);   // same client id → same claim
        Assert.False(await store.ReceiptUsableAsync(f1)); Assert.True(await store.ReceiptUsableAsync(f2));
        Assert.Null(await store.CreateAsync(rep, input with { ClientClaimId = Guid.NewGuid() }, new(rep, "expense.submit", "expense_claim", null)));   // receipt already used
        var v = (await store.GetAsync(id))!;
        Assert.Equal(("submitted", 99.5m), (v.Status, v.Amount));
        Assert.Equal(ExpenseOutcome.Ok, await store.DecideAsync(id, false, mgr, "unclear", new(mgr, "expense.reject", "expense_claim", id.ToString())));
        Assert.Equal(ExpenseOutcome.NotSubmitted, await store.DecideAsync(id, true, mgr, null, new(mgr, "expense.approve", "expense_claim", id.ToString())));
        Assert.Equal(ExpenseOutcome.NotFound, await store.DecideAsync(Guid.NewGuid(), true, mgr, null, new(mgr, "expense.approve", "expense_claim", null)));
        Assert.Equal(("rejected", "unclear"), ((await store.GetAsync(id))!.Status, (await store.GetAsync(id))!.RejectReason));
        var page = await store.ListAsync(new("rejected", rep, null, null, 0, 10), new(null, rep));
        Assert.Equal((1, 99.5m), (page.Total, page.TotalAmount));
        Assert.Equal(0, (await store.ListAsync(new(null, null, null, null, 0, 10), new(null, mgr))).Total);
    }
}
