using System.Security.Claims;
using DashLane.Data;
using DashLane.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Controllers;

[Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AdminController(DashLaneContext db, IWebHostEnvironment environment) : Controller
{
    private int AdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ||
            !await db.Members.AnyAsync(m => m.Id == id && m.IsAdmin && !m.IsSuspended))
        { context.Result = RedirectToAction("Index", "Home"); return; }
        ViewData["PendingCount"] = await db.DriverProfiles.CountAsync(d => d.VerificationStatus == "Pending");
        await next();
    }

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var trips = await RideRows();
        var timezone = TimeZoneInfo.FindSystemTimeZoneById("America/Toronto");
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, timezone).Date;
        var queue = await db.DriverProfiles.AsNoTracking().Include(d => d.Member).Include(d => d.Vehicle)
            .Where(d => d.VerificationStatus == "Pending").OrderBy(d => d.Member.CreatedAtUtc).ToListAsync();
        var payments = await db.PaymentTransactions.AsNoTracking().Where(p => p.Status == "Completed").Select(p => p.Amount).ToListAsync();
        return View(new AdminOverviewViewModel(trips.Count(r => TimeZoneInfo.ConvertTimeFromUtc(r.Departure, timezone).Date == today && r.Status is not ("Completed" or "Cancelled")),
            queue.Count, await db.Members.CountAsync(), payments.Sum(), queue.Take(4).ToArray(), trips.Take(8).ToArray(),
            trips.Where(r => r.IsPosted && r.Status is not ("Completed" or "Cancelled")).ToArray())
        { SafetyFlags = await db.ChatModerationAlerts.CountAsync(a => !a.IsResolved), Alerts = (await ModerationAlerts()).Where(a => !a.Alert.IsResolved).Take(8).ToArray() });
    }

    [HttpGet]
    public async Task<IActionResult> Verifications(string status = "Pending", int? id = null)
    {
        if (status is not ("Pending" or "Approved" or "Rejected")) status = "Pending";
        var applicants = await db.DriverProfiles.AsNoTracking().Include(d => d.Member).Include(d => d.Vehicle)
            .Where(d => d.VerificationStatus == status).OrderBy(d => d.Member.CreatedAtUtc).ToListAsync();
        return View(new AdminVerificationsViewModel(applicants, applicants.FirstOrDefault(d => d.Id == id) ?? applicants.FirstOrDefault(), status));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Review(AdminReviewInput input)
    {
        if (!ModelState.IsValid || input.Decision is not ("Approve" or "Reject" or "Reupload")) return BadRequest("Choose a decision and supply reviewer notes (up to 1000 characters).");
        var driver = await db.DriverProfiles.Include(d => d.Member).Include(d => d.Vehicle).SingleOrDefaultAsync(d => d.Id == input.Id);
        if (driver == null) return NotFound();
        if (input.Decision == "Approve" && (driver.Member.IsSuspended || !driver.Member.PhoneVerified || driver.Vehicle == null ||
            driver.LicenseExpiry is DateOnly expiry && expiry < DateOnly.FromDateTime(DateTime.UtcNow)))
        { TempData["AdminNotice"] = "Approval requires an active account, verified phone, registered vehicle and an unexpired licence."; return RedirectToAction(nameof(Verifications), new { id = input.Id }); }
        var approved = input.Decision == "Approve";
        driver.VerificationStatus = approved ? "Approved" : input.Decision == "Reject" ? "Rejected" : "Pending";
        driver.LicenseVerified = approved; driver.BackgroundCheckVerified = approved;
        driver.Availability = approved ? DriverAvailability.Available : DriverAvailability.Offline;
        driver.ReviewNotes = input.Notes.Trim(); driver.ReviewedUtc = DateTime.UtcNow; driver.ReviewedByMemberId = AdminId;
        Notice(driver.MemberId, $"Driver verification: {driver.VerificationStatus}. {input.Notes.Trim()}");
        Audit("Driver " + input.Decision, driver.Id.ToString(), input.Notes);
        await db.SaveChangesAsync();
        TempData["AdminNotice"] = "Verification decision saved and an in-app notice created.";
        return RedirectToAction(nameof(Verifications), new { status = driver.VerificationStatus, id = driver.Id });
    }

    [HttpGet]
    public async Task<IActionResult> Rides(string? q, string status = "All", Guid? id = null, bool isPosted = true)
    {
        var all = await RideRows();
        var rows = all.Where(r => (string.IsNullOrWhiteSpace(q) || $"{r.Id} {r.Origin} {r.Destination} {r.Driver} {r.Plate}".Contains(q.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            (status == "All" || status == "Scheduled" && r.Status is "Active" or "Scheduled" or "Assigned" or "Requested" ||
             status == "In Progress" && r.Status is "InProgress" or "Arrived" || r.Status == status)).ToArray();
        var selected = id.HasValue ? all.FirstOrDefault(r => r.Id == id && r.IsPosted == isPosted) : null;
        var passengers = selected == null ? [] : await db.RideBookings.AsNoTracking().Include(r => r.Rider)
            .Where(r => selected.IsPosted ? r.PostedRideId == selected.Id : r.Id == selected.Id)
            .Select(r => new AdminPassenger(r.Rider.FullName, r.Passengers, r.Status.ToString())).ToListAsync();
        return View(new AdminRidesViewModel(rows, q, status, selected, passengers)
        { MatchingMembers = string.IsNullOrWhiteSpace(q) ? [] : await db.Members.AsNoTracking().Where(m => m.FullName.Contains(q) || m.Email.Contains(q)).Take(10).ToListAsync(),
            Alerts = selected == null ? [] : (await ModerationAlerts()).Where(a => selected.IsPosted ? a.Alert.PostedRideId == selected.Id : a.Alert.RideBookingId == selected.Id).ToArray(),
            Transcript = selected == null ? [] : await db.TripMessages.AsNoTracking()
                .Where(m => selected.IsPosted ? m.RideBooking.PostedRideId == selected.Id : m.RideBookingId == selected.Id)
                .OrderBy(m => m.CreatedUtc).Select(m => new AdminChatTranscriptLine(m.IsDriver ? "Driver" : "Rider", m.Text, m.CreatedUtc)).ToListAsync() });
    }

    [HttpGet]
    public async Task<IActionResult> Members(string? q, string role = "All Members")
    {
        var query = db.Members.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q)) { var term = q.Trim().ToLowerInvariant(); query = query.Where(m => m.FullName.ToLower().Contains(term) || m.Email.ToLower().Contains(term)); }
        var members = await query.OrderBy(m => m.FullName).ToListAsync();
        var drivers = await db.DriverProfiles.AsNoTracking().Include(d => d.Vehicle).ToDictionaryAsync(d => d.MemberId);
        var rows = new List<AdminMemberRow>();
        foreach (var member in members)
        {
            var driver = drivers.GetValueOrDefault(member.Id);
            if (role == "Verified Drivers" && driver?.VerificationStatus != "Approved" ||
                role == "Pending Drivers" && driver?.VerificationStatus != "Pending" || role == "Riders Only" && driver != null ||
                role == "Suspended" && !member.IsSuspended || role == "Flagged" && !member.IsFlagged) continue;
            rows.Add(new(member, driver, await db.RideBookings.CountAsync(r => r.RiderId == member.Id || r.Driver != null && r.Driver.MemberId == member.Id)));
        }
        return View(new AdminMembersViewModel(rows, q, role));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MemberAction(AdminMemberInput input)
    {
        if (!ModelState.IsValid || input.Action is not ("Verify" or "Suspend" or "Reinstate" or "ClearFlag")) return BadRequest("Choose an action and provide an audit reason.");
        await using var transaction = await db.Database.BeginTransactionAsync();
        var member = await db.Members.SingleOrDefaultAsync(m => m.Id == input.Id);
        if (member == null) return NotFound();
        if (member.IsAdmin && input.Action == "Suspend") return BadRequest("Admin accounts cannot be suspended from this directory.");
        var driver = await db.DriverProfiles.SingleOrDefaultAsync(d => d.MemberId == member.Id);
        if (input.Action == "Verify")
        {
            member.PhoneVerified = true; member.DocumentCheckDecision = "accept"; member.DocumentCheckedUtc = DateTime.UtcNow;
            member.DocumentCheckSummary = "Manual admin override: " + input.Reason.Trim();
            if (driver != null) { driver.LicenseVerified = true; driver.BackgroundCheckVerified = true; driver.VerificationStatus = "Approved";
                driver.ReviewNotes = input.Reason.Trim(); driver.ReviewedUtc = DateTime.UtcNow; driver.ReviewedByMemberId = AdminId; }
        }
        else if(input.Action != "ClearFlag") member.IsSuspended = input.Action == "Suspend";
        if (input.Action is "ClearFlag" or "Suspend" or "Reinstate")
        {
            var alerts = await db.ChatModerationAlerts.Where(a => !a.IsResolved && (a.RiderMemberId == member.Id || a.DriverMemberId == member.Id)).ToListAsync();
            foreach (var alert in alerts)
            {
                alert.IsResolved = true; alert.ResolvedByAdminEmail = (await db.Members.FindAsync(AdminId))!.Email;
                alert.ResolutionNotes = input.Action + ": " + input.Reason.Trim(); alert.ResolvedAtUtc = DateTime.UtcNow;
            }
            var affected = alerts.SelectMany(a => new[] { a.RiderMemberId, a.DriverMemberId }).Append(member.Id).Distinct();
            foreach (var affectedId in affected)
            {
                var account = await db.Members.FindAsync(affectedId);
                if (account == null) continue;
                var unresolved = await db.ChatModerationAlerts.Where(a => !a.IsResolved && (a.RiderMemberId == affectedId || a.DriverMemberId == affectedId)).ToListAsync();
                // The tracked resolution above has not been saved yet; evaluate the current entity states.
                var remaining = unresolved.Where(a => !a.IsResolved).OrderByDescending(a => a.CreatedAtUtc).FirstOrDefault();
                account.IsFlagged = remaining != null;
                account.FlagReason = remaining == null ? null : $"Off-platform contact/payment alert #{remaining.Id}; initiated by member #{remaining.SenderMemberId}. Awaiting review.";
                account.FlaggedAtUtc = remaining?.CreatedAtUtc;
            }
        }
        if (member.IsSuspended && driver != null)
        {
            driver.Availability = DriverAvailability.Offline;
            var posted = await db.PostedRides.Where(p => p.DriverProfileId == driver.Id && p.Status != PostedRideStatus.Completed && p.Status != PostedRideStatus.Cancelled).ToListAsync();
            foreach (var ride in posted) await CancelPosted(ride, "Driver account suspended: " + input.Reason.Trim());
        }
        Notice(member.Id, $"Account action: {input.Action}. {input.Reason.Trim()}"); Audit("Member " + input.Action, member.Id.ToString(), input.Reason);
        await db.SaveChangesAsync(); await transaction.CommitAsync();
        TempData["AdminNotice"] = "Member updated. Suspended sessions are rejected on their next request.";
        return RedirectToAction(nameof(Members));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelRide(AdminCancelInput input)
    {
        if (!ModelState.IsValid) return BadRequest("Provide a cancellation reason.");
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (input.IsPosted)
        {
            var posted = await db.PostedRides.SingleOrDefaultAsync(p => p.Id == input.Id);
            if (posted == null) return NotFound();
            if (posted.Status == PostedRideStatus.Completed) return Conflict("Completed rides cannot be cancelled.");
            if (posted.Status != PostedRideStatus.Cancelled) await CancelPosted(posted, input.Reason.Trim());
        }
        else
        {
            var booking = await db.RideBookings.SingleOrDefaultAsync(r => r.Id == input.Id);
            if (booking == null) return NotFound();
            if (booking.Status == RideStatus.Completed) return Conflict("Completed bookings cannot be cancelled.");
            if (booking.Status != RideStatus.Cancelled)
            {
                if (booking.PostedRideId is Guid postedId && await db.PostedRides.FindAsync(postedId) is { } posted) posted.AvailableSeats += booking.Passengers;
                CancelBooking(booking, input.Reason.Trim());
                if (booking.DriverProfileId is int driverId && await db.DriverProfiles.FindAsync(driverId) is { } driver)
                { Notice(driver.MemberId, "A booking was cancelled by Operations. " + input.Reason.Trim());
                    if (booking.PostedRideId == null) driver.Availability = DriverAvailability.Available; }
            }
        }
        Audit("Cancel " + (input.IsPosted ? "posted ride" : "booking"), input.Id.ToString(), input.Reason);
        await db.SaveChangesAsync(); await transaction.CommitAsync();
        TempData["AdminNotice"] = "Ride cancelled. In-app notices were saved for affected members; no SMS or email was sent.";
        return RedirectToAction(nameof(Rides), new { id = input.Id, isPosted = input.IsPosted });
    }

    [HttpGet]
    public async Task<IActionResult> Licence(int id, bool back = false)
    {
        var driver = await db.DriverProfiles.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id);
        var paths = driver?.LicenseDocumentUrl?.Split('|');
        var path = paths?.ElementAtOrDefault(back ? 1 : 0);
        if (driver?.LicenseDocumentUrl?.TrimStart().StartsWith('{') == true)
        {
            try { using var json = System.Text.Json.JsonDocument.Parse(driver.LicenseDocumentUrl);
                path = json.RootElement.TryGetProperty(back ? "back" : "front", out var item) ? item.GetString() : null; }
            catch (System.Text.Json.JsonException) { return NotFound(); }
        }
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/uploads/licenses/", StringComparison.Ordinal)) return NotFound();
        var root = Path.GetFullPath(Path.Combine(environment.WebRootPath, "uploads", "licenses")) + Path.DirectorySeparatorChar;
        var file = Path.GetFullPath(Path.Combine(environment.WebRootPath, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
        if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(file)) return NotFound();
        var contentType = Path.GetExtension(file).ToLowerInvariant() switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".pdf" => "application/pdf", _ => null };
        return contentType == null ? NotFound() : PhysicalFile(file, contentType);
    }

    private async Task<List<AdminRideRow>> RideRows()
    {
        var posted = await db.PostedRides.AsNoTracking().Include(p => p.Driver).ThenInclude(d => d.Member).Include(p => p.Vehicle).ToListAsync();
        var bookings = await db.RideBookings.AsNoTracking().Include(r => r.Driver).ThenInclude(d => d!.Member).Include(r => r.Driver).ThenInclude(d => d!.Vehicle).ToListAsync();
        var flagged = await db.ChatModerationAlerts.AsNoTracking().Where(a => !a.IsResolved).Select(a => new { a.RideBookingId, a.PostedRideId }).ToListAsync();
        return posted.Select(p => new AdminRideRow(p.Id, true, p.OriginAddress, p.DestinationAddress, p.Driver.Member.FullName, p.Vehicle.Plate,
                p.DepartureTime, p.AvailableSeats, p.EstimatedPricePerSeat, p.Status.ToString(), p.OriginLatitude, p.OriginLongitude, p.DestinationLatitude, p.DestinationLongitude))
            .Concat(bookings.Select(r => new AdminRideRow(r.Id, false, r.PickupAddress ?? "Pickup", r.DestinationAddress ?? "Destination",
                r.Driver?.Member.FullName ?? "Searching", r.Driver?.Vehicle.Plate ?? "", r.ScheduledDepartureUtc ?? r.RequestedUtc,
                r.Passengers, r.Fare, r.Status.ToString(), r.PickupLatitude, r.PickupLongitude, r.DestinationLatitude, r.DestinationLongitude)))
            .Select(r => r with { IsChatFlagged = flagged.Any(a => r.IsPosted ? a.PostedRideId == r.Id : a.RideBookingId == r.Id) })
            .OrderByDescending(r => r.Departure).ToList();
    }
    private async Task<IReadOnlyList<AdminModerationAlertViewModel>> ModerationAlerts()
    {
        var alerts = await db.ChatModerationAlerts.AsNoTracking().OrderByDescending(a => a.CreatedAtUtc).ToListAsync();
        var ids = alerts.SelectMany(a => new[] { a.RiderMemberId, a.DriverMemberId, a.SenderMemberId }).Distinct().ToArray();
        var names = await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.FullName);
        return alerts.Select(a => new AdminModerationAlertViewModel(a, names.GetValueOrDefault(a.RiderMemberId, "Unknown member"),
            names.GetValueOrDefault(a.DriverMemberId, "Unknown member"), names.GetValueOrDefault(a.SenderMemberId, "Unknown member"))).ToArray();
    }
    private async Task CancelPosted(PostedRide posted, string reason)
    {
        posted.Status = PostedRideStatus.Cancelled;
        var bookings = await db.RideBookings.Where(r => r.PostedRideId == posted.Id && r.Status != RideStatus.Completed && r.Status != RideStatus.Cancelled).ToListAsync();
        foreach (var booking in bookings) { posted.AvailableSeats += booking.Passengers; CancelBooking(booking, reason); }
        var driver = await db.DriverProfiles.FindAsync(posted.DriverProfileId);
        if (driver != null) Notice(driver.MemberId, "Your posted ride was cancelled by Operations. " + reason);
    }
    private void CancelBooking(RideBooking booking, string reason)
    {
        booking.Status = RideStatus.Cancelled; booking.CancelledUtc = DateTime.UtcNow; booking.CancellationFee = 0;
        booking.CancellationReason = "Admin: " + reason; booking.AcceptanceDeadlineUtc = null;
        Notice(booking.RiderId, "Your ride was cancelled by Operations. " + reason);
    }
    private void Notice(int id, string message) => db.MemberNotices.Add(new() { MemberId = id, Message = message, CreatedUtc = DateTime.UtcNow });
    private void Audit(string action, string target, string reason) => db.AdminAuditEntries.Add(new() { AdminMemberId = AdminId, Action = action, Target = target, Reason = reason.Trim(), CreatedUtc = DateTime.UtcNow });
}
