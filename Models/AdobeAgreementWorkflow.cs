using System;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class AdobeAgreementWorkflow
{
    // ======================================================
    // PRIMARY KEY
    // ======================================================

    public int Id { get; set; }


    // ======================================================
    // ADOBE SIGN AGREEMENT INFORMATION
    // ======================================================

    [Required]
    [StringLength(128, MinimumLength = 1)]
    public string AgreementId { get; set; } = string.Empty;

    [Required]
    [StringLength(450, MinimumLength = 1)]
    public string UserId { get; set; } = string.Empty;

    // Retained for compatibility with existing pages
    // and queries. Represents the first signer.

    [StringLength(255)]
    public string SignerName { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    [StringLength(320, MinimumLength = 3)]
    public string SignerEmail { get; set; } = string.Empty;

    [StringLength(500)]
    public string Subject { get; set; } = string.Empty;


    // ======================================================
    // MULTI-RECIPIENT SIGNING CONFIGURATION
    // ======================================================

    // JSON containing all configured recipients.
    // Validate JSON structure and recipient data before use.

    [Required]
    public string RecipientsJson { get; set; } = "[]";

    // Supported values:
    // Sequential
    // Parallel

    [Required]
    [StringLength(30, MinimumLength = 1)]
    public string SigningOrderMode { get; set; } = "Sequential";


    // ======================================================
    // ADOBE SIGN ANCHOR FIELD CONFIGURATION
    // ======================================================

    // JSON containing configured Adobe Sign anchor fields.
    // Validate JSON structure and allowed field types
    // before processing or sending to Adobe.

    [Required]
    public string AnchorFieldsJson { get; set; } = "[]";


    // ======================================================
    // ORIGINAL DOCUWARE DOCUMENT INFORMATION
    // ======================================================

    // These identifiers refer to the original DocuWare
    // document selected by the employee.

    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string OriginalDocumentId { get; set; } = string.Empty;

    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string FileCabinetId { get; set; } = string.Empty;

    [StringLength(100)]
    public string? SectionId { get; set; }

    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string FileName { get; set; } = string.Empty;


    // ======================================================
    // APPLICATION WORKFLOW STATUS
    // ======================================================

    // Expected statuses:
    //
    // Preparing in Adobe
    // Awaiting Signature
    // In Progress
    // Signed
    // Completed
    // Failed
    //
    // Adobe signing completion does not mean that
    // the document has been successfully archived.
    //
    // Completed must only be assigned after DocuWare
    // confirms that the signed document was saved.

    [Required]
    [StringLength(50, MinimumLength = 1)]
    public string Status { get; set; } = "Preparing in Adobe";


    // ======================================================
    // WORKFLOW TIMESTAMPS
    // ======================================================

    public DateTime SentAtUtc { get; set; } = DateTime.UtcNow;

    // Set after DocuWare confirms successful saving.

    public DateTime? CompletedAtUtc { get; set; }

    // Set after DocuWare confirms successful archiving.

    public DateTime? ArchivedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;


    // ======================================================
    // RECYCLE BIN
    // ======================================================

    /// <summary>
    /// Indicates whether this workflow has been moved
    /// to the application's recycle bin.
    /// </summary>
    public bool IsDeleted { get; set; } = false;

    /// <summary>
    /// UTC timestamp recording when the workflow
    /// was moved to the recycle bin.
    /// </summary>
    public DateTime? DeletedAtUtc { get; set; }


    // ======================================================
    // DOCUWARE REPLACEMENT TRACKING
    // ======================================================

    // Identifies the DocuWare document confirmed
    // as successfully saved.
    //
    // When replacing an existing document, this will
    // normally remain the original document ID.

    [StringLength(100)]
    public string? ArchivedDocumentId { get; set; }


    // ======================================================
    // LOCAL SIGNED PDF STORAGE
    // ======================================================

    // Tracks a local or staged copy of the signed PDF.
    //
    // This path must only be set by trusted server-side
    // code. Never accept a filesystem path directly
    // from a client request.
    //
    // Local storage alone does not mean DocuWare
    // archiving succeeded.

    [StringLength(2048)]
    public string? SignedPdfPath { get; set; }

    public DateTime? SignedPdfSavedAtUtc { get; set; }

    [Range(1, long.MaxValue)]
    public long? SignedPdfSizeBytes { get; set; }


    // ======================================================
    // DOCUWARE ARCHIVE TRACKING
    // ======================================================

    // Expected values:
    //
    // Not saved
    // Processing
    // Saved
    // Failed
    //
    // Saved must only be assigned after DocuWare
    // confirms the document save/replacement operation.

    [Required]
    [StringLength(50, MinimumLength = 1)]
    public string DocuWareArchiveStatus { get; set; } = "Not saved";

    [StringLength(4000)]
    public string? DocuWareArchiveError { get; set; }


    // ======================================================
    // ARCHIVE PROCESSING AND RETRY TRACKING
    // ======================================================

    // These properties are exclusively for the
    // DocuWare archive operation.
    //
    // Webhook status updates must not independently
    // mark a document as archived.

    public bool ArchiveInProgress { get; set; }

    [Range(0, int.MaxValue)]
    public int ArchiveAttempts { get; set; }

    public DateTime? LastArchiveAttemptUtc { get; set; }


    // ======================================================
    // FAILURE TRACKING
    // ======================================================

    [StringLength(4000)]
    public string? FailureMessage { get; set; }


    // ======================================================
    // CONVENIENCE PROPERTIES
    // ======================================================

    /// <summary>
    /// Indicates that DocuWare has confirmed that
    /// the signed document was successfully archived.
    ///
    /// Adobe signing completion or local PDF storage
    /// alone is not sufficient.
    /// </summary>
    public bool IsArchived =>
        ArchivedAtUtc.HasValue &&
        !string.IsNullOrWhiteSpace(ArchivedDocumentId) &&
        string.Equals(
            DocuWareArchiveStatus,
            "Saved",
            StringComparison.OrdinalIgnoreCase);


    /// <summary>
    /// Indicates that the complete workflow has
    /// successfully finished its DocuWare archive step.
    /// </summary>
    public bool IsCompleted =>
        IsArchived &&
        CompletedAtUtc.HasValue &&
        string.Equals(
            Status,
            "Completed",
            StringComparison.OrdinalIgnoreCase);


    /// <summary>
    /// Indicates that a local copy of the signed PDF
    /// has been saved.
    ///
    /// This does not mean DocuWare archiving succeeded.
    /// </summary>
    public bool IsAvailableInFileCabinet =>
        !string.IsNullOrWhiteSpace(SignedPdfPath) &&
        SignedPdfSavedAtUtc.HasValue &&
        SignedPdfSizeBytes.HasValue &&
        SignedPdfSizeBytes.Value > 0;


    /// <summary>
    /// Indicates that Adobe has completed signing,
    /// but DocuWare archiving has not yet been confirmed.
    /// </summary>
    public bool IsSignedAwaitingDocuWareSave =>
        string.Equals(
            Status,
            "Signed",
            StringComparison.OrdinalIgnoreCase) &&
        !IsArchived;
}