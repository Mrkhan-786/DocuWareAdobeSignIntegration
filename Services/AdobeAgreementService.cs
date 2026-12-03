
using System;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Services;

public class AdobeAgreementService
{
    private const string DevelopmentDefaultApiAccessPoint =
        "https://api.na3.adobesign.com";

    private const long MaximumPdfSizeBytes =
        50L * 1024L * 1024L;

    private const int MaximumAdobeResponseSizeBytes =
        1024 * 1024;

    private const int MaximumAccessTokenLength = 16384;

    private const int MaximumTransientDocumentIdLength = 256;

    private readonly DocuWareDocumentService _docuWareDocumentService;
    private readonly ApplicationDbContext _dbContext;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AdobeAgreementService> _logger;
    private readonly IConfiguration _configuration;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 16
    };

    public AdobeAgreementService(
        DocuWareDocumentService docuWareDocumentService,
        ApplicationDbContext dbContext,
        HttpClient httpClient,
        ILogger<AdobeAgreementService> logger,
        IConfiguration configuration)
    {
        _docuWareDocumentService =
            docuWareDocumentService
            ?? throw new ArgumentNullException(nameof(docuWareDocumentService));

        _dbContext =
            dbContext
            ?? throw new ArgumentNullException(nameof(dbContext));

        _httpClient =
            httpClient
            ?? throw new ArgumentNullException(nameof(httpClient));

        _logger =
            logger
            ?? throw new ArgumentNullException(nameof(logger));

        _configuration =
            configuration
            ?? throw new ArgumentNullException(nameof(configuration));
    }

    // =====================================================
    // STEP 1: UPLOAD TRANSIENT DOCUMENT
    // DEVELOPMENT COMPATIBILITY OVERLOAD
    // =====================================================

    public Task<string> UploadTransientDocumentAsync(
        string accessToken,
        string filePath)
    {
        return UploadTransientDocumentAsync(
            accessToken,
            DevelopmentDefaultApiAccessPoint,
            filePath,
            CancellationToken.None);
    }

    // =====================================================
    // STEP 1: UPLOAD TRANSIENT DOCUMENT
    // =====================================================

    public async Task<string> UploadTransientDocumentAsync(
        string accessToken,
        string apiAccessPoint,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);

        var baseUri = ValidateApiAccessPoint(apiAccessPoint);

        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException(
                "A PDF file path is required.",
                nameof(filePath));
        }

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException(
                "The PDF file could not be found.");
        }

        var fileInfo = new FileInfo(filePath);

        if (fileInfo.Length <= 0 ||
            fileInfo.Length > MaximumPdfSizeBytes)
        {
            throw new InvalidOperationException(
                "The PDF file is empty or exceeds the permitted upload size.");
        }

        var fileName = Path.GetFileName(filePath);

        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "Agreement.pdf";
        }

        fileName = SanitizeFileName(fileName);

        // Validate the actual file content before uploading.
        await using (var validationStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true))
        {
            if (!await IsPdfStreamAsync(
                    validationStream,
                    cancellationToken))
            {
                throw new InvalidOperationException(
                    "The selected file is not a valid PDF.");
            }
        }

        using var form = new MultipartFormDataContent();

        form.Add(
            new StringContent(fileName),
            "File-Name");

        await using var fileStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        using var fileContent = new StreamContent(fileStream);

        fileContent.Headers.ContentType =
            new MediaTypeHeaderValue("application/pdf");

        fileContent.Headers.ContentLength = fileInfo.Length;

        form.Add(
            fileContent,
            "File",
            fileName);

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"{baseUri}/api/rest/v6/transientDocuments");

        httpRequest.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                accessToken);

        httpRequest.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        httpRequest.Content = form;

        using var response = await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Adobe transient document upload failed. HTTP status: {StatusCode}.",
                (int)response.StatusCode);

            throw new HttpRequestException(
                $"Adobe transient document upload failed with HTTP status {(int)response.StatusCode}.");
        }

        var json = await ReadLimitedResponseAsync(
            response,
            cancellationToken);

        AdobeTransientDocumentResponse? result;

        try
        {
            result =
                JsonSerializer.Deserialize<AdobeTransientDocumentResponse>(
                    json,
                    JsonOptions);
        }
        catch (JsonException)
        {
            _logger.LogWarning(
                "Adobe returned an invalid transient document response.");

            throw new InvalidOperationException(
                "Adobe returned an invalid transient document response.");
        }

        if (result == null ||
            !IsValidIdentifier(
                result.TransientDocumentId,
                MaximumTransientDocumentIdLength))
        {
            _logger.LogWarning(
                "Adobe returned an invalid transient document identifier.");

            throw new InvalidOperationException(
                "Adobe did not return a valid transient document ID.");
        }

        _logger.LogInformation(
            "Adobe transient document uploaded successfully.");

        return result.TransientDocumentId.Trim();
    }

    // =====================================================
    // STEP 2: CREATE ADOBE AGREEMENT
    // DEVELOPMENT COMPATIBILITY OVERLOAD
    // =====================================================

    public Task<string> CreateAdobeAgreementAsync(
        string accessToken,
        string transientDocumentId,
        string recipientEmail)
    {
        return CreateAdobeAgreementAsync(
            accessToken,
            DevelopmentDefaultApiAccessPoint,
            transientDocumentId,
            recipientEmail,
            CancellationToken.None);
    }

    // =====================================================
    // STEP 2: CREATE ADOBE AGREEMENT
    // =====================================================

    public async Task<string> CreateAdobeAgreementAsync(
        string accessToken,
        string apiAccessPoint,
        string transientDocumentId,
        string recipientEmail,
        CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);

        var baseUri = ValidateApiAccessPoint(apiAccessPoint);

        if (!IsValidIdentifier(
                transientDocumentId,
                MaximumTransientDocumentIdLength))
        {
            throw new ArgumentException(
                "A valid Adobe transient document ID is required.",
                nameof(transientDocumentId));
        }

        recipientEmail = ValidateEmail(recipientEmail);

        var postSignRedirectUrl =
            _configuration["AdobeSign:PostSignRedirectUrl"];

        if (!Uri.TryCreate(
                postSignRedirectUrl,
                UriKind.Absolute,
                out var redirectUri) ||
            redirectUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(redirectUri.UserInfo) ||
            !string.IsNullOrEmpty(redirectUri.Query) ||
            !string.IsNullOrEmpty(redirectUri.Fragment))
        {
            throw new InvalidOperationException(
                "AdobeSign:PostSignRedirectUrl must be configured with a valid HTTPS URL without credentials, query strings or fragments.");
        }

        var requestBody = new
        {
            fileInfos = new[]
            {
                new
                {
                    transientDocumentId = transientDocumentId.Trim()
                }
            },

            name = "DocuWare Agreement",

            participantSetsInfo = new[]
            {
                new
                {
                    memberInfos = new[]
                    {
                        new
                        {
                            email = recipientEmail
                        }
                    },

                    order = 1,
                    role = "SIGNER"
                }
            },

            signatureType = "ESIGN",

            state = "IN_PROCESS",

            postSignOption = new
            {
                redirectUrl = redirectUri.AbsoluteUri,
                redirectDelay = 0
            }
        };

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"{baseUri}/api/rest/v6/agreements");

        httpRequest.Headers.Authorization =
            new AuthenticationHeaderValue(
                "Bearer",
                accessToken);

        httpRequest.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        httpRequest.Content = JsonContent.Create(requestBody);

        using var response = await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Adobe agreement creation failed. HTTP status: {StatusCode}.",
                (int)response.StatusCode);

            throw new HttpRequestException(
                $"Adobe agreement creation failed with HTTP status {(int)response.StatusCode}.");
        }

        var json = await ReadLimitedResponseAsync(
            response,
            cancellationToken);

        AdobeAgreementResponse? agreement;

        try
        {
            agreement =
                JsonSerializer.Deserialize<AdobeAgreementResponse>(
                    json,
                    JsonOptions);
        }
        catch (JsonException)
        {
            _logger.LogWarning(
                "Adobe returned an invalid agreement response.");

            throw new InvalidOperationException(
                "Adobe returned an invalid agreement response.");
        }

        if (agreement == null ||
            !IsValidIdentifier(agreement.Id, 128))
        {
            _logger.LogWarning(
                "Adobe returned an invalid agreement identifier.");

            throw new InvalidOperationException(
                "Adobe did not return a valid agreement ID.");
        }

        _logger.LogInformation(
            "Adobe agreement created successfully.");

        return agreement.Id.Trim();
    }

    // =====================================================
    // STEP 3: DOCUWARE -> ADOBE SIGN -> DATABASE WORKFLOW
    //
    // The employee explicitly chooses when to save the
    // signed PDF.
    //
    // No automatic signed PDF download.
    // No automatic DocuWare replacement.
    // =====================================================

    public async Task<object> CreateAgreementAsync(
        SignRequest request,
        string userId,
        string accessToken,
        string apiAccessPoint,
        string docuWareAccessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!IsValidIdentifier(userId, 450))
        {
            throw new ArgumentException(
                "The authenticated employee user ID is invalid.",
                nameof(userId));
        }

        ValidateAccessToken(accessToken);
        ValidateAccessToken(docuWareAccessToken);

        var baseUri = ValidateApiAccessPoint(apiAccessPoint);

        ValidateSignRequest(request);

        var fileCabinetId =
            _configuration["DocuWare:FileCabinetId"];

        if (!IsValidIdentifier(fileCabinetId, 256))
        {
            throw new InvalidOperationException(
                "DocuWare:FileCabinetId is not configured correctly.");
        }

        userId = userId.Trim();
        fileCabinetId = fileCabinetId.Trim();

        string? filePath = null;

        try
        {
            _logger.LogInformation(
                "Starting Adobe agreement processing for an authenticated employee.");

            // --------------------------------------------------
            // STEP 1: DOWNLOAD ORIGINAL DOCUWARE DOCUMENT
            // --------------------------------------------------

            filePath =
                await _docuWareDocumentService.DownloadDocumentAsync(
                    request.DocumentId,
                    docuWareAccessToken,
                    cancellationToken);

            if (string.IsNullOrWhiteSpace(filePath) ||
                !File.Exists(filePath))
            {
                throw new FileNotFoundException(
                    "The DocuWare document could not be downloaded.");
            }

            var fileInfo = new FileInfo(filePath);

            if (fileInfo.Length <= 0 ||
                fileInfo.Length > MaximumPdfSizeBytes)
            {
                throw new InvalidOperationException(
                    "The downloaded document is empty or exceeds the permitted size.");
            }

            var fileName = Path.GetFileName(filePath);

            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = $"Document-{request.DocumentId}.pdf";
            }

            fileName = SanitizeFileName(fileName);

            _logger.LogInformation(
                "Original DocuWare document downloaded successfully.");

            // --------------------------------------------------
            // STEP 2: GET ORIGINAL DOCUWARE SECTION ID
            // --------------------------------------------------

            var sectionId =
                await _docuWareDocumentService.GetDocumentSectionIdAsync(
                    request.DocumentId,
                    docuWareAccessToken);

            if (!IsValidIdentifier(sectionId, 256))
            {
                throw new InvalidOperationException(
                    "Could not identify the original DocuWare document section.");
            }

            // --------------------------------------------------
            // STEP 3: UPLOAD DOCUMENT TO ADOBE
            // --------------------------------------------------

            var transientDocumentId =
                await UploadTransientDocumentAsync(
                    accessToken,
                    baseUri,
                    filePath,
                    cancellationToken);

            _logger.LogInformation(
                "Document uploaded to Adobe Sign successfully.");

            // --------------------------------------------------
            // STEP 4: CREATE ADOBE AGREEMENT
            // --------------------------------------------------

            var adobeAgreementId =
                await CreateAdobeAgreementAsync(
                    accessToken,
                    baseUri,
                    transientDocumentId,
                    request.RecipientEmail,
                    cancellationToken);

            _logger.LogInformation(
                "Adobe agreement created successfully.");

            // --------------------------------------------------
            // STEP 5: SAVE WORKFLOW TO DATABASE
            // --------------------------------------------------

            var now = DateTime.UtcNow;

            var workflow = new AdobeAgreementWorkflow
            {
                AgreementId = adobeAgreementId,
                UserId = userId,

                SignerName = request.RecipientName.Trim(),
                SignerEmail = request.RecipientEmail.Trim(),

                Subject = string.IsNullOrWhiteSpace(request.AgreementNumber)
                    ? "DocuWare Agreement"
                    : request.AgreementNumber.Trim(),

                OriginalDocumentId = request.DocumentId.Trim(),
                FileCabinetId = fileCabinetId,
                SectionId = sectionId.Trim(),

                FileName = fileName,

                Status = "Awaiting Signature",

                SentAtUtc = now,
                UpdatedAtUtc = now,

                DocuWareArchiveStatus = "Not saved",
                ArchiveInProgress = false,
                ArchiveAttempts = 0
            };

            _dbContext.AdobeAgreementWorkflows.Add(workflow);

            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Adobe workflow saved successfully. Workflow ID: {WorkflowId}.",
                workflow.Id);

            // --------------------------------------------------
            // STEP 6: RETURN RESULT
            // --------------------------------------------------

            return new
            {
                Success = true,

                Message =
                    "Agreement submitted successfully. The recipient has been sent the signing request.",

                DocumentId = request.DocumentId,

                AgreementNumber = request.AgreementNumber,

                RecipientName = request.RecipientName,

                RecipientEmail = request.RecipientEmail,

                TransientDocumentId = transientDocumentId,

                AdobeAgreementId = adobeAgreementId,

                WorkflowId = workflow.Id,

                Status = workflow.Status
            };
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Adobe agreement processing was cancelled.");

            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Adobe agreement processing failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            throw;
        }
        finally
        {
            // --------------------------------------------------
            // CLEAN UP TEMPORARY ORIGINAL PDF
            // --------------------------------------------------

            if (!string.IsNullOrWhiteSpace(filePath))
            {
                try
                {
                    if (File.Exists(filePath))
                    {
                        File.Delete(filePath);
                    }
                }
                catch (Exception cleanupException)
                {
                    _logger.LogWarning(
                        "Could not delete temporary PDF file. Exception type: {ExceptionType}.",
                        cleanupException.GetType().Name);
                }
            }
        }
    }

    // =====================================================
    // SIGN REQUEST VALIDATION
    // =====================================================

    private static void ValidateSignRequest(SignRequest request)
    {
        if (!IsValidIdentifier(request.DocumentId, 100))
        {
            throw new ArgumentException(
                "A valid DocuWare document ID is required.",
                nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.RecipientName) ||
            request.RecipientName.Trim().Length > 255 ||
            request.RecipientName.Any(char.IsControl))
        {
            throw new ArgumentException(
                "A valid recipient name is required.",
                nameof(request));
        }

        _ = ValidateEmail(request.RecipientEmail);

        if (request.AgreementNumber?.Length > 100)
        {
            throw new ArgumentException(
                "The agreement number is too long.",
                nameof(request));
        }

        if (request.AgreementNumber?.Any(char.IsControl) == true)
        {
            throw new ArgumentException(
                "The agreement number contains invalid characters.",
                nameof(request));
        }
    }

    // =====================================================
    // ACCESS TOKEN VALIDATION
    // =====================================================

    private static void ValidateAccessToken(string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) ||
            accessToken.Length > MaximumAccessTokenLength ||
            accessToken.Any(char.IsControl) ||
            accessToken.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException(
                "A valid access token is required.",
                nameof(accessToken));
        }
    }

    // =====================================================
    // EMAIL VALIDATION
    // =====================================================

    private static string ValidateEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new ArgumentException(
                "A recipient email address is required.",
                nameof(email));
        }

        email = email.Trim();

        if (email.Length > 320 ||
            email.Any(char.IsControl))
        {
            throw new ArgumentException(
                "The recipient email address is invalid.",
                nameof(email));
        }

        var emailAttribute = new EmailAddressAttribute();

        if (!emailAttribute.IsValid(email))
        {
            throw new ArgumentException(
                "The recipient email address is invalid.",
                nameof(email));
        }

        return email;
    }

    // =====================================================
    // IDENTIFIER VALIDATION
    // =====================================================

    private static bool IsValidIdentifier(
        string? value,
        int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        value = value.Trim();

        return value.Length <= maximumLength &&
               !value.Any(char.IsControl);
    }

    // =====================================================
    // ADOBE API ACCESS POINT VALIDATION
    // =====================================================

    private static string ValidateApiAccessPoint(string? value)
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
                "Adobe returned an invalid API access point.");
        }

        // Only allow Adobe Sign API regional hosts.
        // This prevents an untrusted API URL from receiving
        // the application's Adobe bearer token.

        var host = uri.Host;

        if (!host.EndsWith(
                ".adobesign.com",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The Adobe API access point host is not trusted.");
        }

        if (!host.StartsWith(
                "api.",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The Adobe API access point host is invalid.");
        }

        var region = host["api.".Length..];

        if (string.IsNullOrWhiteSpace(region) ||
            region.Contains('.') ||
            region.Any(c =>
                !char.IsLetterOrDigit(c) && c != '-'))
        {
            throw new InvalidOperationException(
                "The Adobe API access point region is invalid.");
        }

        return uri.GetLeftPart(UriPartial.Authority)
            .TrimEnd('/');
    }

    // =====================================================
    // SAFE FILE NAME
    // =====================================================

    private static string SanitizeFileName(string fileName)
    {
        fileName = Path.GetFileName(fileName);

        foreach (var invalidCharacter in Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(invalidCharacter, '_');
        }

        fileName = new string(
            fileName.Where(c => !char.IsControl(c)).ToArray());

        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "Agreement.pdf";
        }

        const int maximumLength = 180;

        if (fileName.Length > maximumLength)
        {
            var extension = Path.GetExtension(fileName);

            if (string.IsNullOrWhiteSpace(extension) ||
                extension.Length > 10)
            {
                extension = ".pdf";
            }

            var baseName = Path.GetFileNameWithoutExtension(fileName);

            var maximumBaseLength =
                maximumLength - extension.Length;

            fileName =
                baseName[..Math.Min(baseName.Length, maximumBaseLength)]
                + extension;
        }

        return fileName;
    }

    // =====================================================
    // PDF SIGNATURE VALIDATION
    // =====================================================

    private static async Task<bool> IsPdfStreamAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        if (!stream.CanRead || !stream.CanSeek)
        {
            return false;
        }

        stream.Position = 0;

        var buffer = new byte[1028];

        var bytesRead = await stream.ReadAsync(
            buffer.AsMemory(0, buffer.Length),
            cancellationToken);

        stream.Position = 0;

        if (bytesRead < 5)
        {
            return false;
        }

        return buffer
            .AsSpan(0, bytesRead)
            .IndexOf("%PDF-"u8) >= 0;
    }

    // =====================================================
    // LIMITED ADOBE RESPONSE READER
    // =====================================================

    private static async Task<string> ReadLimitedResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var contentLength = response.Content.Headers.ContentLength;

        if (contentLength.HasValue &&
            contentLength.Value > MaximumAdobeResponseSizeBytes)
        {
            throw new InvalidOperationException(
                "Adobe returned a response that exceeds the permitted size.");
        }

        await using var responseStream =
            await response.Content.ReadAsStreamAsync(cancellationToken);

        using var memoryStream = new MemoryStream();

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

            if (totalBytesRead > MaximumAdobeResponseSizeBytes)
            {
                throw new InvalidOperationException(
                    "Adobe returned a response that exceeds the permitted size.");
            }

            await memoryStream.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        return System.Text.Encoding.UTF8.GetString(
            memoryStream.ToArray());
    }
}
