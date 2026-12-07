using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kittex.Core;

public sealed record ValidatedAttachment(
    string FileName,
    string MediaType,
    ChatAttachmentKind Kind,
    byte[] Bytes,
    string Sha256);

public sealed record AttachmentValidationResult(ValidatedAttachment? Attachment, string? Error)
{
    public bool IsValid => Attachment is not null;
}

public sealed record ModelCapabilities(
    bool SupportsChat,
    bool SupportsImages,
    bool SupportsPdf,
    bool SupportsTextAttachments,
    long? MaxContextTokens,
    long MaxImageBytes,
    long MaxPdfBytes,
    long MaxTotalAttachmentBytes);

public sealed record OmittedAttachmentNotice(string TurnId, ChatAttachment Attachment, string Reason);

public sealed record ChatContextEvaluation(
    ModelCapabilities Capabilities,
    long EstimatedInputTokens,
    IReadOnlyList<string> BlockingIssues,
    IReadOnlyList<OmittedAttachmentNotice> OmittedHistoryAttachments)
{
    public bool HasBlockingIssues => BlockingIssues.Count > 0;
    public bool HasOmittedHistory => OmittedHistoryAttachments.Count > 0;
    public bool HasPreviewNotice => HasBlockingIssues || HasOmittedHistory;

    public string BuildPreviewMessage()
    {
        if (!HasPreviewNotice)
            return "";

        var lines = new List<string>(BlockingIssues.Count + 1);
        lines.AddRange(BlockingIssues);
        if (OmittedHistoryAttachments.Count > 0)
        {
            var names = string.Join(", ", OmittedHistoryAttachments.Select(item => item.Attachment.FileName).Distinct(StringComparer.Ordinal));
            var noun = OmittedHistoryAttachments.Count == 1 ? "attachment" : "attachments";
            lines.Add($"Model switch preview · {OmittedHistoryAttachments.Count} earlier {noun} ({names}) cannot be accepted by this model and will be omitted with a text note if you continue.");
        }

        return string.Join("\n", lines);
    }
}

