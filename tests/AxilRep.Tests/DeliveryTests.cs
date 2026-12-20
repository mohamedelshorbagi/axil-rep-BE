using AxilRep.Application.Admin;
using AxilRep.Application.Deliveries;
using AxilRep.Infrastructure.Deliveries;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class FakeDeliveryStore : IDeliveryStore
{
    public decimal Radius { get; set; } = 50;
    public decimal MaxAccuracy { get; set; } = 100;
    public Dictionary<Guid, DeliveryView> Items { get; } = [];
    public Dictionary<Guid, List<CheckInView>> CheckIns { get; } = [];
    public Dictionary<Guid, Guid> ClientIds { get; } = [];
    public Dictionary<Guid, List<PhotoView>> Photos { get; } = [];
    public HashSet<(Guid File, Guid User)> Files { get; } = [];
    public List<AuditRecord> Audits { get; } = [];

    public Task<decimal> RadiusAsync(CancellationToken ct = default) => Task.FromResult(Radius);
    public Task<decimal> MaxAccuracyAsync(CancellationToken ct = default) => Task.FromResult(MaxAccuracy);
    public Task<DeliveryView?> GetAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(Items.TryGetValue(id, out var d) ? d with { CheckInCount = CheckIns.GetValueOrDefault(id)?.Count ?? 0, PhotoCount = Photos.GetValueOrDefault(id)?.Count ?? 0 } : null);
    public Task<DeliveryPage> ListAsync(DeliveryQuery q, Guid? onlyRep, IReadOnlyList<Guid>? areas, CancellationToken ct = default)
    {
        var l = Items.Values.Where(d => (onlyRep is null || d.AssignedTo == onlyRep) && (areas is null || (d.AreaId is { } a && areas.Contains(a))) && (!q.FlaggedOnly || d.Flagged)).ToList();
        return Task.FromResult(new DeliveryPage(l, l.Count));
    }
    public Task<IReadOnlyList<CheckInView>> CheckInsAsync(Guid id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CheckInView>>(CheckIns.GetValueOrDefault(id) ?? []);
    public Task<CheckInView?> CheckInByClientIdAsync(Guid id, Guid c, CancellationToken ct = default) => Task.FromResult<CheckInView?>(ClientIds.TryGetValue(c, out var d) && d == id ? CheckIns[id].Last() : null);
    public Task<(DeliveryWrite, CheckInView?)> AddCheckInAsync(Guid id, Guid user, DeliveryCheckInInput i, decimal distance, bool within, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        var v = new CheckInView(Guid.NewGuid(), i.Latitude, i.Longitude, i.AccuracyM, distance, within, reason, i.MockLocation, i.DeviceTime, DateTimeOffset.UtcNow);
        (CheckIns[id] = CheckIns.GetValueOrDefault(id) ?? []).Add(v);
        if (i.ClientCheckinId is { } c) ClientIds[c] = id;
        Items[id] = Items[id] with { Status = DeliveryStatus.CheckedIn, Flagged = Items[id].Flagged || !within || i.MockLocation };
        Audits.Add(audit); return Task.FromResult((DeliveryWrite.Ok, (CheckInView?)v));
    }
    public Task<IReadOnlyList<PhotoView>> PhotosAsync(Guid id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PhotoView>>(Photos.GetValueOrDefault(id) ?? []);
    public Task<bool> FileUsableAsync(Guid f, Guid user, CancellationToken ct = default) => Task.FromResult(Files.Contains((f, user)));
    public Task<(DeliveryWrite, PhotoView?)> AddPhotoAsync(Guid id, Guid user, PhotoInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var p = new PhotoView(Guid.NewGuid(), i.FileId, i.TakenAt, i.Latitude, i.Longitude, DateTimeOffset.UtcNow);
        (Photos[id] = Photos.GetValueOrDefault(id) ?? []).Add(p); Files.Remove((i.FileId, user)); return Task.FromResult((DeliveryWrite.Ok, (PhotoView?)p));
    }
    public Task<DeliverOutcome> DeliverAsync(Guid id, Guid user, Guid? c, AuditRecord audit, CancellationToken ct = default)
    {
        var d = Items[id];
        if (d.Status == DeliveryStatus.Delivered) return Task.FromResult(DeliverOutcome.AlreadyDelivered);
        if (!(CheckIns.GetValueOrDefault(id)?.Count > 0)) return Task.FromResult(DeliverOutcome.NoCheckIn);
        if (!(Photos.GetValueOrDefault(id)?.Count > 0)) return Task.FromResult(DeliverOutcome.NoPhoto);
        Items[id] = d with { Status = DeliveryStatus.Delivered, DeliveredAt = DateTimeOffset.UtcNow }; Audits.Add(audit); return Task.FromResult(DeliverOutcome.Delivered);
    }
}

public class DeliveryServiceTests
{
    private readonly FakeDeliveryStore _s = new(); private readonly RecordingEvents _ev = new(); private readonly DeliveryService _svc;
    private readonly Guid _rep = Guid.NewGuid(), _id = Guid.NewGuid(), _area = Guid.NewGuid();
    private DeliveryCaller Rep => new(_rep, true, false, []);
    private DeliveryCaller Supervisor => new(Guid.NewGuid(), false, true, [$"area:{_area}"]);
    private const decimal Lat = 30.0m, Lng = 31.0m; // 0.0001 degrees of latitude is about 11 m

    public DeliveryServiceTests()
    {
        _svc = new DeliveryService(_s, _ev);
        _s.Items[_id] = new DeliveryView(_id, Guid.NewGuid(), 1001, Guid.NewGuid(), "Ph", _area, Lat, Lng, 500m, _rep, "Rep", DeliveryStatus.Assigned, DateTimeOffset.UtcNow, null, 0, 0, false);
    }

    private static DeliveryCheckInInput At(decimal lat, string? reason = null, Guid? c = null, bool mock = false, decimal? accuracy = 5) => new(c, lat, Lng, accuracy, null, mock, reason);

    [Fact] public async Task Check_in_inside_the_zone_is_not_flagged()
    {
        var r = await _svc.CheckInAsync(_id, At(Lat + 0.0001m), Rep, null);
        Assert.True(r.Succeeded); Assert.True(r.Value!.CheckIn.WithinZone); Assert.False(r.Value.Replayed);
    }
    [Fact] public async Task Check_in_outside_the_zone_needs_a_reason()
    {
        var r = await _svc.CheckInAsync(_id, At(Lat + 0.001m), Rep, null);
        Assert.Equal(AdminError.Invalid, r.Error);
    }
    [Fact] public async Task Check_in_outside_the_zone_with_a_reason_is_kept_and_flagged()
    {
        var r = await _svc.CheckInAsync(_id, At(Lat + 0.001m, "road closed"), Rep, null);
        Assert.True(r.Succeeded); Assert.False(r.Value!.CheckIn.WithinZone);
        Assert.True(_s.Items[_id].Flagged);
    }
    [Fact] public async Task The_radius_comes_from_the_setting()
    {
        _s.Radius = 500;
        Assert.True((await _svc.CheckInAsync(_id, At(Lat + 0.001m), Rep, null)).Succeeded);
    }
    [Fact] public async Task A_mock_location_is_flagged()
    {
        await _svc.CheckInAsync(_id, At(Lat, mock: true), Rep, null);
        Assert.True(_s.Items[_id].Flagged);
    }
    [Fact] public async Task A_pharmacy_without_a_position_needs_a_reason()
    {
        _s.Items[_id] = _s.Items[_id] with { Latitude = null, Longitude = null };
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(_id, At(Lat), Rep, null)).Error);
        Assert.True((await _svc.CheckInAsync(_id, At(Lat, "no map"), Rep, null)).Succeeded);
    }
    [Fact] public async Task A_weak_or_missing_gps_accuracy_needs_a_reason_and_is_flagged()
    {
        var weak = await _svc.CheckInAsync(_id, At(Lat, accuracy: 250), Rep, null);
        Assert.Equal(AdminError.Invalid, weak.Error); Assert.Contains("250 m", weak.Message);
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(_id, At(Lat, accuracy: null), Rep, null)).Error);
        var r = await _svc.CheckInAsync(_id, At(Lat, "inside a mall", accuracy: 250), Rep, null);
        Assert.False(r.Value!.CheckIn.WithinZone); Assert.True(_s.Items[_id].Flagged);
    }
    [Fact] public async Task The_accuracy_limit_comes_from_the_setting()
    {
        _s.MaxAccuracy = 300;
        Assert.True((await _svc.CheckInAsync(_id, At(Lat, accuracy: 250), Rep, null)).Value!.CheckIn.WithinZone);
    }
    [Fact] public async Task The_same_client_check_in_is_returned_not_stored_again()
    {
        var c = Guid.NewGuid();
        await _svc.CheckInAsync(_id, At(Lat, c: c), Rep, null);
        var again = await _svc.CheckInAsync(_id, At(Lat, c: c), Rep, null);
        Assert.True(again.Value!.Replayed); Assert.Single(_s.CheckIns[_id]);
    }
    [Fact] public async Task Another_rep_cannot_touch_the_delivery()
    {
        var other = new DeliveryCaller(Guid.NewGuid(), true, false, []);
        Assert.Equal(AdminError.NotFound, (await _svc.CheckInAsync(_id, At(Lat), other, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(_id, other, default)).Error);
    }
    [Fact] public async Task A_bad_position_is_refused()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.CheckInAsync(_id, new DeliveryCheckInInput(null, 95, Lng, null, null, false, null), Rep, null)).Error);
    }
    [Fact] public async Task A_delivered_delivery_takes_no_check_in()
    {
        _s.Items[_id] = _s.Items[_id] with { Status = DeliveryStatus.Delivered };
        Assert.Equal(AdminError.Conflict, (await _svc.CheckInAsync(_id, At(Lat), Rep, null)).Error);
    }
    [Fact] public async Task A_photo_needs_an_unused_file_of_the_rep()
    {
        var f = Guid.NewGuid();
        Assert.Equal(AdminError.Invalid, (await _svc.AddPhotoAsync(_id, new PhotoInput(f, null, null, null), Rep, null)).Error);
        _s.Files.Add((f, _rep));
        Assert.True((await _svc.AddPhotoAsync(_id, new PhotoInput(f, null, null, null), Rep, null)).Succeeded);
    }
    [Fact] public async Task Photo_position_needs_both_coordinates()
    {
        _s.Files.Add((Guid.NewGuid(), _rep));
        Assert.Equal(AdminError.Invalid, (await _svc.AddPhotoAsync(_id, new PhotoInput(Guid.NewGuid(), null, 30m, null), Rep, null)).Error);
    }
    [Fact] public async Task Delivering_needs_a_check_in_then_a_photo()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.DeliverAsync(_id, new DeliverInput(null), Rep, null)).Error);
        await _svc.CheckInAsync(_id, At(Lat), Rep, null);
        var r = await _svc.DeliverAsync(_id, new DeliverInput(null), Rep, null);
        Assert.Equal(AdminError.Invalid, r.Error); Assert.Contains("photo", r.Message);
        Assert.Empty(_ev.Published);
    }
    [Fact] public async Task Delivering_publishes_the_order_event_once()
    {
        var f = Guid.NewGuid(); _s.Files.Add((f, _rep));
        await _svc.CheckInAsync(_id, At(Lat), Rep, null);
        await _svc.AddPhotoAsync(_id, new PhotoInput(f, null, null, null), Rep, null);
        var r = await _svc.DeliverAsync(_id, new DeliverInput(Guid.NewGuid()), Rep, null);
        Assert.True(r.Succeeded); Assert.Equal(DeliveryStatus.Delivered, r.Value!.Delivery.Status);
        var e = Assert.Single(_ev.Published); Assert.Equal("ontheway", e.From); Assert.Equal("delivered", e.To);
        Assert.True((await _svc.DeliverAsync(_id, new DeliverInput(null), Rep, null)).Succeeded);
        Assert.Single(_ev.Published);
    }
    [Fact] public async Task A_failing_event_does_not_undo_the_delivery()
    {
        var f = Guid.NewGuid(); _s.Files.Add((f, _rep)); _ev.Fail = true;
        await _svc.CheckInAsync(_id, At(Lat), Rep, null);
        await _svc.AddPhotoAsync(_id, new PhotoInput(f, null, null, null), Rep, null);
        Assert.True((await _svc.DeliverAsync(_id, new DeliverInput(null), Rep, null)).Succeeded);
    }
    [Fact] public async Task A_supervisor_sees_only_their_areas()
    {
        Assert.True((await _svc.GetAsync(_id, Supervisor, default)).Succeeded);
        var elsewhere = new DeliveryCaller(Guid.NewGuid(), false, true, [$"area:{Guid.NewGuid()}"]);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(_id, elsewhere, default)).Error);
        Assert.Empty((await _svc.ListAsync(new DeliveryQuery(null, null, null, null, null, false, 0, 20), elsewhere, default)).Value!.Items);
    }
    [Fact] public async Task A_rep_lists_only_their_own()
    {
        _s.Items[Guid.NewGuid()] = _s.Items[_id] with { Id = Guid.NewGuid(), AssignedTo = Guid.NewGuid() };
        Assert.Single((await _svc.ListAsync(new DeliveryQuery(null, null, null, null, null, false, 0, 20), Rep, default)).Value!.Items);
    }
    [Fact] public async Task List_refuses_an_unknown_status() =>
        Assert.Equal(AdminError.Invalid, (await _svc.ListAsync(new DeliveryQuery("lost", null, null, null, null, false, 0, 20), Rep, default)).Error);
}

