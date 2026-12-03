
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using DocuWareAdobeSignIntegration.Services;

namespace DocuWareAdobeSignIntegration.Controllers;

[ApiController]
[Route("api/docuware")]
public class DocuWareController : ControllerBase
{
    private const int MaximumDocumentIdLength = 256;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly DocuWareDocumentService _documentService;
    private readonly ILogger<DocuWareController> _logger;

    public DocuWareController(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        DocuWareDocumentService documentService,
        ILogger<DocuWareController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _documentService = documentService;
        _logger = logger;
    }

    // ======================================================
    // DOCUWARE OAUTH LOGIN
    // GET: /api/docuware/login
    // ======================================================

    [AllowAnonymous]
    [HttpGet("login")]
    public IActionResult Login(
        [FromQuery] string? returnUrl = "/")
    {
        // Only allow local application URLs.
        // This prevents an attacker from supplying an external
        // redirect destination.

        if (string.IsNullOrWhiteSpace(returnUrl) ||
            !Url.IsLocalUrl(returnUrl))
        {
            returnUrl = "/";
        }

        var properties = new AuthenticationProperties
        {
            RedirectUri = returnUrl
        };

        _logger.LogInformation(
            "Starting DocuWare authentication.");

        return Challenge(
            properties,
            "DocuWare");
    }

    // ======================================================
    // TEST AUTHENTICATED DOCUWARE PLATFORM CONNECTION
    // GET: /api/docuware/test-connection
    // ======================================================

