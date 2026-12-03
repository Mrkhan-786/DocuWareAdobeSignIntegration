using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DocuWareAdobeSignIntegration.Models;

public class DocuWareDocument
{
    // ======================================================
    // DOCUWARE DOCUMENT IDENTIFIER
    // ======================================================

    [Required]
    [StringLength(256, MinimumLength = 1)]
    public string Id { get; set; } = string.Empty;


    // ======================================================
    // DOCUMENT NAME
    // ======================================================

    [Required]
    [StringLength(500, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;


    // ======================================================
    // FILE INFORMATION
    // ======================================================

    [StringLength(255)]
    public string? FileName { get; set; }


    // ======================================================
    // DOCUMENT TIMESTAMPS
    // ======================================================

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ModifiedAt { get; set; }


    // ======================================================
    // DOCUMENT STATUS
    // ======================================================

    [StringLength(100)]
    public string? Status { get; set; }


    // ======================================================
    // DOCUWARE INDEX FIELDS
    // ======================================================

    // DocuWare index fields can contain different JSON
    // value types, so JsonElement is retained.
    //
    // Treat these values as untrusted external data.
    // Validate individual values before using them in
    // queries, HTML output, filenames, or other operations.

    public Dictionary<string, JsonElement> IndexFields { get; set; }
        = new Dictionary<string, JsonElement>(
            StringComparer.OrdinalIgnoreCase);


    // ======================================================
    // JSON SERIALIZATION
    // ======================================================

    // Prevent accidental serialization of unexpected
    // extension data is not required here. Keep the
    // explicit model properties as the API contract.
}