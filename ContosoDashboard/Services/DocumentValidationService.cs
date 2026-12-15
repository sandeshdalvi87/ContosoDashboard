using System.IO.Compression;
using System.Text;
using ContosoDashboard.Models;

namespace ContosoDashboard.Services;

public sealed record DocumentUploadMetadata(
    string Title,
    string? Description,
    string Category,
    int? ProjectId = null,
    IReadOnlyCollection<string>? Tags = null);

public sealed record DocumentValidationResult(
    bool IsValid,
    string? ErrorCode,
    string? SafeFileName,
    string? ContentType,
    long FileSize)
{
    public static DocumentValidationResult Invalid(string errorCode) =>
        new(false, errorCode, null, null, 0);

    public static DocumentValidationResult Valid(string safeName, string contentType, long length) =>
        new(true, null, safeName, contentType, length);
}

public sealed class DocumentValidationService
{
    public const long MaximumFileSizeBytes = 26_214_400;

    private static readonly IReadOnlyDictionary<string, string> SupportedTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            [".txt"] = "text/plain",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".png"] = "image/png"
        };

    private static readonly HashSet<string> Categories = new(StringComparer.Ordinal)
    {
        "Project Documents",
        "Team Resources",
        "Personal Files",
        "Reports",
        "Presentations",
        "Other"
    };

    public async Task<DocumentValidationResult> ValidateAsync(
        Stream content,
        string originalFileName,
        string declaredContentType,
        DocumentUploadMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(metadata);

        if (!IsValidMetadata(metadata))
        {
            return DocumentValidationResult.Invalid("invalid_metadata");
        }

        var safeFileName = GetSafeFileName(originalFileName);
        if (safeFileName is null || !content.CanRead || !content.CanSeek)
        {
            return DocumentValidationResult.Invalid("invalid_file");
        }

        var length = content.Length;
        if (length <= 0)
        {
            return DocumentValidationResult.Invalid("empty_file");
        }

        if (length > MaximumFileSizeBytes)
        {
            return DocumentValidationResult.Invalid("file_too_large");
        }

        var extension = Path.GetExtension(safeFileName);
        if (!SupportedTypes.TryGetValue(extension, out var expectedContentType))
        {
            return DocumentValidationResult.Invalid("unsupported_file_type");
        }

        if (!string.Equals(declaredContentType?.Trim(), expectedContentType, StringComparison.OrdinalIgnoreCase))
        {
            return DocumentValidationResult.Invalid("content_type_mismatch");
        }

        var startingPosition = content.Position;
        try
        {
            content.Position = 0;
            var matches = extension switch
            {
                ".pdf" => await HasPrefixAsync(content, "%PDF-"u8.ToArray(), cancellationToken),
                ".jpg" or ".jpeg" => await HasPrefixAsync(content, [0xff, 0xd8, 0xff], cancellationToken),
                ".png" => await HasPrefixAsync(content, [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a], cancellationToken),
                ".txt" => await IsUtf8TextAsync(content, cancellationToken),
                ".docx" => IsOpenXmlDocument(content, "word/document.xml"),
                ".xlsx" => IsOpenXmlDocument(content, "xl/workbook.xml"),
                ".pptx" => IsOpenXmlDocument(content, "ppt/presentation.xml"),
                _ => false
            };

            return matches
                ? DocumentValidationResult.Valid(safeFileName, expectedContentType, length)
                : DocumentValidationResult.Invalid("file_content_mismatch");
        }
        catch (InvalidDataException)
        {
            return DocumentValidationResult.Invalid("file_content_mismatch");
        }
        catch (DecoderFallbackException)
        {
            return DocumentValidationResult.Invalid("file_content_mismatch");
        }
        finally
        {
            content.Position = startingPosition;
        }
    }

    public static bool IsValidMetadata(DocumentUploadMetadata metadata)
    {
        var title = metadata.Title?.Trim();
        var description = metadata.Description?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > 255 ||
            description?.Length > 2000 ||
            string.IsNullOrWhiteSpace(metadata.Category) ||
            !Categories.Contains(metadata.Category.Trim()))
        {
            return false;
        }

        if (metadata.Tags is null)
        {
            return true;
        }

        return metadata.Tags.All(tag => !string.IsNullOrWhiteSpace(tag) && tag.Trim().Length <= 100);
    }

    private static string? GetSafeFileName(string originalFileName)
    {
        if (string.IsNullOrWhiteSpace(originalFileName))
        {
            return null;
        }

        var normalizedSeparators = originalFileName.Replace('\\', '/');
        var baseName = normalizedSeparators[(normalizedSeparators.LastIndexOf('/') + 1)..].Trim();
        if (baseName is "." or ".." || baseName.Length == 0)
        {
            return null;
        }

        var invalidChars = Path.GetInvalidFileNameChars().ToHashSet();
        var safeName = new string(baseName
            .Where(character => !char.IsControl(character) && !invalidChars.Contains(character))
            .Take(255)
            .ToArray());
        return string.IsNullOrWhiteSpace(safeName) ? null : safeName;
    }

    private static async Task<bool> HasPrefixAsync(
        Stream content,
        byte[] expected,
        CancellationToken cancellationToken)
    {
        var actual = new byte[expected.Length];
        var read = 0;
        while (read < actual.Length)
        {
            var count = await content.ReadAsync(actual.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                return false;
            }

            read += count;
        }

        return actual.AsSpan().SequenceEqual(expected);
    }

    private static bool IsOpenXmlDocument(Stream content, string requiredEntry)
    {
        using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
        return archive.Entries.Any(entry => entry.FullName == "[Content_Types].xml") &&
               archive.Entries.Any(entry => entry.FullName == requiredEntry);
    }

    private static async Task<bool> IsUtf8TextAsync(
        Stream content,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(
            content,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096,
            leaveOpen: true);
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken) is var read && read > 0)
        {
            if (buffer.AsSpan(0, read).Contains('\0'))
            {
                return false;
            }
        }

        return true;
    }
}
