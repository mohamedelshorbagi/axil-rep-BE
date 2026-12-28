using AxilRep.Application.Admin;
using AxilRep.Application.Frequency;

namespace AxilRep.Tests;

public class FrequencyTests
{
    private readonly FakeCoreRateStore _people = new();
    private readonly FakeFrequencyStore _store = new();
    private readonly Guid _am = Guid.NewGuid(), _dm = Guid.NewGuid(), _rep = Guid.NewGuid(), _doctor = Guid.NewGuid(), _visit = Guid.NewGuid();

    public FrequencyTests()
    {
        _people.People.AddRange([new(_am, "Area", "area_manager", null), new(_dm, "District", "district_manager", _am), new(_rep, "Rep", "medical_rep", _dm)]);
        foreach (var who in new[] { _rep, _dm, _am }) _store.Credits.Add(new(_visit, _doctor, "Dr A", who, 3));
    }

    private FrequencyService Svc() => new(_people, _store);

    [Fact]
    public async Task A_triple_visit_counts_once_for_the_doctor_and_once_for_each_person()
    {
        var doctor = Assert.Single((await Svc().ReportAsync("2026-12", null, _am)).Value!.Doctors);
        Assert.Equal((1, 0, 0, 1), (doctor.Visits, doctor.Single, doctor.Double, doctor.Triple));
        Assert.Equal([1, 1, 1], doctor.ByEmployee.Select(e => e.Visits));
    }

    [Fact]
    public async Task Only_the_viewers_part_of_the_tree_is_returned()
    {
        var doctor = Assert.Single((await Svc().ReportAsync("2026-12", null, _rep)).Value!.Doctors);
        Assert.Equal(_rep, Assert.Single(doctor.ByEmployee).UserId);
        Assert.Equal(AdminError.Forbidden, (await Svc().ReportAsync("2026-12", _am, _rep)).Error);
        Assert.Equal(AdminError.Invalid, (await Svc().ReportAsync("december", null, _rep)).Error);
    }
}

internal sealed class FakeFrequencyStore : IFrequencyStore
{
    public List<VisitCredit> Credits { get; } = [];
    public Task<IReadOnlyList<VisitCredit>> CreditsAsync(Guid[] users, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<VisitCredit>>(Credits.Where(c => users.Contains(c.UserId)).ToList());
}
