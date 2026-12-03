
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using DocuWareAdobeSignIntegration.Models;
using DocuWareAdobeSignIntegration.Services;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Pages;

[Authorize]
[RequestSizeLimit(136314880)]
[RequestFormLimits(MultipartBodyLengthLimit = 136314880)]
public class DocumentsModel : PageModel
{
    private const long MaxFileSizeBytes = 25L * 1024L * 1024L;
    private const int MaxFilesPerUpload = 5;

    private readonly DocuWareService _docuWareService;
    private readonly DocuWareDocumentService _docuWareDocumentService;
    private readonly DocuWareOAuthTokenService _docuWareOAuthTokenService;
    private readonly DocumentConversionService _documentConversionService;
    private readonly ILogger<DocumentsModel> _logger;

    private static readonly HashSet<string> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".doc", ".docx", ".xls", ".xlsx",
            ".ppt", ".pptx", ".txt", ".csv",
            ".jpg", ".jpeg", ".png", ".tif", ".tiff"
        };

    public DocumentsModel(
        DocuWareService docuWareService,
        DocuWareDocumentService docuWareDocumentService,
        DocuWareOAuthTokenService docuWareOAuthTokenService,
        DocumentConversionService documentConversionService,
        ILogger<DocumentsModel> logger)
    {
        _docuWareService = docuWareService;
        _docuWareDocumentService = docuWareDocumentService;
        _docuWareOAuthTokenService = docuWareOAuthTokenService;
        _documentConversionService = documentConversionService;
        _logger = logger;
    }

    // DOCUMENT SEARCH RESULTS

    public List<DocuWareDocumentItem> Documents { get; private set; } = new();

    public int TotalDocuments { get; private set; }

    public string? ErrorMessage { get; private set; }

    public string? SuccessMessage { get; private set; }

    // UPLOAD MESSAGES

    [TempData]
    public string? UploadSuccessMessage { get; set; }

    [TempData]
    public string? UploadErrorMessage { get; set; }

    // SEARCH

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    // UPLOADED FILES

    [BindProperty]
    public List<IFormFile> UploadFiles { get; set; } = new();

    // DOCUMENT DETAILS

    [BindProperty]
    [Required(ErrorMessage = "Request Date is required.")]
    [DataType(DataType.Date)]
    public DateTime? RequestDate { get; set; }

    [BindProperty]
    [Required(ErrorMessage = "Document Type is required.")]
    [StringLength(150)]
    public string? DocumentType { get; set; }

    [BindProperty]
    [Required(ErrorMessage = "Recipient Company is required.")]
    [StringLength(200)]
    public string? RecipientCompany { get; set; }

    [BindProperty]
    [Required(ErrorMessage = "Recipient Name is required.")]
    [StringLength(200)]
    public string? RecipientName { get; set; }

    [BindProperty]
    [Required(ErrorMessage = "Recipient Email Address is required.")]
    [EmailAddress(ErrorMessage = "Enter a valid recipient email address.")]
    [StringLength(320)]
    public string? RecipientEmail { get; set; }

    [BindProperty]
    [Required(ErrorMessage = "Email Subject is required.")]
    [StringLength(250)]
    public string? EmailSubject { get; set; }

    [BindProperty]
    [StringLength(4000)]
    public string? Message { get; set; }

    // GET DOCUMENTS PAGE

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        RequestDate ??= DateTime.Today;
        Search = Search?.Trim();

        ErrorMessage = UploadErrorMessage;
        SuccessMessage = UploadSuccessMessage;

        await LoadSearchResultsAsync(cancellationToken);
    }

    // UPLOAD DOCUMENTS TO DOCUWARE

    public async Task<IActionResult> OnPostUploadAsync(
        CancellationToken cancellationToken)
    {
        // This log confirms whether the browser reached this handler.
        _logger.LogWarning(
            "STORE TO DOCUWARE: HANDLER STARTED. FileCount={FileCount}; User={User}; Search={Search}",
            UploadFiles?.Count ?? 0,
            GetCurrentUserId() ?? "Unknown",
            Search ?? string.Empty);

        Search = Search?.Trim();

        UploadSuccessMessage = null;
        UploadErrorMessage = null;

        // 1. Validate Document Type.

        if (string.IsNullOrWhiteSpace(DocumentType))
        {
            ModelState.AddModelError(
                nameof(DocumentType),
                "Document Type is required.");

            return await ReturnUploadValidationErrorAsync(
                "Document Type is required. Please select a document type before uploading.",
                cancellationToken);
        }

        // 2. Validate other required metadata.

        if (!ModelState.IsValid)
        {
            var validationErrors = ModelState
                .Values
                .SelectMany(value => value.Errors)
                .Select(error => error.ErrorMessage)
                .Where(message => !string.IsNullOrWhiteSpace(message))
                .Distinct()
                .ToList();

            var validationMessage = validationErrors.Count > 0
                ? string.Join(" ", validationErrors)
                : "Please complete all required document details and correct any invalid fields.";

            _logger.LogWarning(
                "STORE TO DOCUWARE: Model validation failed. Errors={Errors}",
                validationMessage);

            return await ReturnUploadValidationErrorAsync(
                validationMessage,
                cancellationToken);
        }

        // 3. Validate file selection.

        if (UploadFiles == null || UploadFiles.Count == 0)
        {
            _logger.LogWarning(
                "STORE TO DOCUWARE: No files were received by the upload handler.");

            return await ReturnUploadValidationErrorAsync(
                "Please select at least one document to upload.",
                cancellationToken);
        }

        if (UploadFiles.Count > MaxFilesPerUpload)
        {
            return await ReturnUploadValidationErrorAsync(
                $"You can upload a maximum of {MaxFilesPerUpload} files at a time.",
                cancellationToken);
        }

        // 4. Validate every file before uploading any file.

        foreach (var file in UploadFiles)
        {
            if (file == null || file.Length <= 0)
            {
                return await ReturnUploadValidationErrorAsync(
                    "One of the selected files is empty.",
                    cancellationToken);
            }

            if (file.Length > MaxFileSizeBytes)
            {
                return await ReturnUploadValidationErrorAsync(
                    $"'{GetSafeFileName(file.FileName)}' exceeds the 25 MB file size limit.",
                    cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(file.FileName))
            {
                return await ReturnUploadValidationErrorAsync(
                    "One of the selected files has an invalid filename.",
                    cancellationToken);
            }

            var safeFileName = GetSafeFileName(file.FileName);
            var extension = Path.GetExtension(safeFileName);

            if (!AllowedExtensions.Contains(extension))
            {
                return await ReturnUploadValidationErrorAsync(
                    $"The file type '{extension}' is not supported.",
                    cancellationToken);
            }
        }

        // 5. Identify the signed-in employee.

        var userId = GetCurrentUserId();

        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning(
                "STORE TO DOCUWARE: The signed-in user ID could not be identified.");

            return await ReturnUploadValidationErrorAsync(
                "Your employee account could not be identified. Please sign in again.",
                cancellationToken);
        }

        var uploadedDocumentIds = new List<string>();

        try
        {
            // 6. Get the employee's DocuWare access token.

            _logger.LogWarning(
                "STORE TO DOCUWARE: Requesting DocuWare access token. User={User}",
                userId);

            var accessToken =
                await _docuWareOAuthTokenService.GetValidAccessTokenAsync(
                    userId,
                    cancellationToken);

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new UnauthorizedAccessException(
                    "A valid DocuWare access token could not be obtained.");
            }

            // Never log the access token itself.

            _logger.LogWarning(
                "STORE TO DOCUWARE: DocuWare access token obtained successfully.");

            // 7. Build DocuWare index fields.
            // These field names must match the configured DocuWare cabinet fields.

            var indexFields = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase)
            {
                ["REQUEST_DATE"] =
                    RequestDate!.Value.Date.ToString(
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture),

                ["DOCUMENT_TYPE"] = DocumentType.Trim(),

                ["RECIPIENT_COMPANY"] = RecipientCompany!.Trim(),

                ["RECIPIENT_NAME"] = RecipientName!.Trim(),

                ["RECIPIENT_EMAIL"] = RecipientEmail!.Trim(),

                ["REQUESTED_BY"] = userId,

                ["EMAIL_SUBJECT"] = EmailSubject!.Trim(),

                ["EMAIL_MESSAGE"] = Message?.Trim() ?? string.Empty
            };

            _logger.LogWarning(
                "STORE TO DOCUWARE: Index fields prepared. FieldCount={FieldCount}",
                indexFields.Count);

            // 8. Convert and upload each selected document.

            foreach (var file in UploadFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var originalFileName = GetSafeFileName(file.FileName);

                _logger.LogWarning(
                    "STORE TO DOCUWARE: Processing file. FileName={FileName}; Size={Size}",
                    originalFileName,
                    file.Length);

                // Open original file.

                await using var sourceStream = file.OpenReadStream();

                _logger.LogWarning(
                    "STORE TO DOCUWARE: Starting PDF conversion. FileName={FileName}",
                    originalFileName);

                // Convert source document to PDF.
                // Existing PDFs should be passed through by the conversion service.

                await using var convertedDocument =
                    await _documentConversionService.ConvertToPdfAsync(
                        sourceStream,
                        originalFileName,
                        cancellationToken);

                if (convertedDocument == null ||
                    string.IsNullOrWhiteSpace(convertedDocument.PdfPath) ||
                    !System.IO.File.Exists(convertedDocument.PdfPath))
                {
                    throw new InvalidDataException(
                        $"PDF conversion did not produce an output file for '{originalFileName}'.");
                }

                var pdfFileInfo = new FileInfo(convertedDocument.PdfPath);

                if (pdfFileInfo.Length <= 0)
                {
                    throw new InvalidDataException(
                        $"The converted PDF for '{originalFileName}' is empty.");
                }

                _logger.LogWarning(
                    "STORE TO DOCUWARE: PDF conversion completed. OriginalFile={OriginalFile}; PdfFile={PdfFile}; PdfSize={PdfSize}",
                    originalFileName,
                    convertedDocument.PdfFileName,
                    pdfFileInfo.Length);

                // Open converted PDF.

                await using var pdfStream = new FileStream(
                    convertedDocument.PdfPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);

                // Upload PDF to DocuWare.

                _logger.LogWarning(
                    "STORE TO DOCUWARE: Calling DocuWare upload service. PdfFile={PdfFile}",
                    convertedDocument.PdfFileName);

                var documentId =
                    await _docuWareDocumentService.UploadOriginalDocumentAsync(
                        pdfStream,
                        convertedDocument.PdfFileName,
                        accessToken,
                        indexFields,
                        cancellationToken);

                // A document ID is required before reporting success.

                if (string.IsNullOrWhiteSpace(documentId))
                {
                    throw new InvalidDataException(
                        $"DocuWare did not return a document ID for '{originalFileName}'.");
                }

                uploadedDocumentIds.Add(documentId);

                _logger.LogWarning(
                    "STORE TO DOCUWARE: Document successfully uploaded. SourceFile={SourceFile}; PdfFile={PdfFile}; DocumentId={DocumentId}",
                    originalFileName,
                    convertedDocument.PdfFileName,
                    documentId);
            }

            // 9. Report success only after all files have uploaded.

            if (uploadedDocumentIds.Count == 1)
            {
                UploadSuccessMessage =
                    $"Your document was converted and saved to DocuWare successfully. Document ID: {uploadedDocumentIds[0]}.";
            }
            else
            {
                UploadSuccessMessage =
                    $"{uploadedDocumentIds.Count} documents were converted and saved to DocuWare successfully. Document IDs: {string.Join(", ", uploadedDocumentIds)}.";
            }

            UploadErrorMessage = null;

            _logger.LogWarning(
                "STORE TO DOCUWARE: UPLOAD BATCH SUCCEEDED. User={User}; UploadedCount={UploadedCount}; DocumentIds={DocumentIds}",
                userId,
                uploadedDocumentIds.Count,
                string.Join(", ", uploadedDocumentIds));

            // Search for the first uploaded document.

            return RedirectToPage(
                "/Documents/Index",
                new
                {
                    Search = uploadedDocumentIds[0]
                });
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "STORE TO DOCUWARE: Upload request was cancelled by the client.");

            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(
                ex,
                "STORE TO DOCUWARE: DocuWare authentication or authorization failed.");

            UploadErrorMessage =
                "DocuWare rejected your session or upload permission. Please sign in again and check your cabinet permissions.";
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                ex,
                "STORE TO DOCUWARE: HTTP error during document upload.");

            UploadErrorMessage =
                "DocuWare returned an HTTP error while uploading your document. Check the application logs for the HTTP status and response details.";
        }
        catch (InvalidDataException ex)
        {
            _logger.LogError(
                ex,
                "STORE TO DOCUWARE: Invalid document, PDF conversion, or upload response.");

            UploadErrorMessage =
                "One of the selected documents is invalid, could not be converted to PDF, or was not confirmed as saved by DocuWare.";
        }
        catch (TimeoutException ex)
        {
            _logger.LogError(
                ex,
                "STORE TO DOCUWARE: Document conversion or upload timed out.");

            UploadErrorMessage =
                "The document conversion or upload took too long. Please try again with a smaller document.";
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "STORE TO DOCUWARE: Unexpected error during document upload.");

            UploadErrorMessage =
                "An unexpected error occurred while saving your documents. Check the application logs for details.";
        }

        // 10. Report partial success accurately.

        if (uploadedDocumentIds.Count > 0)
        {
            UploadErrorMessage +=
                $" {uploadedDocumentIds.Count} document(s) were already uploaded successfully. " +
                $"Their DocuWare IDs are: {string.Join(", ", uploadedDocumentIds)}.";
        }

        _logger.LogWarning(
            "STORE TO DOCUWARE: UPLOAD BATCH FAILED. User={User}; UploadedCount={UploadedCount}; ErrorMessage={ErrorMessage}",
            userId,
            uploadedDocumentIds.Count,
            UploadErrorMessage);

        return RedirectToDocuments();
    }

    // RETURN TO PAGE WHEN VALIDATION FAILS

    private async Task<IActionResult> ReturnUploadValidationErrorAsync(
        string message,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "STORE TO DOCUWARE: Upload validation failed. Message={Message}",
            message);

        ErrorMessage = message;
        SuccessMessage = null;

        await LoadSearchResultsAsync(cancellationToken);

        // Preserve the upload validation message if loading search results
        // also encounters an error.

        ErrorMessage = message;

        return Page();
    }

    // LOAD SEARCH RESULTS

    private async Task LoadSearchResultsAsync(
        CancellationToken cancellationToken)
    {
        Documents = new List<DocuWareDocumentItem>();
        TotalDocuments = 0;

        var searchTerm = Search?.Trim();

        if (string.IsNullOrWhiteSpace(searchTerm))
        {
            return;
        }

        var userId = GetCurrentUserId();

        if (string.IsNullOrWhiteSpace(userId))
        {
            ErrorMessage =
                "Your employee account could not be identified. Please sign in again.";

            return;
        }

        try
        {
            var accessToken =
                await _docuWareOAuthTokenService.GetValidAccessTokenAsync(
                    userId,
                    cancellationToken);

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                ErrorMessage =
                    "Your DocuWare session could not be found. Please sign in again.";

                return;
            }

            var allDocuments =
                await _docuWareService.GetDocumentsAsync(
                    accessToken,
                    cancellationToken);

            var matchingDocuments = allDocuments
                .Where(document =>
                    document.Name.Contains(
                        searchTerm,
                        StringComparison.OrdinalIgnoreCase)
                    ||
                    document.Id.ToString(
                        CultureInfo.InvariantCulture).Contains(
                            searchTerm,
                            StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(document => document.CreatedAt)
                .ToList();

            var enrichedDocuments =
                new DocuWareDocumentItem[matchingDocuments.Count];

            await Parallel.ForEachAsync(
                Enumerable.Range(0, matchingDocuments.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 3,
                    CancellationToken = cancellationToken
                },
                async (index, token) =>
                {
                    var document = matchingDocuments[index];

                    try
                    {
                        var fields =
                            await _docuWareDocumentService.GetDocumentIndexFieldsAsync(
                                document.Id.ToString(
                                    CultureInfo.InvariantCulture),
                                accessToken,
                                token);

                        fields.TryGetValue(
                            "RECIPIENT_NAME",
                            out var recipientName);

                        fields.TryGetValue(
                            "RECIPIENT_EMAIL",
                            out var recipientEmail);

                        enrichedDocuments[index] = document with
                        {
                            RecipientName = recipientName,
                            RecipientEmail = recipientEmail
                        };
                    }
                    catch (OperationCanceledException)
                        when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Could not retrieve recipient index fields for DocuWare document {DocumentId}.",
                            document.Id);

                        enrichedDocuments[index] = document;
                    }
                });

            Documents = enrichedDocuments
                .OrderByDescending(document => document.CreatedAt)
                .ToList();

            TotalDocuments = Documents.Count;

            if (Documents.Count == 0)
            {
                var noResultsMessage =
                    $"No documents found matching '{searchTerm}'.";

                SuccessMessage = string.IsNullOrWhiteSpace(SuccessMessage)
                    ? noResultsMessage
                    : $"{SuccessMessage} {noResultsMessage}";
            }

            _logger.LogInformation(
                "DocuWare document search completed. SearchTerm={SearchTerm}; MatchCount={MatchCount}.",
                searchTerm,
                TotalDocuments);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(
                ex,
                "DocuWare authentication failed during document search.");

            ErrorMessage =
                "DocuWare did not accept your session. Please sign in again.";
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                ex,
                "Network or HTTP error while searching DocuWare documents.");

            ErrorMessage =
                "Unable to retrieve documents from DocuWare. Check the application logs for details.";
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unexpected error while searching DocuWare documents.");

            ErrorMessage =
                "An unexpected error occurred while searching documents. Check the application logs.";
        }
    }

    // CURRENT EMPLOYEE USER ID

    private string? GetCurrentUserId()
    {
        return User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User.FindFirst("sub")?.Value;
    }

    // REDIRECT AFTER UPLOAD

    private IActionResult RedirectToDocuments()
    {
        return RedirectToPage(
            "/Documents/Index",
            new
            {
                Search
            });
    }

    // SAFE FILENAME

    private static string GetSafeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "uploaded-document";
        }

        return Path.GetFileName(
            fileName.Replace('\\', '/'));
    }
}
