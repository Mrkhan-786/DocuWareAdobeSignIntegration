
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace DocuWareAdobeSignIntegration.Services;

public sealed class DocumentLayoutService
{
    private const long MaximumPdfSizeBytes = 25L * 1024L * 1024L;

    private const int MaximumPages = 500;
    private const int MaximumFields = 500;
    private const int MaximumSigners = 10;

    private const int MaximumUserIdLength = 450;
    private const int MaximumTemplateNameLength = 255;
    private const int MaximumFieldNameLength = 100;

    private const double MaximumPageDimension = 100000;
    private const double CoordinateTolerance = 0.000001;

    private static readonly HashSet<string> SupportedFieldTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Signature",
            "Initials",
            "Name",
            "Date",
            "Text",
            "Checkbox"
        };

    private static readonly HashSet<int> SupportedRotations =
    [
        0,
        90,
        180,
        270
    ];

    private static readonly HashSet<string> AdministratorRoles =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Admin",
            "Administrator"
        };

    private readonly ApplicationDbContext _context;
    private readonly IWebHostEnvironment _environment;

    public DocumentLayoutService(
        ApplicationDbContext context,
        IWebHostEnvironment environment)
    {
        _context = context
            ?? throw new ArgumentNullException(nameof(context));

        _environment = environment
            ?? throw new ArgumentNullException(nameof(environment));
    }

    private string TemplateStoragePath =>
        Path.Combine(
            _environment.ContentRootPath,
            "App_Data",
            "DocumentTemplates");

    // ==================================================
    // GET ALL LAYOUTS
    //
    // Layouts are shared between authenticated users.
    // Only active layouts are returned for normal use.
    // ==================================================

    public async Task<List<DocumentLayout>> GetLayoutsAsync(
        CancellationToken cancellationToken = default)
    {
        return await _context.DocumentLayouts
            .AsNoTracking()
            .Where(layout => layout.IsActive)
            .OrderByDescending(layout => layout.UpdatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    // ==================================================
    // GET LAYOUT BY ID
    //
    // Shared read access.
    // ==================================================

    public async Task<DocumentLayout?> GetLayoutAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        return await _context.DocumentLayouts
            .AsNoTracking()
            .AsSplitQuery()
            .Include(layout => layout.Pages)
            .Include(layout => layout.Fields)
            .FirstOrDefaultAsync(
                layout => layout.Id == id && layout.IsActive,
                cancellationToken);
    }

    // ==================================================
    // GET LAYOUT BY TEMPLATE FILENAME
    //
    // Shared read access.
    // ==================================================

    public async Task<DocumentLayout?> GetLayoutByTemplateNameAsync(
        string fileName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Length > MaximumTemplateNameLength ||
            fileName.Any(char.IsControl))
        {
            return null;
        }

        var safeFileName = Path.GetFileName(
            fileName.Replace('\\', '/'));

        if (string.IsNullOrWhiteSpace(safeFileName))
        {
            return null;
        }

        var templateKey = CreateTemplateKey(safeFileName);

        return await _context.DocumentLayouts
            .AsNoTracking()
            .AsSplitQuery()
            .Include(layout => layout.Pages)
            .Include(layout => layout.Fields)
            .FirstOrDefaultAsync(
                layout => layout.TemplateKey == templateKey &&
                          layout.IsActive,
                cancellationToken);
    }

    // ==================================================
    // CREATE LAYOUT FROM UPLOADED PDF
    //
    // Any authenticated user can create a shared layout.
    // CreatedByUserId is recorded for future edit checks.
    // ==================================================

    public async Task<DocumentLayout> CreateLayoutAsync(
        IFormFile pdfFile,
        string createdByUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdfFile);

        var validatedUserId = ValidateUserId(createdByUserId);

        if (pdfFile.Length <= 0)
        {
            throw new InvalidOperationException(
                "Please select a PDF file.");
        }

        if (pdfFile.Length > MaximumPdfSizeBytes)
        {
            throw new InvalidOperationException(
                "The PDF file cannot exceed 25 MB.");
        }

        var templateName = ValidateTemplateFileName(
            pdfFile.FileName);

        if (!string.Equals(
            Path.GetExtension(templateName),
            ".pdf",
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Only PDF files can be used as document templates.");
        }

        var templateKey = CreateTemplateKey(templateName);

        var existingLayout = await _context.DocumentLayouts
            .AnyAsync(
                layout => layout.TemplateKey == templateKey,
                cancellationToken);

        if (existingLayout)
        {
            throw new InvalidOperationException(
                "A layout already exists for this template filename.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        EnsureTemplateStorageDirectory();

        var layout = new DocumentLayout
        {
            Id = Guid.NewGuid(),
            TemplateName = templateName,
            TemplateKey = templateKey,
            Version = 1,
            IsActive = true,
            CreatedByUserId = validatedUserId,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        var pdfPath = GetPdfPath(layout.Id);

        try
        {
            await using (var input = pdfFile.OpenReadStream())
            await using (var output = new FileStream(
                pdfPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await CopyPdfWithLimitAsync(
                    input,
                    output,
                    cancellationToken);
            }

            ValidatePdfFile(pdfPath);

            _context.DocumentLayouts.Add(layout);

            await _context.SaveChangesAsync(cancellationToken);

            return layout;
        }
        catch
        {
            TryDeleteFile(pdfPath);
            throw;
        }
    }

    // ==================================================
    // GET STORED PDF PATH
    //
    // Shared read access.
    // ==================================================

    public async Task<string?> GetPdfPathAsync(
        Guid layoutId,
        CancellationToken cancellationToken = default)
    {
        if (layoutId == Guid.Empty)
        {
            return null;
        }

        var exists = await _context.DocumentLayouts
            .AnyAsync(
                layout => layout.Id == layoutId &&
                          layout.IsActive,
                cancellationToken);

        if (!exists)
        {
            return null;
        }

        var path = GetPdfPath(layoutId);

        if (!File.Exists(path))
        {
            return null;
        }

        var attributes = File.GetAttributes(path);

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                "The stored document path is invalid.");
        }

        return path;
    }

    // ==================================================
    // INTERNAL PDF PATH
    // ==================================================

    private string GetPdfPath(Guid layoutId)
    {
        if (layoutId == Guid.Empty)
        {
            throw new ArgumentException(
                "The document layout ID is invalid.",
                nameof(layoutId));
        }

        var root = Path.GetFullPath(TemplateStoragePath);

        var path = Path.GetFullPath(
            Path.Combine(root, $"{layoutId:N}.pdf"));

        var expectedPrefix = root.EndsWith(
            Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!path.StartsWith(
            expectedPrefix,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The document storage path is invalid.");
        }

        return path;
    }

    // ==================================================
    // SAVE PAGE DIMENSIONS AND FIELD POSITIONS
    //
    // All authenticated users can view layouts.
    // Only the creator or an administrator can edit them.
    //
    // IMPORTANT: The authenticated ClaimsPrincipal is
    // required so ownership cannot be supplied by a browser.
    // ==================================================

    public async Task SaveLayoutAsync(
        Guid layoutId,
        IReadOnlyCollection<DocumentLayoutPageInput> pages,
        IReadOnlyCollection<DocumentLayoutFieldInput> fields,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        if (layoutId == Guid.Empty)
        {
            throw new InvalidOperationException(
                "The document layout ID is invalid.");
        }

        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(principal);

        var userId = GetAuthenticatedUserId(principal);

        var isAdministrator = AdministratorRoles.Any(
            role => principal.IsInRole(role));

        if (pages.Count == 0)
        {
            throw new InvalidOperationException(
                "The PDF page information is missing.");
        }

        if (pages.Count > MaximumPages)
        {
            throw new InvalidOperationException(
                $"A maximum of {MaximumPages} PDF pages is supported.");
        }

        if (fields.Count > MaximumFields)
        {
            throw new InvalidOperationException(
                $"A maximum of {MaximumFields} PDF fields is supported.");
        }

        // Materialise submitted collections before processing.
        var submittedPages = pages.ToList();
        var submittedFields = fields.ToList();

        // --------------------------------------------------
        // 1. LOAD LAYOUT AND CHECK OWNERSHIP
        // --------------------------------------------------

        var layout = await _context.DocumentLayouts
            .FirstOrDefaultAsync(
                item => item.Id == layoutId,
                cancellationToken);

        if (layout == null)
        {
            throw new InvalidOperationException(
                "The requested document layout could not be found.");
        }

        var isOwner = string.Equals(
            layout.CreatedByUserId,
            userId,
            StringComparison.Ordinal);

        if (!isOwner && !isAdministrator)
        {
            throw new UnauthorizedAccessException(
                "You do not have permission to edit this document layout.");
        }

        // --------------------------------------------------
        // 2. VALIDATE PAGE INFORMATION
        // --------------------------------------------------

        var pageNumbers = new HashSet<int>();

        foreach (var page in submittedPages)
        {
            if (page == null ||
                page.PageNumber < 1 ||
                page.PageNumber > MaximumPages ||
                !double.IsFinite(page.PageWidth) ||
                !double.IsFinite(page.PageHeight) ||
                page.PageWidth <= 0 ||
                page.PageHeight <= 0 ||
                page.PageWidth > MaximumPageDimension ||
                page.PageHeight > MaximumPageDimension)
            {
                throw new InvalidOperationException(
                    "The submitted PDF page information is invalid.");
            }

            if (!pageNumbers.Add(page.PageNumber))
            {
                throw new InvalidOperationException(
                    "Duplicate PDF page numbers were supplied.");
            }

            if (!SupportedRotations.Contains(page.Rotation))
            {
                throw new InvalidOperationException(
                    "The submitted PDF page rotation is invalid.");
            }

            if (!string.IsNullOrWhiteSpace(page.MeasurementUnit) &&
                !string.Equals(
                    page.MeasurementUnit.Trim(),
                    "Points",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "PDF page dimensions must use points.");
            }

            var mediaBox = ResolvePageBox(
                page.MediaBoxLeft,
                page.MediaBoxBottom,
                page.MediaBoxRight,
                page.MediaBoxTop,
                page.PageWidth,
                page.PageHeight,
                null,
                "MediaBox");

            var cropBox = ResolvePageBox(
                page.CropBoxLeft,
                page.CropBoxBottom,
                page.CropBoxRight,
                page.CropBoxTop,
                page.PageWidth,
                page.PageHeight,
                mediaBox,
                "CropBox");

            ValidateCropBoxWithinMediaBox(
                cropBox,
                mediaBox);
        }

        // Require sequential page numbers: 1, 2, 3, and so on.
        var orderedPageNumbers = pageNumbers
            .OrderBy(number => number)
            .ToList();

        for (var index = 0; index < orderedPageNumbers.Count; index++)
        {
            if (orderedPageNumbers[index] != index + 1)
            {
                throw new InvalidOperationException(
                    "The PDF page information is incomplete or invalid.");
            }
        }

        // --------------------------------------------------
        // 3. VALIDATE FIELDS
        // --------------------------------------------------

        var fieldNames = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var field in submittedFields)
        {
            if (field == null ||
                string.IsNullOrWhiteSpace(field.FieldName))
            {
                throw new InvalidOperationException(
                    "Every PDF field must have a name.");
            }

            field.FieldName = field.FieldName.Trim();

            if (field.FieldName.Length > MaximumFieldNameLength ||
                field.FieldName.Any(char.IsControl))
            {
                throw new InvalidOperationException(
                    "A PDF field name is invalid.");
            }

            if (!fieldNames.Add(field.FieldName))
            {
                throw new InvalidOperationException(
                    "Duplicate PDF field names are not allowed.");
            }

            if (string.IsNullOrWhiteSpace(field.FieldType) ||
                !SupportedFieldTypes.Contains(field.FieldType.Trim()))
            {
                throw new InvalidOperationException(
                    "A submitted PDF field type is not supported.");
            }

            if (field.SignerNumber < 1 ||
                field.SignerNumber > MaximumSigners)
            {
                throw new InvalidOperationException(
                    "A submitted signer assignment is invalid.");
            }

            if (!pageNumbers.Contains(field.PageNumber))
            {
                throw new InvalidOperationException(
                    "A submitted field references an invalid page.");
            }

            if (!IsValidCoordinate(field.X) ||
                !IsValidCoordinate(field.Y) ||
                !IsValidCoordinate(field.Width) ||
                !IsValidCoordinate(field.Height) ||
                field.Width <= 0 ||
                field.Height <= 0 ||
                field.X + field.Width > 1 + CoordinateTolerance ||
                field.Y + field.Height > 1 + CoordinateTolerance)
            {
                throw new InvalidOperationException(
                    "A submitted field position or size is invalid.");
            }

            field.FieldType = SupportedFieldTypes.First(
                supported => string.Equals(
                    supported,
                    field.FieldType.Trim(),
                    StringComparison.OrdinalIgnoreCase));
        }

        // --------------------------------------------------
        // 4. PREPARE PAGE RECORDS
        // --------------------------------------------------

        var now = DateTime.UtcNow;

        var newPageEntities = submittedPages
            .OrderBy(page => page.PageNumber)
            .Select(page =>
            {
                var mediaBox = ResolvePageBox(
                    page.MediaBoxLeft,
                    page.MediaBoxBottom,
                    page.MediaBoxRight,
                    page.MediaBoxTop,
                    page.PageWidth,
                    page.PageHeight,
                    null,
                    "MediaBox");

                var cropBox = ResolvePageBox(
                    page.CropBoxLeft,
                    page.CropBoxBottom,
                    page.CropBoxRight,
                    page.CropBoxTop,
                    page.PageWidth,
                    page.PageHeight,
                    mediaBox,
                    "CropBox");

                return new DocumentLayoutPage
                {
                    Id = Guid.NewGuid(),
                    DocumentLayoutId = layout.Id,
                    PageNumber = page.PageNumber,
                    PageWidth = page.PageWidth,
                    PageHeight = page.PageHeight,
                    MeasurementUnit = "Points",
                    Rotation = page.Rotation,

                    MediaBoxLeft = mediaBox.Left,
                    MediaBoxBottom = mediaBox.Bottom,
                    MediaBoxRight = mediaBox.Right,
                    MediaBoxTop = mediaBox.Top,

                    CropBoxLeft = cropBox.Left,
                    CropBoxBottom = cropBox.Bottom,
                    CropBoxRight = cropBox.Right,
                    CropBoxTop = cropBox.Top
                };
            })
            .ToList();

        // --------------------------------------------------
        // 5. PREPARE FIELD RECORDS
        // --------------------------------------------------

        var newFieldEntities = submittedFields
            .Select(field => new DocumentLayoutField
            {
                Id = Guid.NewGuid(),
                DocumentLayoutId = layout.Id,
                FieldName = field.FieldName,
                FieldType = field.FieldType,
                SignerNumber = field.SignerNumber,
                PageNumber = field.PageNumber,
                X = field.X,
                Y = field.Y,
                Width = field.Width,
                Height = field.Height,
                IsRequired = field.IsRequired,
                CreatedAtUtc = now
            })
            .ToList();

        // --------------------------------------------------
        // 6. REPLACE RECORDS IN A DATABASE TRANSACTION
        // --------------------------------------------------

        await using var transaction =
            await _context.Database.BeginTransactionAsync(
                cancellationToken);

        try
        {
            // Detach existing child entities that may already be tracked.
            var trackedFields = _context.ChangeTracker
                .Entries<DocumentLayoutField>()
                .Where(entry =>
                    entry.Entity.DocumentLayoutId == layoutId)
                .ToList();

            foreach (var entry in trackedFields)
            {
                entry.State = EntityState.Detached;
            }

            var trackedPages = _context.ChangeTracker
                .Entries<DocumentLayoutPage>()
                .Where(entry =>
                    entry.Entity.DocumentLayoutId == layoutId)
                .ToList();

            foreach (var entry in trackedPages)
            {
                entry.State = EntityState.Detached;
            }

            // Delete existing fields.
            await _context.DocumentLayoutFields
                .Where(field =>
                    field.DocumentLayoutId == layoutId)
                .ExecuteDeleteAsync(cancellationToken);

            // Delete existing pages.
            await _context.DocumentLayoutPages
                .Where(page =>
                    page.DocumentLayoutId == layoutId)
                .ExecuteDeleteAsync(cancellationToken);

            // Insert replacement pages.
            await _context.DocumentLayoutPages.AddRangeAsync(
                newPageEntities,
                cancellationToken);

            // Insert replacement fields.
            if (newFieldEntities.Count > 0)
            {
                await _context.DocumentLayoutFields.AddRangeAsync(
                    newFieldEntities,
                    cancellationToken);
            }

            // Update parent layout.
            layout.UpdatedAtUtc = now;

            await _context.SaveChangesAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(
                CancellationToken.None);

            throw;
        }
    }

    // ==================================================
    // AUTHENTICATED USER ID
    // ==================================================

    private static string GetAuthenticatedUserId(
        ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            throw new UnauthorizedAccessException(
                "Authentication is required to edit document layouts.");
        }

        var userId =
            principal.FindFirstValue(ClaimTypes.NameIdentifier) ??
            principal.FindFirst("sub")?.Value ??
            principal.FindFirst("oid")?.Value;

        return ValidateUserId(userId);
    }

    private static string ValidateUserId(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId) ||
            userId.Length > MaximumUserIdLength ||
            userId.Any(char.IsControl))
        {
            throw new UnauthorizedAccessException(
                "The authenticated user could not be identified.");
        }

        return userId.Trim();
    }

    // ==================================================
    // TEMPLATE FILENAME VALIDATION
    // ==================================================

    private static string ValidateTemplateFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Length > MaximumTemplateNameLength ||
            fileName.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "The uploaded template filename is invalid.");
        }

        var safeName = Path.GetFileName(
            fileName.Replace('\\', '/'));

        if (string.IsNullOrWhiteSpace(safeName) ||
            safeName == "." ||
            safeName == ".." ||
            safeName.Length > MaximumTemplateNameLength)
        {
            throw new InvalidOperationException(
                "The uploaded template filename is invalid.");
        }

        var invalidCharacters = Path.GetInvalidFileNameChars()
            .Concat(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' })
            .ToHashSet();

        if (safeName.Any(invalidCharacters.Contains))
        {
            throw new InvalidOperationException(
                "The uploaded template filename contains invalid characters.");
        }

        return safeName;
    }

    private static string CreateTemplateKey(string fileName)
    {
        var normalized = fileName.Trim().ToLowerInvariant();

        var result = new System.Text.StringBuilder(
            normalized.Length);

        foreach (var character in normalized)
        {
            if ((character >= 'a' && character <= 'z') ||
                (character >= '0' && character <= '9') ||
                character == '.' ||
                character == '_' ||
                character == '-')
            {
                result.Append(character);
            }
            else if (char.IsWhiteSpace(character))
            {
                result.Append('-');
            }
            else
            {
                result.Append('-');
            }
        }

        var key = result.ToString().Trim('-', '.');

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException(
                "The template filename cannot be used as a layout key.");
        }

        if (!char.IsAsciiLetterOrDigit(key[0]))
        {
            key = "template-" + key;
        }

        if (key.Length > MaximumTemplateNameLength)
        {
            throw new InvalidOperationException(
                "The template filename is too long.");
        }

        return key;
    }

    // ==================================================
    // BOUNDED PDF COPY
    // ==================================================

    private static async Task CopyPdfWithLimitAsync(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long totalBytes = 0;
        int bytesRead;

        while ((bytesRead = await source.ReadAsync(
            buffer.AsMemory(0, buffer.Length),
            cancellationToken)) > 0)
        {
            totalBytes += bytesRead;

            if (totalBytes > MaximumPdfSizeBytes)
            {
                throw new InvalidOperationException(
                    "The PDF file cannot exceed 25 MB.");
            }

            await destination.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        if (totalBytes == 0)
        {
            throw new InvalidOperationException(
                "The uploaded PDF file is empty.");
        }

        await destination.FlushAsync(cancellationToken);
    }

    // ==================================================
    // PDF SIGNATURE VALIDATION
    // ==================================================

    private static void ValidatePdfFile(string pdfPath)
    {
        var fileInfo = new FileInfo(pdfPath);

        if (!fileInfo.Exists ||
            fileInfo.Length < 5 ||
            fileInfo.Length > MaximumPdfSizeBytes)
        {
            throw new InvalidOperationException(
                "The uploaded PDF file is invalid or exceeds the size limit.");
        }

        using var stream = new FileStream(
            pdfPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);

        var header = new byte[5];

        if (stream.Read(header, 0, header.Length) != header.Length ||
            header[0] != 0x25 ||
            header[1] != 0x50 ||
            header[2] != 0x44 ||
            header[3] != 0x46 ||
            header[4] != 0x2D)
        {
            throw new InvalidOperationException(
                "The uploaded file does not contain a valid PDF header.");
        }
    }

    // ==================================================
    // TEMPLATE STORAGE DIRECTORY
    // ==================================================

    private void EnsureTemplateStorageDirectory()
    {
        Directory.CreateDirectory(TemplateStoragePath);

        var attributes = File.GetAttributes(TemplateStoragePath);

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                "The document template storage directory is invalid.");
        }

        // On Unix-based systems, restrict the directory to the
        // application account. Windows requires suitable NTFS ACLs
        // on the application data directory.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                TemplateStoragePath,
                UnixFileMode.UserRead |
                UnixFileMode.UserWrite |
                UnixFileMode.UserExecute);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Cleanup failure must not hide the original exception.
        }
    }

    // ==================================================
    // PAGE BOX VALIDATION
    // ==================================================

    private static PageBox ResolvePageBox(
        double left,
        double bottom,
        double right,
        double top,
        double pageWidth,
        double pageHeight,
        PageBox? fallbackBox,
        string boxName)
    {
        var allZero =
            left == 0 &&
            bottom == 0 &&
            right == 0 &&
            top == 0;

        if (allZero)
        {
            if (fallbackBox.HasValue)
            {
                return fallbackBox.Value;
            }

            return new PageBox(
                0,
                0,
                pageWidth,
                pageHeight);
        }

        if (!double.IsFinite(left) ||
            !double.IsFinite(bottom) ||
            !double.IsFinite(right) ||
            !double.IsFinite(top) ||
            Math.Abs(left) > MaximumPageDimension ||
            Math.Abs(bottom) > MaximumPageDimension ||
            Math.Abs(right) > MaximumPageDimension ||
            Math.Abs(top) > MaximumPageDimension ||
            right <= left ||
            top <= bottom)
        {
            throw new InvalidOperationException(
                $"{boxName} contains invalid PDF coordinates.");
        }

        var boxWidth = right - left;
        var boxHeight = top - bottom;

        if (!double.IsFinite(boxWidth) ||
            !double.IsFinite(boxHeight) ||
            boxWidth <= 0 ||
            boxHeight <= 0 ||
            boxWidth > MaximumPageDimension ||
            boxHeight > MaximumPageDimension)
        {
            throw new InvalidOperationException(
                $"{boxName} has invalid dimensions.");
        }

        return new PageBox(
            left,
            bottom,
            right,
            top);
    }

    private static void ValidateCropBoxWithinMediaBox(
        PageBox cropBox,
        PageBox mediaBox)
    {
        if (cropBox.Left < mediaBox.Left - CoordinateTolerance ||
            cropBox.Bottom < mediaBox.Bottom - CoordinateTolerance ||
            cropBox.Right > mediaBox.Right + CoordinateTolerance ||
            cropBox.Top > mediaBox.Top + CoordinateTolerance)
        {
            throw new InvalidOperationException(
                "The PDF CropBox must be inside the MediaBox.");
        }
    }

    private readonly record struct PageBox(
        double Left,
        double Bottom,
        double Right,
        double Top);

    // ==================================================
    // COORDINATE VALIDATION
    // ==================================================

    private static bool IsValidCoordinate(double value)
    {
        return double.IsFinite(value) &&
               value >= 0 &&
               value <= 1;
    }
}

// ======================================================
// PDF LAYOUT SAVE INPUT MODELS
// ======================================================

public class DocumentLayoutPageInput
{
    public int PageNumber { get; set; }

    // Page dimensions in PDF points.
    public double PageWidth { get; set; }

    public double PageHeight { get; set; }

    public string MeasurementUnit { get; set; } = "Points";

    // Supported rotations: 0, 90, 180 and 270.
    public int Rotation { get; set; } = 0;

    // Original PDF MediaBox coordinates.
    public double MediaBoxLeft { get; set; }

    public double MediaBoxBottom { get; set; }

    public double MediaBoxRight { get; set; }

    public double MediaBoxTop { get; set; }

    // PDF CropBox coordinates.
    public double CropBoxLeft { get; set; }

    public double CropBoxBottom { get; set; }

    public double CropBoxRight { get; set; }

    public double CropBoxTop { get; set; }
}

public class DocumentLayoutFieldInput
{
    public string FieldName { get; set; } = string.Empty;

    public string FieldType { get; set; } = string.Empty;

    public int SignerNumber { get; set; }

    public int PageNumber { get; set; }

    // Normalized coordinates from 0 to 1.
    public double X { get; set; }

    public double Y { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public bool IsRequired { get; set; } = true;
}
