using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace DashLane.Services;

public record LocationSuggestion(string Address, string Name, string Context, double Latitude, double Longitude, string? Id = null);

public class LocationSearchService(IHttpClientFactory clients, IMemoryCache cache)
{
    private static readonly SemaphoreSlim NominatimGate = new(1, 1);
    private static DateTimeOffset NextNominatim;

    public async Task<IReadOnlyList<LocationSuggestion>> SearchAsync(string? query, double? lat, double? lon,
        bool fallback, CancellationToken ct)
    {
        var reverse = lat != null && lon != null;
        var key = FormattableString.Invariant($"geocode:{query}:{lat}:{lon}:{fallback}");
        if (cache.TryGetValue<IReadOnlyList<LocationSuggestion>>(key, out var saved)) return saved!;
        var results = new List<LocationSuggestion>();
        try
        {
            if (!fallback)
            {
                var url = reverse ? FormattableString.Invariant($"https://photon.komoot.io/reverse?lat={lat}&lon={lon}&limit=1")
                    : "https://photon.komoot.io/api/?limit=6&lat=43.59&lon=-79.64&q=" + Uri.EscapeDataString(query ?? "");
                using var json = await Fetch(url, ct);
                foreach (var feature in json.RootElement.GetProperty("features").EnumerateArray())
                {
                    var p = feature.GetProperty("properties");
                    string Value(string name) => p.TryGetProperty(name, out var value) ? value.ToString() : "";
                    var name = Value("name");
                    var street = string.Join(" ", new[] { Value("housenumber"), Value("street") }.Where(s => s.Length > 0));
                    if (name.Length == 0) name = street;
                    var context = string.Join(", ", new[] { street == name ? "" : street, Value("city"), Value("state"), Value("postcode"), Value("country") }.Where(s => s.Length > 0));
                    var xy = feature.GetProperty("geometry").GetProperty("coordinates");
                    var address = string.Join(", ", new[] { name, context }.Where(s => s.Length > 0));
                    if (address.Length <= 200 && address.Length > 0) results.Add(new(address, name, context, xy[1].GetDouble(), xy[0].GetDouble()));
                }
            }
            else
            {
                // Public Nominatim is explicit search/reverse only, globally serialized and cached.
                await NominatimGate.WaitAsync(ct);
                try
                {
                    if (cache.TryGetValue<IReadOnlyList<LocationSuggestion>>(key, out saved)) return saved!;
                    var delay = NextNominatim - DateTimeOffset.UtcNow;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
                    NextNominatim = DateTimeOffset.UtcNow.AddSeconds(1.1);
                    var url = reverse ? FormattableString.Invariant($"https://nominatim.openstreetmap.org/reverse?format=jsonv2&lat={lat}&lon={lon}")
                        : "https://nominatim.openstreetmap.org/search?format=jsonv2&limit=6&q=" + Uri.EscapeDataString(query ?? "");
                    using var json = await Fetch(url, ct);
                    var elements = reverse ? new[] { json.RootElement } : json.RootElement.EnumerateArray().ToArray();
                    foreach (var p in elements)
                    {
                        if (!p.TryGetProperty("display_name", out var label)) continue;
                        var address = label.GetString() ?? "";
                        if (address.Length > 200) address = address[..200];
                        results.Add(new(address, address.Split(',')[0], address,
                            double.Parse(p.GetProperty("lat").GetString()!, CultureInfo.InvariantCulture),
                            double.Parse(p.GetProperty("lon").GetString()!, CultureInfo.InvariantCulture)));
                    }
                }
                finally { NominatimGate.Release(); }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
        { ct.ThrowIfCancellationRequested(); }
        cache.Set<IReadOnlyList<LocationSuggestion>>(key, results, results.Count == 0 ? TimeSpan.FromSeconds(20) : TimeSpan.FromHours(12));
        return results;
    }

    private async Task<JsonDocument> Fetch(string url, CancellationToken ct)
    {
        using var response = await clients.CreateClient("nominatim").GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }
}
