using AxilRep.Application.Admin;
using AxilRep.Application.Registrations;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Infrastructure.Registrations;

public sealed class EfRegistrationStore(AxilDbContext db) : IRegistrationStore
{
    public async Task<PharmacyRef?> FindPharmacyByCodeAsync(string code, CancellationToken ct = default) =>
        await db.Pharmacies.AsNoTracking().Where(p => p.SystemCode == code && p.Active)
            .Select(p => new PharmacyRef(p.Id, p.SystemCode, p.Name, p.Phone, p.AppRegistered)).FirstOrDefaultAsync(ct);

    public async Task<PharmacyRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default) =>
        await db.Pharmacies.AsNoTracking().Where(p => p.Id == id)
            .Select(p => new PharmacyRef(p.Id, p.SystemCode, p.Name, p.Phone, p.AppRegistered)).FirstOrDefaultAsync(ct);

    public Task<bool> AreaExistsAsync(Guid areaId, CancellationToken ct = default) => db.Areas.AnyAsync(a => a.Id == areaId && a.Active, ct);

    public Task<bool> HasPendingAsync(string phone, Guid? pharmacyId, CancellationToken ct = default) =>
        db.RegistrationRequests.AnyAsync(r => r.Status == RegistrationStatus.Pending && (r.Phone == phone || (pharmacyId != null && r.PharmacyId == pharmacyId)), ct);

    public Task<bool> PhoneHasAccountAsync(string phone, CancellationToken ct = default) => db.Users.AnyAsync(u => u.Phone == phone, ct);

    public async Task CreateAsync(NewRegistration r, IReadOnlyList<StoredDocument> documents, AuditRecord audit, CancellationToken ct = default)
    {
        // the row classes carry no navigation properties, so EF does not know the foreign key order: the request is saved first, inside one transaction
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.RegistrationRequests.Add(new RegistrationRequestRow
        {
            Id = r.Id, PharmacyId = r.PharmacyId, RequestedCode = r.RequestedCode, Name = r.Name, OwnerName = r.OwnerName, Phone = r.Phone,
            LicenseNo = r.LicenseNo, CommercialRegister = r.CommercialRegister, TaxNo = r.TaxNo, AreaId = r.AreaId, Address = r.Address,
            Latitude = r.Latitude, Longitude = r.Longitude, Status = RegistrationStatus.Pending
        });
        try
        {
            await db.SaveChangesAsync(ct);
            foreach (var d in documents)
                db.PharmacyDocuments.Add(new PharmacyDocumentRow { Id = Guid.NewGuid(), RegistrationRequestId = r.Id, Kind = d.Kind, StorageRef = d.StorageRef, FileName = d.FileName });
            db.AuditLog.Add(EfAdminStore.ToRow(audit));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // two requests for the same pharmacy raced; the unique pending index decided
            throw new DuplicatePendingException();
        }
    }

    public async Task<RegistrationPage> ListAsync(RegistrationQuery q, CancellationToken ct = default)
    {
        var query = db.RegistrationRequests.AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(q.Status)) query = query.Where(r => r.Status == q.Status);
        if (!string.IsNullOrEmpty(q.Search))
        {
            var pattern = "%" + q.Search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(r => EF.Functions.ILike(r.Phone, pattern, "\\") || (r.Name != null && EF.Functions.ILike(r.Name, pattern, "\\"))
                || (r.RequestedCode != null && EF.Functions.ILike(r.RequestedCode, pattern, "\\")) || (r.OwnerName != null && EF.Functions.ILike(r.OwnerName, pattern, "\\")));
        }
        var total = await query.CountAsync(ct);
        // oldest pending first so nobody waits at the bottom of the queue; decided ones newest first
        var rows = await (q.Status == RegistrationStatus.Pending ? query.OrderBy(r => r.CreatedAt) : query.OrderByDescending(r => r.CreatedAt))
            .Skip(q.Skip).Take(q.Take).ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToList();
        var docs = await db.PharmacyDocuments.AsNoTracking().Where(d => d.RegistrationRequestId != null && ids.Contains(d.RegistrationRequestId.Value)).ToListAsync(ct);
        var items = new List<RegistrationListItem>();
        foreach (var r in rows)
        {
            var model = ToModel(r, docs.Where(d => d.RegistrationRequestId == r.Id));
            var possible = r.Status == RegistrationStatus.Pending && r.PharmacyId is null && (await FindMatchesAsync(model, ct)).Count > 0;
            items.Add(new RegistrationListItem(model, possible));
        }
        return new RegistrationPage(items, total);
    }

    public async Task<RegistrationRequest?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var r = await db.RegistrationRequests.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return null;
        var docs = await db.PharmacyDocuments.AsNoTracking().Where(d => d.RegistrationRequestId == id).OrderBy(d => d.Kind).ToListAsync(ct);
        return ToModel(r, docs);
    }

    public async Task<IReadOnlyList<PharmacyMatch>> FindMatchesAsync(RegistrationRequest r, CancellationToken ct = default)
    {
        var tail = Tail(r.Phone);
        var name = r.Name?.Trim().ToLower();
        var candidates = db.Pharmacies.AsNoTracking().Where(p => !p.AppRegistered && p.Active);
        var rows = await candidates.Where(p =>
                (p.Phone != null && tail != null && p.Phone.EndsWith(tail))
                || (r.LicenseNo != null && p.LicenseNo == r.LicenseNo)
                || (r.TaxNo != null && p.TaxNo == r.TaxNo)
                || (r.CommercialRegister != null && p.CommercialRegister == r.CommercialRegister)
                || (name != null && name.Length >= 3 && (p.Name.ToLower().Contains(name) || name.Contains(p.Name.ToLower()))))
            .OrderBy(p => p.Name).Take(10).ToListAsync(ct);

        return rows.Select(p =>
        {
            var on = new List<string>();
            if (p.Phone is not null && tail is not null && p.Phone.EndsWith(tail)) on.Add("phone");
            if (r.LicenseNo != null && p.LicenseNo == r.LicenseNo) on.Add("license");
            if (r.TaxNo != null && p.TaxNo == r.TaxNo) on.Add("tax");
            if (r.CommercialRegister != null && p.CommercialRegister == r.CommercialRegister) on.Add("commercial_register");
            if (name != null && name.Length >= 3 && (p.Name.ToLower().Contains(name) || name.Contains(p.Name.ToLower()))) on.Add("name");
            return new PharmacyMatch(p.Id, p.SystemCode, p.Name, p.Phone, p.Address, on);
        }).ToList();
    }

    /// <summary>Last 10 digits, so +20 100 123 4567 and 0100 123 4567 meet. Null when too short to compare.</summary>
    private static string? Tail(string? phone)
    {
        var digits = new string((phone ?? "").Where(char.IsDigit).ToArray());
        return digits.Length >= 8 ? digits[^Math.Min(10, digits.Length)..] : null;
    }

    public async Task<string?> GetDocumentRefAsync(Guid requestId, Guid documentId, CancellationToken ct = default) =>
        await db.PharmacyDocuments.AsNoTracking().Where(d => d.Id == documentId && d.RegistrationRequestId == requestId).Select(d => d.StorageRef).FirstOrDefaultAsync(ct);

    public async Task<ApproveResult> ApproveAsync(ApproveCommand c, AuditRecord audit, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var req = await db.RegistrationRequests.FirstOrDefaultAsync(r => r.Id == c.RequestId, ct);
        if (req is null || req.Status != RegistrationStatus.Pending) return new ApproveResult(ApproveOutcome.NotPending);
        if (await db.Users.AnyAsync(u => u.Phone == req.Phone, ct)) return new ApproveResult(ApproveOutcome.PhoneInUse);

        PharmacyRow pharmacy;
        if (c.ExistingPharmacyId is { } pid)
        {
            var found = await db.Pharmacies.FirstOrDefaultAsync(p => p.Id == pid, ct);
            if (found is null) return new ApproveResult(ApproveOutcome.PharmacyNotFound);
            if (found.AppRegistered) return new ApproveResult(ApproveOutcome.PharmacyTaken);
            pharmacy = found;
        }
        else
        {
            var code = c.NewCode ?? await NextCodeAsync(ct);
            if (await db.Pharmacies.AnyAsync(p => p.SystemCode == code, ct)) return new ApproveResult(ApproveOutcome.CodeTaken);
            pharmacy = new PharmacyRow
            {
                Id = Guid.NewGuid(), SystemCode = code, Name = req.Name ?? "", OwnerName = req.OwnerName, Phone = req.Phone, LicenseNo = req.LicenseNo,
                CommercialRegister = req.CommercialRegister, TaxNo = req.TaxNo, AreaId = req.AreaId, Address = req.Address, Latitude = req.Latitude,
                Longitude = req.Longitude, AddedBy = c.Reviewer, Active = true
            };
            db.Pharmacies.Add(pharmacy);
        }

        var userId = Guid.NewGuid();
        db.Users.Add(new UserRow { Id = userId, FullName = pharmacy.Name, Phone = req.Phone, MustSetPassword = true, IsActive = true, Locale = "en" });
        var roleId = await db.Roles.Where(r => r.Code == "pharmacy").Select(r => r.Id).FirstAsync(ct);
        db.UserRoles.Add(new UserRoleRow { UserId = userId, RoleId = roleId });
        db.UserScopes.Add(new UserScopeRow { Id = Guid.NewGuid(), UserId = userId, ScopeType = "pharmacy", ScopeRef = pharmacy.Id });
        // the user row must exist before the pharmacy points at it
        await db.SaveChangesAsync(ct);

        pharmacy.AppUserId = userId;
        pharmacy.AppRegistered = true;
        if (string.IsNullOrEmpty(pharmacy.Phone)) pharmacy.Phone = req.Phone;
        req.PharmacyId = pharmacy.Id;
        req.Status = RegistrationStatus.Approved;
        req.ReviewedBy = c.Reviewer;
        req.ReviewedAt = DateTimeOffset.UtcNow;
        foreach (var d in await db.PharmacyDocuments.Where(d => d.RegistrationRequestId == req.Id).ToListAsync(ct)) d.PharmacyId = pharmacy.Id;
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
        {
            // another reviewer won the race for the same code, pharmacy or phone number
            return new ApproveResult(pg.ConstraintName?.Contains("app_user_id") == true ? ApproveOutcome.PharmacyTaken
                : pg.ConstraintName?.Contains("system_code") == true ? ApproveOutcome.CodeTaken : ApproveOutcome.PhoneInUse);
        }
        return new ApproveResult(ApproveOutcome.Approved, userId, pharmacy.Id, pharmacy.SystemCode);
    }

    private async Task<string> NextCodeAsync(CancellationToken ct)
    {
        var codes = await db.Pharmacies.Where(p => p.SystemCode.StartsWith("PH-")).Select(p => p.SystemCode).ToListAsync(ct);
        var max = codes.Select(c => int.TryParse(c.AsSpan(3), out var n) ? n : 0).DefaultIfEmpty(0).Max();
        return $"PH-{max + 1:D5}";
    }

    public async Task<bool> RejectAsync(Guid id, string reason, Guid reviewer, AuditRecord audit, CancellationToken ct = default)
    {
        var req = await db.RegistrationRequests.FirstOrDefaultAsync(r => r.Id == id && r.Status == RegistrationStatus.Pending, ct);
        if (req is null) return false;
        req.Status = RegistrationStatus.Rejected; req.Reason = reason; req.ReviewedBy = reviewer; req.ReviewedAt = DateTimeOffset.UtcNow;
        db.AuditLog.Add(EfAdminStore.ToRow(audit));
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static RegistrationRequest ToModel(RegistrationRequestRow r, IEnumerable<PharmacyDocumentRow> docs) =>
        new(r.Id, r.PharmacyId, r.RequestedCode, r.Name, r.OwnerName, r.Phone, r.LicenseNo, r.CommercialRegister, r.TaxNo, r.AreaId, r.Address, r.Latitude, r.Longitude,
            r.Status, r.Reason, r.ReviewedBy, r.ReviewedAt, r.CreatedAt, docs.Select(d => new RegistrationDocument(d.Id, d.Kind, d.FileName)).ToList());
}
