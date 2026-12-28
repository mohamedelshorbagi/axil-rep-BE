using AxilRep.Application.Admin;

namespace AxilRep.Application.Plans;

/// <summary>Somebody who takes part in a visit besides its owner.</summary>
public sealed record VisitParticipant(Guid UserId, string Name);

/// <summary>A planned visit with the people on it. VisitType is the number of people: 1 single, 2 double, 3 triple.</summary>
public sealed record PlannedVisit(Guid ItemId, Guid PlanId, Guid OwnerId, string OwnerName, string PlanStatus, DateOnly Day, string Time, Guid? DoctorId, Guid? PharmacyId, string Name,
    bool Cancelled, Guid? VisitId, string? VisitStatus, IReadOnlyList<VisitParticipant> Participants)
{
    public int VisitType => 1 + Participants.Count;
}

/// <summary>A person as the planning rules see them. A field manager is a district or area manager.</summary>
public sealed record PlanPerson(Guid Id, string Name, string Locale, Guid? ManagerId, bool IsFieldManager, bool IsAdmin);
/// <summary>A day and time ("HH:mm") at which a person has joined somebody's visit.</summary>
public sealed record BusySlot(DateOnly Day, string Time);

/// <summary>Refused carries the reason the database gave (a rule was broken by a change made in the meantime).</summary>
public sealed record JoinWrite(bool Ok, string? Refused = null)
{
    public static readonly JoinWrite Done = new(true);
}

public interface IJoinStore
{
    Task<PlannedVisit?> ItemAsync(Guid itemId, CancellationToken ct = default);
    /// <summary>The visits of one week in sent or approved plans of everybody below the manager.</summary>
    Task<IReadOnlyList<PlannedVisit>> TeamAsync(Guid managerId, DateOnly weekStart, CancellationToken ct = default);
    /// <summary>Adds the manager as a participant; an open request from the owner to this manager is accepted instead.</summary>
    Task<JoinWrite> JoinAsync(Guid itemId, Guid managerId, Guid ownerId, AuditRecord audit, CancellationToken ct = default);
    Task<JoinWrite> LeaveAsync(Guid itemId, Guid managerId, AuditRecord audit, CancellationToken ct = default);
    /// <summary>Records the owner's own planned doctor visit as made, without a position.</summary>
    Task<JoinWrite> CompleteOwnAsync(Guid itemId, Guid ownerId, Guid doctorId, AuditRecord audit, CancellationToken ct = default);
}

public interface IJoinEvents
{
    /// <summary>Tells the owner, and anybody who was already on the visit, that a manager joined it.</summary>
    Task JoinedAsync(PlannedVisit visit, Guid joinerId, CancellationToken ct = default);
}
