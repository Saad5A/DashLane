using DashLane.Data;
using DashLane.Models;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Services;

public partial class RideService(DashLaneContext db, TimeProvider clock, LocationRouteService locations, ChatModerationService moderation) : IRideService
{
    private const double DispatchRadiusKm = 10;
    private static readonly TimeSpan AcceptanceWindow = TimeSpan.FromSeconds(30);

    public async Task<IReadOnlyList<RideFareRate>> FareRatesAsync(CancellationToken ct) =>
        await db.FareRates.AsNoTracking().OrderBy(rate => rate.Tier).ToListAsync(ct);

    public Task<IReadOnlyList<TierFare>> QuoteAsync(RideQuoteRequest request, CancellationToken ct) =>
        CalculateFaresAsync(request, request.PromoCode, ct);

    private async Task<IReadOnlyList<TierFare>> CalculateFaresAsync(
        RideRouteEstimate request, string? promoCode, CancellationToken ct)
    {
        if (request.PickupLatitude is not >= -90 or not <= 90 ||
            request.PickupLongitude is not >= -180 or not <= 180 ||
            request.Passengers is < 1 or > 6 || request.DistanceKm is <= 0 or > 10000 ||
            request.DurationMin is <= 0 or > 10080)
            return [];
        var latitude = request.PickupLatitude!.Value;
        var longitude = request.PickupLongitude!.Value;
        var drivers = await NearbyDriversAsync(latitude, longitude, ct);
        var pickups = await db.RideBookings.AsNoTracking().Where(ride => ride.Status == RideStatus.Requested)
            .Select(ride => new { ride.PickupLatitude, ride.PickupLongitude }).ToListAsync(ct);
        var demand = pickups.Count(pickup =>
            DistanceKm(latitude, longitude, pickup.PickupLatitude, pickup.PickupLongitude) <= DispatchRadiusKm);
        var surge = FareSchedule.Surge(demand, drivers.Count);

        var promotion = await FindPromotionAsync(promoCode, ct);
        var rates = await db.FareRates.AsNoTracking().OrderBy(rate => rate.Tier).ToListAsync(ct);
        return rates.Where(rate => request.Passengers <= rate.Capacity &&
                (!request.RequiresWheelchairAccess || rate.Tier == VehicleTier.WheelchairAccessible))
            .Select(rate =>
            {
                var subtotal = FareSchedule.EstimateTripFare(rate, request.DistanceKm, request.DurationMin, surge);
                var discount = subtotal >= 15m && promotion != null
                    ? FareSchedule.Money(Math.Clamp(promotion.DiscountAmount, 0m, subtotal)) : 0m;
                return new TierFare(rate.Tier, rate.BaseFee, rate.PerKm, rate.PerMin,
                    rate.Minimum, surge, subtotal, discount, subtotal - discount);
            }).ToList();
    }

