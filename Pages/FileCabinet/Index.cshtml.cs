
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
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

namespace DocuWareAdobeSignIntegration.Pages.FileCabinet;

[Authorize]
public class IndexModel : PageModel
{
    private const int MaxUserIdLength = 450;
    private const int MaxDisplayedDocuments = 500;
    private const int MaxAgreementIdLength = 256;
    private const int MaxDocuWareIdLength = 256;
    private const int MaxFailureMessageLength = 500;
    private const int MaxAuditDescriptionLength = 1000;

    private const long MaximumSignedPdfSizeBytes =
        100L * 1024L * 1024L;

    private static readonly TimeSpan ArchiveLockDuration =
        TimeSpan.FromMinutes(20);

    private static readonly char[] InvalidFileNameCharacters =
    {
        '<', '>', ':', '"', '/', '\\', '|', '?', '*'
    };

    private readonly ApplicationDbContext _db;
    private readonly IAdobeSignedPdfStorage _signedPdfStorage;
    private readonly DocuWareOAuthTokenService _docuWareTokenService;
    private readonly DocuWareDocumentService _docuWareDocumentService;
    private readonly AdobeUserTokenService _adobeUserTokenService;
    private readonly AdobeSignService _adobeSignService;
    private readonly ILogger<IndexModel> _logger;

