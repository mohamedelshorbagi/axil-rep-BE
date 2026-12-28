using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

/// <summary>Joining visits and the manager's own plan, against in-memory stores (the SQL is covered by EfJoinTests).</summary>
public class JoinServiceTests
{
    private static readonly DateOnly Week = new(2026, 12, 6);
    private readonly InMemoryPlanStore _plans = new();
    private readonly FakeJoinStore _joins = new();
    private readonly RecordingJoinEvents _events = new();
    private readonly Guid _rep = Guid.NewGuid(), _dm = Guid.NewGuid(), _am = Guid.NewGuid(), _otherDm = Guid.NewGuid(), _item = Guid.NewGuid();

    public JoinServiceTests()
    {
        Person(_am, "Area", null, true);
        Person(_dm, "District", _am, true);
        Person(_otherDm, "Other district", null, true);
        Person(_rep, "Rep", _dm, false);
        _joins.Visits[_item] = new(_item, Guid.NewGuid(), _rep, "Rep", "approved", Week, "10:00", Guid.NewGuid(), null, "Dr A", false, null, null, []);
    }

    private void Person(Guid id, string name, Guid? manager, bool fieldManager) => _plans.People[id] = new(id, name, "en", manager, fieldManager, false);
    private JoinService Svc() => new(_joins, _plans, _events);
    private static PlanCaller Caller(Guid id) => new(id, true, true, ["global"]);
    private async Task<int> Type() => (await _joins.ItemAsync(_item))!.VisitType;

    [Fact]
    public async Task A_visit_goes_from_single_to_double_to_triple_and_back()
    {
        Assert.Equal(1, await Type());
        Assert.Equal(2, (await Svc().JoinAsync(_item, Caller(_dm), null)).Value!.VisitType);
        Assert.Equal(3, (await Svc().JoinAsync(_item, Caller(_am), null)).Value!.VisitType);
        Assert.Equal(2, (await Svc().LeaveAsync(_item, Caller(_dm), null)).Value!.VisitType);
        Assert.Equal(1, (await Svc().LeaveAsync(_item, Caller(_am), null)).Value!.VisitType);
        Assert.Equal(new[] { _dm, _am }, _events.Joined);
    }

    [Fact]
    public async Task An_area_manager_joins_a_reps_single_visit_directly()
    {
        var r = await Svc().JoinAsync(_item, Caller(_am), null);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(2, r.Value!.VisitType);
    }

    [Fact]
    public async Task Nobody_joins_outside_their_tree_twice_or_without_being_a_manager()
    {
        Assert.Equal(AdminError.NotFound, (await Svc().JoinAsync(_item, Caller(_otherDm), null)).Error);
        Assert.Equal(AdminError.Forbidden, (await Svc().JoinAsync(_item, Caller(_rep), null)).Error);
        await Svc().JoinAsync(_item, Caller(_dm), null);
        Assert.Equal(AdminError.Conflict, (await Svc().JoinAsync(_item, Caller(_dm), null)).Error);
        Assert.Equal(AdminError.NotFound, (await Svc().LeaveAsync(_item, Caller(_otherDm), null)).Error);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("rejected")]
    public async Task Only_a_sent_or_approved_plan_is_joined(string status)
    {
        _joins.Visits[_item] = _joins.Visits[_item] with { PlanStatus = status };
        Assert.Equal(AdminError.Conflict, (await Svc().JoinAsync(_item, Caller(_dm), null)).Error);
    }

    [Fact]
    public async Task A_busy_manager_a_full_visit_and_a_completed_or_cancelled_visit_are_refused()
    {
        _plans.Joined[_dm] = [new(Week, "10:00")];
        Assert.Equal(AdminError.Conflict, (await Svc().JoinAsync(_item, Caller(_dm), null)).Error);
        _plans.Joined.Clear();
        var v = _joins.Visits[_item];
        _joins.Visits[_item] = v with { Participants = [new(Guid.NewGuid(), "x"), new(Guid.NewGuid(), "y")] };
        Assert.Equal(AdminError.Conflict, (await Svc().JoinAsync(_item, Caller(_dm), null)).Error);
        _joins.Visits[_item] = v with { VisitStatus = "completed" };
        Assert.Equal(AdminError.Conflict, (await Svc().JoinAsync(_item, Caller(_dm), null)).Error);
        _joins.Visits[_item] = v with { Cancelled = true };
        Assert.Equal(AdminError.Conflict, (await Svc().JoinAsync(_item, Caller(_dm), null)).Error);
    }