    public async Task<DispatchResult?> DispatchAsync(int riderId, RideDispatchRequest request, CancellationToken ct)
    {
        if (!await db.Members.AnyAsync(member => member.Id == riderId && member.DeletedUtc == null &&
            member.OnboardingCompletedUtc != null && member.PhoneVerified &&
            (member.DocumentCheckDecision == "accept" ||
                (member.DocumentCheckDecision == null && !string.IsNullOrEmpty(member.DocumentFileName))), ct))
            return null;
        if (request.RequestId == Guid.Empty || request.Tier is not VehicleTier tier || !Enum.IsDefined(tier) ||
            request.DestinationLatitude is not >= -90 or not <= 90 ||
            request.DestinationLongitude is not >= -180 or not <= 180)
            return null;
        // Microsoft.Data.Sqlite starts a non-deferred write transaction by default.
        // Take the writer lock before reading availability, including on timeout and acceptance.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RideBookings.FindAsync([request.RequestId], ct);
        if (existing != null)
            return existing.RiderId == riderId ? Result(existing) : null;

        var fare = (await CalculateFaresAsync(request, null, ct)).SingleOrDefault(quote => quote.Tier == request.Tier);
        if (fare == null)
            return null;

        var ride = new RideBooking
        {
            Id = request.RequestId,
            RiderId = riderId,
            Tier = fare.Tier,
            Status = RideStatus.Requested,
            PickupLatitude = request.PickupLatitude!.Value,
            PickupLongitude = request.PickupLongitude!.Value,
            DestinationLatitude = request.DestinationLatitude!.Value,
            DestinationLongitude = request.DestinationLongitude!.Value,
            Passengers = request.Passengers,
            RequiresWheelchairAccess = request.RequiresWheelchairAccess,
            DistanceKm = request.DistanceKm,
            DurationMin = request.DurationMin,
            FareBeforeDiscount = fare.FareBeforeDiscount,
            QuotedFare = fare.Fare,
            IncludedTax = CheckoutFare.From(fare, request.DistanceKm, request.DurationMin).Tax,
            SurgeMultiplier = fare.SurgeMultiplier,
            Fare = fare.Fare,
            RequestedUtc = clock.GetUtcNow().UtcDateTime
        };

        db.RideBookings.Add(ride);
        AddFareSnapshot(ride, fare, CheckoutFare.From(fare, ride.DistanceKm, ride.DurationMin));
        await OfferNextAsync(ride, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Result(ride);
    }

    public Task<DispatchResult?> AcceptAsync(Guid id, int driverMemberId, CancellationToken ct) =>
        RespondAsync(id, driverMemberId, RideResponseAction.Accept, ct);

    // Keep existing Post a Ride callers compatible without coupling this foundation to their DTO file.
    public Task<DispatchResult?> RespondAsync<TAction>(Guid id, int driverMemberId, TAction action,
        CancellationToken ct) where TAction : struct, Enum =>
        Enum.TryParse<RideResponseAction>(action.ToString(), out var response) && Enum.IsDefined(response)
            ? RespondAsync(id, driverMemberId, response, ct)
            : Task.FromResult<DispatchResult?>(null);

    /// <summary>
    /// Accept/decline within the 30-second dispatch window, or advance
    /// Assigned → Arrived → InProgress → Completed after acceptance.
    /// </summary>
    public async Task<DispatchResult?> RespondAsync(Guid id, int driverMemberId, RideResponseAction action,
        CancellationToken ct)
    {
        if (action is RideResponseAction.Arrived or RideResponseAction.Start or RideResponseAction.Complete)
        {
            var expected = action switch
            {
                RideResponseAction.Arrived => RideStatus.Assigned,
                RideResponseAction.Start => RideStatus.Arrived,
                _ => RideStatus.InProgress
            };
            var error = await AdvanceTripAsync(id, driverMemberId, expected, demo: false, ct);
            if (error != null)
                return null;
            var advanced = await db.RideBookings.AsNoTracking().SingleOrDefaultAsync(booking => booking.Id == id, ct);
            return advanced == null ? null : Result(advanced);
        }

        int? roadMinutes = null;
        if (action == RideResponseAction.Accept)
        {
            var route = await db.RideBookings.AsNoTracking().Where(booking => booking.Id == id &&
                    booking.PostedRideId == null && booking.Status == RideStatus.Requested &&
                    booking.Driver != null && booking.Driver.MemberId == driverMemberId)
                .Select(booking => new
                {
                    DriverLocation = new RideMapPoint(booking.Driver!.Latitude, booking.Driver.Longitude),
                    Pickup = new RideMapPoint(booking.PickupLatitude, booking.PickupLongitude)
                }).SingleOrDefaultAsync(ct);
            if (route != null)
                roadMinutes = (await locations.PickupEstimatesAsync([route.DriverLocation], route.Pickup, ct))[0];
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var ride = await db.RideBookings.Include(booking => booking.Driver)
            .SingleOrDefaultAsync(booking => booking.Id == id, ct);
        if (ride?.Driver?.MemberId != driverMemberId)
            return null;

        var now = clock.GetUtcNow().UtcDateTime;
        if (ride.PostedRideId is Guid postedId)
        {
            if (action == RideResponseAction.Accept && ride.Status == RideStatus.Assigned)
                return Result(ride);
            if (ride.Status != RideStatus.Requested || ride.AcceptanceDeadlineUtc <= now ||
                ride.AcceptanceDeadlineUtc == null || action is not (RideResponseAction.Accept or RideResponseAction.Decline))
                return null;
            var posted = await db.PostedRides.FindAsync([postedId], ct);
            if (posted == null || posted.Status is not (PostedRideStatus.Active or PostedRideStatus.Scheduled) ||
                posted.DepartureTime <= now) return null;

            if (action == RideResponseAction.Accept)
            {
                var valid = await db.DriverProfiles.AnyAsync(driver => driver.Id == ride.DriverProfileId &&
                    driver.LicenseVerified && driver.BackgroundCheckVerified && driver.Member.DocumentCheckDecision == "accept" &&
                    driver.Member.PhoneVerified && !driver.Member.IsSuspended && driver.LicenseExpiry > DateOnly.FromDateTime(now) &&
                    (driver.VerificationReviewedUtc != null || driver.Member.DocumentType == "Demo identity"), ct);
                if (!valid) return null;
                ride.Status = RideStatus.Assigned;
                ride.AssignedUtc = now;
                ride.PickupEtaUtc = posted.DepartureTime;
                ride.AcceptanceDeadlineUtc = null;
            }
            else
            {
                EndPostedRequest(ride, posted, now, "DriverDeclined");
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Result(ride);
        }

        switch (action)
        {
            case RideResponseAction.Accept:
                if (ride.Status == RideStatus.Assigned)
                    break;
                if (ride.Status != RideStatus.Requested || ride.AcceptanceDeadlineUtc is not DateTime deadline ||
                    deadline <= now || ride.Driver.Availability != DriverAvailability.Dispatched)
                    return null;
                ride.Status = RideStatus.Assigned;
                ride.AssignedUtc = now;
                ride.PickupEtaUtc = now.AddMinutes(roadMinutes ?? PickupMinutes(ride, ride.Driver));
                ride.AcceptanceDeadlineUtc = null;
                break;

            case RideResponseAction.Decline:
                if (ride.Status != RideStatus.Requested || ride.AcceptanceDeadlineUtc is not DateTime declineDeadline ||
                    declineDeadline <= now || ride.Driver.Availability != DriverAvailability.Dispatched)
                    return null;
                ride.Driver.Availability = DriverAvailability.Available;
                ride.Driver = null;
                ride.DriverProfileId = null;
                ride.DriverNote = null;
                await OfferNextAsync(ride, ct);
                break;

            default:
                return null;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Result(ride);
    }

    public async Task ExpireOffersAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await DispatchScheduledAsync(now, ct);
        var expiredIds = await db.RideBookings.AsNoTracking()
            .Where(ride => ride.Status == RideStatus.Requested && ride.AcceptanceDeadlineUtc <= now)
            .Select(ride => ride.Id).ToListAsync(ct);

        foreach (var id in expiredIds)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var ride = await db.RideBookings.Include(ride => ride.Driver)
                .SingleAsync(ride => ride.Id == id, ct);
            if (ride.Status == RideStatus.Requested && ride.AcceptanceDeadlineUtc <= now)
            {
                if (ride.PostedRideId is Guid postedId)
                {
                    EndPostedRequest(ride, await db.PostedRides.FindAsync([postedId], ct), now, "DriverDidNotRespond");
                }
                else
                {
                    if (ride.Driver?.Availability == DriverAvailability.Dispatched)
                        ride.Driver.Availability = DriverAvailability.Available;
                    ride.Driver = null;
                    ride.DriverProfileId = null;
                    ride.DriverNote = null;
                    await OfferNextAsync(ride, ct);
                }
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }
            db.ChangeTracker.Clear();
        }
    }

    private async Task DispatchScheduledAsync(DateTime now, CancellationToken ct)
    {
        var due = await db.RideBookings.AsNoTracking().Where(booking => booking.PostedRideId == null &&
            booking.Status == RideStatus.Requested && booking.ScheduledDepartureUtc <= now &&
            booking.DriverProfileId == null && booking.AcceptanceDeadlineUtc == null)
            .OrderBy(booking => booking.ScheduledDepartureUtc).Select(booking => booking.Id).Take(30).ToListAsync(ct);
        foreach (var id in due)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var ride = await db.RideBookings.FindAsync([id], ct);
            if (ride is { Status: RideStatus.Requested, DriverProfileId: null, AcceptanceDeadlineUtc: null })
            {
                await OfferNextAsync(ride, ct);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }
            db.ChangeTracker.Clear();
        }
    }

    public async Task<(Promotion? Promotion, CheckoutFare Fare, string? Error)> CheckoutPromoAsync(
        RideDraft draft, int riderId, string code, CancellationToken ct)
    {
        var fare = CheckoutFare.From(draft);
        if (fare.LockedTotal < 15m)
            return (null, fare, "Promotions require a minimum locked fare of $15.00.");

        var normalized = code.Trim().ToUpperInvariant();
        var now = clock.GetUtcNow().UtcDateTime;
        var promotion = await db.Promotions.SingleOrDefaultAsync(item => item.Code == normalized &&
            item.IsActive && item.StartsUtc <= now && item.EndsUtc >= now &&
            item.RedemptionCount < item.RedemptionLimit &&
            (item.EligibleRiderId == null || item.EligibleRiderId == riderId), ct);
        if (promotion == null || promotion.DiscountAmount <= 0)
            return (null, fare, "This promotion is invalid, expired, exhausted, or unavailable for your account.");

        return (promotion, CheckoutFare.From(draft,
            CheckoutFare.Money(Math.Min(fare.LockedTotal, promotion.DiscountAmount))), null);
    }

    public Task<RideBooking?> RiderBookingAsync(Guid id, int riderId, CancellationToken ct) =>
        db.RideBookings.AsNoTracking().SingleOrDefaultAsync(ride => ride.Id == id && ride.RiderId == riderId, ct);

    public async Task<CheckoutResult> CheckoutAsync(RideDraft draft, int riderId, CheckoutInput input, CancellationToken ct)
    {
        // SQLite takes its writer lock before reading the driver and promotion.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RideBookings.FindAsync([draft.Id], ct);
        if (existing != null)
            return existing.RiderId == riderId ? new(existing.Id, null) : new(null, "This draft is unavailable.");

        var now = clock.GetUtcNow().UtcDateTime;
        if (!await db.Members.AnyAsync(member => member.Id == riderId && member.DeletedUtc == null &&
            member.OnboardingCompletedUtc != null && member.PhoneVerified &&
            (member.DocumentCheckDecision == "accept" ||
                (member.DocumentCheckDecision == null && !string.IsNullOrEmpty(member.DocumentFileName))), ct))
            return new(null, "Complete account setup, verify your phone, and submit your ID before booking.");
        var scheduledDispatch = draft.PostedRideId == null && draft.ScheduledUtc > now;
        if (draft.Confirmation == null || draft.ScheduledUtc <= now ||
            (!scheduledDispatch && draft.Confirmation.DriverId is not > 0))
            return new(null, "Choose a current departure and a driver or scheduled dispatch.");
        if (input.Method is not ("Card" or "Wallet"))
            return new(null, "Choose a supported test payment method.");

        var fare = CheckoutFare.From(draft);
        Promotion? promotion = null;
        if (!string.IsNullOrWhiteSpace(input.PromoCode))
        {
            var validation = await CheckoutPromoAsync(draft, riderId, input.PromoCode, ct);
            if (validation.Error != null)
                return new(null, validation.Error);
            (promotion, fare) = (validation.Promotion, validation.Fare);
        }
        if (input.ExpectedTotal != fare.Total)
            return new(null, "The payment total changed. Review the fare and apply the promotion again.");

        var ride = new RideBooking
        {
            PostedRideId = draft.PostedRideId, ScheduledDepartureUtc = draft.ScheduledUtc,
            PickupAddress = draft.Pickup.Address, DestinationAddress = draft.Destination.Address,
            Id = draft.Id, RiderId = riderId, Tier = draft.Quote.Tier, Status = RideStatus.Requested,
            PickupLatitude = draft.Pickup.Latitude, PickupLongitude = draft.Pickup.Longitude,
            DestinationLatitude = draft.Destination.Latitude, DestinationLongitude = draft.Destination.Longitude,
            DistanceKm = draft.Route.DistanceKm, DurationMin = draft.Route.DurationMin,
            Passengers = draft.Passengers, RequiresWheelchairAccess = draft.RequiresWheelchairAccess,
            PickupInstructions = draft.Confirmation.PickupInstructions, DriverNote = draft.Confirmation.DriverNote,
            QuotedFare = fare.LockedTotal, FareBeforeDiscount = draft.Quote.FareBeforeDiscount,
            SurgeMultiplier = draft.Quote.SurgeMultiplier, PromoDiscount = fare.Discount,
            IncludedTax = fare.Tax, Fare = fare.Total, Promotion = promotion, RequestedUtc = now
        };
        if (draft.PostedRideId is Guid postedId)
        {
            var posted = await db.PostedRides.Include(p => p.Driver).Include(p => p.Vehicle).Include(p => p.Driver.Member)
                .SingleOrDefaultAsync(p => p.Id == postedId, ct);
            if (posted == null || posted.Driver.MemberId == riderId ||
                posted.Status is not (PostedRideStatus.Active or PostedRideStatus.Scheduled) || posted.DepartureTime <= now ||
                posted.AvailableSeats < draft.Passengers || posted.DriverProfileId != draft.Confirmation.DriverId ||
                posted.Vehicle.Tier != draft.Quote.Tier || posted.Vehicle.PassengerCapacity < draft.Passengers ||
                (draft.RequiresWheelchairAccess && !posted.Vehicle.WheelchairAccessible) ||
                !posted.Driver.LicenseVerified || !posted.Driver.BackgroundCheckVerified || !posted.Driver.Member.PhoneVerified || posted.Driver.Member.IsSuspended ||
                posted.Driver.Member.DocumentCheckDecision != "accept" ||
                posted.Driver.LicenseExpiry is not DateOnly expiry || expiry <= DateOnly.FromDateTime(now) ||
                (posted.Driver.VerificationReviewedUtc == null && posted.Driver.Member.DocumentType != "Demo identity") ||
                posted.DepartureTime != draft.ScheduledUtc || FareSchedule.Money(posted.EstimatedPricePerSeat * draft.Passengers) != draft.Quote.Fare)
                return new(null, "This listing, fare or seat availability changed. Return to Driver Match and select it again.");
            if (posted.OriginAddress != draft.Pickup.Address || posted.DestinationAddress != draft.Destination.Address ||
                posted.OriginLatitude != draft.Pickup.Latitude || posted.OriginLongitude != draft.Pickup.Longitude ||
                posted.DestinationLatitude != draft.Destination.Latitude || posted.DestinationLongitude != draft.Destination.Longitude)
                return new(null, "This posted route changed. Return to Driver Match and select it again.");
            posted.AvailableSeats -= draft.Passengers;
            ride.Driver = posted.Driver; ride.DriverProfileId = posted.DriverProfileId;
            if (posted.AutoApproveRiders)
            {
                ride.Status = RideStatus.Assigned;
                ride.AssignedUtc = now;
                ride.PickupEtaUtc = posted.DepartureTime;
            }
            else
            {
                ride.AcceptanceDeadlineUtc = posted.DepartureTime;
            }
        }
        else if (!scheduledDispatch) await OfferNextAsync(ride, ct, draft.Confirmation.DriverId);
        if (!scheduledDispatch && ride.Driver == null)
            return new(null, "This driver is no longer available. Return to Driver & Details to choose another.");
        db.RideBookings.Add(ride);
        AddFareSnapshot(ride, draft.Quote, fare);

        if (promotion != null)
            promotion.RedemptionCount++;
        db.PaymentTransactions.Add(new PaymentTransaction
        {
            RideBooking = ride, Amount = fare.Total, Discount = fare.Discount, Method = input.Method,
            Reference = $"sim_{ride.Id:N}", Status = "Completed", CreatedUtc = now
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(ride.Id, null);
    }

    private static void EndPostedRequest(RideBooking ride, PostedRide? posted, DateTime now, string reason)
    {
        if (posted != null) posted.AvailableSeats += ride.Passengers;
        ride.Status = RideStatus.Cancelled;
        ride.CancelledUtc = now;
        ride.CancellationReason = reason;
        ride.CancellationFee = 0m;
        ride.AcceptanceDeadlineUtc = null;
    }

    private async Task OfferNextAsync(RideBooking ride, CancellationToken ct, int? preferredDriverId = null)
    {
        var attempted = await db.DispatchAttempts.Where(attempt => attempt.RideBookingId == ride.Id)
            .Select(attempt => attempt.DriverProfileId).ToListAsync(ct);
        var nearby = await EligibleDriversAsync(ride.PickupLatitude, ride.PickupLongitude,
            ride.Tier, ride.Passengers, ride.RequiresWheelchairAccess, ride.RiderId, ct);
        var driver = nearby.FirstOrDefault(driver => !attempted.Contains(driver.Id) &&
            (preferredDriverId == null || driver.Id == preferredDriverId));

        if (driver == null)
        {
            ride.Status = RideStatus.Cancelled;
            ride.CancellationReason = attempted.Count == 0 ? "NoEligibleDrivers" : "NoDriverAccepted";
            ride.CancelledUtc = clock.GetUtcNow().UtcDateTime;
            ride.CancellationFee = 0m;
            ride.AcceptanceDeadlineUtc = null;
            return;
        }

        var reserved = await db.DriverProfiles.FindAsync([driver.Id], ct);
        reserved!.Availability = DriverAvailability.Dispatched;
        ride.Driver = reserved;
        ride.AcceptanceDeadlineUtc = clock.GetUtcNow().UtcDateTime + AcceptanceWindow;
        ride.DispatchAttempts.Add(new DispatchAttempt { DriverProfileId = driver.Id });
    }

    private void AddFareSnapshot(RideBooking ride, TierFare quote, CheckoutFare fare) =>
        db.FareSnapshots.Add(new RideFareSnapshot
        {
            RideBooking = ride, BaseFee = quote.BaseFee, RatePerKm = quote.RatePerKm,
            RatePerMin = quote.RatePerMin, Minimum = quote.Minimum, DistanceCharge = fare.Distance,
            DurationCharge = fare.Duration, SurgeMultiplier = quote.SurgeMultiplier, SurgeCharge = fare.Surge,
            MinimumAdjustment = fare.MinimumAdjustment, LockedTotal = fare.LockedTotal,
            IncludedTax = fare.Tax, Discount = fare.Discount, Total = fare.Total
        });

    public async Task<IReadOnlyList<DriverProfile>> EligibleDriversAsync(double latitude, double longitude,
        VehicleTier tier, int passengers, bool accessible, int riderId, CancellationToken ct)
    {
        var nearby = await NearbyDriversAsync(latitude, longitude, ct);
        return nearby.Where(driver => driver.MemberId != riderId && driver.Vehicle.Tier == tier &&
            driver.Vehicle.PassengerCapacity >= passengers &&
            (!(accessible || tier == VehicleTier.WheelchairAccessible) || driver.Vehicle.WheelchairAccessible))
            .ToList();
    }

    public async Task<Dictionary<int, RideRating>> RatingsAsync(int[] ids, CancellationToken ct) =>
        await db.ReviewFeedback.AsNoTracking().Where(review => !review.IsDriver && review.RideBooking.Status == RideStatus.Completed &&
                review.RideBooking.DriverProfileId.HasValue && ids.Contains(review.RideBooking.DriverProfileId.Value) &&
                review.Rating >= 1 && review.Rating <= 5)
            .GroupBy(review => review.RideBooking.DriverProfileId!.Value)
            .Select(group => new { Id = group.Key, Rating = new RideRating(group.Average(review => review.Rating), group.Count()) })
            .ToDictionaryAsync(item => item.Id, item => item.Rating, ct);

    private async Task<List<DriverProfile>> NearbyDriversAsync(double latitude, double longitude, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(now);
        var freshSince = now.AddMinutes(-2);
        var minLatitude = latitude - .1;
        var maxLatitude = latitude + .1;
        var drivers = await db.DriverProfiles.AsNoTracking().Include(driver => driver.Vehicle).Include(driver => driver.Member)
            .Where(driver => driver.Availability == DriverAvailability.Available &&
                driver.LicenseVerified && driver.BackgroundCheckVerified && driver.Member.PhoneVerified && !driver.Member.IsSuspended &&
                driver.Member.DocumentCheckDecision == "accept" && driver.LicenseExpiry > today &&
                ((driver.VerificationReviewedUtc != null && driver.LocationUpdatedUtc >= freshSince) ||
                    driver.Member.DocumentType == "Demo identity") &&
                driver.Vehicle != null && driver.Latitude >= minLatitude && driver.Latitude <= maxLatitude)
            .ToListAsync(ct);

        return drivers.Select(driver => (Driver: driver,
                Distance: DistanceKm(latitude, longitude, driver.Latitude, driver.Longitude)))
            .Where(item => item.Distance <= DispatchRadiusKm).OrderBy(item => item.Distance)
            .ThenBy(item => item.Driver.Id).Select(item => item.Driver).ToList();
    }

    private Task<Promotion?> FindPromotionAsync(string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
            return Task.FromResult<Promotion?>(null);

        var normalized = code.Trim().ToUpperInvariant();
        var now = clock.GetUtcNow().UtcDateTime;
        return db.Promotions.AsNoTracking().SingleOrDefaultAsync(promotion => promotion.Code == normalized &&
            promotion.IsActive && promotion.EligibleRiderId == null && promotion.StartsUtc <= now && promotion.EndsUtc >= now &&
            promotion.RedemptionCount < promotion.RedemptionLimit, ct);
    }

    private static DispatchResult Result(RideBooking ride) =>
        new(ride.Id, ride.Status, ride.AcceptanceDeadlineUtc, ride.Fare, ride.SurgeMultiplier, ride.CancellationReason);

    internal static double DistanceKm(double latitude, double longitude, double otherLatitude, double otherLongitude)
    {
        const double radians = Math.PI / 180;
        var latitudeTerm = Math.Sin((otherLatitude - latitude) * radians / 2);
        var longitudeTerm = Math.Sin((otherLongitude - longitude) * radians / 2);
        var haversine = latitudeTerm * latitudeTerm +
            Math.Cos(latitude * radians) * Math.Cos(otherLatitude * radians) * longitudeTerm * longitudeTerm;
        return 6371 * 2 * Math.Asin(Math.Sqrt(Math.Clamp(haversine, 0, 1)));
    }
}
