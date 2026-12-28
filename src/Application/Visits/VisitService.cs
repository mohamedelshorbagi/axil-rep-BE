using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Visits;

/// <summary>
/// A medical rep's visit to a doctor or a pharmacy: GPS check-in (the server measures the distance and the zone radius is a company setting, default 200 m),
/// the call report, samples handed over (taken from the rep's sample balance, never below zero), voice notes and completion with the receiver's signature.
/// A check-in is stored once however often it is sent (client visit id). A check-in outside the zone needs a reason and is flagged for the supervisor, as is a mock location;
/// a place with no saved position or a weak GPS fix counts as outside the zone (see <see cref="CheckInZone"/>).
/// </summary>
public sealed class VisitService(IVisitStore store)
{
    public const int MaxReason = 500, MaxNotes = 2000, MaxNextAction = 500, MaxSampleLines = 50, MaxUnits = 10_000, MaxDuration = 3600;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Metres between two points on the earth (haversine).</summary>
    public static double DistanceM(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = 6_371_000;
        static double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1); var dLng = Rad(lng2 - lng1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * r * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    private static bool Sees(VisitView v, VisitCaller who) => v.RepId == who.UserId || v.Participants?.Any(p => p.UserId == who.UserId) == true || (who.CanManage && OrderDeskService.InScope(v.AreaId, who.Scopes));

    public async Task<AdminResult<CheckInResult>> CheckInAsync(CheckInInput i, VisitCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanRecord) return Fail<CheckInResult>(AdminError.Forbidden, "Only a rep records visits.");
        if (i.ClientVisitId == Guid.Empty) return Fail<CheckInResult>(AdminError.Invalid, "A visit id made on the phone is required.");
        if ((i.DoctorId is null) == (i.PharmacyId is null)) return Fail<CheckInResult>(AdminError.Invalid, "Give either a doctor or a pharmacy.");
        if (i.Latitude is < -90 or > 90 || i.Longitude is < -180 or > 180) return Fail<CheckInResult>(AdminError.Invalid, "The position is not valid.");
        if (i.AccuracyM is < 0 or > 99_999) return Fail<CheckInResult>(AdminError.Invalid, "The accuracy is not valid.");
        var reason = Blank(i.Reason);
        if ((reason?.Length ?? 0) > MaxReason) return Fail<CheckInResult>(AdminError.Invalid, $"The reason is limited to {MaxReason} characters.");

        var again = await store.ByClientIdAsync(i.ClientVisitId, ct);
        if (again is not null) return again.RepId == who.UserId ? AdminResult<CheckInResult>.Ok(new(again, true)) : Fail<CheckInResult>(AdminError.Conflict, "That visit id is already used.");

        VisitPlace? place;
        if (i.DoctorId is { } d)
        {
            place = await store.DoctorAsync(d, ct);
            if (place is null || !place.Active || !await store.RepHasDoctorAsync(who.UserId, d, ct)) return Fail<CheckInResult>(AdminError.NotFound, "Doctor not found.");
        }
        else
        {
            place = await store.PharmacyAsync(i.PharmacyId!.Value, ct);
            if (place is null || !place.Active || !await store.RepMayWorkWithPharmacyAsync(who.UserId, i.PharmacyId.Value, ct)) return Fail<CheckInResult>(AdminError.NotFound, "Pharmacy not found.");
        }
        if (i.PlanItemId is { } pi)
        {
            var c = await store.PlanItemAsync(pi, who.UserId, i.DoctorId, i.PharmacyId, ct);
            if (c == PlanItemCheck.NotFound) return Fail<CheckInResult>(AdminError.NotFound, "Planned visit not found.");
            if (c == PlanItemCheck.WrongPlace) return Fail<CheckInResult>(AdminError.Invalid, "That planned visit is for someone else.");
            if (c == PlanItemCheck.AlreadyVisited) return Fail<CheckInResult>(AdminError.Conflict, "That planned visit already has a visit.");
        }

        // a place without a saved position cannot be measured, and a weak GPS fix proves nothing: both count as outside the zone (reason required, flagged)
        decimal? distance = place.Latitude is { } la && place.Longitude is { } lo ? Math.Round((decimal)DistanceM((double)i.Latitude, (double)i.Longitude, (double)la, (double)lo), 2) : null;
        var radius = await store.RadiusAsync(ct);
        var maxAccuracy = await store.MaxAccuracyAsync(ct);
        var zone = CheckInZone.Judge(distance, radius, i.AccuracyM, maxAccuracy);
        var within = zone == ZoneOutcome.Within;
        if (!within && reason is null)
            return Fail<CheckInResult>(AdminError.Invalid, CheckInZone.NeedsReason(zone, i.DoctorId is not null ? "the doctor's clinic" : "the pharmacy", distance, radius, i.AccuracyM, maxAccuracy));

        var id = Guid.NewGuid();
        var ok = await store.CreateAsync(id, who.UserId, i, distance, within, reason,
            new AuditRecord(who.UserId, "visit.check_in", "visit", id.ToString(), AfterJson: Json(new { i.DoctorId, i.PharmacyId, distance, within, zone = zone.ToString(), i.AccuracyM, i.MockLocation }), Ip: ip), ct);
        if (!ok) return Fail<CheckInResult>(AdminError.Conflict, "That planned visit already has a visit.");
        return AdminResult<CheckInResult>.Ok(new((await store.GetAsync(id, ct))!, false));
    }

