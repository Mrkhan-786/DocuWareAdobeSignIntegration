
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DocuWareAdobeSignIntegration.Models;
using DocuWareAdobeSignIntegration.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Pages.DocumentLayouts;

[Authorize]
public class DesignerModel : PageModel
{
    private readonly DocumentLayoutService _documentLayoutService;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<DesignerModel> _logger;

    private const int MaximumPages = 500;
    private const int MaximumFields = 500;
    private const int MaximumSigners = 10;

    private const int MaximumJsonLength = 2 * 1024 * 1024;

    private const long MaximumPdfSizeBytes = 25 * 1024 * 1024;

    private const double MaximumPageDimension = 100000;
    private const double CoordinateTolerance = 0.000001;

    private static readonly HashSet<int> SupportedRotations =
        new()
        {
            0,
            90,
            180,
            270
        };

    private static readonly HashSet<string> SupportedFieldTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Signature",
            "Initials",
            "Name",
            "Date",
            "Text",
            "Checkbox"
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 16
    };

    public DesignerModel(
        DocumentLayoutService documentLayoutService,
        IWebHostEnvironment environment,
        ILogger<DesignerModel> logger)
    {
        _documentLayoutService =
            documentLayoutService
            ?? throw new ArgumentNullException(nameof(documentLayoutService));

        _environment =
            environment
            ?? throw new ArgumentNullException(nameof(environment));

        _logger =
            logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    // =========================================================
    // PAGE DATA
    // =========================================================

    public DocumentLayout? Layout { get; private set; }

    [TempData]
    public string? SuccessMessage { get; set; }

    public string? ErrorMessage { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? ReturnToken { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    // =========================================================
    // LOAD DESIGNER
    // =========================================================

    public async Task<IActionResult> OnGetAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (id == Guid.Empty)
        {
            return NotFound();
        }

        Layout = await _documentLayoutService.GetLayoutAsync(
            id,
            cancellationToken);

        if (Layout == null)
        {
            return NotFound();
        }

        if (!IsValidReturnUrl(ReturnUrl))
        {
            ReturnUrl = null;
        }

        if (!IsValidReturnToken(ReturnToken))
        {
            ReturnToken = null;
        }

        _logger.LogInformation(
            "Document layout Designer opened for layout {LayoutId}.",
            id);

        return Page();
    }

    // =========================================================
    // SERVE PDF TO PDF.JS
    // =========================================================

    public async Task<IActionResult> OnGetPdfAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (id == Guid.Empty)
        {
            return NotFound();
        }

        var layout = await _documentLayoutService.GetLayoutAsync(
            id,
            cancellationToken);

        if (layout == null)
        {
            return NotFound();
        }

        var pdfPath = await _documentLayoutService.GetPdfPathAsync(
            id,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(pdfPath))
        {
            _logger.LogWarning(
                "No PDF path was found for document layout {LayoutId}.",
                id);

            return NotFound();
        }

        string fullPath;

        try
        {
            fullPath = Path.GetFullPath(pdfPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Invalid PDF path returned for document layout {LayoutId}.",
                id);

            return NotFound();
        }

        if (!System.IO.File.Exists(fullPath))
        {
            _logger.LogWarning(
                "The PDF file for layout {LayoutId} does not exist.",
                id);

            return NotFound();
        }

        var fileInfo = new FileInfo(fullPath);

        if (fileInfo.Length <= 0)
        {
            _logger.LogWarning(
                "The PDF file for layout {LayoutId} is empty.",
                id);

            return NotFound();
        }

        if (fileInfo.Length > MaximumPdfSizeBytes)
        {
            _logger.LogWarning(
                "The PDF file for layout {LayoutId} exceeds the permitted size.",
                id);

            return BadRequest(
                "The PDF file exceeds the permitted size of 25 MB.");
        }

        await using (var validationStream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true))
        {
            var header = new byte[5];

            var bytesRead = await validationStream.ReadAsync(
                header.AsMemory(0, header.Length),
                cancellationToken);

            var isPdf =
                bytesRead == 5 &&
                header[0] == (byte)'%' &&
                header[1] == (byte)'P' &&
                header[2] == (byte)'D' &&
                header[3] == (byte)'F' &&
                header[4] == (byte)'-';

            if (!isPdf)
            {
                _logger.LogWarning(
                    "The stored file for layout {LayoutId} does not have a valid PDF header.",
                    id);

                return BadRequest(
                    "The stored document is not a valid PDF.");
            }
        }

        var pdfStream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        Response.Headers["Cache-Control"] = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";

        return new FileStreamResult(
            pdfStream,
            "application/pdf")
        {
            EnableRangeProcessing = true
        };
    }

    // =========================================================
    // SAVE LAYOUT
    // =========================================================

    public async Task<IActionResult> OnPostSaveAsync(
        Guid id,
        [FromForm] string? pagesJson,
        [FromForm] string? fieldsJson,
        CancellationToken cancellationToken)
    {
        if (id == Guid.Empty)
        {
            return NotFound();
        }

        Layout = await _documentLayoutService.GetLayoutAsync(
            id,
            cancellationToken);

        if (Layout == null)
        {
            return NotFound();
        }

        if (!IsValidReturnToken(ReturnToken))
        {
            ReturnToken = null;
        }

        if (!IsValidReturnUrl(ReturnUrl))
        {
            ReturnUrl = null;
        }

        // -----------------------------------------------------
        // 1. VALIDATE SUBMITTED JSON
        // -----------------------------------------------------

        if (string.IsNullOrWhiteSpace(pagesJson))
        {
            ErrorMessage =
                "PDF page information is missing. Please reload the designer.";

            return Page();
        }

        if (string.IsNullOrWhiteSpace(fieldsJson))
        {
            ErrorMessage =
                "Field information is missing. Please reload the designer.";

            return Page();
        }

        if (pagesJson.Length > MaximumJsonLength ||
            fieldsJson.Length > MaximumJsonLength ||
            (long)pagesJson.Length + fieldsJson.Length > MaximumJsonLength)
        {
            ErrorMessage =
                "The submitted layout information is too large. Please reduce the number of pages or fields.";

            return Page();
        }

        List<PageSubmission>? submittedPages;
        List<FieldSubmission>? submittedFields;

        try
        {
            submittedPages =
                JsonSerializer.Deserialize<List<PageSubmission>>(
                    pagesJson,
                    JsonOptions);

            submittedFields =
                JsonSerializer.Deserialize<List<FieldSubmission>>(
                    fieldsJson,
                    JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(
                ex,
                "Invalid layout JSON was submitted for layout {LayoutId}.",
                id);

            ErrorMessage =
                "The submitted layout data is invalid. Please reload the designer and try again.";

            return Page();
        }

        // -----------------------------------------------------
        // 2. VALIDATE PAGES
        // -----------------------------------------------------

        if (submittedPages == null ||
            submittedPages.Count == 0 ||
            submittedPages.Count > MaximumPages)
        {
            ErrorMessage =
                "The PDF page information is invalid.";

            return Page();
        }

        var pageNumbers = submittedPages
            .Select(page => page.PageNumber)
            .ToHashSet();

        if (pageNumbers.Count != submittedPages.Count)
        {
            ErrorMessage =
                "The submitted PDF contains duplicate page numbers.";

            return Page();
        }

        foreach (var page in submittedPages)
        {
            if (page.PageNumber < 1 ||
                page.PageWidth <= 0 ||
                page.PageHeight <= 0 ||
                !double.IsFinite(page.PageWidth) ||
                !double.IsFinite(page.PageHeight) ||
                page.PageWidth > MaximumPageDimension ||
                page.PageHeight > MaximumPageDimension)
            {
                ErrorMessage =
                    $"The dimensions or page number for page {page.PageNumber} are invalid.";

                return Page();
            }

            if (!SupportedRotations.Contains(page.Rotation))
            {
                ErrorMessage =
                    $"The rotation for page {page.PageNumber} is invalid. Supported values are 0, 90, 180 and 270 degrees.";

                return Page();
            }

            if (!string.IsNullOrWhiteSpace(page.MeasurementUnit) &&
                !string.Equals(
                    page.MeasurementUnit.Trim(),
                    "Points",
                    StringComparison.OrdinalIgnoreCase))
            {
                ErrorMessage =
                    $"Page {page.PageNumber} must use PDF points as its measurement unit.";

                return Page();
            }

            if (!IsValidPageBox(
                page.MediaBoxLeft,
                page.MediaBoxBottom,
                page.MediaBoxRight,
                page.MediaBoxTop))
            {
                ErrorMessage =
                    $"The MediaBox coordinates for page {page.PageNumber} are invalid.";

                return Page();
            }

            if (!IsValidPageBox(
                page.CropBoxLeft,
                page.CropBoxBottom,
                page.CropBoxRight,
                page.CropBoxTop))
            {
                ErrorMessage =
                    $"The CropBox coordinates for page {page.PageNumber} are invalid.";

                return Page();
            }

            // CropBox must be contained within MediaBox
            // whenever both boxes have been supplied.

            if (HasPageBox(
                    page.MediaBoxLeft,
                    page.MediaBoxBottom,
                    page.MediaBoxRight,
                    page.MediaBoxTop) &&
                HasPageBox(
                    page.CropBoxLeft,
                    page.CropBoxBottom,
                    page.CropBoxRight,
                    page.CropBoxTop))
            {
                if (page.CropBoxLeft <
                        page.MediaBoxLeft - CoordinateTolerance ||
                    page.CropBoxBottom <
                        page.MediaBoxBottom - CoordinateTolerance ||
                    page.CropBoxRight >
                        page.MediaBoxRight + CoordinateTolerance ||
                    page.CropBoxTop >
                        page.MediaBoxTop + CoordinateTolerance)
                {
                    ErrorMessage =
                        $"The CropBox on page {page.PageNumber} must be inside its MediaBox.";

                    return Page();
                }
            }
        }

        var orderedPageNumbers = pageNumbers
            .OrderBy(number => number)
            .ToList();

        for (var i = 0; i < orderedPageNumbers.Count; i++)
        {
            if (orderedPageNumbers[i] != i + 1)
            {
                ErrorMessage =
                    "The PDF page information is incomplete or contains invalid page numbering.";

                return Page();
            }
        }

        // -----------------------------------------------------
        // 3. VALIDATE FIELDS
        // -----------------------------------------------------

        submittedFields ??= new List<FieldSubmission>();

        if (submittedFields.Count > MaximumFields)
        {
            ErrorMessage =
                $"A maximum of {MaximumFields} fields can be configured.";

            return Page();
        }

        foreach (var field in submittedFields)
        {
            if (string.IsNullOrWhiteSpace(field.FieldName) ||
                field.FieldName.Trim().Length > 100 ||
                field.FieldName.Any(char.IsControl))
            {
                ErrorMessage =
                    "Every field must have a valid name of 100 characters or fewer.";

                return Page();
            }

            field.FieldName = field.FieldName.Trim();

            if (string.IsNullOrWhiteSpace(field.FieldType) ||
                !SupportedFieldTypes.Contains(field.FieldType))
            {
                ErrorMessage =
                    $"The field type for '{field.FieldName}' is not supported.";

                return Page();
            }

            if (field.SignerNumber < 1 ||
                field.SignerNumber > MaximumSigners)
            {
                ErrorMessage =
                    $"The signer assignment for '{field.FieldName}' is invalid.";

                return Page();
            }

            if (!pageNumbers.Contains(field.PageNumber))
            {
                ErrorMessage =
                    $"The page assignment for '{field.FieldName}' is invalid.";

                return Page();
            }

            if (!double.IsFinite(field.X) ||
                !double.IsFinite(field.Y) ||
                !double.IsFinite(field.Width) ||
                !double.IsFinite(field.Height))
            {
                ErrorMessage =
                    $"The position or dimensions for '{field.FieldName}' are invalid.";

                return Page();
            }

            if (field.X < 0 ||
                field.Y < 0 ||
                field.Width <= 0 ||
                field.Height <= 0 ||
                field.X > 1 ||
                field.Y > 1 ||
                field.Width > 1 ||
                field.Height > 1 ||
                field.X + field.Width > 1.000001 ||
                field.Y + field.Height > 1.000001)
            {
                ErrorMessage =
                    $"The field '{field.FieldName}' must be positioned entirely within its PDF page.";

                return Page();
            }
        }

        // -----------------------------------------------------
        // 4. NORMALISE FIELD TYPES
        // -----------------------------------------------------

        foreach (var field in submittedFields)
        {
            field.FieldType = SupportedFieldTypes.First(
                supported => string.Equals(
                    supported,
                    field.FieldType,
                    StringComparison.OrdinalIgnoreCase));
        }

        // -----------------------------------------------------
        // 5. MAP PAGE INPUTS
        // -----------------------------------------------------

        var pageInputs = submittedPages
            .OrderBy(page => page.PageNumber)
            .Select(page => new DocumentLayoutPageInput
            {
                PageNumber = page.PageNumber,
                PageWidth = page.PageWidth,
                PageHeight = page.PageHeight,
                MeasurementUnit = "Points",
                Rotation = page.Rotation,

                MediaBoxLeft = page.MediaBoxLeft,
                MediaBoxBottom = page.MediaBoxBottom,
                MediaBoxRight = page.MediaBoxRight,
                MediaBoxTop = page.MediaBoxTop,

                CropBoxLeft = page.CropBoxLeft,
                CropBoxBottom = page.CropBoxBottom,
                CropBoxRight = page.CropBoxRight,
                CropBoxTop = page.CropBoxTop
            })
            .ToList();

        // -----------------------------------------------------
        // 6. MAP FIELD INPUTS
        // -----------------------------------------------------

        var fieldInputs = submittedFields
            .Select(field => new DocumentLayoutFieldInput
            {
                FieldName = field.FieldName,
                FieldType = field.FieldType,
                SignerNumber = field.SignerNumber,
                PageNumber = field.PageNumber,
                X = field.X,
                Y = field.Y,
                Width = field.Width,
                Height = field.Height,
                IsRequired = field.IsRequired
            })
            .ToList();

        // -----------------------------------------------------
        // 7. SAVE DOCUMENT LAYOUT
        // -----------------------------------------------------

        try
        {
            // IMPORTANT:
            // SaveLayoutAsync expects ClaimsPrincipal as argument 4.
            // User is the authenticated ClaimsPrincipal from PageModel.
            await _documentLayoutService.SaveLayoutAsync(
                id,
                pageInputs,
                fieldInputs,
                User,
                cancellationToken);

            _logger.LogInformation(
                "Document layout {LayoutId} was saved with {PageCount} pages and {FieldCount} fields.",
                id,
                pageInputs.Count,
                fieldInputs.Count);

            SuccessMessage =
                "The document layout was saved successfully.";

            // -------------------------------------------------
            // 8. RETURN TO SEND FOR SIGNATURE
            // -------------------------------------------------

            if (!string.IsNullOrWhiteSpace(ReturnToken))
            {
                var signingUrl =
                    $"/Signing/SendForSignature?draftToken={Uri.EscapeDataString(ReturnToken)}";

                _logger.LogInformation(
                    "Returning to the signing page after saving layout {LayoutId}.",
                    id);

                return LocalRedirect(signingUrl);
            }

            // -------------------------------------------------
            // 9. SUPPORT OTHER LOCAL RETURN URLS
            // -------------------------------------------------

            if (IsValidReturnUrl(ReturnUrl))
            {
                return LocalRedirect(ReturnUrl!);
            }

            // -------------------------------------------------
            // 10. RELOAD THE DESIGNER
            // -------------------------------------------------

            return RedirectToPage(
                "/DocumentLayouts/Designer",
                new
                {
                    id,
                    returnUrl = ReturnUrl
                });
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
                "An error occurred while saving document layout {LayoutId}.",
                id);

            ErrorMessage =
                "The layout could not be saved. Please try again.";

            Layout = await _documentLayoutService.GetLayoutAsync(
                id,
                cancellationToken);

            return Page();
        }
    }

    // =========================================================
    // PAGE BOX VALIDATION
    // =========================================================

    private static bool HasPageBox(
        double left,
        double bottom,
        double right,
        double top)
    {
        return left != 0 ||
               bottom != 0 ||
               right != 0 ||
               top != 0;
    }

    private static bool IsValidPageBox(
        double left,
        double bottom,
        double right,
        double top)
    {
        // All-zero means that the box was not supplied.
        if (!HasPageBox(left, bottom, right, top))
        {
            return true;
        }

        return double.IsFinite(left) &&
               double.IsFinite(bottom) &&
               double.IsFinite(right) &&
               double.IsFinite(top) &&
               right > left &&
               top > bottom &&
               right - left <= MaximumPageDimension &&
               top - bottom <= MaximumPageDimension;
    }

    // =========================================================
    // RETURN TOKEN VALIDATION
    // =========================================================

    private static bool IsValidReturnToken(string? returnToken)
    {
        return !string.IsNullOrWhiteSpace(returnToken) &&
               Guid.TryParseExact(returnToken, "N", out _);
    }

    // =========================================================
    // RETURN URL VALIDATION
    // =========================================================

    private bool IsValidReturnUrl(string? returnUrl)
    {
        return !string.IsNullOrWhiteSpace(returnUrl) &&
               Url.IsLocalUrl(returnUrl);
    }

    // =========================================================
    // POSTED PAGE DATA
    // =========================================================

    private sealed class PageSubmission
    {
        public int PageNumber { get; set; }

        public double PageWidth { get; set; }

        public double PageHeight { get; set; }

        public string MeasurementUnit { get; set; } = "Points";

        public int Rotation { get; set; }

        public double MediaBoxLeft { get; set; }

        public double MediaBoxBottom { get; set; }

        public double MediaBoxRight { get; set; }

        public double MediaBoxTop { get; set; }

        public double CropBoxLeft { get; set; }

        public double CropBoxBottom { get; set; }

        public double CropBoxRight { get; set; }

        public double CropBoxTop { get; set; }
    }

    // =========================================================
    // POSTED FIELD DATA
    // =========================================================

    private sealed class FieldSubmission
    {
        public string FieldName { get; set; } = string.Empty;

        public string FieldType { get; set; } = string.Empty;

        public int SignerNumber { get; set; } = 1;

        public int PageNumber { get; set; }

        public double X { get; set; }

        public double Y { get; set; }

        public double Width { get; set; }

        public double Height { get; set; }

        public bool IsRequired { get; set; } = true;
    }
}
