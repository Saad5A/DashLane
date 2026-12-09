using System.Security.Claims;
using DashLane.Models;
using DashLane.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DashLane.Controllers;

[ApiController]
[Authorize]
[Route("api/driver")]
public class DriverApiController(DriverService drivers, RideService rides, MembershipService membership, LocationRouteService locations) : ControllerBase
{
    [HttpGet("earnings")]
    public async Task<IActionResult> Earnings(CancellationToken ct)
    {
        if (await CurrentMemberIdAsync() is not int memberId) return Unauthorized();
        var earnings = await drivers.CompletedEarningsAsync(memberId, ct);
        return earnings == null ? NotFound() : Ok(new { completedEarnings = earnings.Value });
    }

    [HttpGet("verification")]
    public async Task<ActionResult<DriverVerificationStatus>> Verification(CancellationToken ct)
    {
        if (await CurrentMemberIdAsync() is not int memberId)
            return Unauthorized();
        return Ok(await drivers.VerificationStatusAsync(memberId, ct));
    }

    [HttpPost("route-preview")]
    public async Task<IActionResult> RoutePreview(DriverRoutePreviewRequest request, CancellationToken ct)
    {
        if (await CurrentMemberIdAsync() is not int memberId) return Unauthorized();
        if (await drivers.FindByMemberAsync(memberId, ct) is not { Vehicle: not null } profile)
            return BadRequest(new { message = "Register your vehicle before planning a route." });
        if (request.AvailableSeats > profile.Vehicle.PassengerCapacity)
            return BadRequest(new { message = "Seat count exceeds your registered vehicle capacity." });
        try
        {
            var resolved = await locations.ResolveAsync(request, request.OriginPlaceId, request.DestinationPlaceId, request.Stops, ct);
            var metrics = resolved.Route;
            var payout = drivers.EstimatePayout(new EstimatePayoutRequest {
                Tier = profile.Vehicle.Tier, DistanceKm = metrics.DistanceKm,
                DurationMin = metrics.DurationMin, AvailableSeats = request.AvailableSeats
            });
            return Ok(new { metrics.DistanceKm, metrics.DurationMin,
                payout.EstimatedPricePerSeat, payout.EstimatedTotalEarnings });
        }
        catch (ArgumentException error) { return BadRequest(new { message = error.Message }); }
    }

    [HttpPost("estimate-payout")]
    public async Task<ActionResult<EstimatePayoutResult>> EstimatePayout(EstimatePayoutRequest request, CancellationToken ct)
    {
        if (await CurrentMemberIdAsync() is null)
            return Unauthorized();
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        try
        {
            return Ok(drivers.EstimatePayout(request));
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("toggle-availability")]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult<ToggleAvailabilityResult>> ToggleAvailability(ToggleAvailabilityRequest request,
        CancellationToken ct)
    {
        if (await CurrentMemberIdAsync() is not int memberId)
            return Unauthorized();

        var result = await drivers.ToggleAvailabilityAsync(memberId, request, ct);
        return result == null
            ? BadRequest(new { message = "Going online requires an approved driver profile and a current location." })
            : Ok(result);
    }

    [HttpPost("requests/{bookingId:guid}/respond")]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult<DispatchResult>> Respond(Guid bookingId, DriverRequestRespondInput input,
        CancellationToken ct)
    {
        if (await CurrentMemberIdAsync() is not int memberId)
            return Unauthorized();
        if (!ModelState.IsValid || input.Action is not DriverRequestAction action)
            return ValidationProblem(ModelState);

        var result = await rides.RespondAsync(bookingId, memberId, action, ct);
        return result == null
            ? Conflict(new { message = "This ride request is unavailable or the action is no longer valid." })
            : Ok(result);
    }

    [HttpPost("simulate-request")]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult<IncomingRiderRequestView>> SimulateRequest(SimulateRequestInput input,
        [FromServices] IWebHostEnvironment environment, [FromServices] IConfiguration configuration,
        CancellationToken ct)
    {
        if (await CurrentMemberIdAsync() is not int memberId)
            return Unauthorized();
        if (!environment.IsDevelopment() || !configuration.GetValue<bool>("Demo:Enabled"))
            return NotFound();
        if (input.PostedRideId == Guid.Empty)
            return BadRequest(new { message = "A posted ride id is required." });

        var (request, error) = await drivers.SimulateIncomingRequestAsync(memberId, input.PostedRideId, ct);
        return error != null || request == null
            ? BadRequest(new { message = error ?? "Unable to simulate a rider request." })
            : Ok(request);
    }

    [HttpGet("pending-request")]
    public async Task<ActionResult<IncomingRiderRequestView?>> PendingRequest(Guid? postedRideId, CancellationToken ct)
    {
        if (await CurrentMemberIdAsync() is not int memberId)
            return Unauthorized();
        var driver = await drivers.FindByMemberAsync(memberId, ct);
        if (driver == null)
            return Ok(null);
        return Ok(await drivers.FindPendingRequestAsync(driver.Id, ct, postedRideId));
    }

    [HttpPost("rides")]
    [ValidateAntiForgeryToken]
    public async Task<ActionResult<PostedRideResult>> PublishRide(PublishPostedRideRequest request, CancellationToken ct)
    {
        if (await CurrentMemberIdAsync() is not int memberId)
            return Unauthorized();
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var (result, error) = await drivers.PublishRideAsync(memberId, request, ct);
        if (result?.RequiresLicenseVerification == true)
            return StatusCode(StatusCodes.Status403Forbidden, result);
        if (error != null || result == null)
            return BadRequest(new { message = error ?? "Unable to publish this ride." });
        return Ok(result);
    }

    private async Task<int?> CurrentMemberIdAsync()
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var memberId))
            return null;
        return await membership.FindAsync(memberId) == null ? null : memberId;
    }
}
