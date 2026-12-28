using AxilRep.Application.Admin;

namespace AxilRep.Application.FieldWork;

public sealed record FieldCaller(Guid UserId, bool IsRep, bool CanManageRequests, bool CanDecideJoint, IReadOnlyList<string> Scopes);

// ---- doctor requests
public sealed record RaiseRequest(Guid DoctorId, Guid? VisitId, string? Kind, string? Details, Guid? ClientRequestId);
public sealed record DoctorRequestView(Guid Id, Guid DoctorId, string DoctorName, Guid RepId, string RepName, Guid? VisitId, string Kind, string? Details, string Status,
    Guid? ResolvedBy, DateTimeOffset? ResolvedAt, string? Response, DateTimeOffset CreatedAt);
public sealed record RequestQuery(string? Status, Guid? RepId, int Skip, int Take);
public sealed record RequestPage(IReadOnlyList<DoctorRequestView> Items, int Total);
public sealed record ResolveRequest(bool Resolve, string? Response);
public sealed record RequestFilter(IReadOnlyList<Guid>? Areas, Guid? OnlyRep);
public enum RequestOutcome { Ok, NotFound, NotOpen }

// ---- reminders
public sealed record ReminderInput(string? Text, DateTimeOffset RemindAt, Guid? DoctorId, Guid? VisitId, Guid? ClientReminderId);
public sealed record ReminderView(Guid Id, Guid? DoctorId, Guid? VisitId, DateTimeOffset RemindAt, string Text, DateTimeOffset? DoneAt, DateTimeOffset? NotifiedAt, DateTimeOffset CreatedAt);
public sealed record DueReminder(Guid Id, Guid UserId, string Text, string Locale);
public sealed record NotifyDueResult(int Notified, int Failed);

// ---- joint visits
public sealed record JointVisitInput(Guid ManagerId, Guid? PlanItemId, Guid? VisitId, string? Note);
public sealed record JointVisitView(Guid Id, Guid ManagerId, string ManagerName, Guid RequestedBy, string RequestedByName, Guid? PlanItemId, Guid? VisitId, string Status, string? Note, DateTimeOffset? DecidedAt, DateTimeOffset CreatedAt);
public sealed record DecideJointRequest(bool Accept);
/// <summary>A joint visit as the web app's manager screen shows it. Status: pending (requested), confirmed (accepted), declined or done.</summary>
public sealed record JointDeskItem(Guid Id, Guid RepId, string RepName, string DoctorName, DateTimeOffset RequestedFor, string? Reason, string Status, DateTimeOffset? ProposedFor);
public sealed record JointDeskPage(IReadOnlyList<JointDeskItem> Items, int Total);
public sealed record ProposeJointRequest(DateTimeOffset? At);
public enum JointOutcome { Ok, NotFound, WrongStatus, Refused }
public sealed record UserBrief(Guid Id, string Name, bool Active, string Locale);

// ---- visit ratings
public sealed record RatingInput(Guid ProductId, int Rating, string? Comment);
public sealed record SetRatingsRequest(IReadOnlyList<RatingInput>? Items);
public sealed record RatingView(Guid ProductId, string Code, string NameEn, string NameAr, int Rating, string? Comment);
public sealed record RatingStatus(Guid VisitId, IReadOnlyList<RatingView> Ratings, IReadOnlyList<Guid> MissingProductIds, bool Complete);
public sealed record VisitRef(Guid Id, Guid RepId, string Status);

public interface IFieldWorkStore
{
    // shared lookups
    Task<UserBrief?> UserAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default);
    Task<bool> DoctorAssignedToAsync(Guid repId, Guid doctorId, CancellationToken ct = default);
    Task<VisitRef?> VisitAsync(Guid id, CancellationToken ct = default);
    Task<bool> PlanItemOwnedAsync(Guid repId, Guid planItemId, CancellationToken ct = default);

    // requests
    Task<Guid> CreateRequestAsync(Guid repId, RaiseRequest r, AuditRecord audit, CancellationToken ct = default);
    Task<DoctorRequestView?> GetRequestAsync(Guid id, CancellationToken ct = default);
    Task<Guid?> RequestByClientIdAsync(Guid clientId, Guid repId, CancellationToken ct = default);
    Task<RequestPage> ListRequestsAsync(RequestQuery q, RequestFilter f, CancellationToken ct = default);
    Task<RequestOutcome> ResolveRequestAsync(Guid id, bool resolve, Guid by, string? response, AuditRecord audit, CancellationToken ct = default);

    // reminders
    Task<Guid> CreateReminderAsync(Guid userId, ReminderInput r, CancellationToken ct = default);
    Task<ReminderView?> GetReminderAsync(Guid id, CancellationToken ct = default);
    Task<Guid?> ReminderByClientIdAsync(Guid clientId, Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<ReminderView>> RemindersAsync(Guid userId, DateTimeOffset? from, DateTimeOffset? to, bool includeDone, CancellationToken ct = default);
    Task<bool> MarkReminderDoneAsync(Guid id, Guid userId, CancellationToken ct = default);
    Task<bool> DeleteReminderAsync(Guid id, Guid userId, CancellationToken ct = default);
    Task<IReadOnlyList<DueReminder>> DueRemindersAsync(DateTimeOffset now, int take, CancellationToken ct = default);
    Task<bool> MarkReminderNotifiedAsync(Guid id, DateTimeOffset now, CancellationToken ct = default);

    // joint visits
    /// <summary>True when the manager is above the user in the manager tree.</summary>
    Task<bool> IsBelowAsync(Guid userId, Guid managerId, CancellationToken ct = default);
    /// <summary>The other people already on the same visit: its owner and the participants, without the one named.</summary>
    Task<IReadOnlyList<UserBrief>> OthersOnVisitAsync(Guid jointId, Guid except, CancellationToken ct = default);
    Task<Guid?> CreateJointAsync(Guid repId, JointVisitInput i, AuditRecord audit, CancellationToken ct = default);
    Task<JointVisitView?> GetJointAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<JointVisitView>> ListJointAsync(Guid userId, bool asManager, string? status, CancellationToken ct = default);
    Task<JointOutcome> SetJointStatusAsync(Guid id, string from, string to, AuditRecord audit, CancellationToken ct = default);
    Task<JointDeskPage> JointDeskAsync(Guid managerId, string? status, int skip, int take, CancellationToken ct = default);
    Task<JointDeskItem?> JointDeskItemAsync(Guid id, CancellationToken ct = default);
    /// <summary>Sets another time while the joint visit is still requested; WrongStatus once it was answered.</summary>
    Task<JointOutcome> ProposeJointAsync(Guid id, DateTimeOffset at, AuditRecord audit, CancellationToken ct = default);

    // ratings
    Task<IReadOnlyList<Guid>> PresentedProductsAsync(Guid visitId, CancellationToken ct = default);
    Task<int> CountProductsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
    Task<bool> SetRatingsAsync(Guid visitId, IReadOnlyList<RatingInput> items, AuditRecord audit, CancellationToken ct = default);
    Task<IReadOnlyList<RatingView>> RatingsAsync(Guid visitId, CancellationToken ct = default);
}
