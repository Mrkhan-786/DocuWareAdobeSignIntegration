
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DocuWareAdobeSignIntegration.Services;

public interface IAdobeSignedPdfStorage
{
    Task<string> SaveAsync(
        string userId,
        string agreementId,
        byte[] pdf,
        CancellationToken cancellationToken = default);

    FileStream OpenRead(string relativePath);

    string GetAbsolutePath(string relativePath);
}

public sealed class AdobeSignedPdfStorage : IAdobeSignedPdfStorage
{
    private const long MaxFileSizeBytes =
        100L * 1024L * 1024L;

    private const int MaximumUserIdLength = 450;
    private const int MaximumAgreementIdLength = 128;

    private readonly string _rootPath;
    private readonly string _rootPathWithSeparator;
    private readonly StringComparison _pathComparison;
    private readonly ILogger<AdobeSignedPdfStorage> _logger;

    public AdobeSignedPdfStorage(
        IConfiguration configuration,
        IWebHostEnvironment environment,
        ILogger<AdobeSignedPdfStorage> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));

        var configuredPath =
            configuration["FileCabinet:StoragePath"];

        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            configuredPath = Path.Combine(
                "App_Data",
                "SignedDocuments");
        }

        _rootPath = Path.GetFullPath(
            Path.IsPathRooted(configuredPath)
                ? configuredPath
                : Path.Combine(
                    environment.ContentRootPath,
                    configuredPath));

        _pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        _rootPathWithSeparator =
            _rootPath.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        Directory.CreateDirectory(_rootPath);

        EnsureDirectoryIsNotReparsePoint(_rootPath);

        _logger.LogInformation(
            "Signed PDF storage initialized.");
    }

    // ======================================================
    // SAVE SIGNED PDF
    // ======================================================

    public async Task<string> SaveAsync(
        string userId,
        string agreementId,
        byte[] pdf,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentifier(
            userId,
            MaximumUserIdLength,
            nameof(userId));

        ValidateIdentifier(
            agreementId,
            MaximumAgreementIdLength,
            nameof(agreementId));

        if (pdf == null || pdf.Length == 0)
        {
            throw new InvalidDataException(
                "The signed PDF is empty.");
        }

        if (pdf.LongLength > MaxFileSizeBytes)
        {
            throw new InvalidOperationException(
                "The signed PDF exceeds the permitted storage size.");
        }

        ValidatePdf(pdf);

        cancellationToken.ThrowIfCancellationRequested();

        // Hash the authenticated user ID. Never use a supplied
        // user ID directly as a directory name.
        var userFolder = Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(userId)));

        var directory = Path.Combine(
            _rootPath,
            userFolder);

        Directory.CreateDirectory(directory);

        EnsureDirectoryIsNotReparsePoint(directory);

        // Use a cryptographically random filename.
        var generatedName =
            $"{Guid.NewGuid():N}.pdf";

        var absolutePath = Path.Combine(
            directory,
            generatedName);

        // Verify the generated destination remains inside
        // the configured storage directory.
        var validatedPath = GetAbsolutePath(
            Path.Combine(userFolder, generatedName));

        if (!string.Equals(
                absolutePath,
                validatedPath,
                _pathComparison))
        {
            throw new InvalidOperationException(
                "The generated signed PDF path is invalid.");
        }

        try
        {
            await using var output = new FileStream(
                absolutePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous |
                FileOptions.WriteThrough);

            await output.WriteAsync(
                pdf.AsMemory(),
                cancellationToken);

            await output.FlushAsync(
                cancellationToken);
        }
        catch
        {
            // Remove a partially written file if saving fails.
            try
            {
                if (File.Exists(absolutePath))
                {
                    File.Delete(absolutePath);
                }
            }
            catch (Exception cleanupException)
            {
                _logger.LogWarning(
                    "Could not remove an incomplete signed PDF. Exception type: {ExceptionType}.",
                    cleanupException.GetType().Name);
            }

            throw;
        }

        var relativePath = Path.GetRelativePath(
            _rootPath,
            absolutePath);

        _logger.LogInformation(
            "Signed PDF stored successfully. Size: {SizeBytes} bytes.",
            pdf.LongLength);

        return relativePath;
    }

    // ======================================================
    // OPEN STORED SIGNED PDF
    // ======================================================

    public FileStream OpenRead(string relativePath)
    {
        var absolutePath = GetAbsolutePath(relativePath);

        if (!File.Exists(absolutePath))
        {
            throw new FileNotFoundException(
                "The signed PDF could not be found.");
        }

        EnsureFileIsNotReparsePoint(absolutePath);

        var fileInfo = new FileInfo(absolutePath);

        if (fileInfo.Length <= 0 ||
            fileInfo.Length > MaxFileSizeBytes)
        {
            throw new InvalidDataException(
                "The stored signed PDF has an invalid file size.");
        }

        var stream = new FileStream(
            absolutePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous |
            FileOptions.SequentialScan);

        try
        {
            if (stream.Length <= 0 ||
                stream.Length > MaxFileSizeBytes)
            {
                throw new InvalidDataException(
                    "The stored signed PDF has an invalid file size.");
            }

            ValidatePdfHeader(stream);

            stream.Position = 0;

            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // ======================================================
    // VALIDATE AND RESOLVE STORED RELATIVE PATH
    // ======================================================

    public string GetAbsolutePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.Length > 600 ||
            Path.IsPathRooted(relativePath) ||
            relativePath.Contains(':') ||
            relativePath.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "Invalid stored PDF path.");
        }

        // Normalize both slash styles before validating.
        // This prevents Windows-style traversal strings from
        // bypassing checks when the application runs on Linux.
        var normalizedPath = relativePath.Replace(
            '\\',
            '/');

        var segments = normalizedPath.Split('/');

        if (segments.Length != 2 ||
            segments.Any(segment =>
                string.IsNullOrWhiteSpace(segment) ||
                segment == "." ||
                segment == ".."))
        {
            throw new InvalidOperationException(
                "Invalid stored PDF path.");
        }

        // The first segment must be a SHA-256 user folder.
        if (segments[0].Length != 64 ||
            !segments[0].All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException(
                "Invalid signed PDF storage directory.");
        }

        // The second segment must be a generated GUID filename.
        if (segments[1].Length != 36 ||
            !segments[1].EndsWith(
                ".pdf",
                StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(
                segments[1][..32],
                "N",
                out _))
        {
            throw new InvalidOperationException(
                "Invalid signed PDF filename.");
        }

        var fullPath = Path.GetFullPath(
            Path.Combine(
                _rootPath,
                segments[0],
                segments[1]));

        // Require the resolved path to remain inside the root.
        if (!fullPath.StartsWith(
                _rootPathWithSeparator,
                _pathComparison))
        {
            throw new InvalidOperationException(
                "The stored PDF path is outside the configured storage directory.");
        }

        // Reject reparse points and symbolic links in the path.
        EnsureDirectoryIsNotReparsePoint(
            Path.Combine(_rootPath, segments[0]));

        if (File.Exists(fullPath))
        {
            EnsureFileIsNotReparsePoint(fullPath);
        }

        return fullPath;
    }

    // ======================================================
    // IDENTIFIER VALIDATION
    // ======================================================

    private static void ValidateIdentifier(
        string? value,
        int maximumLength,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > maximumLength ||
            value.Any(char.IsControl))
        {
            throw new ArgumentException(
                "The supplied identifier is invalid.",
                parameterName);
        }
    }

    // ======================================================
    // PDF VALIDATION
    // ======================================================

    private static void ValidatePdf(byte[] pdf)
    {
        if (pdf.Length < 5 ||
            pdf[0] != 0x25 ||
            pdf[1] != 0x50 ||
            pdf[2] != 0x44 ||
            pdf[3] != 0x46 ||
            pdf[4] != 0x2D)
        {
            throw new InvalidDataException(
                "The supplied file is not a valid PDF.");
        }
    }

    private static void ValidatePdfHeader(FileStream stream)
    {
        Span<byte> header = stackalloc byte[5];

        var bytesRead = stream.Read(header);

        if (bytesRead != 5 ||
            header[0] != 0x25 ||
            header[1] != 0x50 ||
            header[2] != 0x44 ||
            header[3] != 0x46 ||
            header[4] != 0x2D)
        {
            throw new InvalidDataException(
                "The stored file is not a valid PDF.");
        }
    }

    // ======================================================
    // FILESYSTEM REPARSE POINT PROTECTION
    // ======================================================

    private static void EnsureDirectoryIsNotReparsePoint(
        string directoryPath)
    {
        var directoryInfo = new DirectoryInfo(directoryPath);

        if (!directoryInfo.Exists)
        {
            throw new DirectoryNotFoundException(
                "The signed PDF storage directory could not be found.");
        }

        if ((directoryInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                "The signed PDF storage directory cannot be a symbolic link or reparse point.");
        }
    }

    private static void EnsureFileIsNotReparsePoint(
        string filePath)
    {
        var fileInfo = new FileInfo(filePath);

        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException(
                "The signed PDF could not be found.");
        }

        if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                "The stored signed PDF cannot be a symbolic link or reparse point.");
        }
    }
}
