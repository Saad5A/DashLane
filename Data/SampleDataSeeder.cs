using System.Security.Cryptography;
using System.Text;
using DashLane.Models;
using DashLane.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Data;

/// <summary>Explicit demo fixtures. Demo accounts use password DashLane2026!; never use them for real users.</summary>
public static class SampleDataSeeder
{
    public const string DemoPassword = "DashLane2026!";
    private const int RidesPerDriver = 11;
    private record DemoDriver(string Name, string Email, int Year, string Make, string Model, string Colour,
        int RideCount = RidesPerDriver);
    private record Stop(string Address, double Latitude, double Longitude);

    private static readonly DemoDriver[] Drivers =
    [
        new("Maya Lin", "maya.lin@dashlane-demo.ca", 2022, "Honda", "Civic Touring", "Silver"),
        new("Devon Brooks", "devon.brooks@dashlane-demo.ca", 2021, "Toyota", "Corolla SE", "Midnight Black"),
        new("Priya Nair", "priya.nair@dashlane-demo.ca", 2023, "Hyundai", "Elantra Preferred", "White"),
        new("Tariq Al-Mansoor", "tariq.mansoor@dashlane-demo.ca", 2020, "Mazda", "Mazda3 GT", "Machine Grey"),
        new("Chloe Tremblay", "chloe.tremblay@dashlane-demo.ca", 2022, "Subaru", "Crosstrek Outdoor", "Cool Grey Khaki"),
        new("DashLane Demo", "demo@dashlane-demo.ca", 2023, "Toyota", "Prius", "White"),
        new("DashLane Demo", "demo@dashlane.com", 2023, "Toyota", "Prius", "White", RideCount: 2)
    ];

    // Fixed hub coordinates; distance and duration below are estimates, not live traffic measurements.
    private static readonly Stop[] Stops =
    [
        new("Square One, 100 City Centre Dr, Mississauga", 43.5931, -79.6426),
        new("Brampton GO, 27 Church St W, Brampton", 43.6869, -79.7635),
        new("Oakville GO, 214 Cross Ave, Oakville", 43.4551, -79.6824),
        new("Burlington GO, 2101 Fairview St, Burlington", 43.3408, -79.8091),
        new("Milton GO, 780 Main St E, Milton", 43.5234, -79.8688),
        new("Kipling Station, St Albans Rd, Etobicoke", 43.6374, -79.5350),
        new("Union Station, 65 Front St W, Toronto", 43.6453, -79.3806),
        new("North York Centre, 5100 Yonge St, North York", 43.7687, -79.4120),
        new("Scarborough Town Centre, 300 Borough Dr, Scarborough", 43.7764, -79.2578),
        new("Toronto Pearson Terminal 1, 6301 Silver Dart Dr, Mississauga", 43.6812, -79.6115),
        new("Sheridan Davis, 7899 McLaughlin Rd, Brampton", 43.6564, -79.7396)
    ];

    private const string LegacyAdminEmail = "admin@dashlane-demo.ca";
    private static readonly string[] AdminEmails = [LegacyAdminEmail, "admin@dashlane.com"];
    private static readonly string[] ApplicantEmails = ["applicant1@dashlane-demo.ca", "applicant2@dashlane-demo.ca", "applicant3@dashlane-demo.ca"];

