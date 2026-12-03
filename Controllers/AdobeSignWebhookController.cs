
using System.Text.Json;
using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DocuWareAdobeSignIntegration.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/adobesign/webhook")]
public class AdobeSignWebhookController : ControllerBase
{
    private const string AdobeClientIdHeader = "X-AdobeSign-ClientId";

    private const string CompletedEvent = "AGREEMENT_WORKFLOW_COMPLETED";
    private const string ActionRequestedEvent = "AGREEMENT_ACTION_REQUESTED";
    private const string ActionCompletedEvent = "AGREEMENT_ACTION_COMPLETED";

    private const int MaximumPayloadSize = 10 * 1024 * 1024;
    private const int MaximumAgreementIdLength = 256;
    private const int MaximumNotificationIdLength = 256;
    private const int MaximumEventNameLength = 100;

    private readonly IConfiguration _configuration;
    private readonly ApplicationDbContext _db;
    private readonly IAdobeAgreementArchiveService _agreementService;
    private readonly ILogger<AdobeSignWebhookController> _logger;

    public AdobeSignWebhookController(
        IConfiguration configuration,
        ApplicationDbContext db,
        IAdobeAgreementArchiveService agreementService,
        ILogger<AdobeSignWebhookController> logger)
    {
        _configuration = configuration;
        _db = db;
        _agreementService = agreementService;
        _logger = logger;
    }

    // ======================================================
    // ADOBE WEBHOOK VERIFICATION
    // GET: /api/adobesign/webhook
    // ======================================================

    [HttpGet]
    [ResponseCache(
        NoStore = true,
        Location = ResponseCacheLocation.None)]
    public IActionResult VerifyWebhook()
    {
        if (!TryValidateAdobeClientId(out var clientId))
        {
            return Unauthorized();
        }

        _logger.LogInformation(
            "Adobe Sign webhook verification request accepted.");

        return Acknowledge(clientId);
    }

    // ======================================================
    // RECEIVE ADOBE WEBHOOK NOTIFICATION
    // POST: /api/adobesign/webhook
    // ======================================================

