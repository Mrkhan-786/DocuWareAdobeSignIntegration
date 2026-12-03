using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeTokenResponse
{
    [JsonPropertyName("access_token")]
    [Required]
    [StringLength(8192, MinimumLength = 1)]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("refresh_token")]
    [StringLength(8192)]
    public string RefreshToken { get; set; } = string.Empty;

    [JsonPropertyName("token_type")]
    [Required]
    [StringLength(50, MinimumLength = 1)]
    public string TokenType { get; set; } = string.Empty;

    [JsonPropertyName("expires_in")]
    [Range(1, 31536000)]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("api_access_point")]
    [Required]
    [StringLength(2048, MinimumLength = 1)]
    [Url]
    public string ApiAccessPoint { get; set; } = string.Empty;

    [JsonPropertyName("web_access_point")]
    [StringLength(2048)]
    [Url]
    public string WebAccessPoint { get; set; } = string.Empty;
}