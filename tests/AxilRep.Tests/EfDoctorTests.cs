using AxilRep.Application.Admin;
using AxilRep.Application.Doctors;
using AxilRep.Infrastructure.Doctors;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB): doctors, the scope filter in SQL, moving a doctor between reps with history, links and territories.</summary>
public class EfDoctorTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    private static async Task<Guid> UserAsync(bool active = true)
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'Rep {Tag()}', '{id:N}@t.com', {active})");
        return id;
    }

    private static async Task<Guid> AreaAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{id}', 'A{Tag()}', 'Area', 'منطقة')");
        return id;
    }

    private static DoctorInput Input(string name, Guid? area = null, string? code = null) =>
        new(code, name, "Dr", null, null, area, "0100", null, null, null, 25, true, [1, 3, 5], "10:00", "14:30");

    private static AuditRecord Audit(string action) => new(null, action, "doctor", null);

    [PgFact]
    public async Task A_doctor_round_trips_with_its_visit_window_and_the_audit_row()
    {
        var area = await AreaAsync(); var t = Tag();
        await using var db = NewDb();
        var store = new EfDoctorStore(db);
        var id = await store.CreateAsync(Input("Dr " + t, area, "C" + t), null, Audit("doctor.create"), default);
        var d = (await store.GetAsync(id))!;
        Assert.Equal("Dr " + t, d.FullName);
        Assert.Equal([1, 3, 5], d.VisitDays);
        Assert.Equal("10:00", d.VisitFrom);
        Assert.Equal("14:30", d.VisitTo);
        Assert.Equal(area, d.AreaId);
        Assert.True(await store.CodeTakenAsync("C" + t, null));
        Assert.False(await store.CodeTakenAsync("C" + t, id));
        await store.UpdateAsync(id, Input("Dr X " + t, area, "C" + t) with { VisitDays = null, VisitFrom = null, VisitTo = null, Active = false }, new AuditRecord(null, "doctor.update", "doctor", id.ToString()));
        d = (await store.GetAsync(id))!;
        Assert.Null(d.VisitDays); Assert.Null(d.VisitFrom); Assert.False(d.Active);
        Assert.Equal(2, await ScalarAsync($"SELECT count(*) FROM audit_log WHERE entity_type = 'doctor' AND entity_id = '{id}'"));
    }

    private static async Task<long> ScalarAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        return Convert.ToInt64(await new NpgsqlCommand(sql, c).ExecuteScalarAsync());
    }

    [PgFact]
    public async Task The_list_filters_by_scope_rep_search_and_status_in_sql()
    {
        var a = await AreaAsync(); var b = await AreaAsync(); var rep = await UserAsync(); var t = Tag();
        await using var db = NewDb();
        var store = new EfDoctorStore(db);
        var inA = await store.CreateAsync(Input("Alpha " + t, a), null, Audit("c"));
        var inB = await store.CreateAsync(Input("Beta " + t, b), null, Audit("c"));
        var off = await store.CreateAsync(Input("Gamma " + t, a) with { Active = false }, null, Audit("c"));
        await store.AssignAsync(inA, rep, null, null, Audit("a"));

        DoctorQuery Q(string? search = null, Guid? repId = null, bool unassigned = false, bool inactive = false) => new(search ?? t, null, null, null, repId, unassigned, inactive, 0, 50);
        var all = await store.ListAsync(Q(), new DoctorFilter(null, null));
        Assert.Equal([inA, inB], all.Items.Select(x => x.Id).ToList());
        Assert.Equal(3, (await store.ListAsync(Q(inactive: true), new DoctorFilter(null, null))).Total);
        Assert.Equal([inA], (await store.ListAsync(Q(), new DoctorFilter(null, [a]))).Items.Select(x => x.Id).ToList());
        Assert.Empty((await store.ListAsync(Q(), new DoctorFilter(null, []))).Items);
        Assert.Equal([inA], (await store.ListAsync(Q(), new DoctorFilter(rep, null))).Items.Select(x => x.Id).ToList());
        Assert.Equal([inA], (await store.ListAsync(Q(repId: rep), new DoctorFilter(null, null))).Items.Select(x => x.Id).ToList());
        Assert.Equal([inB], (await store.ListAsync(Q(unassigned: true), new DoctorFilter(null, null))).Items.Select(x => x.Id).ToList());
        Assert.Equal(rep, all.Items[0].RepId);
        Assert.Single((await store.ListAsync(Q("alpha " + t), new DoctorFilter(null, null))).Items);
        Assert.NotEqual(off, all.Items[0].Id);
    }

    [PgFact]
    public async Task Moving_a_doctor_keeps_the_history_and_repeating_changes_nothing()
    {
        var one = await UserAsync(); var two = await UserAsync(); var gone = await UserAsync(active: false);
        await using var db = NewDb();
        var store = new EfDoctorStore(db);
        var id = await store.CreateAsync(Input("Dr " + Tag()), null, Audit("c"));
        Assert.Equal(AssignOutcome.Changed, await store.AssignAsync(id, one, null, null, Audit("assign")));
        Assert.Equal(AssignOutcome.Unchanged, await store.AssignAsync(id, one, null, null, Audit("assign")));
        Assert.Equal(AssignOutcome.Changed, await store.AssignAsync(id, two, null, "moved", Audit("assign")));
        Assert.Equal(AssignOutcome.RepNotFound, await store.AssignAsync(id, gone, null, null, Audit("assign")));
        Assert.Equal(AssignOutcome.RepNotFound, await store.AssignAsync(id, Guid.NewGuid(), null, null, Audit("assign")));
        Assert.Equal(AssignOutcome.DoctorNotFound, await store.AssignAsync(Guid.NewGuid(), one, null, null, Audit("assign")));
        var history = await store.HistoryAsync(id);
        Assert.Equal(2, history.Count);
        Assert.Equal(two, history[0].RepId); Assert.Null(history[0].EndedAt);
        Assert.Equal(one, history[1].RepId); Assert.NotNull(history[1].EndedAt); Assert.Equal("moved", history[1].Reason);
        Assert.Equal(AssignOutcome.Changed, await store.AssignAsync(id, null, null, "left", Audit("unassign")));
        Assert.Null((await store.GetAsync(id))!.RepId);
    }

    [PgFact]
    public async Task Two_people_moving_the_same_doctor_end_with_one_open_assignment()
    {
        var one = await UserAsync(); var two = await UserAsync();
        await using var seed = NewDb();
        var id = await new EfDoctorStore(seed).CreateAsync(Input("Dr " + Tag()), null, Audit("c"));
        async Task<AssignOutcome> Move(Guid rep) { await using var db = NewDb(); return await new EfDoctorStore(db).AssignAsync(id, rep, null, null, Audit("assign")); }
        await Task.WhenAll(Move(one), Move(two), Move(one), Move(two));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM doctor_assignment WHERE doctor_id = '{id}' AND ended_at IS NULL"));
    }

    [PgFact]
    public async Task Pharmacies_link_once_and_a_missing_pharmacy_is_refused()
    {
        var pid = Guid.NewGuid();
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name) VALUES ('{pid}', 'P{Tag()}', 'Al Nour')");
        await using var db = NewDb();
        var store = new EfDoctorStore(db);
        var id = await store.CreateAsync(Input("Dr " + Tag()), null, Audit("c"));
        Assert.True(await store.LinkAsync(id, pid, null, Audit("link")));
        Assert.True(await store.LinkAsync(id, pid, null, Audit("link")));
        Assert.False(await store.LinkAsync(id, Guid.NewGuid(), null, Audit("link")));
        var list = await store.PharmaciesAsync(id);
        Assert.Equal("Al Nour", Assert.Single(list).Name);
        Assert.Equal(1, (await store.GetAsync(id))!.PharmacyCount);
        await store.UnlinkAsync(id, pid, Audit("unlink"));
        Assert.Empty(await store.PharmaciesAsync(id));
    }

    [PgFact]
    public async Task Territories_add_new_areas_and_end_the_ones_dropped()
    {
        var rep = await UserAsync(); var a = await AreaAsync(); var b = await AreaAsync(); var c = await AreaAsync();
        await using var db = NewDb();
        var store = new EfDoctorStore(db);
        Assert.True(await store.SetRepAreasAsync(rep, [a, b], null, new AuditRecord(null, "rep.areas", "user", rep.ToString())));
        Assert.Equal(new[] { a, b }.Order().ToList(), (await store.RepAreasAsync(rep)).ToList());
        Assert.True(await store.SetRepAreasAsync(rep, [b, c], null, new AuditRecord(null, "rep.areas", "user", rep.ToString())));
        Assert.Equal(new[] { b, c }.Order().ToList(), (await store.RepAreasAsync(rep)).ToList());
        Assert.Equal(3, await ScalarAsync($"SELECT count(*) FROM rep_area WHERE rep_id = '{rep}'"));   // a is kept as ended history
        Assert.False(await store.SetRepAreasAsync(rep, [a, Guid.NewGuid()], null, new AuditRecord(null, "rep.areas", "user", rep.ToString())));
        Assert.Equal(new[] { b, c }.Order().ToList(), (await store.RepAreasAsync(rep)).ToList());
        Assert.True(await store.SetRepAreasAsync(rep, [], null, new AuditRecord(null, "rep.areas", "user", rep.ToString())));
        Assert.Empty(await store.RepAreasAsync(rep));
    }

    [PgFact]
    public async Task References_are_checked_against_the_master_data()
    {
        var spec = Guid.NewGuid(); var docClass = Guid.NewGuid(); var phClass = Guid.NewGuid(); var area = await AreaAsync(); var t = Tag();
        await ExecAsync($"INSERT INTO specialty (id, code, name_en, name_ar) VALUES ('{spec}', 'S{t}', 'S', 'س'); " +
            $"INSERT INTO customer_class (id, kind, code, name_en, name_ar) VALUES ('{docClass}', 'doctor', 'D{t}', 'D', 'د'), ('{phClass}', 'pharmacy', 'P{t}', 'P', 'ص')");
        await using var db = NewDb();
        var store = new EfDoctorStore(db);
        Assert.Null(await store.MissingReferenceAsync(spec, docClass, area));
        Assert.Null(await store.MissingReferenceAsync(null, null, null));
        Assert.Equal("specialty", await store.MissingReferenceAsync(Guid.NewGuid(), null, null));
        Assert.Equal("class", await store.MissingReferenceAsync(null, phClass, null));
        Assert.Equal("area", await store.MissingReferenceAsync(null, null, Guid.NewGuid()));
    }

    [PgFact]
    public async Task Lookups_list_active_medical_reps_and_pharmacies_in_scope()
    {
        var t = Tag(); var area = await AreaAsync(); var other = await AreaAsync();
        var on = Guid.NewGuid(); var off = Guid.NewGuid(); var phA = Guid.NewGuid(); var phB = Guid.NewGuid();
        await ExecAsync($"""
            INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{on}', 'Zed {t}', '{on:N}@t.com', true), ('{off}', 'Amr {t}', '{off:N}@t.com', false);
            INSERT INTO user_role (user_id, role_id) SELECT u, r.id FROM (VALUES ('{on}'::uuid), ('{off}'::uuid)) v(u), role r WHERE r.code = 'medical_rep';
            INSERT INTO pharmacy (id, system_code, name, area_id) VALUES ('{phA}', 'A{t}', 'Nour {t}', '{area}'), ('{phB}', 'B{t}', 'Nour two {t}', '{other}');
            """);
        await using var db = NewDb();
        var store = new EfDoctorStore(db);
        Assert.Equal(on, Assert.Single((await store.ListRepsAsync()).Where(r => r.FullName.EndsWith(t))).Id);
        Assert.Equal(2, (await store.SearchPharmaciesAsync(t, null, 20)).Count);
        Assert.Equal(phA, Assert.Single(await store.SearchPharmaciesAsync(t, [area], 20)).Id);
        Assert.Empty(await store.SearchPharmaciesAsync(t, [], 20));
        Assert.Single(await store.SearchPharmaciesAsync("a" + t.ToLowerInvariant(), null, 20));
    }
}
