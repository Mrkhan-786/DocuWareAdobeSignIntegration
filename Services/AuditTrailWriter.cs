
using System.Security.Claims;
using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;

namespace DocuWareAdobeSignIntegration.Services;

/// <summary>
/// Centralizes creation of audit records.
///
/// This class only creates audit records. It intentionally does not expose
/// update or delete methods.
///
/// Callers remain responsible for saving the DbContext so that audit
/// records can be committed with the related business operation where
/// practical.
/// </summary>
public static class AuditTrailWriter
{
    private const int MaxUserIdLength = 450;
    private const int MaxActorNameLength = 255;
    private const int MaxEventTypeLength = 80;
    private const int MaxDescriptionLength = 2000;
    private const int MaxAgreementIdLength = 128;
    private const int MaxDocumentIdLength = 100;
    private const int MaxFileNameLength = 255;
    private const int MaxSignerEmailLength = 320;
    private const int MaxStatusLength = 50;

    private static readonly HashSet<string> AllowedSources =
        new(StringComparer.Ordinal)
        {
            "Application",
            "AdobeSign",
            "DocuWare",
            "System"
        };

    public static void Record(
        ApplicationDbContext db,
        AdobeAgreementWorkflow workflow,
        string eventType,
        string description,
        string actorName,
        string source,
        string? actorUserId = null,
        string? previousStatus = null,
        string? newStatus = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(workflow);

        var userId = ValidateRequired(
            workflow.UserId,
            MaxUserIdLength,
            nameof(workflow.UserId));

        var validatedEventType = ValidateRequired(
            eventType,
            MaxEventTypeLength,
            nameof(eventType));

        var validatedDescription = ValidateRequired(
            description,
            MaxDescriptionLength,
            nameof(description));

        var validatedSource = ValidateSource(source);

        var validatedActorName = NormalizeOptional(
            actorName,
            MaxActorNameLength,
            "System");

        var validatedActorUserId = NormalizeOptional(
            actorUserId,
            MaxUserIdLength);

        var agreementId = NormalizeOptional(
            workflow.AgreementId,
            MaxAgreementIdLength);

        var documentId = NormalizeOptional(
            workflow.OriginalDocumentId,
            MaxDocumentIdLength);

        var fileName = NormalizeOptional(
            workflow.FileName,
            MaxFileNameLength);

        var signerEmail = NormalizeOptional(
            workflow.SignerEmail,
            MaxSignerEmailLength);

        var validatedPreviousStatus = NormalizeOptional(
            previousStatus,
            MaxStatusLength);

        var validatedNewStatus = NormalizeOptional(
            newStatus,
            MaxStatusLength);

        db.AuditEvents.Add(new AuditEvent
        {
            UserId = userId,
            ActorUserId = validatedActorUserId,
            ActorName = validatedActorName,
            EventType = validatedEventType,
            Description = validatedDescription,
            AgreementId = agreementId,
            OriginalDocumentId = documentId,
            FileName = fileName,
            SignerEmail = signerEmail,
            PreviousStatus = validatedPreviousStatus,
            NewStatus = validatedNewStatus,
            Source = validatedSource,
            OccurredAtUtc = DateTime.UtcNow
        });
    }

    /// <summary>
    /// Gets a display name from the authenticated principal.
    ///
    /// The returned value is display information only. It must not be used
    /// as an authorization or ownership identifier.
    /// </summary>
    public static string GetActorName(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var candidate =
            principal.FindFirst("name")?.Value ??
            principal.FindFirst(ClaimTypes.Name)?.Value ??
            principal.FindFirst("preferred_username")?.Value ??
            principal.FindFirst(ClaimTypes.Email)?.Value ??
            principal.Identity?.Name;

        return NormalizeOptional(
            candidate,
            MaxActorNameLength,
            "Authenticated user");
    }

    // ======================================================
    // Validation
    // ======================================================

    private static string ValidateRequired(
        string? value,
        int maxLength,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(
                "A required audit value is missing.",
                parameterName);
        }

        var normalized = value.Trim();

        if (normalized.Length > maxLength ||
            ContainsControlCharacters(normalized))
        {
            throw new ArgumentException(
                "An audit value is invalid.",
                parameterName);
        }

        return normalized;
    }

    private static string? NormalizeOptional(
        string? value,
        int maxLength,
        string? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var normalized = value.Trim();

        if (normalized.Length > maxLength ||
            ContainsControlCharacters(normalized))
        {
            throw new ArgumentException(
                "An optional audit value is invalid.",
                nameof(value));
        }

        return normalized;
    }

    private static string ValidateSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new ArgumentException(
                "An audit source is required.",
                nameof(source));
        }

        var normalized = source.Trim();

        if (!AllowedSources.Contains(normalized))
        {
            throw new ArgumentException(
                "The supplied audit source is not supported.",
                nameof(source));
        }

        return normalized;
    }

    private static bool ContainsControlCharacters(string value)
    {
        return value.Any(char.IsControl);
    }
}
