using AxilRep.Application.Admin;
using AxilRep.Application.Doctors;

namespace AxilRep.Tests.Support;

public sealed class InMemoryDoctorStore : IDoctorStore
{
    public Dictionary<Guid, DoctorView> Doctors { get; } = [];
    public HashSet<Guid> Specialties { get; } = [];
    public HashSet<Guid> DoctorClasses { get; } = [];
    public HashSet<Guid> Areas { get; } = [];
    public HashSet<Guid> Pharmacies { get; } = [];
    public Dictionary<Guid, RepRef> Reps { get; } = [];
    public List<(Guid Doctor, Guid Pharmacy)> Links { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public Dictionary<Guid, List<Guid>> RepAreas { get; } = [];

    public Task<DoctorPage> ListAsync(DoctorQuery q, DoctorFilter f, CancellationToken ct = default)
    {
        var l = Doctors.Values.Where(d => (d.Active || q.IncludeInactive)
            && (f.Areas is null || (d.AreaId is { } a && f.Areas.Contains(a))) && (f.OnlyRep is null || d.RepId == f.OnlyRep)
            && (q.Search is null || d.FullName.Contains(q.Search, StringComparison.OrdinalIgnoreCase))
            && (q.AreaId is null || d.AreaId == q.AreaId) && (q.RepId is null || d.RepId == q.RepId) && (!q.Unassigned || d.RepId is null)).OrderBy(d => d.FullName).ToList();
        return Task.FromResult(new DoctorPage(l.Skip(q.Skip).Take(q.Take).ToList(), l.Count));
    }
    public Task<DoctorView?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Doctors.GetValueOrDefault(id));
    public Task<bool> CodeTakenAsync(string code, Guid? exceptId, CancellationToken ct = default) => Task.FromResult(Doctors.Values.Any(d => d.Code == code && d.Id != exceptId));
    public Task<string?> MissingReferenceAsync(Guid? s, Guid? c, Guid? a, CancellationToken ct = default) =>
        Task.FromResult<string?>(s is { } x && !Specialties.Contains(x) ? "specialty" : c is { } y && !DoctorClasses.Contains(y) ? "class" : a is { } z && !Areas.Contains(z) ? "area" : null);

    private static DoctorView View(Guid id, DoctorInput i, Guid? rep = null, string? repName = null, int pharmacies = 0) => new(id, i.Code, i.FullName!, i.Title, i.SpecialtyId, i.ClassId, i.AreaId, i.Phone, i.ClinicAddress,
        i.Latitude, i.Longitude, i.PatientsPerWeek, i.IsPrescriber, i.VisitDays, i.VisitFrom, i.VisitTo, i.Active, rep, repName, pharmacies);

    public Task<Guid> CreateAsync(DoctorInput i, Guid? by, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid(); Doctors[id] = View(id, i); Audits.Add(audit); return Task.FromResult(id);
    }
    public Task UpdateAsync(Guid id, DoctorInput i, AuditRecord audit, CancellationToken ct = default)
    {
        var old = Doctors[id]; Doctors[id] = View(id, i, old.RepId, old.RepName, old.PharmacyCount); Audits.Add(audit); return Task.CompletedTask;
    }
    public Task<IReadOnlyList<LinkedPharmacy>> PharmaciesAsync(Guid doctorId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<LinkedPharmacy>>(Links.Where(l => l.Doctor == doctorId).Select(l => new LinkedPharmacy(l.Pharmacy, "C", "P", false, null)).ToList());
    public Task<bool> LinkAsync(Guid doctorId, Guid pharmacyId, Guid? by, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Pharmacies.Contains(pharmacyId)) return Task.FromResult(false);
        if (!Links.Contains((doctorId, pharmacyId))) { Links.Add((doctorId, pharmacyId)); Audits.Add(audit); }
        return Task.FromResult(true);
    }
    public Task UnlinkAsync(Guid doctorId, Guid pharmacyId, AuditRecord audit, CancellationToken ct = default)
    {
        if (Links.Remove((doctorId, pharmacyId))) Audits.Add(audit);
        return Task.CompletedTask;
    }
    public Task<AssignOutcome> AssignAsync(Guid doctorId, Guid? repId, Guid? by, string? reason, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Doctors.TryGetValue(doctorId, out var d)) return Task.FromResult(AssignOutcome.DoctorNotFound);
        if (repId is { } r && !Reps.ContainsKey(r)) return Task.FromResult(AssignOutcome.RepNotFound);
        if (d.RepId == repId) return Task.FromResult(AssignOutcome.Unchanged);
        Doctors[doctorId] = d with { RepId = repId, RepName = repId is { } x ? Reps[x].FullName : null };
        Audits.Add(audit);
        return Task.FromResult(AssignOutcome.Changed);
    }
    public Task<IReadOnlyList<AssignmentEntry>> HistoryAsync(Guid doctorId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AssignmentEntry>>([]);
    public Task<IReadOnlyList<RepOption>> ListRepsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RepOption>>(Reps.Values.Where(r => r.Active).Select(r => new RepOption(r.Id, r.FullName)).ToList());
    public (string? Search, IReadOnlyList<Guid>? Areas)? LastSearch { get; private set; }
    public Task<IReadOnlyList<PharmacyOption>> SearchPharmaciesAsync(string? search, IReadOnlyList<Guid>? areas, int take, CancellationToken ct = default)
    { LastSearch = (search, areas); return Task.FromResult<IReadOnlyList<PharmacyOption>>(Pharmacies.Select(p => new PharmacyOption(p, "C", "P", null)).ToList()); }
    public Task<RepRef?> GetRepAsync(Guid repId, CancellationToken ct = default) => Task.FromResult(Reps.GetValueOrDefault(repId));
    public Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Guid>>(RepAreas.GetValueOrDefault(repId) ?? []);
    public Task<bool> SetRepAreasAsync(Guid repId, IReadOnlyList<Guid> areaIds, Guid? by, AuditRecord audit, CancellationToken ct = default)
    {
        if (areaIds.Any(a => !Areas.Contains(a))) return Task.FromResult(false);
        RepAreas[repId] = areaIds.ToList(); Audits.Add(audit); return Task.FromResult(true);
    }
}
