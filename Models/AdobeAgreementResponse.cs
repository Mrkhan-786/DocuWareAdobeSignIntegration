using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeAgreementResponse
{
    [JsonPropertyName("id")]
    [Required]
    [StringLength(128, MinimumLength = 1)]
    public string Id { get; set; } = string.Empty;
}