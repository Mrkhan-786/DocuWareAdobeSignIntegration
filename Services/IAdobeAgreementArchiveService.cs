
namespace DocuWareAdobeSignIntegration.Services;

/// <summary>
/// Archives completed Adobe Sign agreements in the application's
/// local DocuWare File Cabinet.
/// </summary>
public interface IAdobeAgreementArchiveService
{
    /// <summary>
    /// Downloads a completed signed PDF from Adobe Sign and saves it
    /// in the application's local File Cabinet.
    ///
    /// The implementation must:
    /// - Validate the agreement ID and notification ID.
    /// - Verify that the agreement belongs to the authenticated user.
    /// - Confirm the agreement is actually signed using Adobe's API.
    /// - Never trust notification data alone as proof of completion.
    /// - Enforce PDF size and file-content validation.
    /// - Avoid logging access tokens, signed document contents,
    ///   or sensitive notification payloads.
    /// - Handle duplicate notifications idempotently.
    /// </summary>
    /// <param name="agreementId">The Adobe Sign agreement identifier.</param>
    /// <param name="notificationId">
    /// Optional notification identifier used for duplicate detection.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task MarkAgreementSignedAsync(
        string agreementId,
        string? notificationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the specified user's pending agreements and archives
    /// agreements that Adobe Sign independently confirms are signed.
    ///
    /// The implementation must:
    /// - Verify the user is authorized to synchronize these agreements.
    /// - Retrieve tokens only for the specified user.
    /// - Confirm agreement ownership and signed status with Adobe.
    /// - Apply bounded processing and safe retry behavior.
    /// - Avoid exposing one user's agreements to another user.
    /// </summary>
    /// <param name="userId">The user whose pending agreements are synchronized.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of agreements successfully synchronized.</returns>
    Task<int> SyncPendingAgreementsAsync(
        string userId,
        CancellationToken cancellationToken = default);
}
