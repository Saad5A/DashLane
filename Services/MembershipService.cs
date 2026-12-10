using System.Security.Cryptography;
using DashLane.Data;
using DashLane.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Services;

public class MembershipService : IMembershipService
{
    private static readonly string[] PhotoExtensions = [".jpg", ".jpeg", ".png", ".webp"];
    private static readonly string[] DocumentExtensions = [".jpg", ".jpeg", ".png", ".webp", ".pdf"];
    private readonly DashLaneContext _db;
    private readonly IWebHostEnvironment _environment;
    private readonly PasswordHasher<Member> _hasher = new();

    public MembershipService(DashLaneContext db, IWebHostEnvironment environment)
    {
        _db = db;
        _environment = environment;
    }

    public Task<int> CountAsync() => _db.Members.CountAsync();

    /// <summary>Counts taken directly from the members table for the public landing page.</summary>
    public async Task<(int Members, int PhoneVerified, int DocumentsSubmitted, int Completed)> NetworkStatsAsync()
    {
        var realMembers = _db.Members.Where(member => member.DeletedUtc == null && member.DocumentType != "Demo identity" && member.Email != "demo.rider@dashlane.local");
        var members = await realMembers.CountAsync();
        var phone = await realMembers.CountAsync(m => m.PhoneVerified);
        var documents = await realMembers.CountAsync(m => m.DocumentFileName != null && m.DocumentFileName != "");
        var completed = await realMembers.CountAsync(m =>
            m.OnboardingCompletedUtc != null && m.PhoneVerified && m.ProfileCompletedUtc != null &&
            m.DateOfBirth != null && m.DocumentCheckDecision == "accept" && m.DocumentFileName != null && m.DocumentFileName != "");
        return (members, phone, documents, completed);
    }

    public Task<Member?> FindAsync(int id) => _db.Members.FirstOrDefaultAsync(member => member.Id == id);

    public Task<Member?> FindByEmailAsync(string email)
    {
        var normalized = NormalizeEmail(email);
        return _db.Members.FirstOrDefaultAsync(member => member.Email == normalized);
    }

    public async Task<(Member? Member, string? Error)> RegisterAsync(string fullName, string email, string password)
    {
        fullName = fullName.Trim();
        var normalized = NormalizeEmail(email);
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return (null, Text.T("Enter your full name."));
        }

        if (!IsValidEmail(normalized))
        {
            return (null, Text.T("Enter a valid email address."));
        }

        if (!IsValidPassword(password))
        {
            return (null, Text.T("Use at least 8 characters, one number, and one special character."));
        }

        if (await _db.Members.AnyAsync(member => member.Email == normalized))
        {
            return (null, Text.T("An account with this email already exists."));
        }

