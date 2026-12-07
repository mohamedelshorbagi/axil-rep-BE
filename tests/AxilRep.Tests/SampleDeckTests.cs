using AxilRep.Application.Admin;
using AxilRep.Application.Decks;
using AxilRep.Application.Samples;
using AxilRep.Application.Targets;
using AxilRep.Infrastructure.Decks;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Samples;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class FakeSampleStore : ISampleStore
{
    public Dictionary<Guid, TargetRep> Reps { get; } = [];
    public Dictionary<(Guid, Guid), int> Bal { get; } = [];
    public List<(Guid Rep, string Type, int Units)> Log { get; } = [];
    public Task<TargetRep?> RepAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Reps.GetValueOrDefault(id));
    public Task<IReadOnlyList<SampleBalanceRow>> BalancesAsync(Guid rep, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SampleBalanceRow>>(Bal.Where(b => b.Key.Item1 == rep).Select(b => new SampleBalanceRow(b.Key.Item2, "P", "P", "ص", b.Value)).ToList());
    public Task<SampleMovementPage> MovementsAsync(Guid rep, Guid? product, int skip, int take, CancellationToken ct = default) =>
        Task.FromResult(new SampleMovementPage(Log.Where(l => l.Rep == rep).Select((l, i) => new SampleMovementRow(i, Guid.Empty, "P", l.Type, l.Units, null, null, DateTimeOffset.UtcNow)).ToList(), Log.Count(l => l.Rep == rep)));
    public Task<SampleOutcome> MoveAsync(Guid rep, Guid product, string type, int units, string? note, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        if (product == Guid.Empty) return Task.FromResult(SampleOutcome.UnknownProduct);
        var cur = Bal.GetValueOrDefault((rep, product));
        if (cur + units < 0) return Task.FromResult(SampleOutcome.WouldGoBelowZero);
        Bal[(rep, product)] = cur + units; Log.Add((rep, type, units)); return Task.FromResult(SampleOutcome.Ok);
    }
}

public class SampleServiceTests
{
    private readonly FakeSampleStore _store = new(); private readonly SampleService _svc; private readonly Guid _area = Guid.NewGuid();
    private readonly TargetRep _rep; private readonly Guid _product = Guid.NewGuid();
    private SampleCaller Rep => new(_rep.Id, false, []);
    private SampleCaller Manager => new(Guid.NewGuid(), true, [$"area:{_area}"]);
    public SampleServiceTests() { _svc = new SampleService(_store); _rep = new TargetRep(Guid.NewGuid(), "R", true, [_area]); _store.Reps[_rep.Id] = _rep; }

    [Fact]
    public async Task A_manager_allocates_and_the_rep_returns_but_never_below_zero()
    {
        var r = await _svc.AllocateAsync(new(_rep.Id, _product, 20, "Q1"), Manager, null);
        Assert.Equal(20, r.Value!.Single().Units);
        Assert.Equal(15, (await _svc.ReturnAsync(new(_product, 5, null), Rep, null)).Value!.Single().Units);
        Assert.Equal(AdminError.Conflict, (await _svc.ReturnAsync(new(_product, 16, null), Rep, null)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.AdjustAsync(new(_rep.Id, _product, -16, "count"), Manager, null)).Error);
        Assert.Equal(10, (await _svc.AdjustAsync(new(_rep.Id, _product, -5, "damaged"), Manager, null)).Value!.Single().Units);
    }