public class EfDeliveryStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static async Task ExecAsync(string sql) { await using var c = new NpgsqlConnection(Conn); await c.OpenAsync(); await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync(); }
    private static async Task<Guid> UserAsync() { var id = Guid.NewGuid(); await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'U {Tag()}', '{id:N}@t.com', true)"); return id; }

    [PgFact]
    public async Task A_dispatched_order_is_checked_in_photographed_and_delivered()
    {
        var rep = await UserAsync(); var ph = Guid.NewGuid(); var order = Guid.NewGuid(); var asg = Guid.NewGuid(); var file = Guid.NewGuid();
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, latitude, longitude) VALUES ('{ph}', 'D{Tag()}', 'Ph {Tag()}', 30.0, 31.0)");
        await ExecAsync($"INSERT INTO customer_order (id, pharmacy_id, status, payment_method, gross_total, net_total) VALUES ('{order}', '{ph}', 'requested', 'cash', 100, 100)");
        await ExecAsync($"UPDATE customer_order SET status = 'accepted' WHERE id = '{order}'; UPDATE customer_order SET status = 'preparing' WHERE id = '{order}'; UPDATE customer_order SET status = 'ontheway' WHERE id = '{order}'");
        await ExecAsync($"INSERT INTO delivery_assignment (id, order_id, assigned_to, status) VALUES ('{asg}', '{order}', '{rep}', 'assigned')");
        await ExecAsync($"INSERT INTO stored_file (id, owner_type, owner_id, storage_key, content_type, size_bytes, uploaded_by, expires_at) VALUES ('{file}', 'delivery_pod', '{rep}', 'k/{file:N}', 'image/jpeg', 100, '{rep}', now() + interval '2 years')");

        await using var db = NewDb(); var store = new EfDeliveryStore(db); var ev = new RecordingEvents(); var svc = new DeliveryService(store, ev);
        var who = new DeliveryCaller(rep, true, false, []);
        Assert.Equal(50m, await store.RadiusAsync());
        Assert.Equal(100m, await store.MaxAccuracyAsync());
        Assert.Single((await svc.ListAsync(new(null, null, null, null, null, false, 0, 20), who, default)).Value!.Items);

        Assert.Equal(AdminError.Invalid, (await svc.DeliverAsync(asg, new(null), who, null)).Error);
        var client = Guid.NewGuid();
        Assert.Equal(AdminError.Invalid, (await svc.CheckInAsync(asg, new(client, 30.01m, 31.0m, 5, null, false, null), who, null)).Error);
        var ci = await svc.CheckInAsync(asg, new(client, 30.0001m, 31.0m, 5, DateTimeOffset.UtcNow, false, null), who, null);
        Assert.True(ci.Value!.CheckIn.WithinZone);
        Assert.True((await svc.CheckInAsync(asg, new(client, 30.0001m, 31.0m, 5, null, false, null), who, null)).Value!.Replayed);
        Assert.Equal(AdminError.Invalid, (await svc.DeliverAsync(asg, new(null), who, null)).Error);   // no photo yet

        Assert.True((await svc.AddPhotoAsync(asg, new(file, DateTimeOffset.UtcNow, 30.0m, 31.0m), who, null)).Succeeded);
        Assert.Equal(AdminError.Invalid, (await svc.AddPhotoAsync(asg, new(file, null, null, null), who, null)).Error);   // used

        var done = await svc.DeliverAsync(asg, new(Guid.NewGuid()), who, null);
        Assert.Equal("delivered", done.Value!.Delivery.Status); Assert.Single(done.Value.CheckIns); Assert.Single(done.Value.Photos);
        Assert.Single(ev.Published);
        Assert.True((await svc.DeliverAsync(asg, new(null), who, null)).Succeeded);
        Assert.Single(ev.Published);
        Assert.Equal(AdminError.Conflict, (await svc.CheckInAsync(asg, new(null, 30.0m, 31.0m, null, null, false, null), who, null)).Error);

        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        Assert.Equal("delivered", (string)(await new NpgsqlCommand($"SELECT status FROM customer_order WHERE id = '{order}'", c).ExecuteScalarAsync())!);
        Assert.Equal(1L, (long)(await new NpgsqlCommand($"SELECT count(*) FROM order_status_history WHERE order_id = '{order}' AND to_status = 'delivered'", c).ExecuteScalarAsync())!);
    }

    [PgFact]
    public async Task A_far_check_in_is_flagged_and_a_supervisor_sees_it_by_area()
    {
        var rep = await UserAsync(); var ph = Guid.NewGuid(); var order = Guid.NewGuid(); var asg = Guid.NewGuid(); var area = Guid.NewGuid(); var other = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{area}', 'A{Tag()}', 'A', 'أ')");
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, latitude, longitude, area_id) VALUES ('{ph}', 'D{Tag()}', 'Ph {Tag()}', 30.0, 31.0, '{area}')");
        await ExecAsync($"INSERT INTO customer_order (id, pharmacy_id, status, payment_method, gross_total, net_total) VALUES ('{order}', '{ph}', 'requested', 'cash', 100, 100)");
        await ExecAsync($"UPDATE customer_order SET status = 'accepted' WHERE id = '{order}'; UPDATE customer_order SET status = 'preparing' WHERE id = '{order}'; UPDATE customer_order SET status = 'ontheway' WHERE id = '{order}'");
        await ExecAsync($"INSERT INTO delivery_assignment (id, order_id, assigned_to, status) VALUES ('{asg}', '{order}', '{rep}', 'assigned')");
        await using var db = NewDb(); var svc = new DeliveryService(new EfDeliveryStore(db), new RecordingEvents());
        var who = new DeliveryCaller(rep, true, false, []);
        Assert.False((await svc.CheckInAsync(asg, new(null, 30.01m, 31.0m, null, null, true, "closed street"), who, null)).Value!.CheckIn.WithinZone);
        var sup = new DeliveryCaller(Guid.NewGuid(), false, true, [$"area:{area}"]);
        Assert.Contains((await svc.ListAsync(new(null, null, null, null, null, true, 0, 100), sup, default)).Value!.Items, d => d.Id == asg && d.Flagged);
        var away = new DeliveryCaller(Guid.NewGuid(), false, true, [$"area:{other}"]);
        Assert.DoesNotContain((await svc.ListAsync(new(null, null, null, null, null, true, 0, 100), away, default)).Value!.Items, d => d.Id == asg);
    }
}
