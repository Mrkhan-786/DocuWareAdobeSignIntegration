
using System.Security.Claims;
using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace DocuWareAdobeSignIntegration.Pages.Audit;

[Authorize]
public class IndexModel : PageModel
{
    private const int MaxSearchLength = 128;
    private const int MaxEventTypeLength = 100;
    private const int MaxUserIdLength = 450;
    private const int MaxDisplayedEvents = 250;
    private const int MaxAvailableEventTypes = 100;

    private readonly ApplicationDbContext _db;

    public IndexModel(ApplicationDbContext db)
    {
        _db = db;
    }

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? EventType { get; set; }

    public IList<AuditEvent> Events { get; private set; }
        = new List<AuditEvent>();

    public IList<string> AvailableEventTypes { get; private set; }
        = new List<string>();

    public int TotalEvents { get; private set; }

    public int AgreementEvents { get; private set; }

    public int ArchiveEvents { get; private set; }

    public int FailureEvents { get; private set; }

    public bool IsLimited { get; private set; }

    public async Task<IActionResult> OnGetAsync(
        CancellationToken cancellationToken)
    {
        // ==============================================
        // AUTHENTICATED USER VALIDATION
        // ==============================================

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(userId) ||
            userId.Length > MaxUserIdLength ||
            userId.Any(char.IsControl))
        {
            return Challenge();
        }

        // ==============================================
        // QUERY INPUT VALIDATION
        // ==============================================

        Search = Search?.Trim();
        EventType = EventType?.Trim();

        if (Search?.Length > MaxSearchLength ||
            EventType?.Length > MaxEventTypeLength)
        {
            return BadRequest("The supplied search filter is too long.");
        }

        if (EventType?.Any(char.IsControl) == true ||
            Search?.Any(char.IsControl) == true)
        {
            return BadRequest("The supplied search filter is invalid.");
        }

        // ==============================================
        // USER-SCOPED AUDIT QUERY
        // ==============================================

        var ownEvents = _db.AuditEvents
            .AsNoTracking()
            .Where(x => x.UserId == userId);

        // ==============================================
        // AUDIT STATISTICS
        // ==============================================

        TotalEvents = await ownEvents.CountAsync(cancellationToken);

        AvailableEventTypes = await ownEvents
            .Select(x => x.EventType)
            .Distinct()
            .OrderBy(x => x)
            .Take(MaxAvailableEventTypes)
            .ToListAsync(cancellationToken);

        AgreementEvents = await ownEvents.CountAsync(
            x =>
                x.EventType.Contains("Agreement") ||
                x.EventType.Contains("Signature") ||
                x.EventType.Contains("Signer"),
            cancellationToken);

        ArchiveEvents = await ownEvents.CountAsync(
            x =>
                x.EventType.Contains("Archive") ||
                x.EventType.Contains("DocuWare"),
            cancellationToken);

        FailureEvents = await ownEvents.CountAsync(
            x =>
                x.EventType.Contains("Failed") ||
                x.EventType.Contains("Failure"),
            cancellationToken);

        // ==============================================
        // FILTERING
        // ==============================================

        var query = ownEvents;

        if (!string.IsNullOrWhiteSpace(EventType))
        {
            query = query.Where(x => x.EventType == EventType);
        }

        if (!string.IsNullOrWhiteSpace(Search))
        {
            var term = Search;

            query = query.Where(x =>
                (x.FileName != null &&
                 x.FileName.Contains(term)) ||

                (x.AgreementId != null &&
                 x.AgreementId.Contains(term)) ||

                (x.OriginalDocumentId != null &&
                 x.OriginalDocumentId.Contains(term)) ||

                (x.Description != null &&
                 x.Description.Contains(term)) ||

                (x.ActorName != null &&
                 x.ActorName.Contains(term)) ||

                (x.SignerEmail != null &&
                 x.SignerEmail.Contains(term)));
        }

        // ==============================================
        // BOUNDED AUDIT RESULT
        // ==============================================

        var result = await query
            .OrderByDescending(x => x.OccurredAtUtc)
            .ThenByDescending(x => x.Id)
            .Take(MaxDisplayedEvents)
            .ToListAsync(cancellationToken);

        Events = result;

        IsLimited = result.Count == MaxDisplayedEvents;

        return Page();
    }
}
