
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using DocuWareAdobeSignIntegration.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Pages.Documents;

[Authorize]
public class EditModel : PageModel
{
    private const int MaximumDocumentId = int.MaxValue;
    private const int MaximumReturnSearchLength = 200;
    private const int MaximumAccessTokenLength = 16384;

    private readonly DocuWareDocumentService _docuWareDocumentService;
    private readonly ILogger<EditModel> _logger;

    public EditModel(
        DocuWareDocumentService docuWareDocumentService,
        ILogger<EditModel> logger)
    {
        _docuWareDocumentService =
            docuWareDocumentService
            ?? throw new ArgumentNullException(nameof(docuWareDocumentService));

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    // =====================================================
    // DOCUMENT PROPERTIES
    // =====================================================

    [BindProperty]
    public int DocumentId { get; set; }

    [BindProperty]
    [DataType(DataType.Date)]
    public DateTime? RequestDate { get; set; }

    [BindProperty]
    [Required(ErrorMessage = "Please enter the document type.")]
    [StringLength(
        100,
        ErrorMessage = "Document type cannot exceed 100 characters.")]
    public string? DocumentType { get; set; }

    [BindProperty]
    [Required(ErrorMessage = "Please enter the recipient company.")]
    [StringLength(
        200,
        ErrorMessage = "Recipient company cannot exceed 200 characters.")]
    public string? RecipientCompany { get; set; }

    [BindProperty]
    [Required(ErrorMessage = "Please enter the recipient name.")]
    [StringLength(
        200,
        ErrorMessage = "Recipient name cannot exceed 200 characters.")]
    public string? RecipientName { get; set; }

    [BindProperty]
    [Required(ErrorMessage = "Please enter the recipient email address.")]
    [EmailAddress(ErrorMessage = "Please enter a valid email address.")]
    [StringLength(
        320,
        ErrorMessage = "Email address cannot exceed 320 characters.")]
    public string? RecipientEmail { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? ReturnSearch { get; set; }

    public string? ErrorMessage { get; private set; }

    public string? SuccessMessage { get; private set; }

    // =====================================================
    // GET - LOAD EXISTING DOCUWARE FIELD VALUES
    // =====================================================

    public async Task<IActionResult> OnGetAsync(
        int id,
        string? returnSearch,
        CancellationToken cancellationToken)
    {
        if (id <= 0)
        {
            return BadRequest();
        }

        DocumentId = id;

        ReturnSearch = NormalizeReturnSearch(returnSearch);

        if (returnSearch?.Length > MaximumReturnSearchLength)
        {
            return BadRequest("The return search value is too long.");
        }

        try
        {
            var accessToken = await GetValidatedAccessTokenAsync();

            if (accessToken == null)
            {
                ErrorMessage =
                    "Your DocuWare session has expired. Please sign in to DocuWare again.";

                return Page();
            }

            var fields =
                await _docuWareDocumentService.GetDocumentIndexFieldsAsync(
                    DocumentId.ToString(CultureInfo.InvariantCulture),
                    accessToken,
                    cancellationToken);

            fields.TryGetValue("REQUEST_DATE", out var requestDate);
            fields.TryGetValue("DOCUMENT_TYPE", out var documentType);
            fields.TryGetValue("RECIPIENT_COMPANY", out var recipientCompany);
            fields.TryGetValue("RECIPIENT_NAME", out var recipientName);
            fields.TryGetValue("RECIPIENT_EMAIL", out var recipientEmail);

            RequestDate = ParseDocuWareDate(requestDate);

            DocumentType = documentType;
            RecipientCompany = recipientCompany;
            RecipientName = recipientName;
            RecipientEmail = recipientEmail;

            _logger.LogInformation(
                "Loaded editable index fields for DocuWare document {DocumentId}.",
                DocumentId);

            return Page();
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(
                ex,
                "DocuWare authentication failed while loading document {DocumentId}.",
                DocumentId);

            ErrorMessage =
                "DocuWare rejected your session. Please sign in again.";

            return Page();
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                ex,
                "DocuWare request failed while loading document {DocumentId}.",
                DocumentId);

            ErrorMessage =
                "Unable to load the existing document details from DocuWare. Please try again.";

            return Page();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unable to load index fields for DocuWare document {DocumentId}.",
                DocumentId);

            ErrorMessage =
                "Unable to load the existing document details from DocuWare. Please try again.";

            return Page();
        }
    }

    // =====================================================
    // POST - SAVE CHANGES TO EXISTING DOCUWARE DOCUMENT
    // =====================================================