    private async Task<(VisitView? V, AdminResult<T>? Err)> OwnAsync<T>(Guid id, VisitCaller who, bool open, CancellationToken ct)
    {
        var v = await store.GetAsync(id, ct);
        if (v is null || v.RepId != who.UserId || !who.CanRecord) return (null, Fail<T>(AdminError.NotFound, "Visit not found."));
        if (open && v.Status == VisitStatus.Completed) return (null, Fail<T>(AdminError.Conflict, "The visit is completed and locked."));
        return (v, null);
    }

    public async Task<AdminResult<ReportView>> SaveReportAsync(Guid id, ReportInput r, VisitCaller who, string? ip, CancellationToken ct = default)
    {
        var (_, err) = await OwnAsync<ReportView>(id, who, true, ct);
        if (err is not null) return err;
        var notes = Blank(r.Notes); var next = Blank(r.NextAction);
        if ((notes?.Length ?? 0) > MaxNotes) return Fail<ReportView>(AdminError.Invalid, $"Notes are limited to {MaxNotes} characters.");
        if ((next?.Length ?? 0) > MaxNextAction) return Fail<ReportView>(AdminError.Invalid, $"The next action is limited to {MaxNextAction} characters.");
        var o = await store.SaveReportAsync(id, new ReportInput(notes, next, r.NextVisitDate), new AuditRecord(who.UserId, "visit.report", "visit", id.ToString(), AfterJson: Json(new { hasNotes = notes is not null, r.NextVisitDate }), Ip: ip), ct);
        return o == VisitWrite.Ok ? AdminResult<ReportView>.Ok((await store.ReportAsync(id, ct))!) : Fail<ReportView>(o == VisitWrite.Locked ? AdminError.Conflict : AdminError.NotFound, o == VisitWrite.Locked ? "The visit is completed and locked." : "Visit not found.");
    }

    public async Task<AdminResult<IReadOnlyList<SampleLineView>>> AddSamplesAsync(Guid id, SamplesInput s, VisitCaller who, string? ip, CancellationToken ct = default)
    {
        var (_, err) = await OwnAsync<IReadOnlyList<SampleLineView>>(id, who, true, ct);
        if (err is not null) return err;
        var items = s.Items ?? [];
        if (items.Count == 0 || items.Count > MaxSampleLines) return Fail<IReadOnlyList<SampleLineView>>(AdminError.Invalid, $"Send from 1 to {MaxSampleLines} products.");
        if (items.Any(x => x.Units is < 1 or > MaxUnits)) return Fail<IReadOnlyList<SampleLineView>>(AdminError.Invalid, $"Units are from 1 to {MaxUnits}.");
        if (items.Select(x => x.ProductId).Distinct().Count() != items.Count) return Fail<IReadOnlyList<SampleLineView>>(AdminError.Invalid, "A product appears twice.");
        var o = await store.AddSamplesAsync(id, who.UserId, items, who.UserId, new AuditRecord(who.UserId, "visit.samples", "visit", id.ToString(), AfterJson: Json(items), Ip: ip), ct);
        return o switch
        {
            VisitWrite.Ok => AdminResult<IReadOnlyList<SampleLineView>>.Ok(await store.SamplesAsync(id, ct)),
            VisitWrite.UnknownProduct => Fail<IReadOnlyList<SampleLineView>>(AdminError.Invalid, "Unknown product."),
            VisitWrite.Duplicate => Fail<IReadOnlyList<SampleLineView>>(AdminError.Conflict, "A product is already on this visit."),
            VisitWrite.WouldGoBelowZero => Fail<IReadOnlyList<SampleLineView>>(AdminError.Conflict, "You do not hold enough samples of a product."),
            VisitWrite.Locked => Fail<IReadOnlyList<SampleLineView>>(AdminError.Conflict, "The visit is completed and locked."),
            _ => Fail<IReadOnlyList<SampleLineView>>(AdminError.NotFound, "Visit not found.")
        };
    }

