using System;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class DocuWareUserToken
{
    // ======================================================
    // USER IDENTIFIER
    // ======================================================

    [Key]
    [Required]
    [StringLength(450, MinimumLength = 1)]
    public string UserId { get; set; } = string.Empty;


    // ======================================================
    // ENCRYPTED ACCESS TOKEN
    // ======================================================

    [Required]
    [StringLength(16384, MinimumLength = 1)]
    public string EncryptedAccessToken { get; set; } = string.Empty;


    // ======================================================
    // ENCRYPTED REFRESH TOKEN
    // ======================================================

    [Required]
    [StringLength(16384, MinimumLength = 1)]
    public string EncryptedRefreshToken { get; set; } = string.Empty;


    // ======================================================
    // TOKEN EXPIRY
    // ======================================================

    public DateTime AccessTokenExpiresUtc { get; set; }


    // ======================================================
    // LAST UPDATED
    // ======================================================

    public DateTime UpdatedUtc { get; set; }
}