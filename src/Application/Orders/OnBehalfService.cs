using AxilRep.Application.Admin;

namespace AxilRep.Application.Orders;

public sealed record OnBehalfEntry(long Id, DateTimeOffset At, Guid? ActorId, string? ActorName, string Action, string? EntityId, Guid? PharmacyId, string? PharmacyName, Guid? OnBehalfOfUserId, string? DetailsJson);
public sealed record OnBehalfPage(IReadOnlyList<OnBehalfEntry> Items, int Total);
public sealed record OnBehalfQuery(DateTimeOffset? From, DateTimeOffset? To, Guid? ActorId, Guid? PharmacyId, int Skip, int Take);

public interface IOnBehalfStore
{
    Task<OnBehalfPage> ListAsync(OnBehalfQuery q, IReadOnlyList<Guid>? areas, CancellationToken ct = default);
}

/// <summary>Orders and returns that staff made for a pharmacy (order.place_on_behalf, return.submit_on_behalf), read from the audit log, limited to the caller's areas.</summary>
public sealed class OnBehalfService(IOnBehalfStore store)
{
    public static readonly string[] Actions = ["order.place_on_behalf", "return.submit_on_behalf"];

    public async Task<AdminResult<OnBehalfPage>> ListAsync(OnBehalfQuery q, DeskCaller who, CancellationToken ct = default)
    {
        if (q.From is { } f && q.To is { } t && t < f) return AdminResult<OnBehalfPage>.Fail(AdminError.Invalid, "The end is before the start.");
        var page = await store.ListAsync(q with { Skip = Math.Max(0, q.Skip), Take = Math.Clamp(q.Take, 1, 100) }, OrderDeskService.AreasOf(who), ct);
        return AdminResult<OnBehalfPage>.Ok(page);
    }
}