        var member = new Member
        {
            Email = normalized,
            FullName = fullName,
            LegalName = fullName,
            CreatedAtUtc = DateTime.UtcNow
        };
        member.PasswordHash = _hasher.HashPassword(member, password);
        _db.Members.Add(member);
        await _db.SaveChangesAsync();
        return (member, null);
    }

    public async Task<Member?> AuthenticateAsync(string email, string password)
    {
        var member = await FindByEmailAsync(email);
        if (member == null || member.IsSuspended || string.IsNullOrEmpty(member.PasswordHash))
        {
            return null;
        }

        var result = _hasher.VerifyHashedPassword(member, member.PasswordHash, password);
        return result == PasswordVerificationResult.Failed ? null : member;
    }

    public async Task<(Member? Member, string? Error)> FindOrCreateGoogleAsync(string subjectId, string email, string fullName)
    {
        subjectId = subjectId.Trim();
        fullName = string.IsNullOrWhiteSpace(fullName) ? "Google member" : fullName.Trim();
        var normalized = NormalizeEmail(email);
        if (string.IsNullOrWhiteSpace(subjectId) || !IsValidEmail(normalized))
        {
            return (null, Text.T("Google did not return a usable account email."));
        }

        var bySubject = await _db.Members.FirstOrDefaultAsync(member => member.GoogleSubjectId == subjectId);
        if (bySubject != null)
        {
            if (!string.Equals(bySubject.Email, normalized, StringComparison.Ordinal))
            {
                bySubject.Email = normalized;
            }

            if (!string.IsNullOrWhiteSpace(fullName) && bySubject.FullName != fullName)
            {
                bySubject.FullName = fullName;
                if (string.IsNullOrWhiteSpace(bySubject.LegalName))
                {
                    bySubject.LegalName = fullName;
                }
            }

            await _db.SaveChangesAsync();
            return (bySubject, null);
        }

        var byEmail = await FindByEmailAsync(normalized);
        if (byEmail != null)
        {
            byEmail.GoogleSubjectId = subjectId;
            if (!string.IsNullOrWhiteSpace(fullName))
            {
                byEmail.FullName = fullName;
                if (string.IsNullOrWhiteSpace(byEmail.LegalName))
                {
                    byEmail.LegalName = fullName;
                }
            }

            await _db.SaveChangesAsync();
            return (byEmail, null);
        }

        var member = new Member
        {
            Email = normalized,
            GoogleSubjectId = subjectId,
            FullName = fullName,
            LegalName = fullName,
            CreatedAtUtc = DateTime.UtcNow
        };
        _db.Members.Add(member);
        await _db.SaveChangesAsync();
        return (member, null);
    }

    public async Task SaveAsync(Member member)
    {
        await _db.SaveChangesAsync();
    }

    public async Task<string> SaveFileAsync(Member member, IFormFile file, string kind)
    {
        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        var allowed = kind == "photo" ? PhotoExtensions : DocumentExtensions;
        if (!allowed.Contains(extension))
        {
            throw new InvalidOperationException(kind == "photo"
                ? Text.T("Use a JPG, PNG, or WebP photo.")
                : Text.T("Use a JPG, PNG, WebP, or PDF document."));
        }

        if (file.Length == 0 || file.Length > 10 * 1024 * 1024)
        {
            throw new InvalidOperationException(Text.T("The file must be under 10 MB."));
        }

        var directory = MemberDirectory(member.Id);
        Directory.CreateDirectory(directory);
        var fileName = kind == "document" ? $"document-{Guid.NewGuid():N}{extension}" : kind + extension;
        var path = Path.Combine(directory, fileName);
        await using var stream = File.Create(path);
        await file.CopyToAsync(stream);
        return fileName;
    }

    public string? MemberFilePath(Member member, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var path = Path.GetFullPath(Path.Combine(MemberDirectory(member.Id), fileName));
        var root = Path.GetFullPath(MemberDirectory(member.Id)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.Ordinal) || !File.Exists(path))
        {
            return null;
        }

        return path;
    }

    public static bool IsValidPassword(string password) =>
        password.Length >= 8 && password.Any(char.IsDigit) && password.Any(character => !char.IsLetterOrDigit(character));

    public static bool IsValidEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Contains(' ') || email.Contains(".."))
        {
            return false;
        }

        try
        {
            var parsed = new System.Net.Mail.MailAddress(email);
            var domain = parsed.Host;
            return string.Equals(parsed.Address, email, StringComparison.OrdinalIgnoreCase) &&
                   domain.Contains('.') &&
                   domain.Split('.').Last().Length >= 2 &&
                   !domain.StartsWith('.') &&
                   !domain.EndsWith('.');
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    public static string Digits(string? value) =>
        new string((value ?? "").Where(char.IsDigit).ToArray());

    public static string? NormalizeCanadianPhone(string? value)
    {
        var digits = Digits(value);
        if (digits.Length == 11 && digits.StartsWith('1'))
        {
            digits = digits[1..];
        }

        return digits.Length == 10 ? "+1" + digits : null;
    }

    public void ClearPhoto(Member member)
    {
        DeleteMemberFile(member, member.PhotoFileName);
        member.PhotoFileName = null;
    }

    public void ClearDocument(Member member)
    {
        DeleteMemberFile(member, member.DocumentFileName);
        member.DocumentFileName = null;
        member.DocumentType = null;
        member.DocumentSubmittedUtc = null;
        ClearDocumentCheck(member);
    }

    public static void ClearDocumentCheck(Member member)
    {
        member.OnboardingCompletedUtc = null;
        member.DocumentCheckDecision = null;
        member.DocumentAutoCheckDecision = null;
        member.DocumentCheckSummary = null;
        member.DocumentCheckId = null;
        member.DocumentCheckedUtc = null;
    }

    public void DeleteMemberFile(Member member, string? fileName)
    {
        var path = MemberFilePath(member, fileName);
        if (path != null && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private string MemberDirectory(int memberId) =>
        Path.Combine(_environment.ContentRootPath, "App_Data", "members", memberId.ToString());
}
