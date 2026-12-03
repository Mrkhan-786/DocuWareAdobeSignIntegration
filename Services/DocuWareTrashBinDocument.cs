
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace DocuWareAdobeSignIntegration.Services;

public sealed class DocuWareTrashBinDocument
{
    private const int MaxIdLength = 256;
    private const int MaxNameLength = 500;
    private const int MaxDeletedByLength = 255;
    private const int MaxLocationLength = 2048;
    private const int MaxOriginalDocumentIdLength = 256;
    private const int MaxFieldCount = 100;
    private const int MaxFieldNameLength = 128;
    private const int MaxFieldValueLength = 4000;

    private string _id = string.Empty;
    private string _name = string.Empty;
    private string? _deletedBy;
    private string? _location;
    private string? _originalDocumentId;
    private IReadOnlyDictionary<string, string?> _fields =
        new ReadOnlyDictionary<string, string?>(
            new Dictionary<string, string?>());

    public string Id
    {
        get => _id;
        init => _id = ValidateRequiredString(
            value,
            MaxIdLength,
            nameof(Id));
    }

    public string Name
    {
        get => _name;
        init => _name = ValidateRequiredString(
            value,
            MaxNameLength,
            nameof(Name));
    }

    public DateTime? DeletedAtUtc { get; init; }

    public string? DeletedBy
    {
        get => _deletedBy;
        init => _deletedBy = ValidateOptionalString(
            value,
            MaxDeletedByLength,
            nameof(DeletedBy));
    }

    public string? Location
    {
        get => _location;
        init => _location = ValidateOptionalString(
            value,
            MaxLocationLength,
            nameof(Location));
    }

    public string? OriginalDocumentId
    {
        get => _originalDocumentId;
        init => _originalDocumentId = ValidateOptionalString(
            value,
            MaxOriginalDocumentIdLength,
            nameof(OriginalDocumentId));
    }

    public int? RemainingDays
    {
        get;
        init
        {
            if (value is < 0 or > 36500)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(RemainingDays),
                    "Remaining days must be between 0 and 36500.");
            }

            field = value;
        }
    }

    public IReadOnlyDictionary<string, string?> Fields
    {
        get => _fields;
        init => _fields = ValidateAndCopyFields(value);
    }

    // ======================================================
    // REQUIRED STRING VALIDATION
    // ======================================================

    private static string ValidateRequiredString(
        string? value,
        int maximumLength,
        string propertyName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(
                $"{propertyName} is required.",
                propertyName);
        }

        var normalized = value.Trim();

        if (normalized.Length > maximumLength ||
            normalized.Any(char.IsControl))
        {
            throw new ArgumentException(
                $"{propertyName} contains invalid or excessive data.",
                propertyName);
        }

        return normalized;
    }

    // ======================================================
    // OPTIONAL STRING VALIDATION
    // ======================================================

    private static string? ValidateOptionalString(
        string? value,
        int maximumLength,
        string propertyName)
    {
        if (value == null)
        {
            return null;
        }

        var normalized = value.Trim();

        if (normalized.Length == 0)
        {
            return null;
        }

        if (normalized.Length > maximumLength ||
            normalized.Any(char.IsControl))
        {
            throw new ArgumentException(
                $"{propertyName} contains invalid or excessive data.",
                propertyName);
        }

        return normalized;
    }

    // ======================================================
    // FIELD COLLECTION VALIDATION
    // ======================================================

    private static IReadOnlyDictionary<string, string?> ValidateAndCopyFields(
        IReadOnlyDictionary<string, string?>? fields)
    {
        if (fields == null || fields.Count == 0)
        {
            return new ReadOnlyDictionary<string, string?>(
                new Dictionary<string, string?>(
                    StringComparer.OrdinalIgnoreCase));
        }

        if (fields.Count > MaxFieldCount)
        {
            throw new ArgumentException(
                "The document contains too many metadata fields.",
                nameof(fields));
        }

        var validatedFields =
            new Dictionary<string, string?>(
                StringComparer.OrdinalIgnoreCase);

        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field.Key))
            {
                throw new ArgumentException(
                    "Metadata field names cannot be empty.",
                    nameof(fields));
            }

            var fieldName = field.Key.Trim();

            if (fieldName.Length > MaxFieldNameLength ||
                fieldName.Any(char.IsControl))
            {
                throw new ArgumentException(
                    "A metadata field name is invalid or too long.",
                    nameof(fields));
            }

            string? fieldValue = field.Value;

            if (fieldValue != null)
            {
                if (fieldValue.Length > MaxFieldValueLength ||
                    fieldValue.Any(char.IsControl))
                {
                    throw new ArgumentException(
                        "A metadata field value is invalid or too long.",
                        nameof(fields));
                }
            }

            if (!validatedFields.TryAdd(
                fieldName,
                fieldValue))
            {
                throw new ArgumentException(
                    "Duplicate metadata field names are not permitted.",
                    nameof(fields));
            }
        }

        return new ReadOnlyDictionary<string, string?>(
            validatedFields);
    }
}