    [HttpPost]
    [Consumes("application/json")]
    [RequestSizeLimit(MaximumPayloadSize)]
    [ResponseCache(
        NoStore = true,
        Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> ReceiveNotification(
        CancellationToken cancellationToken)
    {
        // --------------------------------------------------
        // STEP 1: VALIDATE ADOBE CLIENT ID
        // --------------------------------------------------

        if (!TryValidateAdobeClientId(out var clientId))
        {
            return Unauthorized();
        }

        // --------------------------------------------------
        // STEP 2: VALIDATE REQUEST SIZE
        // --------------------------------------------------

        if (Request.ContentLength > MaximumPayloadSize)
        {
            _logger.LogWarning(
                "Adobe Sign webhook rejected because the payload exceeded the configured size limit.");

            return StatusCode(
                StatusCodes.Status413PayloadTooLarge);
        }

        // --------------------------------------------------
        // STEP 3: READ AND PARSE JSON
        // --------------------------------------------------

        JsonDocument payload;

        try
        {
            payload = await JsonDocument.ParseAsync(
                Request.Body,
                new JsonDocumentOptions
                {
                    MaxDepth = 32,
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow
                },
                cancellationToken);
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(
                exception,
                "Adobe Sign webhook contained invalid JSON.");

            return BadRequest(new
            {
                Success = false,
                Message = "The webhook payload is invalid."
            });
        }

        using (payload)
        {
            var root = payload.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return BadRequest(new
                {
                    Success = false,
                    Message = "The webhook payload must be a JSON object."
                });
            }

            // --------------------------------------------------
            // STEP 4: EXTRACT EVENT INFORMATION
            // --------------------------------------------------

            var eventName =
                GetString(root, "event") ??
                GetString(root, "eventType");

            var agreementId =
                GetNestedString(root, "agreement", "id") ??
                GetString(root, "agreementId") ??
                GetString(root, "resourceId");

            var notificationId =
                GetString(root, "webhookNotificationId");

            if (!IsValidValue(
                    eventName,
                    MaximumEventNameLength))
            {
                _logger.LogWarning(
                    "Adobe Sign webhook rejected because its event name was missing or invalid.");

                return BadRequest(new
                {
                    Success = false,
                    Message = "The webhook event name is missing or invalid."
                });
            }

            if (!IsValidValue(
                    agreementId,
                    MaximumAgreementIdLength))
            {
                _logger.LogWarning(
                    "Adobe Sign webhook rejected because its agreement ID was missing or invalid.");

                return BadRequest(new
                {
                    Success = false,
                    Message = "The webhook agreement ID is missing or invalid."
                });
            }

            if (!string.IsNullOrWhiteSpace(notificationId) &&
                !IsValidValue(
                    notificationId,
                    MaximumNotificationIdLength))
            {
                return BadRequest(new
                {
                    Success = false,
                    Message = "The webhook notification ID is invalid."
                });
            }

            eventName = eventName!.Trim();
            agreementId = agreementId!.Trim();
            notificationId = notificationId?.Trim();

            _logger.LogInformation(
                "Received Adobe Sign webhook event {EventName}.",
                eventName);

            // --------------------------------------------------
            // STEP 5: HANDLE SIGNER ACTION REQUESTED
            // --------------------------------------------------

            if (string.Equals(
                    eventName,
                    ActionRequestedEvent,
                    StringComparison.OrdinalIgnoreCase))
            {
                await UpdateWorkflowStatusAsync(
                    agreementId,
                    "Awaiting Signature",
                    "SignerActionRequested",
                    "Adobe Sign requested action from a recipient.",
                    cancellationToken);

                return Acknowledge(clientId);
            }

            // --------------------------------------------------
            // STEP 6: HANDLE SIGNER ACTION COMPLETED
            // --------------------------------------------------

            if (string.Equals(
                    eventName,
                    ActionCompletedEvent,
                    StringComparison.OrdinalIgnoreCase))
            {
                await UpdateWorkflowStatusAsync(
                    agreementId,
                    "In Progress",
                    "SignerActionCompleted",
                    "A recipient completed their signing action. The agreement may still have other recipients.",
                    cancellationToken);

                return Acknowledge(clientId);
            }

            // --------------------------------------------------
            // STEP 7: HANDLE COMPLETE AGREEMENT
            // --------------------------------------------------

            if (string.Equals(
                    eventName,
                    CompletedEvent,
                    StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "Adobe Sign reported a completed agreement. Starting DocuWare archiving.");

                try
                {
                    await _agreementService.MarkAgreementSignedAsync(
                        agreementId,
                        notificationId,
                        cancellationToken);

                    _logger.LogInformation(
                        "Adobe Sign completion processing finished successfully.");

                    return Acknowledge(clientId);
                }
                catch (OperationCanceledException)
                    when (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "Adobe Sign completion processing was cancelled.");

                    throw;
                }
                catch (Exception exception)
                {
                    _logger.LogError(
                        exception,
                        "Automatic DocuWare archiving failed for a completed Adobe Sign agreement.");

                    // Return a non-2xx response so Adobe can retry.
                    return StatusCode(
                        StatusCodes.Status500InternalServerError);
                }
            }

            // --------------------------------------------------
            // STEP 8: ACKNOWLEDGE OTHER EVENTS
            // --------------------------------------------------

            _logger.LogInformation(
                "Adobe Sign event {EventName} acknowledged without a workflow status change.",
                eventName);

            return Acknowledge(clientId);
        }
    }

    // ======================================================
    // VALIDATE ADOBE CLIENT ID
    // ======================================================

    private bool TryValidateAdobeClientId(
        out string clientId)
    {
        clientId = string.Empty;

        var configuredClientId =
            _configuration["AdobeSign:ClientId"];

        if (string.IsNullOrWhiteSpace(configuredClientId))
        {
            _logger.LogError(
                "Adobe Sign webhook Client ID is not configured.");

            return false;
        }

        configuredClientId = configuredClientId.Trim();

        if (configuredClientId.Length > 256)
        {
            _logger.LogError(
                "Configured Adobe Sign webhook Client ID is invalid.");

            return false;
        }

        if (!Request.Headers.TryGetValue(
                AdobeClientIdHeader,
                out var suppliedClientId) ||
            suppliedClientId.Count != 1)
        {
            _logger.LogWarning(
                "Adobe Sign webhook request did not contain exactly one Client ID header.");

            return false;
        }

        var suppliedValue = suppliedClientId.ToString();

        if (string.IsNullOrWhiteSpace(suppliedValue) ||
            suppliedValue.Length > 256 ||
            !string.Equals(
                suppliedValue,
                configuredClientId,
                StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "Adobe Sign webhook request contained an unrecognized Client ID.");

            return false;
        }

        clientId = configuredClientId;

        return true;
    }

