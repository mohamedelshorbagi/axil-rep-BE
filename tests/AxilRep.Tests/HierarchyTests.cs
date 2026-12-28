using AxilRep.Application.Admin;
using AxilRep.Application.Auth;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Auth;
using AxilRep.Infrastructure.Sms;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class HierarchyTests
{
    private readonly InMemoryAdminStore _store;
    private readonly AdminService _svc;
    private readonly Guid _actor = Guid.NewGuid();

    public HierarchyTests()
    {
        var auth = new FakeAuthStore();
        _store = new InMemoryAdminStore(auth);
        foreach (var code in new[] { "bu_manager", "area_manager", "district_manager", "sales_manager", "sales_supervisor", "tele_sales" })
            _store.Roles.Add(new(Guid.NewGuid(), code, code, code, "sales", []));
        var clock = new TestClock(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
        var sms = new SmsService(new CapturingSender(), new InMemorySmsMessageStore(), new SmsOptions(), clock);
        _svc = new AdminService(_store, new AuthService(auth, new IdentityPasswordHasher(), new FakeTokenIssuer(), sms, new AuthOptions(), clock), auth);
    }

    private Guid Add(string name, string role, bool active = true, Guid? manager = null)
    {
        var id = Guid.NewGuid();
        _store.Users.Add(new UserSummary(id, name, $"{name}@x.com", null, "en", active, false, manager, null, [role], []));
        return id;
    }

    [Theory]
    [InlineData("bu_manager", "admin")]
    [InlineData("area_manager", "bu_manager")]
    [InlineData("district_manager", "area_manager")]
    [InlineData("medical_rep", "district_manager")]
    [InlineData("sales_manager", "admin")]
    [InlineData("sales_supervisor", "sales_manager")]
    [InlineData("tele_sales", "sales_supervisor")]
    [InlineData("sales_rep", "sales_supervisor")]
    public async Task Each_role_reports_to_the_level_above(string role, string parent)
    {
        var user = Add("u", role);
        var manager = Add("m", parent);
        var r = await _svc.SetManagerAsync(user, manager, _actor, null);
        Assert.True(r.Succeeded);
        Assert.Equal(manager, r.Value!.ManagerId);
        Assert.Equal("user.manager", Assert.Single(_store.Audits).Action);
    }

    [Theory]
    [InlineData("medical_rep", "area_manager")]
    [InlineData("medical_rep", "sales_supervisor")]
    [InlineData("sales_rep", "sales_manager")]
    [InlineData("sales_manager", "bu_manager")]
    [InlineData("admin", "admin")]
    public async Task A_manager_at_any_other_level_is_rejected(string role, string other)
    {
        var r = await _svc.SetManagerAsync(Add("u", role), Add("m", other), _actor, null);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Empty(_store.Audits);
    }

    [Fact]
    public async Task An_inactive_manager_is_rejected_and_the_link_can_be_removed()
    {
        var supervisor = Add("s", "sales_supervisor", active: false);
        var rep = Add("r", "sales_rep", manager: supervisor);
        Assert.Equal(AdminError.Invalid, (await _svc.SetManagerAsync(rep, supervisor, _actor, null)).Error);
        Assert.True((await _svc.SetManagerAsync(rep, null, _actor, null)).Succeeded);
        Assert.Null((await _svc.GetUserAsync(rep))!.ManagerId);
    }

    [Fact]
    public async Task The_users_screen_applies_the_same_rule_but_only_when_the_manager_changes()
    {
        var areaManager = Add("a", "area_manager");
        var rep = Add("r", "medical_rep", manager: areaManager);   // older data that breaks the rule
        var rename = await _svc.UpdateUserAsync(rep, new("Renamed", "r@x.com", null, null, areaManager), _actor, null);
        Assert.True(rename.Succeeded);
        var change = await _svc.UpdateUserAsync(rep, new("Renamed", "r@x.com", null, null, Add("b", "bu_manager")), _actor, null);
        Assert.Equal(AdminError.Invalid, change.Error);
        var create = await _svc.CreateUserAsync(new("New", "n@x.com", null, null, areaManager, ["medical_rep"], null), _actor, null);
        Assert.Equal(AdminError.Invalid, create.Error);
    }

    [Fact]
    public async Task The_list_leaves_out_people_outside_the_tree()
    {
        Add("rep", "sales_rep");
        Add("keeper", "warehouse_manager");
        Assert.Equal("rep", Assert.Single(await _svc.ListHierarchyAsync()).FullName);
    }
}
