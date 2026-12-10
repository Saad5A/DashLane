using System.Text.Json;
using DashLane.Data;
using DashLane.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Services;

public class DriverService(DashLaneContext db, TimeProvider clock, IWebHostEnvironment environment, LocationRouteService locations)
{
    private static readonly string[] LicenseExtensions = [".jpg", ".jpeg", ".png", ".webp", ".pdf"];

    public async Task<DriverProfile?> FindByMemberAsync(int memberId, CancellationToken ct) =>
        await db.DriverProfiles.Include(driver => driver.Vehicle).Include(driver => driver.Member)
            .SingleOrDefaultAsync(driver => driver.MemberId == memberId, ct);

    public async Task<DriverVerificationStatus> VerificationStatusAsync(int memberId, CancellationToken ct)
    {
        var member = await db.Members.AsNoTracking().SingleOrDefaultAsync(item => item.Id == memberId, ct);
        if (member == null || member.IsSuspended)
            return new(true, false, false, false, false, false, "Sign in to post a ride.");

        var driver = await db.DriverProfiles.AsNoTracking().Include(item => item.Vehicle)
            .SingleOrDefaultAsync(item => item.MemberId == memberId, ct);

        var hasDocument = !string.IsNullOrWhiteSpace(member.DocumentFileName);
        var signupAccepted = string.Equals(member.DocumentCheckDecision, "accept", StringComparison.OrdinalIgnoreCase);
        var demo = member.DocumentType == "Demo identity";
        var currentLicense = driver?.LicenseExpiry is DateOnly expiry &&
            expiry > DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var licenseVerified = (demo || driver?.VerificationReviewedUtc != null) &&
            driver?.LicenseVerified == true && currentLicense;
        var backgroundChecked = (demo || driver?.VerificationReviewedUtc != null) &&
            driver?.BackgroundCheckVerified == true;
        var requiresLicense = !demo && (!currentLicense || !HasPrivateLicense(driver?.LicenseDocumentUrl) ||
            driver?.VerificationReviewedUtc != null && !licenseVerified);
        var canPublish = signupAccepted && member.PhoneVerified && licenseVerified && backgroundChecked && driver?.Vehicle != null;

        var message = !signupAccepted || !member.PhoneVerified
            ? "Complete your identity and phone verification before publishing a ride."
            : requiresLicense
            ? "Submit your driver's licence before publishing a ride."
            : !licenseVerified
                ? "Your driver's licence must pass staff review before publishing a ride."
            : !backgroundChecked
                ? "A completed background check is required before publishing a ride."
                : driver?.Vehicle == null
                    ? "Add a vehicle before publishing a ride."
                    : null;

        return new(requiresLicense, hasDocument, signupAccepted, licenseVerified, backgroundChecked, canPublish, message);
    }

    public async Task<DriverOnboardingViewModel?> BuildOnboardingAsync(int memberId, CancellationToken ct)
    {
        var member = await db.Members.AsNoTracking().SingleOrDefaultAsync(item => item.Id == memberId, ct);
        if (member == null)
            return null;

        var driver = await FindByMemberAsync(memberId, ct);
        var verification = await VerificationStatusAsync(memberId, ct);
        var model = new DriverOnboardingViewModel
        {
            PhoneVerified = member.PhoneVerified,
            ProfilePhotoUploaded = !string.IsNullOrWhiteSpace(member.PhotoFileName),
            RequiresLicenseVerification = verification.RequiresLicenseVerification,
            LicenseVerified = verification.LicenseVerified,
            BackgroundCheckVerified = verification.BackgroundCheckVerified,
            HasExistingVehicle = driver?.Vehicle != null,
            ExistingLicenseDocumentUrl = driver?.LicenseDocumentUrl
        };

        if (driver?.Vehicle is { } vehicle)
        {
            model.Make = vehicle.Make;
            model.Model = vehicle.Model;
            model.Year = vehicle.Year;
            model.LicensePlate = vehicle.Plate;
            model.Tier = vehicle.Tier;
            model.PassengerCapacity = vehicle.PassengerCapacity;
            model.IsWheelchairAccessible = vehicle.WheelchairAccessible;
        }

        if (driver != null)
        {
            model.LicenseNumber = driver.LicenseNumber;
            model.LicenseExpiry = driver.LicenseExpiry;
        }

        return model;
    }

