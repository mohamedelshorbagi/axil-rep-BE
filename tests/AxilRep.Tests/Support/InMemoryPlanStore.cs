using AxilRep.Application.Admin;
using AxilRep.Application.Plans;

namespace AxilRep.Tests.Support;

public sealed class InMemoryPlanStore : IPlanStore
{
    public sealed class Plan
    {
        public Guid Id = Guid.NewGuid();
        public Guid RepId;
        public DateOnly WeekStart;
        public string Status = "draft";
        public DateTimeOffset? SubmittedAt, DecidedAt;
        public Guid? DecidedBy;
        public string? RejectReason;
        public List<PlanDayRow> Days = [];
        public List<(string Event, Guid? Actor, string? Reason, string? Details)> Events = [];
    }

    public Dictionary<Guid, Plan> Plans { get; } = [];
    public Dictionary<Guid, string> RepNames { get; } = [];
    public Dictionary<Guid, List<Guid>> RepAreas { get; } = [];
    public Dictionary<Guid, List<PlanDoctor>> Doctors { get; } = [];
    public Dictionary<Guid, List<PlanPharmacy>> Pharmacies { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public Dictionary<Guid, PlanPerson> People { get; } = [];
    public Dictionary<Guid, List<BusySlot>> Joined { get; } = [];
    public List<DayTypeInfo> DayTypes { get; } = [new("field", "Field work", "عمل ميداني", true), new("office", "Office", "مكتب", false), new("leave", "Leave", "إجازة", false)];

    public PlanView? ViewOf(Plan p)
    {
        var docs = Doctors.GetValueOrDefault(p.RepId) ?? [];
        var days = p.Days.Select(d => new PlanDayView(d.Day, d.DayType, d.Note, d.Items.Select(i => new PlanItemView(Guid.NewGuid(), d.Day, i.Time, i.DoctorId, i.PharmacyId,
            i.DoctorId is { } di ? docs.FirstOrDefault(x => x.Id == di)?.Name ?? "Former doctor" : (Pharmacies[p.RepId].First(x => x.Id == i.PharmacyId).Name), docs.FirstOrDefault(x => x.Id == i.DoctorId)?.ClassCode, i.OutsideHours, i.OutsideReason)).ToList())).ToList();
        return new PlanView(p.Id, p.RepId, RepNames.GetValueOrDefault(p.RepId, "Rep"), p.WeekStart, p.Status, p.SubmittedAt, p.DecidedBy, p.DecidedAt, p.RejectReason, days, new PlanStats(0, 0, 0, 0, 0, 0),
            p.Events.Select(e => new PlanEventView(Guid.NewGuid(), e.Event, e.Actor, null, e.Reason, e.Details, DateTimeOffset.UtcNow)).ToList());
    }

    public Task<PlanView?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Plans.TryGetValue(id, out var p) ? ViewOf(p) : null);
    public Task<Guid?> FindAsync(Guid repId, DateOnly weekStart, CancellationToken ct = default) =>
        Task.FromResult(Plans.Values.Where(p => p.RepId == repId && p.WeekStart == weekStart).Select(p => (Guid?)p.Id).FirstOrDefault());

    public Task<PlanPage> ListAsync(PlanQuery q, PlanFilter f, CancellationToken ct = default)
    {
        var l = Plans.Values.Where(p => (q.Status is null || p.Status == q.Status) && (q.RepId is null || p.RepId == q.RepId) && (q.WeekStart is null || p.WeekStart == q.WeekStart)
            && (f.OnlyRep is null || p.RepId == f.OnlyRep) && (f.OnlyRep is not null || f.Areas is null || RepAreas.GetValueOrDefault(p.RepId, []).Any(a => f.Areas.Contains(a))))
            .OrderByDescending(p => p.Status == "submitted").ThenByDescending(p => p.WeekStart).ToList();
        return Task.FromResult(new PlanPage(l.Skip(q.Skip).Take(q.Take).Select(p => new PlanSummary(p.Id, p.RepId, RepNames.GetValueOrDefault(p.RepId, "Rep"), p.WeekStart, p.Status, p.SubmittedAt,
            p.Days.Sum(d => d.Items.Count), p.Days.Sum(d => d.Items.Count(i => i.OutsideHours)))).ToList(), l.Count));
    }

