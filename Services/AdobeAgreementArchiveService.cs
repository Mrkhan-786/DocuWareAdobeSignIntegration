using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Services;

public class AdobeAgreementArchiveService : IAdobeAgreementArchiveService
{
    private static readonly TimeSpan StaleArchiveLockAge =
        TimeSpan.FromMinutes(20);

    private const long MaximumSignedPdfSizeBytes =
        50L * 1024L * 1024L;

    private const string ArchiveProcessing = "Processing";
    private const string ArchiveSaved = "Saved";
    private const string ArchiveFailed = "Failed";

    private const string SafeArchiveFailureMessage =
        "The signed document could not be archived in DocuWare. Please retry or contact an administrator.";

    private readonly ApplicationDbContext _db;
    private readonly AdobeUserTokenService _adobeUserTokenService;
    private readonly AdobeSignService _adobeSignService;
    private readonly IAdobeSignedPdfStorage _signedPdfStorage;
    private readonly DocuWareOAuthTokenService _docuWareTokenService;
    private readonly DocuWareDocumentService _docuWareDocumentService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AdobeAgreementArchiveService> _logger;

    public AdobeAgreementArchiveService(
        ApplicationDbContext db,
        AdobeUserTokenService adobeUserTokenService,
        AdobeSignService adobeSignService,
        IAdobeSignedPdfStorage signedPdfStorage,
        DocuWareOAuthTokenService docuWareTokenService,
        DocuWareDocumentService docuWareDocumentService,
        IConfiguration configuration,
        ILogger<AdobeAgreementArchiveService> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));

        _adobeUserTokenService =
            adobeUserTokenService
            ?? throw new ArgumentNullException(nameof(adobeUserTokenService));

        _adobeSignService =
            adobeSignService
            ?? throw new ArgumentNullException(nameof(adobeSignService));

        _signedPdfStorage =
            signedPdfStorage
            ?? throw new ArgumentNullException(nameof(signedPdfStorage));

        _docuWareTokenService =
            docuWareTokenService
            ?? throw new ArgumentNullException(nameof(docuWareTokenService));

        _docuWareDocumentService =
            docuWareDocumentService
            ?? throw new ArgumentNullException(nameof(docuWareDocumentService));

        _configuration =
            configuration
            ?? throw new ArgumentNullException(nameof(configuration));

        _logger =
            logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    // ======================================================
    // VERIFY COMPLETION AND ARCHIVE TO DOCUWARE
    // ======================================================

    public async Task MarkAgreementSignedAsync(
        string agreementId,
        string? notificationId,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidIdentifier(agreementId, 128))
        {
            throw new ArgumentException(
                "A valid Adobe agreement ID is required.",
                nameof(agreementId));
        }

        agreementId = agreementId.Trim();

        var workflow = await _db.AdobeAgreementWorkflows
            .FirstOrDefaultAsync(
                x => x.AgreementId == agreementId,
                cancellationToken);

        if (workflow == null)
        {
            _logger.LogWarning(
                "No workflow was found for the supplied Adobe agreement.");

            return;
        }

        if (workflow.IsDeleted)
        {
            _logger.LogWarning(
                "Archiving was skipped because the workflow is in the Recycle Bin.");

            return;
        }

        if (workflow.IsArchived)
        {
            _logger.LogInformation(
                "The Adobe agreement is already archived in DocuWare.");

            return;
        }

        if (!IsValidIdentifier(workflow.UserId, 450))
        {
            _logger.LogError(
                "The archive workflow contains an invalid owner identifier.");

            return;
        }

        var previousArchiveStatus = workflow.DocuWareArchiveStatus;
        var previousWorkflowStatus = workflow.Status;

        var now = DateTime.UtcNow;
        var staleBefore = now.Subtract(StaleArchiveLockAge);

        // Atomically claim the archive operation.
        var claimedRows = await _db.AdobeAgreementWorkflows
            .Where(x =>
                x.Id == workflow.Id &&
                !x.IsDeleted &&
                x.DocuWareArchiveStatus != ArchiveSaved &&
                (!x.ArchiveInProgress ||
                 x.LastArchiveAttemptUtc == null ||
                 x.LastArchiveAttemptUtc < staleBefore))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.ArchiveInProgress, true)
                    .SetProperty(x => x.DocuWareArchiveStatus, ArchiveProcessing)
                    .SetProperty(x => x.DocuWareArchiveError, (string?)null)
                    .SetProperty(
                        x => x.ArchiveAttempts,
                        x => x.ArchiveAttempts + 1)
                    .SetProperty(x => x.LastArchiveAttemptUtc, now)
                    .SetProperty(x => x.UpdatedAtUtc, now),
                cancellationToken);

        if (claimedRows == 0)
        {
            _logger.LogInformation(
                "The archive operation was not claimed because it is already archived, deleted, or another attempt is active.");

            return;
        }

        // ExecuteUpdateAsync bypasses EF's change tracker.
        await _db.Entry(workflow).ReloadAsync(CancellationToken.None);

        try
        {
            AuditTrailWriter.Record(
                _db,
                workflow,
                "DocuWareArchiveStarted",
                $"Attempt {workflow.ArchiveAttempts} started to archive the completed Adobe agreement.",
                "Adobe Sign",
                "AdobeSign",
                previousStatus: previousArchiveStatus,
                newStatus: ArchiveProcessing);

            await _db.SaveChangesAsync(CancellationToken.None);

            // --------------------------------------------------
            // 1. VALIDATE ORIGINAL DOCUWARE TARGET
            // --------------------------------------------------

            if (!IsValidIdentifier(workflow.OriginalDocumentId, 256))
            {
                throw new InvalidOperationException(
                    "The original DocuWare document identifier is invalid.");
            }

            if (!IsValidIdentifier(workflow.SectionId, 256))
            {
                throw new InvalidOperationException(
                    "The original DocuWare section identifier is invalid.");
            }

            if (!IsValidIdentifier(workflow.FileCabinetId, 256))
            {
                throw new InvalidOperationException(
                    "The DocuWare File Cabinet identifier is invalid.");
            }

            var configuredCabinetId =
                _configuration["DocuWare:FileCabinetId"];

            if (!IsValidIdentifier(configuredCabinetId, 256))
            {
                throw new InvalidOperationException(
                    "The configured DocuWare File Cabinet identifier is missing or invalid.");
            }

            if (!string.Equals(
                    workflow.FileCabinetId,
                    configuredCabinetId.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The workflow File Cabinet does not match the configured File Cabinet.");
            }

            // --------------------------------------------------
            // 2. VERIFY THE ACTUAL ADOBE AGREEMENT STATUS
            // --------------------------------------------------

            var adobeToken =
                await _adobeUserTokenService.GetValidTokenAsync(
                    workflow.UserId,
                    cancellationToken);

            if (adobeToken == null ||
                string.IsNullOrWhiteSpace(adobeToken.AccessToken) ||
                string.IsNullOrWhiteSpace(adobeToken.ApiAccessPoint))
            {
                throw new InvalidOperationException(
                    "A valid Adobe Sign token could not be obtained.");
            }

            var agreementStatus =
                await _adobeSignService.GetAgreementStatusAsync(
                    agreementId,
                    adobeToken.AccessToken,
                    adobeToken.ApiAccessPoint,
                    cancellationToken);

            if (!IsAdobeAgreementSigned(agreementStatus))
            {
                _logger.LogInformation(
                    "Adobe Sign has not confirmed completion. Archiving is deferred.");

                workflow.DocuWareArchiveStatus = previousArchiveStatus;
                workflow.DocuWareArchiveError = null;
                workflow.ArchiveInProgress = false;
                workflow.UpdatedAtUtc = DateTime.UtcNow;

                AuditTrailWriter.Record(
                    _db,
                    workflow,
                    "DocuWareArchiveDeferred",
                    "Archiving was deferred because Adobe Sign has not confirmed that the agreement is complete.",
                    "Adobe Sign",
                    "AdobeSign",
                    previousStatus: ArchiveProcessing,
                    newStatus: previousArchiveStatus);

                await _db.SaveChangesAsync(CancellationToken.None);
                return;
            }

            workflow.Status = "Signed";

            if (!string.Equals(
                    previousWorkflowStatus,
                    "Signed",
                    StringComparison.OrdinalIgnoreCase))
            {
                AuditTrailWriter.Record(
                    _db,
                    workflow,
                    "AgreementSigned",
                    "Adobe Sign confirmed that all required recipients completed signing.",
                    "Adobe Sign",
                    "AdobeSign",
                    previousStatus: previousWorkflowStatus,
                    newStatus: "Signed");
            }

            await _db.SaveChangesAsync(CancellationToken.None);

            // --------------------------------------------------
            // 3. GET COMPLETED SIGNED PDF
            // --------------------------------------------------

            byte[] signedPdf;

            var existingLocalPdfPath =
                !string.IsNullOrWhiteSpace(workflow.SignedPdfPath)
                    ? _signedPdfStorage.GetAbsolutePath(workflow.SignedPdfPath)
                    : null;

            if (!string.IsNullOrWhiteSpace(existingLocalPdfPath) &&
                File.Exists(existingLocalPdfPath))
            {
                var fileInfo = new FileInfo(existingLocalPdfPath);

                if (fileInfo.Length <= 0 ||
                    fileInfo.Length > MaximumSignedPdfSizeBytes)
                {
                    throw new InvalidOperationException(
                        "The stored signed PDF has an invalid file size.");
                }

                signedPdf = await File.ReadAllBytesAsync(
                    existingLocalPdfPath,
                    cancellationToken);

                _logger.LogInformation(
                    "Reusing the existing local signed PDF. Size: {FileSizeBytes} bytes.",
                    signedPdf.LongLength);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(workflow.SignedPdfPath))
                {
                    _logger.LogWarning(
                        "The stored local signed PDF is missing. A fresh copy will be requested from Adobe Sign.");

                    workflow.SignedPdfPath = null;
                    workflow.SignedPdfSavedAtUtc = null;
                    workflow.SignedPdfSizeBytes = null;

                    await _db.SaveChangesAsync(CancellationToken.None);
                }

                signedPdf =
                    await _adobeSignService.DownloadSignedDocumentAsync(
                        agreementId,
                        adobeToken.AccessToken,
                        adobeToken.ApiAccessPoint,
                        cancellationToken);

                _logger.LogInformation(
                    "Downloaded the completed signed PDF from Adobe Sign. Size: {FileSizeBytes} bytes.",
                    signedPdf?.LongLength ?? 0);
            }

            if (signedPdf == null ||
                signedPdf.Length == 0 ||
                signedPdf.LongLength > MaximumSignedPdfSizeBytes ||
                !IsPdfContent(signedPdf))
            {
                throw new InvalidOperationException(
                    "Adobe Sign did not provide a valid PDF within the permitted size limit.");
            }

            // --------------------------------------------------
            // 4. GET DOCUWARE ACCESS TOKEN
            // --------------------------------------------------

            var docuWareAccessToken =
                await _docuWareTokenService.GetValidAccessTokenAsync(
                    workflow.UserId,
                    cancellationToken);

            if (string.IsNullOrWhiteSpace(docuWareAccessToken))
            {
                throw new InvalidOperationException(
                    "A valid DocuWare access token could not be obtained.");
            }

            // --------------------------------------------------
            // 5. PREPARE SAFE REPLACEMENT FILENAME
            // --------------------------------------------------

            var replacementFileName =
                CreateSafePdfFileName(
                    workflow.FileName,
                    workflow.Id);

            // --------------------------------------------------
            // 6. REPLACE THE ORIGINAL DOCUWARE SECTION
            // --------------------------------------------------

            await using (var signedPdfStream =
                new MemoryStream(signedPdf, writable: false))
            {
                await _docuWareDocumentService.ReplaceDocumentSectionAsync(
                    workflow.OriginalDocumentId,
                    workflow.SectionId,
                    signedPdfStream,
                    replacementFileName,
                    docuWareAccessToken,
                    cancellationToken);
            }

            // --------------------------------------------------
            // 7. RECORD CONFIRMED DOCUWARE ARCHIVE
            // --------------------------------------------------

            var archivedAtUtc = DateTime.UtcNow;

            workflow.ArchivedDocumentId =
                workflow.OriginalDocumentId;

            workflow.ArchivedAtUtc = archivedAtUtc;
            workflow.CompletedAtUtc = archivedAtUtc;

            workflow.DocuWareArchiveStatus = ArchiveSaved;
            workflow.DocuWareArchiveError = null;
            workflow.ArchiveInProgress = false;

            workflow.Status = "Completed";
            workflow.FailureMessage = null;
            workflow.UpdatedAtUtc = archivedAtUtc;

            AuditTrailWriter.Record(
                _db,
                workflow,
                "DocuWareArchiveSucceeded",
                "The completed signed PDF was successfully saved to the original DocuWare document.",
                "DocuWare",
                "DocuWare",
                previousStatus: ArchiveProcessing,
                newStatus: ArchiveSaved);

            await _db.SaveChangesAsync(CancellationToken.None);

            _logger.LogInformation(
                "The completed Adobe agreement was successfully archived in DocuWare. Size: {FileSizeBytes} bytes.",
                signedPdf.LongLength);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "The DocuWare archive operation was cancelled.");

            workflow.DocuWareArchiveStatus = previousArchiveStatus;
            workflow.DocuWareArchiveError = null;
            workflow.ArchiveInProgress = false;
            workflow.UpdatedAtUtc = DateTime.UtcNow;

            try
            {
                AuditTrailWriter.Record(
                    _db,
                    workflow,
                    "DocuWareArchiveCancelled",
                    "The automatic DocuWare archive operation was cancelled. The agreement remains available for a later retry.",
                    "Application",
                    "System",
                    previousStatus: ArchiveProcessing,
                    newStatus: previousArchiveStatus);

                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception saveException)
            {
                _logger.LogError(
                    "Could not reset the archive state after cancellation. Exception type: {ExceptionType}.",
                    saveException.GetType().Name);
            }

            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Automatic DocuWare archiving failed. Exception type: {ExceptionType}.",
                ex.GetType().Name);

            workflow.DocuWareArchiveStatus = ArchiveFailed;
            workflow.DocuWareArchiveError = SafeArchiveFailureMessage;
            workflow.ArchiveInProgress = false;
            workflow.UpdatedAtUtc = DateTime.UtcNow;

            try
            {
                AuditTrailWriter.Record(
                    _db,
                    workflow,
                    "DocuWareArchiveFailed",
                    SafeArchiveFailureMessage,
                    "DocuWare",
                    "DocuWare",
                    previousStatus: ArchiveProcessing,
                    newStatus: ArchiveFailed);

                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception saveException)
            {
                _logger.LogError(
                    "Could not save the DocuWare archive failure state. Exception type: {ExceptionType}.",
                    saveException.GetType().Name);
            }

            throw;
        }
    }

    // ======================================================
    // ADOBE AGREEMENT STATUS CHECK
    // ======================================================

    private static bool IsAdobeAgreementSigned(string? agreementStatus)
    {
        return string.Equals(
                   agreementStatus?.Trim(),
                   "SIGNED",
                   StringComparison.OrdinalIgnoreCase)
               ||
               string.Equals(
                   agreementStatus?.Trim(),
                   "COMPLETED",
                   StringComparison.OrdinalIgnoreCase);
    }

    // ======================================================
    // IDENTIFIER VALIDATION
    // ======================================================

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

    // ======================================================
    // SAFE PDF FILENAME
    // ======================================================

    private static string CreateSafePdfFileName(
        string? originalFileName,
        int workflowId)
    {
        var fileName = Path.GetFileName(originalFileName ?? string.Empty);

        if (string.IsNullOrWhiteSpace(fileName))
        {
            return $"SignedDocument-{workflowId}.pdf";
        }

        foreach (var invalidCharacter in Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(invalidCharacter, '_');
        }

        fileName = new string(
            fileName.Where(c => !char.IsControl(c)).ToArray());

        if (string.IsNullOrWhiteSpace(fileName))
        {
            return $"SignedDocument-{workflowId}.pdf";
        }

        if (!fileName.EndsWith(
                ".pdf",
                StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".pdf";
        }

        const int maximumFileNameLength = 180;

        if (fileName.Length > maximumFileNameLength)
        {
            var baseName = Path.GetFileNameWithoutExtension(fileName);

            var maximumBaseLength = maximumFileNameLength - 4;

            fileName = baseName[..Math.Min(
                baseName.Length,
                maximumBaseLength)] + ".pdf";
        }

        return fileName;
    }

    // ======================================================
    // PDF CONTENT VALIDATION
    // ======================================================

    private static bool IsPdfContent(byte[]? bytes)
    {
        if (bytes == null || bytes.Length < 5)
        {
            return false;
        }

        var bytesToInspect = Math.Min(bytes.Length, 1028);

        return bytes
            .AsSpan(0, bytesToInspect)
            .IndexOf("%PDF-"u8) >= 0;
    }

    // ======================================================
    // SYNCHRONIZE PENDING AGREEMENTS
    // ======================================================

    public async Task<int> SyncPendingAgreementsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidIdentifier(userId, 450))
        {
            throw new ArgumentException(
                "A valid user ID is required.",
                nameof(userId));
        }

        userId = userId.Trim();

        _logger.LogInformation(
            "Starting Adobe agreement and DocuWare archive synchronization.");

        var pendingWorkflows =
            await _db.AdobeAgreementWorkflows
                .Where(x =>
                    x.UserId == userId &&
                    !x.IsDeleted &&
                    x.AgreementId != null &&
                    x.AgreementId != "" &&
                    x.DocuWareArchiveStatus != ArchiveSaved)
                .OrderBy(x => x.SentAtUtc)
                .ToListAsync(cancellationToken);

        var newlyArchivedCount = 0;
        var failedCount = 0;

        foreach (var workflow in pendingWorkflows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await MarkAgreementSignedAsync(
                    workflow.AgreementId,
                    notificationId: null,
                    cancellationToken);

                var refreshedWorkflow =
                    await _db.AdobeAgreementWorkflows
                        .AsNoTracking()
                        .FirstOrDefaultAsync(
                            x =>
                                x.AgreementId == workflow.AgreementId &&
                                x.UserId == userId,
                            cancellationToken);

                if (refreshedWorkflow?.IsArchived == true)
                {
                    newlyArchivedCount++;
                }
                else if (string.Equals(
                             refreshedWorkflow?.DocuWareArchiveStatus,
                             ArchiveFailed,
                             StringComparison.OrdinalIgnoreCase))
                {
                    failedCount++;
                }
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failedCount++;

                _logger.LogError(
                    "Could not synchronize an Adobe agreement into DocuWare. Exception type: {ExceptionType}.",
                    ex.GetType().Name);
            }
        }

        var alreadyArchivedCount =
            await _db.AdobeAgreementWorkflows
                .AsNoTracking()
                .CountAsync(
                    x =>
                        x.UserId == userId &&
                        !x.IsDeleted &&
                        x.DocuWareArchiveStatus == ArchiveSaved &&
                        x.ArchivedAtUtc != null,
                    cancellationToken);

        _logger.LogInformation(
            "Adobe and DocuWare synchronization completed. Newly archived: {NewlyArchivedCount}; already archived total: {AlreadyArchivedCount}; failed: {FailedCount}; checked: {TotalCount}.",
            newlyArchivedCount,
            alreadyArchivedCount,
            failedCount,
            pendingWorkflows.Count);

        return newlyArchivedCount;
    }
}