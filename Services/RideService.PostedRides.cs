using DashLane.Models;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Services;

public partial class RideService
{
    public async Task<string?> UpdatePostedRideAsync(Guid id, int memberId, DateTime departure, string? instructions,
        bool autoApprove, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (departure <= now) return "Choose a future departure.";
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var posted = await db.PostedRides.SingleOrDefaultAsync(ride => ride.Id == id && ride.Driver.MemberId == memberId, ct);
        if (posted == null || posted.Status is not (PostedRideStatus.Active or PostedRideStatus.Scheduled) ||
            posted.DepartureTime <= now) return "This listing can no longer be edited.";
        if (await db.RideBookings.AnyAsync(ride => ride.PostedRideId == id && ride.Status != RideStatus.Cancelled, ct))
            return "This listing already has a booking. Contact the riders or cancel the listing if plans change.";
        posted.DepartureTime = departure;
        posted.PickupInstructions = instructions;
        posted.AutoApproveRiders = autoApprove;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return null;
    }

    public async Task<string?> CancelPostedRideAsync(Guid id, int memberId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var posted = await db.PostedRides.SingleOrDefaultAsync(ride => ride.Id == id && ride.Driver.MemberId == memberId, ct);
        if (posted == null) return "Listing was not found.";
        if (posted.Status == PostedRideStatus.Cancelled) return null;
        if (posted.Status is PostedRideStatus.Completed or PostedRideStatus.InProgress)
            return "A completed or in-progress listing cannot be cancelled.";
        var bookings = await db.RideBookings.Where(ride => ride.PostedRideId == id &&
            ride.Status != RideStatus.Cancelled).ToListAsync(ct);
        if (bookings.Any(ride => ride.Status is RideStatus.Arrived or RideStatus.InProgress or RideStatus.Completed))
            return "A rider has reached pickup or already travelled. This listing cannot be cancelled.";
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var booking in bookings)
            EndPostedRequest(booking, posted, now, "DriverCancelledListing");
        posted.Status = PostedRideStatus.Cancelled;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return null;
    }

    public async Task<IReadOnlyList<PostedRide>> PostedOptionsAsync(RideDraft draft, int riderId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(now);
        var earliest = draft.ScheduledUtc?.AddHours(-1) ?? now;
        var latest = draft.ScheduledUtc?.AddHours(1) ?? now.AddDays(14);
        var candidates = await db.PostedRides.AsNoTracking().Include(p => p.Driver).ThenInclude(d => d.Member)
            .Include(p => p.Vehicle).Where(p => p.Driver.MemberId != riderId &&
                (p.Status == PostedRideStatus.Active || p.Status == PostedRideStatus.Scheduled) &&
                p.DepartureTime > now && p.DepartureTime >= earliest && p.DepartureTime <= latest &&
                p.OriginLatitude >= draft.Pickup.Latitude - .1 && p.OriginLatitude <= draft.Pickup.Latitude + .1 &&
                p.DestinationLatitude >= draft.Destination.Latitude - .1 && p.DestinationLatitude <= draft.Destination.Latitude + .1 && p.AvailableSeats >= draft.Passengers && p.Vehicle.PassengerCapacity >= draft.Passengers &&
                p.Vehicle.Tier == draft.Quote.Tier && (!draft.RequiresWheelchairAccess || p.Vehicle.WheelchairAccessible) &&
                p.Driver.LicenseVerified && p.Driver.BackgroundCheckVerified && p.Driver.Member.PhoneVerified && !p.Driver.Member.IsSuspended &&
                p.Driver.Member.DocumentCheckDecision == "accept" && p.Driver.LicenseExpiry > today &&
                (p.Driver.VerificationReviewedUtc != null || p.Driver.Member.DocumentType == "Demo identity") &&
                p.OriginLatitude != null && p.OriginLongitude != null && p.DestinationLatitude != null && p.DestinationLongitude != null &&
                p.DistanceKm > 0 && p.DurationMin > 0 && p.EstimatedPricePerSeat > 0)
            .OrderBy(p => p.DepartureTime).Take(1000).ToListAsync(ct);
        return candidates.Where(p => DistanceKm(draft.Pickup.Latitude, draft.Pickup.Longitude,
                p.OriginLatitude!.Value, p.OriginLongitude!.Value) <= 10 &&
            DistanceKm(draft.Destination.Latitude, draft.Destination.Longitude,
                p.DestinationLatitude!.Value, p.DestinationLongitude!.Value) <= 10).OrderBy(p => DistanceKm(draft.Pickup.Latitude, draft.Pickup.Longitude, p.OriginLatitude!.Value, p.OriginLongitude!.Value) +
                DistanceKm(draft.Destination.Latitude, draft.Destination.Longitude, p.DestinationLatitude!.Value, p.DestinationLongitude!.Value))
            .ThenBy(p => p.DepartureTime)
            .Where(p => FareSchedule.Money(p.EstimatedPricePerSeat * draft.Passengers) <= draft.Quote.Fare)
            .Take(50).ToArray();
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
            Quote = TierFare.Fixed(posted.Vehicle.Tier, amount), RiderChoseFare = false,
            Confirmation = new RideConfirmation { DraftId = draft.Id, DriverId = posted.DriverProfileId,
                DriverName = posted.Driver.Member.PublicName, Vehicle = posted.Vehicle.Make + " " + posted.Vehicle.Model } };
    }
}
