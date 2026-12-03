using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeSignAgreementResult
{
    [Required]
    [StringLength(128, MinimumLength = 1)]
    public string AgreementId { get; set; } = string.Empty;

    [Required]
    [StringLength(50, MinimumLength = 1)]
    public string Status { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    [StringLength(320, MinimumLength = 3)]
    public string SignerEmail { get; set; } = string.Empty;

    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string DocumentName { get; set; } = string.Empty;

    // Authoring URL returned by Adobe Sign.
    // Only allow trusted HTTPS Adobe Sign URLs before
    // redirecting a browser to this value.

    [StringLength(2048)]
    [Url]
    public string AuthoringUrl { get; set; } = string.Empty;
}