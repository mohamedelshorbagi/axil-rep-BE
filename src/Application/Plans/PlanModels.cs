using AxilRep.Application.Admin;

namespace AxilRep.Application.Plans;

/// <summary>One planned visit as the rep or manager sends it: a time "HH:mm" and either a doctor or a linked pharmacy. OutsideReason is needed when the time falls outside the doctor's usual window.</summary>
public sealed record PlanItemInput(string? Time, Guid? DoctorId, Guid? PharmacyId, string? OutsideReason);
public sealed record PlanDayInput(DateOnly Day, string? DayType, string? Note, IReadOnlyList<PlanItemInput>? Items);
public sealed record PlanContent(IReadOnlyList<PlanDayInput>? Days);

public sealed record PlanItemView(Guid Id, DateOnly Day, string Time, Guid? DoctorId, Guid? PharmacyId, string Name, string? ClassCode, bool OutsideHours, string? OutsideReason,
    IReadOnlyList<VisitParticipant>? Participants = null, bool Done = false, string? CancelReason = null, string? ChangeReason = null)
{
    public bool Cancelled => CancelReason is not null;
    public int VisitType => 1 + (Participants?.Count ?? 0);
}
public sealed record PlanDayView(DateOnly Day, string DayType, string? Note, IReadOnlyList<PlanItemView> Items);
public sealed record PlanEventView(Guid Id, string Event, Guid? ActorId, string? ActorName, string? Reason, string? Details, DateTimeOffset At);
/// <summary>The numbers shown above a plan: visits, distinct doctors, visits to linked pharmacies, visits outside usual hours and how many of the rep's class A doctors are covered.</summary>
public sealed record PlanStats(int Visits, int Doctors, int PharmacyVisits, int OutsideHours, int ClassATotal, int ClassACovered);

public sealed record PlanView(
    Guid Id, Guid RepId, string RepName, DateOnly WeekStart, string Status, DateTimeOffset? SubmittedAt, Guid? DecidedBy, DateTimeOffset? DecidedAt, string? RejectReason,
    IReadOnlyList<PlanDayView> Days, PlanStats Stats, IReadOnlyList<PlanEventView> Events);

public sealed record PlanSummary(Guid Id, Guid RepId, string RepName, DateOnly WeekStart, string Status, DateTimeOffset? SubmittedAt, int Visits, int OutsideHours);
public sealed record PlanPage(IReadOnlyList<PlanSummary> Items, int Total);
public sealed record PlanQuery(string? Status, Guid? RepId, DateOnly? WeekStart, int Skip, int Take);

/// <summary>What the caller may do: edit their own plans (a rep) and/or review the plans of reps in their areas (a manager).</summary>
public sealed record PlanCaller(Guid UserId, bool CanEdit, bool CanReview, IReadOnlyList<string> Scopes);
/// <summary>Which plans a list may show: only a rep's own, or those of reps covering the given areas (null = all).</summary>
/// <summary>Plans of district and area managers are not listed by area: only those below Viewer, unless AllManagers.</summary>
public sealed record PlanFilter(Guid? OnlyRep, IReadOnlyList<Guid>? Areas, Guid? Viewer = null, bool AllManagers = true);

public sealed record ApproveRequest(PlanContent? Changes);
public sealed record RejectRequest(string? Reason);

/// <summary>A doctor a rep can plan, with the visit window the plan is checked against.</summary>
public sealed record PlanDoctor(Guid Id, string Name, string? ClassCode, IReadOnlyList<int>? VisitDays, string? VisitFrom, string? VisitTo);
public sealed record PlanPharmacy(Guid Id, string SystemCode, string Name);
public sealed record PlanOptions(IReadOnlyList<PlanDoctor> Doctors, IReadOnlyList<PlanPharmacy> Pharmacies, IReadOnlyList<DayTypeInfo> DayTypes);
public sealed record DayTypeInfo(string Code, string NameEn, string NameAr, bool AllowsVisits);

/// <summary>The rows the store writes: items already checked, with the outside-hours flag worked out by the service.</summary>
public sealed record PlanItemRow(string Time, Guid? DoctorId, Guid? PharmacyId, bool OutsideHours, string? OutsideReason);
public sealed record PlanDayRow(DateOnly Day, string DayType, string? Note, IReadOnlyList<PlanItemRow> Items);

public enum PlanWrite { Ok, NotFound, Locked, WrongStatus, Refused }

public interface IPlanStore
{
    Task<PlanView?> GetAsync(Guid id, CancellationToken ct = default);
    Task<Guid?> FindAsync(Guid repId, DateOnly weekStart, CancellationToken ct = default);
    Task<PlanPage> ListAsync(PlanQuery q, PlanFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default);
    Task<IReadOnlyList<DayTypeInfo>> DayTypesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PlanDoctor>> AssignedDoctorsAsync(Guid repId, CancellationToken ct = default);
    Task<IReadOnlyList<PlanPharmacy>> LinkedPharmaciesAsync(Guid repId, CancellationToken ct = default);
    Task<int> ClassADoctorsAsync(Guid repId, CancellationToken ct = default);
    /// <summary>Creates the plan when there is none, then replaces its days and visits. A rejected plan goes back to draft ("reopened"). A submitted or approved plan is Locked.</summary>
    Task<(PlanWrite Result, Guid PlanId)> SaveAsync(Guid repId, DateOnly weekStart, IReadOnlyList<PlanDayRow> days, Guid by, AuditRecord audit, CancellationToken ct = default);
    Task<PlanWrite> SubmitAsync(Guid planId, Guid by, AuditRecord audit, CancellationToken ct = default);
    /// <summary>Decides a submitted plan. With replacement days the plan's content is replaced first (the manager's edits), all in one transaction.</summary>
    Task<PlanWrite> DecideAsync(Guid planId, bool approve, Guid by, string? reason, string? detailsJson, IReadOnlyList<PlanDayRow>? replacement, AuditRecord audit, CancellationToken ct = default);
    Task<(Guid? UserId, string Locale)?> GetRepRecipientAsync(Guid repId, CancellationToken ct = default);
    Task<PlanPerson?> PersonAsync(Guid userId, CancellationToken ct = default);
    /// <summary>True when the manager is above the user in the manager tree.</summary>
    Task<bool> IsBelowAsync(Guid userId, Guid managerId, CancellationToken ct = default);
    Task<IReadOnlyList<BusySlot>> JoinedSlotsAsync(Guid userId, DateOnly weekStart, CancellationToken ct = default);
    /// <summary>True when a field manager already has an own or joined visit at that day and time.</summary>
    Task<bool> BusyAsync(Guid userId, DateOnly day, string time, Guid? exceptItem, CancellationToken ct = default);
}

public interface IPlanEvents
{
    Task DecidedAsync(PlanView plan, bool approved, bool withChanges, CancellationToken ct = default);
}
