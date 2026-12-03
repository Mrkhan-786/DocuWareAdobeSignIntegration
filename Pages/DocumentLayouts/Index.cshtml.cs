
using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;

using DocuWareAdobeSignIntegration.Models;
using DocuWareAdobeSignIntegration.Services;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace DocuWareAdobeSignIntegration.Pages.DocumentLayouts;

[Authorize]
public class IndexModel : PageModel
{
    private readonly DocumentLayoutService _layoutService;
    private readonly ILogger<IndexModel> _logger;

    public IndexModel(
        DocumentLayoutService layoutService,
        ILogger<IndexModel> logger)
    {
        _layoutService = layoutService;
        _logger = logger;
    }

    public List<DocumentLayout> Layouts { get; private set; } = new();

    [TempData]
    public string? SuccessMessage { get; set; }

    [TempData]
    public string? ErrorMessage { get; set; }

    // ==================================================
    // LOAD LAYOUTS
    // ==================================================

    public async Task OnGetAsync()
    {
        Layouts = await _layoutService.GetLayoutsAsync(
            HttpContext.RequestAborted);
    }

    // ==================================================
    // UPLOAD PDF TEMPLATE
    // ==================================================

    public async Task<IActionResult> OnPostUploadAsync(
        IFormFile? pdfFile)
    {
        if (pdfFile == null || pdfFile.Length == 0)
        {
            ErrorMessage = "Please select a PDF template to upload.";

            return RedirectToPage();
        }

        var userId =
            User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User.FindFirst("sub")?.Value;

        if (string.IsNullOrWhiteSpace(userId))
        {
            ErrorMessage =
                "Your authenticated user ID could not be identified.";

            return RedirectToPage();
        }

        try
        {
            var layout = await _layoutService.CreateLayoutAsync(
                pdfFile,
                userId,
                HttpContext.RequestAborted);

            _logger.LogInformation(
                "PDF layout {LayoutId} was created by user {UserId}.",
                layout.Id,
                userId);

            SuccessMessage =
                "PDF template uploaded successfully. You can now configure its fields.";

            return RedirectToPage(
                "Designer",
                new { id = layout.Id });
        }
        catch (InvalidOperationException ex)
        {
            ErrorMessage = ex.Message;

            return RedirectToPage();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "An error occurred while uploading a PDF layout.");

            ErrorMessage =
                "The PDF template could not be uploaded. Please try again.";

            return RedirectToPage();
        }
    }
}
