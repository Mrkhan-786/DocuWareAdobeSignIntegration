
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocuWareAdobeSignIntegration.Services;

public sealed class DocumentConversionService
{
    private const long MaxSourceFileSizeBytes = 25L * 1024L * 1024L;
    private const long MaxConvertedPdfSizeBytes = 100L * 1024L * 1024L;

    private const int BufferSize = 81920;
    private const int MaxProcessOutputCharacters = 65536;
    private const int MaxFileNameLength = 255;
    private const int MaxPdfFileNameLength = 180;

    private static readonly TimeSpan ConversionTimeout =
        TimeSpan.FromMinutes(2);

    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf",
            ".doc",
            ".docx",
            ".xls",
            ".xlsx",
            ".ppt",
            ".pptx",
            ".txt",
            ".csv",
            ".jpg",
            ".jpeg",
            ".png",
            ".tif",
            ".tiff"
        };

    private static readonly HashSet<string> OfficeAndTextExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".doc",
            ".docx",
            ".xls",
            ".xlsx",
            ".ppt",
            ".pptx",
            ".txt",
            ".csv"
        };

    private static readonly HashSet<string> ImageExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg",
            ".jpeg",
            ".png",
            ".tif",
            ".tiff"
        };

    private readonly IConfiguration _configuration;
    private readonly ILogger<DocumentConversionService> _logger;

    public DocumentConversionService(
        IConfiguration configuration,
        ILogger<DocumentConversionService> logger)
    {
        _configuration = configuration
            ?? throw new ArgumentNullException(nameof(configuration));

        _logger = logger
            ?? throw new ArgumentNullException(nameof(logger));
    }

    // ======================================================
    // Convert Document to PDF
    // ======================================================

    public async Task<ConvertedDocument> ConvertToPdfAsync(
        Stream sourceStream,
        string originalFileName,
        CancellationToken cancellationToken = default)
    {
        if (sourceStream == null || !sourceStream.CanRead)
        {
            throw new ArgumentException(
                "A readable source file stream is required.",
                nameof(sourceStream));
        }

        var safeOriginalName = ValidateOriginalFileName(
            originalFileName);

        var extension = Path.GetExtension(safeOriginalName);

        if (!SupportedExtensions.Contains(extension))
        {
            throw new InvalidDataException(
                "The selected file type is not supported.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var workingDirectory = Path.Combine(
            Path.GetTempPath(),
            "DocuWareAdobeSignConversions",
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(workingDirectory);

        try
        {
            RestrictDirectoryPermissions(workingDirectory);

            var inputPath = Path.Combine(
                workingDirectory,
                "source" + extension.ToLowerInvariant());

            await CopySourceFileAsync(
                sourceStream,
                inputPath,
                cancellationToken);

            // Validate actual file content instead of trusting
            // the supplied filename extension.
            ValidateSourceFile(inputPath, extension);

            var pdfPath = Path.Combine(
                workingDirectory,
                "source.pdf");

            if (extension.Equals(
                ".pdf",
                StringComparison.OrdinalIgnoreCase))
            {
                ValidatePdfFile(inputPath);
                pdfPath = inputPath;
            }
            else if (OfficeAndTextExtensions.Contains(extension))
            {
                await ConvertWithLibreOfficeAsync(
                    inputPath,
                    workingDirectory,
                    cancellationToken);

                if (!File.Exists(pdfPath))
                {
                    throw new InvalidDataException(
                        "The document conversion did not generate a PDF.");
                }
            }
            else if (ImageExtensions.Contains(extension))
            {
                await ConvertImageWithImg2PdfAsync(
                    inputPath,
                    pdfPath,
                    cancellationToken);
            }
            else
            {
                throw new InvalidDataException(
                    "No conversion handler exists for the selected file type.");
            }

            ValidatePdfFile(pdfPath);

            var pdfFileName = CreateSafePdfFileName(
                safeOriginalName);

            var pdfSize = new FileInfo(pdfPath).Length;

            _logger.LogInformation(
                "Document conversion completed successfully. PdfSize={PdfSize}.",
                pdfSize);

            return new ConvertedDocument(
                workingDirectory,
                pdfPath,
                pdfFileName);
        }
        catch
        {
            DeleteDirectorySafely(workingDirectory);
            throw;
        }
    }

    // ======================================================
    // Source File Validation
    // ======================================================

    private static string ValidateOriginalFileName(string? originalFileName)
    {
        if (string.IsNullOrWhiteSpace(originalFileName) ||
            originalFileName.Length > MaxFileNameLength ||
            originalFileName.Any(char.IsControl))
        {
            throw new ArgumentException(
                "A valid source filename is required.",
                nameof(originalFileName));
        }

        var safeName = Path.GetFileName(
            originalFileName.Replace('\\', '/'));

        if (string.IsNullOrWhiteSpace(safeName) ||
            safeName == "." ||
            safeName == ".." ||
            safeName.Length > MaxFileNameLength)
        {
            throw new ArgumentException(
                "The source filename is invalid.",
                nameof(originalFileName));
        }

        return safeName;
    }

    private static void ValidateSourceFile(
        string filePath,
        string extension)
    {
        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);

        var header = new byte[8];
        var bytesRead = stream.Read(header, 0, header.Length);

        if (bytesRead == 0)
        {
            throw new InvalidDataException(
                "The selected file is empty.");
        }

        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            if (bytesRead < 5 ||
                !HasPdfSignature(header))
            {
                throw new InvalidDataException(
                    "The selected file is not a valid PDF file.");
            }

            return;
        }

        if (ImageExtensions.Contains(extension))
        {
            if (!HasValidImageSignature(header, bytesRead, extension))
            {
                throw new InvalidDataException(
                    "The selected file does not match its declared image type.");
            }

            return;
        }

        if (IsLegacyOfficeExtension(extension))
        {
            if (!HasOleSignature(header, bytesRead))
            {
                throw new InvalidDataException(
                    "The selected Office document has an invalid file signature.");
            }

            return;
        }

        if (IsOpenXmlExtension(extension))
        {
            if (!HasZipSignature(header, bytesRead))
            {
                throw new InvalidDataException(
                    "The selected Office document has an invalid file signature.");
            }

            return;
        }

        if (extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            ValidateTextFile(stream, header, bytesRead);
        }
    }

    private static bool HasPdfSignature(byte[] header)
    {
        return header.Length >= 5 &&
               header[0] == 0x25 &&
               header[1] == 0x50 &&
               header[2] == 0x44 &&
               header[3] == 0x46 &&
               header[4] == 0x2D;
    }

    private static bool HasValidImageSignature(
        byte[] header,
        int bytesRead,
        string extension)
    {
        if (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return bytesRead >= 3 &&
                   header[0] == 0xFF &&
                   header[1] == 0xD8 &&
                   header[2] == 0xFF;
        }

        if (extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
        {
            return bytesRead >= 8 &&
                   header[0] == 0x89 &&
                   header[1] == 0x50 &&
                   header[2] == 0x4E &&
                   header[3] == 0x47 &&
                   header[4] == 0x0D &&
                   header[5] == 0x0A &&
                   header[6] == 0x1A &&
                   header[7] == 0x0A;
        }

        if (extension.Equals(".tif", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".tiff", StringComparison.OrdinalIgnoreCase))
        {
            return bytesRead >= 4 &&
                   (
                       (header[0] == 0x49 &&
                        header[1] == 0x49 &&
                        header[2] == 0x2A &&
                        header[3] == 0x00)
                       ||
                       (header[0] == 0x4D &&
                        header[1] == 0x4D &&
                        header[2] == 0x00 &&
                        header[3] == 0x2A)
                   );
        }

        return false;
    }

    private static bool IsLegacyOfficeExtension(string extension)
    {
        return extension.Equals(".doc", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".xls", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".ppt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOpenXmlExtension(string extension)
    {
        return extension.Equals(".docx", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasOleSignature(byte[] header, int bytesRead)
    {
        return bytesRead >= 8 &&
               header[0] == 0xD0 &&
               header[1] == 0xCF &&
               header[2] == 0x11 &&
               header[3] == 0xE0 &&
               header[4] == 0xA1 &&
               header[5] == 0xB1 &&
               header[6] == 0x1A &&
               header[7] == 0xE1;
    }

    private static bool HasZipSignature(byte[] header, int bytesRead)
    {
        return bytesRead >= 4 &&
               header[0] == 0x50 &&
               header[1] == 0x4B &&
               (
                   (header[2] == 0x03 && header[3] == 0x04) ||
                   (header[2] == 0x05 && header[3] == 0x06) ||
                   (header[2] == 0x07 && header[3] == 0x08)
               );
    }

    private static void ValidateTextFile(
        Stream stream,
        byte[] header,
        int bytesRead)
    {
        // Permit UTF-16 files with a byte-order mark.
        var hasUtf16Bom =
            bytesRead >= 2 &&
            (
                (header[0] == 0xFF && header[1] == 0xFE) ||
                (header[0] == 0xFE && header[1] == 0xFF)
            );

        if (hasUtf16Bom)
        {
            return;
        }

        if (header.Take(bytesRead).Any(value => value == 0))
        {
            throw new InvalidDataException(
                "The selected text file contains unsupported binary data.");
        }

        var buffer = new byte[BufferSize];
        int count;

        while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (buffer.Take(count).Any(value => value == 0))
            {
                throw new InvalidDataException(
                    "The selected text file contains unsupported binary data.");
            }
        }
    }

    // ======================================================
    // Copy Source File
    // ======================================================

    private static async Task CopySourceFileAsync(
        Stream source,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = new byte[BufferSize];
        long totalBytes = 0;
        int bytesRead;

        while ((bytesRead = await source.ReadAsync(
            buffer.AsMemory(0, buffer.Length),
            cancellationToken)) > 0)
        {
            totalBytes += bytesRead;

            if (totalBytes > MaxSourceFileSizeBytes)
            {
                throw new InvalidDataException(
                    "The source file exceeds the 25 MB upload limit.");
            }

            await destination.WriteAsync(
                buffer.AsMemory(0, bytesRead),
                cancellationToken);
        }

        if (totalBytes == 0)
        {
            throw new InvalidDataException(
                "The selected file is empty.");
        }

        await destination.FlushAsync(cancellationToken);
    }

    // ======================================================
    // LibreOffice Conversion
    // ======================================================

    private async Task ConvertWithLibreOfficeAsync(
        string inputPath,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        var executable = GetExecutablePath(
            "DocumentConversion:LibreOfficePath",
            "libreoffice");

        var profileDirectory = Path.Combine(
            outputDirectory,
            "lo-profile");

        Directory.CreateDirectory(profileDirectory);

        var profileUri = new Uri(profileDirectory).AbsoluteUri;

        var arguments = new[]
        {
            "--headless",
            "-env:UserInstallation=" + profileUri,
            "--convert-to",
            "pdf",
            "--outdir",
            outputDirectory,
            inputPath
        };

        var result = await RunProcessAsync(
            executable,
            arguments,
            cancellationToken);

        if (result.ExitCode != 0)
        {
            _logger.LogError(
                "LibreOffice document conversion failed. ExitCode={ExitCode}.",
                result.ExitCode);

            throw new InvalidDataException(
                "LibreOffice could not convert the selected document to PDF. " +
                "Check that the source document is valid and not password protected.");
        }
    }

    // ======================================================
    // Image Conversion
    // ======================================================

    private async Task ConvertImageWithImg2PdfAsync(
        string inputPath,
        string outputPath,
        CancellationToken cancellationToken)
    {
        var executable = GetExecutablePath(
            "DocumentConversion:Img2PdfPath",
            "img2pdf");

        var arguments = new[]
        {
            "--rotation=ifvalid",
            "--output",
            outputPath,
            inputPath
        };

        var result = await RunProcessAsync(
            executable,
            arguments,
            cancellationToken);

        if (result.ExitCode != 0)
        {
            _logger.LogError(
                "Image to PDF conversion failed. ExitCode={ExitCode}.",
                result.ExitCode);

            throw new InvalidDataException(
                "The selected image could not be converted to PDF. " +
                "Check that the image is valid and not corrupted.");
        }
    }

    // ======================================================
    // External Process Execution
    // ======================================================

    private string GetExecutablePath(
        string configurationKey,
        string defaultExecutable)
    {
        var executable = _configuration[configurationKey];

        if (string.IsNullOrWhiteSpace(executable))
        {
            executable = defaultExecutable;
        }

        if (executable.Length > 1024 ||
            executable.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "The document conversion executable configuration is invalid.");
        }

        return executable;
    }

    private async Task<ProcessResult> RunProcessAsync(
        string executable,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process
        {
            StartInfo = startInfo
        };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(
                    "The document conversion program could not be started.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                "The document conversion program is not installed or cannot be started.",
                ex);
        }

        // Read both streams concurrently, but retain only a bounded amount
        // of output. Continue draining the streams to prevent process deadlocks.
        var standardOutputTask = ReadBoundedProcessOutputAsync(
            process.StandardOutput);

        var standardErrorTask = ReadBoundedProcessOutputAsync(
            process.StandardError);

        using var timeoutCts =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);

        timeoutCts.CancelAfter(ConversionTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // The process has already exited.
            }
            catch (Win32Exception)
            {
                // The process could not be terminated.
            }

            try
            {
                await process.WaitForExitAsync(CancellationToken.None);
            }
            catch
            {
                // Preserve the original cancellation or timeout result.
            }

            try
            {
                await Task.WhenAll(
                    standardOutputTask,
                    standardErrorTask);
            }
            catch
            {
                // Output collection must not replace the original failure.
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException(
                "Document conversion exceeded the allowed processing time.");
        }

        await Task.WhenAll(
            standardOutputTask,
            standardErrorTask);

        return new ProcessResult(process.ExitCode);
    }

    private static async Task<string> ReadBoundedProcessOutputAsync(
        StreamReader reader)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];

        while (true)
        {
            var charactersRead = await reader.ReadAsync(
                buffer.AsMemory(0, buffer.Length),
                CancellationToken.None);

            if (charactersRead == 0)
            {
                break;
            }

            var remainingCapacity =
                MaxProcessOutputCharacters - output.Length;

            if (remainingCapacity > 0)
            {
                var charactersToKeep = Math.Min(
                    remainingCapacity,
                    charactersRead);

                output.Append(
                    buffer,
                    0,
                    charactersToKeep);
            }

            // Continue draining even after reaching the output limit.
        }

        return output.ToString();
    }

    // ======================================================
    // PDF Validation
    // ======================================================

    private static void ValidatePdfFile(string pdfPath)
    {
        var fileInfo = new FileInfo(pdfPath);

        if (!fileInfo.Exists || fileInfo.Length == 0)
        {
            throw new InvalidDataException(
                "The generated PDF is empty or missing.");
        }

        if (fileInfo.Length > MaxConvertedPdfSizeBytes)
        {
            throw new InvalidDataException(
                "The converted PDF exceeds the 100 MB DocuWare upload limit.");
        }

        using var stream = new FileStream(
            pdfPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);

        var header = new byte[5];

        if (stream.Read(header, 0, header.Length) != header.Length ||
            !HasPdfSignature(header))
        {
            throw new InvalidDataException(
                "The selected file did not produce a valid PDF document.");
        }
    }

    // ======================================================
    // Safe PDF Filename
    // ======================================================

    private static string CreateSafePdfFileName(string originalFileName)
    {
        var baseName = Path.GetFileNameWithoutExtension(
            originalFileName);

        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "ConvertedDocument";
        }

        var invalidCharacters = Path.GetInvalidFileNameChars()
            .Concat(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' })
            .ToHashSet();

        var safeName = new string(
            baseName
                .Where(character =>
                    !char.IsControl(character) &&
                    !invalidCharacters.Contains(character))
                .ToArray());

        safeName = safeName.Trim().TrimEnd('.');

        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "ConvertedDocument";
        }

        if (safeName.Length > MaxPdfFileNameLength)
        {
            safeName = safeName[..MaxPdfFileNameLength];
        }

        // Avoid Windows reserved device names.
        var deviceName = safeName.Split('.')[0];

        var reservedNames = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5",
            "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5",
            "LPT6", "LPT7", "LPT8", "LPT9"
        };

        if (reservedNames.Contains(deviceName))
        {
            safeName = "ConvertedDocument";
        }

        return safeName + ".pdf";
    }

    // ======================================================
    // Temporary Directory Security
    // ======================================================

    private static void RestrictDirectoryPermissions(string directory)
    {
        // On Unix-based systems, make the conversion directory accessible
        // only to the account running the application.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead |
                UnixFileMode.UserWrite |
                UnixFileMode.UserExecute);
        }

        // On Windows, the directory inherits its ACL from the temporary
        // directory. The application service account's temp directory
        // must therefore have appropriately restricted permissions.
    }

    private static void DeleteDirectorySafely(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // Do not allow cleanup errors to hide the original conversion error.
        }
    }

    // ======================================================
    // Internal Result
    // ======================================================

    private sealed record ProcessResult(int ExitCode);

    // ======================================================
    // Converted Document
    // ======================================================

    public sealed class ConvertedDocument : IAsyncDisposable
    {
        private readonly string _workingDirectory;
        private readonly string _pdfPath;

        private int _disposed;

        internal ConvertedDocument(
            string workingDirectory,
            string pdfPath,
            string pdfFileName)
        {
            _workingDirectory = workingDirectory;
            _pdfPath = pdfPath;
            PdfFileName = pdfFileName;
        }

        public string PdfPath => _pdfPath;

        public string PdfFileName { get; }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                DeleteDirectorySafely(_workingDirectory);
            }

            return ValueTask.CompletedTask;
        }
    }
}
