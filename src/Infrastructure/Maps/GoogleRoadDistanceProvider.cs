using System.Globalization;
using System.Text.Json;
using AxilRep.Application.Plans;

namespace AxilRep.Infrastructure.Maps;

/// <summary>Per-company map settings from the "Maps" configuration section. Provider "none" (default) uses the straight-line estimate; "google" needs ApiKey.</summary>
public sealed class MapsOptions
{
    public const string SectionName = "Maps";
    public string Provider { get; set; } = "none";
    public string? ApiKey { get; set; }
}

/// <summary>Road distances from the Google Distance Matrix API. Calls are cut into blocks of 10 x 10 places, which keeps each request inside Google's element limit.</summary>
public sealed class GoogleRoadDistanceProvider(HttpClient http, MapsOptions options) : IRoadDistanceProvider
{
    public const int Block = 10;
    public const string Endpoint = "https://maps.googleapis.com/maps/api/distancematrix/json";

    public async Task<RoadMatrix?> GetMatrixAsync(IReadOnlyList<(double Latitude, double Longitude)> points, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey) || points.Count == 0) return null;
        var m = new double?[points.Count][];
        for (var i = 0; i < points.Count; i++) m[i] = new double?[points.Count];
        for (var fromAt = 0; fromAt < points.Count; fromAt += Block)
            for (var toAt = 0; toAt < points.Count; toAt += Block)
            {
                var from = points.Skip(fromAt).Take(Block).ToList(); var to = points.Skip(toAt).Take(Block).ToList();
                var url = $"{Endpoint}?origins={Join(from)}&destinations={Join(to)}&mode=driving&units=metric&key={Uri.EscapeDataString(options.ApiKey)}";
                using var response = await http.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.GetProperty("status").GetString() != "OK") return null;
                var rows = doc.RootElement.GetProperty("rows");
                for (var r = 0; r < from.Count && r < rows.GetArrayLength(); r++)
                {
                    var elements = rows[r].GetProperty("elements");
                    for (var c = 0; c < to.Count && c < elements.GetArrayLength(); c++)
                    {
                        var e = elements[c];
                        if (e.GetProperty("status").GetString() == "OK") m[fromAt + r][toAt + c] = e.GetProperty("distance").GetProperty("value").GetDouble();
                    }
                }
            }
        return new RoadMatrix(m, "google");
    }

    private static string Join(IEnumerable<(double Latitude, double Longitude)> p) =>
        string.Join("|", p.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Latitude:0.######},{x.Longitude:0.######}")));
}
