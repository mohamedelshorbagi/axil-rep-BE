using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Orders;

namespace AxilRep.Application.SalesAreas;

public sealed record SalesAreaView(Guid Id, string Code, string NameEn, string NameAr, bool Active, int PharmacyCount);
public sealed record SalesAreaInput(string Code, string NameEn, string NameAr, bool Active = true);
public sealed record PharmacyAssignmentView(Guid Id, Guid PharmacyId, string Role, Guid UserId, string UserName, DateTimeOffset AssignedAt, Guid? AssignedBy, DateTimeOffset? EndedAt, string? Reason);
public sealed record AssignmentUser(Guid Id, string FullName, bool Active);
public sealed record SalesPharmacyView(Guid Id, string SystemCode, string Name, Guid? AreaId, Guid? SalesAreaId, Guid? TeleSalesId, string? TeleSalesName, Guid? SalesRepId, string? SalesRepName);
public sealed record SalesPharmacyQuery(string? Search, Guid? SalesAreaId, Guid? UserId, bool Unassigned, int Skip, int Take);
/// <summary>Who may be listed: null Areas = every pharmacy; OnlyUser = only pharmacies where that person holds an open assignment.</summary>
public sealed record SalesPharmacyScope(IReadOnlyList<Guid>? Areas, Guid? OnlyUser);
public sealed record SalesPharmacyPage(IReadOnlyList<SalesPharmacyView> Items, int Total);
public sealed record SalesCaller(Guid UserId, bool CanManage, IReadOnlyList<string> Scopes);
public sealed record AssignRequest(Guid UserId, string? Reason);
public sealed record UnassignRequest(string? Reason);
public sealed record PharmacySalesAreaRequest(Guid? SalesAreaId);
public sealed record PharmacyScopeRef(Guid Id, Guid? AreaId);

public interface ISalesAreaStore
{
    Task<IReadOnlyList<SalesAreaView>> ListAreasAsync(bool includeInactive, CancellationToken ct = default);
    Task<SalesAreaView?> GetAreaAsync(Guid id, CancellationToken ct = default);
    /// <summary>Null when the code is already used.</summary>
    Task<Guid?> CreateAreaAsync(SalesAreaInput i, AuditRecord audit, CancellationToken ct = default);
    Task<bool?> UpdateAreaAsync(Guid id, SalesAreaInput i, AuditRecord audit, CancellationToken ct = default);
    Task<PharmacyScopeRef?> GetPharmacyAsync(Guid id, CancellationToken ct = default);
    Task<AssignmentUser?> GetUserAsync(Guid id, CancellationToken ct = default);
    Task<SalesPharmacyPage> ListPharmaciesAsync(SalesPharmacyQuery q, SalesPharmacyScope scope, CancellationToken ct = default);
    Task<Guid?> GetPharmacySalesAreaAsync(Guid pharmacyId, CancellationToken ct = default);
    Task SetPharmacySalesAreaAsync(Guid pharmacyId, Guid? salesAreaId, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<PharmacyAssignmentView>> HistoryAsync(Guid pharmacyId, CancellationToken ct = default);
    /// <summary>Ends the open assignment of that role (if any) and opens a new one for the user when given; one transaction with the audit row. Returns the open assignment before the change.</summary>
    Task<Guid?> ReassignAsync(Guid pharmacyId, string role, Guid? userId, Guid by, string? reason, AuditRecord audit, CancellationToken ct = default);
    Task<Guid?> OpenAssigneeAsync(Guid pharmacyId, string role, CancellationToken ct = default);
}

/// <summary>Sales areas and the tele sales / sales rep of each pharmacy. Managers work inside their geographic scope; a tele sales or rep sees only the pharmacies they are assigned to — enforced here, never taken from the client.</summary>
public sealed class SalesAreaService(ISalesAreaStore store)
{
    public const int MaxText = 200, MaxReason = 500, MaxPage = 100;
    public static readonly string[] Roles = ["tele_sales", "sales_rep"];
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static string? Check(SalesAreaInput i)
    {
        if (string.IsNullOrWhiteSpace(i.Code) || i.Code.Trim().Length > 40) return "Code is required (up to 40 characters).";
        if (string.IsNullOrWhiteSpace(i.NameEn) || i.NameEn.Length > MaxText) return "English name is required.";
        if (string.IsNullOrWhiteSpace(i.NameAr) || i.NameAr.Length > MaxText) return "Arabic name is required.";
        return null;
    }

