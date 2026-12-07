using System.Text.Json;
using AxilRep.Application.Admin;

namespace AxilRep.Application.Suggestions;

public sealed record SugCaller(Guid UserId, bool CanPropose, bool CanReview, IReadOnlyList<string> Scopes);
public sealed record SuggestRequest(string? EntityType, Guid EntityId, Dictionary<string, JsonElement>? Changes, string? Note, Guid? ClientSuggestionId);
public sealed record ReviewRequest(bool Approve, string? Reason);

public sealed record SuggestionRow(Guid Id, string EntityType, Guid EntityId, string EntityName, string ChangesJson, string? Note, Guid ProposedBy, string ProposedByName,
    string Status, Guid? ReviewedBy, DateTimeOffset? ReviewedAt, string? RejectReason, DateTimeOffset CreatedAt);
public sealed record SuggestionView(Guid Id, string EntityType, Guid EntityId, string EntityName, JsonElement Changes, string? Note, Guid ProposedBy, string ProposedByName,
    string Status, Guid? ReviewedBy, DateTimeOffset? ReviewedAt, string? RejectReason, DateTimeOffset CreatedAt);
public sealed record SuggestionPage(IReadOnlyList<SuggestionView> Items, int Total);
public sealed record SuggestionQuery(string? EntityType, string? Status, Guid? EntityId, int Skip, int Take);
public sealed record SuggestionFilter(IReadOnlyList<Guid>? Areas, Guid? OnlyProposer);

public sealed record EntityInfo(Guid Id, string Name, Guid? AreaId, bool Active, string CurrentJson);
public enum ReviewOutcome { Ok, NotFound, NotPending, ApplyFailed }
public sealed record CodeResult(string EntityType, string Code);

public interface IDataSuggestionStore
{
    Task<EntityInfo?> EntityAsync(string type, Guid id, CancellationToken ct = default);
    Task<bool> RepMayWorkWithAsync(Guid repId, string type, Guid id, CancellationToken ct = default);
    Task<bool> RefExistsAsync(string kind, Guid id, CancellationToken ct = default);
    Task<Guid?> ByClientIdAsync(Guid clientId, Guid proposer, CancellationToken ct = default);
    Task<Guid> CreateAsync(string type, Guid entityId, string changesJson, string? note, Guid by, Guid? clientId, AuditRecord audit, CancellationToken ct = default);
    Task<SuggestionRow?> GetAsync(Guid id, CancellationToken ct = default);
    Task<(IReadOnlyList<SuggestionRow> Items, int Total)> ListAsync(SuggestionQuery q, SuggestionFilter f, CancellationToken ct = default);
    /// <summary>Marks the suggestion reviewed and, when approved, applies <paramref name="apply"/> to the doctor or pharmacy in the same transaction.</summary>
    Task<ReviewOutcome> ReviewAsync(Guid id, bool approve, Guid by, string? reason, IReadOnlyDictionary<string, object?> apply, AuditRecord audit, CancellationToken ct = default);
    Task<string?> LocaleAsync(Guid userId, CancellationToken ct = default);
    Task<string> NextCodeAsync(string type, CancellationToken ct = default);
}
