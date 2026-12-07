using System.Globalization;
using AxilRep.Application.Admin;
using AxilRep.Application.Config;

namespace AxilRep.Application.Plans;

/// <summary>
/// Builds weekly plan options for a rep from their doctors (and linked pharmacies) by road distance. Three strategies are tried and the options come back
/// shortest first: a nearest-stop route from the farthest place, the same from the most central place, and an area sweep around the middle.
/// Road distances come from the company's map service; without one (or when it fails) an estimate from straight-line distance is used and the source says so.
/// The options are proposals: nothing is saved until the rep saves one as their plan.
/// </summary>
public sealed class PlanOptionService(IPlanStore store, IPlanPointStore points, IRoadDistanceProvider roads, ICompanyConfigStore config)
{
    public const int MaxPlaces = 80, DefaultPerDay = 8, MinSlot = 15, MaxSlot = 180, DefaultSlot = 45;
    public const double RoadFactor = 1.4;   // road length is usually 1.3-1.5 x straight line
    private static readonly int[] DefaultWorkDays = [7, 1, 2, 3, 4];   // Sunday to Thursday (Friday and Saturday are the weekend)
    private static AdminResult<T> Fail<T>(AdminError e, string m) => AdminResult<T>.Fail(e, m);

    private static int IsoDay(DateOnly d) => d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;

