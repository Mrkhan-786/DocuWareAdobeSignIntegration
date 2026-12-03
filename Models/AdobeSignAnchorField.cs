using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeSignAnchorField
{
    /// <summary>
    /// Text/reference label configured by the signing form.
    /// Retained as metadata; it is not used to search PDF text.
    /// </summary>
    [Required]
    [StringLength(200, MinimumLength = 1)]
    public string AnchorText { get; set; } = string.Empty;

    /// <summary>
    /// Recipient who completes this field.
    /// Signer numbering starts at 1.
    /// </summary>
    [Range(1, 10)]
    public int SignerNumber { get; set; } = 1;

    /// <summary>
    /// Supported values:
    /// SIGNATURE, DATE, TEXT.
    /// </summary>
    [Required]
    [RegularExpression(
        "^(SIGNATURE|DATE|TEXT)$",
        ErrorMessage = "InputType must be SIGNATURE, DATE, or TEXT.")]
    [StringLength(30, MinimumLength = 1)]
    public string InputType { get; set; } = "SIGNATURE";

    /// <summary>
    /// Nominal field width in source-PDF points.
    /// </summary>
    [Range(1, 1000)]
    public int Width { get; set; } = 140;

    /// <summary>
    /// Nominal field height in source-PDF points.
    /// </summary>
    [Range(1, 1000)]
    public int Height { get; set; } = 24;

    /// <summary>
    /// Optional horizontal adjustment in source-PDF points.
    /// </summary>
    [Range(-1000, 1000)]
    public int OffsetX { get; set; }

    /// <summary>
    /// Optional vertical adjustment in source-PDF points.
    /// </summary>
    [Range(-1000, 1000)]
    public int OffsetY { get; set; }

    /// <summary>
    /// Indicates whether the field is mandatory.
    /// </summary>
    public bool Required { get; set; } = true;
}