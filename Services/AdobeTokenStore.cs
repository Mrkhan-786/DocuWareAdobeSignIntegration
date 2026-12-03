using System.Security.Cryptography;
using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace DocuWareAdobeSignIntegration.Services;

public sealed class AdobeTokenStore
{
    private const int MaxUserIdLength = 450;
    private const int MaxTokenLength = 12_000;
    private const int MaxApiAccessPointLength = 2_048;

    // Prevent unreasonable or overflowing expiry values.
    private const int MaxTokenLifetimeSeconds = 31_536_000;

    private const string DataProtectionPurpose =
        "DocuWareAdobeSignIntegration.AdobeTokens.v1";

    private readonly ApplicationDbContext _db;
    private readonly IDataProtector _protector;
    private readonly ILogger<AdobeTokenStore> _logger;

    public AdobeTokenStore(
        ApplicationDbContext db,
        IDataProtectionProvider protectionProvider,
        ILogger<AdobeTokenStore> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));

        ArgumentNullException.ThrowIfNull(protectionProvider);

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Keep this purpose separate from DocuWare token protection.
        // Do not change it without planning how existing tokens will be migrated.
        _protector = protectionProvider.CreateProtector(DataProtectionPurpose);
    }

    // ======================================================
    // Save Adobe Sign Tokens
    // ======================================================

    public async Task SaveAsync(
        string userId,
        AdobeTokenResponse token,
        string apiAccessPoint,
        CancellationToken cancellationToken = default)
    {
        ValidateUserId(userId);

        ArgumentNullException.ThrowIfNull(token);

        ValidateTokenValue(token.AccessToken, nameof(token.AccessToken));

        var normalizedApiAccessPoint =
            NormalizeApiAccessPoint(apiAccessPoint);

        if (token.ExpiresIn <= 0 ||
            token.ExpiresIn > MaxTokenLifetimeSeconds)
        {
            throw new InvalidOperationException(
                "Adobe Sign returned an invalid token expiration value.");
        }

        var now = DateTime.UtcNow;

        var record = await _db.AdobeUserTokens
            .SingleOrDefaultAsync(
                x => x.UserId == userId,
                cancellationToken);

        // Some refresh-token responses do not include a replacement
        // refresh token. Preserve the previously encrypted value in that case.
        string encryptedRefreshToken;

        if (!string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            ValidateTokenValue(
                token.RefreshToken,
                nameof(token.RefreshToken));

            encryptedRefreshToken =
                _protector.Protect(token.RefreshToken);
        }
        else if (record != null &&
                 !string.IsNullOrWhiteSpace(record.EncryptedRefreshToken))
        {
            encryptedRefreshToken = record.EncryptedRefreshToken;
        }
        else
        {
            throw new InvalidOperationException(
                "Adobe Sign did not provide a refresh token.");
        }

        if (record == null)
        {
            record = new AdobeUserToken
            {
                UserId = userId
            };

            _db.AdobeUserTokens.Add(record);
        }

        try
        {
            record.EncryptedAccessToken =
                _protector.Protect(token.AccessToken);

            record.EncryptedRefreshToken =
                encryptedRefreshToken;

            record.ApiAccessPoint =
                normalizedApiAccessPoint;

            record.AccessTokenExpiresUtc =
                now.AddSeconds(token.ExpiresIn);

            record.UpdatedUtc = now;

            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (CryptographicException)
        {
            _logger.LogError(
                "Adobe Sign token protection failed.");

            throw new InvalidOperationException(
                "Adobe Sign tokens could not be securely stored.");
        }
    }

    // ======================================================
    // Retrieve and Decrypt Adobe Sign Tokens
    // ======================================================

    public async Task<AdobeStoredToken?> GetAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ValidateUserId(userId);

        var record = await _db.AdobeUserTokens
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.UserId == userId,
                cancellationToken);

        if (record == null)
        {
            return null;
        }

        // Validate the stored endpoint before returning it to callers.
        // Callers must never use a stored API URL without this validation.
        var normalizedApiAccessPoint =
            NormalizeApiAccessPoint(record.ApiAccessPoint);

        if (string.IsNullOrWhiteSpace(record.EncryptedAccessToken) ||
            string.IsNullOrWhiteSpace(record.EncryptedRefreshToken))
        {
            _logger.LogError(
                "An Adobe Sign token record is incomplete.");

            throw new InvalidOperationException(
                "The stored Adobe Sign tokens are incomplete. Reconnect the Adobe Sign account.");
        }

        try
        {
            var accessToken =
                _protector.Unprotect(record.EncryptedAccessToken);

            var refreshToken =
                _protector.Unprotect(record.EncryptedRefreshToken);

            ValidateTokenValue(accessToken, nameof(accessToken));
            ValidateTokenValue(refreshToken, nameof(refreshToken));

            return new AdobeStoredToken(
                record.UserId,
                accessToken,
                refreshToken,
                normalizedApiAccessPoint,
                DateTime.SpecifyKind(
                    record.AccessTokenExpiresUtc,
                    DateTimeKind.Utc));
        }
        catch (CryptographicException)
        {
            _logger.LogError(
                "Adobe Sign tokens could not be decrypted. " +
                "The Data Protection keys may have changed or the stored data may be corrupted.");

            throw new InvalidOperationException(
                "The stored Adobe Sign tokens could not be decrypted. " +
                "Check that the ASP.NET Core Data Protection keys have been preserved. Reconnect the Adobe Sign account.");
        }
    }

    // ======================================================
    // Delete Adobe Sign Tokens
    // ======================================================

    public async Task DeleteAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ValidateUserId(userId);

        var record = await _db.AdobeUserTokens
            .SingleOrDefaultAsync(
                x => x.UserId == userId,
                cancellationToken);

        if (record == null)
        {
            return;
        }

        _db.AdobeUserTokens.Remove(record);

        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Adobe Sign token record deleted.");
    }

    // ======================================================
    // Validation
    // ======================================================

    private static void ValidateUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId) ||
            userId.Length > MaxUserIdLength ||
            userId.Any(char.IsControl))
        {
            throw new ArgumentException(
                "A valid user ID is required.",
                nameof(userId));
        }
    }

    private static void ValidateTokenValue(
        string? value,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > MaxTokenLength ||
            value.Any(char.IsControl) ||
            value.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException(
                "The supplied Adobe Sign token is invalid.",
                parameterName);
        }
    }

    private static string NormalizeApiAccessPoint(
        string apiAccessPoint)
    {
        if (string.IsNullOrWhiteSpace(apiAccessPoint) ||
            apiAccessPoint.Length > MaxApiAccessPointLength ||
            !Uri.TryCreate(
                apiAccessPoint.Trim(),
                UriKind.Absolute,
                out var uri))
        {
            throw new InvalidOperationException(
                "The Adobe Sign API access point is invalid.");
        }

        if (!string.Equals(
                uri.Scheme,
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The Adobe Sign API access point must use HTTPS.");
        }

        if (!uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath != "/")
        {
            throw new InvalidOperationException(
                "The Adobe Sign API access point contains unsupported URL components.");
        }

        var host = uri.IdnHost.ToLowerInvariant();

        var isApprovedAdobeHost =
            host.StartsWith("api.", StringComparison.Ordinal) &&
            (host.EndsWith(
                 ".adobesign.com",
                 StringComparison.Ordinal) ||
             host.EndsWith(
                 ".echosign.com",
                 StringComparison.Ordinal));

        if (!isApprovedAdobeHost)
        {
            throw new InvalidOperationException(
                "The configured API access point is not an approved Adobe Sign host.");
        }

        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }
}

// ==========================================================
// Decrypted Adobe Sign Token Result
// ==========================================================

public sealed record AdobeStoredToken(
    string UserId,
    string AccessToken,
    string RefreshToken,
    string ApiAccessPoint,
    DateTime AccessTokenExpiresUtc);