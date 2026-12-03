using System;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeSignSettings
{
    [Required]
    [StringLength(512, MinimumLength = 1)]
    public string ClientId { get; set; } = string.Empty;

    [Required]
    [StringLength(2048, MinimumLength = 1)]
    public string ClientSecret { get; set; } = string.Empty;

    [Required]
    [Url]
    [StringLength(2048)]
    public string BaseUrl { get; set; } = string.Empty;

    [Required]
    [Url]
    [StringLength(2048)]
    public string AuthorizationUrl { get; set; } = string.Empty;

    [Required]
    [Url]
    [StringLength(2048)]
    public string TokenUrl { get; set; } = string.Empty;

    [Required]
    [Url]
    [StringLength(2048)]
    public string RedirectUri { get; set; } = string.Empty;
}