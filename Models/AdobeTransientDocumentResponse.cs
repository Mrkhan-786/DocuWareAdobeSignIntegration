using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeTransientDocumentResponse
{
    [JsonPropertyName("transientDocumentId")]
    [Required]
    [StringLength(256, MinimumLength = 1)]
    public string TransientDocumentId { get; set; } = string.Empty;
}