    [Fact]
    public async Task A_manager_marks_only_their_own_doctor_visit_done()
    {
        Assert.Equal(AdminError.NotFound, (await Svc().CompleteOwnAsync(_item, Caller(_dm), null)).Error);
        _joins.Visits[_item] = _joins.Visits[_item] with { OwnerId = _dm };
        var done = await Svc().CompleteOwnAsync(_item, Caller(_dm), null);
        Assert.True(done.Succeeded, done.Message);
        Assert.Equal("completed", done.Value!.VisitStatus);
    }

    // ---- the manager's own plan

    private PlanService Plans() => new(_plans, new RecordingPlanEvents(), new FakeConfigStore());

    [Fact]
    public async Task A_managers_plan_has_no_two_visits_at_one_time_and_is_decided_by_the_direct_manager()
    {
        PlanDoctor a = new(Guid.NewGuid(), "Dr A", null, null, null, null), b = new(Guid.NewGuid(), "Dr B", null, null, null, null);
        _plans.Doctors[_dm] = [a, b];
        PlanContent Content(string first, string second) => new([new(Week, "field", null, [new(first, a.Id, null, null), new(second, b.Id, null, null)])]);

        Assert.Equal(AdminError.Invalid, (await Plans().SaveMineAsync(Week, Content("10:00", "10:00"), Caller(_dm), null)).Error);
        _plans.Joined[_dm] = [new(Week, "12:00")];
        Assert.Equal(AdminError.Invalid, (await Plans().SaveMineAsync(Week, Content("10:00", "12:00"), Caller(_dm), null)).Error);
        Assert.True((await Plans().SaveMineAsync(Week, Content("10:00", "11:00"), Caller(_dm), null)).Succeeded);
        var sent = (await Plans().SubmitMineAsync(Week, Caller(_dm), null)).Value!;

        Assert.Equal(AdminError.NotFound, (await Plans().GetAsync(sent.Id, Caller(_otherDm))).Error);
        Assert.Equal(AdminError.NotFound, (await Plans().ApproveAsync(sent.Id, new(null), Caller(_otherDm), null)).Error);
        Assert.True((await Plans().ApproveAsync(sent.Id, new(null), Caller(_am), null)).Succeeded);
    }
}

internal sealed class FakeJoinStore : IJoinStore
{
    public Dictionary<Guid, PlannedVisit> Visits { get; } = [];
    public Task<PlannedVisit?> ItemAsync(Guid itemId, CancellationToken ct = default) => Task.FromResult(Visits.GetValueOrDefault(itemId));
    public Task<IReadOnlyList<PlannedVisit>> TeamAsync(Guid managerId, DateOnly weekStart, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PlannedVisit>>(Visits.Values.ToList());
    public Task<JoinWrite> JoinAsync(Guid itemId, Guid managerId, Guid ownerId, AuditRecord audit, CancellationToken ct = default)
    {
        Visits[itemId] = Visits[itemId] with { Participants = [.. Visits[itemId].Participants, new(managerId, "m")] };
        return Task.FromResult(JoinWrite.Done);
    }
    public Task<JoinWrite> LeaveAsync(Guid itemId, Guid managerId, AuditRecord audit, CancellationToken ct = default)
    {
        Visits[itemId] = Visits[itemId] with { Participants = Visits[itemId].Participants.Where(p => p.UserId != managerId).ToList() };
        return Task.FromResult(JoinWrite.Done);
    }
    public Task<JoinWrite> CompleteOwnAsync(Guid itemId, Guid ownerId, Guid doctorId, AuditRecord audit, CancellationToken ct = default)
    {
        Visits[itemId] = Visits[itemId] with { VisitStatus = "completed", VisitId = Guid.NewGuid() };
        return Task.FromResult(JoinWrite.Done);
    }
}

internal sealed class RecordingJoinEvents : IJoinEvents
{
    public List<Guid> Joined { get; } = [];
    public Task JoinedAsync(PlannedVisit visit, Guid joinerId, CancellationToken ct = default) { Joined.Add(joinerId); return Task.CompletedTask; }
}
