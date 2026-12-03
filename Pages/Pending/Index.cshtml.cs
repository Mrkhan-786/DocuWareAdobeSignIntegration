
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;
using DocuWareAdobeSignIntegration.Services;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Pages.Signing;

[Authorize]
public class PendingModel : PageModel
{
    private const int MaxUserIdLength = 450;
    private const int MaxAgreementIdLength = 256;
    private const int MaxParticipantIdLength = 256;
    private const int MaxAccessTokenLength = 16000;

    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxRecipients = 1000;
    private const int MaxStoredRecipientsJsonLength = 256 * 1024;

    private const int MaxNameLength = 255;
    private const int MaxEmailLength = 320;
    private const int MaxStatusLength = 100;

    private static readonly TimeSpan AdobeRequestTimeout =
        TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 32
    };

    private readonly ApplicationDbContext _dbContext;
    private readonly AdobeUserTokenService _adobeUserTokenService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<PendingModel> _logger;

    public PendingModel(
        ApplicationDbContext dbContext,
        AdobeUserTokenService adobeUserTokenService,
        IHttpClientFactory httpClientFactory,
        ILogger<PendingModel> logger)
    {
        _dbContext = dbContext
            ?? throw new ArgumentNullException(nameof(dbContext));

        _adobeUserTokenService = adobeUserTokenService
            ?? throw new ArgumentNullException(nameof(adobeUserTokenService));

        _httpClientFactory = httpClientFactory
            ?? throw new ArgumentNullException(nameof(httpClientFactory));

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    public AdobeAgreementWorkflow? Workflow { get; private set; }

    public List<PendingRecipientViewModel> Recipients { get; private set; } = new();

    public string? PageError { get; private set; }

    public bool CanSendReminder =>
        Recipients.Any(recipient => recipient.CanReceiveReminder);

    public int PendingRecipientCount =>
        Recipients.Count(recipient => recipient.CanReceiveReminder);

    // =====================================================
    // CURRENT USER
    // =====================================================

    private string? GetCurrentUserId()
    {
        var userId =
            User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(userId) ||
            userId.Length > MaxUserIdLength ||
            userId.Any(char.IsControl))
        {
            return null;
        }

        return userId;
    }

    // =====================================================
    // INPUT VALIDATION
    // =====================================================

    private static bool IsValidIdentifier(
        string? value,
        int maximumLength)
    {
        return !string.IsNullOrWhiteSpace(value)
            && value.Length <= maximumLength
            && !value.Any(char.IsControl)
            && !value.Contains('/')
            && !value.Contains('\\');
    }

    private static string LimitText(
        string? value,
        int maximumLength,
        string fallback = "")
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var cleaned = new string(
            value
                .Where(c => !char.IsControl(c))
                .Take(maximumLength)
                .ToArray());

        return string.IsNullOrWhiteSpace(cleaned)
            ? fallback
            : cleaned.Trim();
    }

    private static bool IsValidAccessToken(string? token)
    {
        return !string.IsNullOrWhiteSpace(token)
            && token.Length <= MaxAccessTokenLength
            && !token.Any(char.IsControl);
    }

    // =====================================================
    // RESPONSE HEADERS
    // =====================================================

    private void SetPrivateNoCacheHeaders()
    {
        Response.Headers["Cache-Control"] =
            "private, no-store, no-cache, max-age=0, must-revalidate";

        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    // =====================================================
    // LOAD AGREEMENT
    // =====================================================

    public async Task<IActionResult> OnGetAsync(
        string? agreementId,
        CancellationToken cancellationToken)
    {
        SetPrivateNoCacheHeaders();

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (!IsValidIdentifier(
                agreementId,
                MaxAgreementIdLength))
        {
            PageError = "A valid Adobe agreement ID was not supplied.";
            return Page();
        }

        agreementId = agreementId.Trim();

        try
        {
            Workflow = await _dbContext.AdobeAgreementWorkflows
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    workflow =>
                        workflow.UserId == userId &&
                        workflow.AgreementId == agreementId &&
                        !workflow.IsDeleted,
                    cancellationToken);

            if (Workflow == null)
            {
                PageError =
                    "The agreement could not be found for your account.";

                return Page();
            }

            if (!IsAgreementActive(Workflow.Status))
            {
                PageError =
                    "This agreement is no longer active. Reminders cannot be sent.";

                LoadStoredRecipients(Workflow);
                return Page();
            }

            var adobeToken =
                await _adobeUserTokenService.GetValidTokenAsync(
                    userId,
                    cancellationToken);

            if (adobeToken == null ||
                !IsValidAccessToken(adobeToken.AccessToken) ||
                string.IsNullOrWhiteSpace(adobeToken.ApiAccessPoint))
            {
                PageError =
                    "Your Adobe Sign connection is unavailable. Reconnect Adobe Sign and refresh this page.";

                LoadStoredRecipients(Workflow);
                return Page();
            }

            Recipients = await GetAgreementRecipientsAsync(
                agreementId,
                adobeToken.AccessToken,
                adobeToken.ApiAccessPoint,
                cancellationToken);

            if (Recipients.Count == 0)
            {
                PageError =
                    "Adobe Sign returned no recipients for this agreement. Stored recipient details are shown where available.";

                LoadStoredRecipients(Workflow);
            }
        }
        catch (AdobeRecipientLookupException ex)
        {
            LogAdobeLookupFailure(ex, agreementId, userId);

            PageError = ex.StatusCode == 429
                ? BuildRateLimitMessage(ex)
                : $"Adobe Sign recipient lookup failed with HTTP {ex.StatusCode}. Stored recipient details are shown where available.";

            if (Workflow != null)
            {
                LoadStoredRecipients(Workflow);
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unable to load pending Adobe agreement {AgreementId} for user {UserId}.",
                agreementId,
                userId);

            PageError =
                "The latest recipient information could not be retrieved from Adobe Sign. Stored recipient details are shown where available.";

            if (Workflow != null)
            {
                LoadStoredRecipients(Workflow);
            }
        }

        return Page();
    }

    // =====================================================
    // RESEND ADOBE SIGN INVITATION / REMINDER
    // =====================================================

    public async Task<IActionResult> OnPostResendInvitationAsync(
        string? agreementId,
        string? participantId,
        CancellationToken cancellationToken)
    {
        SetPrivateNoCacheHeaders();

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (!IsValidIdentifier(
                agreementId,
                MaxAgreementIdLength) ||
            !IsValidIdentifier(
                participantId,
                MaxParticipantIdLength))
        {
            TempData["PendingError"] =
                "The agreement ID or recipient ID is missing or invalid.";

            return RedirectToPage("/Index");
        }

        agreementId = agreementId.Trim();
        participantId = participantId.Trim();

        try
        {
            // Always verify ownership before calling Adobe.
            var workflow = await _dbContext.AdobeAgreementWorkflows
                .FirstOrDefaultAsync(
                    item =>
                        item.UserId == userId &&
                        item.AgreementId == agreementId &&
                        !item.IsDeleted,
                    cancellationToken);

            if (workflow == null)
            {
                TempData["PendingError"] =
                    "The agreement could not be found for your account.";

                return RedirectToPage("/Index");
            }

            if (!IsAgreementActive(workflow.Status))
            {
                TempData["PendingError"] =
                    "This agreement is no longer active. No signing reminder was sent.";

                return RedirectToPage(
                    "/Pending/Index",
                    new { agreementId });
            }

            var adobeToken =
                await _adobeUserTokenService.GetValidTokenAsync(
                    userId,
                    cancellationToken);

            if (adobeToken == null ||
                !IsValidAccessToken(adobeToken.AccessToken) ||
                string.IsNullOrWhiteSpace(adobeToken.ApiAccessPoint))
            {
                TempData["PendingError"] =
                    "Your Adobe Sign connection is unavailable. Please reconnect Adobe Sign.";

                return RedirectToPage(
                    "/Pending/Index",
                    new { agreementId });
            }

            // Re-fetch recipients from Adobe immediately before sending.
            var currentRecipients = await GetAgreementRecipientsAsync(
                agreementId,
                adobeToken.AccessToken,
                adobeToken.ApiAccessPoint,
                cancellationToken);

            var recipient = currentRecipients.FirstOrDefault(
                item =>
                    !string.IsNullOrWhiteSpace(item.ParticipantId) &&
                    string.Equals(
                        item.ParticipantId,
                        participantId,
                        StringComparison.Ordinal));

            if (recipient == null)
            {
                TempData["PendingError"] =
                    "The recipient could not be found in the current Adobe Sign agreement. Refresh the page and try again.";

                return RedirectToPage(
                    "/Pending/Index",
                    new { agreementId });
            }

            if (!recipient.CanReceiveReminder)
            {
                TempData["PendingError"] =
                    "This recipient no longer has an outstanding action. No reminder was sent.";

                return RedirectToPage(
                    "/Pending/Index",
                    new { agreementId });
            }

            var reminderPayload = new
            {
                recipientParticipantIds = new[] { recipient.ParticipantId },
                agreementId,
                status = "ACTIVE",
                note = "This is a reminder to review and sign the agreement."
            };

            var requestUrl = BuildAdobeApiUrl(
                adobeToken.ApiAccessPoint,
                $"agreements/{Uri.EscapeDataString(agreementId)}/reminders");

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                requestUrl);

            request.Headers.Authorization =
                new AuthenticationHeaderValue(
                    "Bearer",
                    adobeToken.AccessToken);

            request.Headers.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));

            request.Content = new StringContent(
                JsonSerializer.Serialize(reminderPayload, JsonOptions),
                Encoding.UTF8,
                "application/json");

            using var timeoutSource =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);

            timeoutSource.CancelAfter(AdobeRequestTimeout);

            var client = _httpClientFactory.CreateClient();

            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutSource.Token);

            // Do not accept redirects for authenticated API calls.
            if (IsRedirect(response.StatusCode))
            {
                throw new InvalidOperationException(
                    "Adobe Sign returned an unexpected redirect.");
            }

            var responseBody = await ReadBoundedResponseAsync(
                response,
                timeoutSource.Token);

            if (!response.IsSuccessStatusCode)
            {
                var adobeError =
                    ExtractAdobeErrorDetails(responseBody);

                var requestId = GetAdobeRequestId(response);

                // Do not log provider-supplied error messages.
                _logger.LogWarning(
                    "Adobe Sign reminder request failed. AgreementId: {AgreementId}, ParticipantId: {ParticipantId}, HTTP Status: {StatusCode}, Adobe Error Code: {AdobeErrorCode}, Adobe Request ID: {AdobeRequestId}.",
                    agreementId,
                    participantId,
                    (int)response.StatusCode,
                    adobeError.Code,
                    requestId);

                throw new InvalidOperationException(
                    $"Adobe Sign rejected the reminder request (HTTP {(int)response.StatusCode}).");
            }

            workflow.UpdatedAtUtc = DateTime.UtcNow;

            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Adobe Sign accepted a reminder request for agreement {AgreementId}, participant {ParticipantId}, user {UserId}.",
                agreementId,
                participantId,
                userId);

            var safeRecipientName = LimitText(
                recipient.Name,
                MaxNameLength,
                "the recipient");

            TempData["PendingSuccess"] =
                $"Adobe Sign accepted the resend request for {safeRecipientName}. Adobe Sign handles the reminder email. Email delivery has not been independently verified.";
        }
        catch (AdobeRecipientLookupException ex)
        {
            LogAdobeLookupFailure(ex, agreementId, userId);

            TempData["PendingError"] = ex.StatusCode == 429
                ? BuildRateLimitMessage(ex)
                : $"Adobe Sign recipient lookup failed with HTTP {ex.StatusCode}. Please refresh the page and try again.";
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "Adobe Sign reminder request timed out for agreement {AgreementId}, user {UserId}.",
                agreementId,
                userId);

            TempData["PendingError"] =
                "Adobe Sign did not respond in time. Refresh the page before retrying.";
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unable to resend Adobe signing invitation for agreement {AgreementId}, participant {ParticipantId}, user {UserId}.",
                agreementId,
                participantId,
                userId);

            TempData["PendingError"] =
                "The signing reminder could not be sent. Check your Adobe Sign connection and try again.";
        }

        return RedirectToPage(
            "/Pending/Index",
            new { agreementId });
    }

    // =====================================================
    // RATE LIMIT HANDLING
    // =====================================================

    private static string BuildRateLimitMessage(
        AdobeRecipientLookupException exception)
    {
        if (exception.RetryAfterSeconds.HasValue &&
            exception.RetryAfterSeconds.Value > 0)
        {
            var seconds = Math.Min(
                exception.RetryAfterSeconds.Value,
                3600);

            return
                $"Adobe Sign is temporarily rate-limiting requests (HTTP 429). Please wait approximately {seconds} seconds before refreshing. Stored recipient details are shown where available.";
        }

        return
            "Adobe Sign is temporarily rate-limiting requests (HTTP 429). Please wait a few minutes before refreshing. Stored recipient details are shown where available.";
    }

    private void LogAdobeLookupFailure(
        AdobeRecipientLookupException exception,
        string agreementId,
        string userId)
    {
        // Only log bounded diagnostic identifiers.
        // Do not log provider error descriptions or response bodies.
        _logger.LogWarning(
            "Adobe Sign recipient lookup failed. AgreementId: {AgreementId}, UserId: {UserId}, HTTP Status: {StatusCode}, Adobe Error Code: {AdobeErrorCode}, Adobe Request ID: {AdobeRequestId}, Retry After Seconds: {RetryAfterSeconds}.",
            agreementId,
            userId,
            exception.StatusCode,
            LimitText(exception.AdobeErrorCode, 100),
            LimitText(exception.AdobeRequestId, 150),
            exception.RetryAfterSeconds);
    }

    // =====================================================
    // AGREEMENT STATUS
    // =====================================================

    private static bool IsAgreementActive(object? status)
    {
        var statusText = Convert.ToString(
            status,
            CultureInfo.InvariantCulture);

        var normalizedStatus = statusText?
            .Trim()
            .Replace("_", " ")
            .ToUpperInvariant();

        return normalizedStatus switch
        {
            "AWAITING SIGNATURE" => true,
            "IN PROGRESS" => true,
            "OUT FOR SIGNATURE" => true,
            "OUT FOR SIGNING" => true,
            "IN PROCESS" => true,
            "AUTHORING" => true,
            _ => false
        };
    }

    // =====================================================
    // GET RECIPIENTS FROM ADOBE SIGN
    // =====================================================

    private async Task<List<PendingRecipientViewModel>>
        GetAgreementRecipientsAsync(
            string agreementId,
            string accessToken,
            string apiAccessPoint,
            CancellationToken cancellationToken)
    {
        if (!IsValidIdentifier(
                agreementId,
                MaxAgreementIdLength))
        {
            throw new InvalidOperationException(
                "The Adobe agreement ID is invalid.");
        }

        if (!IsValidAccessToken(accessToken))
        {
            throw new InvalidOperationException(
                "The Adobe access token is invalid.");
        }

        var requestUrl = BuildAdobeApiUrl(
            apiAccessPoint,
            $"agreements/{Uri.EscapeDataString(agreementId)}/members");

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            requestUrl);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        using var timeoutSource =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeoutSource.CancelAfter(AdobeRequestTimeout);

        var client = _httpClientFactory.CreateClient();

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeoutSource.Token);

        if (IsRedirect(response.StatusCode))
        {
            throw new AdobeRecipientLookupException(
                (int)response.StatusCode,
                "UNEXPECTED_REDIRECT",
                "Adobe Sign returned an unexpected redirect.",
                GetAdobeRequestId(response));
        }

        var responseBody = await ReadBoundedResponseAsync(
            response,
            timeoutSource.Token);

        var adobeRequestId = GetAdobeRequestId(response);

        if (!response.IsSuccessStatusCode)
        {
            var adobeError =
                ExtractAdobeErrorDetails(responseBody);

            var retryAfterSeconds =
                GetRetryAfterSeconds(response);

            throw new AdobeRecipientLookupException(
                (int)response.StatusCode,
                adobeError.Code,
                adobeError.Message,
                adobeRequestId,
                retryAfterSeconds);
        }

        JsonDocument json;

        try
        {
            json = JsonDocument.Parse(
                responseBody,
                new JsonDocumentOptions
                {
                    MaxDepth = 32
                });
        }
        catch (JsonException)
        {
            throw new AdobeRecipientLookupException(
                (int)response.StatusCode,
                "INVALID_JSON",
                "Adobe Sign returned a response that could not be parsed as JSON.",
                adobeRequestId);
        }

        using (json)
        {
            if (!TryGetPropertyIgnoreCase(
                    json.RootElement,
                    "participantSets",
                    out var participantSets) ||
                participantSets.ValueKind != JsonValueKind.Array)
            {
                throw new AdobeRecipientLookupException(
                    (int)response.StatusCode,
                    "UNEXPECTED_RESPONSE",
                    "The Adobe Sign response did not contain a participantSets array.",
                    adobeRequestId);
            }

            var recipients =
                new List<PendingRecipientViewModel>();

            foreach (var participantSet in participantSets.EnumerateArray())
            {
                if (recipients.Count >= MaxRecipients)
                {
                    break;
                }

                var participantSetStatus =
                    ReadJsonString(participantSet, "status");

                if (!TryGetPropertyIgnoreCase(
                        participantSet,
                        "memberInfos",
                        out var memberInfos) ||
                    memberInfos.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var member in memberInfos.EnumerateArray())
                {
                    if (recipients.Count >= MaxRecipients)
                    {
                        break;
                    }

                    var participantId =
                        ReadJsonString(member, "id") ??
                        ReadJsonString(member, "participantId");

                    if (!IsValidIdentifier(
                            participantId,
                            MaxParticipantIdLength))
                    {
                        participantId = null;
                    }

                    var name = LimitText(
                        ReadJsonString(member, "name"),
                        MaxNameLength,
                        "Recipient");

                    var email = LimitText(
                        ReadJsonString(member, "email"),
                        MaxEmailLength);

                    var memberStatus =
                        ReadJsonString(member, "status");

                    if (string.IsNullOrWhiteSpace(memberStatus) ||
                        memberStatus.Equals(
                            "ACTIVE",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        memberStatus = participantSetStatus;
                    }

                    memberStatus = LimitText(
                        memberStatus,
                        MaxStatusLength,
                        "UNKNOWN");

                    recipients.Add(
                        new PendingRecipientViewModel(
                            participantId,
                            name,
                            email,
                            memberStatus,
                            GetRecipientStatusLabel(memberStatus),
                            IsRecipientSigned(memberStatus),
                            CanRemindRecipient(memberStatus)));
                }
            }

            return recipients
                .GroupBy(
                    recipient =>
                        recipient.ParticipantId ??
                        $"{recipient.Email}|{recipient.Name}",
                    StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
        }
    }

    // =====================================================
    // BOUNDED HTTP RESPONSE READER
    // =====================================================

    private static async Task<string> ReadBoundedResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength.HasValue &&
            response.Content.Headers.ContentLength.Value > MaxResponseBytes)
        {
            throw new InvalidOperationException(
                "The Adobe Sign response exceeded the permitted size.");
        }

        await using var responseStream =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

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

            if (totalBytesRead > MaxResponseBytes)
            {
                throw new InvalidOperationException(
                    "The Adobe Sign response exceeded the permitted size.");
            }

            await memoryStream.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        return Encoding.UTF8.GetString(
            memoryStream.ToArray());
    }

    // =====================================================
    // RETRY-AFTER
    // =====================================================

    private static int? GetRetryAfterSeconds(
        HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;

        if (retryAfter == null)
        {
            return null;
        }

        if (retryAfter.Delta.HasValue)
        {
            return Math.Max(
                0,
                (int)Math.Ceiling(
                    retryAfter.Delta.Value.TotalSeconds));
        }

        if (retryAfter.Date.HasValue)
        {
            var seconds = (
                retryAfter.Date.Value - DateTimeOffset.UtcNow
            ).TotalSeconds;

            return Math.Max(
                0,
                (int)Math.Ceiling(seconds));
        }

        return null;
    }

    // =====================================================
    // ADOBE REQUEST ID
    // =====================================================

    private static string? GetAdobeRequestId(
        HttpResponseMessage response)
    {
        string[] possibleHeaders =
        {
            "x-request-id",
            "x-correlation-id",
            "x-adobe-request-id"
        };

        foreach (var headerName in possibleHeaders)
        {
            if (response.Headers.TryGetValues(
                    headerName,
                    out var values))
            {
                var value = values.FirstOrDefault();

                if (!string.IsNullOrWhiteSpace(value))
                {
                    return LimitText(value, 150);
                }
            }

            if (response.Content.Headers.TryGetValues(
                    headerName,
                    out var contentValues))
            {
                var value = contentValues.FirstOrDefault();

                if (!string.IsNullOrWhiteSpace(value))
                {
                    return LimitText(value, 150);
                }
            }
        }

        return null;
    }

    // =====================================================
    // ADOBE ERROR DETAILS
    // =====================================================

    private static (string? Code, string? Message)
        ExtractAdobeErrorDetails(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return (
                null,
                "Adobe Sign returned an empty error response.");
        }

        try
        {
            using var document = JsonDocument.Parse(
                responseBody,
                new JsonDocumentOptions
                {
                    MaxDepth = 16
                });

            var root = document.RootElement;

            var code =
                ReadJsonString(root, "code") ??
                ReadJsonString(root, "errorCode") ??
                ReadJsonString(root, "error");

            var message =
                ReadJsonString(root, "message") ??
                ReadJsonString(root, "errorMessage") ??
                ReadJsonString(root, "description");

            if (string.IsNullOrWhiteSpace(message) &&
                TryGetPropertyIgnoreCase(
                    root,
                    "error",
                    out var errorObject) &&
                errorObject.ValueKind == JsonValueKind.Object)
            {
                code ??=
                    ReadJsonString(errorObject, "code") ??
                    ReadJsonString(errorObject, "errorCode");

                message =
                    ReadJsonString(errorObject, "message") ??
                    ReadJsonString(errorObject, "description");
            }

            return (
                LimitText(code, 200),
                LimitText(message, 1000));
        }
        catch (JsonException)
        {
            return (
                "UNPARSEABLE_ERROR_RESPONSE",
                "Adobe Sign returned an error response that was not valid JSON.");
        }
    }

    // =====================================================
    // ADOBE API URL VALIDATION
    // =====================================================

    private static string BuildAdobeApiUrl(
        string apiAccessPoint,
        string relativePath)
    {
        if (string.IsNullOrWhiteSpace(apiAccessPoint) ||
            apiAccessPoint.Length > 2048 ||
            apiAccessPoint.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "The Adobe API access point is invalid.");
        }

        if (!Uri.TryCreate(
                apiAccessPoint.Trim(),
                UriKind.Absolute,
                out var baseUri))
        {
            throw new InvalidOperationException(
                "The Adobe API access point is not a valid absolute URL.");
        }

        var host = baseUri.IdnHost;

        var isAdobeApiHost =
            host.Equals(
                "api.adobesign.com",
                StringComparison.OrdinalIgnoreCase)
            ||
            (
                host.StartsWith(
                    "api.",
                    StringComparison.OrdinalIgnoreCase)
                &&
                host.EndsWith(
                    ".adobesign.com",
                    StringComparison.OrdinalIgnoreCase)
            );

        if (!baseUri.Scheme.Equals(
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase)
            ||
            !isAdobeApiHost
            ||
            !baseUri.IsDefaultPort
            ||
            !string.IsNullOrEmpty(baseUri.UserInfo)
            ||
            !string.IsNullOrEmpty(baseUri.Query)
            ||
            !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new InvalidOperationException(
                "The Adobe API access point is not an approved HTTPS Adobe Sign API endpoint.");
        }

        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.StartsWith("//", StringComparison.Ordinal) ||
            relativePath.Contains('\\') ||
            relativePath.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "The Adobe API resource path is invalid.");
        }

        // Construct the endpoint from the validated origin.
        // Do not append an arbitrary path supplied by the token response.
        var endpoint = new UriBuilder(baseUri)
        {
            Path = "/api/rest/v6/" + relativePath.TrimStart('/'),
            Query = string.Empty,
            Fragment = string.Empty
        };

        return endpoint.Uri.AbsoluteUri;
    }

    private static bool IsRedirect(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.MovedPermanently
            || statusCode == HttpStatusCode.Redirect
            || statusCode == HttpStatusCode.RedirectMethod
            || statusCode == HttpStatusCode.TemporaryRedirect
            || statusCode == HttpStatusCode.PermanentRedirect;
    }

    // =====================================================
    // RECIPIENT STATUS HELPERS
    // =====================================================

    private static bool IsRecipientSigned(string? status)
    {
        return status?.Trim().ToUpperInvariant() switch
        {
            "COMPLETED" => true,
            "SIGNED" => true,
            "APPROVED" => true,
            "WAITING_FOR_OTHERS" => true,
            _ => false
        };
    }

    private static bool CanRemindRecipient(string? status)
    {
        return status?.Trim().ToUpperInvariant() switch
        {
            "WAITING_FOR_MY_SIGNATURE" => true,
            "WAITING_FOR_MY_APPROVAL" => true,
            "WAITING_FOR_MY_ACKNOWLEDGEMENT" => true,
            "WAITING_FOR_MY_ACCEPTANCE" => true,
            "WAITING_FOR_MY_FORM_FILLING" => true,
            _ => false
        };
    }

    private static string GetRecipientStatusLabel(string? status)
    {
        return status?.Trim().ToUpperInvariant() switch
        {
            "COMPLETED" or "SIGNED" or "APPROVED" => "Signed",
            "WAITING_FOR_MY_SIGNATURE" => "Awaiting signature",
            "NOT_YET_VISIBLE" => "Waiting for previous signer",
            "WAITING_FOR_OTHERS" => "Signed — waiting for other signers",
            "WAITING_FOR_MY_APPROVAL" => "Awaiting approval",
            "WAITING_FOR_MY_ACKNOWLEDGEMENT" => "Awaiting acknowledgement",
            "WAITING_FOR_MY_ACCEPTANCE" => "Awaiting acceptance",
            "WAITING_FOR_MY_FORM_FILLING" => "Awaiting form completion",
            "CANCELLED" or "CANCELED" => "Cancelled",
            "EXPIRED" => "Expired",
            "ABORTED" or "REJECTED" or "DECLINED" => "Signing failed",
            "ACTIVE" => "Invitation active",
            _ => "Status unavailable"
        };
    }

    // =====================================================
    // FALLBACK TO STORED RECIPIENTS
    // =====================================================

    private void LoadStoredRecipients(
        AdobeAgreementWorkflow workflow)
    {
        var storedRecipients =
            new List<AdobeSignRecipient>();

        if (!string.IsNullOrWhiteSpace(workflow.RecipientsJson))
        {
            if (workflow.RecipientsJson.Length >
                MaxStoredRecipientsJsonLength)
            {
                _logger.LogWarning(
                    "Stored recipient JSON exceeded the permitted size for agreement {AgreementId}.",
                    workflow.AgreementId);
            }
            else
            {
                try
                {
                    storedRecipients =
                        JsonSerializer.Deserialize<List<AdobeSignRecipient>>(
                            workflow.RecipientsJson,
                            JsonOptions)
                        ?? new List<AdobeSignRecipient>();
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Could not read stored recipients for agreement {AgreementId}.",
                        workflow.AgreementId);
                }
            }
        }

        if (storedRecipients.Count == 0 &&
            (!string.IsNullOrWhiteSpace(workflow.SignerName) ||
             !string.IsNullOrWhiteSpace(workflow.SignerEmail)))
        {
            storedRecipients.Add(new AdobeSignRecipient
            {
                Name = workflow.SignerName ?? "Recipient",
                Email = workflow.SignerEmail ?? string.Empty
            });
        }

        Recipients = storedRecipients
            .Take(MaxRecipients)
            .Select(recipient =>
                new PendingRecipientViewModel(
                    null,
                    LimitText(
                        recipient.Name,
                        MaxNameLength,
                        "Recipient"),
                    LimitText(
                        recipient.Email,
                        MaxEmailLength),
                    "UNKNOWN",
                    "Live status unavailable",
                    false,
                    false))
            .ToList();
    }

    // =====================================================
    // JSON HELPERS
    // =====================================================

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

    private static string? ReadJsonString(
        JsonElement element,
        string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(
                element,
                propertyName,
                out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            _ => null
        };
    }
}

// =====================================================
// ADOBE RECIPIENT LOOKUP EXCEPTION
// =====================================================

public sealed class AdobeRecipientLookupException : Exception
{
    public int StatusCode { get; }

    public string? AdobeErrorCode { get; }

    public string? AdobeErrorDetails { get; }

    public string? AdobeRequestId { get; }

    public int? RetryAfterSeconds { get; }

    public AdobeRecipientLookupException(
        int statusCode,
        string? adobeErrorCode,
        string? adobeErrorDetails,
        string? adobeRequestId,
        int? retryAfterSeconds = null)
        : base(
            $"Adobe Sign recipient lookup failed with HTTP {statusCode}.")
    {
        StatusCode = statusCode;
        AdobeErrorCode = adobeErrorCode;
        AdobeErrorDetails = adobeErrorDetails;
        AdobeRequestId = adobeRequestId;
        RetryAfterSeconds = retryAfterSeconds;
    }
}

// =====================================================
// PENDING PAGE VIEW MODEL
// =====================================================

public record PendingRecipientViewModel(
    string? ParticipantId,
    string Name,
    string Email,
    string Status,
    string StatusLabel,
    bool IsSigned,
    bool CanReceiveReminder);