    public async Task<AdminResult<IReadOnlyList<SalesAreaView>>> ListAreasAsync(bool includeInactive, CancellationToken ct = default) =>
        AdminResult<IReadOnlyList<SalesAreaView>>.Ok(await store.ListAreasAsync(includeInactive, ct));

    public async Task<AdminResult<SalesAreaView>> CreateAreaAsync(SalesAreaInput i, Guid actor, string? ip, CancellationToken ct = default)
    {
        if (Check(i) is { } err) return Fail<SalesAreaView>(AdminError.Invalid, err);
        var n = i with { Code = i.Code.Trim(), NameEn = i.NameEn.Trim(), NameAr = i.NameAr.Trim() };
        var id = await store.CreateAreaAsync(n, new AuditRecord(actor, "sales_area.create", "sales_area", null, AfterJson: Json(n), Ip: ip), ct);
        return id is null ? Fail<SalesAreaView>(AdminError.Conflict, "That code is already used.") : AdminResult<SalesAreaView>.Ok((await store.GetAreaAsync(id.Value, ct))!);
    }

    public async Task<AdminResult<SalesAreaView>> UpdateAreaAsync(Guid id, SalesAreaInput i, Guid actor, string? ip, CancellationToken ct = default)
    {
        if (Check(i) is { } err) return Fail<SalesAreaView>(AdminError.Invalid, err);
        var before = await store.GetAreaAsync(id, ct);
        if (before is null) return Fail<SalesAreaView>(AdminError.NotFound, "Sales area not found.");
        var n = i with { Code = i.Code.Trim(), NameEn = i.NameEn.Trim(), NameAr = i.NameAr.Trim() };
        var audit = new AuditRecord(actor, "sales_area.update", "sales_area", id.ToString(), Json(new SalesAreaInput(before.Code, before.NameEn, before.NameAr, before.Active)), Json(n), ip);
        return await store.UpdateAreaAsync(id, n, audit, ct) switch
        {
            null => Fail<SalesAreaView>(AdminError.NotFound, "Sales area not found."),
            false => Fail<SalesAreaView>(AdminError.Conflict, "That code is already used."),
            _ => AdminResult<SalesAreaView>.Ok((await store.GetAreaAsync(id, ct))!)
        };
    }

    private static SalesPharmacyScope ScopeOf(SalesCaller who) => who.CanManage
        ? new SalesPharmacyScope(OrderDeskService.AreasOf(new DeskCaller(who.UserId, who.Scopes)), null)
        : new SalesPharmacyScope([], who.UserId);

    public async Task<AdminResult<SalesPharmacyPage>> ListPharmaciesAsync(SalesPharmacyQuery q, SalesCaller who, CancellationToken ct = default)
    {
        var query = q with { Search = string.IsNullOrWhiteSpace(q.Search) ? null : q.Search.Trim(), Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, MaxPage) };
        // only a manager may look at someone else's pharmacies or at the unassigned ones
        if (!who.CanManage) query = query with { UserId = null, Unassigned = false };
        return AdminResult<SalesPharmacyPage>.Ok(await store.ListPharmaciesAsync(query, ScopeOf(who), ct));
    }

    private async Task<bool> CanManagePharmacyAsync(Guid pharmacyId, SalesCaller who, CancellationToken ct)
    {
        if (!who.CanManage) return false;
        var p = await store.GetPharmacyAsync(pharmacyId, ct);
        return p is not null && OrderDeskService.InScope(p.AreaId, who.Scopes);
    }

    public async Task<AdminResult<IReadOnlyList<PharmacyAssignmentView>>> HistoryAsync(Guid pharmacyId, SalesCaller who, CancellationToken ct = default)
    {
        if (!await CanManagePharmacyAsync(pharmacyId, who, ct)) return Fail<IReadOnlyList<PharmacyAssignmentView>>(AdminError.NotFound, "Pharmacy not found.");
        return AdminResult<IReadOnlyList<PharmacyAssignmentView>>.Ok(await store.HistoryAsync(pharmacyId, ct));
    }