    /// <summary>A voice note may still arrive after the visit is completed (an offline phone syncs late). A retry with the same client note id returns the stored note.</summary>
    public async Task<AdminResult<VoiceNoteView>> AddVoiceNoteAsync(Guid id, VoiceNoteInput n, VisitCaller who, string? ip, CancellationToken ct = default)
    {
        var (_, err) = await OwnAsync<VoiceNoteView>(id, who, false, ct);
        if (err is not null) return err;
        if (n.DurationS is < 1 or > MaxDuration) return Fail<VoiceNoteView>(AdminError.Invalid, $"The length is from 1 to {MaxDuration} seconds.");
        if (n.ClientNoteId is { } cn && await store.VoiceNoteByClientIdAsync(id, cn, ct) is { } same) return AdminResult<VoiceNoteView>.Ok(same);
        if (!await store.FileUsableAsync(n.FileId, "visit_voice_note", who.UserId, ct)) return Fail<VoiceNoteView>(AdminError.Invalid, "The audio file was not found or is already used.");
        var (o, note) = await store.AddVoiceNoteAsync(id, n, new AuditRecord(who.UserId, "visit.voice_note", "visit", id.ToString(), AfterJson: Json(new { n.FileId, n.DurationS }), Ip: ip), ct);
        return o == VisitWrite.Ok ? AdminResult<VoiceNoteView>.Ok(note!) : Fail<VoiceNoteView>(AdminError.Conflict, "The audio file is already used.");
    }

    /// <summary>Completing locks the visit. Samples handed over need the receiver's signature. Completing again returns the visit as it is.</summary>
    public async Task<AdminResult<VisitDetail>> CompleteAsync(Guid id, CompleteInput c, VisitCaller who, string? ip, CancellationToken ct = default)
    {
        var (v, err) = await OwnAsync<VisitDetail>(id, who, false, ct);
        if (err is not null) return err;
        if (v!.Status == VisitStatus.Completed) return AdminResult<VisitDetail>.Ok(await DetailOf(v, ct));
        var samples = await store.SamplesAsync(id, ct);
        if (samples.Count > 0 && c.SignatureFileId is null) return Fail<VisitDetail>(AdminError.Invalid, "Samples were handed over: the receiver's signature is required.");
        if (c.SignatureFileId is { } sf && !await store.FileUsableAsync(sf, "visit_signature", who.UserId, ct)) return Fail<VisitDetail>(AdminError.Invalid, "The signature file was not found or is already used.");
        var o = await store.CompleteAsync(id, c.SignatureFileId, new AuditRecord(who.UserId, "visit.complete", "visit", id.ToString(), AfterJson: Json(new { samples = samples.Count, signed = c.SignatureFileId is not null }), Ip: ip), ct);
        if (o == VisitWrite.Duplicate) return Fail<VisitDetail>(AdminError.Conflict, "The signature file is already used.");
        return AdminResult<VisitDetail>.Ok(await DetailOf((await store.GetAsync(id, ct))!, ct));
    }

    private async Task<VisitDetail> DetailOf(VisitView v, CancellationToken ct) => new(v, await store.ReportAsync(v.Id, ct), await store.SamplesAsync(v.Id, ct), await store.VoiceNotesAsync(v.Id, ct));

    public async Task<AdminResult<VisitDetail>> GetAsync(Guid id, VisitCaller who, CancellationToken ct = default)
    {
        var v = await store.GetAsync(id, ct);
        return v is null || !Sees(v, who) ? Fail<VisitDetail>(AdminError.NotFound, "Visit not found.") : AdminResult<VisitDetail>.Ok(await DetailOf(v, ct));
    }

    /// <summary>The presentations shown in a visit; the same people who may open the visit may read them.</summary>
    public async Task<AdminResult<IReadOnlyList<VisitPresentation>>> PresentationsAsync(Guid id, VisitCaller who, CancellationToken ct = default)
    {
        var v = await store.GetAsync(id, ct);
        return v is null || !Sees(v, who) ? Fail<IReadOnlyList<VisitPresentation>>(AdminError.NotFound, "Visit not found.") : AdminResult<IReadOnlyList<VisitPresentation>>.Ok(await store.PresentationsAsync(id, ct));
    }

    public async Task<AdminResult<VisitPage>> ListAsync(VisitQuery q, VisitCaller who, CancellationToken ct = default)
    {
        if (q.Status is not null && q.Status is not (VisitStatus.CheckedIn or VisitStatus.Completed)) return Fail<VisitPage>(AdminError.Invalid, "Unknown status.");
        if (q.From is { } f && q.To is { } t && t < f) return Fail<VisitPage>(AdminError.Invalid, "The end date is before the start date.");
        var query = q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100) };
        // a supervisor sees the reps of their areas (and may narrow to one rep); a rep sees only their own visits
        Guid? onlyRep = who.CanManage ? null : who.UserId;
        var areas = who.CanManage ? OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)) : null;
        return AdminResult<VisitPage>.Ok(await store.ListAsync(who.CanManage ? query : query with { RepId = null }, onlyRep, areas, ct));
    }
}
