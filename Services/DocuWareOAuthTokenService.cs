
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DocuWareAdobeSignIntegration.Services;

public sealed class DocuWareOAuthTokenService
{
    private const int MaxUserIdLength = 450;
    private const int MaxTokenLength = 16384;
    private const int MaxClientIdLength = 1024;
    private const int MaxClientSecretLength = 4096;
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxExpiresInSeconds = 31536000;
    private const int TokenExpiryBufferMinutes = 5;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim>
        RefreshLocks = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        MaxDepth = 16
    };

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly DocuWareTokenStore _tokenStore;
    private readonly ILogger<DocuWareOAuthTokenService> _logger;

    public DocuWareOAuthTokenService(
        HttpClient httpClient,
        IConfiguration configuration,
        DocuWareTokenStore tokenStore,
        ILogger<DocuWareOAuthTokenService> logger)
    {
        _httpClient = httpClient
            ?? throw new ArgumentNullException(nameof(httpClient));

        _configuration = configuration
            ?? throw new ArgumentNullException(nameof(configuration));

        _tokenStore = tokenStore
            ?? throw new ArgumentNullException(nameof(tokenStore));

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    // ======================================================
    // GET VALID ACCESS TOKEN
    // ======================================================

    public async Task<string> GetValidAccessTokenAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ValidateUserId(userId);

        var stored = await _tokenStore.GetAsync(
            userId,
            cancellationToken);

        if (stored == null)
        {
            throw new InvalidOperationException(
                "No DocuWare OAuth tokens are stored for this employee. " +
                "The employee must sign in to DocuWare again.");
        }

        ValidateStoredTokenRecord(stored, userId);

        if (IsAccessTokenValid(stored))
        {
            return stored.AccessToken;
        }

        // Prevent simultaneous refresh operations for the same user
        // within this application process.
        var refreshLock = RefreshLocks.GetOrAdd(
            userId,
            _ => new SemaphoreSlim(1, 1));

        await refreshLock.WaitAsync(cancellationToken);

        try
        {
            // Reload because another request may have refreshed
            // the token while this request was waiting.
            stored = await _tokenStore.GetAsync(
                userId,
                cancellationToken);

            if (stored == null)
            {
                throw new InvalidOperationException(
                    "The employee's DocuWare token record no longer exists.");
            }

            ValidateStoredTokenRecord(stored, userId);

            if (IsAccessTokenValid(stored))
            {
                return stored.AccessToken;
            }

            return await RefreshAsync(
                stored,
                cancellationToken);
        }
        finally
        {
            refreshLock.Release();
        }
    }

    // ======================================================
    // REFRESH ACCESS TOKEN
    // ======================================================

    private async Task<string> RefreshAsync(
        DocuWareStoredToken stored,
        CancellationToken cancellationToken)
    {
        var tokenUrl = _configuration["DocuWare:TokenUrl"];
        var baseUrl = _configuration["DocuWare:BaseUrl"];
        var clientId = _configuration["DocuWare:ClientId"];
        var clientSecret = _configuration["DocuWare:ClientSecret"];

        if (string.IsNullOrWhiteSpace(tokenUrl))
        {
            throw new InvalidOperationException(
                "DocuWare:TokenUrl is not configured.");
        }

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException(
                "DocuWare:BaseUrl is not configured.");
        }

        ValidateConfigurationValue(
            clientId,
            MaxClientIdLength,
            "DocuWare:ClientId");

        ValidateConfigurationValue(
            clientSecret,
            MaxClientSecretLength,
            "DocuWare:ClientSecret");

        var endpoint = ValidateTokenEndpoint(
            tokenUrl,
            baseUrl);

        ValidateOpaqueToken(
            stored.RefreshToken,
            "The stored DocuWare refresh token is invalid.");

        // ----------------------------------------------
        // OAuth refresh-token request
        // ----------------------------------------------

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = stored.RefreshToken,
            ["client_id"] = clientId!,
            ["client_secret"] = clientSecret!
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            endpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };

        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        // Never include the provider response body in exceptions or logs.
        if (response.StatusCode == HttpStatusCode.Unauthorized ||
            response.StatusCode == HttpStatusCode.BadRequest)
        {
            _logger.LogWarning(
                "DocuWare OAuth refresh was rejected. UserId={UserId}; HTTP={StatusCode}.",
                stored.UserId,
                (int)response.StatusCode);

            throw new InvalidOperationException(
                "DocuWare rejected the refresh token or client credentials. " +
                "The employee may need to sign in again. " +
                "Check the DocuWare App Registration and OAuth configuration.");
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "DocuWare OAuth refresh failed. UserId={UserId}; HTTP={StatusCode}.",
                stored.UserId,
                (int)response.StatusCode);

            throw new HttpRequestException(
                $"DocuWare token refresh failed with HTTP {(int)response.StatusCode}.",
                null,
                response.StatusCode);
        }

        // ----------------------------------------------
        // Validate response content type and size
        // ----------------------------------------------

        var mediaType = response.Content.Headers.ContentType?.MediaType;

        if (string.IsNullOrWhiteSpace(mediaType) ||
            (!mediaType.Equals(
                "application/json",
                StringComparison.OrdinalIgnoreCase) &&
             !mediaType.EndsWith(
                "+json",
                StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "DocuWare returned an unexpected OAuth response content type.");
        }

        var responseBody = await ReadBoundedResponseBodyAsync(
            response,
            cancellationToken);

        // ----------------------------------------------
        // Deserialize OAuth response
        // ----------------------------------------------

        DocuWareRefreshResponse? token;

        try
        {
            token = JsonSerializer.Deserialize<DocuWareRefreshResponse>(
                responseBody,
                JsonOptions);
        }
        catch (JsonException)
        {
            _logger.LogError(
                "DocuWare returned an invalid OAuth JSON response. UserId={UserId}.",
                stored.UserId);

            throw new InvalidOperationException(
                "DocuWare returned an invalid OAuth token response.");
        }

        if (token == null)
        {
            throw new InvalidOperationException(
                "DocuWare returned an empty OAuth token response.");
        }

        ValidateOAuthResponse(token);

        // ----------------------------------------------
        // Refresh token rotation
        // ----------------------------------------------

        // Some OAuth providers rotate refresh tokens.
        // Others omit refresh_token when the existing token remains valid.
        var refreshToken = string.IsNullOrWhiteSpace(token.RefreshToken)
            ? stored.RefreshToken
            : token.RefreshToken;

        ValidateOpaqueToken(
            refreshToken,
            "DocuWare returned an invalid refresh token.");

        // ----------------------------------------------
        // Calculate expiration
        // ----------------------------------------------

        var expiresUtc = DateTime.UtcNow.AddSeconds(
            token.ExpiresIn);

        // ----------------------------------------------
        // Securely save updated tokens
        // ----------------------------------------------

        await _tokenStore.SaveAsync(
            stored.UserId,
            token.AccessToken!,
            refreshToken,
            expiresUtc,
            cancellationToken);

        _logger.LogInformation(
            "Successfully refreshed DocuWare OAuth token. UserId={UserId}.",
            stored.UserId);

        return token.AccessToken!;
    }

    // ======================================================
    // TOKEN ENDPOINT VALIDATION
    // ======================================================

    private static Uri ValidateTokenEndpoint(
        string tokenUrl,
        string baseUrl)
    {
        if (tokenUrl.Length > 2048 ||
            baseUrl.Length > 2048)
        {
            throw new InvalidOperationException(
                "The DocuWare OAuth endpoint configuration is invalid.");
        }

        if (!Uri.TryCreate(
                baseUrl,
                UriKind.Absolute,
                out var baseUri) ||
            baseUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(baseUri.UserInfo) ||
            !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new InvalidOperationException(
                "DocuWare:BaseUrl must be a valid HTTPS server URL.");
        }

        if (!Uri.TryCreate(
                tokenUrl,
                UriKind.Absolute,
                out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Query) ||
            !string.IsNullOrEmpty(endpoint.Fragment))
        {
            throw new InvalidOperationException(
                "DocuWare token endpoint must be a valid HTTPS URL.");
        }

        // The OAuth endpoint must belong to the same DocuWare origin.
        // This prevents a misconfigured endpoint from receiving
        // the application's client secret and refresh token.
        var sameOrigin =
            string.Equals(
                endpoint.IdnHost,
                baseUri.IdnHost,
                StringComparison.OrdinalIgnoreCase) &&
            endpoint.Port == baseUri.Port;

        if (!sameOrigin)
        {
            throw new InvalidOperationException(
                "The DocuWare token endpoint must use the configured DocuWare server.");
        }

        return endpoint;
    }

    // ======================================================
    // VALIDATE STORED TOKEN RECORD
    // ======================================================

    private static void ValidateStoredTokenRecord(
        DocuWareStoredToken stored,
        string requestedUserId)
    {
        if (stored == null)
        {
            throw new InvalidOperationException(
                "The DocuWare token record is invalid.");
        }

        ValidateUserId(stored.UserId);

        if (!string.Equals(
            stored.UserId,
            requestedUserId,
            StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                "The DocuWare token record does not belong to the requested user.");
        }

        ValidateOpaqueToken(
            stored.AccessToken,
            "The stored DocuWare access token is invalid.");

        ValidateOpaqueToken(
            stored.RefreshToken,
            "The stored DocuWare refresh token is invalid.");
    }

    // ======================================================
    // VALIDATE OAUTH RESPONSE
    // ======================================================

    private static void ValidateOAuthResponse(
        DocuWareRefreshResponse token)
    {
        ValidateOpaqueToken(
            token.AccessToken,
            "DocuWare did not return a valid access token.");

        if (!string.Equals(
            token.TokenType,
            "Bearer",
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "DocuWare returned an unsupported OAuth token type.");
        }

        if (token.ExpiresIn <= 0 ||
            token.ExpiresIn > MaxExpiresInSeconds)
        {
            throw new InvalidOperationException(
                "DocuWare returned an invalid OAuth token expiration.");
        }

        if (!string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            ValidateOpaqueToken(
                token.RefreshToken,
                "DocuWare returned an invalid refresh token.");
        }
    }

    // ======================================================
    // TOKEN VALIDITY
    // ======================================================

    private static bool IsAccessTokenValid(
        DocuWareStoredToken stored)
    {
        return stored.AccessTokenExpiresUtc >
               DateTime.UtcNow.AddMinutes(TokenExpiryBufferMinutes);
    }

    // ======================================================
    // INPUT VALIDATION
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

    private static void ValidateConfigurationValue(
        string? value,
        int maximumLength,
        string configurationName)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > maximumLength ||
            value.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                $"{configurationName} is missing or invalid.");
        }
    }

    private static void ValidateOpaqueToken(
        string? value,
        string errorMessage)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > MaxTokenLength ||
            value.Any(char.IsWhiteSpace) ||
            value.Any(char.IsControl))
        {
            throw new InvalidOperationException(errorMessage);
        }
    }

    // ======================================================
    // BOUNDED RESPONSE READER
    // ======================================================

    private static async Task<string> ReadBoundedResponseBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var contentLength = response.Content.Headers.ContentLength;

        if (contentLength.HasValue &&
            contentLength.Value > MaxResponseBytes)
        {
            throw new InvalidOperationException(
                "The DocuWare OAuth response exceeds the permitted size.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(
            cancellationToken);

        using var output = new MemoryStream();

        var buffer = new byte[81920];
        var totalBytes = 0;
        int bytesRead;

        while ((bytesRead = await input.ReadAsync(
            buffer.AsMemory(0, buffer.Length),
            cancellationToken)) > 0)
        {
            totalBytes += bytesRead;

            if (totalBytes > MaxResponseBytes)
            {
                throw new InvalidOperationException(
                    "The DocuWare OAuth response exceeds the permitted size.");
            }

            await output.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        return Encoding.UTF8.GetString(output.ToArray());
    }

    // ======================================================
    // DOCUWARE OAUTH TOKEN RESPONSE
    // ======================================================

    private sealed class DocuWareRefreshResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("token_type")]
        public string? TokenType { get; set; }
    }
}
