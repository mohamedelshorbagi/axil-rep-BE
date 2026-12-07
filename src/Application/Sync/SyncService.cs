using System.Text.Json;
using AxilRep.Application.Admin;

namespace AxilRep.Application.Sync;

/// <summary>
/// Offline support. Pull: the phone asks what changed after a number and gets pointers (entity, id, upsert or delete), then reads the rows through the normal endpoints.
/// Push: each operation carries a client id; a retry of the same id returns the first result and does nothing twice.
/// Conflict rule (assumed, to confirm): a visit or record made on the phone is kept as the rep made it; the server never overwrites it, and a later server-side change to the same
/// record is shown beside it (the phone receives both through pull) instead of being merged silently.
/// </summary>
public sealed class SyncService(ISyncStore store)
{
    public const int MaxPull = 1000, MaxBatch = 50;
    private static readonly System.Text.RegularExpressions.Regex Name = new("^[a-z][a-z_]*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public async Task<AdminResult<PullResult>> PullAsync(long since, string? entities, int? take, CancellationToken ct = default)
    {
        if (since < 0) return AdminResult<PullResult>.Fail(AdminError.Invalid, "since must be 0 or more.");
        var list = string.IsNullOrWhiteSpace(entities) ? null : entities.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
        if (list is not null && (list.Count > 30 || list.Any(e => !Name.IsMatch(e)))) return AdminResult<PullResult>.Fail(AdminError.Invalid, "entities is a comma list of names.");
        var n = Math.Clamp(take ?? 500, 1, MaxPull);
        var head = await store.HeadAsync(ct);                     // read first: everything up to it is in this answer or the next page
        if (since > head) return AdminResult<PullResult>.Ok(new([], head, false, head)); // the phone is ahead (database restored): start again from the head
        var rows = await store.ChangesAsync(since, head, list, n + 1, ct);
        var more = rows.Count > n;
        var page = more ? rows.Take(n).ToList() : rows.ToList();
        return AdminResult<PullResult>.Ok(new(page, more ? page[^1].Seq : head, more, head));
    }

    public Task<long> HeadAsync(CancellationToken ct = default) => store.HeadAsync(ct);

    /// <summary>Runs <paramref name="work"/> once per client id. A repeat returns the stored result; an id used by someone else or for another kind is refused.</summary>
    public async Task<OperationResult> RunOnceAsync(Guid userId, Guid clientId, string kind, Func<Task<OpOutcome>> work, CancellationToken ct = default)
    {
        if (clientId == Guid.Empty) return new(clientId, kind, 400, Err("clientId is required."), false);
        var prior = await store.OperationAsync(clientId, ct);
        if (prior is not null)
        {
            if (prior.UserId != userId || prior.Kind != kind) return new(clientId, kind, 409, Err("That client id was used for another operation."), false);
            if (prior.ResultJson is not null)
            {
                var r = JsonDocument.Parse(prior.ResultJson).RootElement;
                return new(clientId, kind, r.GetProperty("status").GetInt32(), r.TryGetProperty("body", out var b) && b.ValueKind != JsonValueKind.Null ? b.Clone() : null, true);
            }
        }
        var o = await work();
        if (o.Status is >= 200 and < 300)   // only a success is remembered; an error may be fixed and sent again with the same id
            await store.SaveOperationAsync(clientId, userId, kind, JsonSerializer.Serialize(new { status = o.Status, body = o.Body }), ct);
        return new(clientId, kind, o.Status, o.Body, false);
    }

    private static JsonElement Err(string m) => JsonSerializer.SerializeToElement(new { error = m });
}