    // ======================================================
    // UPDATE NON-FINAL WORKFLOW STATUS
    // ======================================================

    private async Task UpdateWorkflowStatusAsync(
        string agreementId,
        string status,
        string eventType,
        string description,
        CancellationToken cancellationToken)
    {
        var workflow = await _db.AdobeAgreementWorkflows
            .FirstOrDefaultAsync(
                x => x.AgreementId == agreementId,
                cancellationToken);

        if (workflow == null)
        {
            _logger.LogWarning(
                "No workflow record was found for the received Adobe Sign event.");

            // Acknowledge unknown workflows so Adobe does not retry
            // indefinitely for an agreement not managed by this app.
            return;
        }

        // --------------------------------------------------
        // PROTECT ALREADY ARCHIVED WORKFLOWS
        // --------------------------------------------------

        if (workflow.ArchivedAtUtc != null ||
            !string.IsNullOrWhiteSpace(workflow.SignedPdfPath))
        {
            _logger.LogInformation(
                "An already archived workflow was left unchanged.");

            return;
        }

        var previousStatus = workflow.Status ?? string.Empty;

        // --------------------------------------------------
        // PREVENT LATE EVENTS FROM DOWNGRADING FINAL STATUS
        // --------------------------------------------------

        if (IsFinalStatus(previousStatus))
        {
            _logger.LogInformation(
                "A final workflow status was preserved.");

            return;
        }

        // An event can be delivered more than once or out of order.
        // Do not let a late action-requested event downgrade
        // a workflow that has already moved into progress.

        if (string.Equals(
                status,
                "Awaiting Signature",
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                previousStatus,
                "In Progress",
                StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation(
                "An out-of-order signer action event was ignored.");

            return;
        }

        // --------------------------------------------------
        // PREVENT DUPLICATE STATUS UPDATES
        // --------------------------------------------------

        if (string.Equals(
                previousStatus,
                status,
                StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation(
                "The workflow already has the requested status.");

            return;
        }

        // --------------------------------------------------
        // UPDATE WORKFLOW
        // --------------------------------------------------

        workflow.Status = status;
        workflow.UpdatedAtUtc = DateTime.UtcNow;

        AuditTrailWriter.Record(
            _db,
            workflow,
            eventType,
            description,
            "Adobe Sign",
            "AdobeWebhook",
            previousStatus: previousStatus,
            newStatus: status);

        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Adobe Sign workflow status was updated from {PreviousStatus} to {NewStatus}.",
            previousStatus,
            status);
    }

    // ======================================================
    // FINAL STATUS CHECK
    // ======================================================

    private static bool IsFinalStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return string.Equals(
                   status,
                   "Signed",
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   status,
                   "Completed",
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   status,
                   "Archived",
                   StringComparison.OrdinalIgnoreCase);
    }

    // ======================================================
    // ACKNOWLEDGE ADOBE
    // ======================================================

    private IActionResult Acknowledge(string clientId)
    {
        // Adobe requires the same Client ID to be returned
        // in the response header or JSON response body.

        Response.Headers[AdobeClientIdHeader] = clientId;

        return Ok(new
        {
            xAdobeSignClientId = clientId
        });
    }

    // ======================================================
    // INPUT VALIDATION
    // ======================================================

    private static bool IsValidValue(
        string? value,
        int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (value.Length > maximumLength)
        {
            return false;
        }

        return !value.Any(char.IsControl);
    }

    // ======================================================
    // JSON HELPERS
    // ======================================================

    private static string? GetString(
        JsonElement element,
        string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(
                propertyName,
                out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static string? GetNestedString(
        JsonElement element,
        string parentProperty,
        string childProperty)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(
                parentProperty,
                out var parent) &&
            parent.ValueKind == JsonValueKind.Object)
        {
            return GetString(parent, childProperty);
        }

        return null;
    }
}
