using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class DocumentLayout
{
    // ======================================================
    // PRIMARY KEY
    // ======================================================

    public Guid Id { get; set; } = Guid.NewGuid();


    // ======================================================
    // TEMPLATE INFORMATION
    // ======================================================

    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string TemplateName { get; set; } = string.Empty;

    // Lowercase filename used for matching.
    // Normalize and validate this value server-side.
    // Do not use it directly as an unrestricted filesystem path.

    [Required]
    [StringLength(255, MinimumLength = 1)]
    [RegularExpression(
        @"^[a-z0-9][a-z0-9._-]*$",
        ErrorMessage = "TemplateKey contains invalid characters.")]
    public string TemplateKey { get; set; } = string.Empty;


    // ======================================================
    // VERSIONING
    // ======================================================

    [Range(1, int.MaxValue)]
    public int Version { get; set; } = 1;


    // ======================================================
    // ACTIVATION
    // ======================================================

    public bool IsActive { get; set; } = true;


    // ======================================================
    // OWNERSHIP
    // ======================================================

    [Required]
    [StringLength(450, MinimumLength = 1)]
    public string CreatedByUserId { get; set; } = string.Empty;


    // ======================================================
    // AUDIT TIMESTAMPS
    // ======================================================

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;


    // ======================================================
    // RELATED PAGES
    // ======================================================

    public ICollection<DocumentLayoutPage> Pages { get; set; }
        = new List<DocumentLayoutPage>();


    // ======================================================
    // RELATED SIGNING FIELDS
    // ======================================================

    public ICollection<DocumentLayoutField> Fields { get; set; }
        = new List<DocumentLayoutField>();
}