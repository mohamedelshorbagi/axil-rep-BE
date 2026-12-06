using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;
using AxilRep.Application.Notifications;
using AxilRep.Application.Sms;
using AxilRep.Domain.Sms;
using AxilRep.Infrastructure.Notifications;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Sms;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class InMemorySmsSwitchStore : IPharmacySmsSwitchStore
{
    public Dictionary<Guid, PharmacySmsSwitches> Pharmacies { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public bool Throws { get; set; }

    public Task<PharmacySmsSwitches?> GetAsync(Guid pharmacyId, CancellationToken ct = default)
    {
        if (Throws) throw new InvalidOperationException("down");
        return Task.FromResult(Pharmacies.TryGetValue(pharmacyId, out var s) ? s : null);
    }

    public Task<bool> SetAsync(Guid pharmacyId, PharmacySmsSwitches switches, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Pharmacies.ContainsKey(pharmacyId)) return Task.FromResult(false);
        Pharmacies[pharmacyId] = switches;
        Audits.Add(audit);
        return Task.FromResult(true);
    }
}

public class PharmacySmsSwitchTests
{
    private static readonly PharmacySmsSwitches AllOn = new(true, true, true);

    [Theory]
    [InlineData("special_discount.decided", false, true, true, false)]
    [InlineData("special_discount.decided", true, false, false, true)]
    [InlineData("offer.new", true, false, true, false)]
    [InlineData("offer.new", false, true, false, true)]
    [InlineData("points.earned", true, true, false, false)]
    [InlineData("points.earned", false, false, true, true)]
    [InlineData("password.setup", false, false, false, true)]
    [InlineData("order.delivered", false, false, false, true)]
    public void Each_switch_controls_only_its_own_events(string evt, bool sd, bool offers, bool points, bool expected) =>
        Assert.Equal(expected, SmsSwitchRules.Allows(evt, new PharmacySmsSwitches(sd, offers, points)));

    private sealed class OkSender : ISmsSender
    {
        public string ProviderName => "ok";
        public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default) => Task.FromResult(new SmsSendResult(true, "m", null));
    }

    private static (NotificationService Svc, FakeNotificationStore Notes, InMemorySmsMessageStore Sms, InMemorySmsSwitchStore Switches) Build()
    {
        var notes = new FakeNotificationStore();
        var smsStore = new InMemorySmsMessageStore();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
        var sms = new SmsService(new OkSender(), smsStore, new SmsOptions(), clock);
        var switches = new InMemorySmsSwitchStore();
        return (new NotificationService(notes, new FakePushSender(), sms, clock, switches), notes, smsStore, switches);
    }

    private static NotifyRequest Req(string evt, Guid? pharmacy) => new(Guid.NewGuid(), evt,
        new Dictionary<string, string> { ["order"] = "A-1", ["decision"] = "approved", ["link"] = "x", ["name"] = "n", ["status"] = "s" }, "en", SmsPhone: "01000000000", PharmacyId: pharmacy);

    [Fact]
    public async Task A_special_discount_sms_is_skipped_when_the_pharmacy_turned_it_off_but_the_notification_is_kept()
    {
        var (svc, notes, _, switches) = Build();
        var ph = Guid.NewGuid();
        switches.Pharmacies[ph] = AllOn with { SpecialDiscount = false };
        var r = await svc.NotifyAsync(Req("special_discount.decided", ph));
        Assert.Null(r.Sms);
        Assert.Single(notes.Notifications);
    }

    [Fact]
    public async Task The_sms_goes_out_when_the_switch_is_on_or_the_event_has_no_switch()
    {
        var (svc, _, _, switches) = Build();
        var ph = Guid.NewGuid();
        switches.Pharmacies[ph] = new PharmacySmsSwitches(false, false, false);
        Assert.NotNull((await svc.NotifyAsync(Req("password.setup", ph))).Sms);
        Assert.NotNull((await svc.NotifyAsync(Req("order.delivered", ph))).Sms);
        switches.Pharmacies[ph] = AllOn;
        Assert.NotNull((await svc.NotifyAsync(Req("special_discount.decided", ph))).Sms);
    }

    [Fact]
    public async Task When_the_switches_cannot_be_read_the_sms_is_still_sent()
    {
        var (svc, _, _, switches) = Build();
        switches.Throws = true;
        Assert.NotNull((await svc.NotifyAsync(Req("special_discount.decided", Guid.NewGuid()))).Sms);
    }

    [Fact]
    public async Task The_service_reads_saves_and_audits_a_change_but_not_a_repeat()
    {
        var store = new InMemorySmsSwitchStore();
        var svc = new PharmacySmsSwitchService(store);
        var ph = Guid.NewGuid(); var who = Guid.NewGuid();
        store.Pharmacies[ph] = AllOn;
        Assert.Equal(AdminError.NotFound, (await svc.GetAsync(Guid.NewGuid())).Error);
        Assert.Equal(AdminError.NotFound, (await svc.SetAsync(Guid.NewGuid(), AllOn, who, null)).Error);
        Assert.True((await svc.SetAsync(ph, AllOn, who, null)).Succeeded);
        Assert.Empty(store.Audits);
        var changed = AllOn with { Offers = false };
        Assert.Equal(changed, (await svc.SetAsync(ph, changed, who, "1.2.3.4")).Value);
        Assert.Equal(changed, store.Pharmacies[ph]);
        var a = Assert.Single(store.Audits);
        Assert.Equal("pharmacy.sms_switches", a.Action);
        Assert.Equal(who, a.ActorUserId);
        Assert.Contains("\"Offers\":true", a.BeforeJson);
        Assert.Contains("\"Offers\":false", a.AfterJson);
    }
}

