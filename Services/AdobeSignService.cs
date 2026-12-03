using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using DocuWareAdobeSignIntegration.Models;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Services;

public class AdobeSignService
{
    private const string ApiVersion = "v6";

    private const int MaxPdfSizeBytes = 100 * 1024 * 1024;
    private const int MaxTransientUploadSizeBytes = 10 * 1024 * 1024;
    private const int MaxApiResponseBytes = 1024 * 1024;

    private const int MaxAgreementReadyAttempts = 10;
    private const int MaxSendStatusAttempts = 60;
    private const int MaxHttpRetries = 4;

    private const int MaxPlacedFields = 300;
    private const int MaxRecipients = 10;

    private const int MaxAgreementIdLength = 128;
    private const int MaxTransientDocumentIdLength = 256;
    private const int MaxAccessTokenLength = 16384;

    private const int MaxSubjectLength = 255;
    private const int MaxMessageLength = 10000;
    private const int MaxFileNameLength = 180;

    // The Designer stores page dimensions in PDF points.
    // Keep the existing visual coordinate mapping.
    private const double VisualAdobeUnitsPerPdfPoint = 1d;

    // Retained for the legacy Financial_Document_Request.pdf layout.
    private const double LegacyAdobeUnitsPerPdfPoint = 5d / 3d;