    public async Task<AdminResult<bool>> SetSalesAreaAsync(Guid pharmacyId, Guid? salesAreaId, SalesCaller who, string? ip, CancellationToken ct = default)
    {
        if (!await CanManagePharmacyAsync(pharmacyId, who, ct)) return Fail<bool>(AdminError.NotFound, "Pharmacy not found.");
        if (salesAreaId is { } a)
        {
            var area = await store.GetAreaAsync(a, ct);
            if (area is null) return Fail<bool>(AdminError.NotFound, "Sales area not found.");
            if (!area.Active) return Fail<bool>(AdminError.Invalid, "That sales area is not active.");
        }
        var before = await store.GetPharmacySalesAreaAsync(pharmacyId, ct);
        if (before == salesAreaId) return AdminResult<bool>.Ok(true);
        await store.SetPharmacySalesAreaAsync(pharmacyId, salesAreaId,
            new AuditRecord(who.UserId, "pharmacy.sales_area", "pharmacy", pharmacyId.ToString(), Json(new { salesAreaId = before }), Json(new { salesAreaId }), ip), ct);
        return AdminResult<bool>.Ok(true);
    }

    /// <summary>Assigns (or moves) the tele sales or sales rep of a pharmacy; the previous open assignment is ended and kept as history.</summary>
    public async Task<AdminResult<bool>> AssignAsync(Guid pharmacyId, string role, AssignRequest r, SalesCaller who, string? ip, CancellationToken ct = default)
    {
        if (!Roles.Contains(role)) return Fail<bool>(AdminError.Invalid, "Role must be tele_sales or sales_rep.");
        if ((r.Reason?.Length ?? 0) > MaxReason) return Fail<bool>(AdminError.Invalid, $"Reason is limited to {MaxReason} characters.");
        if (!await CanManagePharmacyAsync(pharmacyId, who, ct)) return Fail<bool>(AdminError.NotFound, "Pharmacy not found.");
        var user = await store.GetUserAsync(r.UserId, ct);
        if (user is null) return Fail<bool>(AdminError.NotFound, "User not found.");
        if (!user.Active) return Fail<bool>(AdminError.Invalid, "That user is not active.");
        var current = await store.OpenAssigneeAsync(pharmacyId, role, ct);
        if (current == r.UserId) return AdminResult<bool>.Ok(true);
        var reason = string.IsNullOrWhiteSpace(r.Reason) ? null : r.Reason.Trim();
        await store.ReassignAsync(pharmacyId, role, r.UserId, who.UserId, reason,
            new AuditRecord(who.UserId, "pharmacy.assign", "pharmacy", pharmacyId.ToString(), Json(new { role, userId = current }), Json(new { role, userId = r.UserId, reason }), ip), ct);
        return AdminResult<bool>.Ok(true);
    }

    public async Task<AdminResult<bool>> UnassignAsync(Guid pharmacyId, string role, UnassignRequest r, SalesCaller who, string? ip, CancellationToken ct = default)
    {
        if (!Roles.Contains(role)) return Fail<bool>(AdminError.Invalid, "Role must be tele_sales or sales_rep.");
        if ((r.Reason?.Length ?? 0) > MaxReason) return Fail<bool>(AdminError.Invalid, $"Reason is limited to {MaxReason} characters.");
        if (!await CanManagePharmacyAsync(pharmacyId, who, ct)) return Fail<bool>(AdminError.NotFound, "Pharmacy not found.");
        var current = await store.OpenAssigneeAsync(pharmacyId, role, ct);
        if (current is null) return AdminResult<bool>.Ok(true);
        var reason = string.IsNullOrWhiteSpace(r.Reason) ? null : r.Reason.Trim();
        await store.ReassignAsync(pharmacyId, role, null, who.UserId, reason,
            new AuditRecord(who.UserId, "pharmacy.unassign", "pharmacy", pharmacyId.ToString(), Json(new { role, userId = current }), Json(new { role, reason }), ip), ct);
        return AdminResult<bool>.Ok(true);
    }
}
