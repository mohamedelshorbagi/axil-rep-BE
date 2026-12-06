using AxilRep.Application.Admin;

namespace AxilRep.Application.Doctors;

/// <summary>The editable fields of a doctor. VisitFrom/VisitTo are "HH:mm"; VisitDays are ISO weekdays 1 (Monday) to 7 (Sunday). Doctors are entered one by one.</summary>
public sealed record DoctorInput(
    string? Code, string? FullName, string? Title, Guid? SpecialtyId, Guid? ClassId, Guid? AreaId, string? Phone, string? ClinicAddress,
    decimal? Latitude, decimal? Longitude, int? PatientsPerWeek, bool IsPrescriber, IReadOnlyList<int>? VisitDays, string? VisitFrom, string? VisitTo, bool Active = true);

public sealed record DoctorView(
    Guid Id, string? Code, string FullName, string? Title, Guid? SpecialtyId, Guid? ClassId, Guid? AreaId, string? Phone, string? ClinicAddress,
    decimal? Latitude, decimal? Longitude, int? PatientsPerWeek, bool IsPrescriber, IReadOnlyList<int>? VisitDays, string? VisitFrom, string? VisitTo, bool Active,
    Guid? RepId, string? RepName, int PharmacyCount);

public sealed record DoctorPage(IReadOnlyList<DoctorView> Items, int Total);

public sealed record DoctorQuery(string? Search, Guid? AreaId, Guid? SpecialtyId, Guid? ClassId, Guid? RepId, bool Unassigned, bool IncludeInactive, int Skip, int Take);

/// <summary>What the caller may see: a rep only the doctors assigned to them, a manager the doctors of their areas (Areas null = all areas).</summary>
public sealed record DoctorFilter(Guid? OnlyRep, IReadOnlyList<Guid>? Areas);

public sealed record DoctorCaller(Guid UserId, bool CanManage, IReadOnlyList<string> Scopes);

public sealed record LinkedPharmacy(Guid PharmacyId, string SystemCode, string Name, bool AppRegistered, Guid? AreaId);

public sealed record AssignmentEntry(Guid Id, Guid RepId, string RepName, DateTimeOffset AssignedAt, Guid? AssignedBy, DateTimeOffset? EndedAt, string? Reason);

public sealed record AssignRequest(Guid? RepId, string? Reason);
public sealed record LinkRequest(Guid PharmacyId);
public sealed record RepAreasRequest(IReadOnlyList<Guid>? AreaIds);

public sealed record RepRef(Guid Id, string FullName, bool Active);

public sealed record RepOption(Guid Id, string FullName);
public sealed record PharmacyOption(Guid Id, string SystemCode, string Name, Guid? AreaId);

public enum AssignOutcome { Changed, Unchanged, RepNotFound, DoctorNotFound }

public interface IDoctorStore
{
    Task<DoctorPage> ListAsync(DoctorQuery q, DoctorFilter f, CancellationToken ct = default);
    Task<DoctorView?> GetAsync(Guid id, CancellationToken ct = default);
    Task<bool> CodeTakenAsync(string code, Guid? exceptId, CancellationToken ct = default);
    /// <summary>Names the reference that does not exist ("specialty", "class" (doctor class) or "area"), or null when all exist.</summary>
    Task<string?> MissingReferenceAsync(Guid? specialtyId, Guid? classId, Guid? areaId, CancellationToken ct = default);
    /// <summary>Each write saves the change and its audit record in one transaction.</summary>
    Task<Guid> CreateAsync(DoctorInput i, Guid? by, AuditRecord audit, CancellationToken ct = default);
    Task UpdateAsync(Guid id, DoctorInput i, AuditRecord audit, CancellationToken ct = default);

    Task<IReadOnlyList<LinkedPharmacy>> PharmaciesAsync(Guid doctorId, CancellationToken ct = default);
    /// <summary>False when the pharmacy does not exist. Linking twice changes nothing.</summary>
    Task<bool> LinkAsync(Guid doctorId, Guid pharmacyId, Guid? by, AuditRecord audit, CancellationToken ct = default);
    Task UnlinkAsync(Guid doctorId, Guid pharmacyId, AuditRecord audit, CancellationToken ct = default);

    /// <summary>One transaction: ends the open assignment and opens the new one (repId null only ends it). Assigning the current rep again changes nothing.</summary>
    Task<AssignOutcome> AssignAsync(Guid doctorId, Guid? repId, Guid? by, string? reason, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<AssignmentEntry>> HistoryAsync(Guid doctorId, CancellationToken ct = default);

    /// <summary>Active users who can be given doctors (role medical_rep), by name.</summary>
    Task<IReadOnlyList<RepOption>> ListRepsAsync(CancellationToken ct = default);
    /// <summary>Active pharmacies matching the search by name or code (areas null = every area), at most <paramref name="take"/>.</summary>
    Task<IReadOnlyList<PharmacyOption>> SearchPharmaciesAsync(string? search, IReadOnlyList<Guid>? areas, int take, CancellationToken ct = default);

    Task<RepRef?> GetRepAsync(Guid repId, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default);
    /// <summary>False when an area does not exist. Adds the new areas and ends the ones no longer listed, in one transaction.</summary>
    Task<bool> SetRepAreasAsync(Guid repId, IReadOnlyList<Guid> areaIds, Guid? by, AuditRecord audit, CancellationToken ct = default);
}
