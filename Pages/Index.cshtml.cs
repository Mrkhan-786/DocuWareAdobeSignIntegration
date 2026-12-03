using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;
using DocuWareAdobeSignIntegration.Services;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Pages;

[Authorize]
public class IndexModel : PageModel
{
    private const int MaxUserIdLength = 450;
    private const int MaxAgreementIdLength = 128;
    private const int MaxDocuWareDocumentIdLength = 20;
    private const int MaxFileCabinetIdLength = 256;
    private const int MaxAccessTokenLength = 16_384;

    private const int MaxLoadedWorkflows = 500;
    private const int MaxRecipientRefreshWorkflows = 50;
    private const int MaxStoredRecipients = 10;
    private const int MaxRecipientsJsonLength = 64 * 1024;
    private const int MaxRecipientNameLength = 255;
    private const int MaxRecipientEmailLength = 320;
    private const int MaxRecipientStatusLength = 100;

    private const int MaxDashboardMessageLength = 500;

    private readonly DocuWareService _docuWareService;
    private readonly ApplicationDbContext _dbContext;
    private readonly AdobeSignService _adobeSignService;
    private readonly AdobeUserTokenService _adobeUserTokenService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<IndexModel> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 16
    };

    public const string PendingPagePath = "/Pending/Index";

    public IndexModel(
        DocuWareService docuWareService,
        ApplicationDbContext dbContext,
        AdobeSignService adobeSignService,
        AdobeUserTokenService adobeUserTokenService,
        IConfiguration configuration,
        ILogger<IndexModel> logger)
    {
        _docuWareService = docuWareService
            ?? throw new ArgumentNullException(nameof(docuWareService));

        _dbContext = dbContext
            ?? throw new ArgumentNullException(nameof(dbContext));

        _adobeSignService = adobeSignService
            ?? throw new ArgumentNullException(nameof(adobeSignService));

        _adobeUserTokenService = adobeUserTokenService
            ?? throw new ArgumentNullException(nameof(adobeUserTokenService));

        _configuration = configuration
            ?? throw new ArgumentNullException(nameof(configuration));

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    // =====================================================
    // DASHBOARD DATA
    // =====================================================

    public List<DocuWareDocumentItem> DocuWareDocuments
    {
        get;
        private set;
    } = new();

    public List<DashboardDocumentItem> DashboardDocuments
    {
        get;
        private set;
    } = new();

    public List<DashboardDocumentItem> DocumentTrackingDocuments
    {
        get;
        private set;
    } = new();

    // Contains every workflow that qualifies for the File Cabinet
    // document count. This is built from the local database and does
    // not depend on the live DocuWare document listing.
    public List<DashboardDocumentItem> UploadedDocuments
    {
        get;
        private set;
    } = new();

    // Contains locally saved completed workflows independently of
    // whether the live DocuWare listing loads.
    public List<DashboardDocumentItem> CompletedDocuments
    {
        get;
        private set;
    } = new();

    public List<ActivityItem> RecentActivity
    {
        get;
        private set;
    } = new();

    public string? DocuWareError { get; private set; }

    public DateTime? DashboardClearedAtUtc { get; private set; }

    public bool DocuWareDocumentsLoaded { get; private set; }

    public bool WorkflowsLimited { get; private set; }

    // =====================================================
    // DASHBOARD STATISTICS
    // =====================================================

    // Matches the File Cabinet TotalDocuments eligibility rule:
    // a workflow counts when it is Adobe-signed/completed or
    // its signed PDF is available in the local File Cabinet.
    public int TotalUploaded => UploadedDocuments.Count;

    public int AwaitingSignatures =>
        DashboardDocuments.Count(x =>
            string.Equals(
                x.Status,
                "Awaiting Signature",
                StringComparison.OrdinalIgnoreCase));

    public int InProgress =>
        DashboardDocuments.Count(x =>
            string.Equals(
                x.Status,
                "In Progress",
                StringComparison.OrdinalIgnoreCase));

    public int Signed =>
        DashboardDocuments.Count(x =>
            string.Equals(
                x.Status,
                "Signed",
                StringComparison.OrdinalIgnoreCase));

    // Uses the same collection as the Completed filter.
    public int Completed => CompletedDocuments.Count;

    public int Failed =>
        DashboardDocuments.Count(x =>
            string.Equals(
                x.Status,
                "Failed",
                StringComparison.OrdinalIgnoreCase));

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

    private static bool IsSafeIdentifier(
        string? value,
        int maximumLength)
    {
        return !string.IsNullOrWhiteSpace(value) &&
               value.Length <= maximumLength &&
               !value.Any(char.IsControl);
    }

    private static bool IsSafeAccessToken(string? token)
    {
        return !string.IsNullOrWhiteSpace(token) &&
               token.Length <= MaxAccessTokenLength &&
               !token.Any(char.IsControl);
    }

    private static string CleanDisplayValue(
        string? value,
        int maximumLength,
        string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var cleaned = new string(
            value
                .Where(c => !char.IsControl(c))
                .Take(maximumLength)
                .ToArray())
            .Trim();

        return string.IsNullOrWhiteSpace(cleaned)
            ? fallback
            : cleaned;
    }

    private static string SafeDashboardMessage(
        string? message,
        string fallback)
    {
        return CleanDisplayValue(
            message,
            MaxDashboardMessageLength,
            fallback);
    }

    // =====================================================
    // DELETE LIVE DOCUWARE DOCUMENT
    // =====================================================

    public async Task<IActionResult> OnPostDeleteTrackingDocumentAsync(
        string? documentId,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (string.IsNullOrWhiteSpace(documentId) ||
            documentId.Length > MaxDocuWareDocumentIdLength ||
            !int.TryParse(
                documentId,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var numericDocumentId) ||
            numericDocumentId <= 0)
        {
            TempData["TrackingDeleteError"] =
                "The document ID is invalid. Please refresh the Dashboard and try again.";

            return RedirectToPage();
        }

        var normalizedDocumentId =
            numericDocumentId.ToString(CultureInfo.InvariantCulture);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var accessToken =
                await HttpContext.GetTokenAsync("access_token");

            if (!IsSafeAccessToken(accessToken))
            {
                TempData["TrackingDeleteError"] =
                    "Your DocuWare session is unavailable. Please reconnect to DocuWare and try again.";

                return RedirectToPage();
            }

            var fileCabinetId =
                _configuration["DocuWare:FileCabinetId"];

            if (!IsSafeIdentifier(
                    fileCabinetId,
                    MaxFileCabinetIdLength))
            {
                _logger.LogError(
                    "The DocuWare file cabinet configuration is missing or invalid.");

                TempData["TrackingDeleteError"] =
                    "The DocuWare file cabinet is not configured correctly. Please contact your administrator.";

                return RedirectToPage();
            }

            var liveDocuments =
                await _docuWareService.GetDocumentsAsync(
                    accessToken!,
                    cancellationToken);

            if (liveDocuments == null ||
                !liveDocuments.Any(document =>
                    document.Id == numericDocumentId))
            {
                TempData["TrackingDeleteError"] =
                    "The document could not be found in the current DocuWare file cabinet. Refresh the Dashboard and try again.";

                return RedirectToPage();
            }

            await _docuWareService.MoveDocumentToTrashBinAsync(
                normalizedDocumentId,
                fileCabinetId!,
                accessToken!,
                cancellationToken);

            _logger.LogInformation(
                "A DocuWare document was moved to the Trash Bin for the current authenticated user.");

            TempData["TrackingDeleteSuccess"] =
                "The document was successfully moved to the DocuWare Trash Bin.";
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            _logger.LogWarning(
                "DocuWare denied permission to move a document to the Trash Bin.");

            TempData["TrackingDeleteError"] =
                "DocuWare denied permission to delete this document. Check your DocuWare permissions.";
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "The DocuWare request timed out while moving a document to the Trash Bin.");

            TempData["TrackingDeleteError"] =
                "DocuWare did not respond in time. Refresh the Dashboard to check whether the document was moved before trying again.";
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                "The DocuWare request failed while moving a document to the Trash Bin. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            TempData["TrackingDeleteError"] =
                "DocuWare could not complete the request. Please refresh the Dashboard and try again.";
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Unable to move a DocuWare document to the Trash Bin. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            TempData["TrackingDeleteError"] =
                "The document could not be moved to the Trash Bin. Please refresh the Dashboard and try again.";
        }

        return RedirectToPage();
    }

    // =====================================================
    // CONFIRM AND SEND EXISTING ADOBE AGREEMENT
    // =====================================================

    public async Task<IActionResult> OnPostConfirmAndSendAsync(
        string? agreementId,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (!IsSafeIdentifier(
                agreementId,
                MaxAgreementIdLength))
        {
            TempData["ConfirmSendError"] =
                "The Adobe agreement ID is missing or invalid. Please refresh your Dashboard.";

            return RedirectToPage();
        }

        agreementId = agreementId!.Trim();

        try
        {
            var workflow = await _dbContext.AdobeAgreementWorkflows
                .FirstOrDefaultAsync(
                    x =>
                        x.UserId == userId &&
                        x.AgreementId == agreementId &&
                        !x.IsDeleted,
                    cancellationToken);

            if (workflow == null)
            {
                _logger.LogWarning(
                    "An attempt was made to confirm an unknown, deleted or inaccessible Adobe agreement.");

                TempData["ConfirmSendError"] =
                    "The agreement could not be found for your account.";

                return RedirectToPage();
            }

            if (!IsSafeIdentifier(
                    workflow.AgreementId,
                    MaxAgreementIdLength))
            {
                TempData["ConfirmSendError"] =
                    "The agreement ID stored in this workflow is invalid.";

                return RedirectToPage();
            }

            var workflowStatus =
                NormalizeWorkflowStatus(workflow.Status);

            if (!string.Equals(
                    workflowStatus,
                    "Authoring",
                    StringComparison.Ordinal))
            {
                TempData["ConfirmSendError"] =
                    "This agreement is no longer awaiting confirmation. Please refresh your Dashboard.";

                return RedirectToPage();
            }

            var adobeToken =
                await _adobeUserTokenService.GetValidTokenAsync(
                    userId,
                    cancellationToken);

            if (adobeToken == null ||
                !IsSafeAccessToken(adobeToken.AccessToken))
            {
                TempData["ConfirmSendError"] =
                    "Your Adobe Sign access token is unavailable. Please reconnect your Adobe Sign account.";

                return RedirectToPage();
            }

            var apiAccessPoint = adobeToken.ApiAccessPoint;

            if (!IsSafeIdentifier(apiAccessPoint, 2048))
            {
                _logger.LogWarning(
                    "The Adobe Sign API access point is missing or invalid.");

                TempData["ConfirmSendError"] =
                    "Your Adobe Sign API connection is incomplete. Please reconnect your Adobe Sign account.";

                return RedirectToPage();
            }

            var adobeStatus =
                await _adobeSignService.SendAgreementForSignatureAsync(
                    workflow.AgreementId!,
                    adobeToken.AccessToken!,
                    apiAccessPoint!,
                    cancellationToken);

            if (string.IsNullOrWhiteSpace(adobeStatus) ||
                adobeStatus.Length > MaxRecipientStatusLength ||
                adobeStatus.Any(char.IsControl))
            {
                throw new InvalidOperationException(
                    "Adobe Sign did not return a valid agreement status after the send request.");
            }

            adobeStatus = adobeStatus.Trim();

            var agreementWasSent =
                adobeStatus.Equals("IN_PROCESS", StringComparison.OrdinalIgnoreCase) ||
                adobeStatus.Equals("OUT_FOR_SIGNATURE", StringComparison.OrdinalIgnoreCase) ||
                adobeStatus.Equals("OUT_FOR_SIGNING", StringComparison.OrdinalIgnoreCase) ||
                adobeStatus.Equals("AGREEMENT_VIEWED", StringComparison.OrdinalIgnoreCase) ||
                adobeStatus.Equals("SIGNED", StringComparison.OrdinalIgnoreCase) ||
                adobeStatus.Equals("APPROVED", StringComparison.OrdinalIgnoreCase) ||
                adobeStatus.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase);

            if (!agreementWasSent)
            {
                throw new InvalidOperationException(
                    "Adobe Sign did not confirm that the agreement was sent.");
            }

            var previousStatus = workflow.Status;

            workflow.Status = NormalizeWorkflowStatus(adobeStatus);
            workflow.UpdatedAtUtc = DateTime.UtcNow;
            workflow.FailureMessage = null;

            AuditTrailWriter.Record(
                _dbContext,
                workflow,
                "AgreementSent",
                "The existing Adobe Sign agreement was accepted for delivery.",
                AuditTrailWriter.GetActorName(User),
                "Application",
                actorUserId: userId,
                previousStatus: previousStatus,
                newStatus: workflow.Status);

            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "An existing Adobe agreement was confirmed and sent for the authenticated user. Status: {AdobeStatus}.",
                adobeStatus);

            var recipientSummary = GetRecipientSummary(workflow);

            TempData["ConfirmSendSuccess"] =
                $"Your document has been sent to the following recipients for signature: {recipientSummary}";
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Unable to confirm and send an Adobe agreement. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            TempData["ConfirmSendError"] =
                "The agreement could not be sent. Please refresh the Dashboard and try again.";
        }

        return RedirectToPage();
    }

    // =====================================================
    // GET RECIPIENT SUMMARY
    // =====================================================

    private static string GetRecipientSummary(
        AdobeAgreementWorkflow workflow)
    {
        var recipients = ReadStoredRecipients(workflow.RecipientsJson);

        if (recipients.Count > 0)
        {
            return string.Join(
                "; ",
                recipients.Select(recipient =>
                {
                    var name = CleanDisplayValue(
                        recipient.Name,
                        MaxRecipientNameLength,
                        "Recipient");

                    var email = CleanDisplayValue(
                        recipient.Email,
                        MaxRecipientEmailLength,
                        "Email unavailable");

                    return $"{name} ({email})";
                }));
        }

        var signerName = CleanDisplayValue(
            workflow.SignerName,
            MaxRecipientNameLength,
            "Recipient");

        var signerEmail = CleanDisplayValue(
            workflow.SignerEmail,
            MaxRecipientEmailLength,
            "Email unavailable");

        return $"{signerName} ({signerEmail})";
    }

    // =====================================================
    // CLEAR DASHBOARD HANDLER
    // =====================================================

    public async Task<IActionResult> OnPostClearDashboardAsync(
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        try
        {
            var state = await _dbContext.DashboardUserStates
                .FirstOrDefaultAsync(
                    x => x.UserId == userId,
                    cancellationToken);

            var now = DateTime.UtcNow;

            if (state == null)
            {
                state = new DashboardUserState
                {
                    UserId = userId,
                    DashboardClearedAtUtc = now
                };

                _dbContext.DashboardUserStates.Add(state);
            }
            else
            {
                state.DashboardClearedAtUtc = now;
            }

            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Dashboard clear state was updated for the authenticated user.");
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Unable to save Dashboard clear state. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            TempData["DashboardClearError"] =
                "The Dashboard could not be cleared. Please try again.";

            return RedirectToPage();
        }

        TempData["DashboardClearSuccess"] =
            "Dashboard cleared. Your documents have not been deleted.";

        return RedirectToPage();
    }

    // =====================================================
    // LOAD DASHBOARD
    // =====================================================

    public async Task OnGetAsync(
        CancellationToken cancellationToken)
    {
        Response.Headers["Cache-Control"] =
            "private, no-store, no-cache, max-age=0, must-revalidate";

        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["X-Content-Type-Options"] = "nosniff";

        DocuWareDocuments = new();
        DashboardDocuments = new();
        DocumentTrackingDocuments = new();
        UploadedDocuments = new();
        CompletedDocuments = new();
        RecentActivity = new();

        DocuWareDocumentsLoaded = false;
        DocuWareError = null;
        WorkflowsLimited = false;
        DashboardClearedAtUtc = null;

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            DocuWareError =
                "Unable to identify your signed-in account.";

            return;
        }

        List<AdobeAgreementWorkflow> workflows;

        var recipientStatusesByAgreement =
            new Dictionary<string, List<ActivityRecipient>>(
                StringComparer.OrdinalIgnoreCase);

        // STEP 1: LOAD EMPLOYEE WORKFLOWS AND CLEAR STATE

        try
        {
            var workflowResults = await _dbContext.AdobeAgreementWorkflows
                .AsNoTracking()
                .Where(workflow =>
                    workflow.UserId == userId &&
                    !workflow.IsDeleted)
                .OrderByDescending(workflow => workflow.SentAtUtc)
                .ThenByDescending(workflow => workflow.UpdatedAtUtc)
                .ThenByDescending(workflow => workflow.Id)
                .Take(MaxLoadedWorkflows + 1)
                .ToListAsync(cancellationToken);

            WorkflowsLimited =
                workflowResults.Count > MaxLoadedWorkflows;

            workflows = workflowResults
                .Take(MaxLoadedWorkflows)
                .ToList();

            var dashboardState =
                await _dbContext.DashboardUserStates
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        x => x.UserId == userId,
                        cancellationToken);

            DashboardClearedAtUtc =
                dashboardState?.DashboardClearedAtUtc;

            recipientStatusesByAgreement =
                await LoadRecipientStatusesAsync(
                    userId,
                    workflows,
                    cancellationToken);

            // Build both collections from the same user-scoped
            // workflow result set. UploadedDocuments follows the
            // File Cabinet count rule and is independent of DocuWare.
            UploadedDocuments = BuildUploadedDocuments(
                workflows,
                recipientStatusesByAgreement);

            CompletedDocuments = BuildCompletedDocuments(
                workflows,
                recipientStatusesByAgreement);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Unable to retrieve signing workflows. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            DocuWareError =
                "Unable to retrieve your signing activity.";

            return;
        }

        // STEP 2: GET DOCUWARE ACCESS TOKEN

        string? accessToken;

        try
        {
            accessToken =
                await HttpContext.GetTokenAsync("access_token");
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Unable to retrieve the DocuWare access token. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            accessToken = null;
        }

        if (!IsSafeAccessToken(accessToken))
        {
            DocuWareError =
                "Please connect to DocuWare to retrieve your live documents. Your saved signing activity is still available.";

            BuildDashboardFromWorkflows(
                workflows,
                recipientStatusesByAgreement);

            ApplyDashboardClearState(workflows);
            return;
        }

        // STEP 3: RETRIEVE LIVE DOCUWARE DOCUMENTS

        try
        {
            var liveDocuments =
                await _docuWareService.GetDocumentsAsync(
                    accessToken!,
                    cancellationToken);

            if (liveDocuments == null)
            {
                throw new InvalidOperationException(
                    "DocuWare returned no document result collection.");
            }

            DocuWareDocuments = liveDocuments;
            DocuWareDocumentsLoaded = true;

            _logger.LogInformation(
                "Retrieved {DocumentCount} live DocuWare documents.",
                DocuWareDocuments.Count);

            BuildDashboardFromDocuWareAndWorkflows(
                workflows,
                recipientStatusesByAgreement);

            BuildDocumentTrackingFromDocuWare(
                workflows,
                recipientStatusesByAgreement);

            ApplyDashboardClearState(workflows);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested ||
                  HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(
                "DocuWare document retrieval timed out. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            HandleDocuWareRetrievalFailure(
                workflows,
                recipientStatusesByAgreement,
                "DocuWare is taking too long to respond. Your signing activity is still available below.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                "DocuWare document retrieval failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            HandleDocuWareRetrievalFailure(
                workflows,
                recipientStatusesByAgreement,
                "Unable to retrieve documents from DocuWare. Your signing activity is still available below.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(
                "DocuWare authentication failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            HandleDocuWareRetrievalFailure(
                workflows,
                recipientStatusesByAgreement,
                "Your DocuWare session is unavailable. Please reconnect to DocuWare. Your signing activity is still available.");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Unexpected dashboard loading error. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            HandleDocuWareRetrievalFailure(
                workflows,
                recipientStatusesByAgreement,
                "Unable to retrieve the live DocuWare document listing. Your saved signing activity is still available.");
        }
    }

    // =====================================================
    // BUILD UPLOADED / FILE CABINET DOCUMENTS
    // =====================================================

    private List<DashboardDocumentItem> BuildUploadedDocuments(
        List<AdobeAgreementWorkflow> workflows,
        IReadOnlyDictionary<string, List<ActivityRecipient>> recipientStatusesByAgreement)
    {
        var uploadedDocuments = new List<DashboardDocumentItem>();

        // This predicate deliberately matches the File Cabinet's
        // TotalDocuments rule:
        //
        // IsAdobeSigned(workflow.Status) ||
        // workflow.IsAvailableInFileCabinet
        //
        // Do not group by AgreementId here. The File Cabinet count
        // counts qualifying workflow records, not distinct agreements.
        var qualifyingWorkflows = workflows
            .Where(workflow =>
                !workflow.IsDeleted &&
                (
                    IsAdobeSigned(workflow.Status) ||
                    workflow.IsAvailableInFileCabinet
                ))
            .ToList();

        foreach (var workflow in qualifyingWorkflows)
        {
            // Prefer a valid archived DocuWare document ID, then
            // the original DocuWare document ID.
            var documentIdValue =
                !string.IsNullOrWhiteSpace(workflow.ArchivedDocumentId)
                    ? workflow.ArchivedDocumentId.Trim()
                    : workflow.OriginalDocumentId?.Trim();

            var hasValidDocuWareDocumentId =
                int.TryParse(
                    documentIdValue,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var documentId) &&
                documentId > 0;

            // The dashboard view model requires an integer document ID.
            // If neither DocuWare ID is usable, use the workflow database
            // ID solely as a display identifier. CanDeleteFromDocuWare
            // remains false so this fallback can never be submitted to
            // the DocuWare delete handler.
            if (!hasValidDocuWareDocumentId)
            {
                documentId = workflow.Id;

                if (documentId <= 0)
                {
                    _logger.LogWarning(
                        "Workflow {WorkflowId} qualifies for the File Cabinet count but has no usable display identifier.",
                        workflow.Id);

                    continue;
                }

                _logger.LogWarning(
                    "Workflow {WorkflowId} qualifies for the File Cabinet count but has no valid DocuWare document ID. It will be displayed without DocuWare delete capability.",
                    workflow.Id);
            }

            var document = new DocuWareDocumentItem(
                documentId,
                CleanDisplayValue(
                    workflow.FileName,
                    255,
                    $"Document {workflow.Id}"),
                workflow.SentAtUtc,
                workflow.UpdatedAtUtc);

            var dashboardItem = CreateDashboardDocument(
                document,
                workflow,
                recipientStatusesByAgreement);

            uploadedDocuments.Add(
                dashboardItem with
                {
                    WorkflowId = workflow.Id,

                    CanPreviewSignedPdf =
                        workflow.IsAvailableInFileCabinet &&
                        !string.IsNullOrWhiteSpace(workflow.SignedPdfPath),

                    CanDeleteFromDocuWare =
                        hasValidDocuWareDocumentId
                });
        }

        return uploadedDocuments
            .OrderByDescending(item =>
                item.SentAtUtc ?? item.UploadedAtUtc)
            .ThenByDescending(item => item.WorkflowId)
            .ToList();
    }

    // File Cabinet considers these two Adobe statuses signed.
    private static bool IsAdobeSigned(string? status)
    {
        return
            string.Equals(
                status,
                "SIGNED",
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                status,
                "COMPLETED",
                StringComparison.OrdinalIgnoreCase);
    }

    // =====================================================
    // BUILD COMPLETED DOCUMENTS
    // =====================================================

    private List<DashboardDocumentItem> BuildCompletedDocuments(
        List<AdobeAgreementWorkflow> workflows,
        IReadOnlyDictionary<string, List<ActivityRecipient>> recipientStatusesByAgreement)
    {
        var completedDocuments = new List<DashboardDocumentItem>();

        // Preserve the existing Completed filter behaviour:
        // only locally saved workflows with a valid agreement ID
        // are included, and duplicate agreement IDs are grouped.
        var completedWorkflows = workflows
            .Where(workflow =>
                !workflow.IsDeleted &&
                workflow.IsAvailableInFileCabinet &&
                IsSafeIdentifier(
                    workflow.AgreementId,
                    MaxAgreementIdLength))
            .GroupBy(
                workflow => workflow.AgreementId!.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(workflow => workflow.UpdatedAtUtc)
                .ThenByDescending(workflow => workflow.Id)
                .First())
            .ToList();

        foreach (var workflow in completedWorkflows)
        {
            // Prefer the archived DocuWare ID when available.
            // Otherwise use the original DocuWare document ID.
            var documentIdValue =
                !string.IsNullOrWhiteSpace(workflow.ArchivedDocumentId)
                    ? workflow.ArchivedDocumentId.Trim()
                    : workflow.OriginalDocumentId?.Trim();

            if (!int.TryParse(
                    documentIdValue,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var documentId) ||
                documentId <= 0)
            {
                _logger.LogWarning(
                    "Completed workflow {WorkflowId} has an invalid DocuWare document ID and cannot be displayed.",
                    workflow.Id);

                continue;
            }

            var document = new DocuWareDocumentItem(
                documentId,
                CleanDisplayValue(
                    workflow.FileName,
                    255,
                    $"Signed document {workflow.Id}"),
                workflow.SentAtUtc,
                workflow.UpdatedAtUtc);

            var dashboardItem = CreateDashboardDocument(
                document,
                workflow,
                recipientStatusesByAgreement);

            var description = workflow.IsArchived
                ? "All required signatures have been completed. The signed PDF is saved locally and has also been archived in DocuWare."
                : "All required signatures have been completed. The signed PDF is saved in the local File Cabinet. DocuWare archiving is tracked separately.";

            completedDocuments.Add(
                dashboardItem with
                {
                    Status = "Completed",
                    StatusClass = "completed",
                    Progress = 100,
                    Description = description,
                    WorkflowId = workflow.Id,
                    CanPreviewSignedPdf =
                        !string.IsNullOrWhiteSpace(workflow.SignedPdfPath)
                });
        }

        return completedDocuments
            .OrderByDescending(item =>
                item.SentAtUtc ?? item.UploadedAtUtc)
            .ToList();
    }

    // =====================================================
    // HANDLE DOCUWARE RETRIEVAL FAILURE
    // =====================================================

    private void HandleDocuWareRetrievalFailure(
        List<AdobeAgreementWorkflow> workflows,
        IReadOnlyDictionary<string, List<ActivityRecipient>> recipientStatusesByAgreement,
        string errorMessage)
    {
        DocuWareDocuments = new();
        DocumentTrackingDocuments = new();
        DocuWareDocumentsLoaded = false;

        DocuWareError = SafeDashboardMessage(
            errorMessage,
            "Unable to retrieve live DocuWare documents.");

        BuildDashboardFromWorkflows(
            workflows,
            recipientStatusesByAgreement);

        ApplyDashboardClearState(workflows);

        _logger.LogWarning(
            "DocuWare retrieval failed. Live Document Tracking was cleared. Signing workflow history remains available.");
    }

    // =====================================================
    // BUILD LIVE DOCUMENT TRACKING FROM DOCUWARE
    // =====================================================

    private void BuildDocumentTrackingFromDocuWare(
        List<AdobeAgreementWorkflow> workflows,
        IReadOnlyDictionary<string, List<ActivityRecipient>> recipientStatusesByAgreement)
    {
        DocumentTrackingDocuments = new();

        var activeWorkflows = workflows
            .Where(workflow =>
                !workflow.IsDeleted &&
                !string.IsNullOrWhiteSpace(workflow.AgreementId))
            .OrderByDescending(workflow => workflow.UpdatedAtUtc)
            .ThenByDescending(workflow => workflow.SentAtUtc)
            .ToList();

        var workflowsByArchivedDocumentId =
            new Dictionary<string, AdobeAgreementWorkflow>(
                StringComparer.OrdinalIgnoreCase);

        var workflowsByOriginalDocumentId =
            new Dictionary<string, AdobeAgreementWorkflow>(
                StringComparer.OrdinalIgnoreCase);

        foreach (var workflow in activeWorkflows)
        {
            if (!string.IsNullOrWhiteSpace(workflow.ArchivedDocumentId))
            {
                var archivedId = workflow.ArchivedDocumentId.Trim();

                if (!workflowsByArchivedDocumentId.ContainsKey(archivedId))
                {
                    workflowsByArchivedDocumentId.Add(archivedId, workflow);
                }
            }

            var originalId = workflow.OriginalDocumentId?.Trim();

            if (string.IsNullOrWhiteSpace(originalId))
            {
                continue;
            }

            var archivedAsDifferentDocument =
                workflow.IsArchived &&
                !string.IsNullOrWhiteSpace(workflow.ArchivedDocumentId) &&
                !string.Equals(
                    originalId,
                    workflow.ArchivedDocumentId.Trim(),
                    StringComparison.OrdinalIgnoreCase);

            if (archivedAsDifferentDocument)
            {
                continue;
            }

            if (!workflowsByOriginalDocumentId.ContainsKey(originalId))
            {
                workflowsByOriginalDocumentId.Add(originalId, workflow);
            }
        }

        var trackingDocuments = new List<DashboardDocumentItem>();

        foreach (var document in DocuWareDocuments)
        {
            var documentId =
                document.Id.ToString(CultureInfo.InvariantCulture);

            AdobeAgreementWorkflow? matchingWorkflow = null;

            if (workflowsByArchivedDocumentId.TryGetValue(
                documentId,
                out var archivedWorkflow))
            {
                matchingWorkflow = archivedWorkflow;
            }
            else if (workflowsByOriginalDocumentId.TryGetValue(
                documentId,
                out var originalWorkflow))
            {
                matchingWorkflow = originalWorkflow;
            }

            var trackingItem = CreateDashboardDocument(
                document,
                matchingWorkflow,
                recipientStatusesByAgreement);

            trackingDocuments.Add(trackingItem);
        }

        DocumentTrackingDocuments = trackingDocuments
            .OrderByDescending(item =>
                item.Document.CreatedAt ?? item.SentAtUtc)
            .ToList();

        _logger.LogInformation(
            "Live Document Tracking built. CabinetDocumentCount={CabinetDocumentCount}; TrackingRowCount={TrackingRowCount}; WorkflowCount={WorkflowCount}.",
            DocuWareDocuments.Count,
            DocumentTrackingDocuments.Count,
            activeWorkflows.Count);
    }

    // =====================================================
    // APPLY PERSISTENT DASHBOARD CLEAR STATE
    // =====================================================

    private void ApplyDashboardClearState(
        IReadOnlyCollection<AdobeAgreementWorkflow> workflows)
    {
        if (!DashboardClearedAtUtc.HasValue)
        {
            return;
        }

        var clearedAtUtc = EnsureUtc(DashboardClearedAtUtc.Value);

        var workflowAgreementsCreatedAfterClear = workflows
            .Where(workflow =>
                !string.IsNullOrWhiteSpace(workflow.AgreementId) &&
                EnsureUtc(workflow.SentAtUtc) > clearedAtUtc)
            .Select(workflow => workflow.AgreementId!.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var beforeCount = DashboardDocuments.Count;

        DashboardDocuments = DashboardDocuments
            .Where(item =>
            {
                if (item.HasWorkflow &&
                    !string.IsNullOrWhiteSpace(item.AgreementId))
                {
                    return workflowAgreementsCreatedAfterClear.Contains(
                        item.AgreementId.Trim());
                }

                return item.Document.CreatedAt.HasValue &&
                       EnsureUtc(item.Document.CreatedAt.Value) > clearedAtUtc;
            })
            .ToList();

        _logger.LogInformation(
            "Dashboard clear-state filter retained {VisibleCount} of {BeforeCount} cards. Tracking rows: {TrackingCount}.",
            DashboardDocuments.Count,
            beforeCount,
            DocumentTrackingDocuments.Count);
    }

    // =====================================================
    // NORMALISE DATETIME TO UTC
    // =====================================================

    private static DateTime EnsureUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }

    // =====================================================
    // CHECK WHETHER DOCUMENT WAS SUCCESSFULLY ARCHIVED
    // =====================================================

    private static bool IsSavedInDocuWare(
        AdobeAgreementWorkflow workflow)
    {
        return workflow.IsArchived;
    }

    // =====================================================
    // GET DOCUWARE DOCUMENT IDS THAT MUST BE HIDDEN
    // =====================================================

    private static HashSet<string> GetArchivedDocumentIds(
        List<AdobeAgreementWorkflow> workflows)
    {
        var archivedIds = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var workflow in workflows)
        {
            if (!IsSavedInDocuWare(workflow))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(workflow.OriginalDocumentId))
            {
                archivedIds.Add(workflow.OriginalDocumentId.Trim());
            }

            if (!string.IsNullOrWhiteSpace(workflow.ArchivedDocumentId))
            {
                archivedIds.Add(workflow.ArchivedDocumentId.Trim());
            }
        }

        return archivedIds;
    }

    // =====================================================
    // BUILD ACTIVE DASHBOARD USING DOCUWARE + WORKFLOWS
    // =====================================================

    private void BuildDashboardFromDocuWareAndWorkflows(
        List<AdobeAgreementWorkflow> workflows,
        IReadOnlyDictionary<string, List<ActivityRecipient>> recipientStatusesByAgreement)
    {
        var archivedDocumentIds = GetArchivedDocumentIds(workflows);

        var latestWorkflowByDocument = workflows
            .Where(workflow =>
                !workflow.IsDeleted &&
                !string.IsNullOrWhiteSpace(workflow.OriginalDocumentId))
            .GroupBy(
                workflow => workflow.OriginalDocumentId!.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(workflow => workflow.UpdatedAtUtc)
                    .ThenByDescending(workflow => workflow.SentAtUtc)
                    .First(),
                StringComparer.OrdinalIgnoreCase);

        var displayedDocumentIds = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        DashboardDocuments = new();

        foreach (var document in DocuWareDocuments)
        {
            var documentId =
                document.Id.ToString(CultureInfo.InvariantCulture);

            displayedDocumentIds.Add(documentId);

            if (archivedDocumentIds.Contains(documentId))
            {
                continue;
            }

            latestWorkflowByDocument.TryGetValue(
                documentId,
                out var workflow);

            DashboardDocuments.Add(
                CreateDashboardDocument(
                    document,
                    workflow,
                    recipientStatusesByAgreement));
        }

        foreach (var workflow in workflows)
        {
            if (workflow.IsDeleted ||
                string.IsNullOrWhiteSpace(workflow.OriginalDocumentId))
            {
                continue;
            }

            var originalDocumentId =
                workflow.OriginalDocumentId.Trim();

            if (IsSavedInDocuWare(workflow) ||
                archivedDocumentIds.Contains(originalDocumentId))
            {
                continue;
            }

            if (!int.TryParse(
                originalDocumentId,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var documentId) ||
                documentId <= 0)
            {
                _logger.LogWarning(
                    "Workflow {WorkflowId} contains an invalid DocuWare document ID.",
                    workflow.Id);

                continue;
            }

            if (!displayedDocumentIds.Add(originalDocumentId))
            {
                continue;
            }

            var document = new DocuWareDocumentItem(
                documentId,
                CleanDisplayValue(
                    workflow.FileName,
                    255,
                    $"Document {documentId}"),
                workflow.SentAtUtc,
                workflow.UpdatedAtUtc);

            DashboardDocuments.Add(
                CreateDashboardDocument(
                    document,
                    workflow,
                    recipientStatusesByAgreement));
        }
    }

    // =====================================================
    // BUILD DASHBOARD WHEN DOCUWARE IS UNAVAILABLE
    // =====================================================

    private void BuildDashboardFromWorkflows(
        List<AdobeAgreementWorkflow> workflows,
        IReadOnlyDictionary<string, List<ActivityRecipient>> recipientStatusesByAgreement)
    {
        var archivedDocumentIds = GetArchivedDocumentIds(workflows);

        var displayedDocumentIds = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        DashboardDocuments = new();

        foreach (var workflow in workflows)
        {
            if (workflow.IsDeleted || IsSavedInDocuWare(workflow))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(workflow.OriginalDocumentId) ||
                !int.TryParse(
                    workflow.OriginalDocumentId,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var documentId) ||
                documentId <= 0)
            {
                _logger.LogWarning(
                    "Workflow {WorkflowId} contains an invalid DocuWare document ID.",
                    workflow.Id);

                continue;
            }

            var originalDocumentId = workflow.OriginalDocumentId.Trim();

            if (archivedDocumentIds.Contains(originalDocumentId) ||
                !displayedDocumentIds.Add(originalDocumentId))
            {
                continue;
            }

            var document = new DocuWareDocumentItem(
                documentId,
                CleanDisplayValue(
                    workflow.FileName,
                    255,
                    $"Document {documentId}"),
                workflow.SentAtUtc,
                workflow.UpdatedAtUtc);

            DashboardDocuments.Add(
                CreateDashboardDocument(
                    document,
                    workflow,
                    recipientStatusesByAgreement));
        }
    }

    // =====================================================
    // MAP DOCUWARE DOCUMENT + WORKFLOW STATUS
    // =====================================================

    private static DashboardDocumentItem CreateDashboardDocument(
        DocuWareDocumentItem document,
        AdobeAgreementWorkflow? workflow,
        IReadOnlyDictionary<string, List<ActivityRecipient>> recipientStatusesByAgreement)
    {
        if (workflow == null)
        {
            return new DashboardDocumentItem(
                document,
                "Uploaded",
                "uploaded",
                25,
                "Document uploaded and waiting to be sent for signature.",
                false,
                null,
                new List<ActivityRecipient>(),
                null);
        }

        var recipients = GetRecipientsForWorkflow(
            workflow,
            recipientStatusesByAgreement);

        var status = NormalizeWorkflowStatus(workflow.Status);

        var recipientStatusesAvailable =
            recipients.Count > 0 &&
            recipients.All(recipient =>
                !string.Equals(
                    recipient.Status,
                    "UNKNOWN",
                    StringComparison.OrdinalIgnoreCase));

        var allRecipientsSigned =
            recipients.Count > 0 &&
            recipients.All(recipient => recipient.IsSigned);

        var someRecipientsSigned =
            recipients.Any(recipient => recipient.IsSigned);

        var someRecipientsNotSigned =
            recipients.Any(recipient => !recipient.IsSigned);

        if (!string.Equals(
            status,
            "Failed",
            StringComparison.OrdinalIgnoreCase))
        {
            if (allRecipientsSigned)
            {
                status = IsSavedInDocuWare(workflow)
                    ? "Completed"
                    : "Signed";
            }
            else if (status == "Awaiting Signature" &&
                     someRecipientsSigned &&
                     someRecipientsNotSigned)
            {
                status = "In Progress";
            }

            if (status == "Completed" &&
                !IsSavedInDocuWare(workflow))
            {
                status = "Signed";
            }

            if (status == "Signed" &&
                IsSavedInDocuWare(workflow))
            {
                status = "Completed";
            }
        }

        int progress;

        if (status == "Signed" || status == "Completed")
        {
            progress = 100;
        }
        else if (recipientStatusesAvailable)
        {
            progress = (int)Math.Round(
                recipients.Count(recipient => recipient.IsSigned) *
                100d / recipients.Count,
                MidpointRounding.AwayFromZero);
        }
        else
        {
            progress = status switch
            {
                "Uploaded" => 0,
                "Authoring" => 10,
                "Awaiting Signature" => 20,
                "In Progress" => 35,
                "Failed" => 0,
                _ => 0
            };
        }

        var description = status switch
        {
            "Uploaded" =>
                "Document uploaded and waiting to be sent for signature.",

            "Authoring" =>
                "The agreement was created in Adobe, but the automatic send has not been confirmed. Use the retry action below to send this existing agreement; do not create a duplicate.",

            "Awaiting Signature" =>
                "The agreement has been sent to Adobe Sign and is waiting for the recipients to sign.",

            "In Progress" =>
                "The agreement has been sent to Adobe Sign. At least one recipient has signed and the remaining recipients still need to sign.",

            "Signed" =>
                GetSignedWorkflowDescription(workflow),

            "Completed" =>
                "All recipients have signed and the document has been successfully archived in DocuWare.",

            "Failed" =>
                !string.IsNullOrWhiteSpace(workflow.DocuWareArchiveError)
                    ? CleanDisplayValue(
                        workflow.DocuWareArchiveError,
                        MaxDashboardMessageLength,
                        "The document-saving process failed.")
                    : !string.IsNullOrWhiteSpace(workflow.FailureMessage)
                        ? CleanDisplayValue(
                            workflow.FailureMessage,
                            MaxDashboardMessageLength,
                            "The signing or document-saving process failed.")
                        : "The signing or document-saving process failed.",

            _ =>
                "Document uploaded and waiting to be sent for signature."
        };

        if (allRecipientsSigned &&
            !IsSavedInDocuWare(workflow) &&
            status == "Signed")
        {
            description =
                "All recipients have signed. The signed PDF is waiting to be saved in the File Cabinet and archived in DocuWare.";
        }

        return new DashboardDocumentItem(
            document,
            status,
            status.ToLowerInvariant().Replace(" ", "-"),
            progress,
            description,
            true,
            workflow.AgreementId,
            recipients,
            workflow.SentAtUtc)
        {
            WorkflowUpdatedAtUtc = workflow.UpdatedAtUtc,

            WorkflowId = workflow.Id,

            CanPreviewSignedPdf =
                workflow.IsAvailableInFileCabinet &&
                !string.IsNullOrWhiteSpace(workflow.SignedPdfPath),

            CanDeleteFromDocuWare = true
        };
    }

    // =====================================================
    // SIGNED WORKFLOW DESCRIPTION
    // =====================================================

    private static string GetSignedWorkflowDescription(
        AdobeAgreementWorkflow workflow)
    {
        if (workflow.IsAvailableInFileCabinet)
        {
            if (string.Equals(
                workflow.DocuWareArchiveStatus,
                "Failed",
                StringComparison.OrdinalIgnoreCase))
            {
                return "The agreement is signed and its PDF is saved locally, but the DocuWare save failed. Please retry from the File Cabinet.";
            }

            if (string.Equals(
                workflow.DocuWareArchiveStatus,
                "Processing",
                StringComparison.OrdinalIgnoreCase))
            {
                return "The agreement is signed. The signed PDF is being saved to DocuWare.";
            }

            return "Adobe Sign confirms that the agreement is signed and the PDF is saved locally. Choose Save to DocuWare to complete the process.";
        }

        return "Adobe Sign confirms that the agreement is signed. The signed PDF is waiting to be saved in the File Cabinet and then archived in DocuWare.";
    }

    // =====================================================
    // NORMALISE ADOBE SIGN / APPLICATION STATUS
    // =====================================================

    private static string NormalizeWorkflowStatus(string? value)
    {
        return value?.Trim().ToUpperInvariant() switch
        {
            "UPLOADED" => "Uploaded",
            "AUTHORING" => "Authoring",
            "PREPARING IN ADOBE" => "Authoring",
            "DRAFT" => "Authoring",
            "CREATED" => "Authoring",
            "DOCUMENTS_NOT_YET_PROCESSED" => "Authoring",
            "AWAITING SIGNATURE" => "Awaiting Signature",
            "OUT_FOR_SIGNATURE" => "Awaiting Signature",
            "OUT_FOR_SIGNING" => "Awaiting Signature",
            "SENT" => "Awaiting Signature",
            "IN PROGRESS" => "In Progress",
            "IN_PROCESS" => "In Progress",
            "AGREEMENT_VIEWED" => "In Progress",
            "SIGNED" => "Signed",
            "SIGNATURE COMPLETED" => "Signed",
            "PROCESSING SIGNED PDF" => "Signed",
            "COMPLETED" => "Completed",
            "COMPLETE" => "Completed",
            "FAILED" => "Failed",
            "CANCELLED" => "Failed",
            "CANCELED" => "Failed",
            "EXPIRED" => "Failed",
            "ABORTED" => "Failed",
            "REJECTED" => "Failed",
            _ => "Awaiting Signature"
        };
    }

    // =====================================================
    // LOAD LIVE RECIPIENT STATUSES FROM ADOBE
    // =====================================================

    private async Task<Dictionary<string, List<ActivityRecipient>>>
        LoadRecipientStatusesAsync(
            string userId,
            List<AdobeAgreementWorkflow> workflows,
            CancellationToken cancellationToken)
    {
        var result =
            new Dictionary<string, List<ActivityRecipient>>(
                StringComparer.OrdinalIgnoreCase);

        var workflowsToRefresh = workflows
            .Where(workflow =>
                !workflow.IsDeleted &&
                !IsSavedInDocuWare(workflow) &&
                IsSafeIdentifier(
                    workflow.AgreementId,
                    MaxAgreementIdLength))
            .Take(MaxRecipientRefreshWorkflows)
            .ToList();

        if (workflowsToRefresh.Count == 0)
        {
            return result;
        }

        AdobeStoredToken adobeToken;

        try
        {
            adobeToken =
                await _adobeUserTokenService.GetValidTokenAsync(
                    userId,
                    cancellationToken);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Could not retrieve an Adobe token to refresh recipient statuses. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            return result;
        }

        if (adobeToken == null ||
            !IsSafeAccessToken(adobeToken.AccessToken) ||
            !IsSafeIdentifier(adobeToken.ApiAccessPoint, 2048))
        {
            _logger.LogWarning(
                "Adobe token or API access point is unavailable while refreshing recipient statuses.");

            return result;
        }

        foreach (var workflow in workflowsToRefresh)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var liveStatuses =
                    await _adobeSignService.GetAgreementRecipientStatusesAsync(
                        workflow.AgreementId!,
                        adobeToken.AccessToken!,
                        adobeToken.ApiAccessPoint!,
                        cancellationToken);

                result[workflow.AgreementId!] =
                    GetActivityRecipients(workflow, liveStatuses);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Could not refresh recipient statuses for a workflow. Exception type: {ExceptionType}. Stored recipient details will be displayed.",
                    ex.GetType().Name);
            }
        }

        return result;
    }

    // =====================================================
    // GET RECIPIENTS FOR A WORKFLOW
    // =====================================================

    private static List<ActivityRecipient> GetRecipientsForWorkflow(
        AdobeAgreementWorkflow workflow,
        IReadOnlyDictionary<string, List<ActivityRecipient>> recipientStatusesByAgreement)
    {
        if (!string.IsNullOrWhiteSpace(workflow.AgreementId) &&
            recipientStatusesByAgreement.TryGetValue(
                workflow.AgreementId,
                out var recipients))
        {
            return recipients;
        }

        return GetActivityRecipients(workflow);
    }

    // =====================================================
    // READ STORED RECIPIENT JSON SAFELY
    // =====================================================

    private static List<AdobeSignRecipient> ReadStoredRecipients(
        string? recipientsJson)
    {
        if (string.IsNullOrWhiteSpace(recipientsJson) ||
            recipientsJson.Length > MaxRecipientsJsonLength)
        {
            return new List<AdobeSignRecipient>();
        }

        try
        {
            var recipients =
                JsonSerializer.Deserialize<List<AdobeSignRecipient>>(
                    recipientsJson,
                    JsonOptions);

            if (recipients == null)
            {
                return new List<AdobeSignRecipient>();
            }

            return recipients
                .Take(MaxStoredRecipients)
                .Where(recipient => recipient != null)
                .Select(recipient => new AdobeSignRecipient
                {
                    Name = CleanDisplayValue(
                        recipient.Name,
                        MaxRecipientNameLength,
                        string.Empty),

                    Email = CleanDisplayValue(
                        recipient.Email,
                        MaxRecipientEmailLength,
                        string.Empty)
                })
                .ToList();
        }
        catch (JsonException)
        {
            return new List<AdobeSignRecipient>();
        }
    }

    // =====================================================
    // DESERIALISE RECIPIENTS AND APPLY LIVE STATUS
    // =====================================================

    private static List<ActivityRecipient> GetActivityRecipients(
        AdobeAgreementWorkflow workflow,
        IEnumerable<AdobeSignRecipientStatus>? liveStatuses = null)
    {
        var savedRecipients =
            ReadStoredRecipients(workflow.RecipientsJson);

        if (savedRecipients.Count == 0)
        {
            savedRecipients.Add(new AdobeSignRecipient
            {
                Name = CleanDisplayValue(
                    workflow.SignerName,
                    MaxRecipientNameLength,
                    "Not assigned"),

                Email = CleanDisplayValue(
                    workflow.SignerEmail,
                    MaxRecipientEmailLength,
                    string.Empty)
            });
        }

        var liveByEmail =
            (liveStatuses ?? Enumerable.Empty<AdobeSignRecipientStatus>())
                .Where(x =>
                    !string.IsNullOrWhiteSpace(x.Email) &&
                    x.Email.Length <= MaxRecipientEmailLength)
                .GroupBy(
                    x => x.Email.Trim(),
                    StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.First(),
                    StringComparer.OrdinalIgnoreCase);

        return savedRecipients
            .Take(MaxStoredRecipients)
            .Where(x =>
                !string.IsNullOrWhiteSpace(x.Email) ||
                !string.IsNullOrWhiteSpace(x.Name))
            .Select(saved =>
            {
                var email = CleanDisplayValue(
                    saved.Email,
                    MaxRecipientEmailLength,
                    string.Empty);

                liveByEmail.TryGetValue(email, out var live);

                var rawStatus = CleanDisplayValue(
                    live?.Status,
                    MaxRecipientStatusLength,
                    "UNKNOWN");

                var name =
                    !string.IsNullOrWhiteSpace(saved.Name)
                        ? CleanDisplayValue(
                            saved.Name,
                            MaxRecipientNameLength,
                            "Recipient")
                        : CleanDisplayValue(
                            live?.Name,
                            MaxRecipientNameLength,
                            "Recipient");

                return new ActivityRecipient(
                    name,
                    email,
                    rawStatus,
                    GetRecipientStatusLabel(rawStatus),
                    IsRecipientSigned(rawStatus));
            })
            .ToList();
    }

    // =====================================================
    // CHECK WHETHER A RECIPIENT SIGNED
    // =====================================================

    private static bool IsRecipientSigned(string? status)
    {
        var normalized = status?.Trim();

        return
            string.Equals(normalized, "COMPLETED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "SIGNED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "APPROVED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "WAITING_FOR_OTHERS", StringComparison.OrdinalIgnoreCase);
    }

    // =====================================================
    // RECIPIENT STATUS LABEL
    // =====================================================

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
}

