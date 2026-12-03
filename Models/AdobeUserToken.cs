using System;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeUserToken
{
    // ======================================================
    // PRIMARY KEY / USER OWNERSHIP
    // ======================================================

    [Key]
    [Required]
    [StringLength(450, MinimumLength = 1)]
    public string UserId { get; set; } = string.Empty;


    // ======================================================
    // ENCRYPTED ADOBE SIGN TOKENS
    // ======================================================

    // These values must be encrypted using ASP.NET Core
    // Data Protection or an equivalent secure encryption
    // mechanism before being saved to the database.
    //
    // Never store plaintext access or refresh tokens here.

    [Required]
    [StringLength(16384, MinimumLength = 1)]
    public string EncryptedAccessToken { get; set; } = string.Empty;

    [Required]
    [StringLength(16384, MinimumLength = 1)]
    public string EncryptedRefreshToken { get; set; } = string.Empty;


    // ======================================================
    // ADOBE SIGN API CONFIGURATION
    // ======================================================

    // This must be validated against approved Adobe Sign
    // regional API hostnames before sending credentials.

    [Required]
    [StringLength(2048, MinimumLength = 1)]
    public string ApiAccessPoint { get; set; } = string.Empty;


    // ======================================================
    // TOKEN LIFETIME
    // ======================================================

    // UTC timestamp indicating when the access token expires.

    public DateTime AccessTokenExpiresUtc { get; set; }


    // ======================================================
    // AUDIT TIMESTAMP
    // ======================================================

    // UTC timestamp indicating when the token record
    // was last created or updated.

    public DateTime UpdatedUtc { get; set; }
}