    public async Task<(bool Ok, string? Error)> SaveOnboardingAsync(
        int memberId, DriverOnboardingViewModel input, CancellationToken ct)
    {
        var member = await db.Members.SingleOrDefaultAsync(item => item.Id == memberId, ct);
        if (member == null)
            return (false, "Sign in to continue.");

        if (input.PassengerCapacity is < 1 or > 6)
            return (false, "Passenger capacity must be between 1 and 6 seats.");

        if (input.IsWheelchairAccessible)
            input.Tier = VehicleTier.WheelchairAccessible;
        else if (input.Tier == VehicleTier.WheelchairAccessible)
            input.IsWheelchairAccessible = true;

        var maxCapacity = FareSchedule.Find(input.Tier)?.Capacity ?? 6;
        if (input.PassengerCapacity > maxCapacity)
            return (false, $"This vehicle tier supports up to {maxCapacity} seats.");

        var verification = await VerificationStatusAsync(memberId, ct);
        var requiresLicense = verification.RequiresLicenseVerification ||
            input.LicenseFront is { Length: > 0 } || input.LicenseBack is { Length: > 0 };
        string? licenseUrl = null;

        if (requiresLicense)
        {
            if (string.IsNullOrWhiteSpace(input.LicenseNumber))
                return (false, "Enter your driver's license number.");
            if (input.LicenseExpiry is not DateOnly expiry || expiry <= DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime))
                return (false, "Enter a future license expiry date.");
            if (input.LicenseFront is not { Length: > 0 } || input.LicenseBack is not { Length: > 0 })
                return (false, "Upload the front and back of your driver's license.");

            try
            {
                ValidateLicenseFile(input.LicenseFront);
                ValidateLicenseFile(input.LicenseBack);
                var front = await SaveLicenseFileAsync(memberId, input.LicenseFront, "front");
                var back = await SaveLicenseFileAsync(memberId, input.LicenseBack, "back");
                licenseUrl = JsonSerializer.Serialize(new { front, back });
            }
            catch (InvalidOperationException ex)
            {
                return (false, ex.Message);
            }
        }

        var driver = await db.DriverProfiles.Include(item => item.Vehicle)
            .SingleOrDefaultAsync(item => item.MemberId == memberId, ct);
        if (driver == null)
        {
            driver = new DriverProfile
            {
                MemberId = memberId,
                Availability = DriverAvailability.Offline
            };
            db.DriverProfiles.Add(driver);
        }

        if (licenseUrl != null)
        {
            driver.LicenseNumber = input.LicenseNumber!.Trim();
            driver.LicenseExpiry = input.LicenseExpiry;
            driver.LicenseDocumentUrl = licenseUrl;
            driver.LicenseVerified = false;
            driver.BackgroundCheckVerified = false;
            driver.VerificationReviewedUtc = null;
            driver.VerificationStatus = "Pending";
            driver.ReviewedUtc = null;
            driver.ReviewedByMemberId = null;
            driver.ReviewNotes = null;
            if (driver.Availability == DriverAvailability.Available)
                driver.Availability = DriverAvailability.Offline;
        }

        driver.Vehicle ??= new Vehicle();
        driver.Vehicle.Make = input.Make.Trim();
        driver.Vehicle.Model = input.Model.Trim();
        driver.Vehicle.Year = input.Year;
        driver.Vehicle.Plate = input.LicensePlate.Trim().ToUpperInvariant();
        driver.Vehicle.Tier = input.Tier;
        driver.Vehicle.PassengerCapacity = input.PassengerCapacity;
        driver.Vehicle.WheelchairAccessible =
            input.IsWheelchairAccessible || input.Tier == VehicleTier.WheelchairAccessible;