// =====================================================
// DASHBOARD VIEW MODELS
// =====================================================

public record DashboardDocumentItem(
    DocuWareDocumentItem Document,
    string Status,
    string StatusClass,
    int Progress,
    string Description,
    bool HasWorkflow,
    string? AgreementId,
    List<ActivityRecipient> Recipients,
    DateTime? SentAtUtc)
{
    public DateTime? WorkflowUpdatedAtUtc { get; init; }

    public DateTime? UploadedAtUtc =>
        Document.CreatedAt ?? SentAtUtc;

    public DateTime? LastModifiedAtUtc =>
        Document.LastModified ?? WorkflowUpdatedAtUtc;

    // Database ID of the Adobe agreement workflow.
    public int? WorkflowId { get; init; }

    // True only when a signed PDF is saved locally.
    public bool CanPreviewSignedPdf { get; init; }

    // True only when Document.Id represents a real DocuWare ID.
    // False when the ID is only a workflow ID used for display.
    public bool CanDeleteFromDocuWare { get; init; } = true;

    public bool CanManageSignatures =>
        HasWorkflow &&
        !string.IsNullOrWhiteSpace(AgreementId) &&
        (
            string.Equals(
                Status,
                "Awaiting Signature",
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                Status,
                "In Progress",
                StringComparison.OrdinalIgnoreCase)
        );
}

public record ActivityRecipient(
    string Name,
    string Email,
    string Status,
    string StatusLabel,
    bool IsSigned);

public record ActivityItem(
    string Name,
    string Status,
    string StatusClass,
    DateTime SentAt,
    string DateLabel,
    int Progress,
    string FinalStep,
    List<ActivityRecipient> Recipients,
    string SearchText);