using System.Security.Cryptography;
using System.Text;
using Alcovia.Domain;
using Alcovia.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Alcovia.Infrastructure.Services;

public sealed record AppUrls(string WebBaseUrl, string ApiBaseUrl);

/// <summary>
/// Secure, expiring, single-student links. Tokens are 32 random bytes (~256 bits). The DB stores a SHA-256
/// hash for lookup and a Data Protection-encrypted copy so reminders can resend the same link.
/// </summary>
public sealed class LinkService(IDataProtectionProvider dataProtection, IClock clock, AppUrls urls)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector("Alcovia.AccessLinks.v1");

    public (AccessLink Link, string RawToken) Create(AppDbContext db, Guid studentId, LinkPurpose purpose, int validDays)
    {
        var raw = NewToken();
        var now = clock.UtcNow;
        var link = new AccessLink
        {
            StudentId = studentId,
            Purpose = purpose,
            TokenHash = Hash(raw),
            ProtectedToken = _protector.Protect(raw),
            CreatedAt = now,
            ExpiresAt = now.AddDays(validDays)
        };
        db.AccessLinks.Add(link);
        return (link, raw);
    }

    public async Task RevokeActiveAsync(AppDbContext db, Guid studentId, LinkPurpose purpose)
    {
        var now = clock.UtcNow;
        var active = await db.AccessLinks
            .Where(l => l.StudentId == studentId && l.Purpose == purpose && l.UsedAt == null && l.RevokedAt == null)
            .ToListAsync();
        foreach (var l in active) l.RevokedAt = now;
    }

    /// <summary>The current link for reminders. Rotates it if it is missing or expires within the hour.</summary>
    public async Task<string> CurrentUrlAsync(AppDbContext db, Guid studentId, LinkPurpose purpose, int validDays)
    {
        var now = clock.UtcNow;
        var link = await db.AccessLinks
            .Where(l => l.StudentId == studentId && l.Purpose == purpose && l.UsedAt == null && l.RevokedAt == null)
            .OrderByDescending(l => l.CreatedAt)
            .FirstOrDefaultAsync();

        if (link is not null && link.ExpiresAt > now.AddHours(1))
            return Url(purpose, _protector.Unprotect(link.ProtectedToken));

        if (link is not null) link.RevokedAt = now;
        var (_, raw) = Create(db, studentId, purpose, validDays);
        return Url(purpose, raw);
    }

    /// <summary>Finds a usable link. Expired, used or revoked links return 410 without revealing whose they were.</summary>
    public async Task<AccessLink> ResolveAsync(AppDbContext db, string rawToken, LinkPurpose purpose)
    {
        if (string.IsNullOrWhiteSpace(rawToken) || rawToken.Length > 100)
            throw new AppException(404, "Link not found");
        var hash = Hash(rawToken);
        var link = await db.AccessLinks.FirstOrDefaultAsync(l => l.TokenHash == hash && l.Purpose == purpose)
                   ?? throw new AppException(404, "Link not found", "This link is not valid. Please use the latest link we sent you.");
        if (link.RevokedAt is not null) throw new AppException(410, "Link replaced", "A newer link was sent. Please use the latest message.");
        if (link.UsedAt is not null) throw new AppException(410, "Already submitted", "This form has already been submitted. Thank you!");
        if (link.ExpiresAt <= clock.UtcNow) throw new AppException(410, "Link expired", "This link has expired. Your counsellor will send you a new one.");
        return link;
    }

    public string Url(LinkPurpose purpose, string raw) => purpose switch
    {
        LinkPurpose.ParentForm => $"{urls.WebBaseUrl.TrimEnd('/')}/onboard/{raw}",
        LinkPurpose.AppDownload => $"{urls.ApiBaseUrl.TrimEnd('/')}/api/v1/app-links/{raw}",
        _ => throw new ArgumentOutOfRangeException(nameof(purpose))
    };

    public string AppDownloadPage(string raw, bool expired = false) =>
        $"{urls.WebBaseUrl.TrimEnd('/')}/app/download/{raw}{(expired ? "?expired=1" : "")}";

    public static string Hash(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
