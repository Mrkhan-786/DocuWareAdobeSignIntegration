using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;
using DocuWareAdobeSignIntegration.Services;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Pages.Signing;

[Authorize]
[RequestSizeLimit(12 * 1024 * 1024)]
[RequestFormLimits(
    MultipartBodyLengthLimit = 12 * 1024 * 1024,
    ValueLengthLimit = 16 * 1024,
    ValueCountLimit = 256,
    KeyLengthLimit = 256)]
public class SendForSignatureModel : PageModel
{
    private const long MaxFileSize = 10 * 1024 * 1024;
    private const int MaxSigners = 10;
    private const int MaxPlacedFields = 500;
    private const int MaxLayoutPages = 1000;
    private const int MaxFileNameLength = 255;
    private const int MaxPendingDraftBytes = 256 * 1024;
    private const int MaxExternalIdLength = 256;
    private const int MaxAdobeAgreementIdLength = 128;
    private const int PendingUploadLifetimeHours = 24;
    private const double PageBoxTolerance = 0.01d;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 16
    };

    private static readonly object SubmissionLocksSync = new();
    private static readonly Dictionary<string, SubmissionLockEntry> SubmissionLocks =
        new(StringComparer.Ordinal);

    private readonly DocuWareDocumentService _docuWareDocumentService;
    private readonly DocuWareOAuthTokenService _docuWareOAuthTokenService;
    private readonly AdobeSignService _adobeSignService;
    private readonly AdobeUserTokenService _adobeUserTokenService;
    private readonly DocumentLayoutService _documentLayoutService;
    private readonly ApplicationDbContext _dbContext;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SendForSignatureModel> _logger;
    private readonly IWebHostEnvironment _environment;
    private readonly IDataProtector _pendingUploadProtector;
    private readonly IDataProtector _pendingDraftProtector;
    private readonly IDataProtector _submissionMarkerProtector;

    public SendForSignatureModel(
        DocuWareDocumentService docuWareDocumentService,
        DocuWareOAuthTokenService docuWareOAuthTokenService,
        AdobeSignService adobeSignService,
        AdobeUserTokenService adobeUserTokenService,
        DocumentLayoutService documentLayoutService,
        ApplicationDbContext dbContext,
        IConfiguration configuration,
        ILogger<SendForSignatureModel> logger,
        IWebHostEnvironment environment,
        IDataProtectionProvider dataProtectionProvider)
    {
        _docuWareDocumentService = docuWareDocumentService
            ?? throw new ArgumentNullException(nameof(docuWareDocumentService));
        _docuWareOAuthTokenService = docuWareOAuthTokenService
            ?? throw new ArgumentNullException(nameof(docuWareOAuthTokenService));
        _adobeSignService = adobeSignService
            ?? throw new ArgumentNullException(nameof(adobeSignService));
        _adobeUserTokenService = adobeUserTokenService
            ?? throw new ArgumentNullException(nameof(adobeUserTokenService));
        _documentLayoutService = documentLayoutService
            ?? throw new ArgumentNullException(nameof(documentLayoutService));
        _dbContext = dbContext
            ?? throw new ArgumentNullException(nameof(dbContext));
        _configuration = configuration
            ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));
        _environment = environment
            ?? throw new ArgumentNullException(nameof(environment));

        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _pendingUploadProtector = dataProtectionProvider.CreateProtector(
            "DocuWareAdobeSignIntegration.PendingSigningUploads.v1");
        _pendingDraftProtector = dataProtectionProvider.CreateProtector(
            "DocuWareAdobeSignIntegration.PendingSigningDrafts.v1");
        _submissionMarkerProtector = dataProtectionProvider.CreateProtector(
            "DocuWareAdobeSignIntegration.PendingSigningSubmissionMarkers.v1");
    }

    // STEP 1: PDF UPLOAD
    [BindProperty]
    [StringLength(32)]
    public string? PendingUploadToken { get; set; }

    [BindProperty]
    [StringLength(MaxFileNameLength)]
    public string? PendingUploadFileName { get; set; }

    [BindProperty]
    public IFormFile? UploadedFile { get; set; }

    // STEP 2: DOCUMENT LAYOUT
    [BindProperty]
    public Guid? DocumentLayoutId { get; set; }

    public DocumentLayout? SelectedLayout { get; private set; }

    public bool HasConfiguredLayout =>
        SelectedLayout?.Fields != null && SelectedLayout.Fields.Count > 0;

    // STEP 3: SIGNERS
    [BindProperty]
    [Range(1, MaxSigners)]
    public int SignerCount { get; set; } = 1;

    [BindProperty]
    public List<SignerFormInput> Signers { get; set; } = new();

    [BindProperty]
    [Required(ErrorMessage = "Choose a signing order.")]
    [StringLength(16)]
    public string SigningOrderMode { get; set; } = "Sequential";

    // Backward compatibility with the previous single-signer form.
    [BindProperty]
    [StringLength(200)]
    public string? SignerName { get; set; }

    [BindProperty]
    [StringLength(320)]
    public string? SignerEmail { get; set; }

    // STEP 4: EMAIL INFORMATION
    [BindProperty]
    [StringLength(200, ErrorMessage = "The email subject cannot exceed 200 characters.")]
    public string EmailSubject { get; set; } = "Please sign this document";

    [BindProperty]
    [StringLength(4000, ErrorMessage = "The message cannot exceed 4,000 characters.")]
    public string? Message { get; set; }

    // PAGE MESSAGES
    public string? ErrorMessage { get; set; }
    public string? SuccessMessage { get; set; }
    public string? UploadedDocumentId { get; set; }
    public string? AgreementId { get; set; }

    // GET: LOAD PAGE OR RESTORE SIGNING DRAFT
    public async Task<IActionResult> OnGetAsync(
        string? draftToken,
        CancellationToken cancellationToken)
    {
        ApplySecurityHeaders();
        CleanupExpiredTemporaryFiles();
        ErrorMessage = GetSafeQueryError(Request.Query["error"].ToString());

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(draftToken))
        {
            InitialiseDefaultSigner();
            return Page();
        }

        if (!Guid.TryParseExact(draftToken, "N", out _))
        {
            ErrorMessage = "The signing session is invalid. Please upload the PDF again.";
            InitialiseDefaultSigner();
            return Page();
        }

        try
        {
            var draft = await LoadPendingSigningDraftAsync(
                userId,
                draftToken,
                cancellationToken);

            if (draft == null)
            {
                ErrorMessage = "Your signing session has expired or is unavailable. Please upload the PDF again.";
                InitialiseDefaultSigner();
                return Page();
            }

            PendingUploadToken = draft.UploadToken;
            PendingUploadFileName = draft.FileName;
            DocumentLayoutId = draft.DocumentLayoutId;
            Signers = draft.Signers.Select(x => new SignerFormInput
            {
                Name = x.Name,
                Email = x.Email,
                DateFieldValue = null
            }).ToList();

            if (Signers.Count == 0)
            {
                InitialiseDefaultSigner();
            }
            else
            {
                SignerCount = Signers.Count;
            }

            SigningOrderMode = draft.SigningOrderMode;
            EmailSubject = draft.EmailSubject;
            Message = draft.Message;

            var restoredPdf = await LoadPendingUploadAsync(
                userId,
                draft.UploadToken,
                cancellationToken);

            if (restoredPdf == null)
            {
                ErrorMessage = "Your uploaded PDF has expired or is unavailable. Please upload the document again.";
                PendingUploadToken = null;
                PendingUploadFileName = null;
                DocumentLayoutId = null;
                SelectedLayout = null;
                EnsureSignerForRedisplay();
                return Page();
            }

            SelectedLayout = await _documentLayoutService.GetLayoutAsync(
                draft.DocumentLayoutId,
                cancellationToken);

            if (SelectedLayout == null)
            {
                ErrorMessage = "The saved document layout could not be found. Please configure the PDF layout again.";
                DocumentLayoutId = null;
            }

            // Restored values should take precedence over ModelState values.
            ModelState.Clear();
            return Page();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Signing draft restoration failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            ErrorMessage = "The signing session could not be restored. Please upload the PDF again.";
            InitialiseDefaultSigner();
            return Page();
        }
    }

    private void InitialiseDefaultSigner()
    {
        SigningOrderMode = "Sequential";
        SignerCount = 1;
        Signers = new List<SignerFormInput> { new() };
    }

    // CONFIGURE FIELDS ON PDF
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> OnPostConfigureFieldsAsync(
        CancellationToken cancellationToken)
    {
        ApplySecurityHeaders();
        CleanupExpiredTemporaryFiles();
        ErrorMessage = null;

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            ErrorMessage = "Your session could not be identified. Please sign in again.";
            EnsureSignerForRedisplay();
            return Page();
        }

        try
        {
            using var submissionLock = await AcquireSubmissionLockAsync(
                userId,
                cancellationToken);

            PrepareSignerCollection();
            ValidateSignerDetails();
            ValidateSigningOrder();
            ValidateEmailDetails(requireSubject: false);

            if (!ModelState.IsValid)
            {
                LogModelStateErrors();
                EnsureSignerForRedisplay();
                return Page();
            }

            var upload = await PreserveOrRestorePdfAsync(userId, cancellationToken);
            if (upload.Bytes == null)
            {
                ErrorMessage = "Please upload a valid PDF document before configuring fields.";
                EnsureSignerForRedisplay();
                return Page();
            }

            PendingUploadToken = upload.Token;
            PendingUploadFileName = upload.FileName;
            ModelState.Remove(nameof(PendingUploadToken));
            ModelState.Remove(nameof(PendingUploadFileName));

            var layout = await _documentLayoutService.GetLayoutByTemplateNameAsync(
                upload.FileName,
                cancellationToken);

            if (layout == null)
            {
                await using var pdfStream = new MemoryStream(upload.Bytes, writable: false);
                var formFile = new FormFile(
                    pdfStream,
                    0,
                    pdfStream.Length,
                    "UploadedFile",
                    upload.FileName)
                {
                    Headers = new HeaderDictionary(),
                    ContentType = "application/pdf"
                };

                layout = await _documentLayoutService.CreateLayoutAsync(
                    formFile,
                    userId,
                    cancellationToken);
            }
            else
            {
                await VerifyTemplatePdfMatchesAsync(
                    layout,
                    upload.Bytes,
                    cancellationToken);
            }

            DocumentLayoutId = layout.Id;
            SelectedLayout = await _documentLayoutService.GetLayoutAsync(
                layout.Id,
                cancellationToken);

            if (SelectedLayout == null)
            {
                throw new InvalidOperationException("The document layout could not be loaded.");
            }

            var draft = CreatePendingSigningDraft(
                userId,
                upload.Token,
                upload.FileName,
                layout.Id);

            await SavePendingSigningDraftAsync(userId, draft, cancellationToken);

            var designerUrl =
                $"/DocumentLayouts/Designer/{layout.Id}" +
                $"?returnToken={Uri.EscapeDataString(upload.Token)}";

            return LocalRedirect(designerUrl);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "PDF field configuration failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            ErrorMessage = "The document could not be prepared for field configuration. Please try again.";
            EnsureSignerForRedisplay();
            return Page();
        }
    }

    // CREATE AND SEND ADOBE AGREEMENT
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        ApplySecurityHeaders();
        CleanupExpiredTemporaryFiles();
        ErrorMessage = null;
        SuccessMessage = null;
        UploadedDocumentId = null;
        AgreementId = null;

        var userId = GetCurrentUserId();
        if (userId == null)
        {
            ErrorMessage = "Your session could not be identified. Please sign in again.";
            EnsureSignerForRedisplay();
            return Page();
        }

        byte[]? pdfBytes = null;
        var fileName = string.Empty;
        AdobeAgreementWorkflow? workflow = null;
        var workflowSaved = false;
        IDisposable? submissionLock = null;

        try
        {
            // Serialises requests for the same user in this application process.
            submissionLock = await AcquireSubmissionLockAsync(userId, cancellationToken);

            // A completed/created agreement consumes this signing draft token.
            // This blocks a browser double-submit from creating a second agreement.
            if (HasRecentSubmissionMarker(userId, PendingUploadToken))
            {
                TempData["ConfirmSendError"] =
                    "This signing session has already been submitted or used to create an agreement. Check the Dashboard and Adobe Sign before starting a new request.";
                return RedirectToPage("/Index");
            }

            var upload = await PreserveOrRestorePdfAsync(userId, cancellationToken);
            pdfBytes = upload.Bytes;
            fileName = upload.FileName;
            PendingUploadToken = upload.Token;
            PendingUploadFileName = upload.FileName;

            if (pdfBytes == null || !IsPdfContent(pdfBytes))
            {
                ModelState.AddModelError(nameof(UploadedFile), "A valid PDF document is required.");
                EnsureSignerForRedisplay();
                return Page();
            }

            PrepareSignerCollection();
            ValidateSignerDetails();
            ValidateSigningOrder();
            ValidateEmailDetails(requireSubject: true);

            if (Signers.Count < 1 || Signers.Count > MaxSigners)
            {
                ModelState.AddModelError(nameof(Signers), $"Choose between 1 and {MaxSigners} signers.");
            }

            if (!DocumentLayoutId.HasValue || DocumentLayoutId.Value == Guid.Empty)
            {
                ModelState.AddModelError(
                    nameof(DocumentLayoutId),
                    "Configure the document fields before creating the agreement.");
            }

            SelectedLayout = DocumentLayoutId.HasValue
                ? await _documentLayoutService.GetLayoutAsync(DocumentLayoutId.Value, cancellationToken)
                : null;

            if (SelectedLayout == null)
            {
                ModelState.AddModelError(
                    nameof(DocumentLayoutId),
                    "The configured document layout could not be found. Please configure the PDF again.");
            }
            else
            {
                if (!SelectedLayout.IsActive)
                {
                    ModelState.AddModelError(
                        nameof(DocumentLayoutId),
                        "This document layout is inactive. Please select or configure an active layout.");
                }

                if (!string.Equals(
                    SelectedLayout.TemplateKey,
                    fileName.Trim().ToLowerInvariant(),
                    StringComparison.OrdinalIgnoreCase))
                {
                    ModelState.AddModelError(
                        nameof(DocumentLayoutId),
                        "The selected layout does not match the uploaded PDF filename.");
                }

                await VerifyTemplatePdfMatchesAsync(
                    SelectedLayout,
                    pdfBytes,
                    cancellationToken);
            }

            if (!ModelState.IsValid || SelectedLayout == null)
            {
                LogModelStateErrors();
                EnsureSignerForRedisplay();
                return Page();
            }

            var recipients = Signers.Select(signer => new AdobeSignRecipient
            {
                Name = signer.Name.Trim(),
                Email = signer.Email.Trim()
            }).ToList();

            var placedFields = BuildPlacedFields(SelectedLayout, recipients.Count);
            ValidatePlacedFields(placedFields, recipients.Count);

            var firstSigner = recipients[0];

            // DOCUWARE AUTHENTICATION
            var docuWareAccessToken = await _docuWareOAuthTokenService.GetValidAccessTokenAsync(
                userId,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(docuWareAccessToken))
            {
                throw new InvalidOperationException("A valid DocuWare access token could not be obtained.");
            }

            // ADOBE SIGN AUTHENTICATION
            var adobeToken = await _adobeUserTokenService.GetValidTokenAsync(
                userId,
                cancellationToken);

            var adobeAccessToken = adobeToken?.AccessToken;
            var adobeApiAccessPoint = adobeToken?.ApiAccessPoint;

            if (string.IsNullOrWhiteSpace(adobeAccessToken) ||
                string.IsNullOrWhiteSpace(adobeApiAccessPoint))
            {
                throw new InvalidOperationException("The Adobe Sign connection is incomplete.");
            }

            // CONFIGURED DOCUWARE CABINET
            var configuredFileCabinetId = _configuration["DocuWare:FileCabinetId"];
            if (string.IsNullOrWhiteSpace(configuredFileCabinetId) ||
                !IsSafeExternalIdentifier(configuredFileCabinetId, MaxExternalIdLength))
            {
                throw new InvalidOperationException("The DocuWare file cabinet configuration is invalid.");
            }

            var fileCabinetId = configuredFileCabinetId.Trim();

            // DOCUWARE INDEX FIELDS
            var indexFields = new Dictionary<string, string>
            {
                ["RECIPIENT_NAME"] = firstSigner.Name,
                ["REQUESTED_BY"] = userId,
                ["EMAIL_SUBJECT"] = EmailSubject.Trim(),
                ["EMAIL_MESSAGE"] = Message?.Trim() ?? string.Empty
            };

            // UPLOAD ORIGINAL PDF TO DOCUWARE
            string uploadedDocumentId;
            await using (var docuWarePdfStream = new MemoryStream(pdfBytes, writable: false))
            {
                var documentIdResult = await _docuWareDocumentService.UploadOriginalDocumentAsync(
                    docuWarePdfStream,
                    fileName,
                    docuWareAccessToken,
                    indexFields,
                    cancellationToken);

                uploadedDocumentId = ValidateExternalIdentifier(
                    documentIdResult,
                    "DocuWare document ID");
            }

            UploadedDocumentId = uploadedDocumentId;

            // DOCUWARE SECTION ID
            var sectionId = ValidateExternalIdentifier(
                await _docuWareDocumentService.GetDocumentSectionIdAsync(
                    uploadedDocumentId,
                    docuWareAccessToken,
                    cancellationToken),
                "DocuWare section ID");

            // CREATE ADOBE AGREEMENT
            AdobeSignAgreementResult? agreementResult;
            try
            {
                await using var adobePdfStream = new MemoryStream(pdfBytes, writable: false);
                agreementResult = await _adobeSignService.SendForSignatureAsync(
                    adobePdfStream,
                    fileName,
                    recipients,
                    EmailSubject.Trim(),
                    Message?.Trim(),
                    SigningOrderMode,
                    placedFields,
                    adobeAccessToken,
                    adobeApiAccessPoint,
                    cancellationToken);
            }
            catch (AdobeAgreementCreatedException createdException)
            {
                var agreementIdFromException = ValidateExternalIdentifier(
                    createdException.AgreementId,
                    "Adobe agreement ID",
                    MaxAdobeAgreementIdLength);

                AgreementId = agreementIdFromException;
                await MarkSubmissionConsumedAsync(userId, PendingUploadToken);
                workflow = CreateWorkflow(
                    userId,
                    fileCabinetId,
                    sectionId,
                    uploadedDocumentId,
                    fileName,
                    recipients,
                    placedFields,
                    agreementIdFromException,
                    createdException.AdobeStatus);

                await SaveWorkflowAndAuditAsync(workflow, userId, CancellationToken.None);
                workflowSaved = true;
                throw;
            }

            var createdAgreementId = ValidateExternalIdentifier(
                agreementResult?.AgreementId,
                "Adobe agreement ID",
                MaxAdobeAgreementIdLength);
            AgreementId = createdAgreementId;
            await MarkSubmissionConsumedAsync(userId, PendingUploadToken);

            // PERSIST THE WORKFLOW BEFORE SENDING THE AGREEMENT
            workflow = CreateWorkflow(
                userId,
                fileCabinetId,
                sectionId,
                uploadedDocumentId,
                fileName,
                recipients,
                placedFields,
                createdAgreementId,
                agreementResult?.Status);

            await SaveWorkflowAndAuditAsync(workflow, userId, cancellationToken);
            workflowSaved = true;

            // SEND THE EXISTING ADOBE AGREEMENT
            var adobeStatus = await _adobeSignService.SendAgreementForSignatureAsync(
                createdAgreementId,
                adobeAccessToken,
                adobeApiAccessPoint,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(adobeStatus) ||
                adobeStatus.Length > 64 ||
                ContainsControlCharacters(adobeStatus))
            {
                throw new InvalidOperationException("Adobe Sign returned an invalid agreement status.");
            }

            adobeStatus = adobeStatus.Trim().ToUpperInvariant();
            var agreementWasSent = adobeStatus is
                "IN_PROCESS" or
                "OUT_FOR_SIGNATURE" or
                "OUT_FOR_SIGNING" or
                "AGREEMENT_VIEWED" or
                "SIGNED" or
                "COMPLETED";

            if (!agreementWasSent)
            {
                throw new InvalidOperationException("Adobe Sign did not confirm that the agreement was sent.");
            }

            var previousStatus = workflow.Status;
            workflow.Status = MapInitialWorkflowStatus(adobeStatus);
            workflow.UpdatedAtUtc = DateTime.UtcNow;
            workflow.FailureMessage = null;

            AuditTrailWriter.Record(
                _dbContext,
                workflow,
                "AgreementSent",
                $"Adobe Sign accepted the agreement for delivery to {recipients.Count} recipient(s).",
                AuditTrailWriter.GetActorName(User),
                "Application",
                actorUserId: userId,
                previousStatus: previousStatus,
                newStatus: workflow.Status);

            await _dbContext.SaveChangesAsync(cancellationToken);

            // Remove the temporary PDF and draft only after Adobe confirms sending.
            await DeletePendingUploadAsync(userId, PendingUploadToken);
            PendingUploadToken = null;
            PendingUploadFileName = null;
            ModelState.Remove(nameof(PendingUploadToken));
            ModelState.Remove(nameof(PendingUploadFileName));

            TempData["ConfirmSendSuccess"] =
                "The document was accepted by Adobe Acrobat Sign and submitted for signature.";

            return RedirectToPage("/Index");
        }
        catch (Exception ex) when (workflowSaved && ex is not OperationCanceledException)
        {
            _logger.LogError(
                "Post-creation agreement processing failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            await RecordAgreementSendFailureAsync(AgreementId, userId);

            TempData["ConfirmSendError"] =
                "The agreement was created and saved, but subsequent processing could not be confirmed. Do not submit it again until you have checked the Dashboard and Adobe Sign.";

            return RedirectToPage("/Index");
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(
                "Database persistence failed during signing submission. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            ErrorMessage =
                "The Adobe agreement may have been created, but its workflow record could not be saved. Check Adobe Sign and DocuWare before trying again.";
            EnsureSignerForRedisplay();
            return Page();
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(
                "An external service denied a signing operation. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            ErrorMessage =
                "Access was denied by DocuWare or Adobe Sign. Reconnect the relevant account and check both services before retrying.";
            EnsureSignerForRedisplay();
            return Page();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Signature submission was cancelled by the request or client.");

            if (workflowSaved)
            {
                TempData["ConfirmSendError"] =
                    "The agreement was created and saved, but processing was interrupted. Do not submit it again until you have checked the Dashboard and Adobe Sign.";
                return RedirectToPage("/Index");
            }

            ErrorMessage =
                "The submission was interrupted. Check DocuWare and Adobe Sign before trying again, because an external service may already have received the document.";
            EnsureSignerForRedisplay();
            return Page();
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(
                "Signing submission validation or service operation failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            ErrorMessage =
                "The signing request could not be completed. Check the selected PDF, layout, and connected accounts, then check DocuWare and Adobe Sign before retrying.";
            EnsureSignerForRedisplay();
            return Page();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Unexpected signing submission failure. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            ErrorMessage =
                "An unexpected error occurred. Check DocuWare and Adobe Sign before retrying to avoid duplicate uploads or agreements.";
            EnsureSignerForRedisplay();
            return Page();
        }
        finally
        {
            submissionLock?.Dispose();
        }
    }

    // BUILD VISUAL FIELDS FROM THE SAVED LAYOUT
    private static List<AdobeSignPlacedField> BuildPlacedFields(
        DocumentLayout layout,
        int recipientCount)
    {
        ArgumentNullException.ThrowIfNull(layout);

        if (recipientCount < 1 || recipientCount > MaxSigners)
        {
            throw new InvalidOperationException("The agreement has an invalid signer count.");
        }

        if (layout.Pages == null || layout.Fields == null ||
            layout.Pages.Count == 0 || layout.Pages.Count > MaxLayoutPages ||
            layout.Fields.Count == 0 || layout.Fields.Count > MaxPlacedFields)
        {
            throw new InvalidOperationException("The document layout has invalid or excessive page or field data.");
        }

        var pages = new Dictionary<int, DocumentLayoutPage>();
        foreach (var page in layout.Pages)
        {
            if (page == null || page.PageNumber < 1 || page.PageNumber > MaxLayoutPages ||
                !pages.TryAdd(page.PageNumber, page))
            {
                throw new InvalidOperationException("The document layout contains an invalid or duplicate page.");
            }
        }

        var result = new List<AdobeSignPlacedField>(layout.Fields.Count);
        foreach (var field in layout.Fields)
        {
            if (field == null || !pages.TryGetValue(field.PageNumber, out var page))
            {
                throw new InvalidOperationException("A document field references an invalid PDF page.");
            }

            if (field.SignerNumber < 1 || field.SignerNumber > recipientCount)
            {
                throw new InvalidOperationException("A document field is assigned to an invalid signer.");
            }

            result.Add(new AdobeSignPlacedField
            {
                FieldName = field.FieldName,
                FieldType = field.FieldType,
                SignerNumber = field.SignerNumber,
                PageNumber = field.PageNumber,
                X = field.X,
                Y = field.Y,
                Width = field.Width,
                Height = field.Height,
                PageWidthPoints = page.PageWidth,
                PageHeightPoints = page.PageHeight,
                Rotation = page.Rotation,
                MediaBoxLeft = page.MediaBoxLeft,
                MediaBoxBottom = page.MediaBoxBottom,
                MediaBoxRight = page.MediaBoxRight,
                MediaBoxTop = page.MediaBoxTop,
                CropBoxLeft = page.CropBoxLeft,
                CropBoxBottom = page.CropBoxBottom,
                CropBoxRight = page.CropBoxRight,
                CropBoxTop = page.CropBoxTop,
                IsRequired = field.IsRequired
            });
        }

        return result;
    }

    // VALIDATE THE VISUAL FIELDS SENT TO ADOBE
    private static void ValidatePlacedFields(
        IReadOnlyCollection<AdobeSignPlacedField> fields,
        int recipientCount)
    {
        if (fields == null || fields.Count == 0 || fields.Count > MaxPlacedFields)
        {
            throw new InvalidOperationException("The layout has no valid configured fields.");
        }

        if (recipientCount < 1 || recipientCount > MaxSigners)
        {
            throw new InvalidOperationException("The agreement has an invalid signer count.");
        }

        var supportedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Signature", "Initials", "Name", "Date", "Text", "Checkbox"
        };

        var fieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (field == null ||
                string.IsNullOrWhiteSpace(field.FieldName) ||
                field.FieldName.Length > 100 ||
                ContainsControlCharacters(field.FieldName) ||
                !fieldNames.Add(field.FieldName) ||
                string.IsNullOrWhiteSpace(field.FieldType) ||
                !supportedTypes.Contains(field.FieldType))
            {
                throw new InvalidOperationException("The document layout contains an invalid field definition.");
            }

            if (field.SignerNumber < 1 || field.SignerNumber > recipientCount ||
                field.PageNumber < 1 || field.PageNumber > MaxLayoutPages ||
                !double.IsFinite(field.PageWidthPoints) ||
                !double.IsFinite(field.PageHeightPoints) ||
                field.PageWidthPoints <= 0 || field.PageHeightPoints <= 0)
            {
                throw new InvalidOperationException("A document field contains invalid page or signer information.");
            }

            if (!double.IsFinite(field.X) || !double.IsFinite(field.Y) ||
                !double.IsFinite(field.Width) || !double.IsFinite(field.Height) ||
                field.X < 0 || field.Y < 0 || field.Width <= 0 || field.Height <= 0 ||
                field.X + field.Width > 1.000001 ||
                field.Y + field.Height > 1.000001)
            {
                throw new InvalidOperationException("A document field contains invalid coordinates.");
            }

            ValidatePageGeometry(field);
        }

        for (var signerNumber = 1; signerNumber <= recipientCount; signerNumber++)
        {
            if (!fields.Any(field =>
                field.SignerNumber == signerNumber &&
                string.Equals(field.FieldType, "Signature", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Signer {signerNumber} does not have a signature field configured.");
            }
        }
    }

    private static void ValidatePageGeometry(AdobeSignPlacedField field)
    {
        if (field.Rotation is not (0 or 90 or 180 or 270))
        {
            throw new InvalidOperationException("A PDF page has an unsupported rotation value.");
        }

        var media = new[]
        {
            field.MediaBoxLeft, field.MediaBoxBottom,
            field.MediaBoxRight, field.MediaBoxTop
        };
        var crop = new[]
        {
            field.CropBoxLeft, field.CropBoxBottom,
            field.CropBoxRight, field.CropBoxTop
        };

        if (media.Any(value => !double.IsFinite(value)) ||
            crop.Any(value => !double.IsFinite(value)))
        {
            throw new InvalidOperationException("A PDF page contains invalid page-box coordinates.");
        }

        // Permit legacy layouts created before page-box metadata was stored.
        var hasNoPageBoxMetadata =
            media.All(value => Math.Abs(value) <= PageBoxTolerance) &&
            crop.All(value => Math.Abs(value) <= PageBoxTolerance);
        if (hasNoPageBoxMetadata)
        {
            return;
        }

        var mediaWidth = field.MediaBoxRight - field.MediaBoxLeft;
        var mediaHeight = field.MediaBoxTop - field.MediaBoxBottom;
        var cropWidth = field.CropBoxRight - field.CropBoxLeft;
        var cropHeight = field.CropBoxTop - field.CropBoxBottom;

        if (mediaWidth <= PageBoxTolerance || mediaHeight <= PageBoxTolerance ||
            cropWidth <= PageBoxTolerance || cropHeight <= PageBoxTolerance)
        {
            throw new InvalidOperationException("A PDF page has invalid page-box dimensions.");
        }

        if (field.CropBoxLeft < field.MediaBoxLeft - PageBoxTolerance ||
            field.CropBoxBottom < field.MediaBoxBottom - PageBoxTolerance ||
            field.CropBoxRight > field.MediaBoxRight + PageBoxTolerance ||
            field.CropBoxTop > field.MediaBoxTop + PageBoxTolerance)
        {
            throw new InvalidOperationException("A PDF page CropBox falls outside its MediaBox.");
        }

        var expectedVisibleWidth = field.Rotation is 90 or 270 ? cropHeight : cropWidth;
        var expectedVisibleHeight = field.Rotation is 90 or 270 ? cropWidth : cropHeight;
        if (expectedVisibleWidth <= 0 || expectedVisibleHeight <= 0)
        {
            throw new InvalidOperationException("A PDF page has invalid visible dimensions.");
        }
    }

    // VERIFY THAT THE UPLOADED PDF IS THE TEMPLATE USED TO CREATE THE LAYOUT
    private async Task VerifyTemplatePdfMatchesAsync(
        DocumentLayout layout,
        byte[] uploadedPdf,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(uploadedPdf);

        if (uploadedPdf.Length == 0 || uploadedPdf.Length > MaxFileSize || !IsPdfContent(uploadedPdf))
        {
            throw new InvalidOperationException("The uploaded PDF is invalid or exceeds the permitted size.");
        }

        var storedPdfPath = await _documentLayoutService.GetPdfPathAsync(
            layout.Id,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(storedPdfPath) || !System.IO.File.Exists(storedPdfPath))
        {
            throw new InvalidOperationException("The original PDF template could not be found.");
        }

        var storedPdf = await ReadBoundedFileAsync(
            storedPdfPath,
            MaxFileSize,
            cancellationToken);

        if (!IsPdfContent(storedPdf))
        {
            throw new InvalidOperationException("The stored PDF template is invalid.");
        }

        var uploadedHash = SHA256.HashData(uploadedPdf);
        var storedHash = SHA256.HashData(storedPdf);
        if (!CryptographicOperations.FixedTimeEquals(uploadedHash, storedHash))
        {
            throw new InvalidOperationException(
                "The uploaded PDF does not match the original template used by this layout.");
        }
    }

    // PRESERVE OR RESTORE THE USER'S TEMPORARY PDF
    private async Task<PendingPdfResult> PreserveOrRestorePdfAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        if (UploadedFile != null && UploadedFile.Length > 0)
        {
            if (UploadedFile.Length > MaxFileSize)
            {
                throw new InvalidOperationException("The PDF file cannot exceed 10 MB.");
            }

            var fileName = NormalizePdfFileName(UploadedFile.FileName);
            var bytes = await ReadFormFileBoundedAsync(UploadedFile, MaxFileSize, cancellationToken);
            if (!IsPdfContent(bytes))
            {
                throw new InvalidOperationException("The selected file does not contain a valid PDF header.");
            }

            var previousToken = PendingUploadToken;
            var newToken = await SavePendingUploadAsync(userId, bytes, cancellationToken);

            PendingUploadToken = newToken;
            PendingUploadFileName = fileName;
            DocumentLayoutId = null;
            SelectedLayout = null;
            ModelState.Remove(nameof(DocumentLayoutId));

            if (!string.IsNullOrWhiteSpace(previousToken) &&
                !string.Equals(previousToken, newToken, StringComparison.Ordinal))
            {
                await DeletePendingUploadAsync(userId, previousToken);
            }

            return new PendingPdfResult(bytes, fileName, newToken);
        }

        if (string.IsNullOrWhiteSpace(PendingUploadToken))
        {
            return new PendingPdfResult(null, string.Empty, string.Empty);
        }

        if (!Guid.TryParseExact(PendingUploadToken, "N", out _))
        {
            throw new InvalidOperationException("The temporary upload token is invalid.");
        }

        if (string.IsNullOrWhiteSpace(PendingUploadFileName))
        {
            throw new InvalidOperationException("The uploaded PDF filename is missing.");
        }

        var restoredFileName = NormalizePdfFileName(PendingUploadFileName);
        var restoredBytes = await LoadPendingUploadAsync(
            userId,
            PendingUploadToken,
            cancellationToken);

        if (restoredBytes == null)
        {
            throw new InvalidOperationException("The previously uploaded PDF has expired or is unavailable.");
        }

        return new PendingPdfResult(restoredBytes, restoredFileName, PendingUploadToken);
    }

    private sealed record PendingPdfResult(byte[]? Bytes, string FileName, string Token);

    // SIGNING DRAFT STORAGE
    private PendingSigningDraft CreatePendingSigningDraft(
        string userId,
        string uploadToken,
        string fileName,
        Guid layoutId)
    {
        return new PendingSigningDraft
        {
            UploadToken = uploadToken,
            UserId = userId,
            FileName = fileName,
            DocumentLayoutId = layoutId,
            Signers = Signers
                .Where(signer => signer != null)
                .Select(signer => new PendingSignerDraft
                {
                    Name = signer.Name.Trim(),
                    Email = signer.Email.Trim(),
                    DateFieldValue = null
                })
                .ToList(),
            SigningOrderMode = SigningOrderMode,
            EmailSubject = EmailSubject?.Trim() ?? string.Empty,
            Message = Message?.Trim(),
            CreatedAtUtc = DateTime.UtcNow
        };
    }

    private async Task SavePendingSigningDraftAsync(
        string userId,
        PendingSigningDraft draft,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(draft, JsonOptions);
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        if (jsonBytes.Length == 0 || jsonBytes.Length > MaxPendingDraftBytes)
        {
            throw new InvalidOperationException("The signing draft exceeds the permitted size.");
        }

        var protectedBytes = _pendingDraftProtector.Protect(jsonBytes);
        var path = GetPendingDraftPath(userId, draft.UploadToken);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            await WritePrivateFileAsync(temporaryPath, protectedBytes, cancellationToken);
            System.IO.File.Move(temporaryPath, path, overwrite: true);
            RestrictFilePermissions(path, isDirectory: false);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private async Task<PendingSigningDraft?> LoadPendingSigningDraftAsync(
        string userId,
        string draftToken,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(draftToken, "N", out _))
        {
            return null;
        }

        var path = GetPendingDraftPath(userId, draftToken);
        if (!System.IO.File.Exists(path) || IsReparsePoint(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        if (info.Length <= 0 || info.Length > MaxPendingDraftBytes + 4096 ||
            info.LastWriteTimeUtc > DateTime.UtcNow.AddMinutes(5) ||
            DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromHours(PendingUploadLifetimeHours))
        {
            TryDeleteFile(path);
            return null;
        }

        var protectedBytes = await ReadBoundedFileAsync(path, MaxPendingDraftBytes + 4096, cancellationToken);
        byte[] jsonBytes;
        var requiresProtectionMigration = false;
        try
        {
            jsonBytes = _pendingDraftProtector.Unprotect(protectedBytes);
        }
        catch (CryptographicException)
        {
            // One-time migration path for drafts written by the previous version.
            // The draft is accepted only after its owner and contents are validated below.
            if (protectedBytes.Length == 0 ||
                protectedBytes.Length > MaxPendingDraftBytes ||
                protectedBytes[0] != (byte)'{')
            {
                return null;
            }

            jsonBytes = protectedBytes;
            requiresProtectionMigration = true;
        }

        if (jsonBytes.Length == 0 || jsonBytes.Length > MaxPendingDraftBytes)
        {
            return null;
        }

        PendingSigningDraft? draft;
        try
        {
            draft = JsonSerializer.Deserialize<PendingSigningDraft>(jsonBytes, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (draft == null ||
            !string.Equals(draft.UserId, userId, StringComparison.Ordinal) ||
            !string.Equals(draft.UploadToken, draftToken, StringComparison.OrdinalIgnoreCase) ||
            draft.DocumentLayoutId == Guid.Empty ||
            draft.Signers == null || draft.Signers.Count > MaxSigners ||
            string.IsNullOrWhiteSpace(draft.FileName) ||
            draft.CreatedAtUtc == default ||
            draft.CreatedAtUtc > DateTime.UtcNow.AddMinutes(5) ||
            DateTime.UtcNow - draft.CreatedAtUtc > TimeSpan.FromHours(PendingUploadLifetimeHours))
        {
            return null;
        }

        if (draft.SigningOrderMode is not ("Sequential" or "Parallel") ||
            draft.EmailSubject == null || draft.EmailSubject.Length > 200 ||
            draft.Message?.Length > 4000 ||
            ContainsControlCharacters(draft.EmailSubject) ||
            ContainsControlCharacters(draft.Message, allowLineBreaks: true))
        {
            return null;
        }

        foreach (var signer in draft.Signers)
        {
            if (signer == null ||
                !IsValidSignerName(signer.Name) ||
                !IsValidEmailAddress(signer.Email))
            {
                return null;
            }
        }

        draft.FileName = NormalizePdfFileName(draft.FileName);

        if (requiresProtectionMigration)
        {
            try
            {
                await RewriteProtectedFileAsync(
                    path,
                    jsonBytes,
                    _pendingDraftProtector,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Legacy signing draft could not be re-encrypted. Exception type: {ExceptionType}.",
                    ex.GetType().Name);
            }
        }

        return draft;
    }

    private string GetPendingDraftPath(string userId, string token)
    {
        if (!Guid.TryParseExact(token, "N", out var guid))
        {
            throw new InvalidOperationException("The signing draft token is invalid.");
        }

        var safeToken = guid.ToString("N");
        var userKey = GetUserFileKey(userId);
        return Path.Combine(GetPendingUploadDirectory(), $"{safeToken}_{userKey}.draft.json");
    }

    private sealed class PendingSigningDraft
    {
        public string UploadToken { get; set; } = string.Empty;
        public string UserId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public Guid DocumentLayoutId { get; set; }
        public List<PendingSignerDraft> Signers { get; set; } = new();
        public string SigningOrderMode { get; set; } = "Sequential";
        public string EmailSubject { get; set; } = "Please sign this document";
        public string? Message { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    private sealed class PendingSignerDraft
    {
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string? DateFieldValue { get; set; }
    }

    // CREATE THE WORKFLOW ENTITY
    private AdobeAgreementWorkflow CreateWorkflow(
        string userId,
        string fileCabinetId,
        string sectionId,
        string originalDocumentId,
        string fileName,
        List<AdobeSignRecipient> recipients,
        List<AdobeSignPlacedField> placedFields,
        string agreementId,
        string? adobeStatus)
    {
        if (string.IsNullOrWhiteSpace(originalDocumentId) ||
            string.IsNullOrWhiteSpace(sectionId) ||
            string.IsNullOrWhiteSpace(agreementId) ||
            recipients == null || recipients.Count is < 1 or > MaxSigners ||
            placedFields == null || placedFields.Count is < 1 or > MaxPlacedFields)
        {
            throw new InvalidOperationException("The workflow data is incomplete or invalid.");
        }

        var firstSigner = recipients[0];
        var now = DateTime.UtcNow;

        return new AdobeAgreementWorkflow
        {
            AgreementId = agreementId,
            UserId = userId,
            OriginalDocumentId = originalDocumentId,
            FileCabinetId = fileCabinetId,
            SectionId = sectionId,
            FileName = fileName,
            SignerName = firstSigner.Name,
            SignerEmail = firstSigner.Email,
            Subject = EmailSubject.Trim(),
            RecipientsJson = JsonSerializer.Serialize(recipients, JsonOptions),
            SigningOrderMode = SigningOrderMode,
            AnchorFieldsJson = JsonSerializer.Serialize(placedFields, JsonOptions),
            Status = MapInitialWorkflowStatus(adobeStatus),
            SentAtUtc = now,
            UpdatedAtUtc = now,
            ArchiveInProgress = false,
            ArchiveAttempts = 0,
            LastArchiveAttemptUtc = null,
            DocuWareArchiveStatus = "Not saved",
            DocuWareArchiveError = null,
            SignedPdfPath = null,
            SignedPdfSavedAtUtc = null,
            SignedPdfSizeBytes = null,
            ArchivedDocumentId = null,
            ArchivedAtUtc = null,
            CompletedAtUtc = null,
            FailureMessage = null
        };
    }

    private async Task SaveWorkflowAndAuditAsync(
        AdobeAgreementWorkflow workflow,
        string userId,
        CancellationToken cancellationToken)
    {
        _dbContext.AdobeAgreementWorkflows.Add(workflow);
        AuditTrailWriter.Record(
            _dbContext,
            workflow,
            "AgreementCreated",
            "A signature request was created.",
            AuditTrailWriter.GetActorName(User),
            "Application",
            actorUserId: userId,
            newStatus: workflow.Status);

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordAgreementSendFailureAsync(string? agreementId, string userId)
    {
        if (string.IsNullOrWhiteSpace(agreementId))
        {
            return;
        }

        try
        {
            var savedWorkflow = await _dbContext.AdobeAgreementWorkflows
                .FirstOrDefaultAsync(
                    item => item.AgreementId == agreementId && item.UserId == userId,
                    CancellationToken.None);

            if (savedWorkflow == null)
            {
                return;
            }

            var currentStatus = savedWorkflow.Status;
            AuditTrailWriter.Record(
                _dbContext,
                savedWorkflow,
                "AgreementSendFailed",
                "The agreement was created and saved, but subsequent processing could not be completed or confirmed.",
                AuditTrailWriter.GetActorName(User),
                "Application",
                actorUserId: userId,
                previousStatus: currentStatus,
                newStatus: currentStatus);

            await _dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Could not record the agreement send failure. Exception type: {ExceptionType}.",
                ex.GetType().Name);
        }
    }

    // SIGNER COLLECTION AND VALIDATION
    private void PrepareSignerCollection()
    {
        Signers ??= new List<SignerFormInput>();

        if (Signers.Count == 0 &&
            (!string.IsNullOrWhiteSpace(SignerName) || !string.IsNullOrWhiteSpace(SignerEmail)))
        {
            Signers.Add(new SignerFormInput
            {
                Name = SignerName ?? string.Empty,
                Email = SignerEmail ?? string.Empty
            });
        }

        SignerCount = Signers.Count;
        ModelState.Remove(nameof(SignerCount));
    }

    private void EnsureSignerForRedisplay()
    {
        Signers ??= new List<SignerFormInput>();
        if (Signers.Count == 0)
        {
            Signers.Add(new SignerFormInput());
        }

        SignerCount = Signers.Count;
        ModelState.Remove(nameof(SignerCount));
    }

    private void ValidateSignerDetails()
    {
        if (Signers == null || Signers.Count == 0)
        {
            ModelState.AddModelError(nameof(Signers), "Add at least one signer.");
            return;
        }

        if (Signers.Count > MaxSigners)
        {
            ModelState.AddModelError(nameof(Signers), $"A maximum of {MaxSigners} signers is supported.");
            return;
        }

        var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Signers.Count; i++)
        {
            var signer = Signers[i];
            if (signer == null)
            {
                ModelState.AddModelError($"Signers[{i}]", $"Signer {i + 1} is invalid.");
                continue;
            }

            if (!IsValidSignerName(signer.Name))
            {
                ModelState.AddModelError($"Signers[{i}].Name", $"Enter a valid full name for signer {i + 1}.");
            }
            else
            {
                signer.Name = signer.Name.Trim();
            }

            if (!IsValidEmailAddress(signer.Email))
            {
                ModelState.AddModelError($"Signers[{i}].Email", $"Enter a valid email address for signer {i + 1}.");
            }
            else
            {
                signer.Email = signer.Email.Trim();
                if (!seenEmails.Add(signer.Email))
                {
                    ModelState.AddModelError(
                        $"Signers[{i}].Email",
                        "This email address is already assigned to another signer.");
                }
            }

            ClearUnsupportedDatePrefill(signer, i);
        }
    }

    private void ClearUnsupportedDatePrefill(SignerFormInput signer, int signerIndex)
    {
        signer.DateFieldValue = null;
        ModelState.Remove($"Signers[{signerIndex}].DateFieldValue");
    }

    private void ValidateSigningOrder()
    {
        if (!string.Equals(SigningOrderMode, "Sequential", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(SigningOrderMode, "Parallel", StringComparison.OrdinalIgnoreCase))
        {
            ModelState.AddModelError(nameof(SigningOrderMode), "Choose Sequential or Parallel signing.");
            return;
        }

        SigningOrderMode = string.Equals(
            SigningOrderMode,
            "Parallel",
            StringComparison.OrdinalIgnoreCase)
            ? "Parallel"
            : "Sequential";
    }

    private void ValidateEmailDetails(bool requireSubject)
    {
        EmailSubject ??= string.Empty;
        if (requireSubject && string.IsNullOrWhiteSpace(EmailSubject))
        {
            ModelState.AddModelError(nameof(EmailSubject), "Please enter an email subject.");
        }
        else if (EmailSubject.Trim().Length > 200 || ContainsControlCharacters(EmailSubject))
        {
            ModelState.AddModelError(
                nameof(EmailSubject),
                "The email subject is invalid or exceeds 200 characters.");
        }
        else
        {
            EmailSubject = EmailSubject.Trim();
        }

        if (Message?.Length > 4000 || ContainsControlCharacters(Message, allowLineBreaks: true))
        {
            ModelState.AddModelError(nameof(Message), "The message is invalid or exceeds 4,000 characters.");
        }
        else
        {
            Message = Message?.Trim();
        }
    }

    private void LogModelStateErrors()
    {
        foreach (var entry in ModelState)
        {
            if (entry.Value != null && entry.Value.Errors.Count > 0)
            {
                // Do not log submitted values or model-binding exception messages.
                _logger.LogWarning(
                    "Signing form validation failed for field {FieldName} with {ErrorCount} error(s).",
                    entry.Key,
                    entry.Value.Errors.Count);
            }
        }
    }

    // PDF AND FILENAME VALIDATION
    private static bool IsPdfContent(byte[]? bytes)
    {
        if (bytes == null || bytes.Length < 5)
        {
            return false;
        }

        var bytesToInspect = Math.Min(bytes.Length, 1028);
        return bytes.AsSpan(0, bytesToInspect).IndexOf("%PDF-"u8) >= 0;
    }

    private static string NormalizePdfFileName(string? originalFileName)
    {
        var candidate = (originalFileName ?? string.Empty).Replace('\\', '/');
        var safeName = Path.GetFileName(candidate);

        var cleaned = new string(safeName
            .Where(character =>
                !char.IsControl(character) &&
                "/\\:*?\"<>|".IndexOf(character) < 0)
            .ToArray())
            .Trim()
            .TrimEnd('.', ' ');

        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
        {
            cleaned = "SignatureDocument.pdf";
        }

        var stem = Path.GetFileNameWithoutExtension(cleaned);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = "SignatureDocument";
        }

        if (IsReservedWindowsFileName(stem))
        {
            stem = "_" + stem;
        }

        const string extension = ".pdf";
        var maxStemLength = MaxFileNameLength - extension.Length;
        if (stem.Length > maxStemLength)
        {
            stem = stem[..maxStemLength];
        }

        return stem.TrimEnd('.', ' ') + extension;
    }

    private static bool IsReservedWindowsFileName(string value)
    {
        var name = value.Trim().TrimEnd('.').ToUpperInvariant();
        if (name is "CON" or "PRN" or "AUX" or "NUL")
        {
            return true;
        }

        return name.Length == 4 &&
            (name.StartsWith("COM", StringComparison.Ordinal) ||
             name.StartsWith("LPT", StringComparison.Ordinal)) &&
            name[3] is >= '1' and <= '9';
    }

    private static bool ContainsControlCharacters(string? value, bool allowLineBreaks = false)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsControl(character))
            {
                continue;
            }

            if (allowLineBreaks && (character is '\r' or '\n' or '\t'))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool IsValidSignerName(string? name)
    {
        return !string.IsNullOrWhiteSpace(name) &&
            name.Trim().Length <= 200 &&
            !ContainsControlCharacters(name);
    }

    private static bool IsValidEmailAddress(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) ||
            email.Length > 320 ||
            ContainsControlCharacters(email))
        {
            return false;
        }

        var candidate = email.Trim();
        return MailAddress.TryCreate(candidate, out var address) &&
            string.Equals(address.Address, candidate, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeExternalIdentifier(string? value, int maxLength)
    {
        return !string.IsNullOrWhiteSpace(value) &&
            value.Trim().Length <= maxLength &&
            !ContainsControlCharacters(value);
    }

    private static string ValidateExternalIdentifier(
        string? value,
        string description,
        int maxLength = MaxExternalIdLength)
    {
        if (!IsSafeExternalIdentifier(value, maxLength))
        {
            throw new InvalidOperationException($"The returned {description} is invalid.");
        }

        return value!.Trim();
    }

    // PRIVATE TEMPORARY STORAGE
    private string GetPendingUploadDirectory()
    {
        var contentRoot = Path.GetFullPath(_environment.ContentRootPath);
        var appDataDirectory = Path.Combine(contentRoot, "App_Data");
        var pendingDirectory = Path.Combine(appDataDirectory, "PendingUploads");

        Directory.CreateDirectory(appDataDirectory);
        EnsureDirectoryIsNotReparsePoint(appDataDirectory);
        Directory.CreateDirectory(pendingDirectory);
        EnsureDirectoryIsNotReparsePoint(pendingDirectory);
        RestrictFilePermissions(pendingDirectory, isDirectory: true);

        var fullPendingDirectory = Path.GetFullPath(pendingDirectory);
        var rootPrefix = contentRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPendingDirectory.StartsWith(rootPrefix, comparison))
        {
            throw new InvalidOperationException("The temporary storage path is invalid.");
        }

        return fullPendingDirectory;
    }

    private static string GetUserFileKey(string userId)
    {
        // Keep the original 80-bit key format for compatibility with in-progress drafts.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId)))[..20];
    }

    private string GetPendingUploadPath(string userId, string token)
    {
        if (!Guid.TryParseExact(token, "N", out var guid))
        {
            throw new InvalidOperationException("The temporary upload token is invalid.");
        }

        return Path.Combine(
            GetPendingUploadDirectory(),
            $"{guid:N}_{GetUserFileKey(userId)}.pdf");
    }

    private async Task<string> SavePendingUploadAsync(
        string userId,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        if (bytes == null || bytes.Length == 0 || bytes.Length > MaxFileSize || !IsPdfContent(bytes))
        {
            throw new InvalidOperationException("The temporary PDF is invalid or exceeds the permitted size.");
        }

        var token = Guid.NewGuid().ToString("N");
        var path = GetPendingUploadPath(userId, token);
        var protectedBytes = _pendingUploadProtector.Protect(bytes);
        await WritePrivateFileAsync(path, protectedBytes, cancellationToken);
        return token;
    }

    private async Task<byte[]?> LoadPendingUploadAsync(
        string userId,
        string token,
        CancellationToken cancellationToken)
    {
        string path;
        try
        {
            path = GetPendingUploadPath(userId, token);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        if (!System.IO.File.Exists(path) || IsReparsePoint(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        if (info.Length <= 0 || info.Length > MaxFileSize + 4096 ||
            info.LastWriteTimeUtc > DateTime.UtcNow.AddMinutes(5) ||
            DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromHours(PendingUploadLifetimeHours))
        {
            TryDeleteFile(path);
            return null;
        }

        var protectedBytes = await ReadBoundedFileAsync(path, MaxFileSize + 4096, cancellationToken);
        byte[] bytes;
        var requiresProtectionMigration = false;
        try
        {
            bytes = _pendingUploadProtector.Unprotect(protectedBytes);
        }
        catch (CryptographicException)
        {
            // One-time migration path for a PDF stored by the previous version.
            if (protectedBytes.Length == 0 ||
                protectedBytes.Length > MaxFileSize ||
                !IsPdfContent(protectedBytes))
            {
                TryDeleteFile(path);
                return null;
            }

            bytes = protectedBytes;
            requiresProtectionMigration = true;
        }

        if (bytes.Length > MaxFileSize || !IsPdfContent(bytes))
        {
            TryDeleteFile(path);
            return null;
        }

        if (requiresProtectionMigration)
        {
            try
            {
                await RewriteProtectedFileAsync(
                    path,
                    bytes,
                    _pendingUploadProtector,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Legacy temporary PDF could not be re-encrypted. Exception type: {ExceptionType}.",
                    ex.GetType().Name);
            }
        }

        return bytes;
    }

    private void CleanupExpiredTemporaryFiles()
    {
        try
        {
            var directory = GetPendingUploadDirectory();
            var expiration = DateTime.UtcNow - TimeSpan.FromHours(PendingUploadLifetimeHours);

            // Keep cleanup work bounded so a large or hostile directory cannot
            // turn a normal page request into an expensive filesystem scan.
            foreach (var pattern in new[] { "*.pdf", "*.draft.json", "*.submitted", "*.tmp" })
            {
                foreach (var path in Directory.EnumerateFiles(directory, pattern).Take(40))
                {
                    if (IsReparsePoint(path))
                    {
                        continue;
                    }

                    var lastWrite = System.IO.File.GetLastWriteTimeUtc(path);
                    if (lastWrite <= expiration)
                    {
                        TryDeleteFile(path);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Temporary signing-file cleanup failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);
        }
    }

    private string GetSubmissionMarkerPath(string userId, string token)
    {
        if (!Guid.TryParseExact(token, "N", out var guid))
        {
            throw new InvalidOperationException("The signing submission token is invalid.");
        }

        return Path.Combine(
            GetPendingUploadDirectory(),
            $"{guid:N}_{GetUserFileKey(userId)}.submitted");
    }

    private bool HasRecentSubmissionMarker(string userId, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) ||
            !Guid.TryParseExact(token, "N", out _))
        {
            return false;
        }

        var path = GetSubmissionMarkerPath(userId, token);
        if (!System.IO.File.Exists(path))
        {
            return false;
        }

        // Fail closed for an unexpected link, corrupt marker, or future timestamp.
        if (IsReparsePoint(path))
        {
            return true;
        }

        var info = new FileInfo(path);
        if (info.LastWriteTimeUtc > DateTime.UtcNow.AddMinutes(5))
        {
            return true;
        }

        if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromHours(PendingUploadLifetimeHours))
        {
            TryDeleteFile(path);
            return false;
        }

        return true;
    }

    private async Task MarkSubmissionConsumedAsync(string userId, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !Guid.TryParseExact(token, "N", out _))
        {
            return;
        }

        var path = GetSubmissionMarkerPath(userId, token);
        var marker = _submissionMarkerProtector.Protect(Encoding.UTF8.GetBytes("consumed"));

        try
        {
            await WritePrivateFileAsync(path, marker, CancellationToken.None);
        }
        catch (IOException) when (System.IO.File.Exists(path))
        {
            // A previous request already consumed this token.
        }
        catch (Exception ex)
        {
            // Continue saving the created agreement, but record that duplicate-submit
            // protection could not be persisted for this session.
            _logger.LogWarning(
                "Could not persist the one-time signing marker. Exception type: {ExceptionType}.",
                ex.GetType().Name);
        }
    }

    private async Task DeletePendingUploadAsync(string userId, string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        try
        {
            var pdfPath = GetPendingUploadPath(userId, token);
            var draftPath = GetPendingDraftPath(userId, token);
            TryDeleteFile(pdfPath);
            TryDeleteFile(draftPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Temporary PDF or draft cleanup failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);
        }

        await Task.CompletedTask;
    }

    private static async Task<byte[]> ReadFormFileBoundedAsync(
        IFormFile formFile,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        if (formFile.Length < 0 || formFile.Length > maximumBytes)
        {
            throw new InvalidOperationException("The uploaded file exceeds the permitted size.");
        }

        await using var input = formFile.OpenReadStream();
        await using var output = new MemoryStream(
            capacity: (int)Math.Min(formFile.Length, maximumBytes));
        var buffer = new byte[64 * 1024];

        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (output.Length + read > maximumBytes)
            {
                throw new InvalidOperationException("The uploaded file exceeds the permitted size.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return output.ToArray();
    }

    private static async Task<byte[]> ReadBoundedFileAsync(
        string path,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        if (IsReparsePoint(path))
        {
            throw new InvalidOperationException("The requested file path is not permitted.");
        }

        await using var input = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (input.Length <= 0 || input.Length > maximumBytes)
        {
            throw new InvalidOperationException("The stored file is empty or exceeds the permitted size.");
        }

        await using var output = new MemoryStream((int)input.Length);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (output.Length + read > maximumBytes)
            {
                throw new InvalidOperationException("The stored file exceeds the permitted size.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return output.ToArray();
    }

    private async Task RewriteProtectedFileAsync(
        string path,
        byte[] plaintext,
        IDataProtector protector,
        CancellationToken cancellationToken)
    {
        var temporaryPath = path + ".migrate." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var protectedBytes = protector.Protect(plaintext);
            await WritePrivateFileAsync(temporaryPath, protectedBytes, cancellationToken);
            System.IO.File.Move(temporaryPath, path, overwrite: true);
            RestrictFilePermissions(path, isDirectory: false);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static async Task WritePrivateFileAsync(
        string path,
        byte[] contents,
        CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 64 * 1024,
            Options = FileOptions.Asynchronous | FileOptions.WriteThrough
        };

        await using var output = new FileStream(path, options);
        RestrictFilePermissions(path, isDirectory: false);
        await output.WriteAsync(contents.AsMemory(), cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (System.IO.File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void EnsureDirectoryIsNotReparsePoint(string path)
    {
        var attributes = System.IO.File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) == 0 ||
            (attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("The temporary storage directory is not trusted.");
        }
    }

    private static void RestrictFilePermissions(string path, bool isDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var permissions = isDirectory
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            : UnixFileMode.UserRead | UnixFileMode.UserWrite;

        System.IO.File.SetUnixFileMode(path, permissions);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
        catch
        {
            // Cleanup is best-effort. Do not expose filesystem paths or exception details.
        }
    }

    // USER ID AND RESPONSE SECURITY
    private string? GetCurrentUserId()
    {
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ??
                     User.FindFirst("sub")?.Value;

        if (string.IsNullOrWhiteSpace(userId) ||
            userId.Length > 450 ||
            ContainsControlCharacters(userId))
        {
            return null;
        }

        return userId;
    }

    private void ApplySecurityHeaders()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, max-age=0, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static string? GetSafeQueryError(string? errorCode)
    {
        return errorCode?.Trim().ToLowerInvariant() switch
        {
            "adobe_not_connected" => "Your Adobe Sign connection is not available. Please connect Adobe Sign and try again.",
            "docuware_not_connected" => "Your DocuWare connection is not available. Please connect DocuWare and try again.",
            "signing_failed" => "The signing operation could not be completed. Check the Dashboard and connected services.",
            null or "" => null,
            _ => "The previous operation could not be completed. Please check your connected services and try again."
        };
    }

    // PER-USER IN-PROCESS SUBMISSION LOCK
    private static async Task<IDisposable> AcquireSubmissionLockAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        SubmissionLockEntry entry;
        lock (SubmissionLocksSync)
        {
            if (!SubmissionLocks.TryGetValue(userId, out var existing))
            {
                entry = new SubmissionLockEntry();
                SubmissionLocks.Add(userId, entry);
            }
            else
            {
                entry = existing;
            }

            entry.ReferenceCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new SubmissionLockLease(userId, entry);
        }
        catch
        {
            ReleaseSubmissionLockReference(userId, entry, releaseSemaphore: false);
            throw;
        }
    }

    private static void ReleaseSubmissionLockReference(
        string userId,
        SubmissionLockEntry entry,
        bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        lock (SubmissionLocksSync)
        {
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0 &&
                SubmissionLocks.TryGetValue(userId, out var current) &&
                ReferenceEquals(current, entry))
            {
                SubmissionLocks.Remove(userId);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class SubmissionLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount { get; set; }
    }

    private sealed class SubmissionLockLease : IDisposable
    {
        private readonly string _userId;
        private SubmissionLockEntry? _entry;

        public SubmissionLockLease(string userId, SubmissionLockEntry entry)
        {
            _userId = userId;
            _entry = entry;
        }

        public void Dispose()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry != null)
            {
                ReleaseSubmissionLockReference(_userId, entry, releaseSemaphore: true);
            }
        }
    }

    // ADOBE WORKFLOW STATUS MAPPING
    private static string MapInitialWorkflowStatus(string? adobeStatus)
    {
        return adobeStatus?.Trim().ToUpperInvariant() switch
        {
            "AUTHORING" => "Preparing in Adobe",
            "DRAFT" => "Preparing in Adobe",
            "CREATED" => "Preparing in Adobe",
            "DOCUMENTS_NOT_YET_PROCESSED" => "Preparing in Adobe",
            "OUT_FOR_SIGNATURE" => "Awaiting Signature",
            "OUT_FOR_SIGNING" => "Awaiting Signature",
            "IN_PROCESS" => "In Progress",
            "AGREEMENT_VIEWED" => "In Progress",
            "SIGNED" => "Signed",
            "COMPLETED" => "Signed",
            "APPROVED" => "Signed",
            "CANCELLED" => "Failed",
            "CANCELED" => "Failed",
            "EXPIRED" => "Failed",
            "ABORTED" => "Failed",
            "REJECTED" => "Failed",
            "DECLINED" => "Failed",
            _ => "Preparing in Adobe"
        };
    }
}

// SIGNER FORM INPUT
public class SignerFormInput
{
    [Required(ErrorMessage = "Enter the signer's full name.")]
    [StringLength(200)]
    public string Name { get; set; } = string.Empty;

    [Required(ErrorMessage = "Enter the signer's email address.")]
    [EmailAddress(ErrorMessage = "Enter a valid email address.")]
    [StringLength(320)]
    public string Email { get; set; } = string.Empty;

    [StringLength(150)]
    public string? SignatureAnchorText { get; set; }

    [StringLength(150)]
    public string? NameAnchorText { get; set; }

    [StringLength(150)]
    public string? DateAnchorText { get; set; }

    [StringLength(150)]
    public string? InitialsAnchorText { get; set; }

    [StringLength(10)]
    public string? DateFieldValue { get; set; }
}
