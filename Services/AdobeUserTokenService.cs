
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace DocuWareAdobeSignIntegration.Services;

public sealed class AdobeUserTokenService
{
    private const int MaxUserIdLength = 450;
    private static readonly TimeSpan TokenRefreshBuffer =
        TimeSpan.FromMinutes(5);

    private readonly AdobeTokenStore _store;
    private readonly AdobeAuthService _authService;
    private readonly ILogger<AdobeUserTokenService> _logger;

    // These locks coordinate requests within this application process.
    // Entries are removed when no request is using or waiting for them.
    private static readonly ConcurrentDictionary<string, RefreshLockEntry>
        RefreshLocks = new(StringComparer.Ordinal);

    public AdobeUserTokenService(
        AdobeTokenStore store,
        AdobeAuthService authService,
        ILogger<AdobeUserTokenService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // ======================================================
    // Get Valid Adobe Sign Access Token
    // ======================================================

    public async Task<AdobeStoredToken> GetValidTokenAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ValidateUserId(userId);

        var token = await _store.GetAsync(
            userId,
            cancellationToken);

        if (token == null)
        {
            throw new InvalidOperationException(
                "You have not connected your Adobe Sign account. " +
                "Please connect Adobe Sign first.");
        }

        if (IsTokenValid(token))
        {
            return token;
        }

        // ==================================================
        // Acquire Per-User Refresh Lock
        // ==================================================

        var lockEntry = AcquireRefreshLock(userId);
        var lockAcquired = false;

        try
        {
            await lockEntry.Semaphore.WaitAsync(cancellationToken);
            lockAcquired = true;

            // Another request may have refreshed the token while
            // this request was waiting for the lock.
            token = await _store.GetAsync(
                userId,
                cancellationToken);

            if (token == null)
            {
                throw new InvalidOperationException(
                    "The Adobe Sign connection could not be retrieved.");
            }

            if (IsTokenValid(token))
            {
                return token;
            }

            // ==================================================
            // Refresh Adobe Sign Access Token
            // ==================================================

            _logger.LogInformation(
                "Refreshing an Adobe Sign access token.");

            var refreshed = await _authService.RefreshTokenAsync(
                token.RefreshToken,
                token.ApiAccessPoint,
                cancellationToken);

            if (refreshed == null ||
                string.IsNullOrWhiteSpace(refreshed.AccessToken))
            {
                throw new InvalidOperationException(
                    "Adobe Sign returned an invalid refreshed access token.");
            }

            // ==================================================
            // Save Refreshed Tokens
            // ==================================================

            await _store.SaveAsync(
                userId,
                refreshed,
                token.ApiAccessPoint,
                cancellationToken);

            // ==================================================
            // Retrieve Updated Stored Token
            // ==================================================

            token = await _store.GetAsync(
                userId,
                cancellationToken);

            if (token == null)
            {
                throw new InvalidOperationException(
                    "Unable to retrieve the refreshed Adobe Sign connection.");
            }

            if (!IsTokenValid(token))
            {
                throw new InvalidOperationException(
                    "Adobe Sign returned a token that is not valid for use.");
            }

            _logger.LogInformation(
                "Adobe Sign access token refreshed successfully.");

            return token;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Do not log exception details here. Authentication
            // exceptions can contain provider response data.
            _logger.LogError(
                "Adobe Sign token refresh failed.");

            throw;
        }
        finally
        {
            if (lockAcquired)
            {
                lockEntry.Semaphore.Release();
            }

            ReleaseRefreshLock(userId, lockEntry);
        }
    }

    // ======================================================
    // Token Validation
    // ======================================================

    private static bool IsTokenValid(AdobeStoredToken token)
    {
        return token.AccessTokenExpiresUtc >
               DateTime.UtcNow.Add(TokenRefreshBuffer);
    }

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

    // ======================================================
    // Refresh Lock Management
    // ======================================================

    private static RefreshLockEntry AcquireRefreshLock(string userId)
    {
        while (true)
        {
            var entry = RefreshLocks.GetOrAdd(
                userId,
                static _ => new RefreshLockEntry());

            // Register this request as a user of the entry.
            Interlocked.Increment(ref entry.ReferenceCount);

            // Confirm that the entry is still the current dictionary
            // entry. It may have been removed just before incrementing.
            if (RefreshLocks.TryGetValue(userId, out var current) &&
                ReferenceEquals(entry, current))
            {
                return entry;
            }

            ReleaseRefreshLock(userId, entry);
        }
    }

    private static void ReleaseRefreshLock(
        string userId,
        RefreshLockEntry entry)
    {
        var remaining = Interlocked.Decrement(
            ref entry.ReferenceCount);

        if (remaining < 0)
        {
            throw new InvalidOperationException(
                "Adobe Sign refresh lock reference count became invalid.");
        }

        if (remaining == 0)
        {
            // Remove only if this exact entry is still registered.
            // This avoids removing a newer lock created for the same user.
            var collection =
                (ICollection<KeyValuePair<string, RefreshLockEntry>>)
                RefreshLocks;

            collection.Remove(
                new KeyValuePair<string, RefreshLockEntry>(
                    userId,
                    entry));
        }
    }

    private sealed class RefreshLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int ReferenceCount;
    }
}
