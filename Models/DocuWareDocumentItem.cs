using System;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public sealed record DocuWareDocumentItem(
    [property: Range(1, int.MaxValue)]
    int Id,

    [property: Required]
    [property: StringLength(500, MinimumLength = 1)]
    string Name,

    DateTime? CreatedAt,

    DateTime? LastModified)
{
    // ======================================================
    // DOCUWARE DOCUMENT TYPE
    // ======================================================

    [StringLength(100)]
    public string? DocumentType { get; init; }


    // ======================================================
    // DOCUMENT CATEGORY
    // ======================================================

    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string Category { get; init; } = "Uncategorised";


    // ======================================================
    // CATEGORY CSS CLASS
    // ======================================================

    // Must be selected from a controlled server-side
    // allowlist before being rendered into HTML.

    [Required]
    [RegularExpression(
        "^[a-z0-9-]{1,50}$",
        ErrorMessage = "Invalid category CSS class.")]
    [StringLength(50, MinimumLength = 1)]
    public string CategoryClass { get; init; } = "uncategorised";


    // ======================================================
    // RECIPIENT INFORMATION
    // ======================================================

    [StringLength(255)]
    public string? RecipientName { get; init; }

    [EmailAddress]
    [StringLength(320)]
    public string? RecipientEmail { get; init; }


    // ======================================================
    // SIGNATURE REQUEST DATE
    // ======================================================

    public DateTime? RequestDate { get; init; }
}