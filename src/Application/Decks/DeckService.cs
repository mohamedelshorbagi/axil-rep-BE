using System.Text.Json;
using AxilRep.Application.Admin;

namespace AxilRep.Application.Decks;

public static class DeckKind { public static readonly string[] All = ["pdf", "pptx", "docx", "image", "video"]; }
public sealed record DeckCaller(Guid UserId, bool CanManage);
public sealed record DeckInput(string? Title, Guid? LineId);
public sealed record NewVersionRequest(string? Kind, Guid FileId, int? SlideCount, string? Note);
public sealed record DeckVersionView(Guid Id, Guid DeckId, int VersionNo, string Kind, Guid FileId, int? SlideCount, string Status, DateTimeOffset? PublishedAt, string? Note, DateTimeOffset CreatedAt);
public sealed record DeckView(Guid Id, string Title, Guid? LineId, bool Active, DateTimeOffset CreatedAt, int? LatestPublished, int? DraftVersion);
public sealed record DeckDetail(DeckView Deck, IReadOnlyList<DeckVersionView> Versions);
/// <summary>What the phone downloads to present offline: the latest published version of every active deck, and the file to fetch.</summary>
public sealed record ManifestItem(Guid DeckId, string Title, Guid? LineId, Guid VersionId, int VersionNo, string Kind, Guid FileId, long FileSizeBytes, string ContentType, int? SlideCount, DateTimeOffset PublishedAt);
public sealed record UsageEventInput(Guid ClientEventId, Guid VisitId, Guid DeckVersionId, int SlideNo, int Seconds, DateTimeOffset? ShownAt);
public sealed record UsageResult(Guid ClientEventId, string Result, string? Error);
public sealed record UsageUpload(IReadOnlyList<UsageEventInput>? Events);
public sealed record UsageBatchResult(int Accepted, int Duplicates, int Rejected, IReadOnlyList<UsageResult> Items);
public sealed record SlideUsage(int SlideNo, int Views, long TotalSeconds, double AverageSeconds);
public sealed record UsageReport(Guid DeckId, int? VersionNo, IReadOnlyList<SlideUsage> Slides);
public enum UsageStore { Inserted, Duplicate }
public enum PublishOutcome { Ok, NotFound, NotDraft }

