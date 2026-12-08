using System.Globalization;
using System.Text.Json;
using DashLane.Models;
using Microsoft.Extensions.Caching.Memory;

namespace DashLane.Services;

/// <summary>Never trusts client distance or duration. OSRM failure uses a server-side estimate.</summary>
public class LocationRouteService(IHttpClientFactory clients, IMemoryCache cache, IHostEnvironment environment)
{
    /// <summary>
    /// The public OSRM server only offers TLS 1.3, which .NET 8 cannot negotiate on macOS.
    /// Local development retries over plain HTTP; production hosts (Linux/Windows) keep HTTPS.
    /// </summary>
    private async Task<HttpResponseMessage> GetRouteAsync(string query, CancellationToken ct)
    {
        var client = clients.CreateClient("routing");
        try { return await client.GetAsync("https://router.project-osrm.org" + query, ct); }
        catch (HttpRequestException ex) when (environment.IsDevelopment() &&
            ex.InnerException is System.Security.Authentication.AuthenticationException)
        { return await client.GetAsync("http://router.project-osrm.org" + query, ct); }
    }

    public static RidePlace Resolve(string? id, string? address, double? latitude, double? longitude)
    {
        var hub = RideRouteCatalog.View.Places.FirstOrDefault(p => p.Id == id);
        if (latitude == null && longitude == null && hub != null) return hub;
        if (latitude is not >= -90 or not <= 90 || longitude is not >= -180 or not <= 180 ||
            string.IsNullOrWhiteSpace(address) || address.Trim().Length > 200)
            throw new ArgumentException("Select a location with a valid address and coordinates.");
        return new(hub != null && RideService.DistanceKm(hub.Latitude, hub.Longitude, latitude.Value, longitude.Value) < .02
            ? hub.Id : "", address.Trim(), address.Trim(), latitude.Value, longitude.Value);
    }

    public async Task<ResolvedLocationRoute> ResolveAsync(LocationRouteInput input, string? originId,
        string? destinationId, IReadOnlyList<PostRouteStopInput>? stops, CancellationToken ct)
    {
        var origin = Resolve(originId, input.OriginAddress, input.OriginLatitude, input.OriginLongitude);
        var destination = Resolve(destinationId, input.DestinationAddress, input.DestinationLatitude, input.DestinationLongitude);
        var points = new List<RideMapPoint> { new(origin.Latitude, origin.Longitude) };
        foreach (var stop in stops ?? [])
        {
            var place = Resolve(stop.PlaceId, stop.Address, stop.Latitude, stop.Longitude);
            points.Add(new(place.Latitude, place.Longitude));
        }
        points.Add(new(destination.Latitude, destination.Longitude));
        if (points.Count > 7) throw new ArgumentException("Choose at most five intermediate stops.");
        for (var i = 0; i < points.Count; i++)
            for (var j = i + 1; j < points.Count; j++)
                if (RideService.DistanceKm(points[i].Latitude, points[i].Longitude, points[j].Latitude, points[j].Longitude) < .01)
                    throw new ArgumentException("Choose different locations for every stop.");
        var key = "road:" + string.Join(";", points.Select(p => FormattableString.Invariant($"{p.Longitude:F6},{p.Latitude:F6}")));
        if (cache.TryGetValue<(RidePreview Route, bool Estimated)>(key, out var cached))
            return new(origin, destination, cached.Route with { PickupId = origin.Id, DestinationId = destination.Id }, cached.Estimated);
        double km = 0;
        for (var i = 1; i < points.Count; i++) km += RideService.DistanceKm(points[i-1].Latitude, points[i-1].Longitude, points[i].Latitude, points[i].Longitude);
        if (km > 8000) throw new ArgumentException("This route exceeds the supported trip distance.");
        var distance = Math.Max(.01m, Math.Round((decimal)(km * 1.25), 2));
        // Average speed rises from ~30 km/h on city trips to ~80 km/h once highways dominate.
        var speed = Math.Clamp(30m + distance * .8m, 30m, 80m);
        var duration = Math.Max(1m, Math.Round(distance / speed * 60m, 1));
        var geometry = points.ToArray();
        var estimated = true;
        try
        {
            using var response = await GetRouteAsync("/route/v1/driving/" + key[5..] + "?overview=full&geometries=geojson", ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var route = json.RootElement.GetProperty("routes")[0];
            var roadKm = route.GetProperty("distance").GetDecimal() / 1000m;
            var roadMin = route.GetProperty("duration").GetDecimal() / 60m;
            if (roadKm > 0 && roadKm <= 10000 && roadMin > 0 && roadMin <= 10080)
            {
                distance = Math.Max(.01m, Math.Round(roadKm, 2, MidpointRounding.AwayFromZero)); duration = Math.Max(.1m, Math.Round(roadMin, 1));
                geometry = route.GetProperty("geometry").GetProperty("coordinates").EnumerateArray()
                    .Select(p => new RideMapPoint(p[1].GetDouble(), p[0].GetDouble())).ToArray();
                estimated = false;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException or TaskCanceledException or IndexOutOfRangeException or FormatException or OverflowException)
        { ct.ThrowIfCancellationRequested(); }
        var preview = new RidePreview(origin.Id, destination.Id, distance, duration, geometry);
        cache.Set(key, (preview, estimated), TimeSpan.FromMinutes(5));
        return new(origin, destination, preview, estimated);
    }
}
