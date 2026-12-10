using System.Security.Claims;
using DashLane.Data;
using DashLane.Models;
using DashLane.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Controllers;

[Authorize(Policy = "Operations")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[AutoValidateAntiforgeryToken]
public sealed class OperationsController(DashLaneContext db, MembershipService membership, DriverService drivers,
    TimeProvider clock, ILogger<OperationsController> logger) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["Identities"] = await IsAdminAsync()
            ? await db.Members.AsNoTracking().Where(member =>
                member.DeletedUtc == null && member.DocumentFileName != null && member.DocumentCheckDecision == null)
                .OrderBy(member => member.DocumentSubmittedUtc).Take(100).ToListAsync(ct)
            : [];
        ViewData["Drivers"] = await db.DriverProfiles.AsNoTracking().Include(driver => driver.Member).Where(driver =>
            driver.LicenseDocumentUrl != null && driver.VerificationReviewedUtc == null)
            .OrderBy(driver => driver.Id).Take(100).ToListAsync(ct);
        ViewData["Incidents"] = await db.TripIncidents.AsNoTracking().Where(incident => incident.ResolvedUtc == null)
            .OrderByDescending(incident => incident.IsSos).ThenBy(incident => incident.CreatedUtc).Take(100).ToListAsync(ct);
        ViewData["FareRates"] = await db.FareRates.AsNoTracking().OrderBy(rate => rate.Tier).ToListAsync(ct);
        ViewData["Promotions"] = await db.Promotions.AsNoTracking().OrderBy(promo => promo.Code).ToListAsync(ct);
        return View();
    }

    private async Task<bool> IsAdminAsync() =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) &&
        await membership.FindAsync(id) is { IsAdmin: true, IsSuspended: false, DeletedUtc: null };

    [HttpGet]
    public async Task<IActionResult> IdentityDocument(int id, CancellationToken ct)
    {
        if (!await IsAdminAsync()) return Forbid();
        var member = await db.Members.FindAsync([id], ct);
        var path = member == null ? null : membership.MemberFilePath(member, member.DocumentFileName);
        if (path == null) return NotFound();
        logger.LogInformation("Operator {OperatorId} accessed a verification document for record {RecordId}",
            User.FindFirstValue(ClaimTypes.NameIdentifier), id);
        return PhysicalFile(path, "application/octet-stream", Path.GetFileName(path));
    }

    [HttpGet]
    public async Task<IActionResult> LicenceDocument(int id, string side, CancellationToken ct)
    {
        var driver = await db.DriverProfiles.FindAsync([id], ct);
        var path = driver == null ? null : drivers.LicenseFilePath(driver, side);
        if (path == null) return NotFound();
        logger.LogInformation("Operator {OperatorId} accessed a verification document for record {RecordId}",
            User.FindFirstValue(ClaimTypes.NameIdentifier), id);
        return PhysicalFile(path, "application/octet-stream", Path.GetFileName(path));
    }

    [HttpPost]
    public async Task<IActionResult> ReviewIdentity(int id, string document, bool? approved, CancellationToken ct)
    {
        if (IsSelf(id) || !await IsAdminAsync()) return Forbid();
        if (!ModelState.IsValid || approved is not bool approve) return BadRequest();
        var member = await db.Members.FindAsync([id], ct);
        if (member == null || membership.MemberFilePath(member, member.DocumentFileName) == null) return NotFound();
        var count = await db.Members.Where(member => member.Id == id && member.DeletedUtc == null &&
                member.DocumentFileName == document && member.DocumentCheckDecision == null)
            .ExecuteUpdateAsync(rows => rows
                .SetProperty(member => member.DocumentCheckDecision, approve ? "accept" : "reject")
                .SetProperty(member => member.DocumentCheckedUtc, clock.GetUtcNow().UtcDateTime)
                .SetProperty(member => member.DocumentCheckSummary, approve ? "Approved by staff." : "Staff rejected this document. Upload a replacement."),
                ct);
        if (count == 0) return Conflict();
        logger.LogInformation("Operator {OperatorId} saved a verification decision for record {RecordId}",
            User.FindFirstValue(ClaimTypes.NameIdentifier), id);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> ReviewDriver(int id, string documents, bool licenceApproved, bool backgroundApproved, CancellationToken ct)
    {
        var driver = await db.DriverProfiles.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);
        if (driver == null) return NotFound();
        if (IsSelf(driver.MemberId)) return Forbid();
        var now = clock.GetUtcNow().UtcDateTime;
        if (licenceApproved && (driver.LicenseExpiry is not DateOnly expiry || expiry <= DateOnly.FromDateTime(now) ||
            drivers.LicenseFilePath(driver, "front") == null || drivers.LicenseFilePath(driver, "back") == null))
            return BadRequest("Approval requires both licence files and a current expiry date.");

        var count = await db.DriverProfiles.Where(row => row.Id == id && row.LicenseDocumentUrl != null &&
                row.LicenseDocumentUrl == documents && row.VerificationReviewedUtc == null)
            .ExecuteUpdateAsync(rows => rows.SetProperty(row => row.LicenseVerified, licenceApproved)
                .SetProperty(row => row.BackgroundCheckVerified, backgroundApproved)
                .SetProperty(row => row.VerificationReviewedUtc, now)
                .SetProperty(row => row.VerificationStatus, licenceApproved && backgroundApproved ? "Approved" : "Rejected")
                .SetProperty(row => row.ReviewedUtc, now)
                .SetProperty(row => row.ReviewedByMemberId, int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!)), ct);
        if (count == 0) return Conflict();
        logger.LogInformation("Operator {OperatorId} saved a verification decision for record {RecordId}",
            User.FindFirstValue(ClaimTypes.NameIdentifier), id);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> ResolveIncident(int id, CancellationToken ct)
    {
        var reviewer = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        await db.TripIncidents.Where(incident => incident.Id == id && incident.ResolvedUtc == null)
            .ExecuteUpdateAsync(rows => rows.SetProperty(incident => incident.ResolvedUtc, clock.GetUtcNow().UtcDateTime)
                .SetProperty(incident => incident.ResolvedByMemberId, reviewer), ct);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> SaveFare(VehicleTier tier, decimal baseFee, decimal perKm, decimal perMin,
        decimal minimum, int capacity, CancellationToken ct)
    {
        if (!ModelState.IsValid || baseFee is < 0 or > 500 || perKm is < 0 or > 50 ||
            perMin is < 0 or > 50 || minimum is < 0 or > 500 || capacity is < 1 or > 6)
            return BadRequest("Enter valid fare rates and capacity.");
        var fare = await db.FareRates.FindAsync([tier], ct);
        if (fare == null) return NotFound();
        fare.BaseFee = baseFee;
        fare.PerKm = perKm;
        fare.PerMin = perMin;
        fare.Minimum = minimum;
        fare.Capacity = capacity;
        await db.SaveChangesAsync(ct);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> AddPromotion(string? code, decimal discountAmount, int redemptionLimit,
        DateTime startsUtc, DateTime endsUtc, CancellationToken ct)
    {
        code = code?.Trim().ToUpperInvariant();
        if (!ModelState.IsValid || code is not { Length: >= 3 and <= 24 } ||
            !code.All(letter => char.IsAsciiLetterOrDigit(letter) || letter == '-') ||
            discountAmount is <= 0 or > 500 || redemptionLimit is < 1 or > 100000 || endsUtc <= startsUtc)
            return BadRequest("Enter a valid promotion code, discount, date range and redemption limit.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await db.Promotions.AnyAsync(promo => promo.Code == code, ct)) return Conflict("This code already exists.");
        db.Promotions.Add(new Promotion { Code = code, DiscountAmount = discountAmount, RedemptionLimit = redemptionLimit,
            IsActive = true, StartsUtc = DateTime.SpecifyKind(startsUtc, DateTimeKind.Utc),
            EndsUtc = DateTime.SpecifyKind(endsUtc, DateTimeKind.Utc) });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> DisablePromotion(int id, CancellationToken ct)
    {
        await db.Promotions.Where(promo => promo.Id == id).ExecuteUpdateAsync(rows =>
            rows.SetProperty(promo => promo.IsActive, false), ct);
        return RedirectToAction(nameof(Index));
    }

    private bool IsSelf(int id) => User.FindFirstValue(ClaimTypes.NameIdentifier) == id.ToString();
}
