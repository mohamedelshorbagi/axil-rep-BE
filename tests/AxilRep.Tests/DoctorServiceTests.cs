using AxilRep.Application.Admin;
using AxilRep.Application.Doctors;
using AxilRep.Tests.Support;

namespace AxilRep.Tests;

public class DoctorServiceTests
{
    private readonly InMemoryDoctorStore _store = new();
    private readonly DoctorService _svc;
    private readonly Guid _areaA = Guid.NewGuid(), _areaB = Guid.NewGuid(), _spec = Guid.NewGuid(), _cls = Guid.NewGuid(), _repOne = Guid.NewGuid(), _repTwo = Guid.NewGuid(), _boss = Guid.NewGuid();

    public DoctorServiceTests()
    {
        _svc = new DoctorService(_store);
        _store.Areas.Add(_areaA); _store.Areas.Add(_areaB); _store.Specialties.Add(_spec); _store.DoctorClasses.Add(_cls);
        _store.Reps[_repOne] = new RepRef(_repOne, "Rep One", true); _store.Reps[_repTwo] = new RepRef(_repTwo, "Rep Two", true);
        _store.Reps[Guid.Empty] = new RepRef(Guid.Empty, "Gone", false);
    }

    private DoctorCaller Manager(params string[] scopes) => new(_boss, true, scopes.Length == 0 ? ["global"] : scopes);
    private DoctorCaller Rep(Guid id) => new(id, false, ["global"]);
    private static DoctorInput Input(string name = "Dr Ahmed", Guid? area = null, string? code = null) =>
        new(code, name, "Prof", null, null, area, null, null, null, null, 30, true, [1, 3], "10:00", "14:00");

    private async Task<DoctorView> AddAsync(string name, Guid? area, DoctorCaller? by = null) => (await _svc.CreateAsync(Input(name, area), by ?? Manager(), null)).Value!;