    public IndexModel(
        ApplicationDbContext db,
        IAdobeSignedPdfStorage signedPdfStorage,
        DocuWareOAuthTokenService docuWareTokenService,
        DocuWareDocumentService docuWareDocumentService,
        AdobeUserTokenService adobeUserTokenService,
        AdobeSignService adobeSignService,
        ILogger<IndexModel> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));

        _signedPdfStorage = signedPdfStorage
            ?? throw new ArgumentNullException(nameof(signedPdfStorage));

        _docuWareTokenService = docuWareTokenService
            ?? throw new ArgumentNullException(nameof(docuWareTokenService));

        _docuWareDocumentService = docuWareDocumentService
            ?? throw new ArgumentNullException(nameof(docuWareDocumentService));

        _adobeUserTokenService = adobeUserTokenService
            ?? throw new ArgumentNullException(nameof(adobeUserTokenService));

        _adobeSignService = adobeSignService
            ?? throw new ArgumentNullException(nameof(adobeSignService));

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // ------------------------------------------------------
    // Page data
    // ------------------------------------------------------

    public IList<AdobeAgreementWorkflow> Documents { get; private set; } =
        new List<AdobeAgreementWorkflow>();

    public int TotalDocuments =>
        Documents.Count(x =>
            IsAdobeSigned(x.Status) ||
            x.IsAvailableInFileCabinet);

    public int SavedDocuments =>
        Documents.Count(x => x.IsAvailableInFileCabinet);

    public int ArchivedDocuments =>
        Documents.Count(x => x.IsArchived);

    public int PendingArchiveDocuments =>
        Documents.Count(x =>
            x.IsAvailableInFileCabinet &&
            !x.IsArchived &&
            !string.Equals(
                x.DocuWareArchiveStatus,
                "Failed",
                StringComparison.OrdinalIgnoreCase));

    public int FailedArchiveDocuments =>
        Documents.Count(x =>
            string.Equals(
                x.DocuWareArchiveStatus,
                "Failed",
                StringComparison.OrdinalIgnoreCase));

    public bool IsLimited { get; private set; }

    // ------------------------------------------------------
    // Response security headers
    // ------------------------------------------------------

    private void SetPrivateResponseHeaders()
    {
        Response.Headers["Cache-Control"] =
            "private, no-store, no-cache, max-age=0";

        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    // ------------------------------------------------------
    // Current employee identity
    // ------------------------------------------------------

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

    // ------------------------------------------------------
    // Input validation
    // ------------------------------------------------------

    private static bool IsValidIdentifier(
        string? value,
        int maximumLength)
    {
        return !string.IsNullOrWhiteSpace(value) &&
               value.Length <= maximumLength &&
               !value.Any(char.IsControl);
    }

    // ------------------------------------------------------
    // Adobe status helper
    // ------------------------------------------------------

    public static bool IsAdobeSigned(string? status)
    {
        return string.Equals(
                   status,
                   "SIGNED",
                   StringComparison.OrdinalIgnoreCase)
               ||
               string.Equals(
                   status,
                   "COMPLETED",
                   StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------
    // Safe error handling
    // ------------------------------------------------------

    private static string SafeFailureMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "The operation could not be completed.";
        }

        var safeMessage = new string(
            message
                .Where(c =>
                    !char.IsControl(c) ||
                    c == ' ')
                .Take(MaxFailureMessageLength)
                .ToArray());

        return string.IsNullOrWhiteSpace(safeMessage)
            ? "The operation could not be completed."
            : safeMessage;
    }

    private static string SafeAuditDescription(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "The operation could not be completed.";
        }

        return new string(
            message
                .Where(c =>
                    !char.IsControl(c) ||
                    c == ' ')
                .Take(MaxAuditDescriptionLength)
                .ToArray());
    }

    // ------------------------------------------------------
    // Safe filename handling
    // ------------------------------------------------------

    private static string GetSafePdfFileName(
        string? originalFileName,
        int workflowId)
    {
        var fileName = originalFileName ?? string.Empty;

        // Remove both Windows and Unix path components.
        fileName = fileName.Replace('\\', '/');

        var separator = fileName.LastIndexOf('/');

        if (separator >= 0)
        {
            fileName = fileName[(separator + 1)..];
        }

        // Explicitly remove invalid characters for both Windows
        // and Unix environments.
        fileName = new string(
            fileName
                .Where(c =>
                    !char.IsControl(c) &&
                    !InvalidFileNameCharacters.Contains(c) &&
                    !Path.GetInvalidFileNameChars().Contains(c))
                .ToArray());

        fileName = fileName.Trim().Trim('.');

        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = $"SignedDocument-{workflowId}";
        }

        if (fileName.Length > 180)
        {
            fileName = fileName[..180];
        }

        if (!fileName.EndsWith(
            ".pdf",
            StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".pdf";
        }

        return fileName;
    }

    // ------------------------------------------------------
    // PDF validation
    // ------------------------------------------------------

    private static bool IsValidPdf(byte[]? file)
    {
        if (file == null ||
            file.Length < 5 ||
            file.LongLength > MaximumSignedPdfSizeBytes)
        {
            return false;
        }

        return file[0] == (byte)'%' &&
               file[1] == (byte)'P' &&
               file[2] == (byte)'D' &&
               file[3] == (byte)'F' &&
               file[4] == (byte)'-';
    }

    // ------------------------------------------------------
    // Load File Cabinet
    // ------------------------------------------------------

    public async Task<IActionResult> OnGetAsync(
        CancellationToken cancellationToken)
    {
        SetPrivateResponseHeaders();

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        var results = await _db.AdobeAgreementWorkflows
            .AsNoTracking()
            .Where(x =>
                x.UserId == userId &&
                !x.IsDeleted)
            .OrderByDescending(x => x.SentAtUtc)
            .ThenByDescending(x => x.Id)
            .Take(MaxDisplayedDocuments + 1)
            .ToListAsync(cancellationToken);

        IsLimited = results.Count > MaxDisplayedDocuments;

        Documents = results
            .Take(MaxDisplayedDocuments)
            .ToList();

        return Page();
    }

    // ------------------------------------------------------
    // Move document to Recycle Bin
    // ------------------------------------------------------

    public async Task<IActionResult> OnPostMoveToRecycleBinAsync(
        int id,
        CancellationToken cancellationToken)
    {
        SetPrivateResponseHeaders();

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (id <= 0)
        {
            return NotFound();
        }

        var document = await _db.AdobeAgreementWorkflows
            .SingleOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.UserId == userId &&
                    !x.IsDeleted,
                cancellationToken);

        if (document == null)
        {
            return NotFound();
        }

        if (document.ArchiveInProgress)
        {
            TempData["ErrorMessage"] =
                "This document is currently being saved to DocuWare. Please try again after that operation finishes.";

            return RedirectToPage();
        }

        var deletedAt = DateTime.UtcNow;

        document.IsDeleted = true;
        document.DeletedAtUtc = deletedAt;
        document.UpdatedAtUtc = deletedAt;

        AuditTrailWriter.Record(
            _db,
            document,
            "MovedToRecycleBin",
            SafeAuditDescription(
                "The document workflow was moved to the Recycle Bin."),
            AuditTrailWriter.GetActorName(User),
            "Application",
            actorUserId: userId);

        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Workflow {WorkflowId} was moved to the Recycle Bin.",
            document.Id);

        TempData["SuccessMessage"] =
            "The document was moved to the Recycle Bin.";

        return RedirectToPage();
    }

    // ------------------------------------------------------
    // Save completed Adobe PDF locally
    // ------------------------------------------------------

    public async Task<IActionResult> OnPostSaveToFileCabinetAsync(
        int id,
        CancellationToken cancellationToken)
    {
        SetPrivateResponseHeaders();

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (id <= 0)
        {
            return NotFound();
        }

        var document = await _db.AdobeAgreementWorkflows
            .SingleOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.UserId == userId &&
                    !x.IsDeleted,
                cancellationToken);

        if (document == null)
        {
            return NotFound();
        }

        if (!IsValidIdentifier(
            document.AgreementId,
            MaxAgreementIdLength))
        {
            TempData["ErrorMessage"] =
                "The Adobe Sign agreement ID is missing or invalid.";

            return RedirectToPage();
        }

        // If a path is already recorded, attempt to open it through
        // the storage service rather than trusting File.Exists on
        // a constructed absolute path.
        if (!string.IsNullOrWhiteSpace(document.SignedPdfPath))
        {
            try
            {
                await using var existingPdf =
                    _signedPdfStorage.OpenRead(document.SignedPdfPath);

                if (existingPdf.CanRead)
                {
                    TempData["SuccessMessage"] =
                        "The signed PDF is already saved locally.";

                    return RedirectToPage();
                }
            }
            catch (FileNotFoundException)
            {
                _logger.LogWarning(
                    "Stored signed PDF is missing for workflow {WorkflowId}.",
                    document.Id);
            }
            catch (DirectoryNotFoundException)
            {
                _logger.LogWarning(
                    "Stored signed PDF directory is missing for workflow {WorkflowId}.",
                    document.Id);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    "Could not validate local PDF storage for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                    document.Id,
                    ex.GetType().Name);

                TempData["ErrorMessage"] =
                    "The existing local PDF could not be checked. Please try again.";

                return RedirectToPage();
            }

            // The stored file is missing. Clear the stale reference.
            document.SignedPdfPath = null;
            document.SignedPdfSavedAtUtc = null;
            document.SignedPdfSizeBytes = null;

            document.UpdatedAtUtc = DateTime.UtcNow;

            await _db.SaveChangesAsync(cancellationToken);
        }

        try
        {
            var adobeToken =
                await _adobeUserTokenService.GetValidTokenAsync(
                    userId,
                    cancellationToken);

            if (adobeToken == null ||
                string.IsNullOrWhiteSpace(adobeToken.AccessToken) ||
                string.IsNullOrWhiteSpace(adobeToken.ApiAccessPoint))
            {
                throw new InvalidOperationException(
                    "The Adobe Sign connection is incomplete.");
            }

            // Verify the agreement status directly with Adobe.
            var adobeStatus =
                await _adobeSignService.GetAgreementStatusAsync(
                    document.AgreementId!,
                    adobeToken.AccessToken,
                    adobeToken.ApiAccessPoint,
                    cancellationToken);

            if (!IsAdobeSigned(adobeStatus))
            {
                if (!string.IsNullOrWhiteSpace(adobeStatus))
                {
                    document.Status = adobeStatus;
                    document.UpdatedAtUtc = DateTime.UtcNow;

                    await _db.SaveChangesAsync(cancellationToken);
                }

                TempData["ErrorMessage"] =
                    "The agreement is not ready to save yet. Adobe Sign must report that all required signatures are completed.";

                return RedirectToPage();
            }

            // Download the signed PDF.
            var signedPdf =
                await _adobeSignService.DownloadSignedDocumentAsync(
                    document.AgreementId!,
                    adobeToken.AccessToken,
                    adobeToken.ApiAccessPoint,
                    cancellationToken);

            if (!IsValidPdf(signedPdf))
            {
                throw new InvalidOperationException(
                    "The downloaded signed PDF is invalid, empty, or exceeds the permitted size.");
            }

            // Save through the dedicated storage service.
            var relativePath =
                await _signedPdfStorage.SaveAsync(
                    userId,
                    document.AgreementId!,
                    signedPdf!,
                    cancellationToken);

            if (string.IsNullOrWhiteSpace(relativePath) ||
                relativePath.Length > 1024 ||
                relativePath.Any(char.IsControl))
            {
                throw new InvalidOperationException(
                    "The signed PDF storage operation did not return a valid path.");
            }

            var savedAt = DateTime.UtcNow;
            var previousStatus = document.Status;

            document.SignedPdfPath = relativePath;
            document.SignedPdfSavedAtUtc = savedAt;
            document.SignedPdfSizeBytes = signedPdf!.LongLength;

            document.Status = "Signed";
            document.FailureMessage = null;
            document.UpdatedAtUtc = savedAt;

            AuditTrailWriter.Record(
                _db,
                document,
                "SignedPdfSaved",
                SafeAuditDescription(
                    $"The completed signed PDF was saved in the local File Cabinet ({signedPdf.LongLength:N0} bytes)."),
                AuditTrailWriter.GetActorName(User),
                "AdobeSign",
                actorUserId: userId,
                previousStatus: previousStatus,
                newStatus: document.Status);

            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Signed PDF saved for workflow {WorkflowId}. Size: {SizeBytes} bytes.",
                document.Id,
                signedPdf.LongLength);

            TempData["SuccessMessage"] =
                "The signed PDF was successfully saved to the local File Cabinet.";
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Failed to download and save signed PDF for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                document.Id,
                ex.GetType().Name);

            var previousStatus = document.Status;

            document.FailureMessage =
                SafeFailureMessage(
                    "The signed PDF could not be downloaded or saved locally.");

            document.UpdatedAtUtc = DateTime.UtcNow;

            try
            {
                AuditTrailWriter.Record(
                    _db,
                    document,
                    "SignedPdfSaveFailed",
                    SafeAuditDescription(
                        "The signed PDF could not be downloaded or saved locally."),
                    AuditTrailWriter.GetActorName(User),
                    "AdobeSign",
                    actorUserId: userId,
                    previousStatus: previousStatus,
                    newStatus: previousStatus);

                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception saveException)
            {
                _logger.LogError(
                    "Could not save the PDF failure status or audit event for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                    document.Id,
                    saveException.GetType().Name);
            }

            TempData["ErrorMessage"] =
                "The signed PDF could not be saved locally. Please check the Adobe Sign connection and try again.";
        }

        return RedirectToPage();
    }

    // ------------------------------------------------------
    // Download locally saved signed PDF
    // ------------------------------------------------------

    public async Task<IActionResult> OnGetDownloadAsync(
        int id,
        CancellationToken cancellationToken)
    {
        SetPrivateResponseHeaders();

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (id <= 0)
        {
            return NotFound();
        }

        var document = await _db.AdobeAgreementWorkflows
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.UserId == userId &&
                    !x.IsDeleted,
                cancellationToken);

        if (document == null)
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(document.SignedPdfPath))
        {
            return NotFound(
                "The signed PDF is not available in local storage.");
        }

        try
        {
            var stream = _signedPdfStorage.OpenRead(
                document.SignedPdfPath);

            if (stream == null || !stream.CanRead)
            {
                stream?.Dispose();

                return NotFound(
                    "The signed PDF is not available in local storage.");
            }

            var downloadFileName = GetSafePdfFileName(
                document.FileName,
                document.Id);

            return File(
                stream,
                "application/pdf",
                downloadFileName);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            return NotFound(
                "The signed PDF file could not be found in local storage.");
        }
        catch (DirectoryNotFoundException)
        {
            return NotFound(
                "The signed PDF file could not be found in local storage.");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Failed to download signed PDF for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                id,
                ex.GetType().Name);

            TempData["ErrorMessage"] =
                "The signed PDF could not be downloaded. Please try again.";

            return RedirectToPage();
        }
    }

    // ------------------------------------------------------
    // Preview locally saved signed PDF in the browser
    // ------------------------------------------------------

    public async Task<IActionResult> OnGetPreviewAsync(
        int id,
        CancellationToken cancellationToken)
    {
        SetPrivateResponseHeaders();

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (id <= 0)
        {
            return NotFound();
        }

        // Only retrieve workflows belonging to the signed-in user.
        var document = await _db.AdobeAgreementWorkflows
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.UserId == userId &&
                    !x.IsDeleted,
                cancellationToken);

        if (document == null)
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(document.SignedPdfPath) ||
            document.SignedPdfPath.Length > 1024 ||
            document.SignedPdfPath.Any(char.IsControl))
        {
            return NotFound(
                "The signed PDF is not available.");
        }

        try
        {
            var stream = _signedPdfStorage.OpenRead(
                document.SignedPdfPath);

            if (stream == null || !stream.CanRead)
            {
                stream?.Dispose();

                return NotFound(
                    "The signed PDF is not available.");
            }

            // Tell the browser to display the PDF rather than download it.
            Response.Headers["Content-Disposition"] = "inline";

            return File(
                stream,
                "application/pdf");
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            return NotFound(
                "The signed PDF could not be found.");
        }
        catch (DirectoryNotFoundException)
        {
            return NotFound(
                "The signed PDF could not be found.");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Failed to preview signed PDF for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                id,
                ex.GetType().Name);

            return StatusCode(
                Microsoft.AspNetCore.Http.StatusCodes.Status500InternalServerError);
        }
    }

    // ------------------------------------------------------
    // Save locally stored PDF to original DocuWare document
    // ------------------------------------------------------

    public async Task<IActionResult> OnPostSaveToDocuWareAsync(
        int id,
        CancellationToken cancellationToken)
    {
        SetPrivateResponseHeaders();

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (id <= 0)
        {
            return NotFound();
        }

        var document = await _db.AdobeAgreementWorkflows
            .SingleOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.UserId == userId &&
                    !x.IsDeleted,
                cancellationToken);

        if (document == null)
        {
            return NotFound();
        }

        // Validate the stored PDF reference.
        if (string.IsNullOrWhiteSpace(document.SignedPdfPath) ||
            document.SignedPdfPath.Length > 1024 ||
            document.SignedPdfPath.Any(char.IsControl))
        {
            TempData["ErrorMessage"] =
                "Save the signed PDF to the local File Cabinet before saving it to DocuWare.";

            return RedirectToPage();
        }

        if (!IsValidIdentifier(
            document.OriginalDocumentId,
            MaxDocuWareIdLength))
        {
            TempData["ErrorMessage"] =
                "The original DocuWare document ID is missing or invalid.";

            return RedirectToPage();
        }

        if (!IsValidIdentifier(
            document.SectionId,
            MaxDocuWareIdLength))
        {
            TempData["ErrorMessage"] =
                "The original DocuWare document section ID is missing or invalid.";

            return RedirectToPage();
        }

        if (document.IsArchived)
        {
            TempData["SuccessMessage"] =
                "This signed PDF has already been saved to DocuWare.";

            return RedirectToPage();
        }

        // Verify the local file can be opened through the storage service.
        try
        {
            await using var validationStream =
                _signedPdfStorage.OpenRead(document.SignedPdfPath);

            if (!validationStream.CanRead)
            {
                TempData["ErrorMessage"] =
                    "The locally saved signed PDF cannot be read. Please save it again from Adobe Sign.";

                return RedirectToPage();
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
                "Could not validate the stored PDF for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                document.Id,
                ex.GetType().Name);

            TempData["ErrorMessage"] =
                "The stored PDF could not be validated. Please save it again from Adobe Sign.";

            return RedirectToPage();
        }

        // Check for an active or stale archive attempt.
        var now = DateTime.UtcNow;
        var staleBefore = now.Subtract(ArchiveLockDuration);

        // If the timestamp is missing, treat the lock as active.
        // This avoids silently overriding an unknown in-progress state.
        if (document.ArchiveInProgress &&
            (!document.LastArchiveAttemptUtc.HasValue ||
             document.LastArchiveAttemptUtc.Value > staleBefore))
        {
            TempData["ErrorMessage"] =
                "This document is already being saved to DocuWare. Please wait before trying again.";

            return RedirectToPage();
        }

        if (document.ArchiveAttempts < 0 ||
            document.ArchiveAttempts == int.MaxValue)
        {
            TempData["ErrorMessage"] =
                "The archive attempt limit has been reached. Please contact an administrator.";

            return RedirectToPage();
        }

        // Mark the archive operation as in progress.
        var previousArchiveStatus = document.DocuWareArchiveStatus;

        document.DocuWareArchiveStatus = "Processing";
        document.DocuWareArchiveError = null;
        document.ArchiveInProgress = true;
        document.ArchiveAttempts++;
        document.LastArchiveAttemptUtc = now;
        document.UpdatedAtUtc = now;

        AuditTrailWriter.Record(
            _db,
            document,
            "DocuWareArchiveStarted",
            SafeAuditDescription(
                $"Attempt {document.ArchiveAttempts} started to replace the original DocuWare document section with the signed PDF."),
            AuditTrailWriter.GetActorName(User),
            "Application",
            actorUserId: userId,
            previousStatus: previousArchiveStatus,
            newStatus: "Processing");

        await _db.SaveChangesAsync(cancellationToken);

        try
        {
            // Obtain the user's DocuWare access token.
            var docuWareAccessToken =
                await _docuWareTokenService.GetValidAccessTokenAsync(
                    userId,
                    cancellationToken);

            if (string.IsNullOrWhiteSpace(docuWareAccessToken))
            {
                throw new InvalidOperationException(
                    "A valid DocuWare access token could not be obtained.");
            }

            // Open the stored signed PDF.
            await using var signedPdfStream =
                _signedPdfStorage.OpenRead(
                    document.SignedPdfPath);

            if (!signedPdfStream.CanRead)
            {
                throw new InvalidOperationException(
                    "The stored signed PDF cannot be read.");
            }

            // Prepare a safe replacement filename.
            var replacementFileName = GetSafePdfFileName(
                document.FileName,
                document.Id);

            // Replace the original DocuWare document section.
            await _docuWareDocumentService.ReplaceDocumentSectionAsync(
                document.OriginalDocumentId!,
                document.SectionId!,
                signedPdfStream,
                replacementFileName,
                docuWareAccessToken,
                cancellationToken);

            // Record successful archive.
            var archivedAt = DateTime.UtcNow;

            document.ArchivedDocumentId =
                document.OriginalDocumentId;

            document.ArchivedAtUtc = archivedAt;
            document.CompletedAtUtc = archivedAt;

            document.DocuWareArchiveStatus = "Saved";
            document.DocuWareArchiveError = null;
            document.ArchiveInProgress = false;

            document.Status = "Completed";
            document.FailureMessage = null;
            document.UpdatedAtUtc = archivedAt;

            AuditTrailWriter.Record(
                _db,
                document,
                "DocuWareArchiveSucceeded",
                SafeAuditDescription(
                    "The signed PDF was successfully saved to the original DocuWare document. The original document ID was preserved."),
                AuditTrailWriter.GetActorName(User),
                "DocuWare",
                actorUserId: userId,
                previousStatus: "Processing",
                newStatus: "Saved");

            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Signed PDF for workflow {WorkflowId} was saved to DocuWare.",
                document.Id);

            TempData["SuccessMessage"] =
                "The signed PDF was successfully saved to the original DocuWare document.";
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // The external DocuWare operation may have completed even
            // if this request was cancelled before receiving its response.
            // Keep the Processing lock so another request does not
            // immediately submit a potentially duplicate replacement.
            document.DocuWareArchiveStatus = "Processing";
            document.DocuWareArchiveError =
                "The archive operation was interrupted. Its final status must be checked before retrying.";

            document.ArchiveInProgress = true;
            document.UpdatedAtUtc = DateTime.UtcNow;

            try
            {
                AuditTrailWriter.Record(
                    _db,
                    document,
                    "DocuWareArchiveInterrupted",
                    SafeAuditDescription(
                        "The DocuWare archive request was interrupted. The operation may require status verification before retrying."),
                    AuditTrailWriter.GetActorName(User),
                    "DocuWare",
                    actorUserId: userId,
                    previousStatus: "Processing",
                    newStatus: "Processing");

                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception saveException)
            {
                _logger.LogError(
                    "Could not persist the interrupted archive state for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                    document.Id,
                    saveException.GetType().Name);
            }

            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Failed to save signed PDF for workflow {WorkflowId} to DocuWare. Exception type: {ExceptionType}.",
                document.Id,
                ex.GetType().Name);

            document.DocuWareArchiveStatus = "Failed";

            document.DocuWareArchiveError =
                SafeFailureMessage(
                    "The signed PDF could not be saved to DocuWare.");

            document.ArchiveInProgress = false;
            document.UpdatedAtUtc = DateTime.UtcNow;

            try
            {
                AuditTrailWriter.Record(
                    _db,
                    document,
                    "DocuWareArchiveFailed",
                    SafeAuditDescription(
                        "The signed PDF could not be saved to DocuWare."),
                    AuditTrailWriter.GetActorName(User),
                    "DocuWare",
                    actorUserId: userId,
                    previousStatus: "Processing",
                    newStatus: "Failed");

                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception saveException)
            {
                _logger.LogError(
                    "Could not save DocuWare archive failure status or audit event for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                    document.Id,
                    saveException.GetType().Name);
            }

            TempData["ErrorMessage"] =
                "The signed PDF remains saved in the local File Cabinet, but DocuWare could not be updated. You can retry the DocuWare save.";
        }

        return RedirectToPage();
    }

    // ------------------------------------------------------
    // File size display helper
    // ------------------------------------------------------

    public static string FormatFileSize(long? sizeInBytes)
    {
        if (!sizeInBytes.HasValue ||
            sizeInBytes.Value <= 0)
        {
            return "Unknown size";
        }

        double size = sizeInBytes.Value;

        string[] units =
        {
            "B",
            "KB",
            "MB",
            "GB"
        };

        var unitIndex = 0;

        while (size >= 1024 &&
               unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return $"{size:0.##} {units[unitIndex]}";
    }
}