    public Task<IReadOnlyList<Guid>> RepAreasAsync(Guid repId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Guid>>(RepAreas.GetValueOrDefault(repId, []));
    public Task<IReadOnlyList<DayTypeInfo>> DayTypesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DayTypeInfo>>(DayTypes);
    public Task<IReadOnlyList<PlanDoctor>> AssignedDoctorsAsync(Guid repId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PlanDoctor>>(Doctors.GetValueOrDefault(repId, []));
    public Task<IReadOnlyList<PlanPharmacy>> LinkedPharmaciesAsync(Guid repId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PlanPharmacy>>(Pharmacies.GetValueOrDefault(repId, []));
    public Task<int> ClassADoctorsAsync(Guid repId, CancellationToken ct = default) => Task.FromResult(Doctors.GetValueOrDefault(repId, []).Count(d => d.ClassCode == "A"));

    public Task<(PlanWrite Result, Guid PlanId)> SaveAsync(Guid repId, DateOnly weekStart, IReadOnlyList<PlanDayRow> days, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        var p = Plans.Values.FirstOrDefault(x => x.RepId == repId && x.WeekStart == weekStart);
        if (p is null) { p = new Plan { RepId = repId, WeekStart = weekStart }; Plans[p.Id] = p; }
        if (p.Status is "submitted" or "approved") return Task.FromResult((PlanWrite.Locked, p.Id));
        if (p.Status == "rejected") { p.Status = "draft"; p.RejectReason = null; p.Events.Add(("reopened", by, null, null)); }
        p.Days = days.ToList(); Audits.Add(audit);
        return Task.FromResult((PlanWrite.Ok, p.Id));
    }

    public Task<PlanWrite> SubmitAsync(Guid planId, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Plans.TryGetValue(planId, out var p)) return Task.FromResult(PlanWrite.NotFound);
        if (p.Status is not ("draft" or "rejected")) return Task.FromResult(PlanWrite.WrongStatus);
        p.Status = "submitted"; p.SubmittedAt = DateTimeOffset.UtcNow; p.Events.Add(("submitted", by, null, null)); Audits.Add(audit);
        return Task.FromResult(PlanWrite.Ok);
    }

    public Task<PlanWrite> DecideAsync(Guid planId, bool approve, Guid by, string? reason, string? detailsJson, IReadOnlyList<PlanDayRow>? replacement, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Plans.TryGetValue(planId, out var p)) return Task.FromResult(PlanWrite.NotFound);
        if (p.Status != "submitted") return Task.FromResult(PlanWrite.WrongStatus);
        if (replacement is not null) { p.Days = replacement.ToList(); p.Events.Add(("edited", by, null, detailsJson)); }
        p.Status = approve ? "approved" : "rejected"; p.DecidedBy = by; p.DecidedAt = DateTimeOffset.UtcNow; p.RejectReason = reason;
        p.Events.Add((p.Status, by, reason, null)); Audits.Add(audit);
        return Task.FromResult(PlanWrite.Ok);
    }

    public Task<PlanPerson?> PersonAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(People.GetValueOrDefault(userId));
    public Task<bool> IsBelowAsync(Guid userId, Guid managerId, CancellationToken ct = default)
    {
        for (var at = People.GetValueOrDefault(userId)?.ManagerId; at is { } id; at = People.GetValueOrDefault(id)?.ManagerId)
            if (id == managerId) return Task.FromResult(true);
        return Task.FromResult(false);
    }
    public Task<IReadOnlyList<BusySlot>> JoinedSlotsAsync(Guid userId, DateOnly weekStart, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<BusySlot>>(Joined.GetValueOrDefault(userId, []).Where(s => s.Day >= weekStart && s.Day <= weekStart.AddDays(6)).ToList());
    public Task<bool> BusyAsync(Guid userId, DateOnly day, string time, Guid? exceptItem, CancellationToken ct = default) =>
        Task.FromResult(Joined.GetValueOrDefault(userId, []).Contains(new BusySlot(day, time)));

    public Task<(Guid? UserId, string Locale)?> GetRepRecipientAsync(Guid repId, CancellationToken ct = default) => Task.FromResult<(Guid? UserId, string Locale)?>((repId, "en"));
}

public sealed class RecordingPlanEvents : IPlanEvents
{
    public List<(Guid Plan, bool Approved, bool Changed)> Sent { get; } = [];
    public bool Throw { get; set; }
    public Task DecidedAsync(PlanView plan, bool approved, bool withChanges, CancellationToken ct = default)
    {
        if (Throw) throw new InvalidOperationException("push down");
        Sent.Add((plan.Id, approved, withChanges));
        return Task.CompletedTask;
    }
}
