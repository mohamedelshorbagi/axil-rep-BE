using AxilRep.Application.Admin;
using AxilRep.Application.Auth;
using AxilRep.Application.Registrations;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Auth;
using AxilRep.Infrastructure.Config;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Registrations;
using AxilRep.Infrastructure.Sms;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB): matching, the atomic accept, the unique rules and the SMS link.</summary>
public class EfRegistrationStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static readonly TestClock Clock = new(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static readonly Random Rng = new();
    private static string Phone() => "010" + Rng.Next(10_000_000, 99_999_999);

    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string sql)
    {
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        return (T)(await new NpgsqlCommand(sql, c).ExecuteScalarAsync())!;
    }

    private static async Task<Guid> ActorAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email) VALUES ('{id}', 'Reviewer', '{id:N}@t.com')");
        return id;
    }

    private static async Task<Guid> AreaAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{id}', 'A{Tag()}', 'Area', 'منطقة')");
        return id;
    }

    private static async Task<(Guid Id, string Code)> PharmacyAsync(string name, string? phone = null, string? license = null, string? tax = null, bool registered = false)
    {
        var id = Guid.NewGuid(); var code = "T" + Tag();
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, phone, license_no, tax_no) VALUES ('{id}', '{code}', '{name}', {(phone is null ? "NULL" : $"'{phone}'")}, " +
                        $"{(license is null ? "NULL" : $"'{license}'")}, {(tax is null ? "NULL" : $"'{tax}'")})");
        if (registered)
        {
            var uid = Guid.NewGuid();
            await ExecAsync($"INSERT INTO app_user (id, full_name, email) VALUES ('{uid}', '{name}', '{uid:N}@t.com'); UPDATE pharmacy SET app_user_id='{uid}', app_registered=true WHERE id='{id}'");
        }
        return (id, code);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public AxilDbContext Db = NewDb();
        public InMemoryDocumentStorage Files = new();
        public CapturingSender Sender = new();
        public RegistrationService Svc;

        public Harness()
        {
            var sms = new SmsService(Sender, new EfSmsMessageStore(Db), new SmsOptions(), Clock);
            var authStore = new EfAuthStore(Db);
            var auth = new AuthService(authStore, new IdentityPasswordHasher(), new FakeTokenIssuer(), sms, new AuthOptions(), Clock);
            Svc = new RegistrationService(new EfRegistrationStore(Db), Files, auth, authStore, sms, new EfCompanyConfigStore(Db), new RegistrationOptions());
        }

        public async Task<Guid> SubmitNewAsync(Guid area, string phone, string name = "Al Amal", string? license = null, string? tax = null)
        {
            var r = await Svc.SubmitAsync(new RegistrationInput(phone, null, name, "Dr Mona", license ?? "L" + Tag(), "CR" + Tag(), tax ?? "T" + Tag(), area, "12 Street", 30.05m, 31.23m),
                [new(DocumentKind.License, "l.png", RegistrationServiceTests.Png), new(DocumentKind.CommercialRegister, "c.pdf", RegistrationServiceTests.Pdf),
                 new(DocumentKind.TaxCard, "t.jpg", RegistrationServiceTests.Jpg)], "1.1.1.1");
            Assert.True(r.Succeeded, r.Message);
            return r.Value!.Id;
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    [PgFact]
    public async Task Submit_stores_the_request_documents_and_a_system_audit_row_and_status_reads_back()
    {
        await using var h = new Harness();
        var phone = Phone();
        var id = await h.SubmitNewAsync(await AreaAsync(), phone);
        var detail = (await h.Svc.GetDetailAsync(id))!;
        Assert.Equal("pending", detail.Request.Status);
        Assert.Equal(3, detail.Request.Documents.Count);
        Assert.Equal(30.05m, detail.Request.Latitude);
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE action='registration.submit' AND entity_id='{id}' AND actor_user_id IS NULL AND ip_address='1.1.1.1'"));
        Assert.NotNull(await h.Svc.GetStatusAsync(id, phone));
        // same phone again while pending
        var again = await h.Svc.SubmitAsync(new RegistrationInput(phone, null, "X", "Y", "L", "C", "T", await AreaAsync(), "A", null, null), [], null);
        Assert.NotNull(again.Error);
    }

    [PgFact]
    public async Task Matching_finds_unregistered_pharmacies_by_phone_tail_license_tax_and_name_but_never_registered_ones()
    {
        await using var h = new Harness();
        var phone = Phone();
        var area = await AreaAsync();
        var tag = Tag();
        var byPhone = await PharmacyAsync("Unrelated " + Tag(), phone: "+20" + phone[1..]);
        var byLicense = await PharmacyAsync("Other " + Tag(), license: "LIC-" + tag);
        var byTax = await PharmacyAsync("Another " + Tag(), tax: "TAX-" + tag);
        var byName = await PharmacyAsync("Nile Care " + tag);
        var registered = await PharmacyAsync("Nile Care Registered " + tag, phone: phone, registered: true);
        var noise = await PharmacyAsync("Zzz " + Tag(), phone: Phone());

        var id = await h.SubmitNewAsync(area, phone, name: "nile care " + tag, license: "LIC-" + tag, tax: "TAX-" + tag);
        var detail = (await h.Svc.GetDetailAsync(id))!;
        var ids = detail.Matches.Select(m => m.Id).ToHashSet();
        Assert.Contains(byPhone.Id, ids); Assert.Contains(byLicense.Id, ids); Assert.Contains(byTax.Id, ids); Assert.Contains(byName.Id, ids);
        Assert.DoesNotContain(registered.Id, ids);
        Assert.DoesNotContain(noise.Id, ids);
        Assert.Contains("phone", detail.Matches.First(m => m.Id == byPhone.Id).MatchedOn);
        Assert.Contains("license", detail.Matches.First(m => m.Id == byLicense.Id).MatchedOn);

        var list = await h.Svc.ListAsync(new RegistrationQuery("pending", phone));
        Assert.True(Assert.Single(list.Items).PossibleMatch);
    }

    [PgFact]
    public async Task Accepting_a_new_pharmacy_creates_pharmacy_account_scope_audit_and_sends_the_password_link_in_one_go()
    {
        await using var h = new Harness();
        var phone = Phone();
        var reviewer = await ActorAsync();
        var id = await h.SubmitNewAsync(await AreaAsync(), phone, name: "Brand New " + Tag());

        var done = await h.Svc.AcceptAsync(id, new AcceptInput(), reviewer, "2.2.2.2");
        Assert.True(done.Succeeded, done.Message);
        Assert.True(done.Value!.PasswordLinkSent);
        Assert.StartsWith("PH-", done.Value.SystemCode);
        Assert.Equal("approved", done.Value.Detail.Request.Status);

        var pid = done.Value.PharmacyId;
        Assert.True(await ScalarAsync<bool>($"SELECT app_registered FROM pharmacy WHERE id='{pid}'"));
        var uid = await ScalarAsync<Guid>($"SELECT app_user_id FROM pharmacy WHERE id='{pid}'");
        Assert.Equal(phone, await ScalarAsync<string>($"SELECT phone FROM app_user WHERE id='{uid}'"));
        Assert.True(await ScalarAsync<bool>($"SELECT must_set_password FROM app_user WHERE id='{uid}'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM user_role ur JOIN role r ON r.id=ur.role_id WHERE ur.user_id='{uid}' AND r.code='pharmacy'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM user_scope WHERE user_id='{uid}' AND scope_type='pharmacy' AND scope_ref='{pid}'"));
        Assert.Equal(3L, await ScalarAsync<long>($"SELECT count(*) FROM pharmacy_document WHERE pharmacy_id='{pid}' AND registration_request_id='{id}'"));
        Assert.Equal(reviewer, await ScalarAsync<Guid>($"SELECT reviewed_by FROM registration_request WHERE id='{id}'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE action='registration.accept' AND entity_id='{id}' AND actor_user_id='{reviewer}'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM sms_messages WHERE user_id='{uid}' AND recipient_phone='{phone}'"));
        Assert.Contains(h.Sender.Sent, s => s.Phone == phone);

        // a second accept, or a reject after it, is refused
        Assert.Equal(AdminError.Conflict, (await h.Svc.AcceptAsync(id, new AcceptInput(), reviewer, null)).Error);
        Assert.Equal(AdminError.Conflict, (await h.Svc.RejectAsync(id, new RejectInput("Too late to reject"), reviewer, null)).Error);
    }

    [PgFact]
    public async Task Accepting_with_a_chosen_code_uses_it_and_a_used_code_is_a_conflict_that_changes_nothing()
    {
        await using var h = new Harness();
        var reviewer = await ActorAsync();
        var area = await AreaAsync();
        var existing = await PharmacyAsync("Holder " + Tag());
        var id = await h.SubmitNewAsync(area, Phone());

        var clash = await h.Svc.AcceptAsync(id, new AcceptInput(NewCode: existing.Code), reviewer, null);
        Assert.Equal(AdminError.Conflict, clash.Error);
        Assert.Equal("pending", (await h.Svc.GetDetailAsync(id))!.Request.Status);
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM pharmacy WHERE system_code='{existing.Code}' AND app_registered"));

        var code = "C-" + Tag();
        var ok = await h.Svc.AcceptAsync(id, new AcceptInput(NewCode: code), reviewer, null);
        Assert.Equal(code, ok.Value!.SystemCode);
    }

    [PgFact]
    public async Task Accepting_into_a_matched_pharmacy_links_it_and_keeps_its_code()
    {
        await using var h = new Harness();
        var reviewer = await ActorAsync();
        var phone = Phone();
        var match = await PharmacyAsync("Known " + Tag(), phone: phone);
        var id = await h.SubmitNewAsync(await AreaAsync(), phone);

        var done = await h.Svc.AcceptAsync(id, new AcceptInput(PharmacyId: match.Id), reviewer, null);
        Assert.True(done.Succeeded, done.Message);
        Assert.Equal(match.Code, done.Value!.SystemCode);
        Assert.Equal(match.Id, done.Value.PharmacyId);
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM pharmacy WHERE id='{match.Id}' AND app_registered AND app_user_id IS NOT NULL"));

        // the same pharmacy cannot be given to a second applicant
        var other = await h.SubmitNewAsync(await AreaAsync(), Phone());
        Assert.Equal(AdminError.Conflict, (await h.Svc.AcceptAsync(other, new AcceptInput(PharmacyId: match.Id), reviewer, null)).Error);
        Assert.Equal(AdminError.Invalid, (await h.Svc.AcceptAsync(other, new AcceptInput(PharmacyId: Guid.NewGuid()), reviewer, null)).Error);
        Assert.Equal("pending", (await h.Svc.GetDetailAsync(other))!.Request.Status);
    }

    [PgFact]
    public async Task A_request_for_an_existing_code_is_linked_on_accept_and_only_one_can_wait_per_pharmacy()
    {
        await using var h = new Harness();
        var reviewer = await ActorAsync();
        var p = await PharmacyAsync("Listed " + Tag());
        var phone = Phone();
        var r = await h.Svc.SubmitAsync(new RegistrationInput(phone, p.Code, null, null, null, null, null, null, null, null, null), [], null);
        Assert.True(r.Succeeded, r.Message);
        var second = await h.Svc.SubmitAsync(new RegistrationInput(Phone(), p.Code, null, null, null, null, null, null, null, null, null), [], null);
        Assert.Equal(AdminError.Conflict, second.Error);

        var detail = (await h.Svc.GetDetailAsync(r.Value!.Id))!;
        Assert.Equal(p.Code, detail.RequestedPharmacy!.SystemCode);
        var done = await h.Svc.AcceptAsync(r.Value.Id, new AcceptInput(), reviewer, null);
        Assert.True(done.Succeeded, done.Message);
        Assert.Equal(p.Code, done.Value!.SystemCode);
        // the code is taken now
        Assert.Equal(AdminError.Conflict, (await h.Svc.SubmitAsync(new RegistrationInput(Phone(), p.Code, null, null, null, null, null, null, null, null, null), [], null)).Error);
    }

    [PgFact]
    public async Task Accept_is_refused_when_the_phone_already_has_an_account_created_after_the_request()
    {
        await using var h = new Harness();
        var reviewer = await ActorAsync();
        var phone = Phone();
        var id = await h.SubmitNewAsync(await AreaAsync(), phone);
        await ExecAsync($"INSERT INTO app_user (id, full_name, phone) VALUES (gen_random_uuid(), 'Late', '{phone}')");
        Assert.Equal(AdminError.Conflict, (await h.Svc.AcceptAsync(id, new AcceptInput(), reviewer, null)).Error);
        Assert.Equal("pending", (await h.Svc.GetDetailAsync(id))!.Request.Status);
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM pharmacy WHERE phone='{phone}'"));
    }

    [PgFact]
    public async Task Reject_stores_the_reason_audit_and_optionally_an_sms_and_the_pharmacy_sees_it()
    {
        await using var h = new Harness();
        var reviewer = await ActorAsync();
        var phone = Phone();
        var id = await h.SubmitNewAsync(await AreaAsync(), phone);

        var done = await h.Svc.RejectAsync(id, new RejectInput("The license photo is unreadable", true), reviewer, "3.3.3.3");
        Assert.True(done.Succeeded, done.Message);
        Assert.True(done.Value!.SmsSent);
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM sms_messages WHERE recipient_phone='{phone}' AND event_type='registration_rejected'"));
        Assert.Equal(1L, await ScalarAsync<long>($"SELECT count(*) FROM audit_log WHERE action='registration.reject' AND entity_id='{id}' AND actor_user_id='{reviewer}'"));
        var seen = (await h.Svc.GetStatusAsync(id, phone))!;
        Assert.Equal("rejected", seen.Status);
        Assert.Equal("The license photo is unreadable", seen.Reason);
        // after a rejection the same phone may apply again
        Assert.True((await h.SubmitNewAsync(await AreaAsync(), phone)) != Guid.Empty);
    }

    [PgFact]
    public async Task The_review_list_filters_by_status_and_search_and_pages_with_a_total()
    {
        await using var h = new Harness();
        var area = await AreaAsync();
        var tag = Tag();
        var a = await h.SubmitNewAsync(area, Phone(), name: "Zed " + tag + " One");
        var b = await h.SubmitNewAsync(area, Phone(), name: "Zed " + tag + " Two");
        await h.Svc.RejectAsync(b, new RejectInput("Not a pharmacy at all"), await ActorAsync(), null);

        var pending = await h.Svc.ListAsync(new RegistrationQuery("pending", tag));
        Assert.Equal(a, Assert.Single(pending.Items).Request.Id);
        var all = await h.Svc.ListAsync(new RegistrationQuery(null, tag, 0, 1));
        Assert.Equal(2, all.Total);
        Assert.Single(all.Items);
        Assert.Empty((await h.Svc.ListAsync(new RegistrationQuery(null, "%" + tag))).Items);
    }
}
