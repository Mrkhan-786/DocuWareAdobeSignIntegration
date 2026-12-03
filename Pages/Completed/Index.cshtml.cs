
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace DocuWareAdobeSignIntegration.Pages;

[Authorize]
public class CompletedModel : PageModel
{
    private const int MaxUserIdLength = 450;
    private const int MaxDisplayedDocuments = 250;

    private readonly ApplicationDbContext _context;

    public CompletedModel(ApplicationDbContext context)
    {
        _context = context
            ?? throw new ArgumentNullException(nameof(context));
    }

    public IReadOnlyList<AdobeAgreementWorkflow>
        CompletedDocuments
    { get; private set; }
        = Array.Empty<AdobeAgreementWorkflow>();

    public int CompletedCount => CompletedDocuments.Count;

    /// <summary>
    /// Indicates that additional completed documents may exist
    /// beyond the displayed result limit.
    /// </summary>
    public bool IsLimited { get; private set; }

    public async Task<IActionResult> OnGetAsync(
        CancellationToken cancellationToken)
    {
        // ==============================================
        // AUTHENTICATED USER VALIDATION
        // ==============================================

        var userId =
            User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(userId) ||
            userId.Length > MaxUserIdLength ||
            userId.Any(char.IsControl))
        {
            return Forbid();
        }

        // ==============================================
        // USER-SCOPED COMPLETED WORKFLOWS
        // ==============================================

        var query = _context.AdobeAgreementWorkflows
            .AsNoTracking()
            .Where(workflow =>
                workflow.UserId == userId &&

                // Agreement workflow must be completed.
                workflow.Status == "Completed" &&

                // DocuWare archive must have succeeded.
                workflow.DocuWareArchiveStatus == "Saved" &&

                // Required archive and completion information.
                workflow.ArchivedAtUtc != null &&
                workflow.CompletedAtUtc != null &&
                workflow.ArchivedDocumentId != null &&
                workflow.ArchivedDocumentId != "");

        // ==============================================
        // BOUNDED RESULT SET
        // ==============================================

        // Retrieve one additional record to determine whether
        // the result set exceeds the display limit.
        var results = await query
            .OrderByDescending(workflow => workflow.ArchivedAtUtc)
            .ThenByDescending(workflow => workflow.CompletedAtUtc)
            .ThenByDescending(workflow => workflow.Id)
            .Take(MaxDisplayedDocuments + 1)
            .ToListAsync(cancellationToken);

        IsLimited = results.Count > MaxDisplayedDocuments;

        CompletedDocuments = results
            .Take(MaxDisplayedDocuments)
            .ToList();

        return Page();
    }
}
