using System;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class DashboardUserState
{
    // ======================================================
    // PRIMARY KEY / USER OWNERSHIP
    // ======================================================

    [Key]
    [Required]
    [StringLength(450, MinimumLength = 1)]
    public string UserId { get; set; } = string.Empty;


    // ======================================================
    // DASHBOARD STATE
    // ======================================================

    // UTC timestamp indicating when the user last cleared
    // their dashboard notifications or activity.

    public DateTime? DashboardClearedAtUtc { get; set; }
}