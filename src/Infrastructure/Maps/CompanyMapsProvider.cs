using System.Globalization;
using System.Text.Json;
using AxilRep.Application.Plans;
using AxilRep.Application.Providers;

namespace AxilRep.Infrastructure.Maps;

/// <summary>The one HTTP client for map provider calls (shared, so sockets are reused; replaced in tests).</summary>
public sealed record MapsHttp(HttpClient Client);

/// <summary>Road distances from the provider the company set up (company settings, else configuration), looked up on every call so a change needs no restart.</summary>
public sealed class CompanyRoadDistanceProvider(MapsProviderService maps, MapsHttp http) : IRoadDistanceProvider
{
    public async Task<RoadMatrix?> GetMatrixAsync(IReadOnlyList<(double Latitude, double Longitude)> points, CancellationToken ct = default)
    {
        var s = await maps.EffectiveAsync(ct);
        return s.Provider == "google" && s.ApiKey is { } key
            ? await new GoogleRoadDistanceProvider(http.Client, new MapsOptions { Provider = "google", ApiKey = key }).GetMatrixAsync(points, ct)
            : null;
    }
}

/// <summary>Checks a Google key with one Distance Matrix request between two points in Cairo, the same API the planner uses.</summary>
public sealed class MapsKeyTester(MapsHttp http) : IMapsKeyTester
{
    public async Task<ProviderTestResult> TestAsync(string provider, string apiKey, CancellationToken ct = default)
    {
        if (provider != "google") return new(false, "UNSUPPORTED", $"Provider '{provider}' cannot be tested.");
        var url = string.Create(CultureInfo.InvariantCulture, $"{GoogleRoadDistanceProvider.Endpoint}?origins=30.0444,31.2357&destinations=30.0626,31.2497&mode=driving&units=metric&key={Uri.EscapeDataString(apiKey)}");
        try
        {
            using var response = await http.Client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) return new(false, $"HTTP_{(int)response.StatusCode}", "Google did not answer the request.");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var status = doc.RootElement.TryGetProperty("status", out var st) ? st.GetString() ?? "UNKNOWN" : "UNKNOWN";
            var message = doc.RootElement.TryGetProperty("error_message", out var em) ? em.GetString() : null;
            return new(status == "OK", status, status == "OK" ? "The key works with the Distance Matrix API." : message);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new(false, "UNREACHABLE", "Google could not be reached or answered something unexpected.");
        }
    }
}