    public static async Task SeedAsync(DashLaneContext db, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("America/Toronto");
        var localDay = TimeZoneInfo.ConvertTimeFromUtc(now, eastern).Date;
        var hasher = new PasswordHasher<Member>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var ids = Enumerable.Range(0, Drivers.Length * RidesPerDriver).Select(RideId).ToArray();
        var existing = (await db.PostedRides.Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToListAsync(ct)).ToHashSet();

        for (var driverIndex = 0; driverIndex < Drivers.Length; driverIndex++)
        {
            var demo = Drivers[driverIndex];
            var member = await db.Members.SingleOrDefaultAsync(m => m.Email == demo.Email, ct);
            if (member == null)
            {
                member = new Member { Email = demo.Email, FullName = demo.Name, LegalName = demo.Name,
                    CreatedAtUtc = now, DateOfBirth = new DateOnly(1993 + driverIndex, 4, 12),
                    HomeCity = "Mississauga", PreferredLanguage = "en-CA", Languages = "English",
                    Bio = "DashLane sample driver account.", PhoneNumber = $"+1416555010{driverIndex + 1}",
                    PhoneVerified = true, DocumentType = "Demo identity", DocumentCheckDecision = "accept",
                    DocumentCheckSummary = "Explicit demo fixture; no real identity check performed.",
                    DocumentSubmittedUtc = now, DocumentCheckedUtc = now,
                    ProfileCompletedUtc = now, OnboardingCompletedUtc = now };
                db.Members.Add(member);
            }
            else if (member.DocumentType != "Demo identity")
            {
                continue;
            }
            member.PasswordHash ??= hasher.HashPassword(member, DemoPassword);

            var driver = member.Id == 0 ? null : await db.DriverProfiles.Include(d => d.Vehicle)
                .SingleOrDefaultAsync(d => d.MemberId == member.Id, ct);
            if (driver == null)
            {
                driver = new DriverProfile { Member = member, LicenseVerified = true, BackgroundCheckVerified = true, VerificationStatus = "Approved",
                    LicenseNumber = $"DEMO-DRIVER-{driverIndex + 1}", LicenseExpiry = DateOnly.FromDateTime(now.AddYears(3)),
                    Availability = DriverAvailability.Available, Latitude = Stops[0].Latitude, Longitude = Stops[0].Longitude };
                db.DriverProfiles.Add(driver);
            }
            if (driver.Vehicle == null)
            {
                // Vehicle has no colour property; retain it in the demo display label without a schema change.
                driver.Vehicle = new Vehicle { Make = demo.Make, Model = $"{demo.Model} ({demo.Colour})",
                    Year = demo.Year, Plate = $"DEMO{driverIndex + 1:000}", Tier = VehicleTier.Standard,
                    PassengerCapacity = 4, WheelchairAccessible = false };
            }

            // Do not reset passwords, consumed seats, verification or availability on subsequent startups.
            for (var index = 0; index < demo.RideCount; index++)
            {
                var slot = driverIndex * RidesPerDriver + index;
                if (existing.Contains(ids[slot])) continue;
                var origin = Stops[(index + driverIndex * 2) % Stops.Length];
                var destination = Stops[(index + driverIndex * 2 + driverIndex + 1) % Stops.Length];
                var distance = FareSchedule.Money((decimal)(RideService.DistanceKm(origin.Latitude, origin.Longitude,
                    destination.Latitude, destination.Longitude) * 1.25));
                var duration = Math.Max(8m, Math.Round(distance / 35m * 60m, 0));
                var localDeparture = DateTime.SpecifyKind(localDay.AddDays(index + 1)
                    .AddHours(new[] { 7, 12, 17 }[index % 3]).AddMinutes(driverIndex * 10 + 15), DateTimeKind.Unspecified);
                db.PostedRides.Add(new PostedRide { Id = ids[slot], Driver = driver, Vehicle = driver.Vehicle,
                    OriginAddress = origin.Address, DestinationAddress = destination.Address,
                    OriginLatitude = origin.Latitude, OriginLongitude = origin.Longitude,
                    DestinationLatitude = destination.Latitude, DestinationLongitude = destination.Longitude,
                    DistanceKm = distance, DurationMin = duration,
                    DepartureTime = TimeZoneInfo.ConvertTimeToUtc(localDeparture, eastern),
                    AvailableSeats = 1 + slot % 4, EstimatedPricePerSeat = FareSchedule.EstimateSeatPrice(driver.Vehicle.Tier, distance, duration),
                    AutoApproveRiders = true, Status = PostedRideStatus.Active, CreatedUtc = now,
                    PickupInstructions = "Demo trip: meet at the public passenger pickup area. Route metrics are estimates.",
                    LuggageAllowance = "Carry-On" });
            }
        }
        foreach (var email in AdminEmails)
        {
            if (await db.Members.AnyAsync(m => m.Email == email, ct)) continue;
            var admin = new Member { Email = email, FullName = "DashLane Operations", LegalName = "DashLane Operations",
                IsAdmin = true, DocumentType = "Demo identity", PhoneVerified = true, DocumentCheckDecision = "accept", CreatedAtUtc = now,
                ProfileCompletedUtc = now, OnboardingCompletedUtc = now };
            admin.PasswordHash = hasher.HashPassword(admin, DemoPassword);
            db.Members.Add(admin);
        }
        for (var index = 0; index < ApplicantEmails.Length; index++)
        {
            var email = ApplicantEmails[index];
            if (await db.Members.AnyAsync(m => m.Email == email, ct)) continue;
            var applicant = new Member { Email = email, FullName = new[] { "Jordan Patel", "Elena Martin", "Noah Chen" }[index],
                CreatedAtUtc = now.AddMinutes(-20 * (index + 1)), PhoneVerified = true,
                DocumentType = "Demo identity", DocumentCheckDecision = "review", ProfileCompletedUtc = now, OnboardingCompletedUtc = now,
                HomeCity = new[] { "Brampton", "Oakville", "Toronto" }[index], Bio = "Sample driver verification applicant." };
            applicant.PasswordHash = hasher.HashPassword(applicant, DemoPassword);
            db.DriverProfiles.Add(new DriverProfile { Member = applicant, VerificationStatus = "Pending",
                Availability = DriverAvailability.Offline, LicenseNumber = $"SAMPLE-ONLY-{index + 1}",
                LicenseExpiry = DateOnly.FromDateTime(now.AddYears(2)), Latitude = Stops[0].Latitude, Longitude = Stops[0].Longitude,
                Vehicle = new Vehicle { Tier = VehicleTier.Standard, PassengerCapacity = 4, Year = 2022,
                    Make = new[] { "Kia", "Ford", "Nissan" }[index], Model = new[] { "Forte", "Escape", "Sentra" }[index], Plate = $"REVIEW{index + 1}" } });
        }
        var portalEmails = ApplicantEmails.Concat(AdminEmails).ToArray();
        var existingPortalMembers = await db.Members.Where(member => portalEmails.Contains(member.Email) &&
            (member.DocumentType == "Demo identity" ||
                (member.Email == LegacyAdminEmail && member.FullName == "DashLane Operations") ||
                (ApplicantEmails.Contains(member.Email) && member.Bio == "Sample driver verification applicant."))).ToListAsync(ct);
        foreach (var member in existingPortalMembers)
        {
            member.DocumentType = "Demo identity";
            member.PasswordHash ??= hasher.HashPassword(member, DemoPassword);
        }
        await db.SaveChangesAsync(ct);
        var moderationDemoId = Guid.Parse("d45a1e00-0000-4000-8000-000000000001");
        if (!await db.RideBookings.AnyAsync(r => r.Id == moderationDemoId, ct))
        {
            var rider = await db.Members.SingleAsync(m => m.Email == "maya.lin@dashlane-demo.ca", ct);
            var posted = await db.PostedRides.Include(p => p.Driver).ThenInclude(d => d.Member)
                .FirstOrDefaultAsync(p => p.Driver.Member.Email == "devon.brooks@dashlane-demo.ca" && p.AvailableSeats > 1 && p.DepartureTime > now, ct);
            if (posted != null)
            {
                db.RideBookings.Add(new RideBooking { Id = moderationDemoId, Rider = rider, Driver = posted.Driver,
                    PostedRideId = posted.Id, ScheduledDepartureUtc = posted.DepartureTime, Status = RideStatus.Assigned,
                    AssignedUtc = now, RequestedUtc = now, PickupEtaUtc = posted.DepartureTime, Passengers = 1,
                    PickupAddress = posted.OriginAddress, DestinationAddress = posted.DestinationAddress,
                    PickupLatitude = posted.OriginLatitude!.Value, PickupLongitude = posted.OriginLongitude!.Value,
                    DestinationLatitude = posted.DestinationLatitude!.Value, DestinationLongitude = posted.DestinationLongitude!.Value,
                    DistanceKm = posted.DistanceKm ?? 1, DurationMin = posted.DurationMin ?? 1, Tier = posted.Vehicle?.Tier ?? VehicleTier.Standard,
                    Fare = posted.EstimatedPricePerSeat, QuotedFare = posted.EstimatedPricePerSeat, SurgeMultiplier = 1 });
                posted.AvailableSeats--;
                var message = "Please book direct and pay cash outside the app. Contact me on WhatsApp.";
                var result = new ChatModerationService().AnalyzeMessage(message);
                db.TripMessages.AddRange(new TripMessage { RideBookingId = moderationDemoId, IsDriver = false, Text = "I will meet you at the main pickup entrance.", CreatedUtc = now.AddMinutes(-2) },
                    new TripMessage { RideBookingId = moderationDemoId, IsDriver = false, Text = ChatModerationService.BlockedMessage, CreatedUtc = now });
                db.ChatModerationAlerts.Add(new() { RideBookingId = moderationDemoId, PostedRideId = posted.Id, SenderMemberId = rider.Id,
                    RiderMemberId = rider.Id, DriverMemberId = posted.Driver.MemberId, OriginalMessage = message,
                    ViolationCategory = result.ViolationCategory, MatchedTrigger = result.MatchedTrigger, SanitizedPreview = result.SanitizedPreview, CreatedAtUtc = now });
                foreach (var member in new[] { rider, posted.Driver.Member })
                { member.IsFlagged = true; member.FlagReason = $"Demo off-platform circumvention attempt initiated by member #{rider.Id}. Both participants await review."; member.FlaggedAtUtc = now; }
                await db.SaveChangesAsync(ct);
            }
        }
        await transaction.CommitAsync(ct);
    }

