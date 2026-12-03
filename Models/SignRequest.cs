using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace DocuWareAdobeSignIntegration.Models;

public class SignRequest
{
    // ======================================================
    // DOCUWARE DOCUMENT
    // ======================================================

    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string DocumentId { get; set; } = string.Empty;


    // ======================================================
    // DOCUMENT DETAILS
    // ======================================================

    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string DocumentType { get; set; } = string.Empty;

    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string AgreementNumber { get; set; } = string.Empty;


    // ======================================================
    // RECIPIENT DETAILS
    // ======================================================

    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string RecipientCompany { get; set; } = string.Empty;

    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string RecipientName { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    [StringLength(320, MinimumLength = 3)]
    public string RecipientEmail { get; set; } = string.Empty;


    // ======================================================
    // PROJECT DETAILS
    // ======================================================

    [StringLength(255)]
    public string ProjectName { get; set; } = string.Empty;


    // ======================================================
    // INTEGRATION-MANAGED VALUES
    // ======================================================

    // These values must only be assigned by trusted
    // server-side integration code.

    [JsonIgnore]
    public string AdobeAgreementId { get; set; } = string.Empty;

    [JsonIgnore]
    public string Status { get; set; } = string.Empty;
}