
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using DocuWareAdobeSignIntegration.Models;

using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Services;

public class AdobeAuthService
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AdobeAuthService> _logger;

    private const int MaximumOAuthStateLength = 2048;
    private const int MaximumAuthorizationCodeLength = 4096;
    private const int MaximumTokenResponseSizeBytes = 65536;
    private const int MaximumTokenLength = 16384;

    private const string DefaultScopes =
        "user_login:account " +
        "agreement_read:account " +
        "agreement_write:account " +
        "agreement_send:account " +
        "webhook_write " +
        "offline_access";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 16
    };

    public AdobeAuthService(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<AdobeAuthService> logger)
    {
        _httpClient =
            httpClient
            ?? throw new ArgumentNullException(nameof(httpClient));

        _configuration =
            configuration
            ?? throw new ArgumentNullException(nameof(configuration));

        _logger =
            logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    // ======================================================
    // 1. BUILD ADOBE SIGN AUTHORIZATION URL
    // ======================================================

    public string BuildAuthorizationUrl(string state)
    {
        if (string.IsNullOrWhiteSpace(state) ||
            state.Length > MaximumOAuthStateLength ||
            state.Any(char.IsControl))
        {
            throw new ArgumentException(
                "A valid OAuth state value is required.",
                nameof(state));
        }

        var authorizationUrl =
            GetRequiredSetting("AdobeSign:AuthorizationUrl");

        var clientId =
            GetRequiredSetting("AdobeSign:ClientId");

        var redirectUri =
            GetRequiredSetting("AdobeSign:RedirectUri");

        var authorizationEndpoint =
            ValidateAdobeEndpoint(
                authorizationUrl,
                "Adobe Sign authorization URL",
                expectedHostPrefix: "secure.");

        ValidateHttpsUri(
            redirectUri,
            "Adobe Sign Redirect URI");

        if (clientId.Length > 512 ||
            clientId.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "Adobe Sign Client ID is invalid.");
        }

        var scope = GetConfiguredScopes();

        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = scope,
            ["state"] = state
        };

        _logger.LogInformation(
            "Building Adobe Sign authorization URL. Authorization host: {AuthorizationHost}. Webhook permission requested: {WebhookPermission}. Offline access requested: {OfflineAccessPermission}.",
            authorizationEndpoint.Host,
            HasScope(scope, "webhook_write"),
            HasScope(scope, "offline_access"));

        return QueryHelpers.AddQueryString(
            authorizationEndpoint.AbsoluteUri,
            query);
    }

    // ======================================================
    // 2. EXCHANGE AUTHORIZATION CODE FOR ACCESS TOKEN
    // ======================================================

    public async Task<AdobeTokenResponse> ExchangeCodeForTokenAsync(
        string code,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code) ||
            code.Length > MaximumAuthorizationCodeLength ||
            code.Any(char.IsControl))
        {
            throw new ArgumentException(
                "A valid Adobe authorization code is required.",
                nameof(code));
        }

        var tokenUrl =
            GetRequiredSetting("AdobeSign:TokenUrl");

        var tokenEndpoint =
            ValidateAdobeEndpoint(
                tokenUrl,
                "Adobe Sign token URL",
                expectedHostPrefix: "secure.");

        var clientId =
            GetRequiredSetting("AdobeSign:ClientId");

        var clientSecret =
            GetRequiredSetting("AdobeSign:ClientSecret");

        var redirectUri =
            GetRequiredSetting("AdobeSign:RedirectUri");

        ValidateClientCredentials(clientId, clientSecret);

        ValidateHttpsUri(
            redirectUri,
            "Adobe Sign Redirect URI");

        var values = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["redirect_uri"] = redirectUri
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(values)
        };

        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Adobe Sign authorization-code exchange failed. HTTP status: {StatusCode}.",
                (int)response.StatusCode);

            throw new HttpRequestException(
                $"Adobe Sign token exchange failed. HTTP {(int)response.StatusCode}.");
        }

        var responseBody = await ReadLimitedResponseAsync(
            response,
            cancellationToken);

        var token = DeserializeToken(responseBody);

        ValidateTokenResponse(token);

        if (string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            _logger.LogError(
                "Adobe Sign authorization succeeded, but no refresh token was returned. Verify offline_access configuration.");

            throw new InvalidOperationException(
                "Adobe Sign did not return a refresh token. Check the offline_access permission in your Adobe OAuth application.");
        }

        if (!string.IsNullOrWhiteSpace(token.ApiAccessPoint))
        {
            token.ApiAccessPoint =
                ValidateApiAccessPoint(token.ApiAccessPoint);
        }
        else
        {
            token.ApiAccessPoint = await GetBaseUriAsync(
                token.AccessToken,
                cancellationToken);
        }

        _logger.LogInformation(
            "Adobe Sign authorization-code exchange completed successfully.");

        return token;
    }

    // ======================================================
    // 3. GET ADOBE SIGN API ACCESS POINT
    // ======================================================

    public async Task<string> GetBaseUriAsync(
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);

        var configuredBaseUrl =
            GetRequiredSetting("AdobeSign:BaseUrl");

        var validatedBaseUrl =
            ValidateAdobeEndpoint(
                configuredBaseUrl,
                "Adobe Sign Base URL",
                expectedHostPrefix: "secure.");

        var baseUrisUrl =
            $"{validatedBaseUrl.GetLeftPart(UriPartial.Authority)}/api/rest/v6/baseUris";

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            baseUrisUrl);

        request.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                accessToken);

        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Adobe Sign API access point lookup failed. HTTP status: {StatusCode}.",
                (int)response.StatusCode);

            throw new HttpRequestException(
                $"Adobe Sign base URI lookup failed. HTTP {(int)response.StatusCode}.");
        }

        var responseBody = await ReadLimitedResponseAsync(
            response,
            cancellationToken);

        using var json = JsonDocument.Parse(
            responseBody,
            new JsonDocumentOptions
            {
                MaxDepth = 16
            });

        if (!json.RootElement.TryGetProperty(
                "apiAccessPoint",
                out var apiAccessPointElement) ||
            apiAccessPointElement.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException(
                "Adobe Sign did not return a valid API access point.");
        }

        var apiAccessPoint =
            apiAccessPointElement.GetString();

        if (string.IsNullOrWhiteSpace(apiAccessPoint))
        {
            throw new InvalidOperationException(
                "Adobe Sign returned an empty API access point.");
        }

        return ValidateApiAccessPoint(apiAccessPoint);
    }

    // ======================================================
    // 4. REFRESH EMPLOYEE'S ADOBE SIGN ACCESS TOKEN
    // ======================================================

    public async Task<AdobeTokenResponse> RefreshTokenAsync(
        string refreshToken,
        string apiAccessPoint,
        CancellationToken cancellationToken = default)
    {
        ValidateRefreshToken(refreshToken);

        var validatedApiAccessPoint =
            ValidateApiAccessPoint(apiAccessPoint);

        var clientId =
            GetRequiredSetting("AdobeSign:ClientId");

        var clientSecret =
            GetRequiredSetting("AdobeSign:ClientSecret");

        ValidateClientCredentials(clientId, clientSecret);

        var refreshUrl =
            $"{validatedApiAccessPoint}/oauth/v2/refresh";

        var values = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            refreshUrl)
        {
            Content = new FormUrlEncodedContent(values)
        };

        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Adobe Sign token refresh failed. HTTP status: {StatusCode}.",
                (int)response.StatusCode);

            throw new HttpRequestException(
                $"Adobe Sign token refresh failed. HTTP {(int)response.StatusCode}.");
        }

        var responseBody = await ReadLimitedResponseAsync(
            response,
            cancellationToken);

        var token = DeserializeToken(responseBody);

        ValidateTokenResponse(token);

        // Adobe may not return a new refresh token.
        // Retain the existing employee refresh token.
        if (string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            token.RefreshToken = refreshToken;
        }

        // Retain the validated API access point belonging
        // to this employee.
        token.ApiAccessPoint = validatedApiAccessPoint;

        _logger.LogInformation(
            "Adobe Sign access token refreshed successfully.");

        return token;
    }

    // ======================================================
    // 5. CONFIGURED OAUTH SCOPES
    // ======================================================

    private string GetConfiguredScopes()
    {
        var configuredScope =
            _configuration["AdobeSign:Scope"];

        var scopes = string.IsNullOrWhiteSpace(configuredScope)
            ? DefaultScopes.Split(
                    ' ',
                    StringSplitOptions.RemoveEmptyEntries)
                .ToList()
            : configuredScope.Split(
                    ' ',
                    StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal)
                .ToList();

        foreach (var scope in scopes)
        {
            if (scope.Length > 128 ||
                scope.Any(c =>
                    char.IsControl(c) ||
                    char.IsWhiteSpace(c)))
            {
                throw new InvalidOperationException(
                    "Adobe Sign OAuth scope configuration contains an invalid value.");
            }
        }

        // Required for Acrobat Sign webhook registration.
        if (!scopes.Contains(
                "webhook_write",
                StringComparer.Ordinal))
        {
            scopes.Add("webhook_write");
        }

        // Required to request a refresh token.
        if (!scopes.Contains(
                "offline_access",
                StringComparer.Ordinal))
        {
            scopes.Add("offline_access");
        }

        return string.Join(" ", scopes);
    }

    private static bool HasScope(
        string scopes,
        string requiredScope)
    {
        return scopes.Split(
                ' ',
                StringSplitOptions.RemoveEmptyEntries)
            .Contains(
                requiredScope,
                StringComparer.Ordinal);
    }

    // ======================================================
    // 6. DESERIALIZE ADOBE TOKEN RESPONSE
    // ======================================================

    private static AdobeTokenResponse DeserializeToken(
        string responseBody)
    {
        try
        {
            var token =
                JsonSerializer.Deserialize<AdobeTokenResponse>(
                    responseBody,
                    JsonOptions);

            return token ?? throw new InvalidOperationException(
                "Adobe Sign returned an empty token response.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                "Adobe Sign returned an invalid token response.");
        }
    }

    // ======================================================
    // 7. VALIDATE TOKEN RESPONSE
    // ======================================================

    private static void ValidateTokenResponse(
        AdobeTokenResponse token)
    {
        if (string.IsNullOrWhiteSpace(token.AccessToken) ||
            token.AccessToken.Length > MaximumTokenLength ||
            token.AccessToken.Any(char.IsControl) ||
            token.AccessToken.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException(
                "Adobe Sign returned an invalid access token.");
        }

        if (!string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            ValidateRefreshToken(token.RefreshToken);
        }

        if (!string.IsNullOrWhiteSpace(token.TokenType) &&
            !string.Equals(
                token.TokenType,
                "Bearer",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Adobe Sign returned an unsupported token type.");
        }

        if (token.ExpiresIn <= 0)
        {
            throw new InvalidOperationException(
                "Adobe Sign returned an invalid token expiration value.");
        }
    }

    // ======================================================
    // 8. ACCESS TOKEN VALIDATION
    // ======================================================

    private static void ValidateAccessToken(string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) ||
            accessToken.Length > MaximumTokenLength ||
            accessToken.Any(char.IsControl) ||
            accessToken.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException(
                "A valid Adobe access token is required.",
                nameof(accessToken));
        }
    }

    // ======================================================
    // 9. REFRESH TOKEN VALIDATION
    // ======================================================

    private static void ValidateRefreshToken(string? refreshToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken) ||
            refreshToken.Length > MaximumTokenLength ||
            refreshToken.Any(char.IsControl) ||
            refreshToken.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException(
                "A valid Adobe refresh token is required.",
                nameof(refreshToken));
        }
    }

    // ======================================================
    // 10. CLIENT CREDENTIAL VALIDATION
    // ======================================================

    private static void ValidateClientCredentials(
        string clientId,
        string clientSecret)
    {
        if (string.IsNullOrWhiteSpace(clientId) ||
            clientId.Length > 512 ||
            clientId.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "Adobe Sign Client ID is invalid.");
        }

        if (string.IsNullOrWhiteSpace(clientSecret) ||
            clientSecret.Length > 2048 ||
            clientSecret.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "Adobe Sign Client Secret is invalid.");
        }
    }

    // ======================================================
    // 11. VALIDATE ADOBE API ACCESS POINT
    // ======================================================

    private static string ValidateApiAccessPoint(string value)
    {
        var uri = ValidateAdobeEndpoint(
            value,
            "Adobe Sign API access point",
            expectedHostPrefix: "api.");

        return uri.GetLeftPart(UriPartial.Authority)
            .TrimEnd('/');
    }

    // ======================================================
    // 12. VALIDATE ADOBE ENDPOINT
    // ======================================================

    private static Uri ValidateAdobeEndpoint(
        string value,
        string settingName,
        string expectedHostPrefix)
    {
        if (!Uri.TryCreate(
                value,
                UriKind.Absolute,
                out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !uri.IsDefaultPort)
        {
            throw new InvalidOperationException(
                $"{settingName} must be a valid HTTPS Adobe endpoint.");
        }

        var host = uri.Host;

        if (!host.StartsWith(
                expectedHostPrefix,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{settingName} does not use an approved Adobe Sign host.");
        }

        if (!IsTrustedAdobeHost(host))
        {
            throw new InvalidOperationException(
                $"{settingName} does not use a trusted Adobe Sign domain.");
        }

        return uri;
    }

    // ======================================================
    // 13. TRUSTED ADOBE SIGN HOST VALIDATION
    // ======================================================

    private static bool IsTrustedAdobeHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        // Adobe Sign has used both adobesign.com and
        // echosign.com regional domains.
        //
        // The leading dot prevents accepting lookalike
        // domains such as:
        // api.na1.adobesign.com.attacker.example

        var trustedSuffixes = new[]
        {
            ".adobesign.com",
            ".echosign.com"
        };

        foreach (var suffix in trustedSuffixes)
        {
            if (!host.EndsWith(
                    suffix,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var prefix = host[..^suffix.Length];

            if (string.IsNullOrWhiteSpace(prefix) ||
                prefix.Contains('.') == false)
            {
                continue;
            }

            if (prefix.Any(c =>
                    !char.IsLetterOrDigit(c) && c != '.' && c != '-'))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    // ======================================================
    // 14. VALIDATE HTTPS CONFIGURATION VALUES
    // ======================================================

    private static void ValidateHttpsUri(
        string value,
        string settingName)
    {
        if (!Uri.TryCreate(
                value,
                UriKind.Absolute,
                out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.IsDefaultPort)
        {
            throw new InvalidOperationException(
                $"{settingName} must be a valid HTTPS URL.");
        }
    }

    // ======================================================
    // 15. LIMITED ADOBE RESPONSE READER
    // ======================================================

    private static async Task<string> ReadLimitedResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var contentLength =
            response.Content.Headers.ContentLength;

        if (contentLength.HasValue &&
            contentLength.Value > MaximumTokenResponseSizeBytes)
        {
            throw new InvalidOperationException(
                "Adobe Sign returned a response that exceeds the permitted size.");
        }

        await using var responseStream =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

        using var memoryStream = new System.IO.MemoryStream();

        var buffer = new byte[81920];

        var totalBytesRead = 0;

        while (true)
        {
            var bytesRead = await responseStream.ReadAsync(
                buffer.AsMemory(0, buffer.Length),
                cancellationToken);

            if (bytesRead == 0)
            {
                break;
            }

            totalBytesRead += bytesRead;

            if (totalBytesRead > MaximumTokenResponseSizeBytes)
            {
                throw new InvalidOperationException(
                    "Adobe Sign returned a response that exceeds the permitted size.");
            }

            await memoryStream.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        return System.Text.Encoding.UTF8.GetString(
            memoryStream.ToArray());
    }

    // ======================================================
    // 16. REQUIRED CONFIGURATION HELPER
    // ======================================================

    private string GetRequiredSetting(string key)
    {
        var value = _configuration[key];

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"Missing or empty configuration: {key}");
        }

        return value.Trim();
    }
}
