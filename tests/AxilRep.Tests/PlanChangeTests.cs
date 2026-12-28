using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

/// <summary>Moving and cancelling a planned visit, against in-memory stores.</summary>
public class PlanChangeTests
{
    private static readonly DateOnly Week = new(2026, 12, 6);
    private readonly InMemoryPlanStore _plans = new();
    private readonly FakeJoinStore _joins = new();
    private readonly FakeChangeStore _changes;
    private readonly RecordingChangeEvents _events = new();
    private readonly Guid _rep = Guid.NewGuid(), _dm = Guid.NewGuid(), _item = Guid.NewGuid();

    public PlanChangeTests()
    {
        _plans.People[_rep] = new(_rep, "Rep", "en", _dm, false, false);
        _joins.Visits[_item] = new(_item, Guid.NewGuid(), _rep, "Rep", "approved", Week, "10:00", Guid.NewGuid(), null, "Dr A", false, null, null, [new(_dm, "District")]);
        _changes = new(_joins);
    }

    private PlanChangeService Svc() => new(_joins, _changes, _plans, _events);
    private static PlanCaller Caller(Guid id) => new(id, true, false, []);

    [Fact]
    public async Task Moving_keeps_the_people_on_the_visit_and_tells_them()
    {
        var r = await Svc().MoveAsync(_item, new(Week.AddDays(1), "11:00", "clinic closed"), Caller(_rep), null);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal((Week.AddDays(1), "11:00", 2), (r.Value!.Day, r.Value.Time, r.Value.VisitType));
        Assert.Equal((false, "clinic closed"), Assert.Single(_events.Sent));
    }

    [Fact]
    public async Task Cancelling_marks_the_visit_and_tells_the_people()
    {
        var r = await Svc().CancelAsync(_item, new("sick"), Caller(_rep), null);
        Assert.True(r.Value!.Cancelled);
        Assert.Equal((true, "sick"), Assert.Single(_events.Sent));
        Assert.Equal(AdminError.Conflict, (await Svc().CancelAsync(_item, new("again"), Caller(_rep), null)).Error);
    }

    [Fact]
    public async Task A_reason_is_needed_and_only_the_owner_changes_a_sent_plan()
    {
        Assert.Equal(AdminError.Invalid, (await Svc().CancelAsync(_item, new(" "), Caller(_rep), null)).Error);
        Assert.Equal(AdminError.NotFound, (await Svc().CancelAsync(_item, new("x"), Caller(_dm), null)).Error);
        _joins.Visits[_item] = _joins.Visits[_item] with { PlanStatus = "draft" };
        Assert.Equal(AdminError.Conflict, (await Svc().CancelAsync(_item, new("x"), Caller(_rep), null)).Error);
    }

    [Fact]
    public async Task A_move_leaves_the_week_or_clashes_with_a_participant_is_refused()
    {
        Assert.Equal(AdminError.Invalid, (await Svc().MoveAsync(_item, new(Week.AddDays(7), "10:00", "x"), Caller(_rep), null)).Error);
        _plans.Joined[_dm] = [new(Week, "12:00")];
        Assert.Equal(AdminError.Conflict, (await Svc().MoveAsync(_item, new(Week, "12:00", "x"), Caller(_rep), null)).Error);
        Assert.Empty(_events.Sent);
    }
}

internal sealed class FakeChangeStore(FakeJoinStore joins) : IPlanChangeStore
{
    public Task<PlanChangeContext> ContextAsync(Guid itemId, DateOnly newDay, CancellationToken ct = default) =>
        Task.FromResult(new PlanChangeContext(new DateOnly(2026, 12, 6), null, null, true, false));
    public Task<JoinWrite> MoveAsync(Guid itemId, Guid planId, DateOnly day, string time, bool outsideHours, string reason, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        joins.Visits[itemId] = joins.Visits[itemId] with { Day = day, Time = time };
        return Task.FromResult(JoinWrite.Done);
    }
    public Task<JoinWrite> CancelAsync(Guid itemId, Guid planId, string reason, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        joins.Visits[itemId] = joins.Visits[itemId] with { Cancelled = true };
        return Task.FromResult(JoinWrite.Done);
    }
}

internal sealed class RecordingChangeEvents : IPlanChangeEvents
{
    public List<(bool Cancelled, string Reason)> Sent { get; } = [];
    public Task ChangedAsync(PlannedVisit before, bool cancelled, DateOnly day, string time, string reason, Guid? approvedBy, CancellationToken ct = default)
    {
        Sent.Add((cancelled, reason));
        return Task.CompletedTask;
    }
}
