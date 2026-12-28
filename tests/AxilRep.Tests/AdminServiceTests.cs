using AxilRep.Application.Admin;
using AxilRep.Application.Auth;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Auth;
using AxilRep.Infrastructure.Sms;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class AdminServiceTests
{
    private readonly FakeAuthStore _auth = new();
    private readonly InMemoryAdminStore _store;
    private readonly CapturingSender _sender = new();
    private readonly InMemorySmsMessageStore _sms = new();
    private readonly AdminService _svc;
    private readonly Guid _admin = Guid.NewGuid();

    public AdminServiceTests()
    {
        _store = new InMemoryAdminStore(_auth);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
        var smsSvc = new SmsService(_sender, _sms, new SmsOptions(), clock);
        var authSvc = new AuthService(_auth, new IdentityPasswordHasher(), new FakeTokenIssuer(), smsSvc, new AuthOptions(), clock);
        _svc = new AdminService(_store, authSvc, _auth);
    }

    private static CreateUserRequest NewUser(string name = "Mona", string? email = "mona@example.com", string? phone = "+201000000010") =>
        new(name, email, phone, null, null, ["sales_rep"], null);

    [Fact]
    public async Task Creating_a_user_sends_the_set_password_link_by_sms_and_audits()
    {
        var r = await _svc.CreateUserAsync(NewUser(), _admin, "1.2.3.4");
        Assert.True(r.Succeeded);
        Assert.True(r.Value!.PasswordLinkSent);
        Assert.True(r.Value.User.MustSetPassword);
        Assert.Single(_auth.Tokens);
        Assert.Equal("set_password", _auth.Tokens[0].Purpose);
        var audit = Assert.Single(_store.Audits);
        Assert.Equal("user.create", audit.Action);
        Assert.Equal(r.Value.User.Id.ToString(), audit.EntityId);
        Assert.Equal(_admin, audit.ActorUserId);
        Assert.DoesNotContain("password", audit.AfterJson!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_user_with_only_an_email_is_created_but_no_link_can_be_sent()
    {
        var r = await _svc.CreateUserAsync(NewUser(phone: null), _admin, null);
        Assert.True(r.Succeeded);
        Assert.False(r.Value!.PasswordLinkSent);
        Assert.Empty(_auth.Tokens);
    }

    [Theory]
    [InlineData("", "a@b.com", null)]
    [InlineData("X", null, null)]
    [InlineData("X", "not-an-email", null)]
    [InlineData("X", null, "12")]
    public async Task Invalid_user_fields_are_rejected(string name, string? email, string? phone)
    {
        var r = await _svc.CreateUserAsync(NewUser(name, email, phone), _admin, null);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Empty(_store.Users);
    }

    [Fact]
    public async Task Duplicate_email_or_phone_is_a_conflict()
    {
        await _svc.CreateUserAsync(NewUser(), _admin, null);
        Assert.Equal(AdminError.Conflict, (await _svc.CreateUserAsync(NewUser("Other", "MONA@example.com", "+201000000011"), _admin, null)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.CreateUserAsync(NewUser("Other", "o@example.com", "+201000000010"), _admin, null)).Error);
    }

    [Fact]
    public async Task Unknown_role_and_bad_scopes_are_rejected()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.CreateUserAsync(NewUser() with { RoleCodes = ["wizard"] }, _admin, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateUserAsync(NewUser() with { Scopes = [new("area", null)] }, _admin, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateUserAsync(NewUser() with { Scopes = [new("global", Guid.NewGuid())] }, _admin, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateUserAsync(NewUser() with { Scopes = [new("planet", Guid.NewGuid())] }, _admin, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateUserAsync(NewUser() with { Scopes = [new("global", null), new("area", Guid.NewGuid())] }, _admin, null)).Error);
    }

    [Fact]
    public async Task Manager_must_exist_and_cannot_create_a_loop()
    {
        var a = (await _svc.CreateUserAsync(NewUser("A", "a@x.com", null) with { RoleCodes = [] }, _admin, null)).Value!.User;
        var b = (await _svc.CreateUserAsync(NewUser("B", "b@x.com", null) with { ManagerId = a.Id, RoleCodes = [] }, _admin, null)).Value!.User;
        Assert.Equal(AdminError.Invalid, (await _svc.CreateUserAsync(NewUser("C", "c@x.com", null) with { ManagerId = Guid.NewGuid() }, _admin, null)).Error);

        // A reporting to B while B already reports to A is a loop; a user cannot manage themselves
        var loop = await _svc.UpdateUserAsync(a.Id, new("A", "a@x.com", null, null, b.Id), _admin, null);
        Assert.Equal(AdminError.Invalid, loop.Error);
        var self = await _svc.UpdateUserAsync(a.Id, new("A", "a@x.com", null, null, a.Id), _admin, null);
        Assert.Equal(AdminError.Invalid, self.Error);
    }

    [Fact]
    public async Task Update_records_before_and_after()
    {
        var u = (await _svc.CreateUserAsync(NewUser(), _admin, null)).Value!.User;
        var r = await _svc.UpdateUserAsync(u.Id, new("Mona Ali", "mona@example.com", "+201000000010", "ar", null), _admin, "9.9.9.9");
        Assert.True(r.Succeeded);
        Assert.Equal("ar", r.Value!.Locale);
        var audit = _store.Audits.Last();
        Assert.Equal("user.update", audit.Action);
        Assert.Contains("Mona\"", audit.BeforeJson);
        Assert.Contains("Mona Ali", audit.AfterJson);
        Assert.Equal("9.9.9.9", audit.Ip);
    }

    [Fact]
    public async Task Unknown_user_is_not_found()
    {
        Assert.Equal(AdminError.NotFound, (await _svc.UpdateUserAsync(Guid.NewGuid(), new("X", "x@x.com", null, null, null), _admin, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.SetRolesAsync(Guid.NewGuid(), [], _admin, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.SetActiveAsync(Guid.NewGuid(), false, _admin, null)).Error);
    }

    [Fact]
    public async Task Deactivating_a_user_revokes_their_sessions_and_cannot_target_yourself()
    {
        var u = (await _svc.CreateUserAsync(NewUser(), _admin, null)).Value!.User;
        _auth.Sessions.Add(new() { UserId = u.Id, FamilyId = Guid.NewGuid(), TokenHash = "h", ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) });

        var r = await _svc.SetActiveAsync(u.Id, false, _admin, null);
        Assert.False(r.Value!.IsActive);
        Assert.NotNull(_auth.Sessions[0].RevokedAt);
        Assert.Equal("user.deactivate", _store.Audits.Last().Action);

        var before = _store.Audits.Count;
        await _svc.SetActiveAsync(u.Id, false, _admin, null);              // no change, no audit noise
        Assert.Equal(before, _store.Audits.Count);

        _store.Users.Add(_store.Users[0] with { Id = _admin, Email = "adm@x.com", Phone = null });
        Assert.Equal(AdminError.Invalid, (await _svc.SetActiveAsync(_admin, false, _admin, null)).Error);
    }

    [Fact]
    public async Task Admin_cannot_remove_their_own_admin_role()
    {
        _store.Users.Add(new(_admin, "Root", "root@x.com", null, "en", true, false, null, null, ["admin"], []));
        Assert.Equal(AdminError.Invalid, (await _svc.SetRolesAsync(_admin, ["sales_rep"], _admin, null)).Error);
        Assert.True((await _svc.SetRolesAsync(_admin, ["admin", "sales_rep"], _admin, null)).Succeeded);
    }

    [Fact]
    public async Task Scopes_and_roles_replace_the_previous_values_with_audit()
    {
        var u = (await _svc.CreateUserAsync(NewUser(), _admin, null)).Value!.User;
        var area = Guid.NewGuid();
        var r = await _svc.SetScopesAsync(u.Id, [new("area", area), new("territory", Guid.NewGuid())], _admin, null);
        Assert.Equal(2, r.Value!.Scopes.Count);
        Assert.Equal("user.scopes", _store.Audits.Last().Action);

        var roles = await _svc.SetRolesAsync(u.Id, ["medical_rep"], _admin, null);
        Assert.Equal(["medical_rep"], roles.Value!.Roles);
        Assert.Contains("sales_rep", _store.Audits.Last().BeforeJson);
    }

    [Fact]
    public async Task Role_permissions_are_validated_and_the_admin_role_is_locked()
    {
        var rep = _store.Roles.First(r => r.Code == "sales_rep");
        var ok = await _svc.SetRolePermissionsAsync(rep.Id, ["orders.place", "orders.place"], _admin, null);
        Assert.Equal(["orders.place"], ok.Value!.Permissions);
        Assert.Equal("role.permissions", _store.Audits.Last().Action);
        Assert.Equal("sales_rep", _store.Audits.Last().EntityId);

        Assert.Equal(AdminError.Invalid, (await _svc.SetRolePermissionsAsync(rep.Id, ["nope.nope"], _admin, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SetRolePermissionsAsync(_store.Roles.First(r => r.Code == "admin").Id, [], _admin, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.SetRolePermissionsAsync(Guid.NewGuid(), [], _admin, null)).Error);
    }

    [Fact]
    public async Task Resend_link_needs_a_phone_and_is_audited()
    {
        var withPhone = (await _svc.CreateUserAsync(NewUser(), _admin, null)).Value!.User;
        var noPhone = (await _svc.CreateUserAsync(NewUser("N", "n@x.com", null), _admin, null)).Value!.User;
        var before = _auth.Tokens.Count;

        Assert.True((await _svc.ResendPasswordLinkAsync(withPhone.Id, _admin, null, _store)).Succeeded);
        Assert.Equal(before + 1, _auth.Tokens.Count);
        Assert.Equal("user.password_link", _store.Audits.Last().Action);
        Assert.Equal(AdminError.Invalid, (await _svc.ResendPasswordLinkAsync(noPhone.Id, _admin, null, _store)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.ResendPasswordLinkAsync(Guid.NewGuid(), _admin, null, _store)).Error);
    }

    [Fact]
    public async Task Paging_is_clamped()
    {
        for (var i = 0; i < 3; i++) await _svc.CreateUserAsync(NewUser($"U{i}", $"u{i}@x.com", null), _admin, null);
        var page = await _svc.ListUsersAsync(null, null, -5, 0);
        Assert.Equal(3, page.Total);
        Assert.Single(page.Items);   // take clamps to at least 1
    }
}