    [Fact]
    public async Task A_manager_creates_a_doctor_and_it_is_audited()
    {
        var r = await _svc.CreateAsync(Input("  Dr Ahmed  ", _areaA, " D-1 ") with { VisitDays = [3, 1, 3] }, Manager(), "1.2.3.4");
        Assert.True(r.Succeeded);
        Assert.Equal("Dr Ahmed", r.Value!.FullName);
        Assert.Equal("D-1", r.Value.Code);
        Assert.Equal([1, 3], r.Value.VisitDays);
        Assert.Equal("doctor.create", Assert.Single(_store.Audits).Action);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_name_is_required(string name) =>
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(Input(name), Manager(), null)).Error);

    [Fact]
    public async Task Fields_are_checked()
    {
        async Task<AdminError?> Check(Func<DoctorInput, DoctorInput> f) => (await _svc.CreateAsync(f(Input(area: _areaA)), Manager(), null)).Error;
        Assert.Equal(AdminError.Invalid, await Check(i => i with { PatientsPerWeek = -1 }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { Latitude = 30 }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { Latitude = 95, Longitude = 10 }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { VisitDays = [0] }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { VisitDays = [8] }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { VisitFrom = "10:00", VisitTo = null }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { VisitFrom = "14:00", VisitTo = "10:00" }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { VisitFrom = "9am", VisitTo = "10:00" }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { SpecialtyId = Guid.NewGuid() }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { ClassId = Guid.NewGuid() }));
        Assert.Equal(AdminError.Invalid, await Check(i => i with { AreaId = Guid.NewGuid() }));
        Assert.Null(await Check(i => i with { SpecialtyId = _spec, ClassId = _cls, VisitDays = null, VisitFrom = null, VisitTo = null }));
    }

    [Fact]
    public async Task A_code_is_used_once_but_a_doctor_keeps_its_own()
    {
        var first = (await _svc.CreateAsync(Input("A", _areaA, "D-1"), Manager(), null)).Value!;
        Assert.Equal(AdminError.Conflict, (await _svc.CreateAsync(Input("B", _areaA, "D-1"), Manager(), null)).Error);
        Assert.True((await _svc.UpdateAsync(first.Id, Input("A2", _areaA, "D-1"), Manager(), null)).Succeeded);
    }

    [Fact]
    public async Task A_rep_cannot_change_anything()
    {
        var d = await AddAsync("A", _areaA);
        var rep = Rep(_repOne);
        Assert.Equal(AdminError.Forbidden, (await _svc.CreateAsync(Input(), rep, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.UpdateAsync(d.Id, Input(), rep, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.AssignAsync(d.Id, new AssignRequest(_repOne, null), rep, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.LinkAsync(d.Id, Guid.NewGuid(), rep, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.SetRepAreasAsync(_repOne, new RepAreasRequest([_areaA]), rep, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.HistoryAsync(d.Id, rep)).Error);
    }

    [Fact]
    public async Task A_rep_sees_only_the_doctors_assigned_to_them()
    {
        var mine = await AddAsync("Mine", _areaA); var other = await AddAsync("Other", _areaA); await AddAsync("Free", _areaA);
        await _svc.AssignAsync(mine.Id, new AssignRequest(_repOne, null), Manager(), null);
        await _svc.AssignAsync(other.Id, new AssignRequest(_repTwo, null), Manager(), null);
        var list = (await _svc.ListAsync(new DoctorQuery(null, null, null, null, null, false, true, 0, 20), Rep(_repOne))).Value!;
        Assert.Equal("Mine", Assert.Single(list.Items).FullName);
        // asking for another rep's doctors, or the unassigned ones, still returns only their own
        var tricky = (await _svc.ListAsync(new DoctorQuery(null, null, null, null, _repTwo, true, true, 0, 20), Rep(_repOne))).Value!;
        Assert.Equal("Mine", Assert.Single(tricky.Items).FullName);
        Assert.True((await _svc.GetAsync(mine.Id, Rep(_repOne))).Succeeded);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(other.Id, Rep(_repOne))).Error);
    }

    [Fact]
    public async Task A_manager_is_limited_to_the_areas_of_their_scope()
    {
        var a = await AddAsync("InA", _areaA); var b = await AddAsync("InB", _areaB);
        var scoped = Manager($"area:{_areaA}");
        var list = (await _svc.ListAsync(new DoctorQuery(null, null, null, null, null, false, false, 0, 20), scoped)).Value!;
        Assert.Equal("InA", Assert.Single(list.Items).FullName);
        Assert.Equal(AdminError.NotFound, (await _svc.GetAsync(b.Id, scoped)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.UpdateAsync(b.Id, Input("x", _areaB), scoped, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.AssignAsync(b.Id, new AssignRequest(_repOne, null), scoped, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.CreateAsync(Input("new", _areaB), scoped, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.UpdateAsync(a.Id, Input("moved", _areaB), scoped, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.SetRepAreasAsync(_repOne, new RepAreasRequest([_areaB]), scoped, null)).Error);
    }

    [Fact]
    public async Task Assigning_moves_the_doctor_and_is_audited_and_assigning_the_same_rep_changes_nothing()
    {
        var d = await AddAsync("A", _areaA);
        var r1 = await _svc.AssignAsync(d.Id, new AssignRequest(_repOne, "  new area "), Manager(), null);
        Assert.Equal(_repOne, r1.Value!.RepId);
        var audits = _store.Audits.Count;
        Assert.True((await _svc.AssignAsync(d.Id, new AssignRequest(_repOne, null), Manager(), null)).Succeeded);
        Assert.Equal(audits, _store.Audits.Count);
        Assert.Equal(_repTwo, (await _svc.AssignAsync(d.Id, new AssignRequest(_repTwo, "moved"), Manager(), null)).Value!.RepId);
        Assert.Null((await _svc.AssignAsync(d.Id, new AssignRequest(null, null), Manager(), null)).Value!.RepId);
        Assert.Equal(["doctor.create", "doctor.assign", "doctor.assign", "doctor.unassign"], _store.Audits.Select(a => a.Action));
    }

    [Fact]
    public async Task Assignment_refuses_an_unknown_or_inactive_rep_an_inactive_doctor_and_a_long_reason()
    {
        var d = await AddAsync("A", _areaA);
        Assert.Equal(AdminError.Invalid, (await _svc.AssignAsync(d.Id, new AssignRequest(Guid.NewGuid(), null), Manager(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AssignAsync(d.Id, new AssignRequest(Guid.Empty, null), Manager(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AssignAsync(d.Id, new AssignRequest(_repOne, new string('x', 501)), Manager(), null)).Error);
        await _svc.UpdateAsync(d.Id, Input("A", _areaA) with { Active = false }, Manager(), null);
        Assert.Equal(AdminError.Conflict, (await _svc.AssignAsync(d.Id, new AssignRequest(_repOne, null), Manager(), null)).Error);
    }

    [Fact]
    public async Task Pharmacies_link_once_and_unknown_ones_are_refused()
    {
        var d = await AddAsync("A", _areaA); var ph = Guid.NewGuid(); _store.Pharmacies.Add(ph);
        Assert.Single((await _svc.LinkAsync(d.Id, ph, Manager(), null)).Value!);
        Assert.Single((await _svc.LinkAsync(d.Id, ph, Manager(), null)).Value!);
        Assert.Equal(2, _store.Audits.Count);   // create + one link
        Assert.Equal(AdminError.Invalid, (await _svc.LinkAsync(d.Id, Guid.NewGuid(), Manager(), null)).Error);
        Assert.Empty((await _svc.UnlinkAsync(d.Id, ph, Manager(), null)).Value!);
    }

    [Fact]
    public async Task A_rep_sees_the_pharmacies_of_their_own_doctor_only()
    {
        var d = await AddAsync("A", _areaA); var ph = Guid.NewGuid(); _store.Pharmacies.Add(ph);
        await _svc.LinkAsync(d.Id, ph, Manager(), null); await _svc.AssignAsync(d.Id, new AssignRequest(_repOne, null), Manager(), null);
        Assert.Single((await _svc.PharmaciesAsync(d.Id, Rep(_repOne))).Value!);
        Assert.Equal(AdminError.NotFound, (await _svc.PharmaciesAsync(d.Id, Rep(_repTwo))).Error);
    }

    [Fact]
    public async Task Territories_are_set_for_an_existing_rep_and_known_areas()
    {
        var done = await _svc.SetRepAreasAsync(_repOne, new RepAreasRequest([_areaA, _areaB, _areaA]), Manager(), null);
        Assert.Equal(2, done.Value!.Count);
        Assert.Equal(AdminError.NotFound, (await _svc.SetRepAreasAsync(Guid.NewGuid(), new RepAreasRequest([_areaA]), Manager(), null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.SetRepAreasAsync(_repOne, new RepAreasRequest([Guid.NewGuid()]), Manager(), null)).Error);
        Assert.Empty((await _svc.SetRepAreasAsync(_repOne, new RepAreasRequest(null), Manager(), null)).Value!);
    }

    [Fact]
    public async Task Paging_is_clamped_and_search_is_trimmed()
    {
        for (var i = 0; i < 3; i++) await AddAsync($"Dr {i}", _areaA);
        var page = (await _svc.ListAsync(new DoctorQuery("  Dr 1 ", null, null, null, null, false, false, -5, 9999), Manager())).Value!;
        Assert.Equal(1, page.Total);
    }

    [Fact]
    public async Task Lookups_are_for_managers_and_pharmacies_follow_the_area_scope()
    {
        Assert.Equal(["Rep One", "Rep Two"], (await _svc.RepsAsync(Manager())).Value!.Select(r => r.FullName).Order());
        Assert.Equal(AdminError.Forbidden, (await _svc.RepsAsync(Rep(_repOne))).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.PharmacyLookupAsync("x", Rep(_repOne))).Error);
        await _svc.PharmacyLookupAsync("  al  ", Manager($"area:{_areaA}"));
        Assert.Equal("al", _store.LastSearch!.Value.Search);
        Assert.Equal([_areaA], _store.LastSearch.Value.Areas);
        await _svc.PharmacyLookupAsync(null, Manager());
        Assert.Null(_store.LastSearch.Value.Areas);
    }
}
