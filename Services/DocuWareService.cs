
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DocuWareAdobeSignIntegration.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Services;

public class DocuWareService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<DocuWareService> _logger;
    private readonly IConfiguration _configuration;

    private const string DocumentTypeField = "DOCUMENT_TYPE";

    private const int DocumentPageSize = 100;
    private const int MaxConcurrentFieldRequests = 3;
    private const int MaxRetryAttempts = 2;

    private const int MaxResponseBytes = 1024 * 1024;
    private const long MaxUploadBytes = 100L * 1024 * 1024;
    private const int MaxAccessTokenLength = 16384;
    private const int MaxCabinetIdLength = 128;
    private const int MaxFileNameLength = 255;
    private const int MaxUrlLength = 4096;
    private const int MaxJsonDepth = 32;

    private static readonly TimeSpan DocumentRequestTimeout =
        TimeSpan.FromSeconds(60);

    private static readonly TimeSpan FieldRequestTimeout =
        TimeSpan.FromSeconds(15);

    private static readonly TimeSpan UploadRequestTimeout =
        TimeSpan.FromMinutes(3);

    private static readonly TimeSpan DeleteRequestTimeout =
        TimeSpan.FromSeconds(60);

    public DocuWareService(
        HttpClient httpClient,
        ILogger<DocuWareService> logger,
        IConfiguration configuration)
    {
        _httpClient = httpClient
            ?? throw new ArgumentNullException(nameof(httpClient));

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));

        _configuration = configuration
            ?? throw new ArgumentNullException(nameof(configuration));
    }

    // ======================================================
    // UPLOAD DOCUMENT TO DOCUWARE
    // ======================================================

    public async Task<string?> UploadDocumentAsync(
        string accessToken,
        Stream fileStream,
        string fileName,
        string? contentType,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ValidateAccessToken(accessToken);

        if (fileStream == null || !fileStream.CanRead)
        {
            throw new ArgumentException(
                "A readable file stream is required.",
                nameof(fileStream));
        }

        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException(
                "A file name is required.",
                nameof(fileName));
        }

        var safeFileName = ValidateFileName(
            Path.GetFileName(fileName.Replace('\\', '/')));

        var (baseUrl, cabinetId) = GetDocuWareConfiguration();

        var requestUrl =
            $"{baseUrl}/FileCabinets/" +
            $"{Uri.EscapeDataString(cabinetId)}/Documents";

        if (fileStream.CanSeek)
        {
            var remainingBytes = fileStream.Length - fileStream.Position;

            if (remainingBytes < 0 ||
                remainingBytes > MaxUploadBytes)
            {
                throw new InvalidOperationException(
                    "The upload exceeds the maximum permitted file size.");
            }
        }

        var parsedContentType = ValidateContentType(contentType);

        _logger.LogInformation(
            "Uploading a document to DocuWare cabinet {CabinetId}.",
            cabinetId);

        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeoutCts.CancelAfter(UploadRequestTimeout);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            requestUrl);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        request.Headers.TryAddWithoutValidation(
            "X-File-ModifiedDate",
            DateTime.UtcNow.ToString(
                "O",
                CultureInfo.InvariantCulture));

        using var multipartContent = new MultipartFormDataContent();

        // The wrapper enforces the upload limit even when the original
        // stream does not support seeking. It does not dispose the
        // caller-owned source stream.
        using var boundedStream = new LimitedReadStream(
            fileStream,
            MaxUploadBytes);

        using var fileContent = new StreamContent(boundedStream);

        fileContent.Headers.ContentType = parsedContentType;

        multipartContent.Add(
            fileContent,
            "file[]",
            safeFileName);

        request.Content = multipartContent;

        try
        {
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token);

            var responseContent = await ReadBoundedResponseBodyAsync(
                response,
                timeoutCts.Token);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new UnauthorizedAccessException(
                    "DocuWare rejected the access token. The token may have expired.");
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new UnauthorizedAccessException(
                    "The authenticated user does not have permission to upload documents to this DocuWare cabinet.");
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError(
                    "DocuWare upload failed. HTTP status: {StatusCode}.",
                    (int)response.StatusCode);

                throw new HttpRequestException(
                    $"DocuWare upload failed with HTTP {(int)response.StatusCode}.",
                    null,
                    response.StatusCode);
            }

            if (!string.IsNullOrWhiteSpace(responseContent))
            {
                try
                {
                    using var json = ParseDocuWareJson(responseContent);

                    var documentId = GetJsonValue(
                        json.RootElement,
                        "Id",
                        "ID",
                        "DocumentId",
                        "DWDOCID");

                    _logger.LogInformation(
                        "DocuWare document upload completed. Document ID returned: {DocumentIdReturned}.",
                        !string.IsNullOrWhiteSpace(documentId));

                    return documentId;
                }
                catch (JsonException)
                {
                    _logger.LogDebug(
                        "DocuWare upload succeeded but returned no readable JSON metadata.");
                }
            }

            _logger.LogInformation(
                "DocuWare document upload completed successfully.");

            return null;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "DocuWare upload was cancelled by the caller.");

            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(
                "DocuWare upload timed out.");

            throw new TimeoutException(
                $"DocuWare did not complete the upload within {UploadRequestTimeout.TotalMinutes} minutes.",
                ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                "DocuWare upload encountered an HTTP transport error. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            throw;
        }
    }

    // ======================================================
    // MOVE DOCUMENT TO DOCUWARE TRASH BIN
    // ======================================================

    public async Task<string> MoveDocumentToTrashBinAsync(
        string documentId,
        string fileCabinetId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ValidateAccessToken(accessToken);

        if (string.IsNullOrWhiteSpace(documentId) ||
            !int.TryParse(
                documentId,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var numericDocumentId) ||
            numericDocumentId <= 0)
        {
            throw new ArgumentException(
                "A valid DocuWare document ID is required.",
                nameof(documentId));
        }

        if (string.IsNullOrWhiteSpace(fileCabinetId))
        {
            throw new ArgumentException(
                "A DocuWare File Cabinet ID is required.",
                nameof(fileCabinetId));
        }

        var (baseUrl, configuredCabinetId) =
            GetDocuWareConfiguration();

        if (!string.Equals(
            fileCabinetId.Trim(),
            configuredCabinetId,
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The supplied File Cabinet ID does not match the configured DocuWare File Cabinet ID.");
        }

        var normalizedDocumentId =
            numericDocumentId.ToString(
                CultureInfo.InvariantCulture);

        var requestUrl =
            $"{baseUrl}/FileCabinets/" +
            $"{Uri.EscapeDataString(configuredCabinetId)}/Documents/" +
            $"{Uri.EscapeDataString(normalizedDocumentId)}";

        _logger.LogInformation(
            "Moving DocuWare document {DocumentId} to the Trash Bin.",
            normalizedDocumentId);

        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeoutCts.CancelAfter(DeleteRequestTimeout);

        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            requestUrl);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token);

            // Consume only a bounded response body. The DELETE response
            // body is not required to construct the Trash Bin identifier.
            _ = await ReadBoundedResponseBodyAsync(
                response,
                timeoutCts.Token);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new UnauthorizedAccessException(
                    "DocuWare rejected the access token. The token may have expired.");
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new UnauthorizedAccessException(
                    "The authenticated user does not have permission to delete documents from this DocuWare cabinet.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new InvalidOperationException(
                    "The requested DocuWare document could not be found in the configured File Cabinet.");
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError(
                    "Moving DocuWare document {DocumentId} to the Trash Bin failed. HTTP status: {StatusCode}.",
                    normalizedDocumentId,
                    (int)response.StatusCode);

                throw new HttpRequestException(
                    $"DocuWare could not move the document to the Trash Bin. HTTP {(int)response.StatusCode}.",
                    null,
                    response.StatusCode);
            }

            // DocuWare's DELETE operation moves the document to the
            // Trash Bin. It does not permanently erase it.
            var trashBinDocumentId =
                $"tr_{configuredCabinetId}-{normalizedDocumentId}";

            _logger.LogInformation(
                "DocuWare document {DocumentId} was successfully moved to the Trash Bin.",
                normalizedDocumentId);

            return trashBinDocumentId;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Moving DocuWare document {DocumentId} to the Trash Bin was cancelled.",
                normalizedDocumentId);

            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(
                "Moving DocuWare document {DocumentId} to the Trash Bin timed out.",
                normalizedDocumentId);

            throw new TimeoutException(
                $"DocuWare did not complete the delete request within {DeleteRequestTimeout.TotalSeconds} seconds.",
                ex);
        }
    }

    // ======================================================
    // RETRIEVE ALL DOCUMENTS FROM DOCUWARE
    // ======================================================

    public async Task<List<DocuWareDocumentItem>> GetDocumentsAsync(
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ValidateAccessToken(accessToken);

        var (baseUrl, cabinetId) = GetDocuWareConfiguration();

        _logger.LogInformation(
            "Starting document retrieval from DocuWare cabinet {CabinetId}.",
            cabinetId);

        var documentsById =
            new Dictionary<int, DocuWareDocumentItem>();

        var visitedUrls =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var start = 0;

        var currentUrl = BuildDocumentListUrl(
            baseUrl,
            cabinetId,
            start);

        var pageNumber = 0;

        while (!string.IsNullOrWhiteSpace(currentUrl))
        {
            cancellationToken.ThrowIfCancellationRequested();

            pageNumber++;

            if (pageNumber > 10000)
            {
                throw new InvalidOperationException(
                    "DocuWare pagination exceeded the maximum permitted number of pages.");
            }

            if (!visitedUrls.Add(currentUrl))
            {
                throw new InvalidOperationException(
                    "DocuWare returned a repeated pagination URL. Document retrieval was stopped.");
            }

            _logger.LogInformation(
                "Retrieving DocuWare document page {PageNumber}.",
                pageNumber);

            var responseContent = await SendGetWithRetryAsync(
                currentUrl,
                accessToken,
                DocumentRequestTimeout,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(responseContent))
            {
                throw new InvalidOperationException(
                    "DocuWare returned an empty response while retrieving cabinet documents.");
            }

            using var json = ParseDocuWareJson(responseContent);

            var root = json.RootElement;
            var documentElements = FindDocumentArray(root);

            if (!documentElements.HasValue)
            {
                throw new InvalidOperationException(
                    "DocuWare returned a response without a recognised document collection.");
            }

            var page = documentElements.Value;
            var pageCount = page.GetArrayLength();

            var nextRelationLink = FindNextRelationLink(root);

            _logger.LogInformation(
                "DocuWare page {PageNumber} returned {PageCount} document records.",
                pageNumber,
                pageCount);

            foreach (var element in page.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var idValue = GetJsonValue(
                    element,
                    "Id",
                    "ID",
                    "DocumentId",
                    "DWDOCID");

                if (!int.TryParse(
                    idValue,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var documentId) ||
                    documentId <= 0)
                {
                    _logger.LogWarning(
                        "Skipping a DocuWare document because its ID could not be validated.");

                    continue;
                }

                var name = GetJsonValue(
                    element,
                    "Title",
                    "Name",
                    "FileName",
                    "DocumentName");

                if (string.IsNullOrWhiteSpace(name))
                {
                    name = $"Document {documentId}";
                }
                else if (name.Length > 500)
                {
                    name = name[..500];
                }

                var createdAt = ParseDate(
                    GetJsonValue(
                        element,
                        "CreatedAt",
                        "CreatedOn",
                        "CreationDate",
                        "Created"));

                var lastModified = ParseDate(
                    GetJsonValue(
                        element,
                        "LastModified",
                        "ModifiedAt",
                        "ModifiedOn",
                        "ModificationDate"));

                var documentType = FindIndexFieldValue(
                    element,
                    DocumentTypeField);

                if (documentType?.Length > 100)
                {
                    documentType = documentType[..100];
                }

                var document = new DocuWareDocumentItem(
                    documentId,
                    name,
                    createdAt,
                    lastModified)
                {
                    DocumentType = documentType
                };

                documentsById.TryAdd(
                    documentId,
                    document);
            }

            if (!string.IsNullOrWhiteSpace(nextRelationLink))
            {
                currentUrl = ResolveAndValidateDocuWareLink(
                    baseUrl,
                    nextRelationLink);

                continue;
            }

            if (pageCount >= DocumentPageSize)
            {
                start = checked(start + pageCount);

                currentUrl = BuildDocumentListUrl(
                    baseUrl,
                    cabinetId,
                    start);

                continue;
            }

            currentUrl = string.Empty;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var documents = documentsById.Values.ToList();

        _logger.LogInformation(
            "Completed DocuWare pagination. Pages={PageCount}; UniqueDocuments={DocumentCount}.",
            pageNumber,
            documents.Count);

        var enrichedDocuments =
            new DocuWareDocumentItem[documents.Count];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, documents.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxConcurrentFieldRequests,
                CancellationToken = cancellationToken
            },
            async (index, token) =>
            {
                var document = documents[index];
                var documentType = document.DocumentType;

                if (string.IsNullOrWhiteSpace(documentType))
                {
                    documentType = await GetDocumentTypeAsync(
                        baseUrl,
                        cabinetId,
                        document.Id,
                        accessToken,
                        token);
                }

                if (documentType?.Length > 100)
                {
                    documentType = documentType[..100];
                }

                var categoryInfo = GetCategoryInfo(documentType);

                enrichedDocuments[index] = document with
                {
                    DocumentType = documentType,
                    Category = categoryInfo.Category,
                    CategoryClass = categoryInfo.CssClass
                };
            });

        cancellationToken.ThrowIfCancellationRequested();

        var result = enrichedDocuments
            .OrderByDescending(document => document.CreatedAt)
            .ToList();

        _logger.LogInformation(
            "Successfully prepared {DocumentCount} DocuWare documents.",
            result.Count);

        return result;
    }

    // ======================================================
    // BUILD DOCUWARE DOCUMENT LIST URL
    // ======================================================

    private static string BuildDocumentListUrl(
        string baseUrl,
        string cabinetId,
        int start)
    {
        return
            $"{baseUrl}/FileCabinets/" +
            $"{Uri.EscapeDataString(cabinetId)}/Documents" +
            $"?start={start}" +
            $"&count={DocumentPageSize}" +
            "&calculateTotalCount=true" +
            $"&fields={Uri.EscapeDataString(DocumentTypeField)}";
    }

    // ======================================================
    // RESOLVE AND VALIDATE DOCUWARE PAGINATION LINKS
    // ======================================================

    private static string ResolveAndValidateDocuWareLink(
        string baseUrl,
        string relationLink)
    {
        if (string.IsNullOrWhiteSpace(relationLink) ||
            relationLink.Length > MaxUrlLength ||
            relationLink.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "DocuWare returned an invalid pagination link.");
        }

        if (!Uri.TryCreate(
                baseUrl.TrimEnd('/') + "/",
                UriKind.Absolute,
                out var baseUri) ||
            !Uri.TryCreate(
                baseUri,
                relationLink.Trim(),
                out var resolvedUri))
        {
            throw new InvalidOperationException(
                "DocuWare returned an invalid pagination URL.");
        }

        if (resolvedUri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(
                resolvedUri.IdnHost,
                baseUri.IdnHost,
                StringComparison.OrdinalIgnoreCase) ||
            resolvedUri.Port != baseUri.Port ||
            !string.IsNullOrEmpty(resolvedUri.UserInfo) ||
            !string.IsNullOrEmpty(resolvedUri.Fragment))
        {
            throw new InvalidOperationException(
                "DocuWare returned a pagination URL outside the configured HTTPS server.");
        }

        // Keep pagination inside the configured DocuWare application path.
        var basePath = baseUri.AbsolutePath.TrimEnd('/') + "/";
        var resolvedPath = resolvedUri.AbsolutePath;

        if (!resolvedPath.StartsWith(
            basePath,
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "DocuWare returned a pagination URL outside the configured application path.");
        }

        return resolvedUri.AbsoluteUri;
    }

    // ======================================================
    // RETRIEVE DOCUMENT TYPE FROM DOCUWARE
    // ======================================================

    private async Task<string?> GetDocumentTypeAsync(
        string baseUrl,
        string cabinetId,
        int documentId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var requestUrl =
            $"{baseUrl}/FileCabinets/" +
            $"{Uri.EscapeDataString(cabinetId)}/Documents/" +
            $"{documentId}/Fields";

        try
        {
            var content = await SendGetWithRetryAsync(
                requestUrl,
                accessToken,
                FieldRequestTimeout,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            using var json = ParseDocuWareJson(content);

            var value = FindIndexFieldValue(
                json.RootElement,
                DocumentTypeField);

            return value?.Length > 100
                ? value[..100]
                : value;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Do not log provider response bodies or exception messages.
            _logger.LogWarning(
                "Unable to retrieve DOCUMENT_TYPE for DocuWare document {DocumentId}. Exception type: {ExceptionType}.",
                documentId,
                ex.GetType().Name);

            return null;
        }
    }

    // ======================================================
    // HTTP GET WITH TIMEOUT AND RETRIES
    // ======================================================

    private async Task<string> SendGetWithRetryAsync(
        string requestUrl,
        string accessToken,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ValidateAccessToken(accessToken);
        ValidateRequestUrl(requestUrl);

        for (var attempt = 1;
             attempt <= MaxRetryAttempts;
             attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var timeoutCts =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);

            timeoutCts.CancelAfter(timeout);

            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    requestUrl);

                request.Headers.Authorization =
                    new AuthenticationHeaderValue(
                        "Bearer",
                        accessToken);

                request.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutCts.Token);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    throw new UnauthorizedAccessException(
                        "DocuWare rejected the access token. The token may have expired.");
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    throw new UnauthorizedAccessException(
                        "The authenticated user does not have permission to access this DocuWare resource.");
                }

                if (IsTransientStatusCode(response.StatusCode))
                {
                    if (attempt < MaxRetryAttempts)
                    {
                        var delay = GetRetryDelay(
                            response,
                            attempt);

                        _logger.LogWarning(
                            "DocuWare returned HTTP {StatusCode}. Retrying in {DelaySeconds} seconds.",
                            (int)response.StatusCode,
                            delay.TotalSeconds);

                        await Task.Delay(
                            delay,
                            cancellationToken);

                        continue;
                    }

                    throw new HttpRequestException(
                        $"DocuWare returned HTTP {(int)response.StatusCode} after the configured retry attempts.",
                        null,
                        response.StatusCode);
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError(
                        "DocuWare GET failed. HTTP status: {StatusCode}.",
                        (int)response.StatusCode);

                    throw new HttpRequestException(
                        $"DocuWare returned HTTP {(int)response.StatusCode}.",
                        null,
                        response.StatusCode);
                }

                return await ReadBoundedResponseBodyAsync(
                    response,
                    timeoutCts.Token);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation(
                    "DocuWare request was cancelled by the caller.");

                throw;
            }
            catch (OperationCanceledException ex)
            {
                _logger.LogWarning(
                    "DocuWare request timed out. Attempt {Attempt} of {MaxAttempts}.",
                    attempt,
                    MaxRetryAttempts);

                if (attempt >= MaxRetryAttempts)
                {
                    throw new TimeoutException(
                        $"DocuWare did not respond within {timeout.TotalSeconds} seconds after the configured retry attempts.",
                        ex);
                }
            }
            catch (HttpRequestException ex)
                when (attempt < MaxRetryAttempts &&
                      (!ex.StatusCode.HasValue ||
                       IsTransientStatusCode(ex.StatusCode.Value)))
            {
                _logger.LogWarning(
                    "Temporary DocuWare HTTP transport error. Attempt {Attempt} of {MaxAttempts}. Exception type: {ExceptionType}.",
                    attempt,
                    MaxRetryAttempts,
                    ex.GetType().Name);
            }

            if (attempt < MaxRetryAttempts)
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(attempt),
                    cancellationToken);
            }
        }

        throw new HttpRequestException(
            "DocuWare document retrieval failed after the configured retry attempts.");
    }

    // ======================================================
    // VALIDATE REQUEST URL
    // ======================================================

    private void ValidateRequestUrl(string requestUrl)
    {
        if (string.IsNullOrWhiteSpace(requestUrl) ||
            requestUrl.Length > MaxUrlLength ||
            !Uri.TryCreate(
                requestUrl,
                UriKind.Absolute,
                out var requestUri))
        {
            throw new InvalidOperationException(
                "The DocuWare request URL is invalid.");
        }

        var (baseUrl, _) = GetDocuWareConfiguration();

        if (!Uri.TryCreate(
                baseUrl,
                UriKind.Absolute,
                out var baseUri) ||
            requestUri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(
                requestUri.IdnHost,
                baseUri.IdnHost,
                StringComparison.OrdinalIgnoreCase) ||
            requestUri.Port != baseUri.Port ||
            !string.IsNullOrEmpty(requestUri.UserInfo) ||
            !string.IsNullOrEmpty(requestUri.Fragment))
        {
            throw new InvalidOperationException(
                "The DocuWare request URL is outside the configured HTTPS server.");
        }

        var basePath = baseUri.AbsolutePath.TrimEnd('/') + "/";

        if (!requestUri.AbsolutePath.StartsWith(
            basePath,
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The DocuWare request URL is outside the configured application path.");
        }
    }

    // ======================================================
    // TRANSIENT HTTP STATUS CODES
    // ======================================================

    private static bool IsTransientStatusCode(
        HttpStatusCode statusCode)
    {
        var status = (int)statusCode;

        return statusCode == HttpStatusCode.RequestTimeout ||
               statusCode == (HttpStatusCode)429 ||
               status >= 500;
    }

    // ======================================================
    // CALCULATE RETRY DELAY
    // ======================================================

    private static TimeSpan GetRetryDelay(
        HttpResponseMessage response,
        int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;

        if (retryAfter?.Delta is TimeSpan delta &&
            delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(10)
                ? TimeSpan.FromSeconds(10)
                : delta;
        }

        if (retryAfter?.Date is DateTimeOffset retryDate)
        {
            var delay = retryDate - DateTimeOffset.UtcNow;

            if (delay > TimeSpan.Zero)
            {
                return delay > TimeSpan.FromSeconds(10)
                    ? TimeSpan.FromSeconds(10)
                    : delay;
            }
        }

        return TimeSpan.FromSeconds(attempt);
    }

    // ======================================================
    // DOCUMENT TYPE CATEGORY MAPPING
    // ======================================================

    private static (string Category, string CssClass) GetCategoryInfo(
        string? documentType)
    {
        if (string.IsNullOrWhiteSpace(documentType))
        {
            return ("Uncategorised", "uncategorised");
        }

        var type = documentType.Trim();

        return type.ToUpperInvariant() switch
        {
            "INVOICE" =>
                ("Financial", "financial"),

            "RECEIPT" =>
                ("Financial", "financial"),

            "PURCHASE ORDER" =>
                ("Financial", "financial"),

            "QUOTATION" =>
                ("Financial", "financial"),

            "BUDGET REPORT" =>
                ("Financial", "financial"),

            "FINANCIAL STATEMENT" =>
                ("Financial", "financial"),

            "CONTRACT" =>
                ("Legal", "legal"),

            "NON-DISCLOSURE AGREEMENT (NDA)" or "NDA" =>
                ("Legal", "legal"),

            "SERVICE LEVEL AGREEMENT (SLA)" or "SLA" =>
                ("Legal", "legal"),

            "TERMS AND CONDITIONS" =>
                ("Legal", "legal"),

            "EMPLOYMENT CONTRACT" =>
                ("Human Resources", "human-resources"),

            "JOB DESCRIPTION" =>
                ("Human Resources", "human-resources"),

            "LEAVE REQUEST FORM" =>
                ("Human Resources", "human-resources"),

            "PERFORMANCE REVIEW" =>
                ("Human Resources", "human-resources"),

            "DISCIPLINARY NOTICE" =>
                ("Human Resources", "human-resources"),

            "STANDARD OPERATING PROCEDURE (SOP)" or "SOP" =>
                ("Operations", "operations"),

            "WORK INSTRUCTION" =>
                ("Operations", "operations"),

            "INCIDENT REPORT" =>
                ("Operations", "operations"),

            "RISK ASSESSMENT" =>
                ("Operations", "operations"),

            "PROJECT CHARTER" =>
                ("Project Management", "project-management"),

            "PROJECT PLAN" =>
                ("Project Management", "project-management"),

            "STATUS REPORT" =>
                ("Project Management", "project-management"),

            "MEETING MINUTES" =>
                ("Project Management", "project-management"),

            "BUSINESS PROPOSAL" =>
                ("Sales & Marketing", "sales-marketing"),

            "MARKETING PLAN" =>
                ("Sales & Marketing", "sales-marketing"),

            "BROCHURE" =>
                ("Sales & Marketing", "sales-marketing"),

            "CUSTOMER AGREEMENT" =>
                ("Sales & Marketing", "sales-marketing"),

            "MEMO" =>
                ("Administration", "administration"),

            "BUSINESS LETTER" =>
                ("Administration", "administration"),

            "POLICY DOCUMENT" =>
                ("Administration", "administration"),

            "ANNUAL REPORT" =>
                ("Administration", "administration"),

            "AUDIT REPORT" =>
                ("Compliance", "compliance"),

            "COMPLIANCE CERTIFICATE" =>
                ("Compliance", "compliance"),

            "REGULATORY FILING" =>
                ("Compliance", "compliance"),

            "VENDOR AGREEMENT" =>
                ("Procurement", "procurement"),

            "SUPPLIER CONTRACT" =>
                ("Procurement", "procurement"),

            "REQUEST FOR PROPOSAL (RFP)" or "RFP" =>
                ("Procurement", "procurement"),

            "CUSTOMER COMPLAINT FORM" =>
                ("Customer Service", "customer-service"),

            "SERVICE REQUEST FORM" =>
                ("Customer Service", "customer-service"),

            "CUSTOMER FEEDBACK REPORT" =>
                ("Customer Service", "customer-service"),

            _ => ("Uncategorised", "uncategorised")
        };
    }

    // ======================================================
    // FIND DOCUWARE DOCUMENT COLLECTION
    // ======================================================

    private static JsonElement? FindDocumentArray(
        JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string[] collectionNames =
        {
            "Items",
            "Documents",
            "Results",
            "Data",
            "DocumentList"
        };

        foreach (var property in root.EnumerateObject())
        {
            if (collectionNames.Any(name =>
                    string.Equals(
                        property.Name,
                        name,
                        StringComparison.OrdinalIgnoreCase)) &&
                property.Value.ValueKind == JsonValueKind.Array)
            {
                return property.Value;
            }
        }

        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind is
                JsonValueKind.Object or JsonValueKind.Array)
            {
                var result = FindDocumentArray(property.Value);

                if (result.HasValue)
                {
                    return result;
                }
            }
        }

        return null;
    }

    // ======================================================
    // FIND NEXT DOCUWARE PAGINATION LINK
    // ======================================================

    private static string? FindNextRelationLink(
        JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(
                element,
                "NextRelationLink",
                out var nextRelation))
            {
                var link = ReadLinkValue(nextRelation);

                if (!string.IsNullOrWhiteSpace(link))
                {
                    return link;
                }
            }

            if (TryGetPropertyIgnoreCase(
                element,
                "Links",
                out var links))
            {
                var link = FindNextLinkInLinks(links);

                if (!string.IsNullOrWhiteSpace(link))
                {
                    return link;
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(
                    "next",
                    StringComparison.OrdinalIgnoreCase))
                {
                    var link = ReadLinkValue(property.Value);

                    if (!string.IsNullOrWhiteSpace(link))
                    {
                        return link;
                    }
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind is
                    JsonValueKind.Object or JsonValueKind.Array)
                {
                    var nestedLink = FindNextRelationLink(
                        property.Value);

                    if (!string.IsNullOrWhiteSpace(nestedLink))
                    {
                        return nestedLink;
                    }
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nestedLink = FindNextRelationLink(item);

                if (!string.IsNullOrWhiteSpace(nestedLink))
                {
                    return nestedLink;
                }
            }
        }

        return null;
    }

    private static string? FindNextLinkInLinks(
        JsonElement links)
    {
        if (links.ValueKind == JsonValueKind.Array)
        {
            foreach (var linkElement in links.EnumerateArray())
            {
                if (linkElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var relation = GetJsonValue(
                    linkElement,
                    "Rel",
                    "Relation",
                    "Name");

                if (!string.Equals(
                    relation,
                    "next",
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var href = ReadLinkValue(linkElement);

                if (!string.IsNullOrWhiteSpace(href))
                {
                    return href;
                }
            }
        }
        else if (links.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in links.EnumerateObject())
            {
                if (property.Name.Equals(
                    "next",
                    StringComparison.OrdinalIgnoreCase))
                {
                    var href = ReadLinkValue(property.Value);

                    if (!string.IsNullOrWhiteSpace(href))
                    {
                        return href;
                    }
                }
            }
        }

        return null;
    }

    // ======================================================
    // READ LINK VALUES
    // ======================================================

    private static string? ReadLinkValue(
        JsonElement linkElement)
    {
        if (linkElement.ValueKind == JsonValueKind.String)
        {
            return linkElement.GetString();
        }

        if (linkElement.ValueKind == JsonValueKind.Object)
        {
            var href = GetJsonValue(
                linkElement,
                "Href",
                "Uri",
                "Url");

            if (!string.IsNullOrWhiteSpace(href))
            {
                return href;
            }

            if (TryGetPropertyIgnoreCase(
                linkElement,
                "Href",
                out var nestedHref))
            {
                return ReadLinkValue(nestedHref);
            }
        }

        return null;
    }

    // ======================================================
    // FIND DOCUWARE INDEX FIELD VALUE
    // ======================================================

    private static string? FindIndexFieldValue(
        JsonElement element,
        string fieldName)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var result = FindIndexFieldValue(
                    item,
                    fieldName);

                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }

            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var actualFieldName = GetJsonValue(
            element,
            "FieldName",
            "DBFieldName");

        if (string.Equals(
            actualFieldName,
            fieldName,
            StringComparison.OrdinalIgnoreCase))
        {
            return GetJsonValue(
                element,
                "Item",
                "Value");
        }

        var directValue = GetJsonValue(
            element,
            fieldName);

        if (!string.IsNullOrWhiteSpace(directValue))
        {
            return directValue;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind is
                JsonValueKind.Object or JsonValueKind.Array)
            {
                var result = FindIndexFieldValue(
                    property.Value,
                    fieldName);

                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }
        }

        return null;
    }

    // ======================================================
    // READ JSON VALUES
    // ======================================================

    private static string? GetJsonValue(
        JsonElement element,
        params string[] fieldNames)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!fieldNames.Any(name =>
                    string.Equals(
                        property.Name,
                        name,
                        StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            return ReadScalarValue(property.Value);
        }

        return null;
    }

    private static string? ReadScalarValue(
        JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String =>
                value.GetString(),

            JsonValueKind.Number =>
                value.ToString(),

            JsonValueKind.True =>
                "true",

            JsonValueKind.False =>
                "false",

            JsonValueKind.Array =>
                string.Join(
                    ", ",
                    value.EnumerateArray()
                        .Select(ReadScalarValue)
                        .Where(item =>
                            !string.IsNullOrWhiteSpace(item))),

            _ => null
        };
    }

    // ======================================================
    // CASE-INSENSITIVE JSON PROPERTY LOOKUP
    // ======================================================

    private static bool TryGetPropertyIgnoreCase(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(
                    propertyName,
                    StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    // ======================================================
    // DOCUWARE CONFIGURATION
    // ======================================================

    private (string BaseUrl, string CabinetId)
        GetDocuWareConfiguration()
    {
        var configuredBaseUrl = _configuration["DocuWare:BaseUrl"];
        var configuredCabinetId = _configuration["DocuWare:FileCabinetId"];

        if (string.IsNullOrWhiteSpace(configuredBaseUrl) ||
            configuredBaseUrl.Length > 2048 ||
            !Uri.TryCreate(
                configuredBaseUrl.Trim(),
                UriKind.Absolute,
                out var baseUri) ||
            baseUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(baseUri.UserInfo) ||
            !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment)
            )
        {
            throw new InvalidOperationException(
                "DocuWare:BaseUrl must be a valid HTTPS URL without credentials, query strings or fragments.");
        }

        if (string.IsNullOrWhiteSpace(configuredCabinetId))
        {
            throw new InvalidOperationException(
                "DocuWare:FileCabinetId is missing.");
        }

        var cabinetId = configuredCabinetId.Trim();

        if (cabinetId.Length > MaxCabinetIdLength ||
            cabinetId.Any(c =>
                !char.IsAsciiLetterOrDigit(c) &&
                c != '-' &&
                c != '_'))
        {
            throw new InvalidOperationException(
                "DocuWare:FileCabinetId contains invalid characters.");
        }

        return (
            baseUri.AbsoluteUri.TrimEnd('/'),
            cabinetId);
    }

    // ======================================================
    // ACCESS TOKEN VALIDATION
    // ======================================================

    private static void ValidateAccessToken(string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) ||
            accessToken.Length > MaxAccessTokenLength ||
            accessToken.Any(char.IsWhiteSpace) ||
            accessToken.Any(char.IsControl))
        {
            throw new UnauthorizedAccessException(
                "A valid DocuWare access token is required.");
        }
    }

    // ======================================================
    // FILE NAME VALIDATION
    // ======================================================

    private static string ValidateFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Length > MaxFileNameLength ||
            fileName == "." ||
            fileName == ".." ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            fileName.Any(char.IsControl) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException(
                "The supplied file name is invalid.",
                nameof(fileName));
        }

        return fileName;
    }

    // ======================================================
    // CONTENT TYPE VALIDATION
    // ======================================================

    private static MediaTypeHeaderValue ValidateContentType(
        string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return new MediaTypeHeaderValue(
                "application/octet-stream");
        }

        if (contentType.Length > 255 ||
            contentType.Any(char.IsControl) ||
            !MediaTypeHeaderValue.TryParse(
                contentType,
                out var parsedContentType))
        {
            throw new ArgumentException(
                "The supplied content type is invalid.",
                nameof(contentType));
        }

        return parsedContentType;
    }

    // ======================================================
    // BOUNDED HTTP RESPONSE READER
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
                "The DocuWare response exceeded the permitted size.");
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
                    "The DocuWare response exceeded the permitted size.");
            }

            await output.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        return Encoding.UTF8.GetString(output.ToArray());
    }

    // ======================================================
    // SAFE JSON PARSING
    // ======================================================

    private static JsonDocument ParseDocuWareJson(string content)
    {
        return JsonDocument.Parse(
            content,
            new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = MaxJsonDepth
            });
    }

    // ======================================================
    // PARSE DOCUWARE DATES
    // ======================================================

    private static DateTime? ParseDate(string? value)
    {
        if (DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal |
            DateTimeStyles.AdjustToUniversal,
            out var result))
        {
            return result;
        }

        return null;
    }

    // ======================================================
    // LIMITED READ STREAM
    // ======================================================

    // Enforces a maximum number of bytes read from the underlying
    // stream. The original stream remains owned by the caller.
    private sealed class LimitedReadStream : Stream
    {
        private readonly Stream _innerStream;
        private readonly long _maximumBytes;
        private long _bytesRead;

        public LimitedReadStream(
            Stream innerStream,
            long maximumBytes)
        {
            _innerStream = innerStream
                ?? throw new ArgumentNullException(nameof(innerStream));

            if (!innerStream.CanRead)
            {
                throw new ArgumentException(
                    "The source stream must be readable.",
                    nameof(innerStream));
            }

            if (maximumBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumBytes));
            }

            _maximumBytes = maximumBytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;

        public override long Length =>
            throw new NotSupportedException();

        public override long Position
        {
            get => _bytesRead;
            set => throw new NotSupportedException();
        }

        public override int Read(
            byte[] buffer,
            int offset,
            int count)
        {
            if (_bytesRead >= _maximumBytes)
            {
                var extra = new byte[1];
                var extraRead = _innerStream.Read(extra, 0, 1);

                if (extraRead > 0)
                {
                    throw new InvalidOperationException(
                        "The upload exceeds the maximum permitted file size.");
                }

                return 0;
            }

            var permitted = (int)Math.Min(
                count,
                _maximumBytes - _bytesRead);

            var read = _innerStream.Read(
                buffer,
                offset,
                permitted);

            _bytesRead += read;

            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_bytesRead >= _maximumBytes)
            {
                var extra = new byte[1];

                var extraRead = await _innerStream.ReadAsync(
                    extra.AsMemory(),
                    cancellationToken);

                if (extraRead > 0)
                {
                    throw new InvalidOperationException(
                        "The upload exceeds the maximum permitted file size.");
                }

                return 0;
            }

            var permitted = (int)Math.Min(
                buffer.Length,
                _maximumBytes - _bytesRead);

            var read = await _innerStream.ReadAsync(
                buffer[..permitted],
                cancellationToken);

            _bytesRead += read;

            return read;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            return ReadAsync(
                buffer.AsMemory(offset, count),
                cancellationToken).AsTask();
        }

        public override void Flush()
        {
            throw new NotSupportedException();
        }

        public override long Seek(
            long offset,
            SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(
            byte[] buffer,
            int offset,
            int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            // Do not dispose the caller-owned source stream.
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            // Do not dispose the caller-owned source stream.
            GC.SuppressFinalize(this);
            return ValueTask.CompletedTask;
        }
    }
}
