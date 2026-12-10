using DashLane.Models;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Services;

public partial class RideService
{
    private IQueryable<RideBooking> ParticipantTrips(int memberId) => db.RideBookings
        .Where(ride => ride.RiderId == memberId ||
            (ride.AssignedUtc != null && ride.Driver != null && ride.Driver.MemberId == memberId))
        .Include(ride => ride.Driver).ThenInclude(driver => driver!.Member)
        .Include(ride => ride.Driver).ThenInclude(driver => driver!.Vehicle);

    internal static int PickupMinutes(RideBooking ride, DriverProfile driver) =>
        Math.Max(2, (int)Math.Ceiling(DistanceKm(ride.PickupLatitude, ride.PickupLongitude,
            driver.Latitude, driver.Longitude) * 2.4));

    private static bool IsLate(RideBooking ride, DateTime now) =>
        ride.PickupEtaUtc is DateTime eta && (ride.ArrivedUtc ?? now) > eta.AddMinutes(5);

    private static bool CanCancel(RideBooking ride) =>
        ride.Status is RideStatus.Requested or RideStatus.Assigned or RideStatus.Arrived;

    private static bool CanChat(RideBooking ride) =>
        ride.Status is RideStatus.Assigned or RideStatus.Arrived or RideStatus.InProgress;

    private static decimal CancellationCharge(RideBooking ride, DateTime now) =>
        ((ride.PostedRideId != null ? ride.ScheduledDepartureUtc : null) ?? ride.AssignedUtc) is DateTime assigned && now > assigned.AddMinutes(2) && !IsLate(ride, now) ? 5m : 0m;

    private static RideMapPoint Position(RideBooking ride) => CanChat(ride) && ride.Driver is { } driver
        ? new(driver.Latitude, driver.Longitude) : new(ride.PickupLatitude, ride.PickupLongitude);

    public async Task<TripStatusViewModel?> TripAsync(Guid id, int memberId, bool demo, CancellationToken ct)
    {
        var ride = await ParticipantTrips(memberId).AsNoTracking().SingleOrDefaultAsync(ride => ride.Id == id, ct);
        if (ride == null) return null;

        var driver = ride.AssignedUtc == null ? null : ride.Driver;
        var isDriver = ride.RiderId != memberId;
        var now = clock.GetUtcNow().UtcDateTime;
        var payment = isDriver ? null : await db.PaymentTransactions.AsNoTracking()
            .FirstOrDefaultAsync(payment => payment.RideBookingId == id && payment.Status == "Completed", ct);
        var reviewed = await db.ReviewFeedback.AnyAsync(review => review.RideBookingId == id && review.IsDriver == isDriver, ct);
        var messages = await db.TripMessages.AsNoTracking().Where(message => message.RideBookingId == id)
            .OrderByDescending(message => message.Id).Take(100).ToListAsync(ct);
        var chat = messages.AsEnumerable().Reverse()
            .Select(message => new TripChatLine(message.IsDriver ? "Driver" : "Rider", message.Text, message.CreatedUtc)).ToList();
        if (driver != null && !string.IsNullOrWhiteSpace(ride.DriverNote))
            chat.Insert(0, new TripChatLine("Rider", ride.DriverNote, ride.RequestedUtc));

        return new TripStatusViewModel(id, ride.Status.ToString(), isDriver, driver?.Member.PublicName,
            driver == null ? null : $"{driver.Vehicle.Make} {driver.Vehicle.Model}", driver?.Vehicle.Plate,
            new(ride.PickupLatitude, ride.PickupLongitude), new(ride.DestinationLatitude, ride.DestinationLongitude),
            driver?.LocationUpdatedUtc >= now.AddMinutes(-2) && CanChat(ride) ? Position(ride) : null, ride.PickupInstructions, ride.AcceptanceDeadlineUtc,
            ride.PickupEtaUtc, now, ride.Status == RideStatus.Assigned && IsLate(ride, now),
            !isDriver && CanCancel(ride) ? CancellationCharge(ride, now) : null,
            ride.CancellationFee, ride.CancellationReason, ride.QuotedFare ?? ride.FareBeforeDiscount,
            ride.SurgeMultiplier, ride.PromoDiscount, ride.IncludedTax, payment?.Amount, payment?.Method,
            payment?.Reference, reviewed, chat, (isDriver || demo) &&
                (ride.Status is RideStatus.Assigned or RideStatus.Arrived or RideStatus.InProgress ||
                 demo && ride.PostedRideId == null && ride.Status == RideStatus.Requested && ride.DriverProfileId != null),
            ride.StartedUtc, ride.CompletedUtc,
            await db.FareSnapshots.AsNoTracking().SingleOrDefaultAsync(fare => fare.RideBookingId == id, ct),
            ((ride.PostedRideId != null ? ride.ScheduledDepartureUtc : null) ?? ride.AssignedUtc)?.AddMinutes(2), ride.PostedRideId, ride.ScheduledDepartureUtc,
            await db.ChatModerationAlerts.AnyAsync(a => a.RideBookingId == id && !a.IsResolved, ct));
    }

