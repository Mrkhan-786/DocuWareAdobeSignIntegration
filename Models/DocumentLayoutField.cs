using System;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class DocumentLayoutField
{
    // ======================================================
    // PRIMARY KEY
    // ======================================================

    public Guid Id { get; set; } = Guid.NewGuid();


    // ======================================================
    // PARENT LAYOUT
    // ======================================================

    [Required]
    public Guid DocumentLayoutId { get; set; }


    // ======================================================
    // FIELD INFORMATION
    // ======================================================

    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string FieldName { get; set; } = string.Empty;

    // Supported field types:
    // SIGNATURE, DATE, TEXT, INITIALS

    [Required]
    [RegularExpression(
        "^(SIGNATURE|DATE|TEXT|INITIALS)$",
        ErrorMessage = "Unsupported signing field type.")]
    [StringLength(30, MinimumLength = 1)]
    public string FieldType { get; set; } = string.Empty;


    // ======================================================
    // SIGNER AND PAGE ASSIGNMENT
    // ======================================================

    // The signer this field belongs to.
    // Signer numbering starts at 1.

    [Range(1, 10)]
    public int SignerNumber { get; set; } = 1;

    [Range(1, 1000)]
    public int PageNumber { get; set; } = 1;


    // ======================================================
    // NORMALIZED FIELD COORDINATES
    // ======================================================

    // Coordinates are normalized between 0.0 and 1.0.
    // X and Y represent the top-left position.

    [Range(0.0, 1.0)]
    public double X { get; set; }

    [Range(0.0, 1.0)]
    public double Y { get; set; }

    [Range(0.000001, 1.0)]
    public double Width { get; set; }

    [Range(0.000001, 1.0)]
    public double Height { get; set; }


    // ======================================================
    // FIELD REQUIREMENTS
    // ======================================================

    public bool IsRequired { get; set; } = true;


    // ======================================================
    // AUDIT TIMESTAMP
    // ======================================================

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;


    // ======================================================
    // NAVIGATION PROPERTY
    // ======================================================

    public DocumentLayout? DocumentLayout { get; set; }
}