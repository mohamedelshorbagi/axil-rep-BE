using AxilRep.Application.Admin;
using AxilRep.Application.MasterData;
using AxilRep.Application.Pricing;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class PricingServiceTests
{
    private readonly InMemoryPricingStore _store = new();
    private readonly PricingService _svc;
    private readonly Guid _actor = Guid.NewGuid();

    public PricingServiceTests() => _svc = new PricingService(_store);

    [Fact]
    public async Task Snapshot_reads_the_saved_values_and_sees_an_edit_at_once()
    {
        var before = await _svc.GetSnapshotAsync();
        Assert.Equal(2m, before.CashDiscountPct);
        Assert.Equal(5000m, before.SpecialDiscountThresholdEgp);
        Assert.Equal(0.10m, before.PointValueEgp);
        Assert.Equal(10m, before.EgpPerPoint);
        Assert.Equal(12, before.PointsExpiryMonths);

        Assert.True((await _svc.UpdateAsync("cash_discount_pct", 3.5m, _actor, null)).Succeeded);
        Assert.Equal(3.5m, (await _svc.GetSnapshotAsync()).CashDiscountPct);   // the next order sees it, no cache
    }

    [Fact]
    public async Task Snapshot_fails_loudly_when_a_rule_is_missing()
    {
        _store.Rules.RemoveAll(r => r.Key == "egp_per_point");
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => _svc.GetSnapshotAsync());
        Assert.Contains("egp_per_point", e.Message);
    }

    [Theory]
    [InlineData("cash_discount_pct", -1)]
    [InlineData("cash_discount_pct", 100.5)]
    [InlineData("points_expiry_months", 0)]
    [InlineData("points_expiry_months", 6.5)]
    [InlineData("points_expiry_months", 121)]
    [InlineData("egp_per_point", 0)]
    [InlineData("point_value_egp", 0.12345)]
    public async Task Invalid_values_are_rejected_and_nothing_is_saved(string key, double value)
    {
        var old = _store.Rules.First(r => r.Key == key).Value;
        var r = await _svc.UpdateAsync(key, (decimal)value, _actor, null);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Equal(old, _store.Rules.First(x => x.Key == key).Value);
        Assert.Empty(_store.Audits);
    }

    [Fact]
    public async Task A_valid_edit_is_audited_with_actor_and_ip_and_an_unchanged_value_is_not()
    {
        await _svc.UpdateAsync("special_discount_threshold_egp", 7500m, _actor, "10.0.0.1");
        var a = Assert.Single(_store.Audits);
        Assert.Equal("pricing_rule.update", a.Action);
        Assert.Equal("special_discount_threshold_egp", a.EntityId);
        Assert.Equal(_actor, a.ActorUserId);
        Assert.Equal("10.0.0.1", a.Ip);

        await _svc.UpdateAsync("special_discount_threshold_egp", 7500m, _actor, null);   // same value: no new audit row
        Assert.Single(_store.Audits);
    }

    [Fact]
    public async Task Unknown_rules_cannot_be_created_through_an_update()
    {
        Assert.Equal(AdminError.NotFound, (await _svc.UpdateAsync("made_up", 1m, _actor, null)).Error);
    }
}

public class MasterDataServiceTests
{
    private readonly InMemoryMasterDataStore _store = new();
    private readonly MasterDataService _svc;
    private readonly Guid _actor = Guid.NewGuid();

    public MasterDataServiceTests() => _svc = new MasterDataService(_store);

    private static MasterInput Input(string code = "cairo", string en = "Cairo", string ar = "القاهرة") => new(code, en, ar);

    [Fact]
    public async Task Create_trims_audits_and_returns_the_item()
    {
        var r = await _svc.CreateAsync(MasterList.Specialties, Input(" cardio ", " Cardiology ", " القلب "), _actor, "1.1.1.1");
        Assert.True(r.Succeeded);
        Assert.Equal("cardio", r.Value!.Code);
        Assert.Equal("Cardiology", r.Value.NameEn);
        var a = Assert.Single(_store.Audits);
        Assert.Equal("specialty.create", a.Action);
        Assert.Equal("specialty", a.EntityType);
        Assert.Equal(r.Value.Id.ToString(), a.EntityId);
    }