    public Task<string?> CancelTripAsync(Guid id, int memberId, decimal expectedFee, CancellationToken ct) =>
        ChangeTripAsync(id, memberId, ride =>
        {
            if (ride.RiderId != memberId) return "Only the rider can cancel this trip.";
            if (ride.Status == RideStatus.Cancelled) return null;
            if (!CanCancel(ride)) return "This trip can no longer be cancelled.";
            var now = clock.GetUtcNow().UtcDateTime;
            var fee = CancellationCharge(ride, now);
            if (fee != expectedFee) return "The cancellation fee changed. Review the updated fee and confirm again.";
            if (ride.PostedRideId is Guid postedId && db.PostedRides.Find(postedId) is { } posted)
                posted.AvailableSeats += ride.Passengers;
            ReleaseDriver(ride);
            ride.Status = RideStatus.Cancelled;
            ride.CancelledUtc = now;
            ride.CancellationFee = fee;
            ride.CancellationReason = "RiderCancelled";
            ride.AcceptanceDeadlineUtc = null;
            return null;
        }, ct);

    public Task<string?> AdvanceTripAsync(Guid id, int memberId, RideStatus expected, bool demo, CancellationToken ct) =>
        ChangeTripAsync(id, memberId, ride =>
        {
            if (ride.Driver == null || (!demo && ride.Driver.MemberId != memberId))
                return "Only the assigned driver can advance this trip.";
            if (ride.Status != expected) return "Trip status changed. Refresh and try again.";

            var now = clock.GetUtcNow().UtcDateTime;
            switch (ride.Status)
            {
                case RideStatus.Requested when demo && ride.PostedRideId == null && ride.AcceptanceDeadlineUtc > now &&
                    ride.Driver.Availability == DriverAvailability.Dispatched:
                    ride.Status = RideStatus.Assigned;
                    ride.AssignedUtc = now;
                    ride.PickupEtaUtc = now.AddMinutes(PickupMinutes(ride, ride.Driver));
                    ride.AcceptanceDeadlineUtc = null;
                    break;
                case RideStatus.Assigned:
                    if (ride.ScheduledDepartureUtc > now) return "This posted ride has not reached its departure time.";
                    ride.Status = RideStatus.Arrived;
                    ride.ArrivedUtc = now;
                    break;
                case RideStatus.Arrived:
                    if (ride.PostedRideId is Guid startedPost && db.PostedRides.Find(startedPost) is { } startingListing)
                        startingListing.Status = PostedRideStatus.InProgress;
                    ride.Status = RideStatus.InProgress;
                    ride.StartedUtc = now;
                    ride.Driver.Availability = DriverAvailability.OnTrip;
                    break;
                case RideStatus.InProgress:
                    ReleaseDriver(ride);
                    ride.Status = RideStatus.Completed;
                    ride.CompletedUtc = now;
                    if (ride.PostedRideId is Guid completedPost &&
                        !db.RideBookings.Any(other => other.PostedRideId == completedPost && other.Id != ride.Id &&
                            (other.Status == RideStatus.Requested || other.Status == RideStatus.Assigned ||
                             other.Status == RideStatus.Arrived || other.Status == RideStatus.InProgress)) &&
                        db.PostedRides.Find(completedPost) is { } completedListing)
                        completedListing.Status = PostedRideStatus.Completed;
                    break;
                default:
                    return "This trip cannot advance.";
            }
            return null;
        }, ct);