    private const double GeometryTolerance = 0.01d;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32
    };

    private static readonly JsonDocumentOptions JsonDocumentOptions = new()
    {
        MaxDepth = 32
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AdobeSignService> _logger;

    public AdobeSignService(
        IHttpClientFactory httpClientFactory,
        ILogger<AdobeSignService> logger)
    {
        _httpClientFactory = httpClientFactory
            ?? throw new ArgumentNullException(nameof(httpClientFactory));

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    // ============================================================
    // 1A. CREATE AGREEMENT USING LEGACY ANCHOR FIELDS
    // ============================================================

    public Task<AdobeSignAgreementResult> SendForSignatureAsync(
        Stream pdfStream,
        string fileName,
        List<AdobeSignRecipient> recipients,
        string subject,
        string? message,
        string signingOrderMode,
        List<AdobeSignAnchorField> anchorFields,
        string accessToken,
        string apiAccessPoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(anchorFields);

        return CreateAgreementCoreAsync(
            pdfStream,
            fileName,
            recipients,
            subject,
            message,
            signingOrderMode,
            anchorFields,
            null,
            accessToken,
            apiAccessPoint,
            cancellationToken);
    }

    // ============================================================
    // 1B. CREATE AGREEMENT USING VISUAL PDF LAYOUT
    // ============================================================

    public Task<AdobeSignAgreementResult> SendForSignatureAsync(
        Stream pdfStream,
        string fileName,
        List<AdobeSignRecipient> recipients,
        string subject,
        string? message,
        string signingOrderMode,
        List<AdobeSignPlacedField> placedFields,
        string accessToken,
        string apiAccessPoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(placedFields);

        return CreateAgreementCoreAsync(
            pdfStream,
            fileName,
            recipients,
            subject,
            message,
            signingOrderMode,
            null,
            placedFields,
            accessToken,
            apiAccessPoint,
            cancellationToken);
    }

    // ============================================================
    // 1C. SHARED AGREEMENT CREATION
    // ============================================================

    private async Task<AdobeSignAgreementResult> CreateAgreementCoreAsync(
        Stream pdfStream,
        string fileName,
        List<AdobeSignRecipient> recipients,
        string subject,
        string? message,
        string signingOrderMode,
        List<AdobeSignAnchorField>? anchorFields,
        List<AdobeSignPlacedField>? placedFields,
        string accessToken,
        string apiAccessPoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pdfStream);
        ArgumentNullException.ThrowIfNull(recipients);

        if (!pdfStream.CanRead)
        {
            throw new ArgumentException(
                "The supplied PDF stream is not readable.",
                nameof(pdfStream));
        }

        var safeFileName = NormalizeFileName(fileName);

        var normalizedSubject = ValidateSubject(subject);
        var normalizedMessage = ValidateMessage(message);

        accessToken = ValidateAccessToken(accessToken);

        var baseUrl = NormalizeApiAccessPoint(apiAccessPoint);

        if (recipients.Count == 0)
        {
            throw new ArgumentException(
                "At least one Adobe Sign recipient is required.",
                nameof(recipients));
        }

        ValidateRecipients(recipients);

        if ((anchorFields == null) == (placedFields == null))
        {
            throw new InvalidOperationException(
                "Provide either legacy anchor fields or visual PDF fields, but not both.");
        }

        if (!string.Equals(
                signingOrderMode,
                "Sequential",
                StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(
                signingOrderMode,
                "Parallel",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Signing order must be Sequential or Parallel.",
                nameof(signingOrderMode));
        }

        var normalizedSigningOrder =
            string.Equals(
                signingOrderMode,
                "Parallel",
                StringComparison.OrdinalIgnoreCase)
                ? "Parallel"
                : "Sequential";

        if (placedFields != null)
        {
            ValidatePlacedFields(
                placedFields,
                recipients.Count);
        }

        if (anchorFields != null)
        {
            ValidateAnchorFields(
                anchorFields,
                recipients.Count);
        }

        var useFinancialRequestLayout =
            anchorFields != null &&
            IsFinancialDocumentRequestTemplate(safeFileName);

        if (useFinancialRequestLayout && recipients.Count > 2)
        {
            throw new InvalidOperationException(
                "The supplied Financial_Document_Request.pdf template supports two signing blocks only. Use a template with additional signing blocks for more than two signers.");
        }

        var pdfBytes = await ReadPdfAsync(
            pdfStream,
            MaxTransientUploadSizeBytes,
            cancellationToken);

        _logger.LogInformation(
            "Starting Adobe Sign agreement creation. Recipients: {RecipientCount}; signing order: {SigningOrder}; visual layout: {HasVisualLayout}.",
            recipients.Count,
            normalizedSigningOrder,
            placedFields != null);

        // Do not automatically retry this POST.
        // Retrying a non-idempotent upload can create duplicate documents.
        var transientDocumentId = await UploadTransientDocumentAsync(
            baseUrl,
            pdfBytes,
            safeFileName,
            accessToken,
            cancellationToken);

        var participantSets = BuildParticipantSets(
            recipients,
            normalizedSigningOrder);

        var agreementPayload = new
        {
            fileInfos = new[]
            {
                new
                {
                    transientDocumentId
                }
            },
            name = normalizedSubject,
            message = normalizedMessage,
            participantSetsInfo = participantSets,
            signatureType = "ESIGN",
            state = "AUTHORING",
            locale = "en_US"
        };

        var agreementJson = JsonSerializer.Serialize(
            agreementPayload,
            JsonOptions);

        // POST /agreements is non-idempotent.
        // Do not automatically retry this operation.
        using var agreementResponse = await SendJsonRequestOnceAsync(
            HttpMethod.Post,
            $"{baseUrl}/agreements",
            agreementJson,
            accessToken,
            cancellationToken);

        // Read the response even if the browser request has been cancelled.
        // The agreement may already have been created by Adobe.
        var agreementResponseBody =
            await ReadResponseBodyAsync(
                agreementResponse,
                CancellationToken.None);

        if (!agreementResponse.IsSuccessStatusCode)
        {
            throw CreateAdobeException(
                "create the Adobe Sign agreement",
                agreementResponse.StatusCode,
                agreementResponseBody);
        }

        var agreementId = ReadAgreementId(agreementResponseBody);

        if (string.IsNullOrWhiteSpace(agreementId) ||
            !IsValidOpaqueId(
                agreementId,
                MaxAgreementIdLength))
        {
            throw new InvalidOperationException(
                "Adobe Sign accepted the agreement request but did not return a usable agreement ID. Check Adobe Manage before submitting this document again.");
        }

        agreementId = agreementId.Trim();

        _logger.LogInformation(
            "Adobe Sign agreement {AgreementId} was created in AUTHORING state.",
            agreementId);

        var agreementStatus = "AUTHORING";

        try
        {
            agreementStatus = await WaitForAgreementReadyAsync(
                baseUrl,
                agreementId,
                accessToken,
                cancellationToken);

            if (placedFields != null)
            {
                await AddPlacedFormFieldsAsync(
                    baseUrl,
                    agreementId,
                    placedFields,
                    recipients,
                    accessToken,
                    cancellationToken);
            }
            else if (useFinancialRequestLayout)
            {
                await AddFinancialRequestFormFieldsAsync(
                    baseUrl,
                    agreementId,
                    anchorFields!,
                    recipients,
                    accessToken,
                    cancellationToken);
            }
            else if (anchorFields!.Count > 0)
            {
                throw new InvalidOperationException(
                    "No automatic coordinate layout is configured for the supplied PDF. The agreement has been created in AUTHORING. Configure a visual Document Layout before sending it.");
            }

            _logger.LogInformation(
                "Adobe agreement {AgreementId} is prepared in AUTHORING.",
                agreementId);

            return new AdobeSignAgreementResult
            {
                AgreementId = agreementId,
                Status = agreementStatus,
                AuthoringUrl = string.Empty
            };
        }
        catch (Exception ex)
        {
            // Do not log the exception object here. Provider exceptions can
            // contain response data or other information that should not
            // appear in application logs.
            _logger.LogError(
                "Adobe agreement {AgreementId} was created, but preparation failed. Status: {AdobeStatus}; failure type: {FailureType}.",
                agreementId,
                agreementStatus,
                ex.GetType().Name);

            throw new AdobeAgreementCreatedException(
                agreementId,
                agreementStatus,
                ex);
        }
    }

    // ============================================================
    // 2. VALIDATE LEGACY ANCHOR FIELDS
    // ============================================================

    private static void ValidateAnchorFields(
        List<AdobeSignAnchorField> fields,
        int recipientCount)
    {
        if (fields.Count > MaxPlacedFields)
        {
            throw new InvalidOperationException(
                $"A maximum of {MaxPlacedFields} document fields is supported.");
        }

        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];

            if (field == null)
            {
                throw new InvalidOperationException(
                    $"Legacy document field {i + 1} is invalid.");
            }

            if (string.IsNullOrWhiteSpace(field.AnchorText) ||
                field.AnchorText.Trim().Length > 200 ||
                ContainsDisallowedControlCharacters(field.AnchorText))
            {
                throw new InvalidOperationException(
                    $"Legacy document field {i + 1} has an invalid anchor value.");
            }

            if (field.SignerNumber < 1 ||
                field.SignerNumber > recipientCount)
            {
                throw new InvalidOperationException(
                    $"Legacy document field {i + 1} has an invalid signer assignment.");
            }

            if (string.IsNullOrWhiteSpace(field.InputType) ||
                field.InputType.Trim().Length > 30 ||
                ContainsDisallowedControlCharacters(field.InputType))
            {
                throw new InvalidOperationException(
                    $"Legacy document field {i + 1} has an invalid input type.");
            }

            if (field.Width < 1 || field.Width > 1000 ||
                field.Height < 1 || field.Height > 1000)
            {
                throw new InvalidOperationException(
                    $"Legacy document field {i + 1} has invalid dimensions.");
            }

            if (field.OffsetX < -1000 || field.OffsetX > 1000 ||
                field.OffsetY < -1000 || field.OffsetY > 1000)
            {
                throw new InvalidOperationException(
                    $"Legacy document field {i + 1} has invalid positioning offsets.");
            }
        }
    }

    // ============================================================
    // 3. VALIDATE VISUAL PDF FIELDS AND PAGE GEOMETRY
    // ============================================================

    private static void ValidatePlacedFields(
        List<AdobeSignPlacedField> fields,
        int recipientCount)
    {
        if (fields.Count == 0)
        {
            throw new InvalidOperationException(
                "The selected document layout does not contain any configured fields.");
        }

        if (fields.Count > MaxPlacedFields)
        {
            throw new InvalidOperationException(
                $"A maximum of {MaxPlacedFields} document fields is supported.");
        }

        var supportedTypes = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase)
        {
            "Signature",
            "Initials",
            "Name",
            "Date",
            "Text",
            "Checkbox"
        };

        var signerSignatureCounts = new int[recipientCount + 1];

        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];

            if (field == null)
            {
                throw new InvalidOperationException(
                    $"Document field {i + 1} is invalid.");
            }

            if (string.IsNullOrWhiteSpace(field.FieldName) ||
                field.FieldName.Trim().Length > 100 ||
                ContainsDisallowedControlCharacters(field.FieldName))
            {
                throw new InvalidOperationException(
                    $"Document field {i + 1} has an invalid name.");
            }

            if (string.IsNullOrWhiteSpace(field.FieldType) ||
                field.FieldType.Trim().Length > 30 ||
                !supportedTypes.Contains(field.FieldType.Trim()))
            {
                throw new InvalidOperationException(
                    $"Document field {i + 1} has an unsupported field type.");
            }

            if (field.SignerNumber < 1 ||
                field.SignerNumber > recipientCount)
            {
                throw new InvalidOperationException(
                    $"Document field {i + 1} has an invalid signer assignment.");
            }

            if (field.PageNumber < 1 ||
                field.PageNumber > 1000)
            {
                throw new InvalidOperationException(
                    $"Document field {i + 1} references an invalid page number.");
            }

            if (!IsFinitePositive(field.PageWidthPoints) ||
                !IsFinitePositive(field.PageHeightPoints) ||
                field.PageWidthPoints > 100000 ||
                field.PageHeightPoints > 100000)
            {
                throw new InvalidOperationException(
                    $"Document field {i + 1} has invalid PDF page dimensions.");
            }

            if (!IsNormalisedCoordinate(field.X) ||
                !IsNormalisedCoordinate(field.Y) ||
                !IsNormalisedCoordinate(field.Width) ||
                !IsNormalisedCoordinate(field.Height) ||
                field.Width <= 0 ||
                field.Height <= 0)
            {
                throw new InvalidOperationException(
                    $"Document field {i + 1} has invalid position or dimensions.");
            }

            if (field.X + field.Width > 1.000001 ||
                field.Y + field.Height > 1.000001)
            {
                throw new InvalidOperationException(
                    $"Document field {i + 1} extends beyond the PDF page boundary.");
            }

            ValidatePageGeometry(field);

            if (string.Equals(
                    field.FieldType.Trim(),
                    "Signature",
                    StringComparison.OrdinalIgnoreCase))
            {
                signerSignatureCounts[field.SignerNumber]++;
            }
        }

        for (var signerNumber = 1;
             signerNumber <= recipientCount;
             signerNumber++)
        {
            if (signerSignatureCounts[signerNumber] == 0)
            {
                throw new InvalidOperationException(
                    $"Signer {signerNumber} does not have a signature field in the saved document layout.");
            }
        }
    }

    private static void ValidatePageGeometry(
        AdobeSignPlacedField field)
    {
        if (field.Rotation != 0 &&
            field.Rotation != 90 &&
            field.Rotation != 180 &&
            field.Rotation != 270)
        {
            throw new InvalidOperationException(
                "The document layout contains an unsupported page rotation.");
        }

        var boxValues = new[]
        {
            field.MediaBoxLeft,
            field.MediaBoxBottom,
            field.MediaBoxRight,
            field.MediaBoxTop,
            field.CropBoxLeft,
            field.CropBoxBottom,
            field.CropBoxRight,
            field.CropBoxTop
        };

        if (boxValues.Any(value =>
                !double.IsFinite(value) ||
                Math.Abs(value) > 100000))
        {
            throw new InvalidOperationException(
                "The document layout contains invalid MediaBox or CropBox coordinates.");
        }

        // Older layouts may not have page-box metadata.
        var hasPageBoxMetadata = boxValues.Any(
            value => Math.Abs(value) > GeometryTolerance);

        if (!hasPageBoxMetadata)
        {
            return;
        }

        var mediaWidth =
            field.MediaBoxRight - field.MediaBoxLeft;

        var mediaHeight =
            field.MediaBoxTop - field.MediaBoxBottom;

        var cropWidth =
            field.CropBoxRight - field.CropBoxLeft;

        var cropHeight =
            field.CropBoxTop - field.CropBoxBottom;

        if (!IsFinitePositive(mediaWidth) ||
            !IsFinitePositive(mediaHeight))
        {
            throw new InvalidOperationException(
                "The document layout contains an invalid PDF MediaBox.");
        }

        if (!IsFinitePositive(cropWidth) ||
            !IsFinitePositive(cropHeight))
        {
            throw new InvalidOperationException(
                "The document layout contains an invalid PDF CropBox.");
        }

        if (field.CropBoxLeft < field.MediaBoxLeft - GeometryTolerance ||
            field.CropBoxBottom < field.MediaBoxBottom - GeometryTolerance ||
            field.CropBoxRight > field.MediaBoxRight + GeometryTolerance ||
            field.CropBoxTop > field.MediaBoxTop + GeometryTolerance)
        {
            throw new InvalidOperationException(
                "The document layout CropBox extends outside its MediaBox.");
        }
    }

    private static bool IsNormalisedCoordinate(double value)
    {
        return double.IsFinite(value) &&
               value >= 0 &&
               value <= 1;
    }

    private static bool IsFinitePositive(double value)
    {
        return double.IsFinite(value) &&
               value > 0;
    }

    // ============================================================
    // 4. ADD GENERAL VISUAL FORM FIELDS TO ADOBE SIGN
    // ============================================================

    private async Task AddPlacedFormFieldsAsync(
        string baseUrl,
        string agreementId,
        List<AdobeSignPlacedField> placedFields,
        List<AdobeSignRecipient> recipients,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var participantSetIds = await GetParticipantSetIdsByEmailAsync(
            baseUrl,
            agreementId,
            recipients,
            accessToken,
            cancellationToken);

        var fields = BuildPlacedFormFields(
            placedFields,
            recipients,
            participantSetIds);

        if (fields.Length == 0)
        {
            throw new InvalidOperationException(
                "No Adobe Sign form fields could be generated from the saved document layout.");
        }

        var etag = await GetAgreementFormFieldsEtagAsync(
            baseUrl,
            agreementId,
            accessToken,
            cancellationToken);

        var payload = JsonSerializer.Serialize(
            new { fields },
            JsonOptions);

        var url =
            $"{baseUrl}/agreements/{Uri.EscapeDataString(agreementId)}/formFields";

        using var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Put,
                    url);

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                request.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/json"));

                request.Headers.TryAddWithoutValidation(
                    "If-Match",
                    etag);

                request.Content = new StringContent(
                    payload,
                    Encoding.UTF8,
                    "application/json");

                return Task.FromResult(request);
            },
            cancellationToken);

        var responseBody =
            await ReadResponseBodyAsync(
                response,
                cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateAdobeException(
                "place the saved visual fields on the PDF agreement",
                response.StatusCode,
                responseBody);
        }

        _logger.LogInformation(
            "Successfully placed {FieldCount} visual form fields on Adobe agreement {AgreementId}. Recipient count: {RecipientCount}.",
            fields.Length,
            agreementId,
            recipients.Count);
    }

    // ============================================================
    // 5. CONVERT SAVED VISUAL FIELDS TO ADOBE FORM FIELDS
    // ============================================================

    private object[] BuildPlacedFormFields(
        List<AdobeSignPlacedField> placedFields,
        List<AdobeSignRecipient> recipients,
        Dictionary<string, string> participantSetIdsByEmail)
    {
        var result = new List<object>();

        for (var i = 0; i < placedFields.Count; i++)
        {
            var field = placedFields[i];

            var recipient =
                recipients[field.SignerNumber - 1];

            var recipientEmail =
                recipient.Email.Trim();

            if (!participantSetIdsByEmail.TryGetValue(
                    recipientEmail,
                    out var participantSetId) ||
                string.IsNullOrWhiteSpace(participantSetId))
            {
                throw new InvalidOperationException(
                    $"Adobe did not return a participant-set ID for signer {field.SignerNumber}.");
            }

            var placement =
                ConvertPlacedFieldLocation(field);

            // Avoid logging recipient data, document field names or
            // detailed document geometry.
            _logger.LogDebug(
                "Preparing Adobe visual form field {FieldNumber}. Signer: {SignerNumber}; type: {FieldType}.",
                i + 1,
                field.SignerNumber,
                field.FieldType);

            var fieldName = CreateAdobeFieldName(
                field.FieldName,
                i + 1);

            var locations = new[]
            {
                new
                {
                    pageNumber = field.PageNumber,
                    top = placement.Top,
                    left = placement.Left,
                    width = placement.Width,
                    height = placement.Height
                }
            };

            result.Add(CreateAdobeFieldPayload(
                field,
                fieldName,
                participantSetId,
                locations));
        }

        return result.ToArray();
    }

    // ============================================================
    // 6. CONVERT PDF.JS NORMALISED COORDINATES TO ADOBE COORDINATES
    // ============================================================

    private static (
        double Left,
        double Top,
        double Width,
        double Height)
        ConvertPlacedFieldLocation(
            AdobeSignPlacedField field)
    {
        var adobePageWidth =
            field.PageWidthPoints * VisualAdobeUnitsPerPdfPoint;

        var adobePageHeight =
            field.PageHeightPoints * VisualAdobeUnitsPerPdfPoint;

        var left =
            field.X * adobePageWidth;

        var top =
            (1d - field.Y) * adobePageHeight;

        var width =
            field.Width * adobePageWidth;

        var height =
            field.Height * adobePageHeight;

        if (!double.IsFinite(left) ||
            !double.IsFinite(top) ||
            !double.IsFinite(width) ||
            !double.IsFinite(height) ||
            !IsFinitePositive(adobePageWidth) ||
            !IsFinitePositive(adobePageHeight) ||
            left < 0 ||
            top < 0 ||
            width <= 0 ||
            height <= 0 ||
            left + width > adobePageWidth + 0.001 ||
            top > adobePageHeight + 0.001 ||
            top - height < -0.001)
        {
            throw new InvalidOperationException(
                "The saved document layout contains Adobe field coordinates outside the PDF page.");
        }

        return
        (
            Math.Round(left, 3),
            Math.Round(top, 3),
            Math.Round(width, 3),
            Math.Round(height, 3)
        );
    }

    // ============================================================
    // 7. BUILD ADOBE FORM-FIELD PAYLOAD BY FIELD TYPE
    // ============================================================

    private static object CreateAdobeFieldPayload(
        AdobeSignPlacedField field,
        string fieldName,
        string participantSetId,
        object[] locations)
    {
        var fieldType =
            field.FieldType.Trim().ToUpperInvariant();

        return fieldType switch
        {
            "SIGNATURE" => new
            {
                name = fieldName,
                inputType = "SIGNATURE",
                contentType = "SIGNATURE",
                required = field.IsRequired,
                visible = true,
                assignee = participantSetId,
                locations
            },

            "INITIALS" => new
            {
                name = fieldName,
                inputType = "SIGNATURE",
                contentType = "SIGNER_INITIALS",
                required = field.IsRequired,
                visible = true,
                assignee = participantSetId,
                locations
            },

            "NAME" => new
            {
                name = fieldName,
                inputType = "TEXT_FIELD",
                contentType = "SIGNER_NAME",
                readOnly = true,
                required = field.IsRequired,
                visible = true,
                assignee = participantSetId,
                locations
            },

            "DATE" => new
            {
                name = fieldName,
                inputType = "TEXT_FIELD",
                contentType = "SIGNATURE_DATE",
                displayFormatType = "DATE",
                format = "DATE_DD_MM_YYYY",
                readOnly = true,
                required = field.IsRequired,
                visible = true,
                assignee = participantSetId,
                locations
            },

            "TEXT" => new
            {
                name = fieldName,
                inputType = "TEXT_FIELD",
                contentType = "DATA",
                readOnly = false,
                required = field.IsRequired,
                visible = true,
                assignee = participantSetId,
                locations
            },

            "CHECKBOX" => new
            {
                name = fieldName,
                inputType = "CHECKBOX",
                contentType = "DATA",
                readOnly = false,
                required = field.IsRequired,
                visible = true,
                assignee = participantSetId,
                locations
            },

            _ => throw new InvalidOperationException(
                "The saved document layout contains an unsupported Adobe Sign field type.")
        };
    }

    // ============================================================
    // 8. GENERATE A SAFE ADOBE FIELD NAME
    // ============================================================

    private static string CreateAdobeFieldName(
        string originalName,
        int index)
    {
        var characters = originalName
            .Trim()
            .Select(character =>
                char.IsLetterOrDigit(character) || character == '_'
                    ? character
                    : '_')
            .ToArray();

        var safeName =
            new string(characters).Trim('_');

        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "field";
        }

        const int maximumNameLength = 80;

        if (safeName.Length > maximumNameLength)
        {
            safeName = safeName[..maximumNameLength];
        }

        return $"dw_{index}_{safeName}";
    }

    // ============================================================
    // 9. SEND AN EXISTING AGREEMENT FOR SIGNATURE
    // ============================================================

    public async Task<string> SendAgreementForSignatureAsync(
        string agreementId,
        string accessToken,
        string apiAccessPoint,
        CancellationToken cancellationToken = default)
    {
        agreementId = NormalizeAgreementId(agreementId);
        accessToken = ValidateAccessToken(accessToken);

        var baseUrl =
            NormalizeApiAccessPoint(apiAccessPoint);

        var url =
            $"{baseUrl}/agreements/{Uri.EscapeDataString(agreementId)}/state";

        var payload = JsonSerializer.Serialize(
            new { state = "IN_PROCESS" },
            JsonOptions);

        const int maximumStateUpdateAttempts = 2;

        var stateUpdateAccepted = false;

        for (var attempt = 1;
             attempt <= maximumStateUpdateAttempts;
             attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var agreementSnapshot =
                await GetAgreementStatusAndEtagAsync(
                    agreementId,
                    accessToken,
                    apiAccessPoint,
                    cancellationToken);

            var currentStatus =
                agreementSnapshot.Status;

            var etag =
                agreementSnapshot.ETag;

            _logger.LogInformation(
                "Adobe agreement {AgreementId} currently has status {Status}. ETag available: {HasETag}.",
                agreementId,
                currentStatus,
                !string.IsNullOrWhiteSpace(etag));

            if (IsAlreadySentOrCompleted(currentStatus))
            {
                _logger.LogInformation(
                    "Adobe agreement {AgreementId} has already been sent. Current status: {Status}.",
                    agreementId,
                    currentStatus);

                return currentStatus;
            }

            if (!string.Equals(
                    currentStatus,
                    "AUTHORING",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Adobe agreement {agreementId} cannot be sent because its current status is {currentStatus}. Expected AUTHORING.");
            }

            if (string.IsNullOrWhiteSpace(etag))
            {
                throw new InvalidOperationException(
                    "Adobe Sign did not return an ETag. The agreement cannot safely transition from AUTHORING to IN_PROCESS.");
            }

            _logger.LogInformation(
                "Sending Adobe agreement {AgreementId} from AUTHORING to IN_PROCESS. Attempt {Attempt}/{MaximumAttempts}.",
                agreementId,
                attempt,
                maximumStateUpdateAttempts);

            using var response = await SendOnceAsync(
                () =>
                {
                    var request = new HttpRequestMessage(
                        HttpMethod.Put,
                        url);

                    request.Headers.Authorization =
                        new AuthenticationHeaderValue("Bearer", accessToken);

                    request.Headers.Accept.Add(
                        new MediaTypeWithQualityHeaderValue("application/json"));

                    request.Headers.TryAddWithoutValidation(
                        "If-Match",
                        etag);

                    request.Content = new StringContent(
                        payload,
                        Encoding.UTF8,
                        "application/json");

                    return Task.FromResult(request);
                },
                cancellationToken);

            var responseBody =
                await ReadResponseBodyAsync(
                    response,
                    cancellationToken);

            if (response.StatusCode == HttpStatusCode.PreconditionFailed &&
                attempt < maximumStateUpdateAttempts)
            {
                _logger.LogWarning(
                    "Adobe agreement {AgreementId} returned HTTP 412 because its ETag is stale. Retrieving a fresh ETag before retrying.",
                    agreementId);

                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw CreateAdobeException(
                    "send the existing Adobe Sign agreement for signature",
                    response.StatusCode,
                    responseBody);
            }

            stateUpdateAccepted = true;

            _logger.LogInformation(
                "Adobe accepted the state transition request for agreement {AgreementId}. HTTP status: {HttpStatus}.",
                agreementId,
                (int)response.StatusCode);

            break;
        }

        if (!stateUpdateAccepted)
        {
            throw new InvalidOperationException(
                "Adobe did not accept the agreement state transition.");
        }

        string? updatedStatus = null;

        for (var attempt = 1;
             attempt <= MaxSendStatusAttempts;
             attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            updatedStatus = await GetAgreementStatusAsync(
                agreementId,
                accessToken,
                apiAccessPoint,
                cancellationToken);

            if (IsAgreementSentStatus(updatedStatus))
            {
                _logger.LogInformation(
                    "Adobe agreement {AgreementId} is now in signing status {Status}. Attempt {Attempt}/{MaxAttempts}.",
                    agreementId,
                    updatedStatus,
                    attempt,
                    MaxSendStatusAttempts);

                return updatedStatus;
            }

            if (IsTerminalFailureStatus(updatedStatus))
            {
                throw new InvalidOperationException(
                    $"Adobe accepted the send request, but the agreement entered terminal status {updatedStatus}.");
            }

            _logger.LogInformation(
                "Adobe agreement {AgreementId} is still transitioning. Current status: {Status}. Attempt {Attempt}/{MaxAttempts}.",
                agreementId,
                updatedStatus,
                attempt,
                MaxSendStatusAttempts);

            if (attempt < MaxSendStatusAttempts)
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(2),
                    cancellationToken);
            }
        }

        throw new InvalidOperationException(
            $"Adobe accepted the send request, but the agreement did not reach a signing state within {MaxSendStatusAttempts * 2} seconds. Last status: {updatedStatus ?? "Unknown"}. Do not create another agreement; check this agreement in Adobe Manage before retrying.");
    }

    // ============================================================
    // 10. GET AGREEMENT STATUS AND LATEST ETAG
    // ============================================================

    private async Task<(string Status, string ETag)>
        GetAgreementStatusAndEtagAsync(
            string agreementId,
            string accessToken,
            string apiAccessPoint,
            CancellationToken cancellationToken)
    {
        agreementId = NormalizeAgreementId(agreementId);
        accessToken = ValidateAccessToken(accessToken);

        var baseUrl =
            NormalizeApiAccessPoint(apiAccessPoint);

        var url =
            $"{baseUrl}/agreements/{Uri.EscapeDataString(agreementId)}";

        using var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    url);

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                request.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/json"));

                return Task.FromResult(request);
            },
            cancellationToken);

        var responseBody =
            await ReadResponseBodyAsync(
                response,
                cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateAdobeException(
                "retrieve the Adobe agreement status and ETag",
                response.StatusCode,
                responseBody);
        }

        using var document =
            JsonDocument.Parse(
                responseBody,
                JsonDocumentOptions);

        var status =
            GetJsonString(
                document.RootElement,
                "status");

        if (string.IsNullOrWhiteSpace(status))
        {
            throw new InvalidOperationException(
                "Adobe Sign did not return an agreement status.");
        }

        var normalizedStatus =
            NormalizeAdobeStatus(status);

        var etag =
            GetResponseEtag(response);

        if (string.IsNullOrWhiteSpace(etag))
        {
            _logger.LogError(
                "Adobe Sign returned agreement {AgreementId} without an ETag. HTTP status: {HttpStatus}.",
                agreementId,
                (int)response.StatusCode);

            throw new InvalidOperationException(
                "Adobe Sign did not include an ETag. The agreement state transition cannot safely continue.");
        }

        _logger.LogInformation(
            "Successfully retrieved agreement status and ETag for Adobe agreement {AgreementId}. Status: {Status}.",
            agreementId,
            normalizedStatus);

        return (
            normalizedStatus,
            etag);
    }

    private static bool IsAgreementSentStatus(string? status)
    {
        return status?.Trim().ToUpperInvariant() switch
        {
            "IN_PROCESS" => true,
            "OUT_FOR_SIGNATURE" => true,
            "OUT_FOR_SIGNING" => true,
            "AGREEMENT_VIEWED" => true,
            "SIGNED" => true,
            "APPROVED" => true,
            "COMPLETED" => true,
            _ => false
        };
    }

    private static bool IsAlreadySentOrCompleted(string? status)
    {
        return IsAgreementSentStatus(status);
    }

    // ============================================================
    // 11. VALIDATE RECIPIENTS
    // ============================================================

    private static void ValidateRecipients(
        List<AdobeSignRecipient> recipients)
    {
        if (recipients.Count > MaxRecipients)
        {
            throw new ArgumentException(
                $"A maximum of {MaxRecipients} signing recipients is supported.",
                nameof(recipients));
        }

        var emails = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < recipients.Count; i++)
        {
            var recipient = recipients[i];

            if (recipient == null)
            {
                throw new ArgumentException(
                    $"Recipient {i + 1} is invalid.",
                    nameof(recipients));
            }

            if (string.IsNullOrWhiteSpace(recipient.Name))
            {
                throw new ArgumentException(
                    $"Recipient {i + 1} must have a name.",
                    nameof(recipients));
            }

            var name =
                recipient.Name.Trim();

            if (name.Length > 255 ||
                ContainsDisallowedControlCharacters(name))
            {
                throw new ArgumentException(
                    $"Recipient {i + 1} has an invalid name.",
                    nameof(recipients));
            }

            if (string.IsNullOrWhiteSpace(recipient.Email))
            {
                throw new ArgumentException(
                    $"Recipient {i + 1} must have an email address.",
                    nameof(recipients));
            }

            var email =
                recipient.Email.Trim();

            if (!TryNormalizeEmail(email, out var normalizedEmail))
            {
                throw new ArgumentException(
                    $"Recipient {i + 1} has an invalid email address.",
                    nameof(recipients));
            }

            if (!emails.Add(normalizedEmail))
            {
                throw new ArgumentException(
                    $"The email address assigned to recipient {i + 1} is already assigned to another signer.",
                    nameof(recipients));
            }
        }
    }

    private static bool TryNormalizeEmail(
        string? email,
        out string normalizedEmail)
    {
        normalizedEmail = string.Empty;

        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        var candidate = email.Trim();

        if (candidate.Length > 320 ||
            candidate.Any(char.IsWhiteSpace) ||
            ContainsDisallowedControlCharacters(candidate))
        {
            return false;
        }

        if (!System.Net.Mail.MailAddress.TryCreate(
                candidate,
                out var parsedAddress))
        {
            return false;
        }

        // Reject display-name formats such as:
        // John Smith <john@example.com>
        // The application requires a plain email address.
        if (!string.Equals(
                parsedAddress.Address,
                candidate,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        normalizedEmail = candidate;

        return true;
    }

    // ============================================================
    // 12. LEGACY FINANCIAL DOCUMENT REQUEST FIELD PLACEMENT
    // ============================================================

    private static bool IsFinancialDocumentRequestTemplate(
        string fileName)
    {
        return string.Equals(
            Path.GetFileName(fileName),
            "Financial_Document_Request.pdf",
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task AddFinancialRequestFormFieldsAsync(
        string baseUrl,
        string agreementId,
        List<AdobeSignAnchorField> anchorFields,
        List<AdobeSignRecipient> recipients,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var participantSetIds =
            await GetParticipantSetIdsByEmailAsync(
                baseUrl,
                agreementId,
                recipients,
                accessToken,
                cancellationToken);

        var fields = BuildFinancialRequestFormFields(
            anchorFields,
            recipients,
            participantSetIds);

        if (fields.Length == 0)
        {
            throw new InvalidOperationException(
                "No Adobe form fields were generated for the Financial Document Request template.");
        }

        var etag =
            await GetAgreementFormFieldsEtagAsync(
                baseUrl,
                agreementId,
                accessToken,
                cancellationToken);

        var payload = JsonSerializer.Serialize(
            new { fields },
            JsonOptions);

        var url =
            $"{baseUrl}/agreements/{Uri.EscapeDataString(agreementId)}/formFields";

        using var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Put,
                    url);

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                request.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/json"));

                request.Headers.TryAddWithoutValidation(
                    "If-Match",
                    etag);

                request.Content = new StringContent(
                    payload,
                    Encoding.UTF8,
                    "application/json");

                return Task.FromResult(request);
            },
            cancellationToken);

        var responseBody =
            await ReadResponseBodyAsync(
                response,
                cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateAdobeException(
                "place the signer-specific fields on the Financial Document Request PDF",
                response.StatusCode,
                responseBody);
        }

        _logger.LogInformation(
            "Placed {FieldCount} Adobe Sign form fields on legacy agreement {AgreementId}.",
            fields.Length,
            agreementId);
    }

    // ============================================================
    // 13. GET ADOBE PARTICIPANT SET IDS
    // ============================================================

    private async Task<Dictionary<string, string>>
        GetParticipantSetIdsByEmailAsync(
            string baseUrl,
            string agreementId,
            List<AdobeSignRecipient> recipients,
            string accessToken,
            CancellationToken cancellationToken)
    {
        var url =
            $"{baseUrl}/agreements/{Uri.EscapeDataString(agreementId)}/members";

        using var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    url);

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                request.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/json"));

                return Task.FromResult(request);
            },
            cancellationToken);

        var responseBody =
            await ReadResponseBodyAsync(
                response,
                cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateAdobeException(
                "retrieve the Adobe agreement participant sets",
                response.StatusCode,
                responseBody);
        }

        using var document =
            JsonDocument.Parse(
                responseBody,
                JsonDocumentOptions);

        var root =
            document.RootElement;

        if (!root.TryGetProperty(
                "participantSets",
                out var participantSetsElement) ||
            participantSetsElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                "Adobe returned agreement members without a valid participantSets array.");
        }

        var participantSetIdsByEmail =
            new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

        foreach (var participantSet in
                 participantSetsElement.EnumerateArray())
        {
            var participantSetId =
                GetJsonString(participantSet, "id");

            if (!IsValidOpaqueId(participantSetId, 128))
            {
                continue;
            }

            if (!participantSet.TryGetProperty(
                    "memberInfos",
                    out var membersElement) ||
                membersElement.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var member in membersElement.EnumerateArray())
            {
                var email =
                    GetJsonString(member, "email");

                if (!TryNormalizeEmail(email, out var normalizedEmail))
                {
                    continue;
                }

                participantSetIdsByEmail[normalizedEmail] =
                    participantSetId!.Trim();
            }
        }

        for (var i = 0; i < recipients.Count; i++)
        {
            var email =
                recipients[i].Email.Trim();

            if (!participantSetIdsByEmail.TryGetValue(
                    email,
                    out var participantSetId) ||
                string.IsNullOrWhiteSpace(participantSetId))
            {
                throw new InvalidOperationException(
                    $"Adobe did not return a participant-set ID for signer {i + 1}. The form fields cannot safely be assigned.");
            }

            _logger.LogDebug(
                "Resolved Adobe participant set for signer {SignerNumber}.",
                i + 1);
        }

        return participantSetIdsByEmail;
    }

    // ============================================================
    // 14. GET FORM-FIELD ETAG
    // ============================================================

    private async Task<string> GetAgreementFormFieldsEtagAsync(
        string baseUrl,
        string agreementId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var url =
            $"{baseUrl}/agreements/{Uri.EscapeDataString(agreementId)}/formFields";

        using var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    url);

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                request.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/json"));

                return Task.FromResult(request);
            },
            cancellationToken);

        var responseBody =
            await ReadResponseBodyAsync(
                response,
                cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateAdobeException(
                "retrieve the agreement form-fields ETag",
                response.StatusCode,
                responseBody);
        }

        var etag =
            GetResponseEtag(response);

        if (string.IsNullOrWhiteSpace(etag))
        {
            throw new InvalidOperationException(
                "Adobe did not return an ETag for the agreement form fields. The form-field update cannot safely continue.");
        }

        return etag;
    }

    private static string? GetResponseEtag(
        HttpResponseMessage response)
    {
        var etag =
            response.Headers.ETag?.ToString();

        if (string.IsNullOrWhiteSpace(etag) &&
            response.Headers.TryGetValues(
                "ETag",
                out var etagValues))
        {
            etag =
                etagValues.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(etag) ||
            etag.Length > 512 ||
            ContainsDisallowedControlCharacters(etag))
        {
            return null;
        }

        return etag;
    }

    // ============================================================
    // 15. BUILD LEGACY FINANCIAL REQUEST FORM FIELDS
    // ============================================================

    private object[] BuildFinancialRequestFormFields(
        List<AdobeSignAnchorField> anchorFields,
        List<AdobeSignRecipient> recipients,
        Dictionary<string, string> participantSetIdsByEmail)
    {
        ArgumentNullException.ThrowIfNull(anchorFields);
        ArgumentNullException.ThrowIfNull(recipients);
        ArgumentNullException.ThrowIfNull(participantSetIdsByEmail);

        var recipientCount =
            recipients.Count;

        if (recipientCount < 1 || recipientCount > 2)
        {
            throw new InvalidOperationException(
                "The Financial_Document_Request.pdf coordinate layout supports one or two recipients only.");
        }

        var supportedTypes = new[]
        {
            "SIGNATURE",
            "TEXT",
            "DATE"
        };

        if (anchorFields.Any(field => field == null))
        {
            throw new InvalidOperationException(
                "The Adobe anchor-field list contains an invalid null field.");
        }

        if (anchorFields.Any(field =>
                field.SignerNumber < 1 ||
                field.SignerNumber > recipientCount))
        {
            throw new InvalidOperationException(
                "The anchor-field list contains a field assigned to a signer that is not in the recipient list.");
        }

        var unsupportedFields = anchorFields
            .Where(field =>
                string.IsNullOrWhiteSpace(field.InputType) ||
                !supportedTypes.Contains(
                    field.InputType,
                    StringComparer.OrdinalIgnoreCase))
            .ToList();

        var unsupportedRequiredFields =
            unsupportedFields
                .Where(field => field.Required)
                .ToList();

        if (unsupportedRequiredFields.Count > 0)
        {
            var unsupportedTypes = string.Join(
                ", ",
                unsupportedRequiredFields
                    .Select(field =>
                        string.IsNullOrWhiteSpace(field.InputType)
                            ? "(empty field type)"
                            : field.InputType)
                    .Distinct(StringComparer.OrdinalIgnoreCase));

            throw new InvalidOperationException(
                $"The Financial_Document_Request.pdf layout does not define positions for required field type(s): {unsupportedTypes}.");
        }

        foreach (var unsupportedField in unsupportedFields)
        {
            _logger.LogWarning(
                "Skipping optional Adobe field type {FieldType} for signer {SignerNumber}.",
                unsupportedField.InputType,
                unsupportedField.SignerNumber);
        }

        var supportedAnchorFields =
            anchorFields
                .Where(field => !unsupportedFields.Contains(field))
                .ToList();

        for (var signerNumber = 1;
             signerNumber <= recipientCount;
             signerNumber++)
        {
            foreach (var requiredType in supportedTypes)
            {
                var matchCount =
                    supportedAnchorFields.Count(field =>
                        field.SignerNumber == signerNumber &&
                        string.Equals(
                            field.InputType,
                            requiredType,
                            StringComparison.OrdinalIgnoreCase));

                if (matchCount != 1)
                {
                    throw new InvalidOperationException(
                        $"Signer {signerNumber} must have exactly one {requiredType} field configured. Found: {matchCount}.");
                }
            }
        }

        var result =
            new List<object>();

        foreach (var anchor in
                 supportedAnchorFields.OrderBy(
                     field => field.SignerNumber))
        {
            var recipient =
                recipients[anchor.SignerNumber - 1];

            var recipientEmail =
                recipient.Email.Trim();

            if (!participantSetIdsByEmail.TryGetValue(
                    recipientEmail,
                    out var participantSetId) ||
                string.IsNullOrWhiteSpace(participantSetId))
            {
                throw new InvalidOperationException(
                    $"No Adobe participant-set ID was resolved for signer {anchor.SignerNumber}.");
            }

            var placement =
                GetFinancialRequestFieldPlacement(
                    anchor.SignerNumber,
                    anchor.InputType,
                    anchor.Width,
                    anchor.Height);

            var fieldName =
                $"signer_{anchor.SignerNumber}_{anchor.InputType.ToLowerInvariant()}";

            var locations = new[]
            {
                new
                {
                    pageNumber = 1,
                    top = placement.Top,
                    left = placement.Left,
                    width = placement.Width,
                    height = placement.Height
                }
            };

            object adobeField;

            if (string.Equals(
                    anchor.InputType,
                    "SIGNATURE",
                    StringComparison.OrdinalIgnoreCase))
            {
                adobeField = new
                {
                    name = fieldName,
                    inputType = "SIGNATURE",
                    contentType = "SIGNATURE",
                    required = anchor.Required,
                    assignee = participantSetId,
                    recipientIndex = anchor.SignerNumber,
                    visible = true,
                    locations
                };
            }
            else if (string.Equals(
                         anchor.InputType,
                         "TEXT",
                         StringComparison.OrdinalIgnoreCase))
            {
                adobeField = new
                {
                    name = fieldName,
                    inputType = "TEXT_FIELD",
                    contentType = "SIGNER_NAME",
                    readOnly = true,
                    required = anchor.Required,
                    assignee = participantSetId,
                    recipientIndex = anchor.SignerNumber,
                    visible = true,
                    locations
                };
            }
            else
            {
                adobeField = new
                {
                    name = fieldName,
                    inputType = "TEXT_FIELD",
                    contentType = "SIGNATURE_DATE",
                    displayFormatType = "DATE",
                    format = "DATE_MM_DD_YYYY",
                    readOnly = true,
                    required = anchor.Required,
                    assignee = participantSetId,
                    recipientIndex = anchor.SignerNumber,
                    visible = true,
                    locations
                };
            }

            result.Add(adobeField);
        }

        return result.ToArray();
    }

    private static (
        double Left,
        double Top,
        double Width,
        double Height)
        GetFinancialRequestFieldPlacement(
            int signerNumber,
            string inputType,
            int configuredWidth,
            int configuredHeight)
    {
        var columnLeft = signerNumber switch
        {
            1 => 56.69d,
            2 => 316.91d,
            _ => throw new InvalidOperationException(
                "Only signer 1 and signer 2 have positions in this PDF template.")
        };

        var normalizedType =
            inputType.Trim().ToUpperInvariant();

        var (lineY, defaultWidth, defaultHeight) =
            normalizedType switch
            {
                "SIGNATURE" => (675.52d, 140d, 24d),
                "TEXT" => (713.52d, 120d, 20d),
                "DATE" => (751.52d, 120d, 20d),
                _ => throw new InvalidOperationException(
                    "No placement coordinates are configured for this field type.")
            };

        var width =
            configuredWidth > 0
                ? configuredWidth
                : defaultWidth;

        var height =
            configuredHeight > 0
                ? configuredHeight
                : defaultHeight;

        const double pageHeightPoints = 841.8898d;
        const double leftInsetPoints = 4d;
        const double lineGapPoints = 4d;

        var fieldTopFromPdfTopPoints =
            lineY - height - lineGapPoints;

        var fieldTopFromPdfBottomPoints =
            pageHeightPoints - fieldTopFromPdfTopPoints;

        var leftAdobePixels =
            (columnLeft + leftInsetPoints) *
            LegacyAdobeUnitsPerPdfPoint;

        var topAdobePixels =
            fieldTopFromPdfBottomPoints *
            LegacyAdobeUnitsPerPdfPoint;

        var widthAdobePixels =
            width * LegacyAdobeUnitsPerPdfPoint;

        var heightAdobePixels =
            height * LegacyAdobeUnitsPerPdfPoint;

        return (
            leftAdobePixels,
            topAdobePixels,
            widthAdobePixels,
            heightAdobePixels);
    }

    // ============================================================
    // 16. BUILD PARTICIPANT SETS
    // ============================================================

    private static object[] BuildParticipantSets(
        List<AdobeSignRecipient> recipients,
        string signingOrderMode)
    {
        var participantSets =
            new List<object>();

        for (var i = 0; i < recipients.Count; i++)
        {
            var recipient =
                recipients[i];

            var participantName =
                $"signer_{i + 1}";

            var order =
                string.Equals(
                    signingOrderMode,
                    "Parallel",
                    StringComparison.OrdinalIgnoreCase)
                    ? 1
                    : i + 1;

            participantSets.Add(new
            {
                memberInfos = new[]
                {
                    new
                    {
                        email = recipient.Email.Trim(),
                        name = recipient.Name.Trim()
                    }
                },
                order,
                role = "SIGNER",
                name = participantName
            });
        }

        return participantSets.ToArray();
    }

    // ============================================================
    // 17. UPLOAD TRANSIENT DOCUMENT
    // ============================================================

    private async Task<string> UploadTransientDocumentAsync(
        string baseUrl,
        byte[] pdfBytes,
        string fileName,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var response = await SendOnceAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{baseUrl}/transientDocuments");

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                var multipart =
                    new MultipartFormDataContent();

                var fileContent =
                    new ByteArrayContent(pdfBytes);

                fileContent.Headers.ContentType =
                    new MediaTypeHeaderValue("application/pdf");

                multipart.Add(
                    fileContent,
                    "File",
                    fileName);

                multipart.Add(
                    new StringContent(fileName),
                    "File-Name");

                multipart.Add(
                    new StringContent("application/pdf"),
                    "Mime-Type");

                request.Content = multipart;

                return Task.FromResult(request);
            },
            cancellationToken);

        var responseBody =
            await ReadResponseBodyAsync(
                response,
                cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateAdobeException(
                "upload the PDF to Adobe Sign",
                response.StatusCode,
                responseBody);
        }

        using var document =
            JsonDocument.Parse(
                responseBody,
                JsonDocumentOptions);

        var transientDocumentId =
            GetJsonString(
                document.RootElement,
                "transientDocumentId");

        if (!IsValidOpaqueId(
                transientDocumentId,
                MaxTransientDocumentIdLength))
        {
            throw new InvalidOperationException(
                "Adobe Sign did not return a valid transient document ID.");
        }

        return transientDocumentId!.Trim();
    }

    // ============================================================
    // 18. WAIT FOR AGREEMENT PROCESSING
    // ============================================================

    private async Task<string> WaitForAgreementReadyAsync(
        string baseUrl,
        string agreementId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        string? latestStatus = null;

        for (var attempt = 1;
             attempt <= MaxAgreementReadyAttempts;
             attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // baseUrl is already normalized. Do not pass it through
            // NormalizeApiAccessPoint a second time.
            latestStatus = await GetAgreementStatusAtBaseUrlAsync(
                baseUrl,
                agreementId,
                accessToken,
                cancellationToken);

            if (string.Equals(
                    latestStatus,
                    "AUTHORING",
                    StringComparison.OrdinalIgnoreCase))
            {
                return latestStatus;
            }

            if (IsTerminalFailureStatus(latestStatus))
            {
                throw new InvalidOperationException(
                    $"The Adobe agreement entered an unexpected state: {latestStatus}.");
            }

            _logger.LogInformation(
                "Adobe agreement {AgreementId} is still processing. Status: {Status}. Attempt: {Attempt}/{MaxAttempts}.",
                agreementId,
                latestStatus,
                attempt,
                MaxAgreementReadyAttempts);

            if (attempt < MaxAgreementReadyAttempts)
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(2),
                    cancellationToken);
            }
        }

        throw new InvalidOperationException(
            $"The Adobe agreement did not reach AUTHORING state within the expected time. Last status: {latestStatus ?? "Unknown"}.");
    }

    // ============================================================
    // 19. GET AGREEMENT STATUS
    // ============================================================

    public async Task<string> GetAgreementStatusAsync(
        string agreementId,
        string accessToken,
        string apiAccessPoint,
        CancellationToken cancellationToken = default)
    {
        agreementId =
            NormalizeAgreementId(agreementId);

        accessToken =
            ValidateAccessToken(accessToken);

        var baseUrl =
            NormalizeApiAccessPoint(apiAccessPoint);

        return await GetAgreementStatusAtBaseUrlAsync(
            baseUrl,
            agreementId,
            accessToken,
            cancellationToken);
    }

    private async Task<string> GetAgreementStatusAtBaseUrlAsync(
        string baseUrl,
        string agreementId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var url =
            $"{baseUrl}/agreements/{Uri.EscapeDataString(agreementId)}";

        using var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    url);

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                request.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/json"));

                return Task.FromResult(request);
            },
            cancellationToken);

        var responseBody =
            await ReadResponseBodyAsync(
                response,
                cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateAdobeException(
                "retrieve the Adobe agreement status",
                response.StatusCode,
                responseBody);
        }

        using var document =
            JsonDocument.Parse(
                responseBody,
                JsonDocumentOptions);

        var status =
            GetJsonString(
                document.RootElement,
                "status");

        if (string.IsNullOrWhiteSpace(status))
        {
            throw new InvalidOperationException(
                "Adobe Sign did not return an agreement status.");
        }

        return NormalizeAdobeStatus(status);
    }

    // ============================================================
    // 20. GET LIVE RECIPIENT STATUSES
    // ============================================================

    public async Task<List<AdobeSignRecipientStatus>>
        GetAgreementRecipientStatusesAsync(
            string agreementId,
            string accessToken,
            string apiAccessPoint,
            CancellationToken cancellationToken = default)
    {
        agreementId =
            NormalizeAgreementId(agreementId);

        accessToken =
            ValidateAccessToken(accessToken);

        var baseUrl =
            NormalizeApiAccessPoint(apiAccessPoint);

        var url =
            $"{baseUrl}/agreements/{Uri.EscapeDataString(agreementId)}/members";

        using var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    url);

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                request.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/json"));

                return Task.FromResult(request);
            },
            cancellationToken);

        var responseBody =
            await ReadResponseBodyAsync(
                response,
                cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateAdobeException(
                "retrieve the Adobe agreement recipient statuses",
                response.StatusCode,
                responseBody);
        }

        using var document =
            JsonDocument.Parse(
                responseBody,
                JsonDocumentOptions);

        var root =
            document.RootElement;

        if (!root.TryGetProperty(
                "participantSets",
                out var participantSets) ||
            participantSets.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                "Adobe did not return a valid participantSets array.");
        }

        var result =
            new List<AdobeSignRecipientStatus>();

        foreach (var participantSet in
                 participantSets.EnumerateArray())
        {
            var participantSetStatus =
                NormalizeOptionalAdobeStatus(
                    GetJsonString(participantSet, "status"));

            var order = 0;

            if (participantSet.TryGetProperty(
                    "order",
                    out var orderElement) &&
                orderElement.TryGetInt32(out var parsedOrder))
            {
                order = parsedOrder;
            }

            if (!participantSet.TryGetProperty(
                    "memberInfos",
                    out var members) ||
                members.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var member in members.EnumerateArray())
            {
                var email =
                    GetJsonString(member, "email");

                if (!TryNormalizeEmail(
                        email,
                        out var normalizedEmail))
                {
                    continue;
                }

                var memberStatus =
                    NormalizeOptionalAdobeStatus(
                        GetJsonString(member, "status"));

                var effectiveStatus =
                    !string.Equals(
                        participantSetStatus,
                        "UNKNOWN",
                        StringComparison.OrdinalIgnoreCase)
                        ? participantSetStatus
                        : memberStatus;

                var name =
                    GetJsonString(member, "name") ?? string.Empty;

                if (name.Length > 255 ||
                    ContainsDisallowedControlCharacters(name))
                {
                    name = string.Empty;
                }

                result.Add(
                    new AdobeSignRecipientStatus(
                        name.Trim(),
                        normalizedEmail,
                        effectiveStatus,
                        order));
            }
        }

        return result
            .OrderBy(x => x.Order)
            .ThenBy(
                x => x.Email,
                StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ============================================================
    // 21. DOWNLOAD COMPLETED SIGNED PDF
    // ============================================================

    public async Task<byte[]> DownloadSignedDocumentAsync(
        string agreementId,
        string accessToken,
        string apiAccessPoint,
        CancellationToken cancellationToken = default)
    {
        agreementId =
            NormalizeAgreementId(agreementId);

        accessToken =
            ValidateAccessToken(accessToken);

        var baseUrl =
            NormalizeApiAccessPoint(apiAccessPoint);

        var url =
            $"{baseUrl}/agreements/{Uri.EscapeDataString(agreementId)}/combinedDocument";

        _logger.LogInformation(
            "Downloading combined signed PDF for Adobe agreement {AgreementId}.",
            agreementId);

        using var response = await SendWithRetryAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    url);

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                request.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/pdf"));

                return Task.FromResult(request);
            },
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody =
                await ReadResponseBodyAsync(
                    response,
                    cancellationToken);

            throw CreateAdobeException(
                "download the signed Adobe agreement",
                response.StatusCode,
                errorBody);
        }

        var contentLength =
            response.Content.Headers.ContentLength;

        if (contentLength.HasValue &&
            contentLength.Value > MaxPdfSizeBytes)
        {
            throw new InvalidOperationException(
                "The signed PDF returned by Adobe exceeds the maximum allowed size of 100 MB.");
        }

        await using var responseStream =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

        await using var memoryStream =
            new MemoryStream();

        var buffer =
            new byte[81920];

        int bytesRead;

        while ((bytesRead = await responseStream.ReadAsync(
                    buffer.AsMemory(0, buffer.Length),
                    cancellationToken)) > 0)
        {
            if (memoryStream.Length + bytesRead > MaxPdfSizeBytes)
            {
                throw new InvalidOperationException(
                    "The signed PDF returned by Adobe exceeds the maximum allowed size of 100 MB.");
            }

            await memoryStream.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        var pdfBytes =
            memoryStream.ToArray();

        if (!IsPdfContent(pdfBytes))
        {
            throw new InvalidOperationException(
                "Adobe Sign did not return a valid PDF for the requested agreement.");
        }

        _logger.LogInformation(
            "Successfully downloaded signed PDF for agreement {AgreementId}. Size: {FileSize} bytes.",
            agreementId,
            pdfBytes.LongLength);

        return pdfBytes;
    }

    // ============================================================
    // 22. HTTP REQUEST HELPERS
    // ============================================================

    private async Task<HttpResponseMessage>
        SendJsonRequestOnceAsync(
            HttpMethod method,
            string url,
            string json,
            string accessToken,
            CancellationToken cancellationToken)
    {
        return await SendOnceAsync(
            () => CreateJsonRequestAsync(
                method,
                url,
                json,
                accessToken),
            cancellationToken);
    }

    private static Task<HttpRequestMessage>
        CreateJsonRequestAsync(
            HttpMethod method,
            string url,
            string json,
            string accessToken)
    {
        var request =
            new HttpRequestMessage(method, url);

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        request.Content = new StringContent(
            json,
            Encoding.UTF8,
            "application/json");

        return Task.FromResult(request);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        Func<Task<HttpRequestMessage>> requestFactory,
        CancellationToken cancellationToken)
    {
        var client =
            _httpClientFactory.CreateClient(nameof(AdobeSignService));

        using var request =
            await requestFactory();

        return await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<Task<HttpRequestMessage>> requestFactory,
        CancellationToken cancellationToken)
    {
        var client =
            _httpClientFactory.CreateClient(nameof(AdobeSignService));

        for (var attempt = 1;
             attempt <= MaxHttpRetries;
             attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var request =
                await requestFactory();

            HttpResponseMessage response;

            try
            {
                response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            catch (HttpRequestException)
                when (attempt < MaxHttpRetries)
            {
                await Task.Delay(
                    GetRetryDelay(attempt),
                    cancellationToken);

                continue;
            }

            var shouldRetry =
                response.StatusCode == HttpStatusCode.TooManyRequests ||
                (int)response.StatusCode >= 500;

            if (!shouldRetry || attempt == MaxHttpRetries)
            {
                return response;
            }

            var retryDelay =
                GetRetryDelay(
                    attempt,
                    response.Headers.RetryAfter);

            _logger.LogWarning(
                "Adobe Sign returned HTTP {StatusCode}. Retrying in {RetryDelay} seconds. Attempt {Attempt}/{MaxAttempts}.",
                (int)response.StatusCode,
                retryDelay.TotalSeconds,
                attempt,
                MaxHttpRetries);

            response.Dispose();

            await Task.Delay(
                retryDelay,
                cancellationToken);
        }

        throw new InvalidOperationException(
            "Adobe Sign request could not be completed after the permitted retry attempts.");
    }

    private static TimeSpan GetRetryDelay(
        int attempt,
        RetryConditionHeaderValue? retryAfter = null)
    {
        if (retryAfter?.Delta != null)
        {
            return ClampRetryDelay(
                retryAfter.Delta.Value);
        }

        if (retryAfter?.Date != null)
        {
            var delay =
                retryAfter.Date.Value - DateTimeOffset.UtcNow;

            return ClampRetryDelay(delay);
        }

        var seconds =
            Math.Min(
                2 * Math.Pow(2, attempt - 1),
                30);

        return TimeSpan.FromSeconds(seconds);
    }

    private static TimeSpan ClampRetryDelay(
        TimeSpan delay)
    {
        if (delay < TimeSpan.FromSeconds(1))
        {
            return TimeSpan.FromSeconds(1);
        }

        if (delay > TimeSpan.FromSeconds(60))
        {
            return TimeSpan.FromSeconds(60);
        }

        return delay;
    }

    // ============================================================
    // 23. BOUNDED RESPONSE READING
    // ============================================================

    private static async Task<string> ReadResponseBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);

        var contentLength =
            response.Content.Headers.ContentLength;

        if (contentLength.HasValue &&
            contentLength.Value > MaxApiResponseBytes)
        {
            throw new InvalidDataException(
                "The Adobe Sign API response exceeded the permitted size.");
        }

        await using var input =
            await response.Content.ReadAsStreamAsync(
                cancellationToken);

        using var output =
            new MemoryStream();

        var buffer =
            new byte[81920];

        int bytesRead;

        while ((bytesRead = await input.ReadAsync(
                    buffer.AsMemory(0, buffer.Length),
                    cancellationToken)) > 0)
        {
            if (output.Length + bytesRead > MaxApiResponseBytes)
            {
                throw new InvalidDataException(
                    "The Adobe Sign API response exceeded the permitted size.");
            }

            await output.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        return Encoding.UTF8.GetString(
            output.ToArray());
    }

    // ============================================================
    // 24. AGREEMENT RESPONSE HELPERS
    // ============================================================

    private static string? ReadAgreementId(
        string responseBody)
    {
        using var document =
            JsonDocument.Parse(
                responseBody,
                JsonDocumentOptions);

        return GetJsonString(
            document.RootElement,
            "id");
    }

    private static string? GetJsonString(
        JsonElement element,
        string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(
                propertyName,
                out var property))
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    // ============================================================
    // 25. URL, TOKEN AND IDENTIFIER VALIDATION
    // ============================================================

    private static string NormalizeApiAccessPoint(
        string apiAccessPoint)
    {
        if (string.IsNullOrWhiteSpace(apiAccessPoint) ||
            apiAccessPoint.Length > 2048 ||
            !Uri.TryCreate(
                apiAccessPoint.Trim(),
                UriKind.Absolute,
                out var uri))
        {
            throw new InvalidOperationException(
                "The Adobe Sign API access point is invalid.");
        }

        if (!string.Equals(
                uri.Scheme,
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The Adobe Sign API access point must use HTTPS.");
        }

        if (!uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !string.Equals(
                uri.AbsolutePath,
                "/",
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The Adobe Sign API access point contains an unsupported URL component.");
        }

        var host =
            uri.IdnHost.ToLowerInvariant();

        var isApprovedAdobeHost =
            host.StartsWith(
                "api.",
                StringComparison.Ordinal) &&
            (
                host.EndsWith(
                    ".adobesign.com",
                    StringComparison.Ordinal) ||
                host.EndsWith(
                    ".echosign.com",
                    StringComparison.Ordinal)
            );

        if (!isApprovedAdobeHost)
        {
            throw new InvalidOperationException(
                "The configured API access point is not an approved Adobe Sign host.");
        }

        return uri.GetLeftPart(UriPartial.Authority)
            .TrimEnd('/') +
            $"/api/rest/{ApiVersion}";
    }

    private static string ValidateAccessToken(
        string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new ArgumentException(
                "An Adobe Sign access token is required.",
                nameof(accessToken));
        }

        var normalizedToken =
            accessToken.Trim();

        if (normalizedToken.Length > MaxAccessTokenLength ||
            normalizedToken.Any(char.IsWhiteSpace) ||
            ContainsDisallowedControlCharacters(normalizedToken))
        {
            throw new ArgumentException(
                "The Adobe Sign access token is invalid.",
                nameof(accessToken));
        }

        return normalizedToken;
    }

    private static string NormalizeAgreementId(
        string agreementId)
    {
        if (!IsValidOpaqueId(
                agreementId,
                MaxAgreementIdLength))
        {
            throw new ArgumentException(
                "The Adobe agreement ID is invalid.",
                nameof(agreementId));
        }

        return agreementId.Trim();
    }

    private static bool IsValidOpaqueId(
        string? value,
        int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var candidate =
            value.Trim();

        if (candidate.Length > maximumLength)
        {
            return false;
        }

        return candidate.All(character =>
            char.IsLetterOrDigit(character) ||
            character == '-' ||
            character == '_' ||
            character == '.');
    }

    // ============================================================
    // 26. SUBJECT, MESSAGE AND FILENAME VALIDATION
    // ============================================================

    private static string ValidateSubject(
        string subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new ArgumentException(
                "An agreement name or email subject is required.",
                nameof(subject));
        }

        var normalized =
            subject.Trim();

        if (normalized.Length > MaxSubjectLength ||
            ContainsDisallowedControlCharacters(normalized))
        {
            throw new ArgumentException(
                "The agreement name or email subject is invalid or too long.",
                nameof(subject));
        }

        return normalized;
    }

    private static string? ValidateMessage(
        string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var normalized =
            message.Trim();

        if (normalized.Length > MaxMessageLength ||
            ContainsDisallowedControlCharacters(
                normalized,
                allowLineBreaks: true))
        {
            throw new ArgumentException(
                "The agreement message is invalid or too long.",
                nameof(message));
        }

        return normalized;
    }

    private static string NormalizeFileName(
        string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Length > 500 ||
            ContainsDisallowedControlCharacters(fileName))
        {
            throw new ArgumentException(
                "The supplied PDF filename is invalid.",
                nameof(fileName));
        }

        var safeName =
            Path.GetFileName(fileName.Replace('\\', '/'))
                .Trim()
                .TrimEnd('.');

        if (string.IsNullOrWhiteSpace(safeName) ||
            safeName == "." ||
            safeName == "..")
        {
            throw new ArgumentException(
                "The supplied PDF filename is invalid.",
                nameof(fileName));
        }

        // Remove characters that are problematic in filenames or
        // multipart form-data filenames across Windows and Linux.
        var safeCharacters = safeName
            .Select(character =>
                char.IsLetterOrDigit(character) ||
                character == ' ' ||
                character == '-' ||
                character == '_' ||
                character == '.' ||
                character == '(' ||
                character == ')' ||
                character == '[' ||
                character == ']'
                    ? character
                    : '_')
            .ToArray();

        safeName =
            new string(safeCharacters).Trim();

        if (string.IsNullOrWhiteSpace(safeName))
        {
            throw new ArgumentException(
                "The supplied PDF filename is invalid.",
                nameof(fileName));
        }

        if (!string.Equals(
                Path.GetExtension(safeName),
                ".pdf",
                StringComparison.OrdinalIgnoreCase))
        {
            safeName =
                Path.ChangeExtension(safeName, ".pdf");
        }

        if (string.IsNullOrWhiteSpace(safeName))
        {
            throw new ArgumentException(
                "The supplied PDF filename is invalid.",
                nameof(fileName));
        }

        if (safeName.Length > MaxFileNameLength)
        {
            const string extension = ".pdf";

            var nameWithoutExtension =
                Path.GetFileNameWithoutExtension(safeName);

            var maximumBaseLength =
                MaxFileNameLength - extension.Length;

            if (nameWithoutExtension.Length > maximumBaseLength)
            {
                nameWithoutExtension =
                    nameWithoutExtension[..maximumBaseLength];
            }

            safeName =
                nameWithoutExtension + extension;
        }

        return safeName;
    }

    private static bool ContainsDisallowedControlCharacters(
        string value,
        bool allowLineBreaks = false)
    {
        foreach (var character in value)
        {
            if (!char.IsControl(character))
            {
                continue;
            }

            if (allowLineBreaks &&
                (
                    character == '\r' ||
                    character == '\n' ||
                    character == '\t'
                ))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    // ============================================================
    // 27. READ AND VALIDATE PDF
    // ============================================================

    private static async Task<byte[]> ReadPdfAsync(
        Stream stream,
        int maximumSize,
        CancellationToken cancellationToken)
    {
        if (!stream.CanRead)
        {
            throw new ArgumentException(
                "The supplied PDF stream is not readable.",
                nameof(stream));
        }

        await using var memoryStream =
            new MemoryStream();

        var buffer =
            new byte[81920];

        int bytesRead;

        while ((bytesRead = await stream.ReadAsync(
                    buffer.AsMemory(0, buffer.Length),
                    cancellationToken)) > 0)
        {
            if (memoryStream.Length + bytesRead > maximumSize)
            {
                throw new InvalidOperationException(
                    $"The PDF exceeds the maximum allowed size of {maximumSize / (1024 * 1024)} MB.");
            }

            await memoryStream.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        var bytes =
            memoryStream.ToArray();

        if (!IsPdfContent(bytes))
        {
            throw new InvalidOperationException(
                "The uploaded document does not contain a valid PDF header.");
        }

        return bytes;
    }

    private static bool IsPdfContent(
        byte[]? bytes)
    {
        if (bytes == null || bytes.Length < 5)
        {
            return false;
        }

        var bytesToInspect =
            Math.Min(bytes.Length, 1028);

        return bytes
            .AsSpan(0, bytesToInspect)
            .IndexOf("%PDF-"u8) >= 0;
    }

    // ============================================================
    // 28. AGREEMENT STATUS HELPERS
    // ============================================================

    private static string NormalizeAdobeStatus(
        string status)
    {
        var normalized =
            status.Trim().ToUpperInvariant();

        if (normalized.Length == 0 ||
            normalized.Length > 50 ||
            normalized.Any(character =>
                !(character >= 'A' && character <= 'Z') &&
                !(character >= '0' && character <= '9') &&
                character != '_'))
        {
            throw new InvalidOperationException(
                "Adobe Sign returned an invalid agreement status.");
        }

        return normalized;
    }

    private static string NormalizeOptionalAdobeStatus(
        string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return "UNKNOWN";
        }

        try
        {
            return NormalizeAdobeStatus(status);
        }
        catch (InvalidOperationException)
        {
            return "UNKNOWN";
        }
    }

    private static bool IsTerminalFailureStatus(
        string? status)
    {
        return status?.Trim().ToUpperInvariant() switch
        {
            "CANCELLED" => true,
            "CANCELED" => true,
            "EXPIRED" => true,
            "ABORTED" => true,
            "REJECTED" => true,
            "DECLINED" => true,
            "FAILED" => true,
            _ => false
        };
    }

    // ============================================================
    // 29. SAFE ADOBE ERROR HANDLING
    // ============================================================

    private static InvalidOperationException CreateAdobeException(
        string operation,
        HttpStatusCode statusCode,
        string responseBody)
    {
        // Deliberately do not include provider response contents.
        // Provider errors can contain document, recipient or account data.
        _ = responseBody;

        return new InvalidOperationException(
            $"Unable to {operation}. Adobe Sign returned HTTP {(int)statusCode} ({statusCode}).");
    }
}

// ================================================================
// ADOBE AGREEMENT CREATED EXCEPTION
// ================================================================

/// <summary>
/// Indicates that Adobe Sign created an agreement, but a subsequent
/// preparation operation failed.
///
/// The caller must persist AgreementId and must not automatically
/// create a second agreement for the same signing operation.
/// </summary>
public sealed class AdobeAgreementCreatedException
    : InvalidOperationException
{
    public string AgreementId { get; }

    public string AdobeStatus { get; }

    public bool WasCancelled =>
        InnerException is OperationCanceledException;

    public AdobeAgreementCreatedException(
        string agreementId,
        string adobeStatus,
        Exception innerException)
        : base(
            "Adobe Sign created the agreement, but the application could not complete its preparation. Do not create another agreement.",
            innerException)
    {
        if (string.IsNullOrWhiteSpace(agreementId) ||
            agreementId.Length > 128)
        {
            throw new ArgumentException(
                "An agreement ID is required.",
                nameof(agreementId));
        }

        AgreementId =
            agreementId;

        AdobeStatus =
            string.IsNullOrWhiteSpace(adobeStatus)
                ? "AUTHORING"
                : adobeStatus;
    }
}

// ================================================================
// LIVE ADOBE RECIPIENT STATUS
// ================================================================

/// <summary>
/// Live recipient status returned by Acrobat Sign's agreement members API.
/// </summary>
public sealed record AdobeSignRecipientStatus(
    string Name,
    string Email,
    string Status,
    int Order);