public static class ChatAttachmentValidator
{
    public const long MaxImageBytes = 20 * 1024 * 1024;
    public const long MaxPdfBytes = 20 * 1024 * 1024;
    public const long MaxDocumentBytes = 20 * 1024 * 1024;
    public const long MaxTextBytes = 1 * 1024 * 1024;
    public const int MaxAttachmentsPerTurn = 10;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Be = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);

    private static readonly HashSet<string> UnsupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".svg", ".svgz", ".bmp", ".dib", ".tif", ".tiff", ".ico", ".cur",
        ".heic", ".heif", ".avif", ".jxl", ".psd", ".raw", ".tga"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".json", ".jsonl", ".xml",
        ".yaml", ".yml", ".toml", ".ini", ".cfg", ".log", ".cs", ".csproj",
        ".slnx", ".axaml", ".xaml", ".py", ".js", ".ts", ".tsx", ".jsx",
        ".html", ".htm", ".css", ".sql", ".ps1", ".sh", ".bat", ".cmd",
        ".c", ".cpp", ".h", ".hpp", ".rs", ".go", ".java", ".rb", ".php",
        ".swift", ".kt"
    };

    public static async Task<AttachmentValidationResult> ValidateFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (ScopedFileExplorer.ContainsTrashDirectorySegment(path))
            return new(null, "Cannot attach files from internal workspace trash ('.kittex-trash').");

        var displayName = SafeFileName(path);
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
                return new(null, $"Kittex couldn’t find “{displayName}”.");
        }
        catch (Exception)
        {
            return new(null, $"Kittex couldn’t inspect “{displayName}”.");
        }

        if (info.Length == 0)
            return new(null, $"“{displayName}” is empty. Choose a file with content before sending.");

        var ext = Path.GetExtension(displayName);
        if (UnsupportedImageExtensions.Contains(ext))
            return new(null, UnsupportedImageFormatMessage(displayName, ext));

        var maxBytes = TextExtensions.Contains(ext) ? MaxTextBytes : IsOfficeOpenXmlExtension(ext) ? MaxDocumentBytes : MaxImageBytes;
        if (info.Length > maxBytes)
        {
            var kindLabel = TextExtensions.Contains(ext) ? "1 MiB text attachment" : "20 MiB attachment";
            return new(null, $"“{displayName}” ({FormatSize(info.Length)}) exceeds Kittex’s {kindLabel} limit.");
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new(null, $"Kittex couldn’t read “{displayName}”. Check that the file is accessible.");
        }

        return Validate(displayName, bytes);
    }

    public static AttachmentValidationResult Validate(string fileName, ReadOnlySpan<byte> bytes)
    {
        var name = SafeFileName(fileName);
        if (bytes.Length == 0)
            return new(null, $"“{name}” is empty. Choose a file with content before sending.");

        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (UnsupportedImageExtensions.Contains(ext) || LooksLikeSvg(bytes) || LooksLikeBmpOrTiff(bytes))
            return new(null, UnsupportedImageFormatMessage(name, ext.Length > 0 ? ext : "image"));

        if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp")
        {
            if (bytes.Length > MaxImageBytes)
                return new(null, $"“{name}” ({FormatSize(bytes.Length)}) exceeds Kittex’s 20 MiB image limit.");

            var detected = DetectSupportedImageMediaType(bytes);
            var expected = ext switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => null
            };
            if (detected is null || detected != expected)
                return new(null, $"“{name}” is not a valid {ext.TrimStart('.').ToUpperInvariant()} image. Attach a valid PNG, JPEG, GIF or WebP image.");

            return CreateValidated(name, detected, ChatAttachmentKind.Image, bytes);
        }

        if (ext == ".pdf")
        {
            if (bytes.Length > MaxPdfBytes)
                return new(null, $"“{name}” ({FormatSize(bytes.Length)}) exceeds Kittex’s 20 MiB PDF limit.");
            if (!LooksLikePdf(bytes))
                return new(null, $"“{name}” is not a valid PDF document.");

            return CreateValidated(name, "application/pdf", ChatAttachmentKind.Pdf, bytes);
        }

        if (TryGetOfficeOpenXmlMediaType(ext) is { } ooxmlMediaType)
        {
            if (bytes.Length > MaxDocumentBytes)
                return new(null, $"“{name}” ({FormatSize(bytes.Length)}) exceeds Kittex’s 20 MiB document limit.");
            if (!IsValidOfficeOpenXmlPayload(ext, bytes))
                return new(null, $"“{name}” is not a valid {ext.TrimStart('.').ToUpperInvariant()} OpenXML document.");

            return CreateValidated(name, ooxmlMediaType, ChatAttachmentKind.Text, bytes);
        }

        if (TextExtensions.Contains(ext))
        {
            if (bytes.Length > MaxTextBytes)
                return new(null, $"“{name}” ({FormatSize(bytes.Length)}) exceeds Kittex’s 1 MiB text attachment limit.");
            if (bytes.IndexOf((byte)0) >= 0 || !TryDecodeUtf8(bytes, out var decoded))
                return new(null, $"“{name}” contains binary or invalid UTF-8 bytes and cannot be attached as text.");
            if (string.IsNullOrWhiteSpace(decoded))
                return new(null, $"“{name}” contains only whitespace. Choose a file with readable text before sending.");

            var mediaType = ext switch
            {
                ".md" or ".markdown" => "text/markdown",
                ".csv" => "text/csv",
                ".json" or ".jsonl" => "application/json",
                ".xml" => "text/xml",
                _ => "text/plain"
            };
            return CreateValidated(name, mediaType, ChatAttachmentKind.Text, bytes);
        }

        var suffix = ext.Length > 0 ? $" ({ext})" : "";
        return new(null, $"“{name}”{suffix} is not a supported chat input. Attach a PNG, JPEG, GIF or WebP image, a PDF document, or a UTF-8 text file.");
    }

    public static string? VerifyPayloadBytes(ChatAttachment attachment, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
            return $"Attached file “{attachment.FileName}” is empty.";

        return attachment.Kind switch
        {
            ChatAttachmentKind.Image => attachment.MediaType is "image/png" or "image/jpeg" or "image/gif" or "image/webp"
                && DetectSupportedImageMediaType(bytes) == attachment.MediaType
                ? null
                : $"Attached image “{attachment.FileName}” uses an unsupported or invalid format ({attachment.MediaType}). Use PNG, JPEG, GIF or WebP.",
            ChatAttachmentKind.Pdf => attachment.MediaType == "application/pdf" && LooksLikePdf(bytes)
                ? null
                : $"Attached document “{attachment.FileName}” is not a valid PDF.",
            ChatAttachmentKind.Text when IsOfficeOpenXmlMediaType(attachment.MediaType) => IsValidOfficeOpenXmlPayload(attachment.MediaType, bytes)
                ? null
                : $"Attached Office document “{attachment.FileName}” is not a valid OpenXML package.",
            ChatAttachmentKind.Text => bytes.IndexOf((byte)0) < 0 && TryDecodeUtf8(bytes, out _)
                ? null
                : $"Attached file “{attachment.FileName}” is not valid UTF-8 text.",
            _ => $"Attached file “{attachment.FileName}” is not supported."
        };
    }

    public static bool IsKnownTextExtension(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        return TextExtensions.Contains(Path.GetExtension(SafeFileName(fileName)));
    }

    public static bool IsOfficeOpenXmlExtension(string? fileNameOrExtension) =>
        TryGetOfficeOpenXmlMediaType(fileNameOrExtension) is not null;

    public static bool IsOfficeOpenXmlMediaType(string? mediaType) =>
        !string.IsNullOrWhiteSpace(mediaType) &&
        (string.Equals(mediaType.Trim(), ArtifactFormatters.DocxMediaType, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(mediaType.Trim(), ArtifactFormatters.XlsxMediaType, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(mediaType.Trim(), ArtifactFormatters.PptxMediaType, StringComparison.OrdinalIgnoreCase));

    public static string? TryGetOfficeOpenXmlMediaType(string? fileNameOrExtension)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrExtension))
            return null;

        string trimmed = fileNameOrExtension.Trim();
        string ext = trimmed.StartsWith('.') && trimmed.IndexOfAny(['/', '\\']) < 0
            ? trimmed.ToLowerInvariant()
            : Path.GetExtension(SafeFileName(trimmed)).ToLowerInvariant();

        return ext switch
        {
            ".docx" => ArtifactFormatters.DocxMediaType,
            ".xlsx" => ArtifactFormatters.XlsxMediaType,
            ".pptx" => ArtifactFormatters.PptxMediaType,
            _ => null
        };
    }

    public static bool IsValidOfficeOpenXmlPayload(string? extOrMediaType, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 22 || bytes[0] != 0x50 || bytes[1] != 0x4B || bytes[2] != 0x03 || bytes[3] != 0x04)
            return false;

        string norm = (extOrMediaType ?? "").Trim().ToLowerInvariant();
        string? requiredPart = norm switch
        {
            ".docx" or ArtifactFormatters.DocxMediaType => "word/document.xml",
            ".xlsx" or ArtifactFormatters.XlsxMediaType => "xl/workbook.xml",
            ".pptx" or ArtifactFormatters.PptxMediaType => "ppt/presentation.xml",
            _ => TryGetOfficeOpenXmlMediaType(norm) switch
            {
                ArtifactFormatters.DocxMediaType => "word/document.xml",
                ArtifactFormatters.XlsxMediaType => "xl/workbook.xml",
                ArtifactFormatters.PptxMediaType => "ppt/presentation.xml",
                _ => null
            }
        };

        if (requiredPart is null)
            return false;

        try
        {
            using var ms = new MemoryStream(bytes.ToArray(), writable: false);
            using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
            bool hasContentTypes = zip.Entries.Any(static e => string.Equals(e.FullName, "[Content_Types].xml", StringComparison.OrdinalIgnoreCase));
            bool hasMainPart = zip.Entries.Any(e => string.Equals(e.FullName.TrimStart('/'), requiredPart, StringComparison.OrdinalIgnoreCase));
            return hasContentTypes && hasMainPart;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryDecodeUtf16BomText(ReadOnlySpan<byte> bytes, out string text)
    {
        text = "";
        if (bytes.Length < 2)
            return false;

        UnicodeEncoding? encoding = null;
        if (bytes[0] == 0xFF && bytes[1] == 0xFE)
            encoding = StrictUtf16Le;
        else if (bytes[0] == 0xFE && bytes[1] == 0xFF)
            encoding = StrictUtf16Be;

        if (encoding is null)
            return false;

        ReadOnlySpan<byte> payload = bytes[2..];
        if ((payload.Length & 1) == 1)
            return false;

        try
        {
            string candidate = encoding.GetString(payload);
            foreach (char ch in candidate)
            {
                if (ch == '\0' || (ch < 0x20 && ch is not ('\t' or '\n' or '\r' or '\f')))
                    return false;
            }

            text = candidate;
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    public static string DecodeUtf8Text(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        return StrictUtf8.GetString(bytes);
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#} MiB")
    };

    private static AttachmentValidationResult CreateValidated(string name, string mediaType, ChatAttachmentKind kind, ReadOnlySpan<byte> bytes)
    {
        var copy = bytes.ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(copy));
        return new(new ValidatedAttachment(name, mediaType, kind, copy, hash), null);
    }

    private static string SafeFileName(string pathOrName)
    {
        var name = Path.GetFileName(pathOrName.Trim());
        return string.IsNullOrWhiteSpace(name) ? "attachment" : name;
    }

    private static string UnsupportedImageFormatMessage(string name, string format) =>
        $"“{name}” uses an unsupported image format ({format}). Attach a PNG, JPEG, GIF or WebP image instead.";

    internal static string? DetectSupportedImageMediaType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return "image/png";

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";

        if (bytes.Length >= 6 &&
            bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' &&
            bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a')
            return "image/gif";

        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return "image/webp";

        return null;
    }

    private static bool LooksLikePdf(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 5 &&
        bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F' && bytes[4] == (byte)'-';

    private static bool LooksLikeBmpOrTiff(ReadOnlySpan<byte> bytes) =>
        (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M') ||
        (bytes.Length >= 4 && ((bytes[0] == 0x49 && bytes[1] == 0x49 && bytes[2] == 0x2A && bytes[3] == 0x00) ||
                               (bytes[0] == 0x4D && bytes[1] == 0x4D && bytes[2] == 0x00 && bytes[3] == 0x2A)));

    private static bool LooksLikeSvg(ReadOnlySpan<byte> bytes)
    {
        var probe = bytes[..Math.Min(bytes.Length, 512)];
        if (!TryDecodeUtf8(probe, out var prefix))
            return false;
        var trimmed = prefix.TrimStart();
        return trimmed.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
               (trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) &&
                trimmed.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryDecodeUtf8(ReadOnlySpan<byte> bytes, out string text)
    {
        try
        {
            text = DecodeUtf8Text(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
    }
}

public static class ChatContextInspector
{
    // Anthropic enforces 5 MiB on base64-encoded image strings (5 * 1024 * 1024 / 4 * 3 = 3,932,160 raw bytes).
    public const long AnthropicMaxRawImageBytes = 3_932_160;

    public static ModelCapabilities GetCapabilities(ChatConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Capabilities is { } endpointCaps)
        {
            var baseCaps = GetCapabilities(connection.Provider, connection.Model);
            return new ModelCapabilities(
                SupportsChat: endpointCaps.Text && baseCaps.SupportsChat,
                SupportsImages: endpointCaps.Vision,
                SupportsPdf: endpointCaps.Attachments,
                SupportsTextAttachments: endpointCaps.Attachments,
                MaxContextTokens: baseCaps.MaxContextTokens ?? 128_000,
                MaxImageBytes: endpointCaps.Vision ? ChatAttachmentValidator.MaxImageBytes : 0,
                MaxPdfBytes: endpointCaps.Attachments ? ChatAttachmentValidator.MaxPdfBytes : 0,
                MaxTotalAttachmentBytes: (endpointCaps.Vision || endpointCaps.Attachments) ? 25 * 1024 * 1024 : 0);
        }

        return GetCapabilities(connection.Provider, connection.Model);
    }

    public static ModelCapabilities GetCapabilities(string provider, string model)
    {
        var normalized = (model ?? "").Trim().ToLowerInvariant();
        return provider switch
        {
            "local" => new ModelCapabilities(
                SupportsChat: true,
                SupportsImages: false,
                SupportsPdf: false,
                SupportsTextAttachments: true,
                MaxContextTokens: 16_000,
                MaxImageBytes: 0,
                MaxPdfBytes: 0,
                MaxTotalAttachmentBytes: 2 * 1024 * 1024),

            "openai" => GetOpenAiCapabilities(normalized),
            "codex" => new ModelCapabilities(
                SupportsChat: true,
                SupportsImages: true,
                SupportsPdf: false,
                SupportsTextAttachments: true,
                MaxContextTokens: 200_000,
                MaxImageBytes: ChatAttachmentValidator.MaxImageBytes,
                MaxPdfBytes: 0,
                MaxTotalAttachmentBytes: 25 * 1024 * 1024),
            "anthropic" => GetAnthropicCapabilities(normalized),
            "gemini" => GetGeminiCapabilities(normalized),
            "deepseek" => GetDeepSeekCapabilities(normalized),
            "grok" => GetGrokCapabilities(normalized),

            "compatible" => new ModelCapabilities(
                SupportsChat: true,
                SupportsImages: false,
                SupportsPdf: false,
                SupportsTextAttachments: false,
                MaxContextTokens: 128_000,
                MaxImageBytes: 0,
                MaxPdfBytes: 0,
                MaxTotalAttachmentBytes: 0),

            _ => new ModelCapabilities(
                SupportsChat: true,
                SupportsImages: false,
                SupportsPdf: false,
                SupportsTextAttachments: true,
                MaxContextTokens: 128_000,
                MaxImageBytes: 0,
                MaxPdfBytes: 0,
                MaxTotalAttachmentBytes: 5 * 1024 * 1024)
        };
    }

    public static ChatContextEvaluation Evaluate(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> completedHistory,
        string draftText,
        IReadOnlyList<ChatAttachment> draftAttachments)
    {
        if (connection.Provider != "local" && string.IsNullOrWhiteSpace(connection.Model))
        {
            var placeholder = GetCapabilities(connection with { Model = "default" });
            return new ChatContextEvaluation(placeholder, 0, [], []);
        }

        var capabilities = GetCapabilities(connection);
        var blocking = new List<string>();
        var omitted = new List<OmittedAttachmentNotice>();

        if (!capabilities.SupportsChat)
        {
            blocking.Add($"“{connection.Model}” is not a chat response model. Choose a chat-capable model before sending.");
            return new ChatContextEvaluation(capabilities, 0, blocking, omitted);
        }

        if (draftAttachments.Count > ChatAttachmentValidator.MaxAttachmentsPerTurn)
        {
            blocking.Add($"Attach at most {ChatAttachmentValidator.MaxAttachmentsPerTurn} files per message.");
        }

        long outboundBytes = 0;
        foreach (var attachment in draftAttachments)
        {
            if (CheckAttachmentCompatibility(connection, capabilities, attachment) is { } issue)
                blocking.Add(issue);
            else
                outboundBytes += EffectiveWireAttachmentBytes(attachment);
        }

        foreach (var turn in completedHistory)
        {
            foreach (var attachment in turn.Attachments)
            {
                if (CheckAttachmentCompatibility(connection, capabilities, attachment) is { } reason)
                    omitted.Add(new OmittedAttachmentNotice(turn.Id, attachment, reason));
                else
                    outboundBytes += EffectiveWireAttachmentBytes(attachment);
            }
        }

        if (capabilities.MaxTotalAttachmentBytes > 0 && outboundBytes > capabilities.MaxTotalAttachmentBytes)
        {
            blocking.Add(
                $"Combined attachments ({ChatAttachmentValidator.FormatSize(outboundBytes)}) exceed {ProviderLabel(connection.Provider)}’s {ChatAttachmentValidator.FormatSize(capabilities.MaxTotalAttachmentBytes)} request limit.");
        }

        var estimatedTokens = EstimateTokens(completedHistory, capabilities, connection, draftText, draftAttachments);
        if (capabilities.MaxContextTokens is { } maxTokens && estimatedTokens > maxTokens)
        {
            blocking.Add(
                $"Estimated context (~{estimatedTokens:N0} tokens, local estimate) exceeds {ModelLabel(connection)}’s {maxTokens:N0}-token limit. Shorten the conversation, remove large inputs, or choose a larger-context model.");
        }

        return new ChatContextEvaluation(capabilities, estimatedTokens, blocking, omitted);
    }

    public static IReadOnlyList<ChatTurn> PrepareHistory(ChatConnection connection, IReadOnlyList<ChatTurn> promptHistory)
    {
        var capabilities = GetCapabilities(connection);
        var adjusted = new List<ChatTurn>(promptHistory.Count);
        foreach (var turn in promptHistory)
        {
            if (turn.Attachments.Count == 0)
            {
                adjusted.Add(turn);
                continue;
            }

            var accepted = new List<ChatAttachment>(turn.Attachments.Count);
            var omittedNames = new List<string>();
            foreach (var attachment in turn.Attachments)
            {
                if (CheckAttachmentCompatibility(connection, capabilities, attachment) is null)
                    accepted.Add(attachment);
                else
                    omittedNames.Add($"{attachment.FileName} ({attachment.MediaType})");
            }

            if (omittedNames.Count == 0)
            {
                adjusted.Add(turn);
                continue;
            }

            var note = $"[Omitted earlier attachment: {string.Join(", ", omittedNames)}]";
            var updatedText = string.IsNullOrEmpty(turn.Text) ? note : $"{turn.Text}\n\n{note}";
            adjusted.Add(turn with { Text = updatedText, Attachments = new AttachmentList(accepted) });
        }

        return adjusted;
    }

    public static string? CheckAttachmentCompatibility(
        ChatConnection connection,
        ModelCapabilities capabilities,
        ChatAttachment attachment)
    {
        return attachment.Kind switch
        {
            ChatAttachmentKind.Image when !capabilities.SupportsImages =>
                connection.Provider == "local"
                    ? $"Local demo cannot inspect image “{attachment.FileName}”. Choose a vision-capable OpenAI or Anthropic model or remove the image."
                    : $"“{connection.Model}” does not accept image inputs (“{attachment.FileName}”). Switch to a vision-capable model or remove the image.",

            ChatAttachmentKind.Image when attachment.MediaType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp") =>
                $"“{attachment.FileName}” uses an unsupported image format ({attachment.MediaType}). Attach a PNG, JPEG, GIF or WebP image.",

            ChatAttachmentKind.Image when attachment.ByteLength > capabilities.MaxImageBytes =>
                $"“{attachment.FileName}” ({ChatAttachmentValidator.FormatSize(attachment.ByteLength)}) exceeds {ProviderLabel(connection.Provider)}’s {ChatAttachmentValidator.FormatSize(capabilities.MaxImageBytes)} per-image limit.",

            ChatAttachmentKind.Pdf when !capabilities.SupportsPdf =>
                connection.Provider == "local"
                    ? $"Local demo cannot read PDF “{attachment.FileName}”. Choose a PDF-capable OpenAI or Anthropic model or remove the PDF."
                    : $"“{connection.Model}” does not accept PDF documents (“{attachment.FileName}”). Switch to a PDF-capable model or remove the PDF.",

            ChatAttachmentKind.Pdf when attachment.ByteLength > capabilities.MaxPdfBytes =>
                $"“{attachment.FileName}” ({ChatAttachmentValidator.FormatSize(attachment.ByteLength)}) exceeds {ProviderLabel(connection.Provider)}’s {ChatAttachmentValidator.FormatSize(capabilities.MaxPdfBytes)} PDF limit.",

            ChatAttachmentKind.Text when ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType) && !capabilities.SupportsChat =>
                $"“{ModelLabel(connection)}” does not accept chat inputs (“{attachment.FileName}”).",

            ChatAttachmentKind.Text when ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType) && attachment.ByteLength > ChatAttachmentValidator.MaxDocumentBytes =>
                $"“{attachment.FileName}” ({ChatAttachmentValidator.FormatSize(attachment.ByteLength)}) exceeds Kittex’s 20 MiB document attachment limit.",

            ChatAttachmentKind.Text when ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType) =>
                null,

            ChatAttachmentKind.Text when !capabilities.SupportsTextAttachments =>
                $"“{ModelLabel(connection)}” does not accept text file attachments (“{attachment.FileName}”).",

            ChatAttachmentKind.Text when attachment.ByteLength > ChatAttachmentValidator.MaxTextBytes =>
                $"“{attachment.FileName}” ({ChatAttachmentValidator.FormatSize(attachment.ByteLength)}) exceeds Kittex’s 1 MiB text attachment limit.",

            _ => null
        };
    }

    public static long EstimateHistoryTokens(IReadOnlyList<ChatTurn> history)
    {
        long total = 0;
        foreach (var turn in history)
        {
            total += EstimateTextTokens(turn.Text) + 4;
            foreach (var attachment in turn.Attachments)
                total += EstimateAttachmentTokens(attachment);
        }

        return total;
    }

    private static long EstimateTokens(
        IReadOnlyList<ChatTurn> history,
        ModelCapabilities capabilities,
        ChatConnection connection,
        string draftText,
        IReadOnlyList<ChatAttachment> draftAttachments)
    {
        long total = 0;
        foreach (var turn in history)
        {
            total += EstimateTextTokens(turn.Text) + 4;
            foreach (var attachment in turn.Attachments)
            {
                if (CheckAttachmentCompatibility(connection, capabilities, attachment) is null)
                    total += EstimateAttachmentTokens(attachment);
                else
                    total += 12;
            }
        }

        if (!string.IsNullOrEmpty(draftText) || draftAttachments.Count > 0)
        {
            total += EstimateTextTokens(draftText) + 4;
            foreach (var attachment in draftAttachments)
            {
                if (CheckAttachmentCompatibility(connection, capabilities, attachment) is null)
                    total += EstimateAttachmentTokens(attachment);
            }
        }

        return total;
    }

    private static long EstimateTextTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (Encoding.UTF8.GetByteCount(text) + 3L) / 4L;

    private static long EffectiveWireAttachmentBytes(ChatAttachment attachment) =>
        ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType)
            ? Math.Min(attachment.ByteLength, 64 * 1024L)
            : attachment.ByteLength;

    private static long EstimateAttachmentTokens(ChatAttachment attachment) => attachment.Kind switch
    {
        ChatAttachmentKind.Image => 1_100,
        ChatAttachmentKind.Pdf => Math.Clamp((attachment.ByteLength + 119L) / 120L, 500L, 32_000L),
        ChatAttachmentKind.Text when ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType) =>
            Math.Clamp((attachment.ByteLength + 119L) / 120L, 250L, 12_000L),
        ChatAttachmentKind.Text => (attachment.ByteLength + 3L) / 4L + 12L,
        _ => 100
    };

    private static ModelCapabilities GetOpenAiCapabilities(string model)
    {
        if (model.StartsWith("dall-e", StringComparison.Ordinal) ||
            model.StartsWith("whisper", StringComparison.Ordinal) ||
            model.StartsWith("tts-", StringComparison.Ordinal) ||
            model.EndsWith("-tts", StringComparison.Ordinal) ||
            model.EndsWith("-transcribe", StringComparison.Ordinal) ||
            model.Contains("embedding", StringComparison.Ordinal) ||
            model.Contains("moderation", StringComparison.Ordinal) ||
            model.StartsWith("sora", StringComparison.Ordinal) ||
            model is "babbage-002" or "davinci-002")
        {
            return new ModelCapabilities(false, false, false, false, null, 0, 0, 0);
        }

        if (model is "gpt-4" or "gpt-4-0314" or "gpt-4-0613")
        {
            return new ModelCapabilities(true, false, false, true, 8_192, 0, 0, 5 * 1024 * 1024);
        }

        if (model.StartsWith("gpt-4-32k", StringComparison.Ordinal))
        {
            return new ModelCapabilities(true, false, false, true, 32_768, 0, 0, 5 * 1024 * 1024);
        }

        if (model.StartsWith("gpt-3.5", StringComparison.Ordinal))
        {
            return new ModelCapabilities(true, false, false, true, 16_385, 0, 0, 5 * 1024 * 1024);
        }

        if (model.StartsWith("o1-mini", StringComparison.Ordinal))
        {
            return new ModelCapabilities(true, false, false, true, 128_000, 0, 0, 10 * 1024 * 1024);
        }

        if (model.StartsWith("o3-mini", StringComparison.Ordinal) ||
            model.Contains("-text", StringComparison.Ordinal))
        {
            return new ModelCapabilities(true, false, false, true, 200_000, 0, 0, 10 * 1024 * 1024);
        }

        if (model.StartsWith("gpt-4-turbo", StringComparison.Ordinal) ||
            model.StartsWith("gpt-4-vision", StringComparison.Ordinal) ||
            model.StartsWith("gpt-4-1106-vision", StringComparison.Ordinal))
        {
            return new ModelCapabilities(true, true, false, true, 128_000, ChatAttachmentValidator.MaxImageBytes, 0, 25 * 1024 * 1024);
        }

        long contextTokens = model switch
        {
            _ when model.StartsWith("gpt-4.1", StringComparison.Ordinal) => 1_000_000,
            _ when model.StartsWith("gpt-5", StringComparison.Ordinal) => 400_000,
            _ when model.StartsWith("o1", StringComparison.Ordinal) ||
                   model.StartsWith("o3", StringComparison.Ordinal) ||
                   model.StartsWith("o4", StringComparison.Ordinal) => 200_000,
            _ => 128_000
        };

        return new ModelCapabilities(
            SupportsChat: true,
            SupportsImages: true,
            SupportsPdf: true,
            SupportsTextAttachments: true,
            MaxContextTokens: contextTokens,
            MaxImageBytes: ChatAttachmentValidator.MaxImageBytes,
            MaxPdfBytes: ChatAttachmentValidator.MaxPdfBytes,
            MaxTotalAttachmentBytes: 25 * 1024 * 1024);
    }

    private static ModelCapabilities GetAnthropicCapabilities(string model)
    {
        if (model.StartsWith("claude-1", StringComparison.Ordinal) ||
            model.StartsWith("claude-2", StringComparison.Ordinal) ||
            model.StartsWith("claude-instant", StringComparison.Ordinal) ||
            model.Contains("-text", StringComparison.Ordinal))
        {
            return new ModelCapabilities(true, false, false, true, 100_000, 0, 0, 5 * 1024 * 1024);
        }

        if (model.StartsWith("claude-3-haiku", StringComparison.Ordinal) ||
            model.StartsWith("claude-3-opus", StringComparison.Ordinal) ||
            model.StartsWith("claude-3-sonnet", StringComparison.Ordinal))
        {
            return new ModelCapabilities(
                SupportsChat: true,
                SupportsImages: true,
                SupportsPdf: false,
                SupportsTextAttachments: true,
                MaxContextTokens: 200_000,
                MaxImageBytes: AnthropicMaxRawImageBytes,
                MaxPdfBytes: 0,
                MaxTotalAttachmentBytes: 20 * 1024 * 1024);
        }

        return new ModelCapabilities(
            SupportsChat: true,
            SupportsImages: true,
            SupportsPdf: true,
            SupportsTextAttachments: true,
            MaxContextTokens: 200_000,
            MaxImageBytes: AnthropicMaxRawImageBytes,
            MaxPdfBytes: ChatAttachmentValidator.MaxPdfBytes,
            MaxTotalAttachmentBytes: 24 * 1024 * 1024);
    }

    private static ModelCapabilities GetGeminiCapabilities(string model)
    {
        if (model.Contains("embedding", StringComparison.Ordinal) ||
            model.StartsWith("imagen", StringComparison.Ordinal) ||
            model.StartsWith("veo", StringComparison.Ordinal))
        {
            return new ModelCapabilities(false, false, false, false, null, 0, 0, 0);
        }

        return new ModelCapabilities(
            SupportsChat: true,
            SupportsImages: true,
            SupportsPdf: true,
            SupportsTextAttachments: true,
            MaxContextTokens: 1_000_000,
            MaxImageBytes: ChatAttachmentValidator.MaxImageBytes,
            MaxPdfBytes: ChatAttachmentValidator.MaxPdfBytes,
            MaxTotalAttachmentBytes: 25 * 1024 * 1024);
    }

    private static ModelCapabilities GetDeepSeekCapabilities(string model) => new(
        SupportsChat: !model.Contains("embedding", StringComparison.Ordinal),
        SupportsImages: false,
        SupportsPdf: false,
        SupportsTextAttachments: true,
        MaxContextTokens: 128_000,
        MaxImageBytes: 0,
        MaxPdfBytes: 0,
        MaxTotalAttachmentBytes: 5 * 1024 * 1024);

    private static ModelCapabilities GetGrokCapabilities(string model)
    {
        if (model.Contains("imagine", StringComparison.Ordinal) ||
            model.Contains("image-gen", StringComparison.Ordinal) ||
            model.Contains("embedding", StringComparison.Ordinal))
        {
            return new ModelCapabilities(false, false, false, false, null, 0, 0, 0);
        }

        bool supportsVision = model.Contains("vision", StringComparison.Ordinal) ||
                              model.StartsWith("grok-4", StringComparison.Ordinal);

        return new ModelCapabilities(
            SupportsChat: true,
            SupportsImages: supportsVision,
            SupportsPdf: false,
            SupportsTextAttachments: true,
            MaxContextTokens: 131_072,
            MaxImageBytes: supportsVision ? ChatAttachmentValidator.MaxImageBytes : 0,
            MaxPdfBytes: 0,
            MaxTotalAttachmentBytes: supportsVision ? 20 * 1024 * 1024 : 5 * 1024 * 1024);
    }

    private static string ProviderLabel(string provider) => provider switch
    {
        "openai" => "OpenAI API",
        "anthropic" => "Anthropic API",
        "gemini" => "Gemini API",
        "deepseek" => "DeepSeek API",
        "grok" => "xAI Grok API",
        "compatible" => "Compatible endpoint",
        "codex" => "Codex session",
        "claude-code" => "Claude Code",
        _ => "Local demo"
    };

    private static string ModelLabel(ChatConnection connection) =>
        connection.Provider == "local" ? "Local demo" : connection.Model;
}
