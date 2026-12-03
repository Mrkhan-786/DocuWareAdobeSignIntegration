using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeSignRecipient
{
    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    [StringLength(320, MinimumLength = 3)]
    public string Email { get; set; } = string.Empty;
}