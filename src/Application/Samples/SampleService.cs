using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Orders;
using AxilRep.Application.Targets;

namespace AxilRep.Application.Samples;

public sealed record SampleCaller(Guid UserId, bool CanManage, IReadOnlyList<string> Scopes);
public sealed record SampleBalanceRow(Guid ProductId, string Code, string NameEn, string NameAr, int Units);
public sealed record SampleMovementRow(long Id, Guid ProductId, string ProductCode, string Type, int Units, Guid? VisitSampleId, string? Note, DateTimeOffset CreatedAt);
public sealed record SampleMovementPage(IReadOnlyList<SampleMovementRow> Items, int Total);
public sealed record AllocateRequest(Guid RepId, Guid ProductId, int Units, string? Note);
public sealed record ReturnSamplesRequest(Guid ProductId, int Units, string? Note);
public sealed record AdjustSamplesRequest(Guid RepId, Guid ProductId, int Units, string? Note);
public enum SampleOutcome { Ok, WouldGoBelowZero, UnknownProduct }

public interface ISampleStore
{
    Task<TargetRep?> RepAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<SampleBalanceRow>> BalancesAsync(Guid repId, CancellationToken ct = default);
    Task<SampleMovementPage> MovementsAsync(Guid repId, Guid? productId, int skip, int take, CancellationToken ct = default);
    /// <summary>Appends a movement and its audit row together; the database refuses a balance below zero.</summary>
    Task<SampleOutcome> MoveAsync(Guid repId, Guid productId, string type, int units, string? note, Guid by, AuditRecord audit, CancellationToken ct = default);
}

/// <summary>
/// Samples a rep holds. The balance moves only through the movement log: a manager allocates (or adjusts with a reason), the rep returns, and a visit hands samples out.
/// The balance can never go below zero. A rep sees their own balances; a manager works with reps of their own areas.
/// </summary>
public sealed class SampleService(ISampleStore store)
{
    public const int MaxUnits = 100_000, MaxNote = 500;
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);
    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private async Task<AdminResult<Guid>> RepForAsync(Guid? requested, SampleCaller who, CancellationToken ct)
    {
        if (requested is not { } id || id == who.UserId) return AdminResult<Guid>.Ok(who.UserId);
        if (!who.CanManage) return Fail<Guid>(AdminError.Forbidden, "You can see only your own samples.");
        var rep = await store.RepAsync(id, ct);
        return rep is null || !(who.Scopes.Contains("global") || rep.Areas.Any(a => OrderDeskService.InScope(a, who.Scopes))) ? Fail<Guid>(AdminError.NotFound, "Rep not found.") : AdminResult<Guid>.Ok(id);
    }

    public async Task<AdminResult<IReadOnlyList<SampleBalanceRow>>> BalancesAsync(Guid? repId, SampleCaller who, CancellationToken ct = default)
    {
        var rep = await RepForAsync(repId, who, ct);
        return rep.Succeeded ? AdminResult<IReadOnlyList<SampleBalanceRow>>.Ok(await store.BalancesAsync(rep.Value, ct)) : Fail<IReadOnlyList<SampleBalanceRow>>(rep.Error!.Value, rep.Message!);
    }

    public async Task<AdminResult<SampleMovementPage>> MovementsAsync(Guid? repId, Guid? productId, int skip, int take, SampleCaller who, CancellationToken ct = default)
    {
        var rep = await RepForAsync(repId, who, ct);
        return rep.Succeeded ? AdminResult<SampleMovementPage>.Ok(await store.MovementsAsync(rep.Value, productId, Math.Max(0, skip), Math.Clamp(take, 1, 100), ct)) : Fail<SampleMovementPage>(rep.Error!.Value, rep.Message!);
    }

    private async Task<AdminResult<IReadOnlyList<SampleBalanceRow>>> MoveAsync(Guid repId, Guid productId, string type, int units, string? note, string action, SampleCaller who, string? ip, CancellationToken ct)
    {
        if (note is not null && note.Length > MaxNote) return Fail<IReadOnlyList<SampleBalanceRow>>(AdminError.Invalid, $"The note is limited to {MaxNote} characters.");
        var audit = new AuditRecord(who.UserId, action, "sample_balance", repId.ToString(), AfterJson: Json(new { productId, units, note }), Ip: ip);
        return await store.MoveAsync(repId, productId, type, units, note, who.UserId, audit, ct) switch
        {
            SampleOutcome.UnknownProduct => Fail<IReadOnlyList<SampleBalanceRow>>(AdminError.Invalid, "Unknown product."),
            SampleOutcome.WouldGoBelowZero => Fail<IReadOnlyList<SampleBalanceRow>>(AdminError.Conflict, "The balance cannot go below zero."),
            _ => AdminResult<IReadOnlyList<SampleBalanceRow>>.Ok(await store.BalancesAsync(repId, ct))
        };
    }

    public async Task<AdminResult<IReadOnlyList<SampleBalanceRow>>> AllocateAsync(AllocateRequest r, SampleCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<IReadOnlyList<SampleBalanceRow>>(AdminError.Forbidden, "Only a manager allocates samples.");
        if (r.Units is < 1 or > MaxUnits) return Fail<IReadOnlyList<SampleBalanceRow>>(AdminError.Invalid, $"Units must be from 1 to {MaxUnits}.");
        var rep = await RepForAsync(r.RepId, who, ct);
        return rep.Succeeded ? await MoveAsync(rep.Value, r.ProductId, "allocation", r.Units, Blank(r.Note), "samples.allocate", who, ip, ct) : Fail<IReadOnlyList<SampleBalanceRow>>(rep.Error!.Value, rep.Message!);
    }

    /// <summary>The rep gives samples back (damaged, expired, or no longer needed).</summary>
    public async Task<AdminResult<IReadOnlyList<SampleBalanceRow>>> ReturnAsync(ReturnSamplesRequest r, SampleCaller who, string? ip, CancellationToken ct = default)
    {
        if (r.Units is < 1 or > MaxUnits) return Fail<IReadOnlyList<SampleBalanceRow>>(AdminError.Invalid, $"Units must be from 1 to {MaxUnits}.");
        return await MoveAsync(who.UserId, r.ProductId, "return", -r.Units, Blank(r.Note), "samples.return", who, ip, ct);
    }

    public async Task<AdminResult<IReadOnlyList<SampleBalanceRow>>> AdjustAsync(AdjustSamplesRequest r, SampleCaller who, string? ip, CancellationToken ct = default)
    {
        if (!who.CanManage) return Fail<IReadOnlyList<SampleBalanceRow>>(AdminError.Forbidden, "Only a manager adjusts samples.");
        if (r.Units == 0 || Math.Abs((long)r.Units) > MaxUnits) return Fail<IReadOnlyList<SampleBalanceRow>>(AdminError.Invalid, $"Units must be a non-zero number up to {MaxUnits}.");
        var note = Blank(r.Note);
        if (note is null) return Fail<IReadOnlyList<SampleBalanceRow>>(AdminError.Invalid, "A reason is required for an adjustment.");
        var rep = await RepForAsync(r.RepId, who, ct);
        return rep.Succeeded ? await MoveAsync(rep.Value, r.ProductId, "adjustment", r.Units, note, "samples.adjust", who, ip, ct) : Fail<IReadOnlyList<SampleBalanceRow>>(rep.Error!.Value, rep.Message!);
    }
}