    public async Task<IActionResult> OnPostSaveAsync(
        CancellationToken cancellationToken)
    {
        if (DocumentId <= 0)
        {
            return BadRequest();
        }

        ReturnSearch = NormalizeReturnSearch(ReturnSearch);

        if (ReturnSearch?.Length > MaximumReturnSearchLength)
        {
            return BadRequest("The return search value is too long.");
        }

        // -------------------------------------------------
        // NORMALISE INPUT
        // -------------------------------------------------

        DocumentType = DocumentType?.Trim();
        RecipientCompany = RecipientCompany?.Trim();
        RecipientName = RecipientName?.Trim();
        RecipientEmail = RecipientEmail?.Trim();

        // -------------------------------------------------
        // VALIDATE TEXT INPUT
        // -------------------------------------------------

        if (ContainsControlCharacters(DocumentType) ||
            ContainsControlCharacters(RecipientCompany) ||
            ContainsControlCharacters(RecipientName) ||
            ContainsControlCharacters(RecipientEmail))
        {
            ModelState.AddModelError(
                string.Empty,
                "Document details contain invalid characters.");
        }

        if (!ModelState.IsValid)
        {
            ErrorMessage =
                "Please correct the validation errors before saving.";

            return Page();
        }

        // -------------------------------------------------
        // VALIDATE REQUEST DATE
        // -------------------------------------------------

        if (RequestDate.HasValue &&
            (RequestDate.Value.Year < 1900 ||
             RequestDate.Value.Year > 2200))
        {
            ModelState.AddModelError(
                nameof(RequestDate),
                "Please enter a valid request date.");

            ErrorMessage =
                "The request date is outside the permitted range.";

            return Page();
        }

        try
        {
            // -------------------------------------------------
            // RETRIEVE USER'S DOCUWARE ACCESS TOKEN
            // -------------------------------------------------

            var accessToken = await GetValidatedAccessTokenAsync();

            if (accessToken == null)
            {
                ErrorMessage =
                    "Your DocuWare session has expired. Please sign in again.";

                return Page();
            }

            // -------------------------------------------------
            // BUILD INDEX FIELD UPDATE
            // -------------------------------------------------

            var indexFields =
                new Dictionary<string, string?>(
                    StringComparer.OrdinalIgnoreCase)
                {
                    ["REQUEST_DATE"] =
                        RequestDate?.ToString(
                            "yyyy-MM-dd",
                            CultureInfo.InvariantCulture),

                    ["DOCUMENT_TYPE"] = DocumentType,

                    ["RECIPIENT_COMPANY"] = RecipientCompany,

                    ["RECIPIENT_NAME"] = RecipientName,

                    ["RECIPIENT_EMAIL"] = RecipientEmail
                };

            _logger.LogInformation(
                "Saving edited index fields for DocuWare document {DocumentId}.",
                DocumentId);

            // -------------------------------------------------
            // UPDATE DOCUWARE
            // -------------------------------------------------

            await _docuWareDocumentService.UpdateDocumentIndexFieldsAsync(
                DocumentId.ToString(CultureInfo.InvariantCulture),
                accessToken,
                indexFields,
                cancellationToken);

            _logger.LogInformation(
                "Successfully saved edited index fields for DocuWare document {DocumentId}.",
                DocumentId);

            // -------------------------------------------------
            // POST/REDIRECT/GET
            // -------------------------------------------------

            return RedirectToPage(
                "/Documents/Index",
                new
                {
                    Search = ReturnSearch
                });
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(
                ex,
                "DocuWare authentication failed while saving document {DocumentId}.",
                DocumentId);

            ErrorMessage =
                "DocuWare rejected your session or you do not have permission to update this document.";

            return Page();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                ex,
                "DocuWare update failed for document {DocumentId}.",
                DocumentId);

            ErrorMessage =
                "DocuWare could not save your changes. Please try again.";

            return Page();
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(
                ex,
                "Invalid index-field values supplied for DocuWare document {DocumentId}.",
                DocumentId);

            ErrorMessage =
                "One or more document details are invalid. Please review the values and try again.";

            return Page();
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(
                ex,
                "DocuWare could not complete or verify the index-field update for document {DocumentId}.",
                DocumentId);

            ErrorMessage =
                "DocuWare did not confirm that all document details were saved. Please check the document in DocuWare before trying again.";

            return Page();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unexpected error while saving DocuWare document {DocumentId}.",
                DocumentId);

            ErrorMessage =
                "An unexpected error occurred while saving the document details.";

            return Page();
        }
    }

    // =====================================================
    // ACCESS TOKEN VALIDATION
    // =====================================================

    private async Task<string?> GetValidatedAccessTokenAsync()
    {
        var accessToken =
            await HttpContext.GetTokenAsync("access_token");

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        if (accessToken.Length > MaximumAccessTokenLength ||
            accessToken.Any(char.IsControl) ||
            accessToken.Any(char.IsWhiteSpace))
        {
            _logger.LogWarning(
                "An invalid DocuWare access token was found in the authenticated session.");

            return null;
        }

        return accessToken;
    }

    // =====================================================
    // INPUT VALIDATION HELPERS
    // =====================================================

    private static bool ContainsControlCharacters(string? value)
    {
        return value?.Any(char.IsControl) == true;
    }

    // =====================================================
    // DATE HELPERS
    // =====================================================

    private static DateTime? ParseDocuWareDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string[] formats =
        {
            "yyyy-MM-dd",
            "yyyy-MM-ddTHH:mm:ss",
            "yyyy-MM-ddTHH:mm:ssZ",
            "yyyy-MM-ddTHH:mm:ss.fffZ",
            "dd/MM/yyyy",
            "MM/dd/yyyy"
        };

        if (DateTime.TryParseExact(
            value.Trim(),
            formats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var parsedExact))
        {
            return parsedExact.Date;
        }

        if (DateTime.TryParse(
            value.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var parsed))
        {
            return parsed.Date;
        }

        return null;
    }

    // =====================================================
    // RETURN SEARCH HELPER
    // =====================================================

    private static string? NormalizeReturnSearch(string? returnSearch)
    {
        if (string.IsNullOrWhiteSpace(returnSearch))
        {
            return null;
        }

        return returnSearch.Trim();
    }
}
