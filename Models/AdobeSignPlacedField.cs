using System;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeSignPlacedField
{
    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string FieldName { get; set; } = string.Empty;

    [Required]
    [RegularExpression(
        "^(SIGNATURE|DATE|TEXT|INITIALS)$",
        ErrorMessage = "FieldType must be SIGNATURE, DATE, TEXT, or INITIALS.")]
    [StringLength(30, MinimumLength = 1)]
    public string FieldType { get; set; } = string.Empty;

    [Range(1, 10)]
    public int SignerNumber { get; set; }

    // Adobe Sign page numbering starts at 1.
    [Range(1, 1000)]
    public int PageNumber { get; set; }

    // Normalized coordinates from the top-left of the
    // visible, rotated PDF page.

    [Range(0.0, 1.0)]
    public double X { get; set; }

    [Range(0.0, 1.0)]
    public double Y { get; set; }

    [Range(0.000001, 1.0)]
    public double Width { get; set; }

    [Range(0.000001, 1.0)]
    public double Height { get; set; }

    // Visible page dimensions in PDF points.

    [Range(0.001, 100000)]
    public double PageWidthPoints { get; set; }

    [Range(0.001, 100000)]
    public double PageHeightPoints { get; set; }

    // Only 0, 90, 180 or 270 are valid.
    [Range(0, 270)]
    public int Rotation { get; set; }

    // Original PDF MediaBox coordinates.

    [Range(-100000, 100000)]
    public double MediaBoxLeft { get; set; }

    [Range(-100000, 100000)]
    public double MediaBoxBottom { get; set; }

    [Range(-100000, 100000)]
    public double MediaBoxRight { get; set; }

    [Range(-100000, 100000)]
    public double MediaBoxTop { get; set; }

    // PDF CropBox coordinates.

    [Range(-100000, 100000)]
    public double CropBoxLeft { get; set; }

    [Range(-100000, 100000)]
    public double CropBoxBottom { get; set; }

    [Range(-100000, 100000)]
    public double CropBoxRight { get; set; }

    [Range(-100000, 100000)]
    public double CropBoxTop { get; set; }

    public bool IsRequired { get; set; } = true;

    // Optional prefilled value for a visual Date field.
    // Expected format: yyyy-MM-dd.

    [StringLength(10)]
    [RegularExpression(
        @"^\d{4}-\d{2}-\d{2}$",
        ErrorMessage = "DefaultValue must use yyyy-MM-dd format.")]
    public string? DefaultValue { get; set; }
}