    public async Task<AdminResult<GeneratedOptions>> GenerateAsync(DateOnly weekStart, GenerateOptionsRequest r, PlanCaller who, CancellationToken ct = default)
    {
        if (!who.CanEdit) return Fail<GeneratedOptions>(AdminError.Forbidden, "You cannot plan visits");
        var s = await config.GetSettingsAsync(["planning.week_start_day"], ct);
        var startDay = s.TryGetValue("planning.week_start_day", out var d) && int.TryParse(d, out var dn) && dn is >= 1 and <= 7 ? dn : PlanService.DefaultWeekStart;
        if (IsoDay(weekStart) != startDay) return Fail<GeneratedOptions>(AdminError.Invalid, "A plan starts on the first day of the week");

        var workDays = (r.WorkDays is { Count: > 0 } ? r.WorkDays : DefaultWorkDays).Distinct().ToList();
        if (workDays.Any(x => x is < 1 or > 7)) return Fail<GeneratedOptions>(AdminError.Invalid, "Days of the week are 1 (Monday) to 7 (Sunday)");
        var slot = r.SlotMinutes ?? DefaultSlot;
        if (slot is < MinSlot or > MaxSlot) return Fail<GeneratedOptions>(AdminError.Invalid, $"Minutes per visit are {MinSlot} to {MaxSlot}");
        if (!TimeOnly.TryParseExact(r.StartTime ?? "09:00", "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) return Fail<GeneratedOptions>(AdminError.Invalid, "The start time is HH:mm");
        if (r.PerDay is { } pd && (pd < 1 || pd > PlanService.MaxItemsPerDay)) return Fail<GeneratedOptions>(AdminError.Invalid, $"Visits a day are 1 to {PlanService.MaxItemsPerDay}");
        var days = Enumerable.Range(0, 7).Select(weekStart.AddDays).Where(x => workDays.Contains(IsoDay(x))).ToList();
        if (days.Count == 0) return Fail<GeneratedOptions>(AdminError.Invalid, "The week has none of those days");

        // who can be planned
        var doctors = (await store.AssignedDoctorsAsync(who.UserId, ct)).ToDictionary(x => x.Id);
        var pharmacies = r.IncludePharmacies ? (await store.LinkedPharmaciesAsync(who.UserId, ct)).ToDictionary(x => x.Id) : [];
        if (r.DoctorIds is { Count: > 0 } wanted && wanted.Any(id => !doctors.ContainsKey(id))) return Fail<GeneratedOptions>(AdminError.Invalid, "A doctor is not assigned to you");
        var located = (await points.PointsAsync(who.UserId, r.IncludePharmacies, ct)).ToDictionary(p => (p.IsDoctor, p.Id));
        var skipped = new List<SkippedPlace>();
        var places = new List<Place>();
        foreach (var doc in doctors.Values.Where(x => r.DoctorIds is not { Count: > 0 } || r.DoctorIds.Contains(x.Id)))
        {
            if (located.TryGetValue((true, doc.Id), out var p)) places.Add(new Place(doc.Id, true, doc.Name, p.Latitude, p.Longitude, doc));
            else skipped.Add(new SkippedPlace(doc.Id, null, doc.Name, "no_location"));
        }
        foreach (var ph in pharmacies.Values)
        {
            if (located.TryGetValue((false, ph.Id), out var p)) places.Add(new Place(ph.Id, false, ph.Name, p.Latitude, p.Longitude, null));
            else skipped.Add(new SkippedPlace(null, ph.Id, ph.Name, "no_location"));
        }
        if (places.Count == 0) return Fail<GeneratedOptions>(AdminError.Invalid, "There are no doctors or pharmacies with a map location to plan");
        if (places.Count > MaxPlaces) return Fail<GeneratedOptions>(AdminError.Invalid, $"Choose at most {MaxPlaces} places to plan at once");

        var matrix = await MatrixAsync(places, ct);

        // how many days and visits a day
        var perDay = Math.Clamp(Math.Max(r.PerDay ?? DefaultPerDay, (int)Math.Ceiling(places.Count / (double)days.Count)), 1, PlanService.MaxItemsPerDay);
        var capacity = days.Count * perDay;
        var dropped = new HashSet<Guid>();
        if (places.Count > capacity)
        {
            // more places than the week can take: the farthest from the centre are left out and reported
            var (cLat0, cLng0) = Centre(places);
            foreach (var p in places.OrderByDescending(p => Haversine(p.Lat, p.Lng, cLat0, cLng0)).ThenBy(p => p.Id).Take(places.Count - capacity))
            {
                dropped.Add(p.Id);
                skipped.Add(new SkippedPlace(p.IsDoctor ? p.Id : null, p.IsDoctor ? null : p.Id, p.Name, "no_room_in_week"));
            }
        }
        var keep = Enumerable.Range(0, places.Count).Where(i => !dropped.Contains(places[i].Id)).ToList();
        var k = (int)Math.Ceiling(keep.Count / (double)perDay);

        var (cLat, cLng) = Centre(keep.Select(i => places[i]).ToList());
        int Farthest() => keep.OrderByDescending(i => Haversine(places[i].Lat, places[i].Lng, cLat, cLng)).ThenBy(i => i).First();
        int Nearest() => keep.OrderBy(i => Haversine(places[i].Lat, places[i].Lng, cLat, cLng)).ThenBy(i => i).First();

        var strategies = new List<(string Code, string Name, List<List<int>> Days)>
        {
            ("nearest_route", "Nearest-stop route", Chunk(Chain(Farthest(), keep, matrix), k)),
            ("central_start", "Route from the centre", Chunk(Chain(Nearest(), keep, matrix), k)),
            ("area_sweep", "Area by area", Chunk(keep.OrderBy(i => Math.Atan2(places[i].Lat - cLat, places[i].Lng - cLng)).ThenBy(i => i).ToList(), k)
                .Select(day => Chain(day[0], day, matrix)).ToList())
        };

        var options = new List<GeneratedOption>();
        foreach (var (code, name, plan) in strategies)
        {
            var dayMetres = plan.Select(day => (long)Math.Round(Length(day, matrix))).ToList();
            var content = new List<PlanDayInput>(); var outside = 0;
            for (var di = 0; di < plan.Count; di++)
            {
                var items = new List<PlanItemInput>(); var t = start;
                foreach (var idx in plan[di])
                {
                    var p = places[idx];
                    if (p.Doctor is { } doc) t = Within(doc, t);
                    var time = t.ToString("HH:mm", CultureInfo.InvariantCulture);
                    string? reason = null;
                    if (p.Doctor is { } dd && PlanService.IsOutside(dd, days[di], t)) { reason = "Added by the automatic plan outside the usual visit days or hours"; outside++; }
                    items.Add(new PlanItemInput(time, p.IsDoctor ? p.Id : null, p.IsDoctor ? null : p.Id, reason));
                    t = t.AddMinutes(slot) < t ? new TimeOnly(23, 59) : t.AddMinutes(slot);
                }
                content.Add(new PlanDayInput(days[di], "field", null, items));
            }
            options.Add(new GeneratedOption(code, name, dayMetres.Sum(), dayMetres, outside, new PlanContent(content)));
        }
        return AdminResult<GeneratedOptions>.Ok(new GeneratedOptions(weekStart, matrix.Source, options.OrderBy(o => o.TotalMetres).ThenBy(o => o.OutsideHours).ThenBy(o => o.Code, StringComparer.Ordinal).ToList(), skipped));
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------------------------

    private sealed record Place(Guid Id, bool IsDoctor, string Name, double Lat, double Lng, PlanDoctor? Doctor);
    private sealed record Matrix(double[][] M, string Source);

    private async Task<Matrix> MatrixAsync(IReadOnlyList<Place> places, CancellationToken ct)
    {
        RoadMatrix? road = null;
        try { road = await roads.GetMatrixAsync(places.Select(p => (p.Lat, p.Lng)).ToList(), ct); }
        catch (Exception) { /* the map service is down or refused: use the estimate */ }
        if (road is not null && (road.Metres.Length != places.Count || road.Metres.Any(row => row.Length != places.Count))) road = null;
        var m = new double[places.Count][]; var estimated = road is null;
        for (var i = 0; i < places.Count; i++)
        {
            m[i] = new double[places.Count];
            for (var j = 0; j < places.Count; j++)
            {
                if (i == j) continue;
                if (road?.Metres[i][j] is { } v && v >= 0) m[i][j] = v;
                else { m[i][j] = Haversine(places[i].Lat, places[i].Lng, places[j].Lat, places[j].Lng) * RoadFactor; estimated = true; }
            }
        }
        return new Matrix(m, estimated ? "straight_line_estimate" : road!.Source);
    }

    private static double Length(IReadOnlyList<int> day, Matrix m) { double sum = 0; for (var i = 1; i < day.Count; i++) sum += m.M[day[i - 1]][day[i]]; return sum; }

    /// <summary>Nearest-neighbour order: from the start, always go to the nearest place not yet visited.</summary>
    private static List<int> Chain(int start, IEnumerable<int> set, Matrix m)
    {
        var left = set.ToHashSet(); left.Remove(start);
        var order = new List<int> { start }; var cur = start;
        while (left.Count > 0)
        {
            var next = left.OrderBy(i => m.M[cur][i]).ThenBy(i => i).First();
            order.Add(next); left.Remove(next); cur = next;
        }
        return order;
    }

    /// <summary>Cuts an order into k runs of nearly equal size, keeping the order.</summary>
    private static List<List<int>> Chunk(IReadOnlyList<int> order, int k)
    {
        var result = new List<List<int>>(); var at = 0;
        for (var i = 0; i < k; i++)
        {
            var size = order.Count / k + (i < order.Count % k ? 1 : 0);
            result.Add(order.Skip(at).Take(size).ToList()); at += size;
        }
        return result;
    }

    private static (double Lat, double Lng) Centre(IReadOnlyCollection<Place> p) => (p.Average(x => x.Lat), p.Average(x => x.Lng));

    private static TimeOnly Within(PlanDoctor d, TimeOnly t)
    {
        if (d.VisitFrom is null || d.VisitTo is null
            || !TimeOnly.TryParseExact(d.VisitFrom, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            || !TimeOnly.TryParseExact(d.VisitTo, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)) return t;
        return t < from ? from : t > to ? to : t;
    }

    public static double Haversine(double lat1, double lng1, double lat2, double lng2)
    {
        const double R = 6371000; static double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1); var dLng = Rad(lng2 - lng1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }
}
