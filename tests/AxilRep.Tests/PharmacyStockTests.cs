using AxilRep.Application.Admin;
using AxilRep.Application.PharmacyStock;
using AxilRep.Infrastructure.PharmacyStock;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class FakePharmacyStockStore : IPharmacyStockStore
{
    public Dictionary<Guid, PharmacyPlace> Pharmacies { get; } = [];
    public HashSet<(Guid Rep, Guid Pharmacy)> Access { get; } = [];
    public HashSet<Guid> Products { get; } = [];
    public Dictionary<Guid, VisitRef> Visits { get; } = [];
    public List<(Guid Pharmacy, Guid Product, int Qty, Guid? Client)> Records { get; } = [];
    public Dictionary<(Guid, Guid), AvailabilityInput> Avail { get; } = [];
    public HashSet<Guid> Files { get; } = [];
    public List<VisitPhotoView> Photos { get; } = [];
    public Task<PharmacyPlace?> PharmacyAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Pharmacies.GetValueOrDefault(id));
    public Task<bool> RepMayWorkWithAsync(Guid rep, Guid ph, CancellationToken ct = default) => Task.FromResult(Access.Contains((rep, ph)));
    public Task<int> CountProductsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) => Task.FromResult(ids.Count(Products.Contains));
    public Task<VisitRef?> VisitAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Visits.GetValueOrDefault(id));
    public Task<RecordStockResult> RecordAsync(Guid ph, Guid? visit, IReadOnlyList<StockItemInput> items, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        int s = 0, d = 0;
        foreach (var i in items) { if (i.ClientRecordId is { } c && Records.Any(r => r.Client == c)) d++; else { Records.Add((ph, i.ProductId, i.Quantity, i.ClientRecordId)); s++; } }
        return Task.FromResult(new RecordStockResult(s, d));
    }
    public Task<IReadOnlyList<StockLine>> LatestAsync(Guid ph, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StockLine>>(Records.Where(r => r.Pharmacy == ph).GroupBy(r => r.Product).Select(g => new StockLine(g.Key, "P", "P", "ص", g.Last().Qty, DateTimeOffset.UtcNow, null)).ToList());
    public Task<IReadOnlyList<StockHistoryRow>> HistoryAsync(Guid ph, Guid product, int take, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StockHistoryRow>>(Records.Where(r => r.Pharmacy == ph && r.Product == product).Select(r => new StockHistoryRow(Guid.NewGuid(), r.Qty, null, null, DateTimeOffset.UtcNow)).ToList());
    public Task<bool> SetAvailabilityAsync(Guid visit, IReadOnlyList<AvailabilityInput> items, AuditRecord audit, CancellationToken ct = default)
    {
        foreach (var i in items) Avail[(visit, i.ProductId)] = i; return Task.FromResult(true);
    }
    public Task<IReadOnlyList<AvailabilityRow>> AvailabilityAsync(Guid visit, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AvailabilityRow>>(Avail.Where(a => a.Key.Item1 == visit).Select(a => new AvailabilityRow(a.Key.Item2, "P", "P", "ص", a.Value.Available, a.Value.Quantity)).ToList());
    public Task<bool> PhotoFileUsableAsync(Guid f, CancellationToken ct = default) => Task.FromResult(Files.Contains(f) && !Photos.Any(p => p.FileId == f));
    public Task<VisitPhotoView?> AddPhotoAsync(Guid visit, VisitPhotoRequest r, AuditRecord audit, CancellationToken ct = default)
    {
        var prior = r.ClientPhotoId is { } c ? Photos.FirstOrDefault(p => p.Id == c) : null;
        if (prior is not null) return Task.FromResult<VisitPhotoView?>(prior);
        if (!Files.Contains(r.FileId) || Photos.Any(p => p.FileId == r.FileId)) return Task.FromResult<VisitPhotoView?>(null);
        var v = new VisitPhotoView(r.ClientPhotoId ?? Guid.NewGuid(), visit, r.FileId, r.Caption, r.TakenAt, DateTimeOffset.UtcNow); Photos.Add(v); return Task.FromResult<VisitPhotoView?>(v);
    }
    public Task<IReadOnlyList<VisitPhotoView>> PhotosAsync(Guid visit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VisitPhotoView>>(Photos.Where(p => p.VisitId == visit).ToList());
}

public class PharmacyStockServiceTests
{
    private readonly FakePharmacyStockStore _s = new(); private readonly PharmacyStockService _svc;
    private readonly Guid _rep = Guid.NewGuid(), _area = Guid.NewGuid(), _ph = Guid.NewGuid(), _product = Guid.NewGuid(), _visit = Guid.NewGuid();
    private StockCaller Rep => new(_rep, true, false, []);
    private StockCaller Manager => new(Guid.NewGuid(), false, true, [$"area:{_area}"]);
    public PharmacyStockServiceTests()
    {
        _svc = new PharmacyStockService(_s);
        _s.Pharmacies[_ph] = new(_ph, _area, true); _s.Access.Add((_rep, _ph)); _s.Products.Add(_product);
        _s.Visits[_visit] = new(_visit, _rep, _ph, "checked_in");
    }

    [Fact]
    public async Task A_rep_records_counts_and_the_latest_is_read_back_and_a_retry_changes_nothing()
    {
        var c = Guid.NewGuid();
        var first = (await _svc.RecordAsync(new(_ph, _visit, [new(_product, 12, c)]), Rep, null)).Value!;
        var retry = (await _svc.RecordAsync(new(_ph, _visit, [new(_product, 12, c)]), Rep, null)).Value!;
        Assert.Equal((1, 0, 0, 1), (first.Saved, first.Duplicates, retry.Saved, retry.Duplicates));
        await _svc.RecordAsync(new(_ph, null, [new(_product, 3, null)]), Rep, null);
        Assert.Equal(3, (await _svc.LatestAsync(_ph, Rep)).Value!.Single().Quantity);
        Assert.Equal(2, (await _svc.HistoryAsync(_ph, _product, 10, Manager)).Value!.Count);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2_000_000)]
    public async Task A_bad_quantity_is_rejected(int qty) =>
        Assert.Equal(AdminError.Invalid, (await _svc.RecordAsync(new(_ph, null, [new(_product, qty, null)]), Rep, null)).Error);

    [Fact]
    public async Task Recording_is_limited_to_reps_with_access_to_that_pharmacy_and_real_products_and_visits()
    {
        Assert.Equal(AdminError.Forbidden, (await _svc.RecordAsync(new(_ph, null, [new(_product, 1, null)]), Manager, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.RecordAsync(new(_ph, null, [new(_product, 1, null)]), new(Guid.NewGuid(), true, false, []), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.RecordAsync(new(_ph, null, [new(Guid.NewGuid(), 1, null)]), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.RecordAsync(new(_ph, null, [new(_product, 1, null), new(_product, 2, null)]), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.RecordAsync(new(_ph, null, []), Rep, null)).Error);
        var other = Guid.NewGuid(); _s.Visits[other] = new(other, Guid.NewGuid(), _ph, "checked_in");
        Assert.Equal(AdminError.NotFound, (await _svc.RecordAsync(new(_ph, other, [new(_product, 1, null)]), Rep, null)).Error);
        var elsewhere = Guid.NewGuid(); _s.Visits[elsewhere] = new(elsewhere, _rep, Guid.NewGuid(), "checked_in");
        Assert.Equal(AdminError.Invalid, (await _svc.RecordAsync(new(_ph, elsewhere, [new(_product, 1, null)]), Rep, null)).Error);
        _s.Pharmacies[_ph] = new(_ph, _area, false);
        Assert.Equal(AdminError.Invalid, (await _svc.RecordAsync(new(_ph, null, [new(_product, 1, null)]), Rep, null)).Error);
    }

    [Fact]
    public async Task Reading_follows_access_a_manager_reads_their_areas_and_a_stranger_sees_nothing()
    {
        _s.Records.Add((_ph, _product, 5, null));
        Assert.Single((await _svc.LatestAsync(_ph, Manager)).Value!);
        Assert.Equal(AdminError.NotFound, (await _svc.LatestAsync(_ph, new(Guid.NewGuid(), false, true, [$"area:{Guid.NewGuid()}"]))).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.LatestAsync(_ph, new(Guid.NewGuid(), true, false, []))).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.LatestAsync(Guid.NewGuid(), Rep)).Error);
    }

    [Fact]
    public async Task Availability_replaces_the_answer_drops_a_quantity_when_unavailable_and_locks_when_completed()
    {
        Assert.Equal(7, (await _svc.SetAvailabilityAsync(_visit, new([new(_product, true, 7)]), Rep, null)).Value!.Single().Quantity);
        var no = (await _svc.SetAvailabilityAsync(_visit, new([new(_product, false, null)]), Rep, null)).Value!.Single();
        Assert.False(no.Available); Assert.Null(no.Quantity);
        Assert.Equal(AdminError.Invalid, (await _svc.SetAvailabilityAsync(_visit, new([new(_product, false, 3)]), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SetAvailabilityAsync(_visit, new([new(_product, true, -1)]), Rep, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.SetAvailabilityAsync(_visit, new([new(_product, true, 1)]), new(Guid.NewGuid(), true, false, []), null)).Error);
        Assert.Single((await _svc.AvailabilityAsync(_visit, Manager)).Value!);
        _s.Visits[_visit] = _s.Visits[_visit] with { Status = "completed" };
        Assert.Equal(AdminError.Conflict, (await _svc.SetAvailabilityAsync(_visit, new([new(_product, true, 1)]), Rep, null)).Error);
    }

    [Fact]
    public async Task Doctor_visits_have_no_availability_or_shelf_photos()
    {
        var dv = Guid.NewGuid(); _s.Visits[dv] = new(dv, _rep, null, "checked_in");
        Assert.Equal(AdminError.Invalid, (await _svc.SetAvailabilityAsync(dv, new([new(_product, true, 1)]), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddPhotoAsync(dv, new(Guid.NewGuid(), null, null, null), Rep, null)).Error);
    }

    [Fact]
    public async Task A_photo_is_saved_once_per_file_and_a_retry_with_the_same_client_id_returns_the_first()
    {
        var f = Guid.NewGuid(); _s.Files.Add(f); var cid = Guid.NewGuid();
        var a = (await _svc.AddPhotoAsync(_visit, new(f, " shelf ", null, cid), Rep, null)).Value!;
        Assert.Equal("shelf", a.Caption);
        Assert.Equal(a.Id, (await _svc.AddPhotoAsync(_visit, new(f, "shelf", null, cid), Rep, null)).Value!.Id);
        Assert.Equal(AdminError.Invalid, (await _svc.AddPhotoAsync(_visit, new(f, null, null, null), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddPhotoAsync(_visit, new(Guid.NewGuid(), null, null, null), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddPhotoAsync(_visit, new(f, new string('x', 201), null, null), Rep, null)).Error);
        Assert.Single((await _svc.PhotosAsync(_visit, Rep)).Value!);
    }
}

public class EfPharmacyStockTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static readonly AuditRecord A = new(null, "t", "t", null);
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
    private static async Task<(Guid Pharmacy, Guid Area)> PharmacyAsync()
    {
        var area = Guid.NewGuid(); var ph = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{area}', 'S{Tag()}', 'A', 'أ')");
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, area_id) VALUES ('{ph}', 'SP{ph:N}', 'Ph {Tag()}', '{area}')");
        return (ph, area);
    }
    private static async Task<Guid> ProductAsync()
    {
        var line = Guid.NewGuid(); var p = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'L', 'ل')");
        await ExecAsync($"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{p}', 'P{Tag()}', '{line}', 'P', 'ص', 10, 12)");
        return p;
    }
    private static async Task<Guid> FileAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO stored_file (id, owner_type, owner_id, storage_key, content_type, size_bytes, expires_at) VALUES ('{id}', 'visit_photo', '{Guid.NewGuid()}', 'k/{id:N}', 'image/jpeg', 100, now() + interval '1 year')");
        return id;
    }
    private static async Task<Guid> PharmacyVisitAsync(Guid rep, Guid pharmacy, string status = "checked_in")
    {
        var v = Guid.NewGuid();
        var done = status == "completed" ? "now()" : "NULL";
        await ExecAsync($"INSERT INTO visit (id, rep_id, pharmacy_id, client_visit_id, latitude, longitude, within_zone, status, completed_at) VALUES ('{v}', '{rep}', '{pharmacy}', '{Guid.NewGuid()}', 30, 31, true, '{status}', {done})");
        return v;
    }

    [PgFact]
    public async Task Counts_are_history_the_latest_is_read_and_a_client_id_is_stored_once()
    {
        var (ph, area) = await PharmacyAsync(); var rep = await UserAsync(); var p1 = await ProductAsync(); var p2 = await ProductAsync(); var visit = await PharmacyVisitAsync(rep, ph);
        await using var db = NewDb(); var store = new EfPharmacyStockStore(db); var cid = Guid.NewGuid();
        Assert.False(await store.RepMayWorkWithAsync(rep, ph));
        await ExecAsync($"INSERT INTO rep_area (rep_id, area_id) VALUES ('{rep}', '{area}')");
        Assert.True(await store.RepMayWorkWithAsync(rep, ph));
        Assert.Equal(2, await store.CountProductsAsync([p1, p2, Guid.NewGuid()]));
        Assert.Equal(new RecordStockResult(2, 0), await store.RecordAsync(ph, visit, [new(p1, 10, cid), new(p2, 4, null)], rep, new(rep, "pharmacy_stock.record", "pharmacy", ph.ToString())));
        Assert.Equal(new RecordStockResult(0, 1), await store.RecordAsync(ph, visit, [new(p1, 99, cid)], rep, A));
        await store.RecordAsync(ph, null, [new(p1, 6, null)], rep, A);
        var latest = (await store.LatestAsync(ph)).ToDictionary(l => l.ProductId);
        Assert.Equal((6, 4), (latest[p1].Quantity, latest[p2].Quantity));
        Assert.Equal([6, 10], (await store.HistoryAsync(ph, p1, 10)).Select(h => h.Quantity));
        Assert.Equal((area, true), ((await store.PharmacyAsync(ph))!.AreaId, (await store.PharmacyAsync(ph))!.Active));
        Assert.Equal(rep, (await store.VisitAsync(visit))!.RepId);
    }

    [PgFact]
    public async Task A_pharmacy_linked_to_the_reps_doctor_is_workable_even_outside_their_areas()
    {
        var (ph, _) = await PharmacyAsync(); var rep = await UserAsync(); var doc = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name) VALUES ('{doc}', 'Dr {Tag()}')");
        await ExecAsync($"INSERT INTO doctor_pharmacy (doctor_id, pharmacy_id) VALUES ('{doc}', '{ph}')");
        await using var db = NewDb(); var store = new EfPharmacyStockStore(db);
        Assert.False(await store.RepMayWorkWithAsync(rep, ph));
        await ExecAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{doc}', '{rep}')");
        Assert.True(await store.RepMayWorkWithAsync(rep, ph));
    }

    [PgFact]
    public async Task Availability_is_replaced_per_product_locks_with_the_completed_visit_and_photos_still_sync_late()
    {
        var (ph, _) = await PharmacyAsync(); var rep = await UserAsync(); var p = await ProductAsync(); var f1 = await FileAsync(); var f2 = await FileAsync();
        var open = await PharmacyVisitAsync(rep, ph); var done = await PharmacyVisitAsync(rep, ph, "completed");
        await using var db = NewDb(); var store = new EfPharmacyStockStore(db);
        Assert.True(await store.SetAvailabilityAsync(open, [new(p, true, 8)], new(rep, "visit.availability", "visit", open.ToString())));
        Assert.True(await store.SetAvailabilityAsync(open, [new(p, false, null)], A));
        var row = (await store.AvailabilityAsync(open)).Single();
        Assert.Equal((false, (int?)null), (row.Available, row.Quantity));
        Assert.False(await new EfPharmacyStockStore(NewDb()).SetAvailabilityAsync(done, [new(p, true, 1)], A));
        Assert.Empty(await store.AvailabilityAsync(done));

        var cid = Guid.NewGuid();
        var photo = (await store.AddPhotoAsync(done, new(f1, "late", DateTimeOffset.UtcNow, cid), A))!;   // a completed visit still accepts photos
        Assert.Equal(photo.Id, (await new EfPharmacyStockStore(NewDb()).AddPhotoAsync(done, new(f1, "late", null, cid), A))!.Id);
        Assert.Null(await new EfPharmacyStockStore(NewDb()).AddPhotoAsync(open, new(f1, null, null, Guid.NewGuid()), A));   // the file belongs to another photo
        Assert.False(await store.PhotoFileUsableAsync(f1)); Assert.True(await store.PhotoFileUsableAsync(f2));
        Assert.Single(await store.PhotosAsync(done)); Assert.Empty(await store.PhotosAsync(open));
    }
}
