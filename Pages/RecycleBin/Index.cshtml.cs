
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

namespace DocuWareAdobeSignIntegration.Pages.RecycleBin;

[Authorize]
public class IndexModel : PageModel
{
    private const int MaxUserIdLength = 450;

    // Bounds the number of records handled by one bulk operation.
    // Run the operation again to process additional records.
    private const int MaxBulkOperationCount = 500;

    // Bounds the number of records loaded for display.
    private const int MaxDisplayedDocuments = 500;

    private const int MaxDisplayedFileNameLength = 180;

    private readonly ApplicationDbContext _db;
    private readonly IAdobeSignedPdfStorage _signedPdfStorage;
    private readonly ILogger<IndexModel> _logger;

    public IndexModel(
        ApplicationDbContext db,
        IAdobeSignedPdfStorage signedPdfStorage,
        ILogger<IndexModel> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));

        _signedPdfStorage = signedPdfStorage
            ?? throw new ArgumentNullException(nameof(signedPdfStorage));

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // ------------------------------------------------------
    // Page data
    // ------------------------------------------------------

    public IList<AdobeAgreementWorkflow> DeletedDocuments { get; private set; } =
        new List<AdobeAgreementWorkflow>();

    public int TotalDeletedDocuments =>
        DeletedDocuments.Count;

    public int LocallySavedDocuments =>
        DeletedDocuments.Count(x =>
            !string.IsNullOrWhiteSpace(x.SignedPdfPath));

    public bool IsLimited { get; private set; }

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
    // Safe display text
    // ------------------------------------------------------

    private static string GetSafeDisplayFileName(
        string? fileName,
        int workflowId)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return $"Document-{workflowId}";
        }

        // Strip Windows and Unix path components.
        var safeName = fileName.Replace('\\', '/');

        var separatorIndex = safeName.LastIndexOf('/');

        if (separatorIndex >= 0)
        {
            safeName = safeName[(separatorIndex + 1)..];
        }

        var invalidCharacters = Path.GetInvalidFileNameChars();

        safeName = new string(
            safeName
                .Where(c =>
                    !char.IsControl(c) &&
                    !invalidCharacters.Contains(c))
                .Take(MaxDisplayedFileNameLength)
                .ToArray());

        safeName = safeName.Trim().Trim('.');

        return string.IsNullOrWhiteSpace(safeName)
            ? $"Document-{workflowId}"
            : safeName;
    }

    // ------------------------------------------------------
    // Response headers
    // ------------------------------------------------------

    private void SetPrivateNoCacheHeaders()
    {
        Response.Headers["Cache-Control"] =
            "private, no-store, no-cache, max-age=0, must-revalidate";

        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    // ------------------------------------------------------
    // Load Recycle Bin
    // ------------------------------------------------------

    public async Task<IActionResult> OnGetAsync(
        CancellationToken cancellationToken)
    {
        SetPrivateNoCacheHeaders();

        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        var results = await _db.AdobeAgreementWorkflows
            .AsNoTracking()
            .Where(x =>
                x.UserId == userId &&
                x.IsDeleted)
            .OrderByDescending(x => x.DeletedAtUtc)
            .ThenByDescending(x => x.Id)
            .Take(MaxDisplayedDocuments + 1)
            .ToListAsync(cancellationToken);

        IsLimited = results.Count > MaxDisplayedDocuments;

        DeletedDocuments = results
            .Take(MaxDisplayedDocuments)
            .ToList();

        return Page();
    }

    // ------------------------------------------------------
    // Restore one document
    // ------------------------------------------------------

    public async Task<IActionResult> OnPostRestoreAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (id <= 0)
        {
            TempData["ErrorMessage"] =
                "The selected document ID is invalid.";

            return RedirectToPage();
        }

        var document = await _db.AdobeAgreementWorkflows
            .SingleOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.UserId == userId &&
                    x.IsDeleted,
                cancellationToken);

        if (document == null)
        {
            TempData["ErrorMessage"] =
                "The document could not be found in your Recycle Bin.";

            return RedirectToPage();
        }

        // Do not restore a workflow while an archive operation is running.
        if (document.ArchiveInProgress)
        {
            TempData["ErrorMessage"] =
                "This document is currently being processed by DocuWare. Please try again later.";

            return RedirectToPage();
        }

        document.IsDeleted = false;
        document.DeletedAtUtc = null;
        document.UpdatedAtUtc = DateTime.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Workflow {WorkflowId} was restored from the Recycle Bin.",
            document.Id);

        var displayName = GetSafeDisplayFileName(
            document.FileName,
            document.Id);

        TempData["SuccessMessage"] =
            $"'{displayName}' was successfully restored to your File Cabinet.";

        return RedirectToPage();
    }

    // ------------------------------------------------------
    // Restore all documents
    // ------------------------------------------------------

    public async Task<IActionResult> OnPostRestoreAllAsync(
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        var documents = await _db.AdobeAgreementWorkflows
            .Where(x =>
                x.UserId == userId &&
                x.IsDeleted)
            .OrderBy(x => x.DeletedAtUtc)
            .ThenBy(x => x.Id)
            .Take(MaxBulkOperationCount + 1)
            .ToListAsync(cancellationToken);

        if (documents.Count == 0)
        {
            TempData["ErrorMessage"] =
                "There are no documents to restore.";

            return RedirectToPage();
        }

        var hasMore = documents.Count > MaxBulkOperationCount;

        var eligibleDocuments = documents
            .Take(MaxBulkOperationCount)
            .ToList();

        var restoredAtUtc = DateTime.UtcNow;
        var restoredCount = 0;
        var skippedCount = 0;

        foreach (var document in eligibleDocuments)
        {
            if (document.ArchiveInProgress)
            {
                skippedCount++;
                continue;
            }

            document.IsDeleted = false;
            document.DeletedAtUtc = null;
            document.UpdatedAtUtc = restoredAtUtc;

            restoredCount++;
        }

        if (restoredCount > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "{DocumentCount} recycled workflows were restored.",
                restoredCount);
        }

        if (restoredCount > 0)
        {
            TempData["SuccessMessage"] =
                $"{restoredCount} document(s) were restored to your File Cabinet.";
        }

        if (skippedCount > 0)
        {
            TempData["ErrorMessage"] =
                $"{skippedCount} document(s) were not restored because a DocuWare archive operation was in progress.";
        }

        if (hasMore)
        {
            TempData["RecycleBinInfo"] =
                $"Only the first {MaxBulkOperationCount} records were processed. Run Restore All again to process additional records.";
        }

        return RedirectToPage();
    }

    // ------------------------------------------------------
    // Permanently delete one document
    // ------------------------------------------------------

    public async Task<IActionResult> OnPostPermanentlyDeleteAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        if (id <= 0)
        {
            TempData["ErrorMessage"] =
                "The selected document ID is invalid.";

            return RedirectToPage();
        }

        // Only this employee's recycled documents can be deleted.
        var document = await _db.AdobeAgreementWorkflows
            .SingleOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.UserId == userId &&
                    x.IsDeleted,
                cancellationToken);

        if (document == null)
        {
            TempData["ErrorMessage"] =
                "The document could not be found in your Recycle Bin.";

            return RedirectToPage();
        }

        if (document.ArchiveInProgress)
        {
            TempData["ErrorMessage"] =
                "This document is still being processed by DocuWare and cannot be permanently deleted yet.";

            return RedirectToPage();
        }

        var workflowId = document.Id;
        var agreementId = document.AgreementId;
        var signedPdfPath = document.SignedPdfPath;

        try
        {
            // First remove the workflow from the database.
            // Do not delete the PDF before this succeeds.
            _db.AdobeAgreementWorkflows.Remove(document);

            await _db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Workflow {WorkflowId} was permanently deleted from the database.",
                workflowId);

            // Then remove the local PDF.
            // A file cleanup failure must not make us claim that
            // the database deletion failed.
            var pdfDeleted = TryDeleteLocalPdf(
                signedPdfPath,
                workflowId);

            _logger.LogInformation(
                "Workflow {WorkflowId} was permanently deleted by its owner. Local PDF cleanup succeeded: {PdfDeleted}.",
                workflowId,
                pdfDeleted);

            if (pdfDeleted)
            {
                TempData["SuccessMessage"] =
                    "The document and its locally stored signed PDF were permanently deleted.";
            }
            else
            {
                TempData["SuccessMessage"] =
                    "The document was permanently deleted from the application. Local PDF cleanup could not be confirmed and may require administrator attention.";
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(
                "A concurrent update prevented permanent deletion of workflow {WorkflowId}. Exception type: {ExceptionType}.",
                workflowId,
                ex.GetType().Name);

            TempData["ErrorMessage"] =
                "The document was changed by another operation. Refresh the Recycle Bin and try again.";
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Could not permanently delete workflow {WorkflowId}. Exception type: {ExceptionType}.",
                workflowId,
                ex.GetType().Name);

            TempData["ErrorMessage"] =
                "The document could not be permanently deleted. It may still be in your Recycle Bin. Please refresh and try again.";
        }

        return RedirectToPage();
    }

    // ------------------------------------------------------
    // Permanently delete all documents
    // ------------------------------------------------------

    public async Task<IActionResult> OnPostPermanentlyDeleteAllAsync(
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();

        if (userId == null)
        {
            return Challenge();
        }

        var documents = await _db.AdobeAgreementWorkflows
            .Where(x =>
                x.UserId == userId &&
                x.IsDeleted)
            .OrderBy(x => x.DeletedAtUtc)
            .ThenBy(x => x.Id)
            .Take(MaxBulkOperationCount + 1)
            .ToListAsync(cancellationToken);

        if (documents.Count == 0)
        {
            TempData["ErrorMessage"] =
                "Your Recycle Bin is already empty.";

            return RedirectToPage();
        }

        var hasMore = documents.Count > MaxBulkOperationCount;

        var eligibleDocuments = documents
            .Take(MaxBulkOperationCount)
            .ToList();

        var deletedCount = 0;
        var skippedCount = 0;
        var failedCount = 0;
        var pdfCleanupFailedCount = 0;

        foreach (var document in eligibleDocuments)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (document.ArchiveInProgress)
            {
                skippedCount++;

                _logger.LogWarning(
                    "Workflow {WorkflowId} was skipped during bulk permanent deletion because an archive operation is in progress.",
                    document.Id);

                continue;
            }

            var workflowId = document.Id;
            var signedPdfPath = document.SignedPdfPath;

            try
            {
                // Delete the database record first.
                _db.AdobeAgreementWorkflows.Remove(document);

                await _db.SaveChangesAsync(cancellationToken);

                deletedCount++;

                // Clean up the file only after database deletion succeeds.
                if (!TryDeleteLocalPdf(
                        signedPdfPath,
                        workflowId))
                {
                    pdfCleanupFailedCount++;
                }

                _logger.LogInformation(
                    "Workflow {WorkflowId} was permanently deleted during bulk deletion.",
                    workflowId);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DbUpdateConcurrencyException)
            {
                failedCount++;

                _logger.LogWarning(
                    "Concurrent database modification prevented bulk deletion of workflow {WorkflowId}.",
                    workflowId);

                DetachEntity(document);
            }
            catch (Exception ex)
            {
                failedCount++;

                _logger.LogError(
                    "Bulk permanent deletion failed for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                    workflowId,
                    ex.GetType().Name);

                // The failed entity must not interfere with later saves.
                DetachEntity(document);
            }
        }

        if (deletedCount > 0)
        {
            TempData["SuccessMessage"] =
                $"{deletedCount} document(s) were permanently deleted from your Recycle Bin.";
        }

        if (skippedCount > 0 || failedCount > 0)
        {
            TempData["ErrorMessage"] =
                $"{skippedCount} document(s) were skipped because DocuWare was processing them. " +
                $"{failedCount} document(s) could not be deleted and may remain in your Recycle Bin.";
        }

        if (pdfCleanupFailedCount > 0)
        {
            TempData["RecycleBinInfo"] =
                $"{pdfCleanupFailedCount} database record(s) were deleted, but local PDF cleanup could not be confirmed. Administrator cleanup may be required.";
        }

        if (hasMore)
        {
            TempData["RecycleBinBatchInfo"] =
                $"Only the first {MaxBulkOperationCount} records were processed. Run Permanently Delete All again to process additional records.";
        }

        return RedirectToPage();
    }

    // ------------------------------------------------------
    // Delete locally stored signed PDF
    // ------------------------------------------------------

    private bool TryDeleteLocalPdf(
        string? relativePath,
        int workflowId)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return true;
        }

        try
        {
            // The storage service must validate that this is a permitted
            // application-owned relative path before returning an absolute path.
            var absolutePath =
                _signedPdfStorage.GetAbsolutePath(relativePath);

            if (!System.IO.File.Exists(absolutePath))
            {
                return true;
            }

            System.IO.File.Delete(absolutePath);

            _logger.LogInformation(
                "Deleted local signed PDF for workflow {WorkflowId}.",
                workflowId);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Local PDF cleanup failed for workflow {WorkflowId}. Exception type: {ExceptionType}.",
                workflowId,
                ex.GetType().Name);

            return false;
        }
    }

    // ------------------------------------------------------
    // Detach failed entity
    // ------------------------------------------------------

    private void DetachEntity(
        AdobeAgreementWorkflow document)
    {
        try
        {
            _db.Entry(document).State = EntityState.Detached;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Could not detach failed workflow {WorkflowId} from the database context. Exception type: {ExceptionType}.",
                document.Id,
                ex.GetType().Name);
        }
    }
}
