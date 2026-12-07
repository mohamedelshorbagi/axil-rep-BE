using AxilRep.Application.Admin;
using AxilRep.Tests.Support;
using AxilRep.Application.FieldWork;
using AxilRep.Application.Notifications;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.FieldWork;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Sms;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

public class FieldWorkTests
{
    private sealed class NoSms : ISmsSender
    {
        public string ProviderName => "none";
        public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default) => Task.FromResult(new SmsSendResult(true, "m", null));
    }

    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);
    private readonly FakeNotificationStore _notes = new();

    private FieldWorkService Svc()
    {
        var sms = new SmsService(new NoSms(), new InMemorySmsMessageStore(), new SmsOptions(), _clock);
        return new FieldWorkService(new EfFieldWorkStore(NewDb()), new NotificationService(_notes, new FakePushSender(), sms, _clock), _clock);
    }

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }
    private static async Task<Guid> UserAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'U {Tag()}', '{id:N}@t.com', true)");
        return id;
    }
    private static async Task<Guid> AreaAsync()
    {
        var a = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{a}', 'F{Tag()}', 'A', 'أ')");
        return a;
    }
    private static async Task<Guid> DoctorFor(Guid rep)
    {
        var d = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name) VALUES ('{d}', 'Dr {Tag()}')");
        await ExecAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{d}', '{rep}')");
        return d;
    }
    private static async Task<Guid> ProductAsync()
    {
        var line = Guid.NewGuid(); var p = Guid.NewGuid();
        await ExecAsync($"INSERT INTO product_line (id, code, name_en, name_ar) VALUES ('{line}', 'L{Tag()}', 'L', 'ل')");
        await ExecAsync($"INSERT INTO product (id, code, line_id, name_en, name_ar, pharmacy_price, public_price) VALUES ('{p}', 'P{Tag()}', '{line}', 'P', 'ص', 10, 12)");
        return p;
    }
    private static async Task<Guid> DoctorVisitAsync(Guid rep, Guid doctor)
    {
        var v = Guid.NewGuid();
        await ExecAsync($"INSERT INTO visit (id, rep_id, doctor_id, client_visit_id, latitude, longitude, within_zone, status) VALUES ('{v}', '{rep}', '{doctor}', '{Guid.NewGuid()}', 30, 31, true, 'checked_in')");
        return v;
    }
    private static FieldCaller Rep(Guid id) => new(id, true, false, false, []);
    private static FieldCaller Mgr(Guid id, params string[] scopes) => new(id, false, true, true, scopes);

    [PgFact]
    public async Task A_rep_raises_a_request_once_and_a_manager_in_the_area_answers_it_for_good()
    {
        var rep = await UserAsync(); var mgr = await UserAsync(); var area = await AreaAsync(); var doc = await DoctorFor(rep);
        await ExecAsync($"INSERT INTO rep_area (rep_id, area_id) VALUES ('{rep}', '{area}')");
        var cid = Guid.NewGuid();
        var r = (await Svc().RaiseAsync(new(doc, null, " Brochure ", "need more", cid), Rep(rep), null)).Value!;
        Assert.Equal(("Brochure", "open"), (r.Kind, r.Status));
        Assert.Equal(r.Id, (await Svc().RaiseAsync(new(doc, null, "Brochure", "need more", cid), Rep(rep), null)).Value!.Id);
        Assert.Equal(AdminError.NotFound, (await Svc().RaiseAsync(new(Guid.NewGuid(), null, "x", null, null), Rep(rep), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().RaiseAsync(new(doc, null, " ", null, null), Rep(rep), null)).Error);
        Assert.Equal(AdminError.Forbidden, (await Svc().RaiseAsync(new(doc, null, "x", null, null), Mgr(mgr), null)).Error);

        Assert.Equal(AdminError.NotFound, (await Svc().ResolveAsync(r.Id, new(true, null), Mgr(mgr, $"area:{Guid.NewGuid()}"), null)).Error);   // another area
        Assert.Equal(AdminError.Invalid, (await Svc().ResolveAsync(r.Id, new(false, " "), Mgr(mgr, $"area:{area}"), null)).Error);          // decline needs a reason
        Assert.Equal(AdminError.Forbidden, (await Svc().ResolveAsync(r.Id, new(true, null), Rep(rep), null)).Error);
        var done = (await Svc().ResolveAsync(r.Id, new(true, "sent"), Mgr(mgr, $"area:{area}"), null)).Value!;
        Assert.Equal(("resolved", mgr), (done.Status, done.ResolvedBy));
        Assert.Equal(AdminError.Conflict, (await Svc().ResolveAsync(r.Id, new(false, "no"), Mgr(mgr, "global"), null)).Error);
        Assert.Single(_notes.Notifications, n => n.UserId == rep && n.EventType == "request.answered");

        Assert.Single((await Svc().ListRequestsAsync(new(null, null, 0, 20), Rep(rep), default)).Value!.Items, i => i.Id == r.Id);
        Assert.DoesNotContain((await Svc().ListRequestsAsync(new(null, null, 0, 100), Mgr(mgr, $"area:{Guid.NewGuid()}"), default)).Value!.Items, i => i.Id == r.Id);
        Assert.Contains((await Svc().ListRequestsAsync(new("resolved", null, 0, 100), Mgr(mgr, $"area:{area}"), default)).Value!.Items, i => i.Id == r.Id);
    }

    [PgFact]
    public async Task Reminders_are_private_idempotent_and_notified_once_when_due()
    {
        var rep = await UserAsync(); var other = await UserAsync(); var doc = await DoctorFor(rep);
        var cid = Guid.NewGuid();
        var at = _clock.GetUtcNow().AddHours(1);
        var rem = (await Svc().AddReminderAsync(new(" call back ", at, doc, null, cid), Rep(rep), default)).Value!;
        Assert.Equal("call back", rem.Text);
        Assert.Equal(rem.Id, (await Svc().AddReminderAsync(new("call back", at, doc, null, cid), Rep(rep), default)).Value!.Id);
        Assert.Equal(AdminError.Invalid, (await Svc().AddReminderAsync(new(" ", at, null, null, null), Rep(rep), default)).Error);
        Assert.Equal(AdminError.NotFound, (await Svc().AddReminderAsync(new("x", at, Guid.NewGuid(), null, null), Rep(rep), default)).Error);
        Assert.Empty((await Svc().RemindersAsync(null, null, false, Rep(other), default)).Value!);
        Assert.Equal(AdminError.NotFound, (await Svc().CompleteReminderAsync(rem.Id, Rep(other), default)).Error);

        await Svc().NotifyDueAsync(null, default);
        Assert.DoesNotContain(_notes.Notifications, n => n.UserId == rep && n.EventType == "reminder.due");   // not due yet
        _clock.Advance(TimeSpan.FromHours(2));
        var run = (await Svc().NotifyDueAsync(null, default)).Value!;
        Assert.True(run.Notified >= 1);
        await Svc().NotifyDueAsync(null, default);
        Assert.Single(_notes.Notifications, n => n.UserId == rep && n.EventType == "reminder.due");   // once only

        Assert.True((await Svc().CompleteReminderAsync(rem.Id, Rep(rep), default)).Succeeded);
        Assert.Empty((await Svc().RemindersAsync(null, null, false, Rep(rep), default)).Value!);
        Assert.Single((await Svc().RemindersAsync(null, null, true, Rep(rep), default)).Value!);
        Assert.True((await Svc().DeleteReminderAsync(rem.Id, Rep(rep), default)).Succeeded);
    }

    [PgFact]
    public async Task A_joint_visit_is_asked_of_another_manager_answered_once_and_finished_after_acceptance()
    {
        var rep = await UserAsync(); var mgr = await UserAsync(); var visit = await DoctorVisitAsync(rep, await DoctorFor(rep));
        Assert.Equal(AdminError.Invalid, (await Svc().RequestJointAsync(new(mgr, null, null, null), Rep(rep), null)).Error);   // names neither
        Assert.Equal(AdminError.Invalid, (await Svc().RequestJointAsync(new(rep, null, visit, null), Rep(rep), null)).Error);  // asks themselves
        Assert.Equal(AdminError.NotFound, (await Svc().RequestJointAsync(new(Guid.NewGuid(), null, visit, null), Rep(rep), null)).Error);
        Assert.Equal(AdminError.NotFound, (await Svc().RequestJointAsync(new(mgr, null, Guid.NewGuid(), null), Rep(rep), null)).Error);
        var j = (await Svc().RequestJointAsync(new(mgr, null, visit, "please join"), Rep(rep), null)).Value!;
        Assert.Equal("requested", j.Status);
        Assert.Equal(AdminError.Conflict, (await Svc().RequestJointAsync(new(mgr, null, visit, null), Rep(rep), null)).Error);   // already asked
        Assert.Single(_notes.Notifications, n => n.UserId == mgr && n.EventType == "joint_visit.requested");

        Assert.Equal(AdminError.Conflict, (await Svc().FinishJointAsync(j.Id, Mgr(mgr), null)).Error);   // not accepted yet
        Assert.Equal(AdminError.NotFound, (await Svc().DecideJointAsync(j.Id, new(true), Mgr(await UserAsync()), null)).Error);   // someone else's
        Assert.Equal(AdminError.Forbidden, (await Svc().DecideJointAsync(j.Id, new(true), Rep(rep), null)).Error);
        Assert.Equal("accepted", (await Svc().DecideJointAsync(j.Id, new(true), Mgr(mgr), null)).Value!.Status);
        Assert.Equal(AdminError.Conflict, (await Svc().DecideJointAsync(j.Id, new(false), Mgr(mgr), null)).Error);   // answered once
        Assert.Equal("done", (await Svc().FinishJointAsync(j.Id, Mgr(mgr), null)).Value!.Status);
        Assert.Single((await Svc().ListJointAsync("done", true, Mgr(mgr), default)).Value!);
        Assert.Single((await Svc().ListJointAsync(null, false, Rep(rep), default)).Value!);
        Assert.Equal(AdminError.Forbidden, (await Svc().ListJointAsync(null, true, Rep(rep), default)).Error);
    }

    [PgFact]
    public async Task A_visit_cannot_be_completed_until_every_presented_product_has_a_rating()
    {
        var rep = await UserAsync(); var doc = await DoctorFor(rep); var visit = await DoctorVisitAsync(rep, doc); var p1 = await ProductAsync(); var p2 = await ProductAsync();
        await ExecAsync($"INSERT INTO visit_sample (visit_id, product_id, units) VALUES ('{visit}', '{p1}', 2), ('{visit}', '{p2}', 1)");
        Assert.Equal(AdminError.Invalid, (await Svc().SetRatingsAsync(visit, new([new(p1, 6, null)]), Rep(rep), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().SetRatingsAsync(visit, new([new(p1, 3, null), new(p1, 4, null)]), Rep(rep), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().SetRatingsAsync(visit, new([new(Guid.NewGuid(), 3, null)]), Rep(rep), null)).Error);
        Assert.Equal(AdminError.NotFound, (await Svc().SetRatingsAsync(visit, new([new(p1, 3, null)]), Rep(await UserAsync()), null)).Error);

        var s1 = (await Svc().SetRatingsAsync(visit, new([new(p1, 4, " good ")]), Rep(rep), null)).Value!;
        Assert.False(s1.Complete); Assert.Equal([p2], s1.MissingProductIds);
        Assert.False((await Svc().CheckCompletableAsync(visit)).Complete);
        var s2 = (await Svc().SetRatingsAsync(visit, new([new(p1, 5, null), new(p2, 2, null)]), Rep(rep), null)).Value!;   // a rating can be changed
        Assert.True(s2.Complete); Assert.Equal([5, 2], s2.Ratings.OrderBy(r => r.Code).Select(r => r.Rating).OrderByDescending(x => x));
        Assert.True((await Svc().RatingStatusAsync(visit, Rep(rep), default)).Value!.Complete);

        await ExecAsync($"UPDATE visit SET status = 'completed', completed_at = now() WHERE id = '{visit}'");
        Assert.Equal(AdminError.Conflict, (await Svc().SetRatingsAsync(visit, new([new(p1, 1, null)]), Rep(rep), null)).Error);   // locked
    }
}