public interface IDeckStore
{
    Task<bool> LineExistsAsync(Guid id, CancellationToken ct = default);
    Task<Guid> CreateDeckAsync(DeckInput i, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<DeckView?> GetDeckAsync(Guid id, CancellationToken ct = default);
    Task<bool> UpdateDeckAsync(Guid id, string title, Guid? lineId, bool active, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<DeckView>> ListDecksAsync(bool activeOnly, CancellationToken ct = default);
    Task<IReadOnlyList<DeckVersionView>> VersionsAsync(Guid deckId, CancellationToken ct = default);
    Task<bool> FileUsableAsync(Guid fileId, CancellationToken ct = default);
    /// <summary>Creates the next version number as a draft; null when the file is already used or the deck is gone.</summary>
    Task<Guid?> AddVersionAsync(Guid deckId, string kind, Guid fileId, int? slides, string? note, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<DeckVersionView?> GetVersionAsync(Guid versionId, CancellationToken ct = default);
    Task<PublishOutcome> PublishAsync(Guid versionId, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<bool> DeleteDraftAsync(Guid versionId, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<ManifestItem>> ManifestAsync(CancellationToken ct = default);
    /// <summary>Null when the rep has no such visit; otherwise whether the version is published and its slide count.</summary>
    Task<bool> RepOwnsVisitAsync(Guid repId, Guid visitId, CancellationToken ct = default);
    Task<UsageStore> AddUsageAsync(Guid repId, UsageEventInput e, CancellationToken ct = default);
    Task<UsageReport> UsageAsync(Guid deckId, int? versionNo, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default);
}

/// <summary>
/// The e-detailing library. A manager makes decks and adds versions (a draft first, then published and locked; a change is a new version). Reps get the latest published version of each
/// active deck as an offline manifest, and upload how long each slide was shown during a visit. Usage events are idempotent by the phone's event id.
/// </summary>
public sealed class DeckService(IDeckStore store)
{
    public const int MaxTitle = 200, MaxNote = 500, MaxSlides = 2000, MaxSeconds = 86_400, MaxBatch = 500;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static AdminResult<T> Denied<T>() => Fail<T>(AdminError.Forbidden, "Only a manager works with decks.");

    public async Task<AdminResult<DeckView>> CreateAsync(DeckInput i, DeckCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Denied<DeckView>();
        var title = Blank(i.Title);
        if (title is null || title.Length > MaxTitle) return Fail<DeckView>(AdminError.Invalid, $"A title of up to {MaxTitle} characters is required.");
        if (i.LineId is { } l && !await store.LineExistsAsync(l, ct)) return Fail<DeckView>(AdminError.Invalid, "Unknown product line.");
        var id = await store.CreateDeckAsync(i with { Title = title }, who.UserId, new AuditRecord(who.UserId, "deck.create", "deck", null, AfterJson: Json(new { title, i.LineId }), Ip: ip), ct);
        return AdminResult<DeckView>.Ok((await store.GetDeckAsync(id, ct))!);
    }

    public async Task<AdminResult<DeckView>> UpdateAsync(Guid id, DeckInput i, bool? active, DeckCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Denied<DeckView>();
        var cur = await store.GetDeckAsync(id, ct);
        if (cur is null) return Fail<DeckView>(AdminError.NotFound, "Deck not found.");
        var title = Blank(i.Title) ?? cur.Title;
        if (title.Length > MaxTitle) return Fail<DeckView>(AdminError.Invalid, $"A title of up to {MaxTitle} characters is required.");
        if (i.LineId is { } l && !await store.LineExistsAsync(l, ct)) return Fail<DeckView>(AdminError.Invalid, "Unknown product line.");
        await store.UpdateDeckAsync(id, title, i.LineId ?? cur.LineId, active ?? cur.Active, new AuditRecord(who.UserId, "deck.update", "deck", id.ToString(), BeforeJson: Json(cur), AfterJson: Json(new { title, i.LineId, active }), Ip: ip), ct);
        return AdminResult<DeckView>.Ok((await store.GetDeckAsync(id, ct))!);
    }

    public async Task<AdminResult<IReadOnlyList<DeckView>>> ListAsync(DeckCaller who, CancellationToken ct = default) =>
        AdminResult<IReadOnlyList<DeckView>>.Ok(await store.ListDecksAsync(!who.CanManage, ct));

    public async Task<AdminResult<DeckDetail>> GetAsync(Guid id, DeckCaller who, CancellationToken ct = default)
    {
        var d = await store.GetDeckAsync(id, ct);
        if (d is null || (!who.CanManage && !d.Active)) return Fail<DeckDetail>(AdminError.NotFound, "Deck not found.");
        var versions = await store.VersionsAsync(id, ct);
        return AdminResult<DeckDetail>.Ok(new(d, who.CanManage ? versions : versions.Where(v => v.Status == "published").ToList()));
    }

    public async Task<AdminResult<DeckVersionView>> AddVersionAsync(Guid deckId, NewVersionRequest r, DeckCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Denied<DeckVersionView>();
        var kind = Blank(r.Kind)?.ToLowerInvariant();
        if (kind is null || !DeckKind.All.Contains(kind)) return Fail<DeckVersionView>(AdminError.Invalid, "Kind must be pdf, pptx, docx, image or video.");
        if (r.SlideCount is < 1 or > MaxSlides) return Fail<DeckVersionView>(AdminError.Invalid, $"Slides must be from 1 to {MaxSlides}.");
        var note = Blank(r.Note);
        if ((note?.Length ?? 0) > MaxNote) return Fail<DeckVersionView>(AdminError.Invalid, $"The note is limited to {MaxNote} characters.");
        if (await store.GetDeckAsync(deckId, ct) is null) return Fail<DeckVersionView>(AdminError.NotFound, "Deck not found.");
        if (!await store.FileUsableAsync(r.FileId, ct)) return Fail<DeckVersionView>(AdminError.Invalid, "The file was not found or is already used by another version.");
        var vid = await store.AddVersionAsync(deckId, kind, r.FileId, r.SlideCount, note, who.UserId, new AuditRecord(who.UserId, "deck.version_add", "deck", deckId.ToString(), AfterJson: Json(new { kind, r.FileId, r.SlideCount }), Ip: ip), ct);
        return vid is null ? Fail<DeckVersionView>(AdminError.Conflict, "The file is already used by another version.") : AdminResult<DeckVersionView>.Ok((await store.GetVersionAsync(vid.Value, ct))!);
    }

    public async Task<AdminResult<DeckVersionView>> PublishAsync(Guid versionId, DeckCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Denied<DeckVersionView>();
        var v = await store.GetVersionAsync(versionId, ct);
        if (v is null) return Fail<DeckVersionView>(AdminError.NotFound, "Version not found.");
        return await store.PublishAsync(versionId, who.UserId, new AuditRecord(who.UserId, "deck.publish", "deck_version", versionId.ToString(), AfterJson: Json(new { v.DeckId, v.VersionNo }), Ip: ip), ct) switch
        {
            PublishOutcome.NotFound => Fail<DeckVersionView>(AdminError.NotFound, "Version not found."),
            PublishOutcome.NotDraft => Fail<DeckVersionView>(AdminError.Conflict, "That version is already published."),
            _ => AdminResult<DeckVersionView>.Ok((await store.GetVersionAsync(versionId, ct))!)
        };
    }

    public async Task<AdminResult<bool>> DeleteDraftAsync(Guid versionId, DeckCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Denied<bool>();
        var v = await store.GetVersionAsync(versionId, ct);
        if (v is null) return Fail<bool>(AdminError.NotFound, "Version not found.");
        return await store.DeleteDraftAsync(versionId, new AuditRecord(who.UserId, "deck.version_delete", "deck_version", versionId.ToString(), BeforeJson: Json(v), Ip: ip), ct)
            ? AdminResult<bool>.Ok(true) : Fail<bool>(AdminError.Conflict, "A published version cannot be deleted; publish a new version instead.");
    }

    public async Task<AdminResult<IReadOnlyList<ManifestItem>>> ManifestAsync(CancellationToken ct = default) => AdminResult<IReadOnlyList<ManifestItem>>.Ok(await store.ManifestAsync(ct));

    /// <summary>Saves each event the phone recorded. A repeat of an event id is counted as a duplicate and changes nothing; a bad event is reported on its own and the rest are saved.</summary>
    public async Task<AdminResult<UsageBatchResult>> UploadUsageAsync(UsageUpload u, DeckCaller who, CancellationToken ct = default)
    {
        var events = u.Events ?? [];
        if (events.Count == 0) return Fail<UsageBatchResult>(AdminError.Invalid, "No events were sent.");
        if (events.Count > MaxBatch) return Fail<UsageBatchResult>(AdminError.Invalid, $"At most {MaxBatch} events per upload.");
        var results = new List<UsageResult>(); int ok = 0, dup = 0, bad = 0;
        var versions = new Dictionary<Guid, DeckVersionView?>(); var visits = new Dictionary<Guid, bool>();
        foreach (var e in events)
        {
            string? err = null;
            if (e.ClientEventId == Guid.Empty) err = "Event id is missing.";
            else if (e.SlideNo < 1) err = "Slide number must be 1 or more.";
            else if (e.Seconds < 0 || e.Seconds > MaxSeconds) err = $"Seconds must be from 0 to {MaxSeconds}.";
            else
            {
                if (!versions.TryGetValue(e.DeckVersionId, out var v)) versions[e.DeckVersionId] = v = await store.GetVersionAsync(e.DeckVersionId, ct);
                if (!visits.TryGetValue(e.VisitId, out var own)) visits[e.VisitId] = own = await store.RepOwnsVisitAsync(who.UserId, e.VisitId, ct);
                if (v is null || v.Status != "published") err = "Only a published deck version is presented.";
                else if (v.SlideCount is { } n && e.SlideNo > n) err = $"The deck has {n} slides.";
                else if (!own) err = "That visit is not yours.";
            }
            if (err is not null) { bad++; results.Add(new(e.ClientEventId, "rejected", err)); continue; }
            if (await store.AddUsageAsync(who.UserId, e, ct) == UsageStore.Inserted) { ok++; results.Add(new(e.ClientEventId, "accepted", null)); }
            else { dup++; results.Add(new(e.ClientEventId, "duplicate", null)); }
        }
        return AdminResult<UsageBatchResult>.Ok(new(ok, dup, bad, results));
    }

    public async Task<AdminResult<UsageReport>> UsageAsync(Guid deckId, int? versionNo, DateTimeOffset? from, DateTimeOffset? to, DeckCaller who, CancellationToken ct = default)
    {
        if (!who.CanManage) return Denied<UsageReport>();
        if (await store.GetDeckAsync(deckId, ct) is null) return Fail<UsageReport>(AdminError.NotFound, "Deck not found.");
        return AdminResult<UsageReport>.Ok(await store.UsageAsync(deckId, versionNo, from, to, ct));
    }
}
