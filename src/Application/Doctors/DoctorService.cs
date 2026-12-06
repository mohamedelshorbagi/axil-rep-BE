using System.Globalization;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Auth;
using AxilRep.Application.Orders;

namespace AxilRep.Application.Doctors;

/// <summary>
/// Doctors and territories. Managers (doctors.manage) work on the doctors of their areas; a rep sees only the doctors currently assigned to them
/// and cannot change anything. The scope is applied here on every read and write, never trusted from the client.
/// </summary>
public sealed class DoctorService(IDoctorStore store)
{
    public const int MaxText = 200, MaxReason = 500, MaxAreas = 200;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, Web);
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static bool Sees(DoctorView d, DoctorCaller who) =>
        who.CanManage ? OrderDeskService.InScope(d.AreaId, who.Scopes) : d.RepId == who.UserId;

    private static DoctorFilter FilterOf(DoctorCaller who) => who.CanManage
        ? new DoctorFilter(null, OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)))
        : new DoctorFilter(who.UserId, null);

    public async Task<AdminResult<DoctorPage>> ListAsync(DoctorQuery q, DoctorCaller who, CancellationToken ct = default)
    {
        var query = q with
        {
            Search = Blank(q.Search), Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100),
            // a rep never lists by another rep or inactive doctors
            RepId = who.CanManage ? q.RepId : null, Unassigned = who.CanManage && q.Unassigned, IncludeInactive = who.CanManage && q.IncludeInactive
        };
        return AdminResult<DoctorPage>.Ok(await store.ListAsync(query, FilterOf(who), ct));
    }

    public async Task<AdminResult<DoctorView>> GetAsync(Guid id, DoctorCaller who, CancellationToken ct = default)
    {
        var d = await store.GetAsync(id, ct);
        return d is null || !Sees(d, who) ? Fail<DoctorView>(AdminError.NotFound, "Doctor not found") : AdminResult<DoctorView>.Ok(d);
    }

    private async Task<(DoctorView? Doctor, AdminResult<T>? Failure)> ManagedAsync<T>(Guid id, DoctorCaller who, CancellationToken ct)
    {
        if (!who.CanManage) return (null, Fail<T>(AdminError.Forbidden, "You cannot change doctors"));
        var d = await store.GetAsync(id, ct);
        return d is null || !Sees(d, who) ? (null, Fail<T>(AdminError.NotFound, "Doctor not found")) : (d, null);
    }

    public async Task<AdminResult<DoctorView>> CreateAsync(DoctorInput input, DoctorCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<DoctorView>(AdminError.Forbidden, "You cannot change doctors");
        var i = Clean(input);
        var bad = await ValidateAsync(i, null, ct);
        if (bad is not null) return Fail<DoctorView>(bad.Value.Error, bad.Value.Message);
        if (!OrderDeskService.InScope(i.AreaId, who.Scopes)) return Fail<DoctorView>(AdminError.Forbidden, "That area is outside your scope");
        var id = await store.CreateAsync(i, who.UserId, new AuditRecord(who.UserId, "doctor.create", "doctor", null, AfterJson: Json(i), Ip: ip), ct);
        return AdminResult<DoctorView>.Ok((await store.GetAsync(id, ct))!);
    }

    public async Task<AdminResult<DoctorView>> UpdateAsync(Guid id, DoctorInput input, DoctorCaller who, string? ip, CancellationToken ct = default)
    {
        var (d, failure) = await ManagedAsync<DoctorView>(id, who, ct);
        if (failure is not null) return failure;
        var i = Clean(input);
        var bad = await ValidateAsync(i, id, ct);
        if (bad is not null) return Fail<DoctorView>(bad.Value.Error, bad.Value.Message);
        if (!OrderDeskService.InScope(i.AreaId, who.Scopes)) return Fail<DoctorView>(AdminError.Forbidden, "That area is outside your scope");
        await store.UpdateAsync(id, i, new AuditRecord(who.UserId, "doctor.update", "doctor", id.ToString(), Json(ToInput(d!)), Json(i), ip), ct);
        return AdminResult<DoctorView>.Ok((await store.GetAsync(id, ct))!);
    }

    public async Task<AdminResult<IReadOnlyList<LinkedPharmacy>>> PharmaciesAsync(Guid id, DoctorCaller who, CancellationToken ct = default)
    {
        var d = await store.GetAsync(id, ct);
        return d is null || !Sees(d, who) ? Fail<IReadOnlyList<LinkedPharmacy>>(AdminError.NotFound, "Doctor not found") : AdminResult<IReadOnlyList<LinkedPharmacy>>.Ok(await store.PharmaciesAsync(id, ct));
    }

    public async Task<AdminResult<IReadOnlyList<LinkedPharmacy>>> LinkAsync(Guid id, Guid pharmacyId, DoctorCaller who, string? ip, CancellationToken ct = default)
    {
        var (_, failure) = await ManagedAsync<IReadOnlyList<LinkedPharmacy>>(id, who, ct);
        if (failure is not null) return failure;
        if (!await store.LinkAsync(id, pharmacyId, who.UserId, new AuditRecord(who.UserId, "doctor.link_pharmacy", "doctor", id.ToString(), AfterJson: Json(new { pharmacyId }), Ip: ip), ct))
            return Fail<IReadOnlyList<LinkedPharmacy>>(AdminError.Invalid, "The pharmacy was not found");
        return AdminResult<IReadOnlyList<LinkedPharmacy>>.Ok(await store.PharmaciesAsync(id, ct));
    }

    public async Task<AdminResult<IReadOnlyList<LinkedPharmacy>>> UnlinkAsync(Guid id, Guid pharmacyId, DoctorCaller who, string? ip, CancellationToken ct = default)
    {
        var (_, failure) = await ManagedAsync<IReadOnlyList<LinkedPharmacy>>(id, who, ct);
        if (failure is not null) return failure;
        await store.UnlinkAsync(id, pharmacyId, new AuditRecord(who.UserId, "doctor.unlink_pharmacy", "doctor", id.ToString(), BeforeJson: Json(new { pharmacyId }), Ip: ip), ct);
        return AdminResult<IReadOnlyList<LinkedPharmacy>>.Ok(await store.PharmaciesAsync(id, ct));
    }

    /// <summary>Assigns the doctor to a rep (moving it when it already has one, history kept). A null rep takes the doctor off its rep.</summary>
    public async Task<AdminResult<DoctorView>> AssignAsync(Guid id, AssignRequest r, DoctorCaller who, string? ip, CancellationToken ct = default)
    {
        var (d, failure) = await ManagedAsync<DoctorView>(id, who, ct);
        if (failure is not null) return failure;
        var reason = Blank(r.Reason);
        if (reason is { Length: > MaxReason }) return Fail<DoctorView>(AdminError.Invalid, $"The reason is limited to {MaxReason} characters");
        if (!d!.Active && r.RepId is not null) return Fail<DoctorView>(AdminError.Conflict, "An inactive doctor cannot be assigned");
        if (r.RepId is { } rep)
        {
            var who2 = await store.GetRepAsync(rep, ct);
            if (who2 is null || !who2.Active) return Fail<DoctorView>(AdminError.Invalid, "The rep was not found or is not active");
        }
        var audit = new AuditRecord(who.UserId, r.RepId is null ? "doctor.unassign" : "doctor.assign", "doctor", id.ToString(),
            Json(new { repId = d.RepId }), Json(new { repId = r.RepId, reason }), ip);
        switch (await store.AssignAsync(id, r.RepId, who.UserId, reason, audit, ct))
        {
            case AssignOutcome.DoctorNotFound: return Fail<DoctorView>(AdminError.NotFound, "Doctor not found");
            case AssignOutcome.RepNotFound: return Fail<DoctorView>(AdminError.Invalid, "The rep was not found or is not active");
        }
        return AdminResult<DoctorView>.Ok((await store.GetAsync(id, ct))!);
    }

    public async Task<AdminResult<IReadOnlyList<AssignmentEntry>>> HistoryAsync(Guid id, DoctorCaller who, CancellationToken ct = default)
    {
        var (_, failure) = await ManagedAsync<IReadOnlyList<AssignmentEntry>>(id, who, ct);
        return failure ?? AdminResult<IReadOnlyList<AssignmentEntry>>.Ok(await store.HistoryAsync(id, ct));
    }

    public async Task<AdminResult<IReadOnlyList<Guid>>> RepAreasAsync(Guid repId, DoctorCaller who, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<IReadOnlyList<Guid>>(AdminError.Forbidden, "You cannot change territories");
        return await store.GetRepAsync(repId, ct) is null ? Fail<IReadOnlyList<Guid>>(AdminError.NotFound, "Rep not found") : AdminResult<IReadOnlyList<Guid>>.Ok(await store.RepAreasAsync(repId, ct));
    }

    public async Task<AdminResult<IReadOnlyList<Guid>>> SetRepAreasAsync(Guid repId, RepAreasRequest r, DoctorCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<IReadOnlyList<Guid>>(AdminError.Forbidden, "You cannot change territories");
        if (await store.GetRepAsync(repId, ct) is null) return Fail<IReadOnlyList<Guid>>(AdminError.NotFound, "Rep not found");
        var ids = (r.AreaIds ?? []).Distinct().ToList();
        if (ids.Count > MaxAreas) return Fail<IReadOnlyList<Guid>>(AdminError.Invalid, $"At most {MaxAreas} areas");
        if (ids.Any(a => !OrderDeskService.InScope(a, who.Scopes))) return Fail<IReadOnlyList<Guid>>(AdminError.Forbidden, "An area is outside your scope");
        var before = await store.RepAreasAsync(repId, ct);
        if (!await store.SetRepAreasAsync(repId, ids, who.UserId, new AuditRecord(who.UserId, "rep.areas", "user", repId.ToString(), Json(new { areaIds = before }), Json(new { areaIds = ids }), ip), ct))
            return Fail<IReadOnlyList<Guid>>(AdminError.Invalid, "An area was not found");
        return AdminResult<IReadOnlyList<Guid>>.Ok(await store.RepAreasAsync(repId, ct));
    }

    public async Task<AdminResult<IReadOnlyList<RepOption>>> RepsAsync(DoctorCaller who, CancellationToken ct = default) =>
        who.CanManage ? AdminResult<IReadOnlyList<RepOption>>.Ok(await store.ListRepsAsync(ct)) : Fail<IReadOnlyList<RepOption>>(AdminError.Forbidden, "You cannot assign doctors");

    public async Task<AdminResult<IReadOnlyList<PharmacyOption>>> PharmacyLookupAsync(string? search, DoctorCaller who, CancellationToken ct = default) =>
        who.CanManage
            ? AdminResult<IReadOnlyList<PharmacyOption>>.Ok(await store.SearchPharmaciesAsync(Blank(search), OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)), 20, ct))
            : Fail<IReadOnlyList<PharmacyOption>>(AdminError.Forbidden, "You cannot link pharmacies");

    private static DoctorInput ToInput(DoctorView d) => new(d.Code, d.FullName, d.Title, d.SpecialtyId, d.ClassId, d.AreaId, d.Phone, d.ClinicAddress, d.Latitude, d.Longitude,
        d.PatientsPerWeek, d.IsPrescriber, d.VisitDays, d.VisitFrom, d.VisitTo, d.Active);

    private static DoctorInput Clean(DoctorInput i) => i with
    {
        Code = Blank(i.Code), FullName = (i.FullName ?? "").Trim(), Title = Blank(i.Title), Phone = Blank(i.Phone), ClinicAddress = Blank(i.ClinicAddress),
        VisitDays = i.VisitDays is { Count: > 0 } d ? d.Distinct().Order().ToList() : null, VisitFrom = Blank(i.VisitFrom), VisitTo = Blank(i.VisitTo)
    };

    private static bool Time(string? s, out TimeOnly t) => TimeOnly.TryParseExact(s, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out t);

    private async Task<(AdminError Error, string Message)?> ValidateAsync(DoctorInput i, Guid? exceptId, CancellationToken ct)
    {
        if (i.FullName!.Length == 0 || i.FullName.Length > MaxText) return (AdminError.Invalid, $"Name is required ({MaxText} characters at most)");
        if (i.Code is { Length: > 40 }) return (AdminError.Invalid, "Code is limited to 40 characters");
        if (new[] { i.Title, i.Phone, i.ClinicAddress }.Any(s => s is { Length: > MaxText })) return (AdminError.Invalid, $"Title, phone and address are limited to {MaxText} characters");
        if (i.PatientsPerWeek is < 0 or > 100_000) return (AdminError.Invalid, "Patients per week must be between 0 and 100000");
        if ((i.Latitude is null) != (i.Longitude is null)) return (AdminError.Invalid, "Give both latitude and longitude, or neither");
        if (i.Latitude is < -90 or > 90 || i.Longitude is < -180 or > 180) return (AdminError.Invalid, "The position is out of range");
        if (i.VisitDays is not null && i.VisitDays.Any(d => d is < 1 or > 7)) return (AdminError.Invalid, "Visit days are 1 (Monday) to 7 (Sunday)");
        if ((i.VisitFrom is null) != (i.VisitTo is null)) return (AdminError.Invalid, "Give both visit times, or neither");
        if (i.VisitFrom is not null && (!Time(i.VisitFrom, out var from) || !Time(i.VisitTo, out var to) || from >= to)) return (AdminError.Invalid, "Visit times are HH:mm and the start must be before the end");
        if (i.Code is not null && await store.CodeTakenAsync(i.Code, exceptId, ct)) return (AdminError.Conflict, "That code is already used by another doctor");
        return await store.MissingReferenceAsync(i.SpecialtyId, i.ClassId, i.AreaId, ct) switch
        {
            "specialty" => (AdminError.Invalid, "The specialty was not found"),
            "class" => (AdminError.Invalid, "The class was not found or is not a doctor class"),
            "area" => (AdminError.Invalid, "The area was not found"),
            _ => null
        };
    }
}
