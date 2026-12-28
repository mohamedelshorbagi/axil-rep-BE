using AxilRep.Application.Admin;
using AxilRep.Application.Visits;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Visits;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class FakeVisitStore : IVisitStore
{
    public decimal Radius { get; set; } = 200;
    public decimal MaxAccuracy { get; set; } = 100;
    public Dictionary<Guid, VisitPlace> Doctors { get; } = [];
    public Dictionary<Guid, VisitPlace> Pharmacies { get; } = [];
    public HashSet<(Guid Rep, Guid Doctor)> Assigned { get; } = [];
    public HashSet<(Guid Rep, Guid Pharmacy)> PharmacyAccess { get; } = [];
    public Dictionary<Guid, PlanItemCheck> PlanItems { get; } = [];
    public Dictionary<Guid, VisitView> Visits { get; } = [];
    public Dictionary<Guid, Guid> ClientIds { get; } = [];
    public Dictionary<Guid, ReportView> Reports { get; } = [];
    public Dictionary<Guid, List<SampleLineView>> Samples { get; } = [];
    public Dictionary<Guid, List<VoiceNoteView>> Notes { get; } = [];
    public HashSet<(Guid File, string Type, Guid Rep)> Files { get; } = [];
    public Dictionary<(Guid Rep, Guid Product), int> Balance { get; } = [];
    public HashSet<Guid> Products { get; } = [];
    public List<AuditRecord> Audits { get; } = [];

    public Task<decimal> RadiusAsync(CancellationToken ct = default) => Task.FromResult(Radius);
    public Task<decimal> MaxAccuracyAsync(CancellationToken ct = default) => Task.FromResult(MaxAccuracy);
    public List<VisitPresentation> Presented { get; } = [];
    public Task<IReadOnlyList<VisitPresentation>> PresentationsAsync(Guid visitId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VisitPresentation>>(Presented);
    public Task<VisitPlace?> DoctorAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Doctors.GetValueOrDefault(id));
    public Task<VisitPlace?> PharmacyAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Pharmacies.GetValueOrDefault(id));
    public Task<bool> RepHasDoctorAsync(Guid rep, Guid d, CancellationToken ct = default) => Task.FromResult(Assigned.Contains((rep, d)));
    public Task<bool> RepMayWorkWithPharmacyAsync(Guid rep, Guid p, CancellationToken ct = default) => Task.FromResult(PharmacyAccess.Contains((rep, p)));
    public Task<PlanItemCheck> PlanItemAsync(Guid id, Guid rep, Guid? d, Guid? p, CancellationToken ct = default) => Task.FromResult(PlanItems.GetValueOrDefault(id, PlanItemCheck.NotFound));
    public Task<VisitView?> ByClientIdAsync(Guid c, CancellationToken ct = default) => Task.FromResult(ClientIds.TryGetValue(c, out var id) ? Visits[id] : null);
    public Task<VisitView?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Visits.GetValueOrDefault(id));
    public Task<bool> CreateAsync(Guid id, Guid rep, CheckInInput i, decimal? distance, bool within, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        if (i.PlanItemId is { } p && Visits.Values.Any(v => v.PlanItemId == p)) return Task.FromResult(false);
        Visits[id] = new VisitView(id, rep, "Rep", i.DoctorId, null, i.PharmacyId, null, null, i.PlanItemId, VisitStatus.CheckedIn, i.Latitude, i.Longitude, i.AccuracyM, distance, within, reason, i.MockLocation, i.DeviceTime, DateTimeOffset.UtcNow, null, null);
        ClientIds[i.ClientVisitId] = id; Audits.Add(audit); return Task.FromResult(true);
    }
    public Task<VisitPage> ListAsync(VisitQuery q, Guid? onlyRep, IReadOnlyList<Guid>? areas, CancellationToken ct = default)
    {
        var items = Visits.Values.Where(v => (onlyRep is null || v.RepId == onlyRep) && (areas is null || (v.AreaId is { } a && areas.Contains(a))) && (!q.FlaggedOnly || v.WithinZone == false || v.MockLocation)).ToList();
        return Task.FromResult(new VisitPage(items, items.Count));
    }
    public Task<ReportView?> ReportAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Reports.GetValueOrDefault(id));
    public Task<VisitWrite> SaveReportAsync(Guid id, ReportInput r, AuditRecord audit, CancellationToken ct = default) { Reports[id] = new ReportView(id, r.Notes, r.NextAction, r.NextVisitDate); return Task.FromResult(VisitWrite.Ok); }
    public Task<IReadOnlyList<SampleLineView>> SamplesAsync(Guid id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SampleLineView>>(Samples.GetValueOrDefault(id) ?? []);
    public Task<VisitWrite> AddSamplesAsync(Guid id, Guid rep, IReadOnlyList<SampleLineInput> items, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        if (items.Any(i => !Products.Contains(i.ProductId))) return Task.FromResult(VisitWrite.UnknownProduct);
        var cur = Samples.GetValueOrDefault(id) ?? [];
        if (items.Any(i => cur.Any(c => c.ProductId == i.ProductId))) return Task.FromResult(VisitWrite.Duplicate);
        if (items.Any(i => Balance.GetValueOrDefault((rep, i.ProductId)) < i.Units)) return Task.FromResult(VisitWrite.WouldGoBelowZero);
        foreach (var i in items) { Balance[(rep, i.ProductId)] -= i.Units; cur.Add(new SampleLineView(Guid.NewGuid(), i.ProductId, "P", "P", "ص", i.Units)); }
        Samples[id] = cur; return Task.FromResult(VisitWrite.Ok);
    }
    public Task<IReadOnlyList<VoiceNoteView>> VoiceNotesAsync(Guid id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VoiceNoteView>>(Notes.GetValueOrDefault(id) ?? []);
    public Task<bool> FileUsableAsync(Guid f, string type, Guid rep, CancellationToken ct = default) => Task.FromResult(Files.Contains((f, type, rep)));
    public Task<VoiceNoteView?> VoiceNoteByClientIdAsync(Guid id, Guid c, CancellationToken ct = default) => Task.FromResult<VoiceNoteView?>(null);
    public Task<(VisitWrite, VoiceNoteView?)> AddVoiceNoteAsync(Guid id, VoiceNoteInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var n = new VoiceNoteView(Guid.NewGuid(), id, i.FileId, i.DurationS, null, DateTimeOffset.UtcNow);
        (Notes[id] = Notes.GetValueOrDefault(id) ?? []).Add(n); Files.RemoveWhere(f => f.File == i.FileId); return Task.FromResult((VisitWrite.Ok, (VoiceNoteView?)n));
    }
    public Task<VisitWrite> CompleteAsync(Guid id, Guid? sig, AuditRecord audit, CancellationToken ct = default)
    {
        Visits[id] = Visits[id] with { Status = VisitStatus.Completed, CompletedAt = DateTimeOffset.UtcNow, SignatureFileId = sig }; return Task.FromResult(VisitWrite.Ok);
    }
}

public class VisitServiceTests
{
    private readonly FakeVisitStore _s = new(); private readonly VisitService _svc;
    private readonly Guid _rep = Guid.NewGuid(); private readonly Guid _doctor = Guid.NewGuid(); private readonly Guid _pharmacy = Guid.NewGuid(); private readonly Guid _area = Guid.NewGuid();
    private VisitCaller Rep => new(_rep, true, false, []);
    private VisitCaller Supervisor => new(Guid.NewGuid(), false, true, [$"area:{_area}"]);
    // the clinic is at 30.0000, 31.0000; 0.001 degrees of latitude is about 111 m
    private const decimal Lat = 30.0m, Lng = 31.0m;

    public VisitServiceTests()
    {
        _svc = new VisitService(_s);
        _s.Doctors[_doctor] = new VisitPlace(_doctor, _area, Lat, Lng, true);
        _s.Assigned.Add((_rep, _doctor));
        _s.Pharmacies[_pharmacy] = new VisitPlace(_pharmacy, _area, null, null, true);
        _s.PharmacyAccess.Add((_rep, _pharmacy));
    }

    private CheckInInput In(decimal lat = Lat, decimal lng = Lng, Guid? client = null, string? reason = null, bool mock = false, Guid? plan = null, decimal? accuracy = 10) =>
        new(client ?? Guid.NewGuid(), _doctor, null, plan, lat, lng, accuracy, null, mock, reason);

    [Fact]
    public void The_distance_is_in_metres()
    {
        Assert.InRange(VisitService.DistanceM(30, 31, 30.001, 31), 110, 112);
        Assert.Equal(0, VisitService.DistanceM(30, 31, 30, 31), 3);
        Assert.InRange(VisitService.DistanceM(30.0444, 31.2357, 31.2001, 29.9187), 175_000, 185_000);
    }

    [Fact]
    public async Task A_check_inside_the_zone_is_stored_with_its_distance_and_not_flagged()
    {
        var r = await _svc.CheckInAsync(In(30.001m), Rep, null);
        Assert.True(r.Succeeded);
        Assert.False(r.Value!.Replayed);
        Assert.True(r.Value.Visit.WithinZone);
        Assert.InRange(r.Value.Visit.DistanceM!.Value, 110, 112);
        Assert.Equal("checked_in", r.Value.Visit.Status);
    }

    [Fact]
    public async Task Outside_the_zone_needs_a_reason_and_is_then_flagged()
    {
        var bad = await _svc.CheckInAsync(In(30.01m), Rep, null);
        Assert.Equal(AdminError.Invalid, bad.Error);
        Assert.Empty(_s.Visits);
        var ok = await _svc.CheckInAsync(In(30.01m, reason: " Clinic moved "), Rep, null);
        Assert.False(ok.Value!.Visit.WithinZone);
        Assert.Equal("Clinic moved", ok.Value.Visit.Reason);
        Assert.Single((await _svc.ListAsync(new VisitQuery(null, null, null, null, null, null, true, 0, 20), Supervisor with { Scopes = ["global"] }, default)).Value!.Items);
    }

    [Fact]
    public async Task The_zone_radius_is_the_company_setting()
    {
        _s.Radius = 50;
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(In(30.001m), Rep, null)).Error);
        _s.Radius = 500;
        Assert.True((await _svc.CheckInAsync(In(30.001m), Rep, null)).Value!.Visit.WithinZone);
    }

    [Fact]
    public async Task A_place_without_a_position_needs_a_reason_and_is_kept_without_a_distance_and_flagged()
    {
        var bad = await _svc.CheckInAsync(new(Guid.NewGuid(), null, _pharmacy, null, 31m, 32m, 10, null, false, null), Rep, null);
        Assert.Equal(AdminError.Invalid, bad.Error);
        Assert.Contains("no saved position", bad.Message);
        Assert.Empty(_s.Visits);
        var r = await _svc.CheckInAsync(new(Guid.NewGuid(), null, _pharmacy, null, 31m, 32m, 10, null, false, "New pharmacy, not on the map"), Rep, null);
        Assert.Null(r.Value!.Visit.DistanceM);
        Assert.False(r.Value.Visit.WithinZone);
        Assert.Single((await _svc.ListAsync(new VisitQuery(null, null, null, null, null, null, true, 0, 20), Rep, default)).Value!.Items);
    }

    [Fact]
    public async Task A_weak_gps_fix_inside_the_zone_needs_a_reason_and_is_then_flagged()
    {
        var bad = await _svc.CheckInAsync(In(30.001m, accuracy: 1500), Rep, null);
        Assert.Equal(AdminError.Invalid, bad.Error);
        Assert.Contains("1500 m", bad.Message);
        Assert.Empty(_s.Visits);
        var ok = await _svc.CheckInAsync(In(30.001m, accuracy: 1500, reason: "Indoors, weak signal"), Rep, null);
        Assert.False(ok.Value!.Visit.WithinZone);
        Assert.Equal(1500m, ok.Value.Visit.AccuracyM);
    }

    [Fact]
    public async Task A_check_in_without_accuracy_needs_a_reason()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(In(accuracy: null), Rep, null)).Error);
        Assert.False((await _svc.CheckInAsync(In(accuracy: null, reason: "Old phone"), Rep, null)).Value!.Visit.WithinZone);
    }

    [Fact]
    public async Task The_accuracy_limit_is_the_company_setting()
    {
        Assert.True((await _svc.CheckInAsync(In(accuracy: 100), Rep, null)).Value!.Visit.WithinZone);   // the limit itself is accepted
        _s.MaxAccuracy = 30;
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(In(accuracy: 31), Rep, null)).Error);
        Assert.True((await _svc.CheckInAsync(In(accuracy: 30), Rep, null)).Value!.Visit.WithinZone);
    }

    [Theory]
    [InlineData(null, 10.0, ZoneOutcome.UnknownPlace)]
    [InlineData(250.0, 10.0, ZoneOutcome.TooFar)]
    [InlineData(250.0, null, ZoneOutcome.TooFar)]
    [InlineData(150.0, 101.0, ZoneOutcome.WeakGps)]
    [InlineData(150.0, null, ZoneOutcome.WeakGps)]
    [InlineData(200.0, 100.0, ZoneOutcome.Within)]
    [InlineData(0.0, 0.0, ZoneOutcome.Within)]
    public void The_zone_rule_judges_position_distance_and_accuracy(double? distance, double? accuracy, ZoneOutcome expected) =>
        Assert.Equal(expected, CheckInZone.Judge((decimal?)distance, 200m, (decimal?)accuracy, 100m));

    [Fact]
    public async Task A_mock_location_is_stored_as_a_flag()
    {
        var r = await _svc.CheckInAsync(In(mock: true), Rep, null);
        Assert.True(r.Value!.Visit.MockLocation);
        Assert.Single((await _svc.ListAsync(new VisitQuery(null, null, null, null, null, null, true, 0, 20), Rep, default)).Value!.Items);
    }

    [Fact]
    public async Task Sending_the_same_check_in_again_returns_the_stored_visit()
    {
        var c = Guid.NewGuid();
        var a = await _svc.CheckInAsync(In(client: c), Rep, null);
        var b = await _svc.CheckInAsync(In(client: c), Rep, null);
        Assert.True(b.Value!.Replayed);
        Assert.Equal(a.Value!.Visit.Id, b.Value.Visit.Id);
        Assert.Single(_s.Visits);
        var other = await _svc.CheckInAsync(In(client: c), new VisitCaller(Guid.NewGuid(), true, false, []), null);
        Assert.Equal(AdminError.Conflict, other.Error);
    }

    [Fact]
    public async Task Bad_check_ins_are_refused()
    {
        Assert.Equal(AdminError.Forbidden, (await _svc.CheckInAsync(In(), Supervisor, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(In() with { ClientVisitId = Guid.Empty }, Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(In() with { DoctorId = null }, Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(In() with { PharmacyId = _pharmacy }, Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(In(91m), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(In(reason: new string('x', 501)), Rep, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.CheckInAsync(In() with { DoctorId = Guid.NewGuid() }, Rep, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.CheckInAsync(In(), new VisitCaller(Guid.NewGuid(), true, false, []), null)).Error);   // not their doctor
        Assert.Empty(_s.Visits);
    }

    [Fact]
    public async Task A_planned_visit_must_be_the_reps_own_for_that_place_and_used_once()
    {
        var item = Guid.NewGuid(); _s.PlanItems[item] = PlanItemCheck.Ok;
        Assert.Equal(AdminError.NotFound, (await _svc.CheckInAsync(In(plan: Guid.NewGuid()), Rep, null)).Error);
        _s.PlanItems[item] = PlanItemCheck.WrongPlace;
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(In(plan: item), Rep, null)).Error);
        _s.PlanItems[item] = PlanItemCheck.AlreadyVisited;
        Assert.Equal(AdminError.Conflict, (await _svc.CheckInAsync(In(plan: item), Rep, null)).Error);
        _s.PlanItems[item] = PlanItemCheck.Ok;
        Assert.True((await _svc.CheckInAsync(In(plan: item), Rep, null)).Succeeded);
        Assert.Equal(AdminError.Conflict, (await _svc.CheckInAsync(In(plan: item), Rep, null)).Error);   // taken meanwhile
    }

    private async Task<Guid> Visit() => (await _svc.CheckInAsync(In(), Rep, null)).Value!.Visit.Id;

    [Fact]
    public async Task The_report_is_saved_trimmed_and_limited()
    {
        var id = await Visit();
        var r = await _svc.SaveReportAsync(id, new(" Good talk ", " ", new DateOnly(2026, 12, 20)), Rep, null);
        Assert.Equal("Good talk", r.Value!.Notes);
        Assert.Null(r.Value.NextAction);
        Assert.Equal(AdminError.Invalid, (await _svc.SaveReportAsync(id, new(new string('x', 2001), null, null), Rep, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.SaveReportAsync(id, new("x", null, null), new VisitCaller(Guid.NewGuid(), true, false, []), null)).Error);
    }

    [Fact]
    public async Task Samples_come_off_the_balance_and_never_below_zero_or_twice_for_a_product()
    {
        var id = await Visit(); var p = Guid.NewGuid(); var q = Guid.NewGuid();
        _s.Products.Add(p); _s.Products.Add(q); _s.Balance[(_rep, p)] = 5; _s.Balance[(_rep, q)] = 1;
        Assert.Equal(AdminError.Conflict, (await _svc.AddSamplesAsync(id, new([new(p, 6)]), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddSamplesAsync(id, new([new(p, 0)]), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddSamplesAsync(id, new([new(p, 1), new(p, 1)]), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddSamplesAsync(id, new([]), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddSamplesAsync(id, new([new(Guid.NewGuid(), 1)]), Rep, null)).Error);
        Assert.Single((await _svc.AddSamplesAsync(id, new([new(p, 5)]), Rep, null)).Value!);
        Assert.Equal(0, _s.Balance[(_rep, p)]);
        Assert.Equal(AdminError.Conflict, (await _svc.AddSamplesAsync(id, new([new(p, 1)]), Rep, null)).Error);
    }

    [Fact]
    public async Task Completing_with_samples_needs_the_signature_and_locks_the_visit()
    {
        var id = await Visit(); var p = Guid.NewGuid(); _s.Products.Add(p); _s.Balance[(_rep, p)] = 3;
        await _svc.AddSamplesAsync(id, new([new(p, 2)]), Rep, null);
        Assert.Equal(AdminError.Invalid, (await _svc.CompleteAsync(id, new(null), Rep, null)).Error);
        var sig = Guid.NewGuid();
        Assert.Equal(AdminError.Invalid, (await _svc.CompleteAsync(id, new(sig), Rep, null)).Error);   // not an uploaded signature
        _s.Files.Add((sig, "visit_signature", _rep));
        var done = await _svc.CompleteAsync(id, new(sig), Rep, null);
        Assert.Equal("completed", done.Value!.Visit.Status);
        Assert.Equal(sig, done.Value.Visit.SignatureFileId);
        Assert.Equal(AdminError.Conflict, (await _svc.SaveReportAsync(id, new("late", null, null), Rep, null)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.AddSamplesAsync(id, new([new(p, 1)]), Rep, null)).Error);
        Assert.Equal("completed", (await _svc.CompleteAsync(id, new(null), Rep, null)).Value!.Visit.Status);   // again: unchanged
    }

    [Fact]
    public async Task A_visit_without_samples_completes_without_a_signature()
    {
        var id = await Visit();
        Assert.Equal("completed", (await _svc.CompleteAsync(id, new(null), Rep, null)).Value!.Visit.Status);
    }

    [Fact]
    public async Task A_voice_note_needs_the_reps_own_audio_file_and_may_come_after_completion()
    {
        var id = await Visit(); var f = Guid.NewGuid();
        Assert.Equal(AdminError.Invalid, (await _svc.AddVoiceNoteAsync(id, new(f, 30, null), Rep, null)).Error);
        _s.Files.Add((f, "visit_voice_note", _rep));
        Assert.Equal(AdminError.Invalid, (await _svc.AddVoiceNoteAsync(id, new(f, 0, null), Rep, null)).Error);
        await _svc.CompleteAsync(id, new(null), Rep, null);
        var n = await _svc.AddVoiceNoteAsync(id, new(f, 30, Guid.NewGuid()), Rep, null);
        Assert.True(n.Succeeded);
        Assert.Single((await _svc.GetAsync(id, Rep)).Value!.VoiceNotes);
    }

    [Fact]
    public async Task A_rep_sees_only_their_own_visits_and_a_supervisor_only_their_areas()
    {
        var id = await Visit();
        _s.Visits[id] = _s.Visits[id] with { AreaId = _area };
        Assert.True((await _svc.GetAsync(id, Rep)).Succeeded);
        Assert.True((await _svc.GetAsync(id, Supervisor)).Succeeded);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(id, new VisitCaller(Guid.NewGuid(), true, false, []))).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(id, new VisitCaller(Guid.NewGuid(), false, true, [$"area:{Guid.NewGuid()}"]))).Error);
        Assert.Empty((await _svc.ListAsync(new(null, null, null, null, null, null, false, 0, 20), new VisitCaller(Guid.NewGuid(), true, false, []))).Value!.Items);
        Assert.Single((await _svc.ListAsync(new(null, null, null, null, null, null, false, 0, 20), Supervisor)).Value!.Items);
        Assert.Equal(AdminError.Invalid, (await _svc.ListAsync(new("nope", null, null, null, null, null, false, 0, 20), Rep)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.ListAsync(new(null, null, null, null, new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 1), false, 0, 20), Rep)).Error);
    }
}

public class EfVisitStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static readonly AuditRecord A = new(null, "t", "t", null);
    private static async Task ExecAsync(string sql) { await using var c = new NpgsqlConnection(Conn); await c.OpenAsync(); await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync(); }
    private static async Task<Guid> UserAsync() { var id = Guid.NewGuid(); await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'U {Tag()}', '{id:N}@t.com', true)"); return id; }
    private static async Task<Guid> FileAsync(string type, Guid by)
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO stored_file (id, owner_type, owner_id, storage_key, content_type, size_bytes, uploaded_by, expires_at) VALUES ('{id}', '{type}', '{by}', 'k/{id:N}', 'audio/mp4', 100, '{by}', now() + interval '2 years')");
        return id;
    }

    [PgFact]
    public async Task A_visit_goes_from_check_in_to_completion_with_samples_report_voice_note_and_signature()
    {
        var rep = await UserAsync(); var mgr = await UserAsync(); var doctor = Guid.NewGuid(); var product = Guid.NewGuid(); var line = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name, latitude, longitude) VALUES ('{doctor}', 'Dr {Tag()}', 30.0, 31.0)");
        await ExecAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{doctor}', '{rep}')");
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'L', 'ل')");
        await ExecAsync($"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{product}', 'P{Tag()}', '{line}', 'P', 'ص', 10, 12)");
        await ExecAsync($"INSERT INTO sample_movement (rep_id, product_id, type, units, user_id) VALUES ('{rep}', '{product}', 'allocation', 5, '{mgr}')");

        await using var db = NewDb(); var store = new EfVisitStore(db); var svc = new VisitService(store);
        var who = new VisitCaller(rep, true, false, []);
        Assert.Equal(200m, await store.RadiusAsync());
        Assert.Equal(100m, await store.MaxAccuracyAsync());

        var client = Guid.NewGuid();
        var inn = new CheckInInput(client, doctor, null, null, 30.0005m, 31.0m, 8, DateTimeOffset.UtcNow.AddMinutes(-3), false, null);
        var first = await svc.CheckInAsync(inn, who, null);
        Assert.True(first.Succeeded); Assert.True(first.Value!.Visit.WithinZone); Assert.NotNull(first.Value.Visit.DistanceM);
        var id = first.Value.Visit.Id;
        Assert.True((await svc.CheckInAsync(inn, who, null)).Value!.Replayed);
        var far = await svc.CheckInAsync(inn with { ClientVisitId = Guid.NewGuid(), Latitude = 30.05m }, who, null);
        Assert.Equal(AdminError.Invalid, far.Error);
        var flagged = await svc.CheckInAsync(inn with { ClientVisitId = Guid.NewGuid(), Latitude = 30.05m, Reason = "Clinic moved" }, who, null);
        Assert.False(flagged.Value!.Visit.WithinZone);

        Assert.Equal("Good talk", (await svc.SaveReportAsync(id, new("Good talk", "Call back", new DateOnly(2026, 12, 20)), who, null)).Value!.Notes);
        Assert.Equal("Better", (await svc.SaveReportAsync(id, new("Better", null, null), who, null)).Value!.Notes);

        Assert.Equal(AdminError.Conflict, (await svc.AddSamplesAsync(id, new([new(product, 6)]), who, null)).Error);
        Assert.Single((await svc.AddSamplesAsync(id, new([new(product, 4)]), who, null)).Value!);
        Assert.Equal(AdminError.Conflict, (await svc.AddSamplesAsync(id, new([new(product, 1)]), who, null)).Error);

        var audio = await FileAsync("visit_voice_note", rep);
        var note = await svc.AddVoiceNoteAsync(id, new(audio, 20, Guid.NewGuid()), who, null);
        Assert.True(note.Succeeded);
        Assert.Equal(AdminError.Invalid, (await svc.AddVoiceNoteAsync(id, new(audio, 20, null), who, null)).Error);   // the file is used now

        Assert.Equal(AdminError.Invalid, (await svc.CompleteAsync(id, new(null), who, null)).Error);   // samples need the signature
        var sig = await FileAsync("visit_signature", rep);
        var done = await svc.CompleteAsync(id, new(sig), who, null);
        Assert.Equal("completed", done.Value!.Visit.Status);
        Assert.Equal(sig, done.Value.Visit.SignatureFileId);
        Assert.Equal(1, done.Value.Samples.Count);
        Assert.Equal("Better", done.Value.Report!.Notes);
        Assert.Equal(AdminError.Conflict, (await svc.SaveReportAsync(id, new("late", null, null), who, null)).Error);

        var late = await FileAsync("visit_voice_note", rep);
        Assert.True((await svc.AddVoiceNoteAsync(id, new(late, 5, null), who, null)).Succeeded);   // audio may sync late

        var all = (await svc.ListAsync(new(null, null, null, null, null, null, false, 0, 20), who)).Value!;
        Assert.Equal(2, all.Total);
        Assert.Single((await svc.ListAsync(new(null, null, null, null, null, null, true, 0, 20), who)).Value!.Items);
        Assert.Single((await svc.ListAsync(new("completed", null, doctor, null, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)), DateOnly.FromDateTime(DateTime.UtcNow), false, 0, 20), who)).Value!.Items);
        Assert.Empty((await svc.ListAsync(new(null, null, null, null, null, null, false, 0, 20), new VisitCaller(await UserAsync(), true, false, []))).Value!.Items);
    }

    [PgFact]
    public async Task A_planned_visit_is_fulfilled_once_and_only_for_its_own_place()
    {
        var rep = await UserAsync(); var d1 = Guid.NewGuid(); var d2 = Guid.NewGuid(); var plan = Guid.NewGuid(); var item = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name) VALUES ('{d1}', 'Dr {Tag()}')");
        await ExecAsync($"INSERT INTO doctor (id, full_name) VALUES ('{d2}', 'Dr {Tag()}')");
        await ExecAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{d1}', '{rep}')");
        await ExecAsync($"INSERT INTO weekly_plan (id, rep_id, week_start) VALUES ('{plan}', '{rep}', '2026-12-05')");
        await ExecAsync($"INSERT INTO plan_day (plan_id, day, day_type) VALUES ('{plan}', '2026-12-07', 'field')");
        await ExecAsync($"INSERT INTO plan_item (id, plan_id, day, visit_time, doctor_id) VALUES ('{item}', '{plan}', '2026-12-07', '10:00', '{d1}')");

        await using var db = NewDb(); var store = new EfVisitStore(db); var svc = new VisitService(store);
        var who = new VisitCaller(rep, true, false, []);
        Assert.Equal(PlanItemCheck.WrongPlace, await store.PlanItemAsync(item, rep, d2, null));
        Assert.Equal(PlanItemCheck.NotFound, await store.PlanItemAsync(item, await UserAsync(), d1, null));
        Assert.Equal(PlanItemCheck.Ok, await store.PlanItemAsync(item, rep, d1, null));
        // the doctors have no saved position, so a check-in needs a reason and is flagged
        Assert.Equal(AdminError.Invalid, (await svc.CheckInAsync(new(Guid.NewGuid(), d1, null, item, 30m, 31m, 10, null, false, null), who, null)).Error);
        var v = await svc.CheckInAsync(new(Guid.NewGuid(), d1, null, item, 30m, 31m, 10, null, false, "Clinic not on the map"), who, null);
        Assert.True(v.Succeeded);
        Assert.False(v.Value!.Visit.WithinZone);
        Assert.Equal(item, v.Value!.Visit.PlanItemId);
        Assert.Equal(PlanItemCheck.AlreadyVisited, await store.PlanItemAsync(item, rep, d1, null));
        Assert.Equal(AdminError.Conflict, (await svc.CheckInAsync(new(Guid.NewGuid(), d1, null, item, 30m, 31m, 10, null, false, "Clinic not on the map"), who, null)).Error);
    }
}