    [Authorize]
    [HttpGet("test-connection")]
    [ResponseCache(
        NoStore = true,
        Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> TestConnection(
        CancellationToken cancellationToken)
    {
        try
        {
            // ----------------------------------------------
            // STEP 1: GET CURRENT USER'S DOCUWARE TOKEN
            // ----------------------------------------------

            var accessToken =
                await HttpContext.GetTokenAsync("access_token");

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                _logger.LogWarning(
                    "DocuWare connection test failed because the access token was unavailable.");

                return Unauthorized(new
                {
                    success = false,
                    message = "No DocuWare access token was found. Please sign in again."
                });
            }

            // ----------------------------------------------
            // STEP 2: VALIDATE DOCUWARE BASE URL
            // ----------------------------------------------

            var baseUrl =
                _configuration["DocuWare:BaseUrl"];

            if (!TryGetValidatedBaseUri(
                    baseUrl,
                    out var baseUri))
            {
                _logger.LogError(
                    "DocuWare BaseUrl is missing or invalid.");

                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    new
                    {
                        success = false,
                        message = "DocuWare connection configuration is invalid."
                    });
            }

            // ----------------------------------------------
            // STEP 3: BUILD REQUEST
            // ----------------------------------------------

            var requestUri = new Uri(
                baseUri,
                "FileCabinets");

            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                requestUri);

            request.Headers.Authorization =
                new AuthenticationHeaderValue(
                    "Bearer",
                    accessToken);

            request.Headers.Accept.Add(
                new MediaTypeWithQualityHeaderValue(
                    "application/json"));

            // ----------------------------------------------
            // STEP 4: CALL DOCUWARE
            // ----------------------------------------------

            var client =
                _httpClientFactory.CreateClient();

            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            _logger.LogInformation(
                "DocuWare connection test returned HTTP {StatusCode}.",
                (int)response.StatusCode);

            // Do not return the raw DocuWare response body.
            // It may contain internal information.

            if (response.IsSuccessStatusCode)
            {
                return Ok(new
                {
                    success = true,
                    message = "Successfully connected to DocuWare Platform.",
                    statusCode = (int)response.StatusCode
                });
            }

            if (response.StatusCode ==
                System.Net.HttpStatusCode.Unauthorized)
            {
                return Unauthorized(new
                {
                    success = false,
                    message = "DocuWare rejected the access token. Please sign in again.",
                    statusCode = (int)response.StatusCode
                });
            }

            if (response.StatusCode ==
                System.Net.HttpStatusCode.Forbidden)
            {
                return StatusCode(
                    StatusCodes.Status403Forbidden,
                    new
                    {
                        success = false,
                        message = "Your DocuWare account does not have permission to access the platform.",
                        statusCode = (int)response.StatusCode
                    });
            }

            return StatusCode(
                StatusCodes.Status502BadGateway,
                new
                {
                    success = false,
                    message = "DocuWare returned an unsuccessful response.",
                    statusCode = (int)response.StatusCode
                });
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            _logger.LogError(
                exception,
                "DocuWare connection test failed because the external request could not be completed.");

            return StatusCode(
                StatusCodes.Status502BadGateway,
                new
                {
                    success = false,
                    message = "Unable to communicate with DocuWare."
                });
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Unexpected error during the DocuWare connection test.");

            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new
                {
                    success = false,
                    message = "The DocuWare connection test failed."
                });
        }
    }

    // ======================================================
    // DOWNLOAD DOCUWARE DOCUMENT
    // GET: /api/docuware/documents/{documentId}/download
    // ======================================================

    [Authorize]
    [HttpGet("documents/{documentId}/download")]
    [ResponseCache(
        NoStore = true,
        Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DownloadDocument(
        string documentId,
        CancellationToken cancellationToken)
    {
        // ----------------------------------------------
        // STEP 1: VALIDATE DOCUMENT ID
        // ----------------------------------------------

        if (!IsValidDocumentId(documentId))
        {
            return BadRequest(new
            {
                success = false,
                message = "The supplied document ID is invalid."
            });
        }

        string? filePath = null;
        var cleanupScheduled = false;

        try
        {
            // ----------------------------------------------
            // STEP 2: GET CURRENT USER'S DOCUWARE TOKEN
            // ----------------------------------------------

            var accessToken =
                await HttpContext.GetTokenAsync("access_token");

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return Unauthorized(new
                {
                    success = false,
                    message = "No DocuWare access token was found. Please sign in again."
                });
            }

            // ----------------------------------------------
            // STEP 3: DOWNLOAD DOCUMENT
            // ----------------------------------------------

            filePath =
                await _documentService.DownloadDocumentAsync(
                    documentId,
                    accessToken,
                    cancellationToken);

            if (string.IsNullOrWhiteSpace(filePath) ||
                !System.IO.File.Exists(filePath))
            {
                _logger.LogWarning(
                    "DocuWare document download did not produce an available file.");

                return NotFound(new
                {
                    success = false,
                    message = "The requested document could not be found."
                });
            }

            // ----------------------------------------------
            // STEP 4: OPEN FILE FOR STREAMING
            // ----------------------------------------------

            var fileStream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                options: FileOptions.Asynchronous |
                         FileOptions.SequentialScan);

            // Prevent browser and intermediary caching of
            // potentially confidential business documents.

            Response.Headers.CacheControl =
                "no-store, no-cache, must-revalidate";

            Response.Headers.Pragma = "no-cache";

            Response.Headers["X-Content-Type-Options"] =
                "nosniff";

            // ----------------------------------------------
            // STEP 5: CLEAN UP TEMPORARY FILE
            // ----------------------------------------------

            var pathToDelete = filePath;

            Response.OnCompleted(() =>
            {
                try
                {
                    if (System.IO.File.Exists(pathToDelete))
                    {
                        System.IO.File.Delete(pathToDelete);
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(
                        exception,
                        "Could not delete a temporary DocuWare download file.");
                }

                return Task.CompletedTask;
            });

            cleanupScheduled = true;

            // Use a fixed filename rather than placing an
            // untrusted document ID in the Content-Disposition
            // filename.

            return File(
                fileStream,
                "application/pdf",
                "DocuWare-document.pdf",
                enableRangeProcessing: false);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FileNotFoundException exception)
        {
            _logger.LogWarning(
                exception,
                "A requested DocuWare document was not found.");

            return NotFound(new
            {
                success = false,
                message = "The requested DocuWare document was not found."
            });
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogWarning(
                exception,
                "DocuWare denied access during document download.");

            return StatusCode(
                StatusCodes.Status403Forbidden,
                new
                {
                    success = false,
                    message = "DocuWare did not authorize the document download."
                });
        }
        catch (HttpRequestException exception)
        {
            _logger.LogError(
                exception,
                "DocuWare document download failed because of an external API request.");

            return StatusCode(
                StatusCodes.Status502BadGateway,
                new
                {
                    success = false,
                    message = "DocuWare could not complete the document download."
                });
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Unexpected error during DocuWare document download.");

            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new
                {
                    success = false,
                    message = "An unexpected error occurred while downloading the document."
                });
        }
        finally
        {
            // If the response was not successfully handed over
            // for streaming, remove the temporary file here.
            //
            // Once OnCompleted is registered, that callback
            // owns the cleanup after the response finishes.

            if (!cleanupScheduled &&
                !string.IsNullOrWhiteSpace(filePath))
            {
                TryDeleteTemporaryFile(filePath);
            }
        }
    }

    // ======================================================
    // DOCUWARE BASE URL VALIDATION
    // ======================================================

    private static bool TryGetValidatedBaseUri(
        string? configuredUrl,
        out Uri baseUri)
    {
        baseUri = null!;

        if (string.IsNullOrWhiteSpace(configuredUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(
                configuredUrl.Trim(),
                UriKind.Absolute,
                out var parsedUri))
        {
            return false;
        }

        if (parsedUri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(parsedUri.UserInfo) ||
            !string.IsNullOrEmpty(parsedUri.Query) ||
            !string.IsNullOrEmpty(parsedUri.Fragment))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsedUri.Host))
        {
            return false;
        }

        // Retain any configured DocuWare base path.
        // Remove query strings and fragments by rejecting them above.

        var normalizedUrl =
            parsedUri.AbsoluteUri.TrimEnd('/') + "/";

        baseUri = new Uri(normalizedUrl);

        return true;
    }

    // ======================================================
    // DOCUMENT ID VALIDATION
    // ======================================================

    private static bool IsValidDocumentId(
        string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return false;
        }

        if (documentId.Length > MaximumDocumentIdLength)
        {
            return false;
        }

        if (documentId.Any(char.IsControl))
        {
            return false;
        }

        return true;
    }

    // ======================================================
    // TEMPORARY FILE CLEANUP
    // ======================================================

    private void TryDeleteTemporaryFile(
        string filePath)
    {
        try
        {
            if (System.IO.File.Exists(filePath))
            {
                System.IO.File.Delete(filePath);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Could not delete a temporary DocuWare download file.");
        }
    }
}
