using System.Text.Json;

namespace AxilRep.Application.Sync;

public sealed record ChangeEntry(long Seq, string Entity, Guid EntityId, string Op);
/// <summary>Everything changed after the number the phone sent. The phone keeps <see cref="NextSeq"/> and asks again from it; <see cref="HasMore"/> says to ask again at once.</summary>
public sealed record PullResult(IReadOnlyList<ChangeEntry> Changes, long NextSeq, bool HasMore, long Head);

public sealed record StoredOperation(Guid UserId, string Kind, string? ResultJson);
public sealed record OpOutcome(int Status, JsonElement? Body);
public sealed record OperationResult(Guid ClientId, string Kind, int Status, JsonElement? Body, bool Replayed);

public interface ISyncStore
{
    Task<long> HeadAsync(CancellationToken ct = default);
    /// <summary>The newest entry of each changed row after <paramref name="since"/>, oldest first.</summary>
    Task<IReadOnlyList<ChangeEntry>> ChangesAsync(long since, long upTo, IReadOnlyCollection<string>? entities, int take, CancellationToken ct = default);
    Task<StoredOperation?> OperationAsync(Guid clientId, CancellationToken ct = default);
    Task<bool> SaveOperationAsync(Guid clientId, Guid userId, string kind, string? resultJson, CancellationToken ct = default);
}
