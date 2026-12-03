
using System;
using System.Security.Cryptography;
using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace DocuWareAdobeSignIntegration.Services;

public sealed class DocuWareTokenStore
{
    private readonly ApplicationDbContext _db;
    private readonly IDataProtector _protector;
    private readonly ILogger<DocuWareTokenStore> _logger;

    // Keep these limits aligned with the DocuWareUserToken model
    // and the database column configuration.
    private const int MaxUserIdLength = 450;
    private const int MaxPlainTokenLength = 12000;
    private const int MaxEncryptedTokenLength = 16384;

    private static readonly TimeSpan MaxTokenLifetime =
        TimeSpan.FromDays(366);

    public DocuWareTokenStore(
        ApplicationDbContext db,
        IDataProtectionProvider protectionProvider,
        ILogger<DocuWareTokenStore> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));

        ArgumentNullException.ThrowIfNull(protectionProvider);

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));

        // IMPORTANT:
        // Preserve this exact purpose string to maintain compatibility
        // with tokens encrypted by the previous implementation.
        _protector = protectionProvider.CreateProtector(
            "DocuWareAdobeSignIntegration.DocuWareTokens.v1");
    }

    // ======================================================
    // SAVE DOCUWARE OAUTH TOKENS
    // ======================================================

    public async Task SaveAsync(
        string userId,
        string accessToken,
        string refreshToken,
        DateTime expiresUtc,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ValidateUserId(userId);

        ValidateToken(accessToken, nameof(accessToken));

        ValidateToken(refreshToken, nameof(refreshToken));

        var normalizedExpiry = NormalizeAndValidateExpiry(expiresUtc);

        // Protect the values before interacting with the database.
        // This prevents plaintext OAuth tokens from being persisted.
        string encryptedAccessToken;
        string encryptedRefreshToken;

        try
        {
            encryptedAccessToken = _protector.Protect(accessToken);
            encryptedRefreshToken = _protector.Protect(refreshToken);
        }
        catch (CryptographicException)
        {
            _logger.LogError(
                "Data Protection could not encrypt DocuWare OAuth tokens.");

            throw new InvalidOperationException(
                "DocuWare OAuth tokens could not be securely encrypted.");
        }

        // Validate the encrypted output against the database column limit.
        ValidateEncryptedToken(encryptedAccessToken);
        ValidateEncryptedToken(encryptedRefreshToken);

        var record = await _db.DocuWareUserTokens
            .SingleOrDefaultAsync(
                x => x.UserId == userId,
                cancellationToken);

        if (record == null)
        {
            record = new DocuWareUserToken
            {
                UserId = userId
            };

            _db.DocuWareUserTokens.Add(record);
        }

        record.EncryptedAccessToken = encryptedAccessToken;
        record.EncryptedRefreshToken = encryptedRefreshToken;
        record.AccessTokenExpiresUtc = normalizedExpiry;
        record.UpdatedUtc = DateTime.UtcNow;

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // A concurrent first-time save for the same user can cause
            // a unique-key conflict. Do not expose database details.
            _logger.LogError(
                "The DocuWare OAuth token database operation failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            throw new InvalidOperationException(
                "DocuWare OAuth tokens could not be saved. Please retry the operation.",
                ex);
        }

        _logger.LogInformation(
            "DocuWare OAuth tokens were securely stored.");
    }

    // ======================================================
    // RETRIEVE AND DECRYPT DOCUWARE OAUTH TOKENS
    // ======================================================

    public async Task<DocuWareStoredToken?> GetAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ValidateUserId(userId);

        var record = await _db.DocuWareUserTokens
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.UserId == userId,
                cancellationToken);

        if (record == null)
        {
            return null;
        }

        // Reject malformed or unexpectedly large encrypted values
        // before attempting decryption.
        ValidateEncryptedToken(record.EncryptedAccessToken);
        ValidateEncryptedToken(record.EncryptedRefreshToken);

        try
        {
            var accessToken = _protector.Unprotect(
                record.EncryptedAccessToken);

            var refreshToken = _protector.Unprotect(
                record.EncryptedRefreshToken);

            // Validate decrypted values as untrusted persisted data.
            ValidateToken(accessToken, nameof(accessToken));
            ValidateToken(refreshToken, nameof(refreshToken));

            var expiresUtc = DateTime.SpecifyKind(
                record.AccessTokenExpiresUtc,
                DateTimeKind.Utc);

            if (expiresUtc == default)
            {
                throw new InvalidOperationException(
                    "The stored DocuWare token expiration date is invalid.");
            }

            return new DocuWareStoredToken(
                record.UserId,
                accessToken,
                refreshToken,
                expiresUtc);
        }
        catch (CryptographicException ex)
        {
            // Do not log decrypted token values or encrypted payloads.
            _logger.LogError(
                "DocuWare OAuth token decryption failed. The Data Protection key may be unavailable or the stored data may have been modified.");

            throw new InvalidOperationException(
                "The stored DocuWare tokens could not be decrypted. " +
                "Verify that the original ASP.NET Core Data Protection keys are available.",
                ex);
        }
        catch (ArgumentException ex)
        {
            _logger.LogError(
                "Stored DocuWare OAuth token data failed validation.");

            throw new InvalidOperationException(
                "The stored DocuWare token data is invalid.",
                ex);
        }
    }

    // ======================================================
    // DELETE DOCUWARE OAUTH TOKENS
    // ======================================================

    public async Task DeleteAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ValidateUserId(userId);

        var record = await _db.DocuWareUserTokens
            .SingleOrDefaultAsync(
                x => x.UserId == userId,
                cancellationToken);

        if (record == null)
        {
            return;
        }

        _db.DocuWareUserTokens.Remove(record);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(
                "The DocuWare OAuth token deletion failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            throw new InvalidOperationException(
                "The DocuWare OAuth tokens could not be deleted.",
                ex);
        }

        _logger.LogInformation(
            "DocuWare OAuth tokens were deleted.");
    }

    // ======================================================
    // USER ID VALIDATION
    // ======================================================

    private static void ValidateUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId) ||
            userId.Length > MaxUserIdLength ||
            userId.Any(char.IsControl))
        {
            throw new ArgumentException(
                "A valid authenticated user ID is required.",
                nameof(userId));
        }
    }

    // ======================================================
    // TOKEN VALIDATION
    // ======================================================

    private static void ValidateToken(
        string token,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(token) ||
            token.Length > MaxPlainTokenLength ||
            token.Any(char.IsWhiteSpace) ||
            token.Any(char.IsControl))
        {
            throw new ArgumentException(
                "The supplied DocuWare token is invalid.",
                parameterName);
        }
    }

    // ======================================================
    // ENCRYPTED TOKEN VALIDATION
    // ======================================================

    private static void ValidateEncryptedToken(
        string encryptedToken)
    {
        if (string.IsNullOrWhiteSpace(encryptedToken) ||
            encryptedToken.Length > MaxEncryptedTokenLength ||
            encryptedToken.Any(char.IsWhiteSpace) ||
            encryptedToken.Any(char.IsControl))
        {
            throw new ArgumentException(
                "The stored encrypted DocuWare token is invalid.",
                nameof(encryptedToken));
        }
    }

    // ======================================================
    // TOKEN EXPIRATION VALIDATION
    // ======================================================

    private static DateTime NormalizeAndValidateExpiry(
        DateTime expiresUtc)
    {
        if (expiresUtc == default)
        {
            throw new ArgumentException(
                "A valid token expiration date is required.",
                nameof(expiresUtc));
        }

        var normalizedExpiry = expiresUtc.Kind switch
        {
            DateTimeKind.Utc => expiresUtc,

            DateTimeKind.Local => expiresUtc.ToUniversalTime(),

            // The parameter is explicitly named expiresUtc.
            // Treat unspecified values as UTC rather than relying
            // on the server's local timezone.
            DateTimeKind.Unspecified =>
                DateTime.SpecifyKind(
                    expiresUtc,
                    DateTimeKind.Utc),

            _ => throw new ArgumentException(
                "The token expiration date is invalid.",
                nameof(expiresUtc))
        };

        var now = DateTime.UtcNow;

        if (normalizedExpiry <= now)
        {
            throw new ArgumentException(
                "The DocuWare token expiration date must be in the future.",
                nameof(expiresUtc));
        }

        if (normalizedExpiry > now.Add(MaxTokenLifetime))
        {
            throw new ArgumentException(
                "The DocuWare token expiration date exceeds the permitted lifetime.",
                nameof(expiresUtc));
        }

        return normalizedExpiry;
    }
}

// ==========================================================
// DECRYPTED DOCUWARE TOKEN RESULT
// ==========================================================

public sealed record DocuWareStoredToken(
    string UserId,
    string AccessToken,
    string RefreshToken,
    DateTime AccessTokenExpiresUtc);