public class PharmacySmsApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly InMemorySmsSwitchStore _store = new();
    private readonly FakeConfigStore _config = new() { Modules = { new ModuleInfo("orders", "Orders", "الطلبات", true, 1) } };
    private HttpClient? _client;

    private HttpClient Client() => _client ??= factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
    {
        s.RemoveAll<IPharmacySmsSwitchStore>(); s.AddSingleton<IPharmacySmsSwitchStore>(_store);
        s.RemoveAll<ICompanyConfigStore>(); s.AddSingleton<ICompanyConfigStore>(_config);
    })).CreateClient();

    private async Task<string> SignInAsync(params string[] permissions)
    {
        var email = $"{Guid.NewGuid():N}@t.com";
        factory.AddUser(email, "Passw0rd!x", permissions, ["global"]);
        var r = await Client().PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return Client().SendAsync(r);
    }

    [Fact]
    public async Task Only_the_order_desk_reads_and_changes_the_switches()
    {
        var ph = Guid.NewGuid();
        _store.Pharmacies[ph] = new PharmacySmsSwitches(true, true, true);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, $"/pharmacies/{ph}/sms-switches", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, $"/pharmacies/{ph}/sms-switches", await SignInAsync())).StatusCode);

        var desk = await SignInAsync("orders.desk");
        var got = await (await Send(HttpMethod.Get, $"/pharmacies/{ph}/sms-switches", desk)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(got.GetProperty("offers").GetBoolean());

        var put = await Send(HttpMethod.Put, $"/pharmacies/{ph}/sms-switches", desk, new { specialDiscount = true, offers = false, points = true });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.False(_store.Pharmacies[ph].Offers);
        Assert.Single(_store.Audits);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/pharmacies/{Guid.NewGuid()}/sms-switches", desk)).StatusCode);
    }
}

public class EfPharmacySmsSwitchTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    [PgFact]
    public async Task The_switches_default_on_round_trip_and_the_audit_row_is_written()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name) VALUES ('{id}', 'SW{id:N}', 'Switch')");
        await using var db = NewDb();
        var store = new EfPharmacySmsSwitchStore(db);
        Assert.Equal(new PharmacySmsSwitches(true, true, true), await store.GetAsync(id));
        Assert.Null(await store.GetAsync(Guid.NewGuid()));

        var next = new PharmacySmsSwitches(false, true, false);
        Assert.True(await store.SetAsync(id, next, new AuditRecord(null, "pharmacy.sms_switches", "pharmacy", id.ToString()), CancellationToken.None));
        await using var db2 = NewDb();
        Assert.Equal(next, await new EfPharmacySmsSwitchStore(db2).GetAsync(id));
        Assert.Equal(1, await db2.AuditLog.CountAsync(a => a.Action == "pharmacy.sms_switches" && a.EntityId == id.ToString()));
        Assert.False(await store.SetAsync(Guid.NewGuid(), next, new AuditRecord(null, "pharmacy.sms_switches", "pharmacy", null), CancellationToken.None));
    }
}
