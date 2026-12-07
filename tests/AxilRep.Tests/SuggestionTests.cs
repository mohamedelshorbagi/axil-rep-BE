using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Suggestions;
using AxilRep.Application.Notifications;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Sms;
using AxilRep.Infrastructure.Suggestions;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

public class SuggestionTests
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

    private SuggestionService Svc()
    {
        var sms = new SmsService(new NoSms(), new InMemorySmsMessageStore(), new SmsOptions(), _clock);
        return new SuggestionService(new EfDataSuggestionStore(NewDb()), new NotificationService(_notes, new FakePushSender(), sms, _clock));
    }
    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }
    private static async Task<T> ScalarAsync<T>(string sql)
    {
        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        return (T)(await new NpgsqlCommand(sql, c).ExecuteScalarAsync())!;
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
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{a}', 'G{Tag()}', 'A', 'أ')");
        return a;
    }
    private static async Task<Guid> DoctorAsync(Guid rep, Guid area)
    {
        var d = Guid.NewGuid();
        await ExecAsync($"INSERT INTO doctor (id, full_name, area_id, phone) VALUES ('{d}', 'Dr {Tag()}', '{area}', '0100')");
        await ExecAsync($"INSERT INTO doctor_assignment (doctor_id, rep_id) VALUES ('{d}', '{rep}')");
        return d;
    }
    private static Dictionary<string, JsonElement> Ch(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
    private static SugCaller Rep(Guid id) => new(id, true, false, []);
    private static SugCaller Rev(Guid id, params string[] scopes) => new(id, false, true, scopes);

    [PgFact]
    public async Task A_rep_suggests_a_change_a_reviewer_in_the_area_approves_and_it_is_applied_once()
    {
        var rep = await UserAsync(); var rev = await UserAsync(); var area = await AreaAsync(); var doc = await DoctorAsync(rep, area);
        var cid = Guid.NewGuid();
        var s = (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"phone":"0111","patients_per_week":40}"""), " new clinic phone ", cid), Rep(rep), null)).Value!;
        Assert.Equal(("pending", "new clinic phone"), (s.Status, s.Note));
        Assert.Equal("0100", s.Changes.GetProperty("phone").GetProperty("from").GetString());
        Assert.Equal("0111", s.Changes.GetProperty("phone").GetProperty("to").GetString());
        Assert.Equal(s.Id, (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"phone":"0111","patients_per_week":40}"""), null, cid), Rep(rep), null)).Value!.Id);

        Assert.Equal(AdminError.NotFound, (await Svc().ReviewAsync(s.Id, new(true, null), Rev(rev, $"area:{Guid.NewGuid()}"), null)).Error);   // another area
        Assert.Equal(AdminError.Forbidden, (await Svc().ReviewAsync(s.Id, new(true, null), Rep(rep), null)).Error);
        var done = (await Svc().ReviewAsync(s.Id, new(true, null), Rev(rev, $"area:{area}"), null)).Value!;
        Assert.Equal(("approved", rev), (done.Status, done.ReviewedBy));
        Assert.Equal("0111", await ScalarAsync<string>($"SELECT phone FROM doctor WHERE id = '{doc}'"));
        Assert.Equal(40, await ScalarAsync<int>($"SELECT patients_per_week FROM doctor WHERE id = '{doc}'"));
        Assert.Equal(AdminError.Conflict, (await Svc().ReviewAsync(s.Id, new(false, "late"), Rev(rev, "global"), null)).Error);
        Assert.Single(_notes.Notifications, n => n.UserId == rep && n.EventType == "master_data.reviewed");
        Assert.Contains((await Svc().ListAsync(new(null, "approved", doc, 0, 20), Rev(rev, $"area:{area}"), default)).Value!.Items, i => i.Id == s.Id);
        Assert.DoesNotContain((await Svc().ListAsync(new(null, null, null, 0, 100), Rev(rev, $"area:{Guid.NewGuid()}"), default)).Value!.Items, i => i.Id == s.Id);
    }

    [PgFact]
    public async Task A_rejection_needs_a_reason_leaves_the_data_alone_and_bad_suggestions_are_refused()
    {
        var rep = await UserAsync(); var rev = await UserAsync(); var area = await AreaAsync(); var doc = await DoctorAsync(rep, area);
        var s = (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"full_name":"Dr New Name"}"""), null, null), Rep(rep), null)).Value!;
        Assert.Equal(AdminError.Invalid, (await Svc().ReviewAsync(s.Id, new(false, " "), Rev(rev, "global"), null)).Error);
        var r = (await Svc().ReviewAsync(s.Id, new(false, "not verified"), Rev(rev, "global"), null)).Value!;
        Assert.Equal(("rejected", "not verified"), (r.Status, r.RejectReason));
        Assert.NotEqual("Dr New Name", await ScalarAsync<string>($"SELECT full_name FROM doctor WHERE id = '{doc}'"));

        Assert.Equal(AdminError.Invalid, (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"area_id":"x"}"""), null, null), Rep(rep), null)).Error);       // not an allowed field
        Assert.Equal(AdminError.Invalid, (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"phone":"0100"}"""), null, null), Rep(rep), null)).Error);       // same as now
        Assert.Equal(AdminError.Invalid, (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"latitude":30.1}"""), null, null), Rep(rep), null)).Error);       // needs longitude
        Assert.Equal(AdminError.Invalid, (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"latitude":130,"longitude":31}"""), null, null), Rep(rep), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"full_name":null}"""), null, null), Rep(rep), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"specialty_id":"00000000-0000-0000-0000-000000000001"}"""), null, null), Rep(rep), null)).Error);
        Assert.Equal(AdminError.NotFound, (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"phone":"1"}"""), null, null), Rep(await UserAsync()), null)).Error);   // not their doctor
        Assert.Equal(AdminError.Forbidden, (await Svc().SuggestAsync(new("doctor", doc, Ch("""{"phone":"1"}"""), null, null), Rev(rev), null)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().SuggestAsync(new("clinic", doc, Ch("""{"phone":"1"}"""), null, null), Rep(rep), null)).Error);
    }

    [PgFact]
    public async Task A_pharmacy_change_is_applied_and_codes_come_from_one_sequence_each()
    {
        var rep = await UserAsync(); var rev = await UserAsync(); var area = await AreaAsync(); var ph = Guid.NewGuid();
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, area_id) VALUES ('{ph}', 'SP{ph:N}', 'Old {Tag()}', '{area}')");
        await ExecAsync($"INSERT INTO rep_area (rep_id, area_id) VALUES ('{rep}', '{area}')");
        var s = (await Svc().SuggestAsync(new("pharmacy", ph, Ch("""{"name":"New Pharmacy","latitude":30.05,"longitude":31.2}"""), null, null), Rep(rep), null)).Value!;
        Assert.Equal("approved", (await Svc().ReviewAsync(s.Id, new(true, null), Rev(rev, $"area:{area}"), null)).Value!.Status);
        Assert.Equal("New Pharmacy", await ScalarAsync<string>($"SELECT name FROM pharmacy WHERE id = '{ph}'"));
        Assert.Equal(30.05m, await ScalarAsync<decimal>($"SELECT latitude FROM pharmacy WHERE id = '{ph}'"));

        var c1 = (await Svc().NextCodeAsync("pharmacy", Rev(rev), default)).Value!.Code; var c2 = (await Svc().NextCodeAsync("pharmacy", Rev(rev), default)).Value!.Code;
        Assert.StartsWith("PH-", c1); Assert.NotEqual(c1, c2);
        Assert.StartsWith("DR-", (await Svc().NextCodeAsync("doctor", Rev(rev), default)).Value!.Code);
        Assert.Equal(AdminError.Forbidden, (await Svc().NextCodeAsync("doctor", Rep(rep), default)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().NextCodeAsync("x", Rev(rev), default)).Error);
    }

    [PgFact]
    public async Task An_approval_that_clashes_with_existing_data_stays_pending()
    {
        var rep = await UserAsync(); var rev = await UserAsync(); var area = await AreaAsync(); var doc = await DoctorAsync(rep, area);
        var sid = Guid.NewGuid();   // a value the service would refuse, as if the data had changed since the suggestion was made
        await ExecAsync($"INSERT INTO master_data_suggestion (id, entity_type, entity_id, changes, proposed_by) VALUES ('{sid}', 'doctor', '{doc}', '{{\"patients_per_week\":{{\"from\":null,\"to\":-5}}}}'::jsonb, '{rep}')");
        Assert.Equal(AdminError.Conflict, (await Svc().ReviewAsync(sid, new(true, null), Rev(rev, "global"), null)).Error);
        Assert.Equal("pending", (await Svc().GetAsync(sid, Rev(rev, "global"), default)).Value!.Status);
    }
}
