using DashLane.Models;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Services;

public partial class RideService
{
    public async Task<IReadOnlyList<PostedRide>> PostedOptionsAsync(RideDraft draft, int riderId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var candidates = await db.PostedRides.AsNoTracking().Include(p => p.Driver).ThenInclude(d => d.Member)
            .Include(p => p.Vehicle).Where(p => p.Driver.MemberId != riderId && p.AutoApproveRiders &&
                (p.Status == PostedRideStatus.Active || p.Status == PostedRideStatus.Scheduled) &&
                p.DepartureTime > now && p.AvailableSeats >= draft.Passengers && p.Vehicle.PassengerCapacity >= draft.Passengers &&
                p.Vehicle.Tier == draft.Quote.Tier && (!draft.RequiresWheelchairAccess || p.Vehicle.WheelchairAccessible) &&
                p.Driver.LicenseVerified && p.Driver.BackgroundCheckVerified && p.Driver.Member.PhoneVerified && !p.Driver.Member.IsSuspended && p.Driver.VerificationStatus == "Approved" &&
                p.OriginLatitude != null && p.OriginLongitude != null && p.DestinationLatitude != null && p.DestinationLongitude != null &&
                p.DistanceKm > 0 && p.DurationMin > 0 && p.EstimatedPricePerSeat > 0)
            .OrderBy(p => p.DepartureTime).Take(1000).ToListAsync(ct);
        return candidates.OrderBy(p => DistanceKm(draft.Pickup.Latitude, draft.Pickup.Longitude, p.OriginLatitude!.Value, p.OriginLongitude!.Value) +
                DistanceKm(draft.Destination.Latitude, draft.Destination.Longitude, p.DestinationLatitude!.Value, p.DestinationLongitude!.Value))
            .ThenBy(p => p.DepartureTime).Take(50).ToArray();
    }

    public async Task<RideDraft?> SelectPostedAsync(RideDraft draft, Guid postedId, int riderId, CancellationToken ct)
    {
        var posted = (await PostedOptionsAsync(draft, riderId, ct)).SingleOrDefault(p => p.Id == postedId);
        if (posted == null) return null;
        var origin = new RidePlace("", posted.OriginAddress, posted.OriginAddress, posted.OriginLatitude!.Value, posted.OriginLongitude!.Value);
        var destination = new RidePlace("", posted.DestinationAddress, posted.DestinationAddress, posted.DestinationLatitude!.Value, posted.DestinationLongitude!.Value);
        var amount = FareSchedule.Money(posted.EstimatedPricePerSeat * draft.Passengers);
        return draft with { Pickup = origin, Destination = destination, ScheduledUtc = posted.DepartureTime, PostedRideId = posted.Id,
            Route = new("", "", posted.DistanceKm!.Value, posted.DurationMin!.Value,
                [new(origin.Latitude, origin.Longitude), new(destination.Latitude, destination.Longitude)]),
            Quote = new(posted.Vehicle.Tier, amount, 0, 0, amount, 1, amount, 0, amount),
            Confirmation = new RideConfirmation { DraftId = draft.Id, DriverId = posted.DriverProfileId,
                DriverName = posted.Driver.Member.PublicName, Vehicle = posted.Vehicle.Make + " " + posted.Vehicle.Model } };
    }
}