    [Fact]
    public async Task Allocation_and_adjustment_are_checked_and_limited_to_managers_in_scope()
    {
        Assert.Equal(AdminError.Forbidden, (await _svc.AllocateAsync(new(_rep.Id, _product, 5, null), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AllocateAsync(new(_rep.Id, _product, 0, null), Manager, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AllocateAsync(new(_rep.Id, Guid.Empty, 5, null), Manager, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AdjustAsync(new(_rep.Id, _product, 5, " "), Manager, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AdjustAsync(new(_rep.Id, _product, 0, "x"), Manager, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.AllocateAsync(new(_rep.Id, _product, 5, null), new(Guid.NewGuid(), true, [$"area:{Guid.NewGuid()}"]), null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.AllocateAsync(new(Guid.NewGuid(), _product, 5, null), Manager, null)).Error);
    }

    [Fact]
    public async Task A_rep_sees_only_their_own_samples()
    {
        await _svc.AllocateAsync(new(_rep.Id, _product, 7, null), Manager, null);
        Assert.Single((await _svc.BalancesAsync(null, Rep)).Value!);
        Assert.Equal(AdminError.Forbidden, (await _svc.BalancesAsync(Guid.NewGuid(), Rep)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.MovementsAsync(_rep.Id, null, 0, 10, new(Guid.NewGuid(), false, []))).Error);
        Assert.Single((await _svc.BalancesAsync(_rep.Id, Manager)).Value!);
        Assert.Equal(1, (await _svc.MovementsAsync(null, null, 0, 10, Rep)).Value!.Total);
    }
}

internal sealed class FakeDeckStore : IDeckStore
{
    public Dictionary<Guid, DeckView> Decks { get; } = [];
    public Dictionary<Guid, DeckVersionView> Versions { get; } = [];
    public HashSet<Guid> Files { get; } = [];
    public HashSet<(Guid Rep, Guid Visit)> Visits { get; } = [];
    public HashSet<Guid> Seen { get; } = [];
    public Task<bool> LineExistsAsync(Guid id, CancellationToken ct = default) => Task.FromResult(id != Guid.Empty);
    public Task<Guid> CreateDeckAsync(DeckInput i, Guid by, AuditRecord audit, CancellationToken ct = default) { var id = Guid.NewGuid(); Decks[id] = new(id, i.Title!, i.LineId, true, DateTimeOffset.UtcNow, null, null); return Task.FromResult(id); }
    public Task<DeckView?> GetDeckAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Decks.GetValueOrDefault(id));
    public Task<bool> UpdateDeckAsync(Guid id, string title, Guid? line, bool active, AuditRecord audit, CancellationToken ct = default) { Decks[id] = Decks[id] with { Title = title, LineId = line, Active = active }; return Task.FromResult(true); }
    public Task<IReadOnlyList<DeckView>> ListDecksAsync(bool activeOnly, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeckView>>(Decks.Values.Where(d => !activeOnly || (d.Active && Versions.Values.Any(v => v.DeckId == d.Id && v.Status == "published"))).ToList());
    public Task<IReadOnlyList<DeckVersionView>> VersionsAsync(Guid deckId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DeckVersionView>>(Versions.Values.Where(v => v.DeckId == deckId).OrderByDescending(v => v.VersionNo).ToList());
    public Task<bool> FileUsableAsync(Guid f, CancellationToken ct = default) => Task.FromResult(Files.Contains(f) && !Versions.Values.Any(v => v.FileId == f));
    public Task<Guid?> AddVersionAsync(Guid deckId, string kind, Guid file, int? slides, string? note, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid(); var n = Versions.Values.Where(v => v.DeckId == deckId).Select(v => v.VersionNo).DefaultIfEmpty(0).Max() + 1;
        Versions[id] = new(id, deckId, n, kind, file, slides, "draft", null, note, DateTimeOffset.UtcNow); return Task.FromResult<Guid?>(id);
    }
    public Task<DeckVersionView?> GetVersionAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Versions.GetValueOrDefault(id));
    public Task<PublishOutcome> PublishAsync(Guid id, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Versions.TryGetValue(id, out var v)) return Task.FromResult(PublishOutcome.NotFound);
        if (v.Status != "draft") return Task.FromResult(PublishOutcome.NotDraft);
        Versions[id] = v with { Status = "published", PublishedAt = DateTimeOffset.UtcNow }; return Task.FromResult(PublishOutcome.Ok);
    }
    public Task<bool> DeleteDraftAsync(Guid id, AuditRecord audit, CancellationToken ct = default) => Task.FromResult(Versions.TryGetValue(id, out var v) && v.Status == "draft" && Versions.Remove(id));
    public Task<IReadOnlyList<ManifestItem>> ManifestAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ManifestItem>>([]);
    public Task<bool> RepOwnsVisitAsync(Guid rep, Guid visit, CancellationToken ct = default) => Task.FromResult(Visits.Contains((rep, visit)));
    public Task<UsageStore> AddUsageAsync(Guid rep, UsageEventInput e, CancellationToken ct = default) => Task.FromResult(Seen.Add(e.ClientEventId) ? UsageStore.Inserted : UsageStore.Duplicate);
    public Task<UsageReport> UsageAsync(Guid deckId, int? v, DateTimeOffset? f, DateTimeOffset? t, CancellationToken ct = default) => Task.FromResult(new UsageReport(deckId, v, []));
}

public class DeckServiceTests
{
    private readonly FakeDeckStore _store = new(); private readonly DeckService _svc; private static readonly DeckCaller Mgr = new(Guid.NewGuid(), true); private static readonly DeckCaller Rep = new(Guid.NewGuid(), false);
    public DeckServiceTests() => _svc = new DeckService(_store);
    private Guid File() { var f = Guid.NewGuid(); _store.Files.Add(f); return f; }
    private async Task<(Guid Deck, Guid Version)> PublishedAsync(int slides = 10)
    {
        var d = (await _svc.CreateAsync(new("Deck", null), Mgr, null)).Value!;
        var v = (await _svc.AddVersionAsync(d.Id, new("PDF", File(), slides, null), Mgr, null)).Value!;
        await _svc.PublishAsync(v.Id, Mgr, null); return (d.Id, v.Id);
    }

    [Fact]
    public async Task Versions_number_up_publish_once_and_a_published_one_cannot_be_deleted()
    {
        var d = (await _svc.CreateAsync(new(" Deck ", null), Mgr, null)).Value!;
        Assert.Equal("Deck", d.Title);
        var v1 = (await _svc.AddVersionAsync(d.Id, new("pdf", File(), 12, "first"), Mgr, null)).Value!;
        var v2 = (await _svc.AddVersionAsync(d.Id, new("pptx", File(), null, null), Mgr, null)).Value!;
        Assert.Equal((1, 2), (v1.VersionNo, v2.VersionNo));
        Assert.Equal("published", (await _svc.PublishAsync(v1.Id, Mgr, null)).Value!.Status);
        Assert.Equal(AdminError.Conflict, (await _svc.PublishAsync(v1.Id, Mgr, null)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.DeleteDraftAsync(v1.Id, Mgr, null)).Error);
        Assert.True((await _svc.DeleteDraftAsync(v2.Id, Mgr, null)).Succeeded);
    }

    [Fact]
    public async Task Version_input_is_checked_and_a_file_is_used_once()
    {
        var d = (await _svc.CreateAsync(new("Deck", null), Mgr, null)).Value!; var f = File();
        Assert.Equal(AdminError.Invalid, (await _svc.AddVersionAsync(d.Id, new("zip", f, null, null), Mgr, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddVersionAsync(d.Id, new("pdf", f, 0, null), Mgr, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AddVersionAsync(d.Id, new("pdf", Guid.NewGuid(), null, null), Mgr, null)).Error);
        Assert.True((await _svc.AddVersionAsync(d.Id, new("pdf", f, null, null), Mgr, null)).Succeeded);
        Assert.Equal(AdminError.Invalid, (await _svc.AddVersionAsync(d.Id, new("pdf", f, null, null), Mgr, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.AddVersionAsync(Guid.NewGuid(), new("pdf", File(), null, null), Mgr, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.AddVersionAsync(d.Id, new("pdf", File(), null, null), Rep, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(new(" ", null), Mgr, null)).Error);
    }

    [Fact]
    public async Task A_rep_sees_only_active_decks_with_a_published_version_and_only_the_published_versions()
    {
        var (deck, _) = await PublishedAsync();
        var hidden = (await _svc.CreateAsync(new("Draft only", null), Mgr, null)).Value!;
        await _svc.AddVersionAsync(deck, new("pdf", File(), null, null), Mgr, null);
        Assert.Equal([deck], (await _svc.ListAsync(Rep)).Value!.Select(d => d.Id));
        Assert.Equal(2, (await _svc.ListAsync(Mgr)).Value!.Count);
        Assert.Single((await _svc.GetAsync(deck, Rep)).Value!.Versions);
        Assert.Equal(2, (await _svc.GetAsync(deck, Mgr)).Value!.Versions.Count);
        await _svc.UpdateAsync(deck, new(null, null), false, Mgr, null);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(deck, Rep)).Error);
        _ = hidden;
    }

    [Fact]
    public async Task Usage_events_are_saved_once_and_bad_ones_are_reported_without_blocking_the_rest()
    {
        var (_, version) = await PublishedAsync(slides: 5); var visit = Guid.NewGuid(); _store.Visits.Add((Rep.UserId, visit));
        var draft = (await _svc.AddVersionAsync((await _svc.CreateAsync(new("D2", null), Mgr, null)).Value!.Id, new("pdf", File(), null, null), Mgr, null)).Value!;
        var e1 = new UsageEventInput(Guid.NewGuid(), visit, version, 2, 30, DateTimeOffset.UtcNow);
        var batch = new UsageUpload([e1, e1, e1 with { ClientEventId = Guid.NewGuid(), SlideNo = 6 }, e1 with { ClientEventId = Guid.NewGuid(), Seconds = -1 },
            e1 with { ClientEventId = Guid.NewGuid(), VisitId = Guid.NewGuid() }, e1 with { ClientEventId = Guid.NewGuid(), DeckVersionId = draft.Id }, e1 with { ClientEventId = Guid.Empty }]);
        var r = (await _svc.UploadUsageAsync(batch, Rep)).Value!;
        Assert.Equal((1, 1, 5), (r.Accepted, r.Duplicates, r.Rejected));
        Assert.Equal(["accepted", "duplicate", "rejected"], r.Items.Take(3).Select(i => i.Result));
        Assert.Equal(AdminError.Invalid, (await _svc.UploadUsageAsync(new([]), Rep)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.UsageAsync(Guid.NewGuid(), null, null, null, Rep)).Error);
    }
}

public class EfSampleDeckTests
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
        await ExecAsync($"INSERT INTO stored_file (id, owner_type, owner_id, storage_key, content_type, size_bytes, expires_at) VALUES ('{id}', 'deck_version', '{Guid.NewGuid()}', 'k/{id:N}', 'application/pdf', 2048, now() + interval '1 year')");
        return id;
    }
    private static async Task<Guid> DoctorVisitAsync(Guid rep)
    {
        var d = Guid.NewGuid(); var v = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name) VALUES ('{d}', 'Dr {Tag()}')");
        await ExecAsync($"INSERT INTO visit (id, rep_id, doctor_id, client_visit_id, latitude, longitude, within_zone) VALUES ('{v}', '{rep}', '{d}', '{Guid.NewGuid()}', 30, 31, true)");
        return v;
    }

    [PgFact]
    public async Task Sample_balances_move_only_through_the_log_and_never_go_below_zero()
    {
        var rep = await UserAsync(); var mgr = await UserAsync(); var p = await ProductAsync();
        await using var db = NewDb(); var store = new EfSampleStore(db);
        Assert.Equal(SampleOutcome.UnknownProduct, await store.MoveAsync(rep, Guid.NewGuid(), "allocation", 5, null, mgr, A));
        Assert.Equal(SampleOutcome.Ok, await store.MoveAsync(rep, p, "allocation", 30, "Q1", mgr, new(mgr, "samples.allocate", "sample_balance", rep.ToString())));
        Assert.Equal(SampleOutcome.Ok, await store.MoveAsync(rep, p, "return", -10, null, rep, A));
        Assert.Equal(SampleOutcome.WouldGoBelowZero, await store.MoveAsync(rep, p, "return", -21, null, rep, A));
        Assert.Equal(SampleOutcome.WouldGoBelowZero, await store.MoveAsync(rep, p, "adjustment", -21, "count", mgr, A));
        Assert.Equal(20, (await store.BalancesAsync(rep)).Single().Units);
        Assert.Equal(SampleOutcome.Ok, await store.MoveAsync(rep, p, "adjustment", -20, "lost", mgr, A));
        var page = await store.MovementsAsync(rep, p, 0, 10);
        Assert.Equal((3, "adjustment"), (page.Total, page.Items[0].Type));   // refused moves leave no trace
        Assert.Equal(0, (await store.BalancesAsync(rep)).Single().Units);
        Assert.NotNull(await store.RepAsync(rep)); Assert.Null(await store.RepAsync(Guid.NewGuid()));
    }

    [PgFact]
    public async Task Deck_versions_number_up_lock_on_publish_feed_the_manifest_and_record_slide_usage_once()
    {
        var mgr = await UserAsync(); var rep = await UserAsync(); var other = await UserAsync(); var f1 = await FileAsync(); var f2 = await FileAsync();
        var visit = await DoctorVisitAsync(rep);
        await using var db = NewDb(); var store = new EfDeckStore(db);
        var deck = await store.CreateDeckAsync(new("Deck " + Tag(), null), mgr, new(mgr, "deck.create", "deck", null));
        Assert.True(await store.FileUsableAsync(f1));
        var v1 = (await store.AddVersionAsync(deck, "pdf", f1, 5, "first", mgr, A))!.Value;
        Assert.Null(await store.AddVersionAsync(deck, "pdf", f1, 5, null, mgr, A));
        var v2 = (await store.AddVersionAsync(deck, "pdf", f2, 8, null, mgr, A))!.Value;
        Assert.Equal((1, 2), ((await store.GetVersionAsync(v1))!.VersionNo, (await store.GetVersionAsync(v2))!.VersionNo));
        Assert.DoesNotContain(await store.ManifestAsync(), m => m.DeckId == deck);
        Assert.DoesNotContain(await store.ListDecksAsync(true), d => d.Id == deck);
        Assert.Equal(PublishOutcome.Ok, await store.PublishAsync(v1, mgr, A));
        Assert.Equal(PublishOutcome.NotDraft, await store.PublishAsync(v1, mgr, A));
        Assert.Equal(PublishOutcome.NotFound, await store.PublishAsync(Guid.NewGuid(), mgr, A));
        Assert.False(await store.DeleteDraftAsync(v1, A));
        var m1 = (await store.ManifestAsync()).Single(m => m.DeckId == deck);
        Assert.Equal((v1, 1, 2048L, "application/pdf"), (m1.VersionId, m1.VersionNo, m1.FileSizeBytes, m1.ContentType));
        await store.PublishAsync(v2, mgr, A);
        Assert.Equal(2, (await store.ManifestAsync()).Single(m => m.DeckId == deck).VersionNo);
        Assert.Equal((2, null), ((await store.GetDeckAsync(deck))!.LatestPublished, (await store.GetDeckAsync(deck))!.DraftVersion));

        Assert.True(await store.RepOwnsVisitAsync(rep, visit)); Assert.False(await store.RepOwnsVisitAsync(other, visit));
        var ev = new UsageEventInput(Guid.NewGuid(), visit, v2, 3, 45, DateTimeOffset.UtcNow);
        Assert.Equal(UsageStore.Inserted, await store.AddUsageAsync(rep, ev));
        Assert.Equal(UsageStore.Duplicate, await store.AddUsageAsync(rep, ev));
        await store.AddUsageAsync(rep, ev with { ClientEventId = Guid.NewGuid(), Seconds = 15 });
        var report = await store.UsageAsync(deck, 2, null, null);
        Assert.Equal((3, 2, 60L, 30d), (report.Slides.Single().SlideNo, report.Slides.Single().Views, report.Slides.Single().TotalSeconds, report.Slides.Single().AverageSeconds));
        Assert.Empty((await store.UsageAsync(deck, 1, null, null)).Slides);
        Assert.Empty((await store.UsageAsync(deck, null, DateTimeOffset.UtcNow.AddDays(1), null)).Slides);
        await Assert.ThrowsAnyAsync<Exception>(() => new EfDeckStore(NewDb()).AddUsageAsync(rep, ev with { ClientEventId = Guid.NewGuid(), SlideNo = 9 }));   // beyond the 8 slides
    }
}
