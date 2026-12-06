using AxilRep.Application.Admin;
using AxilRep.Application.Plans;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class PlanServiceTests
{
    private static readonly DateOnly Week = new(2026, 12, 6);            // a Sunday
    private readonly InMemoryPlanStore _store = new();
    private readonly RecordingPlanEvents _events = new();
    private readonly FakeConfigStore _config = new();
    private readonly Guid _rep = Guid.NewGuid(), _manager = Guid.NewGuid(), _area = Guid.NewGuid();
    private readonly PlanDoctor _a, _b, _classA;
    private readonly PlanPharmacy _pharmacy = new(Guid.NewGuid(), "PH-1", "Al Nour");

    public PlanServiceTests()
    {
        _a = new(Guid.NewGuid(), "Dr A", "B", [7, 1, 2], "10:00", "14:00");
        _b = new(Guid.NewGuid(), "Dr B", null, null, null, null);
        _classA = new(Guid.NewGuid(), "Dr Star", "A", null, null, null);
        _store.Doctors[_rep] = [_a, _b, _classA];
        _store.Pharmacies[_rep] = [_pharmacy];
        _store.RepAreas[_rep] = [_area];
        _store.RepNames[_rep] = "Karim";
    }

    private PlanService Svc() => new(_store, _events, _config);
    private PlanCaller Rep() => new(_rep, true, false, ["global"]);
    private PlanCaller Manager(params string[] scopes) => new(_manager, false, true, scopes.Length == 0 ? ["global"] : scopes);

    private static PlanDayInput Day(int offset, params PlanItemInput[] items) => new(Week.AddDays(offset), "field", null, items);
    private static PlanItemInput Visit(string time, PlanDoctor d, string? reason = null) => new(time, d.Id, null, reason);

    private async Task<PlanView> Sent(params PlanDayInput[] days)
    {
        var s = Svc();
        var saved = await s.SaveMineAsync(Week, new PlanContent(days), Rep(), null);
        Assert.True(saved.Succeeded, saved.Message);
        var sub = await s.SubmitMineAsync(Week, Rep(), null);
        Assert.True(sub.Succeeded, sub.Message);
        return sub.Value!;
    }

    [Fact]
    public async Task A_rep_saves_a_plan_with_stats_and_the_visits_in_time_order()
    {
        var r = await Svc().SaveMineAsync(Week, new PlanContent([Day(0, Visit("12:00", _b), Visit("10:30", _a), new PlanItemInput("11:00", null, _pharmacy.Id, null), Visit("09:00", _classA))]), Rep(), "1.2.3.4");
        Assert.True(r.Succeeded, r.Message);
        var p = r.Value!;
        Assert.Equal("draft", p.Status);
        Assert.Equal(["09:00", "10:30", "11:00", "12:00"], p.Days[0].Items.Select(i => i.Time));
        Assert.Equal(new PlanStats(4, 3, 1, 0, 1, 1), p.Stats);
        Assert.Equal("plan.save", Assert.Single(_store.Audits).Action);
    }

    [Fact]
    public async Task Saving_again_replaces_the_content()
    {
        await Svc().SaveMineAsync(Week, new PlanContent([Day(0, Visit("10:00", _a), Visit("11:00", _b))]), Rep(), null);
        var r = await Svc().SaveMineAsync(Week, new PlanContent([Day(1, Visit("10:00", _b))]), Rep(), null);
        Assert.Single(r.Value!.Days);
        Assert.Single(r.Value.Days[0].Items);
        Assert.Single(_store.Plans);
    }

    [Theory]
    [InlineData(1)]   // a Monday is not the start of the week
    public async Task A_plan_starts_on_the_companys_first_day_of_the_week(int shift)
    {
        var r = await Svc().SaveMineAsync(Week.AddDays(shift), new PlanContent([]), Rep(), null);
        Assert.Equal(AdminError.Invalid, r.Error);
        _config.Settings["planning.week_start_day"] = "1";
        Assert.True((await Svc().SaveMineAsync(Week.AddDays(shift), new PlanContent([]), Rep(), null)).Succeeded);
    }

    [Fact]
    public async Task Only_assigned_doctors_and_linked_pharmacies_can_be_planned()
    {
        var stranger = new PlanItemInput("10:00", Guid.NewGuid(), null, null);
        Assert.Contains("not assigned", (await Svc().SaveMineAsync(Week, new PlanContent([Day(0, stranger)]), Rep(), null)).Message);
        var otherPharmacy = new PlanItemInput("10:00", null, Guid.NewGuid(), null);
        Assert.Contains("not linked", (await Svc().SaveMineAsync(Week, new PlanContent([Day(0, otherPharmacy)]), Rep(), null)).Message);
        Assert.Empty(_store.Plans);
    }

    [Fact]
    public async Task The_content_is_checked()
    {
        async Task<string?> Bad(params PlanDayInput[] days) => (await Svc().SaveMineAsync(Week, new PlanContent(days), Rep(), null)).Message;
        Assert.Contains("outside the plan's week", await Bad(Day(7, Visit("10:00", _b))));
        Assert.Contains("appears twice", await Bad(Day(0), Day(0)));
        Assert.Contains("Unknown day type", await Bad(new PlanDayInput(Week, "picnic", null, [])));
        Assert.Contains("takes no visits", await Bad(new PlanDayInput(Week, "leave", null, [Visit("10:00", _b)])));
        Assert.Contains("HH:mm", await Bad(Day(0, Visit("10am", _b))));
        Assert.Contains("doctor or to a pharmacy", await Bad(Day(0, new PlanItemInput("10:00", null, null, null))));
        Assert.Contains("doctor or to a pharmacy", await Bad(Day(0, new PlanItemInput("10:00", _b.Id, _pharmacy.Id, null))));
        Assert.Contains("planned twice", await Bad(Day(0, Visit("10:00", _b), Visit("11:00", _b))));
        Assert.Contains("limited", await Bad(new PlanDayInput(Week, "field", new string('x', 201), [])));
        Assert.Contains("at most seven", await Bad(Enumerable.Range(0, 8).Select(i => Day(i)).ToArray()));
        Assert.Empty(_store.Plans);
    }

    [Fact]
    public async Task A_visit_outside_the_doctors_usual_hours_needs_a_reason_and_is_flagged()
    {
        // Dr A takes visits Sunday, Monday and Tuesday between 10:00 and 14:00
        Assert.Contains("reason", (await Svc().SaveMineAsync(Week, new PlanContent([Day(0, Visit("16:00", _a))]), Rep(), null)).Message);
        Assert.Contains("reason", (await Svc().SaveMineAsync(Week, new PlanContent([Day(3, Visit("11:00", _a))]), Rep(), null)).Message);   // Wednesday is not a day Dr A takes visits
        var ok = await Svc().SaveMineAsync(Week, new PlanContent([Day(0, Visit("11:00", _a)), Day(1, Visit("16:00", _a, "Doctor asked for the evening")), Day(3, Visit("11:00", _a, "Clinic moved"))]), Rep(), null);
        Assert.True(ok.Succeeded, ok.Message);
        Assert.Equal([false, true, true], ok.Value!.Days.Select(d => d.Items[0].OutsideHours));
        Assert.Equal(2, ok.Value.Stats.OutsideHours);
    }

    [Fact]
    public void Outside_hours_rule()
    {
        var sunday = new DateOnly(2026, 12, 6);
        Assert.False(PlanService.IsOutside(_b, sunday, new TimeOnly(3, 0)));                       // no window, no days: any time
        Assert.False(PlanService.IsOutside(_a, sunday, new TimeOnly(10, 0)));                      // the edges are inside
        Assert.False(PlanService.IsOutside(_a, sunday, new TimeOnly(14, 0)));
        Assert.True(PlanService.IsOutside(_a, sunday, new TimeOnly(14, 1)));
        Assert.True(PlanService.IsOutside(_a, sunday.AddDays(3), new TimeOnly(11, 0)));            // Wednesday
    }

    [Fact]
    public async Task A_reason_given_for_a_visit_inside_the_hours_is_not_kept()
    {
        var r = await Svc().SaveMineAsync(Week, new PlanContent([Day(0, Visit("11:00", _a, "not needed"))]), Rep(), null);
        Assert.Null(r.Value!.Days[0].Items[0].OutsideReason);
    }

    [Fact]
    public async Task Sending_needs_a_visit_and_happens_once()
    {
        Assert.Equal(AdminError.NotFound, (await Svc().SubmitMineAsync(Week, Rep(), null)).Error);
        await Svc().SaveMineAsync(Week, new PlanContent([Day(0)]), Rep(), null);
        Assert.Contains("at least one visit", (await Svc().SubmitMineAsync(Week, Rep(), null)).Message);
        await Svc().SaveMineAsync(Week, new PlanContent([Day(0, Visit("10:00", _b))]), Rep(), null);
        var sent = await Svc().SubmitMineAsync(Week, Rep(), null);
        Assert.Equal("submitted", sent.Value!.Status);
        Assert.Equal(AdminError.Conflict, (await Svc().SubmitMineAsync(Week, Rep(), null)).Error);
        Assert.Equal(AdminError.Conflict, (await Svc().SaveMineAsync(Week, new PlanContent([]), Rep(), null)).Error);   // locked while waiting
    }

    [Fact]
    public async Task A_manager_approves_and_the_plan_is_locked()
    {
        var p = await Sent(Day(0, Visit("10:00", _b)));
        var r = await Svc().ApproveAsync(p.Id, new ApproveRequest(null), Manager(), null);
        Assert.Equal("approved", r.Value!.Status);
        Assert.Equal(_manager, r.Value.DecidedBy);
        Assert.Equal([(p.Id, true, false)], _events.Sent);
        Assert.Equal(AdminError.Conflict, (await Svc().SaveMineAsync(Week, new PlanContent([]), Rep(), null)).Error);
        Assert.Equal(AdminError.Conflict, (await Svc().ApproveAsync(p.Id, new ApproveRequest(null), Manager(), null)).Error);
        Assert.Equal(AdminError.Conflict, (await Svc().RejectAsync(p.Id, new RejectRequest("long enough reason"), Manager(), null)).Error);
    }

    [Fact]
    public async Task Approving_with_changes_records_what_changed_and_tells_the_rep()
    {
        var p = await Sent(Day(0, Visit("10:00", _b), Visit("11:00", _classA)), Day(1, Visit("10:00", _b)));
        var changes = new PlanContent([Day(0, Visit("10:30", _b), new PlanItemInput("12:00", null, _pharmacy.Id, null)), Day(1, Visit("10:00", _b))]);   // moved one, dropped one, added one
        var r = await Svc().ApproveAsync(p.Id, new ApproveRequest(changes), Manager(), null);
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(["10:30", "12:00"], r.Value!.Days[0].Items.Select(i => i.Time));
        var edited = _store.Plans[p.Id].Events.Single(e => e.Event == "edited");
        Assert.Contains("\"added\":1", edited.Details); Assert.Contains("\"removed\":1", edited.Details); Assert.Contains("\"moved\":1", edited.Details);
        Assert.Equal([(p.Id, true, true)], _events.Sent);
    }

    [Fact]
    public async Task Approving_with_the_same_content_is_a_plain_approval()
    {
        var p = await Sent(Day(0, Visit("10:00", _b)));
        var r = await Svc().ApproveAsync(p.Id, new ApproveRequest(new PlanContent([Day(0, Visit("10:00", _b))])), Manager(), null);
        Assert.True(r.Succeeded);
        Assert.DoesNotContain(_store.Plans[p.Id].Events, e => e.Event == "edited");
        Assert.False(_events.Sent.Single().Changed);
    }

    [Fact]
    public async Task Changes_that_break_the_rules_stop_the_approval()
    {
        var p = await Sent(Day(0, Visit("10:00", _b)));
        var r = await Svc().ApproveAsync(p.Id, new ApproveRequest(new PlanContent([Day(0, new PlanItemInput("10:00", Guid.NewGuid(), null, null))])), Manager(), null);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Equal("submitted", _store.Plans[p.Id].Status);
    }

    [Fact]
    public async Task Sending_back_needs_a_written_reason_of_the_configured_length()
    {
        var p = await Sent(Day(0, Visit("10:00", _b)));
        Assert.Equal(AdminError.Invalid, (await Svc().RejectAsync(p.Id, new RejectRequest("too short"), Manager(), null)).Error);       // 9 characters
        Assert.Equal(AdminError.Invalid, (await Svc().RejectAsync(p.Id, new RejectRequest("   "), Manager(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().RejectAsync(p.Id, new RejectRequest(new string('x', 501)), Manager(), null)).Error);
        _config.Settings["validation.rejection_reason_min_chars"] = "20";
        Assert.Equal(AdminError.Invalid, (await Svc().RejectAsync(p.Id, new RejectRequest("ten chars!!"), Manager(), null)).Error);
        _config.Settings["validation.rejection_reason_min_chars"] = "10";
        var r = await Svc().RejectAsync(p.Id, new RejectRequest("  Too few class A visits  "), Manager(), null);
        Assert.Equal("rejected", r.Value!.Status);
        Assert.Equal("Too few class A visits", r.Value.RejectReason);
        Assert.Equal([(p.Id, false, false)], _events.Sent);
    }

    [Fact]
    public async Task A_rejected_plan_is_edited_and_sent_again()
    {
        var p = await Sent(Day(0, Visit("10:00", _b)));
        await Svc().RejectAsync(p.Id, new RejectRequest("Add more doctors please"), Manager(), null);
        var saved = await Svc().SaveMineAsync(Week, new PlanContent([Day(0, Visit("10:00", _b), Visit("11:00", _classA))]), Rep(), null);
        Assert.Equal("draft", saved.Value!.Status);
        Assert.Null(saved.Value.RejectReason);
        Assert.Contains(_store.Plans[p.Id].Events, e => e.Event == "reopened");
        var again = await Svc().SubmitMineAsync(Week, Rep(), null);
        Assert.Equal("submitted", again.Value!.Status);
        Assert.Equal(["submitted", "rejected", "reopened", "submitted"], _store.Plans[p.Id].Events.Select(e => e.Event));
    }

    [Fact]
    public async Task A_failing_message_does_not_undo_the_decision()
    {
        _events.Throw = true;
        var p = await Sent(Day(0, Visit("10:00", _b)));
        Assert.Equal("approved", (await Svc().ApproveAsync(p.Id, new ApproveRequest(null), Manager(), null)).Value!.Status);
    }

    [Fact]
    public async Task A_manager_only_decides_plans_of_reps_in_their_areas_and_never_their_own()
    {
        var p = await Sent(Day(0, Visit("10:00", _b)));
        var elsewhere = Manager($"area:{Guid.NewGuid()}");
        Assert.Equal(AdminError.NotFound, (await Svc().ApproveAsync(p.Id, new ApproveRequest(null), elsewhere, null)).Error);
        Assert.Equal(AdminError.NotFound, (await Svc().GetAsync(p.Id, elsewhere, default)).Error);
        Assert.Equal(AdminError.NotFound, (await Svc().OptionsAsync(p.Id, elsewhere, default)).Error);
        Assert.Equal("approved", (await Svc().ApproveAsync(p.Id, new ApproveRequest(null), Manager($"area:{_area}"), null)).Value!.Status);

        var both = new PlanCaller(_rep, true, true, ["global"]);
        var q = await Sent2();
        Assert.Equal(AdminError.Forbidden, (await Svc().ApproveAsync(q, new ApproveRequest(null), both, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await Svc().ApproveAsync(q, new ApproveRequest(null), Rep(), null)).Error);

        async Task<Guid> Sent2()
        {
            var next = Week.AddDays(7);
            await Svc().SaveMineAsync(next, new PlanContent([new PlanDayInput(next, "field", null, [Visit("10:00", _b)])]), Rep(), null);
            return (await Svc().SubmitMineAsync(next, Rep(), null)).Value!.Id;
        }
    }

    [Fact]
    public async Task A_rep_without_a_territory_is_seen_only_by_global_managers()
    {
        _store.RepAreas.Clear();
        var p = await Sent(Day(0, Visit("10:00", _b)));
        Assert.Equal(AdminError.NotFound, (await Svc().GetAsync(p.Id, Manager($"area:{_area}"), default)).Error);
        Assert.True((await Svc().GetAsync(p.Id, Manager(), default)).Succeeded);
    }

    [Fact]
    public async Task Lists_show_a_rep_their_own_and_a_manager_their_areas_with_submitted_plans_first()
    {
        var p = await Sent(Day(0, Visit("10:00", _b)));
        var other = Guid.NewGuid();
        _store.Plans[Guid.NewGuid()] = new InMemoryPlanStore.Plan { RepId = other, WeekStart = Week.AddDays(-7), Status = "approved" };
        _store.RepAreas[other] = [Guid.NewGuid()];
        var mine = await Svc().ListAsync(new PlanQuery(null, null, null, 0, 20), Rep(), default);
        Assert.Equal([p.Id], mine.Value!.Items.Select(i => i.Id));
        var scoped = await Svc().ListAsync(new PlanQuery(null, null, null, 0, 20), Manager($"area:{_area}"), default);
        Assert.Equal([p.Id], scoped.Value!.Items.Select(i => i.Id));
        var all = await Svc().ListAsync(new PlanQuery(null, null, null, 0, 20), Manager(), default);
        Assert.Equal(2, all.Value!.Total);
        Assert.Equal(p.Id, all.Value.Items[0].Id);
        Assert.Equal(AdminError.Invalid, (await Svc().ListAsync(new PlanQuery("done", null, null, 0, 20), Manager(), default)).Error);
        Assert.Equal(AdminError.Forbidden, (await Svc().ListAsync(new PlanQuery(null, null, null, 0, 20), new PlanCaller(_rep, false, false, []), default)).Error);
    }

    [Fact]
    public async Task A_rep_reads_their_own_plan_by_id_but_not_anothers()
    {
        var p = await Sent(Day(0, Visit("10:00", _b)));
        Assert.True((await Svc().GetAsync(p.Id, Rep(), default)).Succeeded);
        Assert.Equal(AdminError.NotFound, (await Svc().GetAsync(p.Id, new PlanCaller(Guid.NewGuid(), true, false, ["global"]), default)).Error);
        Assert.Equal(AdminError.NotFound, (await Svc().MineAsync(Week.AddDays(14), Rep(), default)).Error);
        Assert.Equal(AdminError.Forbidden, (await Svc().MineAsync(Week, Manager(), default)).Error);
    }

    [Fact]
    public async Task Options_list_the_reps_doctors_pharmacies_and_day_types()
    {
        var mine = await Svc().MyOptionsAsync(Rep(), default);
        Assert.Equal(3, mine.Value!.Doctors.Count);
        Assert.Single(mine.Value.Pharmacies);
        Assert.Equal(3, mine.Value.DayTypes.Count);
        var p = await Sent(Day(0, Visit("10:00", _b)));
        Assert.Equal(3, (await Svc().OptionsAsync(p.Id, Manager(), default)).Value!.Doctors.Count);
        Assert.Equal(AdminError.Forbidden, (await Svc().MyOptionsAsync(Manager(), default)).Error);
    }

    [Fact]
    public void The_diff_counts_added_removed_moved_and_day_type_changes()
    {
        var item = (PlanDoctor d, string t) => new PlanItemView(Guid.NewGuid(), Week, t, d.Id, null, d.Name, null, false, null);
        var before = new PlanView(Guid.NewGuid(), _rep, "R", Week, "submitted", null, null, null, null,
            [new PlanDayView(Week, "field", null, [item(_a, "10:00"), item(_b, "11:00")]), new PlanDayView(Week.AddDays(1), "field", null, [])], new PlanStats(0, 0, 0, 0, 0, 0), []);
        var after = new List<PlanDayRow>
        {
            new(Week, "field", null, [new PlanItemRow("10:15", _a.Id, null, false, null), new PlanItemRow("12:00", _classA.Id, null, false, null)]),
            new(Week.AddDays(1), "office", null, [])
        };
        Assert.Equal(new PlanService.PlanDiff(1, 1, 1, 1), PlanService.Diff(before, after));
        Assert.Equal(0, PlanService.Diff(before, before.Days.Select(d => new PlanDayRow(d.Day, d.DayType, null, d.Items.Select(i => new PlanItemRow(i.Time, i.DoctorId, null, false, null)).ToList())).ToList()).Total);
    }
}