    [Theory]
    [InlineData("", "A", "ب")]
    [InlineData("c", "", "ب")]
    [InlineData("c", "A", "  ")]
    public async Task Code_and_both_names_are_required(string code, string en, string ar)
    {
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(MasterList.ExpenseTypes, new(code, en, ar), _actor, null)).Error);
        Assert.Empty(_store.Lists[MasterList.ExpenseTypes]);
    }

    [Fact]
    public async Task Too_long_code_is_rejected()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(MasterList.Areas, Input(new string('x', 41)), _actor, null)).Error);
    }

    [Fact]
    public async Task Duplicate_code_conflicts_but_class_codes_are_per_kind()
    {
        await _svc.CreateAsync(MasterList.Areas, Input(), _actor, null);
        Assert.Equal(AdminError.Conflict, (await _svc.CreateAsync(MasterList.Areas, Input(), _actor, null)).Error);

        Assert.True((await _svc.CreateAsync(MasterList.Classes, Input("a") with { Kind = "doctor" }, _actor, null)).Succeeded);
        Assert.True((await _svc.CreateAsync(MasterList.Classes, Input("a") with { Kind = "pharmacy" }, _actor, null)).Succeeded);
        Assert.Equal(AdminError.Conflict, (await _svc.CreateAsync(MasterList.Classes, Input("a") with { Kind = "doctor" }, _actor, null)).Error);
    }

    [Fact]
    public async Task A_class_needs_a_valid_kind_and_cannot_change_it()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(MasterList.Classes, Input("a"), _actor, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(MasterList.Classes, Input("a") with { Kind = "hospital" }, _actor, null)).Error);

        var c = (await _svc.CreateAsync(MasterList.Classes, Input("a") with { Kind = "doctor" }, _actor, null)).Value!;
        Assert.Equal(AdminError.Invalid, (await _svc.UpdateAsync(MasterList.Classes, c.Id, Input("a") with { Kind = "pharmacy" }, _actor, null)).Error);
        var ok = await _svc.UpdateAsync(MasterList.Classes, c.Id, Input("a2"), _actor, null);   // kind left out keeps "doctor"
        Assert.Equal("doctor", ok.Value!.Kind);
    }

    [Fact]
    public async Task Fields_that_do_not_belong_to_a_list_are_dropped()
    {
        var parent = Guid.NewGuid();
        var s = await _svc.CreateAsync(MasterList.Specialties, Input("s") with { ParentId = parent, Kind = "doctor", SortOrder = 5 }, _actor, null);
        Assert.Null(s.Value!.ParentId);
        Assert.Null(s.Value.Kind);
        Assert.Null(s.Value.SortOrder);

        var line = await _svc.CreateAsync(MasterList.ProductLines, Input("cardio-line"), _actor, null);
        Assert.Equal(0, line.Value!.SortOrder);   // default order
    }

    [Fact]
    public async Task Product_line_sort_order_is_limited()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(MasterList.ProductLines, Input() with { SortOrder = -1 }, _actor, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(MasterList.ProductLines, Input() with { SortOrder = 10_001 }, _actor, null)).Error);
    }

    [Fact]
    public async Task Area_parent_must_exist_and_cannot_make_a_loop()
    {
        var gov = (await _svc.CreateAsync(MasterList.Areas, Input("cairo"), _actor, null)).Value!;
        var city = (await _svc.CreateAsync(MasterList.Areas, Input("nasr", "Nasr City", "مدينة نصر") with { ParentId = gov.Id }, _actor, null)).Value!;
        Assert.Equal(gov.Id, city.ParentId);

        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(MasterList.Areas, Input("x") with { ParentId = Guid.NewGuid() }, _actor, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.UpdateAsync(MasterList.Areas, gov.Id, Input("cairo") with { ParentId = gov.Id }, _actor, null)).Error);
        // the governorate under its own city is a loop
        Assert.Equal(AdminError.Invalid, (await _svc.UpdateAsync(MasterList.Areas, gov.Id, Input("cairo") with { ParentId = city.Id }, _actor, null)).Error);
    }

    [Fact]
    public async Task Update_audits_before_and_after_and_can_deactivate()
    {
        var item = (await _svc.CreateAsync(MasterList.ExpenseTypes, Input("fuel", "Fuel", "وقود"), _actor, null)).Value!;
        var r = await _svc.UpdateAsync(MasterList.ExpenseTypes, item.Id, new("fuel", "Fuel", "وقود", Active: false), _actor, null);
        Assert.False(r.Value!.Active);
        var a = _store.Audits.Last();
        Assert.Equal("expense_type.update", a.Action);
        Assert.Contains("\"active\":true", a.BeforeJson);
        Assert.Contains("\"active\":false", a.AfterJson);
        Assert.Empty(await _svc.ListAsync(MasterList.ExpenseTypes, null, false));
        Assert.Single(await _svc.ListAsync(MasterList.ExpenseTypes, null, true));
    }

    [Fact]
    public async Task Delete_removes_unused_items_and_refuses_items_in_use()
    {
        var a = (await _svc.CreateAsync(MasterList.Specialties, Input("a"), _actor, null)).Value!;
        var b = (await _svc.CreateAsync(MasterList.Specialties, Input("b"), _actor, null)).Value!;
        _store.InUse.Add(b.Id);

        Assert.True((await _svc.DeleteAsync(MasterList.Specialties, a.Id, _actor, null)).Succeeded);
        Assert.Equal("specialty.delete", _store.Audits.Last().Action);
        var inUse = await _svc.DeleteAsync(MasterList.Specialties, b.Id, _actor, null);
        Assert.Equal(AdminError.Conflict, inUse.Error);
        Assert.Contains("Deactivate", inUse.Message);
        Assert.Equal(AdminError.NotFound, (await _svc.DeleteAsync(MasterList.Specialties, Guid.NewGuid(), _actor, null)).Error);
    }

    [Fact]
    public async Task Class_list_can_be_filtered_by_kind_and_other_lists_ignore_the_filter()
    {
        await _svc.CreateAsync(MasterList.Classes, Input("a") with { Kind = "doctor" }, _actor, null);
        await _svc.CreateAsync(MasterList.Classes, Input("p") with { Kind = "pharmacy" }, _actor, null);
        await _svc.CreateAsync(MasterList.Specialties, Input("s"), _actor, null);
        Assert.Single(await _svc.ListAsync(MasterList.Classes, "doctor", false));
        Assert.Equal(2, (await _svc.ListAsync(MasterList.Classes, null, false)).Count);
        Assert.Single(await _svc.ListAsync(MasterList.Specialties, "doctor", false));
    }
}
