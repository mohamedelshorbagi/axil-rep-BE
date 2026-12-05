using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class CatalogServiceTests
{
    private readonly InMemoryProductStore _store = new();
    private readonly FakeStock _stock = new();
    private readonly CatalogService _svc;
    private readonly Guid _line = Guid.NewGuid();
    private readonly Guid _actor = Guid.NewGuid();

    public CatalogServiceTests()
    {
        _store.Lines.Add(_line);
        _svc = new CatalogService(_store, _stock);
    }

    private ProductInput Input(string code = "P1", decimal pharmacy = 100m, decimal pub = 120m) => new(code, _line, "Panadol", "بانادول", pharmacy, pub);

    [Theory]
    [InlineData("auto", null, false)]      // no stock data yet: counts as in stock
    [InlineData("auto", 5, false)]
    [InlineData("auto", 0, true)]
    [InlineData("auto", -2, true)]
    [InlineData("unavailable", 50, true)]  // manual out of stock wins over stock
    [InlineData("available", 0, false)]    // manual available wins over zero stock
    public void Pre_order_follows_stock_and_the_manual_override(string over, int? stock, bool expected) =>
        Assert.Equal(expected, CatalogService.IsPreOrder(over, stock));

    [Fact]
    public async Task Create_trims_audits_and_returns_the_product_with_availability()
    {
        var r = await _svc.CreateAsync(Input(" P1 ") with { Dose = "  ", UseEn = " For pain " }, _actor, "1.1.1.1");
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal("P1", r.Value!.Code);
        Assert.Null(r.Value.Dose);
        Assert.Equal("For pain", r.Value.UseEn);
        Assert.Equal("auto", r.Value.AvailabilityOverride);
        Assert.False(r.Value.PreOrder);
        var a = Assert.Single(_store.Audits);
        Assert.Equal("product.create", a.Action);
        Assert.Equal(r.Value.Id.ToString(), a.EntityId);
        Assert.Equal(_actor, a.ActorUserId);
    }

    [Theory]
    [InlineData("", "A", "ب", 1, 1, 0)]
    [InlineData("C", "", "ب", 1, 1, 0)]
    [InlineData("C", "A", "", 1, 1, 0)]
    [InlineData("C", "A", "ب", -1, 1, 0)]
    [InlineData("C", "A", "ب", 1, 1.234, 0)]
    [InlineData("C", "A", "ب", 1, 1, 101)]
    [InlineData("C", "A", "ب", 1, 1, -1)]
    public async Task Invalid_input_is_rejected_and_nothing_is_saved(string code, string en, string ar, double pharmacy, double pub, double disc)
    {
        var r = await _svc.CreateAsync(new ProductInput(code, _line, en, ar, (decimal)pharmacy, (decimal)pub, ProductDiscountPct: (decimal)disc), _actor, null);
        Assert.Equal(AdminError.Invalid, r.Error);
        Assert.Empty(_store.Products);
        Assert.Empty(_store.Audits);
    }

    [Fact]
    public async Task The_line_must_exist_and_the_code_must_be_unique()
    {
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(Input() with { LineId = Guid.NewGuid() }, _actor, null)).Error);
        Assert.True((await _svc.CreateAsync(Input(), _actor, null)).Succeeded);
        Assert.Equal(AdminError.Conflict, (await _svc.CreateAsync(Input(), _actor, null)).Error);
    }

    [Fact]
    public async Task Update_changes_fields_audits_before_and_after_and_keeps_the_override()
    {
        var p = (await _svc.CreateAsync(Input(), _actor, null)).Value!;
        await _svc.SetOverrideAsync(p.Id, "unavailable", _actor, null);
        var r = await _svc.UpdateAsync(p.Id, Input("P1", 90m, 110m) with { Active = false }, _actor, "2.2.2.2");
        Assert.True(r.Succeeded, r.Message);
        Assert.Equal(90m, r.Value!.PharmacyPrice);
        Assert.False(r.Value.Active);
        Assert.Equal("unavailable", r.Value.AvailabilityOverride);
        var a = _store.Audits.Last();
        Assert.Equal("product.update", a.Action);
        Assert.Contains("\"pharmacyPrice\":100", a.BeforeJson);
        Assert.Contains("\"pharmacyPrice\":90", a.AfterJson);
    }

    [Fact]
    public async Task Update_allows_keeping_its_own_code_but_not_taking_another_products()
    {
        var a = (await _svc.CreateAsync(Input("A"), _actor, null)).Value!;
        await _svc.CreateAsync(Input("B"), _actor, null);
        Assert.True((await _svc.UpdateAsync(a.Id, Input("A", 5m, 6m), _actor, null)).Succeeded);
        Assert.Equal(AdminError.Conflict, (await _svc.UpdateAsync(a.Id, Input("B"), _actor, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.UpdateAsync(Guid.NewGuid(), Input("Z"), _actor, null)).Error);
    }

    [Fact]
    public async Task Availability_override_is_validated_audited_and_not_logged_when_unchanged()
    {
        var p = (await _svc.CreateAsync(Input(), _actor, null)).Value!;
        Assert.Equal(AdminError.Invalid, (await _svc.SetOverrideAsync(p.Id, "maybe", _actor, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SetOverrideAsync(p.Id, null, _actor, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.SetOverrideAsync(Guid.NewGuid(), "auto", _actor, null)).Error);

        var r = await _svc.SetOverrideAsync(p.Id, "unavailable", _actor, null);
        Assert.True(r.Value!.PreOrder);
        Assert.Equal("product.availability", _store.Audits.Last().Action);
        var count = _store.Audits.Count;
        await _svc.SetOverrideAsync(p.Id, "unavailable", _actor, null);
        Assert.Equal(count, _store.Audits.Count);
    }

    [Fact]
    public async Task List_marks_pre_order_from_stock_and_hides_inactive_unless_asked()
    {
        var inStock = (await _svc.CreateAsync(Input("A"), _actor, null)).Value!;
        var empty = (await _svc.CreateAsync(Input("B"), _actor, null)).Value!;
        var off = (await _svc.CreateAsync(Input("C") with { Active = false }, _actor, null)).Value!;
        _stock.Levels[inStock.Id] = 12;
        _stock.Levels[empty.Id] = 0;

        var page = await _svc.ListAsync(new ProductQuery(), default);
        Assert.Equal(2, page.Total);
        Assert.False(page.Items.Single(p => p.Code == "A").PreOrder);
        Assert.Equal(12, page.Items.Single(p => p.Code == "A").AvailableStock);
        Assert.True(page.Items.Single(p => p.Code == "B").PreOrder);
        Assert.Equal(3, (await _svc.ListAsync(new ProductQuery(IncludeInactive: true), default)).Total);
        Assert.Null(await _svc.GetAsync(off.Id, false));
        Assert.NotNull(await _svc.GetAsync(off.Id, true));
    }

    [Fact]
    public async Task List_filters_by_line_and_search_and_pages_with_a_cap()
    {
        var other = Guid.NewGuid();
        _store.Lines.Add(other);
        await _svc.CreateAsync(Input("A1"), _actor, null);
        await _svc.CreateAsync(Input("A2") with { LineId = other, NameEn = "Cataflam" }, _actor, null);
        await _svc.CreateAsync(Input("A3"), _actor, null);
        Assert.Equal(2, (await _svc.ListAsync(new ProductQuery(LineId: _line), default)).Total);
        Assert.Single((await _svc.ListAsync(new ProductQuery(Search: " catafl"), default)).Items);
        Assert.Equal(["A2"], (await _svc.ListAsync(new ProductQuery(Skip: 1, Take: 1), default)).Items.Select(p => p.Code));
        Assert.Equal(3, (await _svc.ListAsync(new ProductQuery(Skip: -5, Take: 9999), default)).Items.Count);
    }
}