        await db.SaveChangesAsync(ct);
        return (true, null);
    }

    private static void ValidateLicenseFile(IFormFile file)
    {
        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!LicenseExtensions.Contains(extension))
            throw new InvalidOperationException("Use a JPG, PNG, WebP, or PDF for license uploads.");
        if (file.Length == 0 || file.Length > 10 * 1024 * 1024)
            throw new InvalidOperationException("Each license file must be under 10 MB.");
    }

    private async Task<string> SaveLicenseFileAsync(int memberId, IFormFile file, string side)
    {
        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        var absoluteDir = Path.Combine(environment.ContentRootPath, "App_Data", "licenses", memberId.ToString());
        Directory.CreateDirectory(absoluteDir);

        var fileName = $"{side}-{Guid.NewGuid():N}{extension}";
        var absolutePath = Path.Combine(absoluteDir, fileName);
        await using (var stream = File.Create(absolutePath))
            await file.CopyToAsync(stream);

        return fileName;
    }

    private static bool HasPrivateLicense(string? documents) =>
        LicenseFileName(documents, "front") != null && LicenseFileName(documents, "back") != null;

    private static string? LicenseFileName(string? documents, string side)
    {
        if (string.IsNullOrEmpty(documents)) return null;
        try
        {
            using var json = JsonDocument.Parse(documents);
            if (!json.RootElement.TryGetProperty(side, out var value)) return null;
            var name = value.GetString();
            return name != null && name == Path.GetFileName(name) &&
                name.StartsWith(side + "-", StringComparison.Ordinal) &&
                LicenseExtensions.Contains(Path.GetExtension(name)) ? name : null;
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    public string? LicenseFilePath(DriverProfile driver, string side)
    {
        if (side is not ("front" or "back")) return null;
        var name = LicenseFileName(driver.LicenseDocumentUrl, side);
        if (name == null) return null;
        var path = Path.Combine(environment.ContentRootPath, "App_Data", "licenses", driver.MemberId.ToString(), name);
        return File.Exists(path) ? path : null;
    }

    public EstimatePayoutResult EstimatePayout(EstimatePayoutRequest request)
    {
        var tier = request.Tier!.Value;
        var rate = FareSchedule.Find(tier)
            ?? throw new ArgumentOutOfRangeException(nameof(request.Tier));
        if (request.AvailableSeats > rate.Capacity)
            throw new ArgumentOutOfRangeException(nameof(request.AvailableSeats),
                $"This tier supports up to {rate.Capacity} seats.");

        var surge = request.SurgeMultiplier <= 0 ? 1m : request.SurgeMultiplier;
        var perSeat = FareSchedule.EstimateSeatPrice(tier, request.DistanceKm, request.DurationMin, surge);
        var total = FareSchedule.Money(perSeat * request.AvailableSeats);
        return new(tier, rate.BaseFee, rate.PerKm, rate.PerMin, rate.Minimum, surge,
            perSeat, request.AvailableSeats, total);
    }

    public async Task<(PostedRideResult? Result, string? Error)> PublishRideAsync(
        int memberId, PublishPostedRideRequest request, CancellationToken ct)
    {
        var verification = await VerificationStatusAsync(memberId, ct);
        if (verification.RequiresLicenseVerification)
            return (new PostedRideResult(Guid.Empty, PostedRideStatus.Cancelled, request.OriginAddress,
                request.DestinationAddress, request.DepartureTime ?? default, request.AvailableSeats, 0,
                request.AutoApproveRiders, true), verification.Message);

        if (!verification.CanPublishRides)
            return (null, verification.Message);

        var driver = await FindByMemberAsync(memberId, ct);
        if (driver?.Vehicle == null)
            return (null, "Add a vehicle before publishing a ride.");

        if (request.DepartureTime is not DateTime departure || departure <= clock.GetUtcNow().UtcDateTime)
            return (null, "Choose a departure time in the future.");

        if (request.AvailableSeats < 1 || request.AvailableSeats > driver.Vehicle.PassengerCapacity)
            return (null, $"Available seats must be between 1 and {driver.Vehicle.PassengerCapacity}.");

        if (driver.Vehicle.Tier != request.Tier)
            return (null, "The selected tier must match your registered vehicle.");

        ResolvedLocationRoute resolved;
        try
        {
            var start = MatchPlace(request.OriginAddress); var end = MatchPlace(request.DestinationAddress);
            resolved = await locations.ResolveAsync(new LocationRouteInput {
                OriginAddress = request.OriginAddress, DestinationAddress = request.DestinationAddress,
                OriginLatitude = request.OriginLatitude, OriginLongitude = request.OriginLongitude,
                DestinationLatitude = request.DestinationLatitude, DestinationLongitude = request.DestinationLongitude
            }, start?.Id, end?.Id, request.RouteStops, ct);
        }
        catch (ArgumentException error) { return (null, error.Message); }
        var payout = EstimatePayout(new EstimatePayoutRequest
        {
            Tier = request.Tier,
            DistanceKm = resolved.Route.DistanceKm,
            DurationMin = resolved.Route.DurationMin,
            AvailableSeats = request.AvailableSeats
        });

        var stops = request.IntermediateStops?
            .Where(stop => !string.IsNullOrWhiteSpace(stop))
            .Select(stop => stop.Trim())
            .ToArray() ?? [];

        var ride = new PostedRide
        {
            Id = Guid.NewGuid(),
            DriverProfileId = driver.Id,
            VehicleId = driver.Vehicle.Id,
            OriginLatitude = resolved.Origin.Latitude, OriginLongitude = resolved.Origin.Longitude,
            DestinationLatitude = resolved.Destination.Latitude, DestinationLongitude = resolved.Destination.Longitude,
            DistanceKm = resolved.Route.DistanceKm, DurationMin = resolved.Route.DurationMin,
            OriginAddress = request.OriginAddress.Trim(),
            DestinationAddress = request.DestinationAddress.Trim(),
            DepartureTime = departure,
            IntermediateStopsJson = request.RouteStops.Count > 0
                ? JsonSerializer.Serialize(request.RouteStops.Select((s, i) => new PostedRideStopDraft(s.Address, s.PlaceId, s.ArrivalOffsetMin, i, s.Latitude, s.Longitude)))
                : JsonSerializer.Serialize(stops),
            PickupInstructions = string.IsNullOrWhiteSpace(request.PickupInstructions)
                ? null : request.PickupInstructions.Trim(),
            LuggageAllowance = string.IsNullOrWhiteSpace(request.LuggageAllowance)
                ? null : request.LuggageAllowance.Trim(),
            AvailableSeats = request.AvailableSeats,
            AutoApproveRiders = request.AutoApproveRiders,
            EstimatedPricePerSeat = payout.EstimatedPricePerSeat,
            Status = PostedRideStatus.Active,
            CreatedUtc = clock.GetUtcNow().UtcDateTime
        };

        db.PostedRides.Add(ride);
        await db.SaveChangesAsync(ct);
        return (new PostedRideResult(ride.Id, ride.Status, ride.OriginAddress, ride.DestinationAddress,
            ride.DepartureTime, ride.AvailableSeats, ride.EstimatedPricePerSeat, ride.AutoApproveRiders, false), null);
    }

    public async Task<(PostedRideResult? Result, string? Error)> PublishDraftAsync(
        int memberId, PostedRideDraft draft, bool acceptPolicy, CancellationToken ct)
    {
        if (!acceptPolicy)
            return (null, "Accept DashLane's Driver Punctuality & Cancellation Policy to publish.");
        if (draft.EstimatedPricePerSeat <= 0 || draft.AvailableSeats < 1)
            return (null, "Complete Instructions & Fares before publishing.");

        var driver = await FindByMemberAsync(memberId, ct);
        if (driver?.Vehicle == null)
            return (null, "Add a vehicle before publishing a ride.");

        return await PublishRideAsync(memberId, new PublishPostedRideRequest
        {
            RouteStops = draft.Stops.Select(s => new PostRouteStopInput { Address = s.Address, PlaceId = s.PlaceId, Latitude = s.Latitude, Longitude = s.Longitude, ArrivalOffsetMin = s.ArrivalOffsetMin }).ToList(),
            OriginLatitude = draft.OriginLatitude, OriginLongitude = draft.OriginLongitude,
            DestinationLatitude = draft.DestinationLatitude, DestinationLongitude = draft.DestinationLongitude,
            OriginAddress = draft.OriginAddress,
            DestinationAddress = draft.DestinationAddress,
            DepartureTime = draft.DepartureUtc,
            IntermediateStops = draft.Stops.OrderBy(stop => stop.Order).Select(stop => stop.Address).ToArray(),
            PickupInstructions = draft.PickupInstructions,
            LuggageAllowance = draft.LuggageAllowance,
            AvailableSeats = draft.AvailableSeats,
            AutoApproveRiders = draft.AutoApproveRiders,
            Tier = draft.Tier ?? driver.Vehicle.Tier,
            DistanceKm = draft.DistanceKm,
            DurationMin = draft.DurationMin
        }, ct);
    }

    public async Task<ToggleAvailabilityResult?> ToggleAvailabilityAsync(int memberId, ToggleAvailabilityRequest request, CancellationToken ct)
    {
        var driver = await db.DriverProfiles.SingleOrDefaultAsync(item => item.MemberId == memberId, ct);
        if (driver == null)
            return null;

        if (request.Online)
        {
            if (request.Latitude is not (>= -90 and <= 90) || request.Longitude is not (>= -180 and <= 180) ||
                !(await VerificationStatusAsync(memberId, ct)).CanPublishRides)
                return null;
            driver.Latitude = request.Latitude.Value;
            driver.Longitude = request.Longitude.Value;
            driver.LocationUpdatedUtc = clock.GetUtcNow().UtcDateTime;
            if (driver.Availability == DriverAvailability.Offline)
                driver.Availability = DriverAvailability.Available;
        }
        else if (driver.Availability == DriverAvailability.Available)
        {
            driver.Availability = DriverAvailability.Offline;
        }
        else if (driver.Availability == DriverAvailability.Offline)
        {
            return new(false, driver.Availability.ToString());
        }
        else
        {
            return new(driver.Availability != DriverAvailability.Offline, driver.Availability.ToString());
        }

        await db.SaveChangesAsync(ct);
        return new(driver.Availability == DriverAvailability.Available, driver.Availability.ToString());
    }

    public async Task<PostedRide?> FindPostedRideAsync(Guid id, int memberId, CancellationToken ct) =>
        await db.PostedRides.Include(ride => ride.Vehicle).Include(ride => ride.Driver)
            .ThenInclude(driver => driver.Member)
            .SingleOrDefaultAsync(ride => ride.Id == id && ride.Driver.MemberId == memberId, ct);

    public async Task<decimal?> CompletedEarningsAsync(int memberId, CancellationToken ct)
    {
        var driver = await FindByMemberAsync(memberId, ct);
        if (driver == null) return null;
        // SQLite does not aggregate decimal values; sum persisted fares after materialization.
        var fares = await db.RideBookings.AsNoTracking()
            .Where(booking => booking.DriverProfileId == driver.Id && booking.Status == RideStatus.Completed)
            .Select(booking => booking.Fare).ToListAsync(ct);
        return FareSchedule.Money(fares.Sum());
    }

    public async Task<ActiveTripViewModel?> BuildActiveTripAsync(Guid postedRideId, int memberId, CancellationToken ct)
    {
        var ride = await FindPostedRideAsync(postedRideId, memberId, ct);
        if (ride == null)
            return null;

        var stops = ParseStops(ride.IntermediateStopsJson);
        var pending = await FindPendingRequestAsync(ride.DriverProfileId, ct, postedRideId);
        var active = await FindActiveBookingAsync(ride.DriverProfileId, postedRideId, ct);
        var postedBookings = await db.RideBookings.AsNoTracking()
            .Include(booking => booking.Rider).Where(booking => booking.PostedRideId == postedRideId &&
                (booking.Status == RideStatus.Assigned || booking.Status == RideStatus.Arrived ||
                 booking.Status == RideStatus.InProgress || booking.Status == RideStatus.Completed))
            .OrderBy(booking => booking.AssignedUtc).ToListAsync(ct);
        var originPlace = MatchPlace(ride.OriginAddress);
        var destinationPlace = MatchPlace(ride.DestinationAddress);
        var corridor = originPlace != null && destinationPlace != null
            ? RideRouteCatalog.Find(originPlace.Id, destinationPlace.Id) : null;

        (decimal DistanceKm, decimal DurationMin) metrics = (ride.DistanceKm ?? corridor?.DistanceKm ?? 0, ride.DurationMin ?? corridor?.DurationMin ?? 0);
        if ((ride.DistanceKm == null || ride.DurationMin == null) && originPlace != null && destinationPlace != null)
        {
            try { metrics = DriverRoutePlanner.Measure(originPlace.Id, destinationPlace.Id,
                stops.Select(stop => new PostRouteStopInput { Address = stop.Address, PlaceId = stop.PlaceId }).ToArray()); }
            catch (ArgumentException) { /* Older free-text stops retain their direct corridor preview. */ }
        }
        return new ActiveTripViewModel
        {
            CompletedEarnings = await CompletedEarningsAsync(memberId, ct) ?? 0m,
            PostedRideId = ride.Id,
            IsOnline = ride.Driver.Availability == DriverAvailability.Available ||
                       ride.Driver.Availability == DriverAvailability.Dispatched ||
                       ride.Driver.Availability == DriverAvailability.OnTrip,
            RideStatus = ride.Status,
            PickupInstructions = ride.PickupInstructions,
            AutoApproveRiders = ride.AutoApproveRiders,
            OriginAddress = ride.OriginAddress,
            DestinationAddress = ride.DestinationAddress,
            OriginPlaceId = originPlace?.Id ?? "",
            DestinationPlaceId = destinationPlace?.Id ?? "",
            DepartureUtc = ride.DepartureTime,
            DistanceKm = metrics.DistanceKm,
            DurationMin = metrics.DurationMin,
            AvailableSeats = ride.AvailableSeats,
            EstimatedPricePerSeat = ride.EstimatedPricePerSeat,
            EstimatedTotalEarnings = FareSchedule.Money(ride.EstimatedPricePerSeat * ride.AvailableSeats),
            VehicleLabel = $"{ride.Vehicle.Year} {ride.Vehicle.Make} {ride.Vehicle.Model}".Trim(),
            LicensePlate = ride.Vehicle.Plate,
            LicenseVerified = ride.Driver.LicenseVerified,
            Stops = stops,
            PendingRequest = pending,
            ActiveBooking = active,
            PostedBookings = postedBookings.Select(booking => new ActiveBookingView(booking.Id, booking.Status,
                booking.Rider.PublicName, booking.PickupAddress ?? ride.OriginAddress, booking.Passengers,
                booking.Fare, booking.PickupEtaUtc)).ToArray(),
            Places = RideRouteCatalog.View.Places,
            Routes = RideRouteCatalog.View.Routes
        };
    }

    public async Task<(IncomingRiderRequestView? Request, string? Error)> SimulateIncomingRequestAsync(
        int memberId, Guid postedRideId, CancellationToken ct)
    {
        var posted = await FindPostedRideAsync(postedRideId, memberId, ct);
        if (posted == null)
            return (null, "Posted ride not found.");
        if (posted.Status is PostedRideStatus.Cancelled or PostedRideStatus.Completed)
            return (null, "This posted ride is no longer active.");

        var driver = posted.Driver;
        if (driver.Availability is DriverAvailability.Dispatched or DriverAvailability.OnTrip)
            return (null, "Finish or respond to your current dispatch before simulating another request.");

        var origin = MatchPlace(posted.OriginAddress) ?? RideRouteCatalog.View.Places[0];
        var destination = MatchPlace(posted.DestinationAddress)
            ?? RideRouteCatalog.View.Places.First(place => place.Id != origin.Id);
        var corridor = RideRouteCatalog.Find(origin.Id, destination.Id)
            ?? RideRouteCatalog.View.Routes.First(route => route.PickupId == origin.Id);

        driver.Availability = DriverAvailability.Available;
        driver.Latitude = origin.Latitude;
        driver.Longitude = origin.Longitude;

        var rider = await EnsureDemoRiderAsync(ct);
        var passengers = Math.Clamp(Math.Min(2, posted.AvailableSeats), 1, posted.Vehicle.PassengerCapacity);
        var now = clock.GetUtcNow().UtcDateTime;
        var fare = posted.EstimatedPricePerSeat * passengers;

        var booking = new RideBooking
        {
            Id = Guid.NewGuid(),
            RiderId = rider.Id,
            DriverProfileId = driver.Id,
            Driver = driver,
            Tier = posted.Vehicle.Tier,
            Status = RideStatus.Requested,
            PickupAddress = origin.Address,
            DestinationAddress = destination.Address,
            PickupLatitude = origin.Latitude,
            PickupLongitude = origin.Longitude,
            DestinationLatitude = destination.Latitude,
            DestinationLongitude = destination.Longitude,
            Passengers = passengers,
            RequiresWheelchairAccess = posted.Vehicle.WheelchairAccessible,
            DistanceKm = corridor.DistanceKm,
            DurationMin = corridor.DurationMin,
            FareBeforeDiscount = fare,
            QuotedFare = fare,
            Fare = fare,
            SurgeMultiplier = 1m,
            PickupInstructions = posted.PickupInstructions,
            RequestedUtc = now,
            AcceptanceDeadlineUtc = now.AddSeconds(30)
        };

        driver.Availability = DriverAvailability.Dispatched;
        booking.DispatchAttempts.Add(new DispatchAttempt { DriverProfileId = driver.Id });
        db.RideBookings.Add(booking);
        await db.SaveChangesAsync(ct);

        return (new IncomingRiderRequestView(booking.Id, rider.PublicName, 4.9,
            $"{origin.Name} · {origin.Address}", passengers, fare, booking.AcceptanceDeadlineUtc!.Value, now), null);
    }

    public async Task<IncomingRiderRequestView?> FindPendingRequestAsync(int driverProfileId, CancellationToken ct, Guid? postedRideId = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var booking = await db.RideBookings.AsNoTracking()
            .Include(ride => ride.Rider)
            .Where(ride => ride.DriverProfileId == driverProfileId &&
                           (ride.PostedRideId == null || ride.PostedRideId == postedRideId) &&
                           ride.Status == RideStatus.Requested &&
                           ride.AcceptanceDeadlineUtc > now)
            .OrderByDescending(ride => ride.RequestedUtc)
            .FirstOrDefaultAsync(ct);
        if (booking == null)
            return null;

        var rating = await db.ReviewFeedback.Where(review => review.IsDriver &&
            review.RideBooking.RiderId == booking.RiderId && review.RideBooking.Status == RideStatus.Completed)
            .AverageAsync(review => (double?)review.Rating, ct);
        return new IncomingRiderRequestView(booking.Id, booking.Rider.PublicName, rating,
            booking.PickupAddress ?? "Requested pickup",
            booking.Passengers, booking.Fare, booking.AcceptanceDeadlineUtc!.Value, now);
    }

    private async Task<ActiveBookingView?> FindActiveBookingAsync(int driverProfileId, Guid postedRideId, CancellationToken ct)
    {
        var booking = await db.RideBookings.AsNoTracking()
            .Include(ride => ride.Rider)
            .Where(ride => ride.DriverProfileId == driverProfileId &&
                           (ride.PostedRideId == postedRideId || ride.PostedRideId == null) &&
                           (ride.Status == RideStatus.Assigned || ride.Status == RideStatus.Arrived ||
                            ride.Status == RideStatus.InProgress))
            .OrderByDescending(ride => ride.AssignedUtc)
            .FirstOrDefaultAsync(ct);
        if (booking == null)
            return null;

        return new ActiveBookingView(booking.Id, booking.Status, booking.Rider.PublicName,
            booking.PickupAddress ?? "Pickup",
            booking.Passengers, booking.Fare, booking.PickupEtaUtc);
    }

    private async Task<Member> EnsureDemoRiderAsync(CancellationToken ct)
    {
        const string email = "demo.rider@dashlane.local";
        var existing = await db.Members.SingleOrDefaultAsync(member => member.Email == email, ct);
        if (existing != null)
            return existing;

        var rider = new Member
        {
            Email = email,
            FullName = "Alex Rider",
            LegalName = "Alex Rider",
            PhoneVerified = true,
            PhotoFileName = "demo",
            CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
            OnboardingCompletedUtc = clock.GetUtcNow().UtcDateTime
        };
        db.Members.Add(rider);
        await db.SaveChangesAsync(ct);
        return rider;
    }

    private static RidePlace? MatchPlace(string address) =>
        RideRouteCatalog.View.Places.FirstOrDefault(place =>
            address.Contains(place.Name, StringComparison.OrdinalIgnoreCase) ||
            address.Contains(place.Address, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<PostedRideStopDraft> ParseStops(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0 &&
                document.RootElement[0].ValueKind == JsonValueKind.Object)
                return JsonSerializer.Deserialize<PostedRideStopDraft[]>(json) ?? [];
            var labels = JsonSerializer.Deserialize<string[]>(json) ?? [];
            return labels.Select((address, index) => new PostedRideStopDraft(address, MatchPlace(address)?.Id, (index + 1) * 10, index))
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
