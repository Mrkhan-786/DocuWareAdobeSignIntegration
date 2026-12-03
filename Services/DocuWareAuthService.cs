
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Services;

public sealed class DocuWareAuthService
{
    private const int MaximumResponseSizeBytes = 1024 * 1024;
    private const int MaximumConfigurationValueLength = 2048;
    private const int MaximumUsernameLength = 320;
    private const int MaximumPasswordLength = 4096;
    private const int MaximumOrganizationLength = 255;

    private const string LoginEndpoint =
        "DocuWare/Platform/Account/Logon";

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DocuWareAuthService> _logger;

    public DocuWareAuthService(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<DocuWareAuthService> logger)
    {
        _httpClient = httpClient
            ?? throw new ArgumentNullException(nameof(httpClient));

        _configuration = configuration
            ?? throw new ArgumentNullException(nameof(configuration));

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    // ==================================================
    // DOCUWARE LOGIN
    // ==================================================

    public async Task<string> LoginAsync(
        CancellationToken cancellationToken = default)
    {
        var username = GetRequiredConfigurationValue(
            "DocuWare:Username",
            MaximumUsernameLength);

        var password = GetRequiredConfigurationValue(
            "DocuWare:Password",
            MaximumPasswordLength);

        var organization = GetOptionalConfigurationValue(
            "DocuWare:Organization",
            MaximumOrganizationLength);

        var baseUri = GetValidatedBaseUri();

        var loginUri = new Uri(
            baseUri,
            LoginEndpoint);

        using var requestBody = CreateLoginRequest(
            username,
            password,
            organization);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            loginUri)
        {
            Content = requestBody
        };

        request.Headers.Accept.ParseAdd(
            "application/json");

        request.Headers.Accept.ParseAdd(
            "text/plain");

        try
        {
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "DocuWare authentication failed with HTTP status {StatusCode}.",
                    (int)response.StatusCode);

                throw new InvalidOperationException(
                    "DocuWare authentication failed. Check the configured credentials and connection settings.");
            }

            var content = await ReadResponseBodyAsync(
                response,
                cancellationToken);

            _logger.LogInformation(
                "Successfully authenticated with DocuWare.");

            return content;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // Preserve normal cancellation behaviour.
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(
                "DocuWare authentication timed out. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            throw new InvalidOperationException(
                "DocuWare authentication timed out.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                "Unable to connect to DocuWare. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            throw new InvalidOperationException(
                "Unable to connect to DocuWare. Check the configured server address and network connection.");
        }
    }

    // ==================================================
    // LOGIN REQUEST
    // ==================================================

    private static FormUrlEncodedContent CreateLoginRequest(
        string username,
        string password,
        string? organization)
    {
        var formValues = new List<KeyValuePair<string, string>>
        {
            new("UserName", username),
            new("Password", password)
        };

        if (!string.IsNullOrWhiteSpace(organization))
        {
            formValues.Add(
                new KeyValuePair<string, string>(
                    "Organization",
                    organization));
        }

        return new FormUrlEncodedContent(formValues);
    }

    // ==================================================
    // VALIDATE DOCUWARE BASE URL
    // ==================================================

    private Uri GetValidatedBaseUri()
    {
        var configuredUrl = GetRequiredConfigurationValue(
            "DocuWare:BaseUrl",
            MaximumConfigurationValueLength);

        if (!Uri.TryCreate(
            configuredUrl,
            UriKind.Absolute,
            out var uri))
        {
            throw new InvalidOperationException(
                "The configured DocuWare server address is invalid.");
        }

        if (!string.Equals(
            uri.Scheme,
            Uri.UriSchemeHttps,
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The DocuWare server must use HTTPS.");
        }

        if (string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath != "/")
        {
            throw new InvalidOperationException(
                "The configured DocuWare server address contains unsupported URL components.");
        }

        // The base URL must be the server origin, for example:
        // https://company.docuware.cloud/
        //
        // Do not include /DocuWare/Platform/Account/Logon here.

        return new Uri(
            uri.GetLeftPart(UriPartial.Authority) + "/",
            UriKind.Absolute);
    }

    // ==================================================
    // CONFIGURATION VALIDATION
    // ==================================================

    private string GetRequiredConfigurationValue(
        string key,
        int maximumLength)
    {
        var value = _configuration[key];

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"Required DocuWare configuration is missing: {key}.");
        }

        value = value.Trim();

        if (value.Length > maximumLength ||
            ContainsControlCharacters(value))
        {
            throw new InvalidOperationException(
                $"The configured DocuWare value for {key} is invalid.");
        }

        return value;
    }

    private string? GetOptionalConfigurationValue(
        string key,
        int maximumLength)
    {
        var value = _configuration[key];

        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();

        if (value.Length > maximumLength ||
            ContainsControlCharacters(value))
        {
            throw new InvalidOperationException(
                $"The configured DocuWare value for {key} is invalid.");
        }

        return value;
    }

    private static bool ContainsControlCharacters(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }

        return false;
    }

    // ==================================================
    // BOUNDED RESPONSE READING
    // ==================================================

    private static async Task<string> ReadResponseBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var contentLength = response.Content.Headers.ContentLength;

        if (contentLength.HasValue &&
            contentLength.Value > MaximumResponseSizeBytes)
        {
            throw new InvalidOperationException(
                "The DocuWare authentication response exceeded the permitted size.");
        }

        await using var responseStream =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

        using var memoryStream = new MemoryStream();

        var buffer = new byte[81920];
        var totalBytes = 0;
        int bytesRead;

        while ((bytesRead = await responseStream.ReadAsync(
            buffer.AsMemory(0, buffer.Length),
            cancellationToken)) > 0)
        {
            totalBytes += bytesRead;

            if (totalBytes > MaximumResponseSizeBytes)
            {
                throw new InvalidOperationException(
                    "The DocuWare authentication response exceeded the permitted size.");
            }

            await memoryStream.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        return Encoding.UTF8.GetString(
            memoryStream.ToArray());
    }
}