    public async Task<(string? Error, TripChatDelivery? Delivery)> SendChatAsync(Guid id, int memberId, string text,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Length > 500)
            return ("Enter a message of 1 to 500 characters.", null);
        TripMessage? saved = null;
        RideBooking? trip = null;
        var error = await ChangeTripAsync(id, memberId, ride =>
        {
            if (!CanChat(ride)) return "Chat is available from assignment until the trip ends.";
            if (ride.Driver == null) return "Trip unavailable.";
            var message = text.Trim();
            var now = clock.GetUtcNow().UtcDateTime;
            var result = moderation.AnalyzeMessage(message);
            if (result.IsFlagged)
            {
                var rider = db.Members.Find(ride.RiderId);
                if (rider == null) return "Trip unavailable.";
                var reason = $"Off-platform contact/payment alert ({result.ViolationCategory}) from member #{memberId} in ride {id}. Both participants await review.";
                foreach (var member in new[] { rider, ride.Driver.Member })
                {
                    member.IsFlagged = true;
                    member.FlagReason = reason;
                    member.FlaggedAtUtc = now;
                }
                db.ChatModerationAlerts.Add(new ChatModerationAlert
                {
                    RideBookingId = id,
                    PostedRideId = ride.PostedRideId,
                    SenderMemberId = memberId,
                    RiderMemberId = ride.RiderId,
                    DriverMemberId = ride.Driver.MemberId,
                    OriginalMessage = message,
                    ViolationCategory = result.ViolationCategory,
                    MatchedTrigger = result.MatchedTrigger,
                    SanitizedPreview = result.SanitizedPreview,
                    CreatedAtUtc = now
                });
            }
            trip = ride;
            saved = new TripMessage { RideBookingId = id, IsDriver = ride.RiderId != memberId,
                Text = result.IsFlagged ? ChatModerationService.BlockedMessage : message, CreatedUtc = now };
            db.TripMessages.Add(saved);
            return null;
        }, ct);
        if (error != null || saved == null || trip?.Driver == null) return (error ?? "Message not sent.", null);
        var senderName = saved.IsDriver
            ? trip.Driver.Member.PublicName
            : FirstName(await db.Members.AsNoTracking().Where(member => member.Id == trip.RiderId)
                .Select(member => member.FullName).SingleOrDefaultAsync(ct)) ?? "Your rider";
        var recipientId = saved.IsDriver ? trip.RiderId : trip.Driver.MemberId;
        return (null, new TripChatDelivery(ToChatMessage(saved), recipientId, senderName));
    }

    /// <summary>Latest message per active trip, so the header can show unread chats on any page.</summary>
    public async Task<IReadOnlyList<TripChatInboxItem>> ChatInboxAsync(int memberId, CancellationToken ct)
    {
        var trips = await ParticipantTrips(memberId).AsNoTracking()
            .Where(ride => ride.Status == RideStatus.Assigned || ride.Status == RideStatus.Arrived || ride.Status == RideStatus.InProgress)
            .OrderByDescending(ride => ride.RequestedUtc).Take(10).ToListAsync(ct);
        var items = new List<TripChatInboxItem>();
        foreach (var ride in trips)
        {
            var isDriver = ride.RiderId != memberId;
            var last = await db.TripMessages.AsNoTracking().Where(message => message.RideBookingId == ride.Id)
                .OrderByDescending(message => message.Id).FirstOrDefaultAsync(ct);
            var other = isDriver
                ? FirstName(await db.Members.AsNoTracking().Where(member => member.Id == ride.RiderId)
                    .Select(member => member.FullName).SingleOrDefaultAsync(ct)) ?? "Your rider"
                : ride.Driver?.Member.PublicName ?? "Your driver";
            items.Add(new TripChatInboxItem(ride.Id, other, isDriver, last == null ? null : ToChatMessage(last)));
        }
        return items;
    }

    /// <summary>Conversation for a trip participant, or null when the member is not on this trip.</summary>
    public async Task<TripChatThread?> ChatThreadAsync(Guid id, int memberId, CancellationToken ct)
    {
        var ride = await ParticipantTrips(memberId).AsNoTracking().SingleOrDefaultAsync(ride => ride.Id == id, ct);
        if (ride == null) return null;
        var isDriver = ride.RiderId != memberId;
        var rider = await db.Members.AsNoTracking().Where(member => member.Id == ride.RiderId)
            .Select(member => member.FullName).SingleOrDefaultAsync(ct);
        var driverName = ride.AssignedUtc == null ? null : ride.Driver?.Member.PublicName;
        var messages = await db.TripMessages.AsNoTracking().Where(message => message.RideBookingId == id)
            .OrderByDescending(message => message.Id).Take(200).ToListAsync(ct);
        var lines = messages.AsEnumerable().Reverse().Select(ToChatMessage).ToList();
        if (ride.AssignedUtc != null && !string.IsNullOrWhiteSpace(ride.DriverNote))
            lines.Insert(0, new TripChatMessage(0, false, ride.DriverNote, ride.RequestedUtc));
        var otherName = isDriver ? FirstName(rider) : driverName;
        return new TripChatThread(id, isDriver, otherName ?? (isDriver ? "Your rider" : "Your driver"), CanChat(ride), lines);
    }

    private static TripChatMessage ToChatMessage(TripMessage message) =>
        new(message.Id, message.IsDriver, message.Text, DateTime.SpecifyKind(message.CreatedUtc, DateTimeKind.Utc));

    private static string? FirstName(string? fullName) =>
        fullName?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

    public Task<string?> UpdateTripLocationAsync(Guid id, int memberId, TripLocationInput input, CancellationToken ct) =>
        input.Latitude is not >= -90 or not <= 90 || input.Longitude is not >= -180 or not <= 180
        ? Task.FromResult<string?>("Enter valid latitude and longitude coordinates.")
        : ChangeTripAsync(id, memberId, ride =>
        {
            if (!CanChat(ride) || ride.Driver?.MemberId != memberId)
                return "Only the driver can share a location during an active trip.";
            ride.Driver.Latitude = input.Latitude!.Value;
            ride.Driver.Longitude = input.Longitude!.Value;
            ride.Driver.LocationUpdatedUtc = clock.GetUtcNow().UtcDateTime;
            return null;
        }, ct);

    public async Task<string?> IncidentAsync(Guid id, int memberId, string text, bool sos, CancellationToken ct,
        bool notifyContact = false)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Length > 500)
            return "Enter a report of 1 to 500 characters.";
        var contact = sos && notifyContact ? await db.Members.Where(member => member.Id == memberId)
            .Select(member => member.EmergencyContactEmail).SingleOrDefaultAsync(ct) : null;
        return await ChangeTripAsync(id, memberId, ride =>
        {
            if (sos && !CanChat(ride)) return "Urgent safety reporting is available during an active assigned ride.";
            var now = clock.GetUtcNow().UtcDateTime;
            if (sos && db.TripIncidents.Any(incident => incident.RideBookingId == id &&
                incident.ReporterId == memberId && incident.IsSos && incident.ResolvedUtc == null))
                return null;
            var point = ride.Driver?.LocationUpdatedUtc >= now.AddMinutes(-2) ? Position(ride) :
                new RideMapPoint(ride.PickupLatitude, ride.PickupLongitude);
            db.TripIncidents.Add(new TripIncident { RideBookingId = id, ReporterId = memberId,
                IsSos = sos, Text = text.Trim(), Latitude = point.Latitude, Longitude = point.Longitude,
                ContactEmail = contact, CreatedUtc = clock.GetUtcNow().UtcDateTime });
            return null;
        }, ct);
    }

    public async Task<string?> ReviewTripAsync(Guid id, int memberId, TripReviewInput input, CancellationToken ct)
    {
        if (input.Rating is < 1 or > 5 || input.Comment?.Length > 500)
            return "Choose 1 to 5 stars and keep feedback to 500 characters.";
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var ride = await ParticipantTrips(memberId).SingleOrDefaultAsync(ride => ride.Id == id, ct);
        if (ride == null) return "Trip unavailable.";
        if (ride.Status != RideStatus.Completed) return "Reviews open after the trip completes.";

        var isDriver = ride.RiderId != memberId;
        if (await db.ReviewFeedback.AnyAsync(review => review.RideBookingId == id && review.IsDriver == isDriver, ct))
            return "You already reviewed this trip.";

        db.ReviewFeedback.Add(new ReviewFeedback { RideBookingId = id, IsDriver = isDriver, Rating = input.Rating,
            Comment = input.Comment?.Trim(), CreatedUtc = clock.GetUtcNow().UtcDateTime });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return null;
    }

    private async Task<string?> ChangeTripAsync(Guid id, int memberId, Func<RideBooking, string?> change, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var ride = await ParticipantTrips(memberId).SingleOrDefaultAsync(ride => ride.Id == id, ct);
        if (ride == null) return "Trip unavailable.";
        var error = change(ride);
        if (error != null) return error;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return null;
    }

    private static void ReleaseDriver(RideBooking ride)
    {
        if (ride.PostedRideId != null && ride.Status != RideStatus.InProgress) return;
        if (ride.Driver?.Availability is DriverAvailability.Dispatched or DriverAvailability.OnTrip)
            ride.Driver.Availability = DriverAvailability.Available;
    }
}
