using AxilRep.Application.Admin;
using AxilRep.Application.Registrations;

namespace AxilRep.Tests.Support;

public sealed class InMemoryDocumentStorage : IDocumentStorage
{
    public Dictionary<string, byte[]> Files { get; } = [];
    public Task<string> SaveAsync(string folder, byte[] content, string extension, CancellationToken ct = default)
    {
        var key = $"{folder}/{Guid.NewGuid():N}.{extension}";
        Files[key] = content;
        return Task.FromResult(key);
    }
    public Task<Stream?> OpenAsync(string storageRef, CancellationToken ct = default) =>
        Task.FromResult<Stream?>(Files.TryGetValue(storageRef, out var b) ? new MemoryStream(b) : null);
    public Task DeleteAsync(string storageRef, CancellationToken ct = default) { Files.Remove(storageRef); return Task.CompletedTask; }
}

public sealed class InMemoryRegistrationStore : IRegistrationStore
{
    public List<PharmacyRef> Pharmacies { get; } = [];
    public HashSet<Guid> Areas { get; } = [];
    public HashSet<string> AccountPhones { get; } = [];
    public List<RegistrationRequest> Requests { get; } = [];
    public Dictionary<Guid, string> DocRefs { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public List<PharmacyMatch> Matches { get; } = [];
    public ApproveOutcome ApproveOutcome { get; set; } = ApproveOutcome.Approved;

    public Task<PharmacyRef?> FindPharmacyByCodeAsync(string code, CancellationToken ct = default) => Task.FromResult(Pharmacies.FirstOrDefault(p => p.SystemCode == code));
    public Task<PharmacyRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Pharmacies.FirstOrDefault(p => p.Id == id));
    public Task<bool> AreaExistsAsync(Guid areaId, CancellationToken ct = default) => Task.FromResult(Areas.Contains(areaId));
    public Task<bool> HasPendingAsync(string phone, Guid? pharmacyId, CancellationToken ct = default) =>
        Task.FromResult(Requests.Any(r => r.Status == RegistrationStatus.Pending && (r.Phone == phone || (pharmacyId != null && r.PharmacyId == pharmacyId))));
    public Task<bool> PhoneHasAccountAsync(string phone, CancellationToken ct = default) => Task.FromResult(AccountPhones.Contains(phone));

    public Task CreateAsync(NewRegistration r, IReadOnlyList<StoredDocument> documents, AuditRecord audit, CancellationToken ct = default)
    {
        var docs = documents.Select(d => { var id = Guid.NewGuid(); DocRefs[id] = d.StorageRef; return new RegistrationDocument(id, d.Kind, d.FileName); }).ToList();
        Requests.Add(new RegistrationRequest(r.Id, r.PharmacyId, r.RequestedCode, r.Name, r.OwnerName, r.Phone, r.LicenseNo, r.CommercialRegister, r.TaxNo, r.AreaId,
            r.Address, r.Latitude, r.Longitude, RegistrationStatus.Pending, null, null, null, DateTimeOffset.UtcNow, docs));
        Audits.Add(audit);
        return Task.CompletedTask;
    }

    public Task<RegistrationPage> ListAsync(RegistrationQuery q, CancellationToken ct = default)
    {
        var rows = Requests.Where(r => q.Status is null || r.Status == q.Status).ToList();
        return Task.FromResult(new RegistrationPage(rows.Skip(q.Skip).Take(q.Take).Select(r => new RegistrationListItem(r, Matches.Count > 0)).ToList(), rows.Count));
    }

    public Task<RegistrationRequest?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Requests.FirstOrDefault(r => r.Id == id));
    public Task<IReadOnlyList<PharmacyMatch>> FindMatchesAsync(RegistrationRequest request, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PharmacyMatch>>(Matches);
    public Task<string?> GetDocumentRefAsync(Guid requestId, Guid documentId, CancellationToken ct = default) => Task.FromResult(DocRefs.GetValueOrDefault(documentId));

    public Task<ApproveResult> ApproveAsync(ApproveCommand c, AuditRecord audit, CancellationToken ct = default)
    {
        var i = Requests.FindIndex(r => r.Id == c.RequestId);
        if (ApproveOutcome != ApproveOutcome.Approved) return Task.FromResult(new ApproveResult(ApproveOutcome));
        var pid = c.ExistingPharmacyId ?? Guid.NewGuid();
        Requests[i] = Requests[i] with { Status = RegistrationStatus.Approved, ReviewedBy = c.Reviewer, ReviewedAt = DateTimeOffset.UtcNow, PharmacyId = pid };
        Audits.Add(audit);
        return Task.FromResult(new ApproveResult(ApproveOutcome.Approved, Guid.NewGuid(), pid, c.NewCode ?? "PH-00001"));
    }

    public Task<bool> RejectAsync(Guid id, string reason, Guid reviewer, AuditRecord audit, CancellationToken ct = default)
    {
        var i = Requests.FindIndex(r => r.Id == id && r.Status == RegistrationStatus.Pending);
        if (i < 0) return Task.FromResult(false);
        Requests[i] = Requests[i] with { Status = RegistrationStatus.Rejected, Reason = reason, ReviewedBy = reviewer, ReviewedAt = DateTimeOffset.UtcNow };
        Audits.Add(audit);
        return Task.FromResult(true);
    }
}
