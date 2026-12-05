using AxilRep.Application.Admin;
using AxilRep.Application.Auth;
using AxilRep.Application.Registrations;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Auth;
using AxilRep.Infrastructure.Sms;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class RegistrationServiceTests
{
    internal static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    internal static readonly byte[] Pdf = "%PDF-1.4 test"u8.ToArray();
    internal static readonly byte[] Jpg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2];

    private readonly InMemoryRegistrationStore _store = new();
    private readonly InMemoryDocumentStorage _files = new();
    private readonly CapturingSender _sender = new();
    private readonly FakeConfigStore _config = new();
    private readonly FakeAuthStore _auth = new();
    private readonly Guid _area = Guid.NewGuid();
    private readonly RegistrationService _svc;

    public RegistrationServiceTests()
    {
        _store.Areas.Add(_area);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
        var sms = new SmsService(_sender, new InMemorySmsMessageStore(), new SmsOptions(), clock);
        var auth = new AuthService(_auth, new IdentityPasswordHasher(), new FakeTokenIssuer(), sms, new AuthOptions(), clock);
        _svc = new RegistrationService(_store, _files, auth, _auth, sms, _config, new RegistrationOptions { MaxFileBytes = 1000 });
    }

    private RegistrationInput NewPharmacy(string phone = "0100 123 4567") =>
        new(phone, null, "Al Amal Pharmacy", "Dr Mona", "L-1", "CR-1", "T-1", _area, "12 Street", 30.05m, 31.23m);

    private static List<DocumentUpload> Docs() =>
        [new(DocumentKind.License, "license.png", Png), new(DocumentKind.CommercialRegister, "cr.pdf", Pdf), new(DocumentKind.TaxCard, "tax.jpg", Jpg)];

    [Fact]
    public void File_type_is_decided_by_the_first_bytes_not_by_the_name()
    {
        Assert.Equal("png", RegistrationService.Sniff(Png)!.Value.Extension);
        Assert.Equal("pdf", RegistrationService.Sniff(Pdf)!.Value.Extension);
        Assert.Equal("jpg", RegistrationService.Sniff(Jpg)!.Value.Extension);
        Assert.Null(RegistrationService.Sniff("MZ-an-exe"u8.ToArray()));
        Assert.Null(RegistrationService.Sniff("<html>"u8.ToArray()));
        Assert.Null(RegistrationService.Sniff([]));
    }

    [Fact]
    public async Task A_complete_new_pharmacy_request_is_stored_pending_with_normalised_phone_and_documents()
    {
        var r = await _svc.SubmitAsync(NewPharmacy(), Docs(), "1.2.3.4");
        Assert.True(r.Succeeded, r.Message);
        var stored = Assert.Single(_store.Requests);
        Assert.Equal("01001234567", stored.Phone);
        Assert.Equal(RegistrationStatus.Pending, stored.Status);
        Assert.Equal(3, stored.Documents.Count);
        Assert.Equal(3, _files.Files.Count);
        Assert.Equal("registration.submit", _store.Audits[0].Action);
        Assert.Null(_store.Audits[0].ActorUserId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12")]
    [InlineData("abc")]
    public async Task A_bad_phone_is_rejected(string phone)
    {
        var r = await _svc.SubmitAsync(NewPharmacy(phone), Docs(), null);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Empty(_store.Requests);
    }

    [Fact]
    public async Task New_pharmacies_need_all_three_documents_and_every_detail()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy(), Docs().Take(2).ToList(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy() with { Name = " " }, Docs(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy() with { AreaId = Guid.NewGuid() }, Docs(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy() with { Latitude = 95m }, Docs(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy() with { Longitude = null }, Docs(), null)).Error);
        Assert.Empty(_store.Requests);
        Assert.Empty(_files.Files);
    }

    [Fact]
    public async Task Files_must_be_images_or_pdf_and_within_the_size_limit_and_nothing_is_kept_on_failure()
    {
        var bad = Docs(); bad[0] = new DocumentUpload(DocumentKind.License, "license.png", "MZ-not-an-image"u8.ToArray());
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy(), bad, null)).Error);
        var big = Docs(); big[1] = new DocumentUpload(DocumentKind.CommercialRegister, "cr.pdf", [.. Pdf, .. new byte[1001]]);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy(), big, null)).Error);
        var empty = Docs(); empty[2] = new DocumentUpload(DocumentKind.TaxCard, "t.png", []);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy(), empty, null)).Error);
        var twice = Docs(); twice.Add(new DocumentUpload(DocumentKind.License, "second.png", Png));
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy(), twice, null)).Error);
        var others = Docs(); for (var i = 0; i < 4; i++) others.Add(new DocumentUpload(DocumentKind.Other, "o.png", Png));
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(NewPharmacy(), others, null)).Error);
        Assert.Empty(_files.Files);
        Assert.Empty(_store.Requests);
    }

    [Fact]
    public async Task A_path_in_the_client_file_name_is_reduced_to_the_name()
    {
        var docs = Docs(); docs[0] = new DocumentUpload(DocumentKind.License, @"..\..\etc\passwd.png", Png);
        await _svc.SubmitAsync(NewPharmacy(), docs, null);
        Assert.Contains(_store.Requests[0].Documents, d => d.FileName == "passwd.png");
    }

    [Fact]
    public async Task A_second_request_for_the_same_phone_or_a_phone_with_an_account_is_a_conflict()
    {
        Assert.True((await _svc.SubmitAsync(NewPharmacy(), Docs(), null)).Succeeded);
        Assert.Equal(AdminError.Conflict, (await _svc.SubmitAsync(NewPharmacy(), Docs(), null)).Error);
        _store.AccountPhones.Add("01009998888");
        Assert.Equal(AdminError.Conflict, (await _svc.SubmitAsync(NewPharmacy("01009998888"), Docs(), null)).Error);
    }

    [Fact]
    public async Task A_request_for_an_existing_code_needs_no_details_or_documents_but_the_code_must_exist_and_be_free()
    {
        var free = new PharmacyRef(Guid.NewGuid(), "PH-7", "Existing", "0111", false);
        var taken = new PharmacyRef(Guid.NewGuid(), "PH-8", "Taken", "0122", true);
        _store.Pharmacies.AddRange([free, taken]);

        Assert.Equal(AdminError.Invalid, (await _svc.SubmitAsync(new RegistrationInput("01011112222", "NOPE", null, null, null, null, null, null, null, null, null), [], null)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.SubmitAsync(new RegistrationInput("01011112222", "PH-8", null, null, null, null, null, null, null, null, null), [], null)).Error);
        var ok = await _svc.SubmitAsync(new RegistrationInput("01011112222", "PH-7", null, null, null, null, null, null, null, null, null), [], null);
        Assert.True(ok.Succeeded, ok.Message);
        Assert.Equal(free.Id, _store.Requests[0].PharmacyId);
        // a second applicant for the same code waits behind the first
        Assert.Equal(AdminError.Conflict, (await _svc.SubmitAsync(new RegistrationInput("01033334444", "PH-7", null, null, null, null, null, null, null, null, null), [], null)).Error);
    }

    [Fact]
    public async Task Status_is_only_visible_with_the_matching_phone()
    {
        var id = (await _svc.SubmitAsync(NewPharmacy(), Docs(), null)).Value!.Id;
        Assert.NotNull(await _svc.GetStatusAsync(id, "0100 123 4567"));
        Assert.Null(await _svc.GetStatusAsync(id, "01000000000"));
        Assert.Null(await _svc.GetStatusAsync(id, null));
        Assert.Null(await _svc.GetStatusAsync(Guid.NewGuid(), "01001234567"));
    }

    [Fact]
    public async Task Reject_needs_a_reason_of_the_configured_length_and_can_send_an_sms()
    {
        var id = (await _svc.SubmitAsync(NewPharmacy(), Docs(), null)).Value!.Id;
        var actor = Guid.NewGuid();
        Assert.Equal(AdminError.Invalid, (await _svc.RejectAsync(id, new RejectInput("short"), actor, null)).Error);
        _config.Settings["validation.rejection_reason_min_chars"] = "3";
        Assert.True((await _svc.RejectAsync(Guid.NewGuid(), new RejectInput("not found id"), actor, null)).Error == AdminError.NotFound);

        var done = await _svc.RejectAsync(id, new RejectInput("  License photo is unreadable  ", SendSms: true), actor, "5.5.5.5");
        Assert.True(done.Succeeded, done.Message);
        Assert.True(done.Value!.SmsSent);
        Assert.Equal(RegistrationStatus.Rejected, done.Value.Detail.Request.Status);
        Assert.Equal("License photo is unreadable", done.Value.Detail.Request.Reason);
        Assert.Contains("License photo is unreadable", Assert.Single(_sender.Sent).Body);
        Assert.Equal("registration.reject", _store.Audits.Last().Action);
        Assert.Equal(AdminError.Conflict, (await _svc.RejectAsync(id, new RejectInput("again again"), actor, null)).Error);
    }

    [Fact]
    public async Task Reject_without_the_sms_flag_sends_nothing()
    {
        var id = (await _svc.SubmitAsync(NewPharmacy(), Docs(), null)).Value!.Id;
        var done = await _svc.RejectAsync(id, new RejectInput("Documents do not match", false), Guid.NewGuid(), null);
        Assert.False(done.Value!.SmsSent);
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task Accept_rules_are_checked_before_the_store_is_asked()
    {
        var id = (await _svc.SubmitAsync(NewPharmacy(), Docs(), null)).Value!.Id;
        var actor = Guid.NewGuid();
        Assert.Equal(AdminError.NotFound, (await _svc.AcceptAsync(Guid.NewGuid(), new AcceptInput(), actor, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AcceptAsync(id, new AcceptInput(NewCode: "bad code!"), actor, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AcceptAsync(id, new AcceptInput(Guid.NewGuid(), "PH-9"), actor, null)).Error);

        foreach (var (outcome, error) in new[] { (ApproveOutcome.PharmacyTaken, AdminError.Conflict), (ApproveOutcome.CodeTaken, AdminError.Conflict),
                     (ApproveOutcome.PhoneInUse, AdminError.Conflict), (ApproveOutcome.PharmacyNotFound, AdminError.Invalid), (ApproveOutcome.NotPending, AdminError.Conflict) })
        {
            _store.ApproveOutcome = outcome;
            Assert.Equal(error, (await _svc.AcceptAsync(id, new AcceptInput(), actor, null)).Error);
        }
        Assert.Equal(RegistrationStatus.Pending, _store.Requests[0].Status);
    }

    [Fact]
    public async Task Accept_reports_a_link_that_could_not_be_sent_without_undoing_the_approval()
    {
        var id = (await _svc.SubmitAsync(NewPharmacy(), Docs(), null)).Value!.Id;
        // the fake store creates a user id that the auth store does not know, so no link can go out
        var done = await _svc.AcceptAsync(id, new AcceptInput(NewCode: "PH-42"), Guid.NewGuid(), null);
        Assert.True(done.Succeeded, done.Message);
        Assert.False(done.Value!.PasswordLinkSent);
        Assert.Equal("PH-42", done.Value.SystemCode);
        Assert.Equal(RegistrationStatus.Approved, done.Value.Detail.Request.Status);
    }

    [Fact]
    public async Task An_existing_code_request_cannot_be_linked_elsewhere()
    {
        var p = new PharmacyRef(Guid.NewGuid(), "PH-7", "Existing", "0111", false);
        _store.Pharmacies.Add(p);
        var id = (await _svc.SubmitAsync(new RegistrationInput("01011112222", "PH-7", null, null, null, null, null, null, null, null, null), [], null)).Value!.Id;
        Assert.Equal(AdminError.Invalid, (await _svc.AcceptAsync(id, new AcceptInput(Guid.NewGuid()), Guid.NewGuid(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AcceptAsync(id, new AcceptInput(NewCode: "PH-9"), Guid.NewGuid(), null)).Error);
        Assert.True((await _svc.AcceptAsync(id, new AcceptInput(p.Id), Guid.NewGuid(), null)).Succeeded);
    }

    [Fact]
    public async Task Document_download_returns_the_stored_bytes_with_the_right_type()
    {
        var id = (await _svc.SubmitAsync(NewPharmacy(), Docs(), null)).Value!.Id;
        var doc = _store.Requests[0].Documents.First(d => d.Kind == DocumentKind.CommercialRegister);
        var opened = await _svc.OpenDocumentAsync(id, doc.Id);
        Assert.NotNull(opened);
        Assert.Equal("application/pdf", opened!.Value.ContentType);
        Assert.Equal("cr.pdf", opened.Value.FileName);
        Assert.Null(await _svc.OpenDocumentAsync(id, Guid.NewGuid()));
        Assert.Null(await _svc.OpenDocumentAsync(Guid.NewGuid(), doc.Id));
    }
}
