using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using DashLane.Data;
using DashLane.Models;
using DashLane.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Controllers;

[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AccountController(DashLaneContext db, MembershipService membership, AccountMail mail,
    IDataProtectionProvider protection, IConfiguration configuration, IWebHostEnvironment environment,
    ILogger<AccountController> logger) : Controller
{
    private readonly ITimeLimitedDataProtector resetTokens =
        protection.CreateProtector("DashLane.Account.PasswordReset.v1").ToTimeLimitedDataProtector();

    [HttpGet]
    public IActionResult ForgotPassword() => View();

    [HttpPost]
    [EnableRateLimiting("password-reset")]
    public async Task<IActionResult> ForgotPassword(string? email, CancellationToken ct)
    {
        var member = email is { Length: <= 256 } && MembershipService.IsValidEmail(email)
            ? await membership.FindByEmailAsync(email) : null;
        if (member?.PasswordHash != null && mail.IsConfigured &&
            Uri.TryCreate(configuration["Site:PublicUrl"], UriKind.Absolute, out var origin) &&
            origin.Scheme == Uri.UriSchemeHttps)
        {
            var token = resetTokens.Protect(JsonSerializer.Serialize(new ResetTicket(member.Id, member.PasswordHash)),
                TimeSpan.FromMinutes(30));
            var link = new Uri(origin, Url.Action(nameof(ResetPassword), new { token })!);
            try
            {
                await mail.SendAsync(member.Email, "Reset your DashLane password",
                    $"Use this link within 30 minutes to choose a new password: {link}", ct);
            }
            catch (System.Net.Mail.SmtpException)
            {
                logger.LogWarning("Password reset email delivery failed for member {MemberId}", member.Id);
            }
        }

        ViewData["Sent"] = true;
        return View();
    }

    [HttpGet]
    public IActionResult ResetPassword(string? token)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return View(model: token ?? "");
    }

    [HttpPost]
    [EnableRateLimiting("password-reset")]
    public async Task<IActionResult> ResetPassword(string? token, string? password, CancellationToken ct)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        ResetTicket? ticket = null;
        if (token is { Length: > 0 and < 4096 })
        {
            try { ticket = JsonSerializer.Deserialize<ResetTicket>(resetTokens.Unprotect(token)); }
            catch (CryptographicException) { }
            catch (JsonException) { }
        }
        if (ticket == null)
            ViewData["Error"] = "This reset link is invalid or expired. Request a new link.";
        else if (password == null || !MembershipService.IsValidPassword(password) || password.Length > 256)
            ViewData["Error"] = "Use a password with at least eight characters, including a number and a symbol.";
        else
        {
            var member = await db.Members.AsNoTracking().SingleOrDefaultAsync(row => row.Id == ticket.MemberId, ct);
            if (member != null)
            {
                var hash = new PasswordHasher<Member>().HashPassword(member, password);
                var updated = await db.Members.Where(row => row.Id == ticket.MemberId && row.PasswordHash == ticket.PasswordHash)
                    .ExecuteUpdateAsync(rows => rows.SetProperty(row => row.PasswordHash, hash)
                        .SetProperty(row => row.SessionVersion, member.SessionVersion + 1), ct);
                if (updated == 1)
                {
                    await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return RedirectToAction("SignIn", "Home");
                }
            }
            ViewData["Error"] = "This reset link has already been used or is no longer valid.";
        }
        return View(model: token ?? "");
    }

    [Authorize]
    [HttpPost]
    public async Task<IActionResult> EmergencyContact(string? email, CancellationToken ct)
    {
        email = email?.Trim();
        if (!string.IsNullOrEmpty(email) && (email.Length > 256 || !MembershipService.IsValidEmail(email)))
        {
            TempData["EmergencyContactNotice"] = "Enter a valid emergency contact email address.";
            return RedirectToAction("Profile", "Home");
        }
        var id = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var address = string.IsNullOrEmpty(email) ? null : email;
        await db.Members.Where(member => member.Id == id && member.DeletedUtc == null)
            .ExecuteUpdateAsync(rows => rows.SetProperty(member => member.EmergencyContactEmail, address), ct);
        TempData["EmergencyContactNotice"] = address == null ? "Emergency contact removed." : "Emergency contact saved.";
        return RedirectToAction("Profile", "Home");
    }

    [Authorize]
    [HttpGet]
    public IActionResult Delete() => View();

    [Authorize]
    [HttpPost]
    public async Task<IActionResult> Delete(string? confirmation, CancellationToken ct)
    {
        if (confirmation != "DELETE")
        {
            ViewData["Error"] = "Type DELETE to confirm.";
            return View();
        }

        var id = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var member = await db.Members.FindAsync([id], ct);
        if (member == null) return Challenge();

        if (await db.RideBookings.AnyAsync(ride => (ride.RiderId == id || ride.Driver!.MemberId == id) &&
            (ride.Status == RideStatus.Requested || ride.Status == RideStatus.Assigned ||
             ride.Status == RideStatus.Arrived || ride.Status == RideStatus.InProgress), ct))
        {
            ViewData["Error"] = "Finish or cancel your active bookings before deleting your account.";
            return View();
        }

        await db.PostedRides.Where(ride => ride.Driver.MemberId == id &&
            (ride.Status == PostedRideStatus.Active || ride.Status == PostedRideStatus.Scheduled))
            .ExecuteUpdateAsync(rows => rows.SetProperty(ride => ride.Status, PostedRideStatus.Cancelled), ct);
        await db.DriverProfiles.Where(driver => driver.MemberId == id)
            .ExecuteUpdateAsync(rows => rows.SetProperty(driver => driver.Availability, DriverAvailability.Offline)
                .SetProperty(driver => driver.LicenseNumber, (string?)null)
                .SetProperty(driver => driver.LicenseExpiry, (DateOnly?)null)
                .SetProperty(driver => driver.LicenseDocumentUrl, (string?)null)
                .SetProperty(driver => driver.LicenseVerified, false)
                .SetProperty(driver => driver.BackgroundCheckVerified, false), ct);
        member.Email = $"deleted-{Guid.NewGuid():N}@example.invalid";
        member.FullName = "Deleted member";
        member.LegalName = null;
        member.PasswordHash = null;
        member.GoogleSubjectId = null;
        member.DateOfBirth = null;
        member.Gender = null;
        member.HomeCity = null;
        member.EmergencyContactEmail = null;
        await db.TripIncidents.Where(report => report.ReporterId == id)
            .ExecuteUpdateAsync(rows => rows.SetProperty(report => report.ContactEmail, (string?)null), ct);
        member.PhoneNumber = null;
        member.PhoneVerified = false;
        member.PhotoFileName = null;
        member.DocumentFileName = null;
        member.DocumentType = null;
        member.DocumentSubmittedUtc = null;
        member.IssuingCountry = null;
        member.ProfileCompletedUtc = null;
        member.Bio = null;
        member.Languages = "";
        member.Preferences = "";
        member.PreferredLanguage = null;
        member.PhoneCodeHash = null;
        member.PhoneCodeExpiresUtc = null;
        member.DeletedUtc = DateTime.UtcNow;
        MembershipService.ClearDocumentCheck(member);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        foreach (var folder in new[] { "members", "licenses" })
        {
            var path = Path.Combine(environment.ContentRootPath, "App_Data", folder, id.ToString());
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (IOException) { logger.LogError("Account file cleanup failed for member {MemberId}", id); }
            catch (UnauthorizedAccessException) { logger.LogError("Account file cleanup failed for member {MemberId}", id); }
        }
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction("Index", "Home");
    }

    private sealed record ResetTicket(int MemberId, string PasswordHash);
}
