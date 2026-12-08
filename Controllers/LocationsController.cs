using System.Security.Claims;
using DashLane.Models;
using DashLane.Services;
using Microsoft.AspNetCore.Mvc;

namespace DashLane.Controllers;

[ApiController, Route("locations")]
public class LocationsController(LocationRouteService locations, RideService rides, DriverService drivers, LocationSearchService search) : ControllerBase
{
    [HttpGet("search")]
    public async Task<IActionResult> Search(string? query, double? latitude, double? longitude, bool fallback, CancellationToken ct)
    {
        if (latitude.HasValue != longitude.HasValue || latitude is < -90 or > 90 || longitude is < -180 or > 180 ||
            (latitude == null && (string.IsNullOrWhiteSpace(query) || query.Length > 200))) return BadRequest();
        return Ok(await search.SearchAsync(query, latitude, longitude, fallback, ct));
    }
    /// <summary>Road geometry between two catalogue hubs (cached), for the home page route map.</summary>
    [HttpGet("hub-route")]
    [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any)]
    public async Task<IActionResult> HubRoute(string from, string to, CancellationToken ct)
    {
        if (RideRouteCatalog.Find(from, to) == null) return NotFound();
        var result = await locations.ResolveAsync(new LocationRouteInput(), from, to, null, ct);
        return Ok(new { result.Route.Points, result.Route.DistanceKm, result.Route.DurationMin, result.Estimated });
    }

    [HttpPost("preview")]
    public async Task<IActionResult> Preview(LocationPreviewInput input, CancellationToken ct)
    {
        try
        {
            var result = await locations.ResolveAsync(input, input.OriginId, input.DestinationId, input.Stops, ct);
            var fares = await rides.QuoteAsync(RideRouteCatalog.QuoteRequest(result.Route, 1, false), ct);
            var rates = await rides.FareRatesAsync(ct);
            EstimatePayoutResult? payout = null;
            if (input.ForDriver)
            {
                if (User.Identity?.IsAuthenticated != true || !int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return Unauthorized();
                if (await drivers.FindByMemberAsync(id, ct) is not { Vehicle: not null } profile) return BadRequest(new { message = "Register a vehicle first." });
                if (input.AvailableSeats > profile.Vehicle.PassengerCapacity) return BadRequest(new { message = "Not enough passenger seats." });
                payout = drivers.EstimatePayout(new EstimatePayoutRequest { Tier = profile.Vehicle.Tier,
                    DistanceKm = result.Route.DistanceKm, DurationMin = result.Route.DurationMin, AvailableSeats = input.AvailableSeats });
            }
            return Ok(new { result.Origin, result.Destination, result.Route.DistanceKm, result.Route.DurationMin,
                result.Route.Points, result.Estimated, payout,
                Fares = fares.Select(f => new { Tier = f.Tier.ToString(), f.Fare, f.SurgeMultiplier,
                    Capacity = rates.Single(r => r.Tier == f.Tier).Capacity }) });
        }
        catch (ArgumentException error) { return BadRequest(new { message = error.Message }); }
    }
}

public class LocationPreviewInput : LocationRouteInput
{
    public string? OriginId { get; set; }
    public string? DestinationId { get; set; }
    public bool ForDriver { get; set; }
    [System.ComponentModel.DataAnnotations.Range(1, 6)] public int AvailableSeats { get; set; } = 1;
    [System.ComponentModel.DataAnnotations.MaxLength(5)] public List<PostRouteStopInput> Stops { get; set; } = [];
}