    public static async Task DisableAsync(DashLaneContext db)
    {
        var emails = Drivers.Select(driver => driver.Email).Append("demo.rider@dashlane.local").ToArray();
        var portalEmails = ApplicantEmails.Concat(AdminEmails).ToArray();
        await db.Members.Where(member =>
                (emails.Contains(member.Email) && member.DocumentType == "Demo identity") ||
                (portalEmails.Contains(member.Email) && (member.DocumentType == "Demo identity" ||
                    (member.Email == LegacyAdminEmail && member.FullName == "DashLane Operations") ||
                    (ApplicantEmails.Contains(member.Email) && member.Bio == "Sample driver verification applicant."))))
            .ExecuteUpdateAsync(rows => rows.SetProperty(member => member.PasswordHash, (string?)null)
                .SetProperty(member => member.DocumentType, "Demo identity"));
        var ids = Enumerable.Range(0, Drivers.Length * RidesPerDriver).Select(RideId).ToArray();
        await db.PostedRides.Where(ride => ids.Contains(ride.Id) &&
            (ride.Status == PostedRideStatus.Active || ride.Status == PostedRideStatus.Scheduled))
            .ExecuteUpdateAsync(rows => rows.SetProperty(ride => ride.Status, PostedRideStatus.Cancelled));
        await db.DriverProfiles.Where(driver => driver.Member.DocumentType == "Demo identity")
            .ExecuteUpdateAsync(rows => rows.SetProperty(driver => driver.Availability, DriverAvailability.Offline));
    }

    private static Guid RideId(int slot) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"dashlane-demo-posted-v1-{slot}"))[..16]);
}
