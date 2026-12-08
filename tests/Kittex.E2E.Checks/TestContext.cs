using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kittex.E2E.Checks;

public sealed record E2ETestCase(
    string Id,
    int Tier,
    IReadOnlyList<string> Features,
    string Description,
    Func<TestContext, Task> ExecuteAsync);

public sealed class TestAssertionException(string message) : Exception(message);

public static class JsonWire
{
    public static string NormalizeKey(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        Span<char> buffer = raw.Length <= 128 ? stackalloc char[raw.Length] : new char[raw.Length];
        var len = 0;
        foreach (var ch in raw)
        {
            if (ch is '-' or '_' or ' ')
            {
                continue;
            }

            buffer[len++] = char.ToLowerInvariant(ch);
        }

        return new string(buffer[..len]);
    }

    public static bool TokenEquals(string? actual, string expected) =>
        !string.IsNullOrWhiteSpace(actual) &&
        string.Equals(NormalizeKey(actual), NormalizeKey(expected), StringComparison.Ordinal);

    public static bool IsSnakeCaseCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        if (code[0] is < 'a' or > 'z')
        {
            return false;
        }

        foreach (var ch in code)
        {
            var valid = ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_';
            if (!valid)
            {
                return false;
            }
        }

        return !code.Contains("__", StringComparison.Ordinal) && !code.EndsWith('_');
    }

    public static bool TryGetProp(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        var target = NormalizeKey(name);
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(NormalizeKey(prop.Name), target, StringComparison.Ordinal))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public static bool TryGetProp(JsonElement obj, ReadOnlySpan<string> names, out JsonElement value)
    {
        foreach (var name in names)
        {
            if (TryGetProp(obj, name, out value))
            {
                return true;
            }
        }

        value = default;
        return false;
    }

    public static string? GetString(JsonElement obj, params ReadOnlySpan<string> names)
    {
        if (!TryGetProp(obj, names, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => prop.ToString()
        };
    }

    public static bool? GetBool(JsonElement obj, params ReadOnlySpan<string> names)
    {
        if (!TryGetProp(obj, names, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(prop.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    public static int? GetInt32(JsonElement obj, params ReadOnlySpan<string> names)
    {
        if (!TryGetProp(obj, names, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static long? GetInt64(JsonElement obj, params ReadOnlySpan<string> names)
    {
        if (!TryGetProp(obj, names, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static double? GetDouble(JsonElement obj, params ReadOnlySpan<string> names)
    {
        if (!TryGetProp(obj, names, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static IReadOnlyList<JsonElement> GetArray(JsonElement obj, params ReadOnlySpan<string> names)
    {
        if (!TryGetProp(obj, names, out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<JsonElement>();
        foreach (var el in prop.EnumerateArray())
        {
            items.Add(el);
        }

        return items;
    }

    public static IReadOnlyList<string> ExtractStringsOrSubProps(
        IReadOnlyList<JsonElement> items,
        params ReadOnlySpan<string> objectPropNames)
    {
        var results = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrEmpty(s))
                {
                    results.Add(s);
                }
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                var nested = GetString(item, objectPropNames);
                if (!string.IsNullOrEmpty(nested))
                {
                    results.Add(nested);
                }
            }
        }

        return results;
    }

    public static JsonElement UnwrapObject(JsonElement obj, params ReadOnlySpan<string> wrapperNames)
    {
        if (TryGetProp(obj, wrapperNames, out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            return nested;
        }

        return obj;
    }
}

public static class BinaryFixtures
{
    // Canonical 67-byte 1x1 transparent RGBA PNG (valid CRC32 & Adler32)
    public static ReadOnlySpan<byte> Png1x1 =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    // Canonical 43-byte 1x1 GIF89a
    public static ReadOnlySpan<byte> Gif1x1 =>
    [
        0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00,
        0x01, 0x00, 0x80, 0x00, 0x00, 0xFF, 0xFF, 0xFF,
        0x00, 0x00, 0x00, 0x21, 0xF9, 0x04, 0x01, 0x00,
        0x00, 0x00, 0x00, 0x2C, 0x00, 0x00, 0x00, 0x00,
        0x01, 0x00, 0x01, 0x00, 0x00, 0x02, 0x02, 0x44,
        0x01, 0x00, 0x3B
    ];

    // Valid 62-byte 2x1 24-bit uncompressed BMP (width = 2, height = 1)
    public static ReadOnlySpan<byte> Bmp2x1 =>
    [
        0x42, 0x4D, 0x3E, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x36, 0x00, 0x00, 0x00, 0x28, 0x00,
        0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x01, 0x00,
        0x00, 0x00, 0x01, 0x00, 0x18, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x08, 0x00, 0x00, 0x00, 0x13, 0x0B,
        0x00, 0x00, 0x13, 0x0B, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF,
        0xFF, 0x00, 0x80, 0xFF, 0x00, 0x00
    ];

    // Valid 44-byte 1x1 RIFF WEBP VP8 keyframe (RIFF size=36, VP8 size=24, magic 9D 01 2A, 1x1)
    public static ReadOnlySpan<byte> Webp1x1 =>
    [
        0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00,
        0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x38, 0x20,
        0x18, 0x00, 0x00, 0x00, 0x30, 0x01, 0x00, 0x9D,
        0x01, 0x2A, 0x01, 0x00, 0x01, 0x00, 0x02, 0x00,
        0x34, 0x25, 0xA4, 0x00, 0x03, 0x70, 0x00, 0xFE,
        0xFB, 0x94, 0x00, 0x00
    ];

    // Valid 160-byte 1x1 baseline JFIF/DCT JPEG (SOI + APP0 + DQT + SOF0 1x1 + DHT DC/AC + SOS + EOI)
    public static ReadOnlySpan<byte> Jpeg1x1 =>
    [
        0xFF, 0xD8,
        0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x01, 0x00, 0x48, 0x00, 0x48, 0x00, 0x00,
        0xFF, 0xDB, 0x00, 0x43, 0x00,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01, 0x01, 0x11, 0x00,
        0xFF, 0xC4, 0x00, 0x14, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0xFF, 0xC4, 0x00, 0x14, 0x10, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00,
        0x3F,
        0xFF, 0xD9
    ];

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string ComputeFileSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }
}

public sealed record ParsedChecklist(
    string TaskCountText,
    string MilestoneCountText,
    int ProgressValue,
    int ProgressMax,
    IReadOnlyDictionary<string, bool> Checkboxes,
    IReadOnlyDictionary<string, string> MilestoneSummaryCounts);

public static partial class ChecklistAuditor
{
    public static readonly IReadOnlyList<string> ExpectedCheckedTaskIds =
    [
        // M0 (7/7)
        "m0-solution", "m0-window", "m0-lock", "m0-plan", "m0-bundle", "m0-release", "m0-publish",
        // M1 (14/15)
        "m1-ci", "m1-types", "m1-fixture", "m1-profile", "m1-history", "m1-composer",
        "m1-recovery", "m1-manage", "m1-message-actions", "m1-offline", "m1-vault",
        "m1-responses", "m1-diagnostics", "m1-accept",
        // M2 (12/12)
        "m2-anthropic", "m2-profiles", "m2-catalog", "m2-identity", "m2-switch", "m2-attachments",
        "m2-usage", "m2-limits", "m2-billing", "m2-stream-tests", "m2-context-tests", "m2-accept",
        // M3 verified (5/12)
        "m3-codex-login", "m3-codex-session", "m3-client-status", "m3-custom", "m3-overlap",
        // M4 verified (14/14)
        "m4-projects", "m4-explorer", "m4-file-actions", "m4-import", "m4-library", "m4-revisions",
        "m4-preview", "m4-annotations", "m4-search", "m4-scope", "m4-manage-memory", "m4-outbound",
        "m4-accept", "m4-library-trial",
        // M5 verified (30/30)
        "m5-plan", "m5-journal", "m5-reads", "m5-grants", "m5-diff", "m5-commit",
        "m5-command", "m5-cancel", "m5-approvals", "m5-resume", "m5-mode-switch", "m5-accept",
        "m5-ux-spec", "m5-agent-loop", "m5-autonomy-modes", "m5-activity-stream", "m5-subagents",
        "m5-tree-panel", "m5-changes-panel", "m5-version-diff", "m5-terminal-panel", "m5-agent-accept",
        "m5-tasks-popover", "m5-composer-model-thinking", "m5-composer-plus-notices",
        "m5-contextual-inspector", "m5-inspector-scaling",
        "m5-inspector-splitter-layout", "m5-continuous-approval-resume", "m5-stream-chronology-grouping",
        // M6 verified (22/22)
        "m6-engines", "m6-worker", "m6-ingest", "m6-agent-tools", "m6-text",
        "m6-docx-create", "m6-docx-edit", "m6-xlsx-create", "m6-xlsx-edit",
        "m6-pptx-create", "m6-pptx-edit", "m6-pdf-create", "m6-pdf-edit",
        "m6-preview-menu", "m6-preview-interact", "m6-compare", "m6-accept",
        "m6-markdown-ast-layout", "m6-pdf-tables-typography", "m6-preview-vector-canvas",
        "m6-preview-clean-toolbar", "m6-artifact-stream-polish",
        // M7 verified (10/10)
        "m7-stdio", "m7-http", "m7-discover", "m7-invoke", "m7-manifest",
        "m7-host", "m7-oauth", "m7-read", "m7-write", "m7-accept",
        // M8 verified (15/15)
        "m8-browser-session", "m8-browser-agent", "m8-browser-takeover",
        "m8-computer-skill", "m8-accessibility-uia", "m8-screen-capture",
        "m8-host-files", "m8-powershell", "m8-ux-controls", "m8-safety-boundaries",
        "m8-voice-input", "m8-accept",
        "m8-preview-viewport-scale", "m8-takeover-clarity", "m8-session-grant-dedup",
        // M9 visual polish, craft, performance & accessibility verified (20/29)
        "m9-visual-consistency", "m9-visual-controls", "m9-visual-shell-navigation", "m9-visual-stream-markdown",
        "m9-visual-composer", "m9-visual-details", "m9-visual-accents", "m9-visual-review",
        "m9-visual-concentric-pills", "m9-visual-botanical-variety", "m9-visual-vines-petals-cats",
        "m9-visual-diagnostics-icons", "m9-visual-serif-typography", "m9-visual-markdown-selection",
        "m9-launch", "m9-idle", "m9-latency", "m9-files", "m9-soak", "m9-a11y",
        // M10 installer, encrypted remote control & Ubuntu companion verified (8/8)
        "m10-tls-transport", "m10-isolated-store", "m10-remote-api-sse", "m10-windows-installer",
        "m10-remote-viewer-ui", "m10-web-console", "m10-ubuntu-client", "m10-verification"
    ];

    public static readonly IReadOnlyList<string> ExpectedUncheckedTaskIds =
    [
        // M1 hardware (1)
        "m1-baseline",
        // M3 live/account/matrix (7)
        "m3-claude-handoff", "m3-gemini", "m3-deepseek",
        "m3-grok", "m3-matrix", "m3-lifecycle", "m3-accept",
        // M9 recovery, packaging & stable release (9)
        "m9-migration", "m9-notices", "m9-installer", "m9-updates", "m9-compatibility",
        "m9-channels", "m9-platform-scope", "m9-accept", "m9-stable"
    ];

    public static readonly IReadOnlyDictionary<string, (int Checked, int Total)> ExpectedMilestoneCounts =
        new Dictionary<string, (int Checked, int Total)>(StringComparer.OrdinalIgnoreCase)
        {
            ["m0"] = (7, 7),
            ["m1"] = (14, 15),
            ["m2"] = (12, 12),
            ["m3"] = (5, 12),
            ["m4"] = (14, 14),
            ["m5"] = (30, 30),
            ["m6"] = (22, 22),
            ["m7"] = (10, 10),
            ["m8"] = (15, 15),
            ["m9"] = (20, 29),
            ["m10"] = (8, 8)
        };

    [GeneratedRegex(@"<strong[^>]*\bid=""task-count""[^>]*>(?<text>[^<]+)</strong>", RegexOptions.IgnoreCase)]
    private static partial Regex TaskCountRegex();

    [GeneratedRegex(@"<span[^>]*\bid=""milestone-count""[^>]*>(?<text>[^<]+)</span>", RegexOptions.IgnoreCase)]
    private static partial Regex MilestoneCountRegex();

    [GeneratedRegex(@"<progress[^>]*\bid=""progress""[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ProgressTagRegex();

    [GeneratedRegex(@"\bvalue=""(?<val>\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ValueAttrRegex();

    [GeneratedRegex(@"\bmax=""(?<max>\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex MaxAttrRegex();

    [GeneratedRegex(@"<input\b[^>]*\btype=""checkbox""[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex CheckboxInputRegex();

    [GeneratedRegex(@"\bid=""(?<id>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex IdAttrRegex();

    [GeneratedRegex(@"=\s*(?:""[^""]*""|'[^']*')", RegexOptions.IgnoreCase)]
    private static partial Regex QuotedAttrValueRegex();

    [GeneratedRegex(@"(?:^|\s)checked(?:\s|=|/|>|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CheckedAttrRegex();

    [GeneratedRegex(@"<details[^>]*\bid=""(?<mid>m\d+)""[^>]*>\s*<summary>.*?<span[^>]*\bclass=""count""[^>]*>(?<count>[^<]+)</span>.*?</summary>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MilestoneSummaryRegex();

    public static ParsedChecklist ParseChecklistFile(string htmlFilePath) =>
        ParseChecklistHtml(File.ReadAllText(htmlFilePath, Encoding.UTF8));

    public static ParsedChecklist ParseChecklistHtml(string html)
    {
        var taskCountText = TaskCountRegex().Match(html).Groups["text"].Value.Trim();
        var milestoneCountText = MilestoneCountRegex().Match(html).Groups["text"].Value.Trim();

        var progressTag = ProgressTagRegex().Match(html).Value;
        _ = int.TryParse(ValueAttrRegex().Match(progressTag).Groups["val"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var progressVal);
        _ = int.TryParse(MaxAttrRegex().Match(progressTag).Groups["max"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var progressMax);

        var checkboxes = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (Match match in CheckboxInputRegex().Matches(html))
        {
            var tag = match.Value;
            var idMatch = IdAttrRegex().Match(tag);
            if (!idMatch.Success)
            {
                continue;
            }

            var id = idMatch.Groups["id"].Value;
            var tagWithoutQuotedValues = QuotedAttrValueRegex().Replace(tag, string.Empty);
            var isChecked = CheckedAttrRegex().IsMatch(tagWithoutQuotedValues);
            checkboxes[id] = isChecked;
        }

        var milestoneCounts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in MilestoneSummaryRegex().Matches(html))
        {
            milestoneCounts[match.Groups["mid"].Value] = match.Groups["count"].Value.Trim();
        }

        return new ParsedChecklist(
            taskCountText,
            milestoneCountText,
            progressVal,
            progressMax,
            checkboxes,
            milestoneCounts);
    }
}

public sealed class TestContext : IAsyncDisposable
{
    private readonly List<LoopbackOpenAiServer> _servers = [];
    private readonly IReadOnlyList<string>? _prefixArgs;
    private CliBatchSession? _batchSession;
    private bool _disposed;

    public TestContext(
        string testId,
        string targetExe,
        string repoRoot,
        TimeSpan commandTimeout,
        IReadOnlyList<string>? prefixArgs = null)
    {
        TestId = testId;
        TargetExe = targetExe;
        RepoRoot = repoRoot;
        CommandTimeout = commandTimeout;
        _prefixArgs = prefixArgs;

        var safeId = Regex.Replace(testId, @"[^A-Za-z0-9_-]", "_");
        TempRoot = Path.Combine(Path.GetTempPath(), $"kittex-e2e-{safeId}-{Guid.NewGuid():N}");
        ProfileDir = Path.Combine(TempRoot, "profile");
        WorkspaceDir = Path.Combine(TempRoot, "workspace");
        ExternalDir = Path.Combine(TempRoot, "external");

        Directory.CreateDirectory(ProfileDir);
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(ExternalDir);
    }

    public string TestId { get; }
    public string TargetExe { get; }
    public string RepoRoot { get; }
    public string TempRoot { get; }
    public string ProfileDir { get; }
    public string WorkspaceDir { get; }
    public string ExternalDir { get; }
    public TimeSpan CommandTimeout { get; }
    public int AssertionCount { get; private set; }

    public string CreateSubdirectory(string relativeName)
    {
        var full = Path.Combine(TempRoot, relativeName);
        Directory.CreateDirectory(full);
        return full;
    }

    public LoopbackOpenAiServer StartLoopbackServer()
    {
        var server = new LoopbackOpenAiServer();
        _servers.Add(server);
        return server;
    }

    public string CreateMockClientExe(string folderName, string stdout, string stderr = "", int exitCode = 0) =>
        CliHarness.CreateMockClientExecutable(TempRoot, folderName, stdout, stderr, exitCode);

    public string MockWorkerExe => Program.GetSelfExecutablePath();

    public string ComputeFileSha256Hex(string filePath) => BinaryFixtures.ComputeFileSha256Hex(filePath);

    public (string ExePath, string TracePath) CreateMockCodexAppServerExe(
        string folderName,
        IReadOnlyList<MockCodexApprovalItem> approvals,
        string assistantReply = "Mock Codex Work turn completed.",
        string versionBanner = "codex-cli 9.4.2",
        bool failTurn = false) =>
        CliHarness.CreateMockCodexAppServerExecutable(TempRoot, folderName, approvals, assistantReply, versionBanner, failTurn);

    public static string ResolveWindowsPowerShellExe()
    {
        var sysPs = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        return File.Exists(sysPs) ? sysPs : "powershell.exe";
    }

    public (string CodexExe, string CodexArgsJson, string ReceiptsPath) CreateCodexRpcMockScript(
        string folderName,
        string scenario = "modern_both",
        string replyText = "Codex offline mock turn completed.")
    {
        var dir = CreateSubdirectory(folderName);
        var scriptPath = Path.Combine(dir, "codex_rpc_mock.ps1");
        var receiptsPath = Path.Combine(dir, "rpc_receipts.jsonl");

        const string psScript = """
            param(
                [string]$Scenario = "modern_both",
                [string]$ReceiptsPath = "",
                [string]$ReplyText = "Codex offline mock turn completed.",
                [Parameter(ValueFromRemainingArguments = $true)]
                $ExtraArgs
            )

            $ErrorActionPreference = "Stop"
            $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
            $stdin = [System.IO.StreamReader]::new([Console]::OpenStandardInput(), $utf8NoBom, $false, 4096)
            $stdout = [System.IO.StreamWriter]::new([Console]::OpenStandardOutput(), $utf8NoBom, 4096)
            $stdout.NewLine = "`n"
            $stdout.AutoFlush = $true

            function Send-RpcLine($obj) {
                $json = ConvertTo-Json -InputObject $obj -Compress -Depth 12
                $stdout.WriteLine($json)
                $stdout.Flush()
            }

            function Record-Receipt([string]$reqMethod, $replyObj) {
                if (-not [string]::IsNullOrWhiteSpace($ReceiptsPath)) {
                    $decisionVal = $null
                    if ($null -ne $replyObj -and $null -ne $replyObj.result) {
                        $decisionVal = $replyObj.result.decision
                    }
                    $entry = ConvertTo-Json -InputObject ([ordered]@{
                        method = $reqMethod
                        replyId = $replyObj.id
                        decision = $decisionVal
                    }) -Compress -Depth 6
                    [System.IO.File]::AppendAllText($ReceiptsPath, $entry + "`n", $utf8NoBom)
                }
            }

            function Invoke-ServerApproval($reqId, [string]$reqMethod, $reqParams) {
                Send-RpcLine ([ordered]@{
                    id = $reqId
                    method = $reqMethod
                    params = $reqParams
                })
                while (($respLine = $stdin.ReadLine()) -ne $null) {
                    $respTrim = $respLine.TrimStart([char]0xFEFF).Trim().TrimStart([char]0xFEFF).Trim()
                    if ($respTrim.Length -eq 0) { continue }
                    $respObj = $null
                    try {
                        $respObj = $respTrim | ConvertFrom-Json
                    }
                    catch {
                        continue
                    }
                    if ($null -eq $respObj) { continue }
                    $hasMethod = ($respObj.PSObject.Properties.Match('method').Count -gt 0) -and ($null -ne $respObj.method)
                    if (-not $hasMethod) {
                        Record-Receipt $reqMethod $respObj
                        return $respObj
                    }
                    if ([string]$respObj.method -eq "turn/interrupt") {
                        $intId = $respObj.id
                        if (-not ($intId -is [string])) {
                            $parsedIntId = [int64]0
                            if ([int64]::TryParse([string]$intId, [System.Globalization.NumberStyles]::Integer, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsedIntId)) {
                                $intId = $parsedIntId
                            }
                        }
                        Send-RpcLine ([ordered]@{ id = $intId; result = @{} })
                        return $null
                    }
                }
                return $null
            }

            $activeThreadId = "thr_mock_1"
            $activeTurnId = "turn_mock_1"
            $effectiveCwd = (Get-Location).Path

            while (($line = $stdin.ReadLine()) -ne $null) {
                $trimmed = $line.TrimStart([char]0xFEFF).Trim().TrimStart([char]0xFEFF).Trim()
                if ($trimmed.Length -eq 0) { continue }

                $msg = $null
                try {
                    $msg = $trimmed | ConvertFrom-Json
                }
                catch {
                    continue
                }
                if ($null -eq $msg) { continue }

                $hasId = ($msg.PSObject.Properties.Match('id').Count -gt 0) -and ($null -ne $msg.id)
                $hasMethod = ($msg.PSObject.Properties.Match('method').Count -gt 0) -and ($null -ne $msg.method)
                if (-not $hasMethod) { continue }

                $method = [string]$msg.method
                if (-not $hasId) {
                    continue
                }

                $id = $msg.id
                if (-not ($id -is [string])) {
                    $parsedId = [int64]0
                    if ([int64]::TryParse([string]$id, [System.Globalization.NumberStyles]::Integer, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsedId)) {
                        $id = $parsedId
                    }
                }

                switch ($method) {
                    "initialize" {
                        Send-RpcLine ([ordered]@{
                            id = $id
                            result = [ordered]@{ userAgent = "codex-offline-mock/1.0.0" }
                        })
                    }
                    "account/read" {
                        Send-RpcLine ([ordered]@{
                            id = $id
                            result = [ordered]@{
                                requiresOpenaiAuth = $true
                                account = [ordered]@{ type = "chatgpt"; planType = "plus"; email = "mock@kittex.local" }
                            }
                        })
                    }
                    "model/list" {
                        $idJson = ConvertTo-Json -InputObject $id -Compress
                        $modelListJson = '{"id":' + $idJson + ',"result":{"data":[{"id":"gpt-5-codex","model":"gpt-5-codex","displayName":"GPT-5 Codex","isDefault":true,"inputModalities":["text","image"]}],"nextCursor":null}}'
                        $stdout.WriteLine($modelListJson)
                        $stdout.Flush()
                    }
                    "account/rateLimits/read" {
                        Send-RpcLine ([ordered]@{
                            id = $id
                            result = [ordered]@{
                                ordinaryUsageAllowed = $true
                                rateLimits = [ordered]@{
                                    planType = "plus"
                                    primary = [ordered]@{ usedPercent = 10; windowDurationMins = 300 }
                                    secondary = [ordered]@{ usedPercent = 2; windowDurationMins = 10080 }
                                }
                            }
                        })
                    }
                    "thread/start" {
                        if ($null -ne $msg.params -and -not [string]::IsNullOrWhiteSpace($msg.params.cwd)) {
                            $effectiveCwd = [string]$msg.params.cwd
                        }
                        Send-RpcLine ([ordered]@{
                            id = $id
                            result = [ordered]@{ thread = [ordered]@{ id = $activeThreadId } }
                        })
                    }
                    "turn/start" {
                        if ($null -ne $msg.params -and -not [string]::IsNullOrWhiteSpace($msg.params.threadId)) {
                            $activeThreadId = [string]$msg.params.threadId
                        }
                        if ($null -ne $msg.params -and -not [string]::IsNullOrWhiteSpace($msg.params.cwd)) {
                            $effectiveCwd = [string]$msg.params.cwd
                        }

                        Send-RpcLine ([ordered]@{
                            id = $id
                            result = [ordered]@{ turn = [ordered]@{ id = $activeTurnId; status = "inProgress" } }
                        })

                        if ($Scenario -eq "modern_both") {
                            $null = Invoke-ServerApproval ([int64]9001) "item/commandExecution/requestApproval" ([ordered]@{
                                threadId = $activeThreadId
                                turnId = $activeTurnId
                                itemId = "item_cmd_1"
                                command = "dotnet --info"
                                cwd = $effectiveCwd
                                reason = "Inspect local .NET SDK"
                            })
                            $null = Invoke-ServerApproval "req-file-9002" "item/fileChange/requestApproval" ([ordered]@{
                                threadId = $activeThreadId
                                turnId = $activeTurnId
                                itemId = "item_patch_2"
                                reason = "Apply workspace patch"
                                grantRoot = $effectiveCwd
                            })
                        }
                        elseif ($Scenario -eq "legacy_both") {
                            $null = Invoke-ServerApproval ([int64]9101) "execCommandApproval" ([ordered]@{
                                conversationId = $activeThreadId
                                callId = "call_legacy_cmd_1"
                                command = @("git", "status", "--short")
                                cwd = $effectiveCwd
                                reason = "Legacy git status check"
                            })
                            $null = Invoke-ServerApproval ([int64]9102) "applyPatchApproval" ([ordered]@{
                                conversationId = $activeThreadId
                                callId = "call_legacy_patch_2"
                                cwd = $effectiveCwd
                                reason = "Legacy patch apply"
                                grantRoot = $effectiveCwd
                            })
                        }
                        elseif ($Scenario -eq "modern_file_only") {
                            $null = Invoke-ServerApproval "req-file-decline-1" "item/fileChange/requestApproval" ([ordered]@{
                                threadId = $activeThreadId
                                turnId = $activeTurnId
                                itemId = "item_patch_decline_1"
                                reason = "Propose config overwrite"
                                grantRoot = $effectiveCwd
                            })
                        }

                        if ($Scenario -eq "fail_turn") {
                            Send-RpcLine ([ordered]@{
                                method = "turn/completed"
                                params = [ordered]@{
                                    threadId = $activeThreadId
                                    turn = [ordered]@{
                                        id = $activeTurnId
                                        status = "failed"
                                        items = @()
                                        error = [ordered]@{ message = "Simulated Codex turn failure" }
                                    }
                                }
                            })
                            continue
                        }

                        Send-RpcLine ([ordered]@{
                            method = "item/agentMessage/delta"
                            params = [ordered]@{
                                threadId = $activeThreadId
                                turnId = $activeTurnId
                                itemId = "msg_mock_1"
                                delta = $ReplyText
                            }
                        })
                        Send-RpcLine ([ordered]@{
                            method = "thread/tokenUsage/updated"
                            params = [ordered]@{
                                threadId = $activeThreadId
                                turnId = $activeTurnId
                                tokenUsage = [ordered]@{ last = [ordered]@{ inputTokens = 28; outputTokens = 9 } }
                            }
                        })
                        Send-RpcLine ([ordered]@{
                            method = "turn/completed"
                            params = [ordered]@{
                                threadId = $activeThreadId
                                turnId = $activeTurnId
                                turn = [ordered]@{
                                    id = $activeTurnId
                                    status = "completed"
                                    items = @()
                                    error = $null
                                }
                            }
                        })
                    }
                    "turn/interrupt" {
                        Send-RpcLine ([ordered]@{ id = $id; result = @{} })
                    }
                    default {
                        Send-RpcLine ([ordered]@{ id = $id; result = @{} })
                    }
                }
            }
            """;

        File.WriteAllText(scriptPath, psScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        var psExe = ResolveWindowsPowerShellExe();
        var argsJson = JsonSerializer.Serialize(new[]
        {
            "-NoLogo",
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            scriptPath,
            "-Scenario",
            scenario,
            "-ReceiptsPath",
            receiptsPath,
            "-ReplyText",
            replyText
        });

        return (psExe, argsJson, receiptsPath);
    }

    public async Task<string> CreateProjectAsync(string name, string? rootPath = null, string? instructions = null)
    {
        var data = RequireOk(await BatchAsync("project-create", new Dictionary<string, string?>
        {
            ["name"] = name,
            ["root-path"] = rootPath,
            ["instructions"] = instructions
        }).ConfigureAwait(false), $"project-create '{name}'");
        return NotNullOrWhiteSpace(JsonWire.GetString(data, "id", "projectId"), $"project id for '{name}'");
    }

    public async Task<CliResponse> BatchAsync(
        string command,
        IReadOnlyDictionary<string, string?>? args = null,
        TimeSpan? timeoutOverride = null)
    {
        _batchSession ??= CliHarness.StartBatchSession(TargetExe, ProfileDir, CommandTimeout, _prefixArgs);
        return await _batchSession.SendAsync(command, args, timeoutOverride).ConfigureAwait(false);
    }

    public async Task<CliResponse> SingleAsync(
        string command,
        IReadOnlyDictionary<string, string?>? args = null,
        TimeSpan? timeoutOverride = null)
    {
        await RestartAsync().ConfigureAwait(false);
        return await CliHarness.RunSingleCommandAsync(
            TargetExe,
            ProfileDir,
            command,
            args,
            timeoutOverride ?? CommandTimeout,
            _prefixArgs).ConfigureAwait(false);
    }

    public async Task RestartAsync()
    {
        if (_batchSession is not null)
        {
            await _batchSession.DisposeAsync().ConfigureAwait(false);
            _batchSession = null;
        }
    }

    public void Require(bool condition, string message)
    {
        AssertionCount++;
        if (!condition)
        {
            throw new TestAssertionException($"[{TestId}] Assertion failed: {message}");
        }
    }

    public void Equal<T>(T actual, T expected, string message)
    {
        AssertionCount++;
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
        {
            throw new TestAssertionException(
                $"[{TestId}] {message} — expected '{expected}', got '{actual}'.");
        }
    }

    public void EqualPath(string? actual, string? expected, string message)
    {
        AssertionCount++;
        if (actual is null && expected is null)
        {
            return;
        }

        if (actual is null || expected is null)
        {
            throw new TestAssertionException(
                $"[{TestId}] {message} — expected path '{expected ?? "<null>"}', got '{actual ?? "<null>"}'.");
        }

        var normalizedActual = Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual));
        var normalizedExpected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected));

        if (!string.Equals(normalizedActual, normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            throw new TestAssertionException(
                $"[{TestId}] {message} — expected path '{normalizedExpected}', got '{normalizedActual}'.");
        }
    }

    public void NotEqual<T>(T actual, T unexpected, string message)
    {
        AssertionCount++;
        if (EqualityComparer<T>.Default.Equals(actual, unexpected))
        {
            throw new TestAssertionException(
                $"[{TestId}] {message} — value unexpectedly equaled '{unexpected}'.");
        }
    }

    public string NotNullOrWhiteSpace(string? value, string message)
    {
        AssertionCount++;
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new TestAssertionException($"[{TestId}] {message} — expected non-empty string, got '{value ?? "<null>"}'.");
        }

        return value;
    }

    public void Contains(
        string? haystack,
        string needle,
        string message,
        StringComparison comparison = StringComparison.Ordinal)
    {
        AssertionCount++;
        if (haystack is null || !haystack.Contains(needle, comparison))
        {
            throw new TestAssertionException(
                $"[{TestId}] {message} — expected '{haystack ?? "<null>"}' to contain '{needle}'.");
        }
    }

    public void DoesNotContain(
        string? haystack,
        string needle,
        string message,
        StringComparison comparison = StringComparison.Ordinal)
    {
        AssertionCount++;
        if (haystack is not null && haystack.Contains(needle, comparison))
        {
            throw new TestAssertionException(
                $"[{TestId}] {message} — expected output NOT to contain '{needle}', but it was present.");
        }
    }

    public JsonElement RequireOk(CliResponse response, string context)
    {
        AssertionCount++;
        if (!response.Ok)
        {
            throw new TestAssertionException(
                $"[{TestId}] Expected ok=true for {context}, but got ok=false (code='{response.ErrorCode}', message='{response.ErrorMessage}'). Raw: {response.RawJson}");
        }

        if (response.ExitCode.HasValue && response.ExitCode.Value != 0)
        {
            throw new TestAssertionException(
                $"[{TestId}] Expected exit code 0 for {context}, got {response.ExitCode.Value}.");
        }

        if (response.Data.ValueKind != JsonValueKind.Object)
        {
            throw new TestAssertionException(
                $"[{TestId}] Expected JSON 'data' object for {context}. Raw: {response.RawJson}");
        }

        return response.Data;
    }

    public JsonElement RequireError(CliResponse response, string? expectedExactCode, string context)
    {
        AssertionCount++;
        if (response.Ok)
        {
            throw new TestAssertionException(
                $"[{TestId}] Expected ok=false for {context}, but got ok=true. Raw: {response.RawJson}");
        }

        if (response.ExitCode.HasValue && response.ExitCode.Value != 2)
        {
            throw new TestAssertionException(
                $"[{TestId}] Expected exit code 2 for handled CLI error in {context}, got {response.ExitCode.Value}.");
        }

        if (!JsonWire.IsSnakeCaseCode(response.ErrorCode))
        {
            throw new TestAssertionException(
                $"[{TestId}] Expected valid snake_case error.code for {context}, got '{response.ErrorCode ?? "<null>"}'. Raw: {response.RawJson}");
        }

        if (string.IsNullOrWhiteSpace(response.ErrorMessage))
        {
            throw new TestAssertionException(
                $"[{TestId}] Expected non-empty human-readable error.message for {context}. Raw: {response.RawJson}");
        }

        var code = response.ErrorCode ?? string.Empty;
        var message = response.ErrorMessage;

        if (expectedExactCode is null &&
            (code.Equals("profile_locked", StringComparison.OrdinalIgnoreCase) ||
             code.Equals("database_locked", StringComparison.OrdinalIgnoreCase) ||
             message.Contains(".db.lock", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)))
        {
            throw new TestAssertionException(
                $"[{TestId}] {context} — Unexpected profile/file lock contention error (code='{code}', message='{message}') instead of domain validation error.");
        }

        if (expectedExactCode is not null &&
            !string.Equals(response.ErrorCode, expectedExactCode, StringComparison.Ordinal))
        {
            throw new TestAssertionException(
                $"[{TestId}] Expected error.code == '{expectedExactCode}' for {context}, got '{response.ErrorCode}'. Raw: {response.RawJson}");
        }

        return response.Error;
    }

    public JsonElement RequireErrorOneOf(CliResponse response, ReadOnlySpan<string> allowedCodes, string context)
    {
        var err = RequireError(response, expectedExactCode: null, context);
        var actual = response.ErrorCode ?? string.Empty;
        foreach (var allowed in allowedCodes)
        {
            if (string.Equals(actual, allowed, StringComparison.Ordinal))
            {
                return err;
            }
        }

        throw new TestAssertionException(
            $"[{TestId}] Expected error.code in [{string.Join(", ", allowedCodes.ToArray())}] for {context}, got '{actual}'. Raw: {response.RawJson}");
    }

    public static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static void TryKillProcessById(int pid)
    {
        if (pid <= 0)
        {
            return;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch
        {
        }
    }

    public async Task AssertProcessExitedAsync(int pid, TimeSpan timeout, string context)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsProcessAlive(pid))
            {
                Require(true, $"{context} (PID {pid} exited)");
                return;
            }

            await Task.Delay(40).ConfigureAwait(false);
        }

        Require(!IsProcessAlive(pid), $"{context} — expected PID {pid} to exit within {timeout.TotalMilliseconds:F0} ms");
    }

    public static async Task<int> WaitForPidFileStaticAsync(string pidFile, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (File.Exists(pidFile))
                {
                    using var fs = new FileStream(
                        pidFile,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var text = await reader.ReadToEndAsync().ConfigureAwait(false);
                    if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && pid > 0)
                    {
                        return pid;
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            if (sw.Elapsed >= timeout)
            {
                break;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }

        throw new TestAssertionException(
            $"Timed out after {timeout.TotalMilliseconds:F0} ms waiting for positive PID in '{pidFile}'.");
    }

    public async Task<int> WaitForPidFileAsync(string pidFile, TimeSpan timeout)
    {
        var pid = await WaitForPidFileStaticAsync(pidFile, timeout).ConfigureAwait(false);
        Require(pid > 0, $"PID file '{pidFile}' recorded positive PID {pid}");
        return pid;
    }

    public void CreateDirectoryJunction(string junctionPath, string targetDir)
    {
        CreateDirectoryJunctionStatic(junctionPath, targetDir);
        var attrs = File.GetAttributes(junctionPath);
        Require((attrs & FileAttributes.ReparsePoint) != 0, $"Junction at '{junctionPath}' must carry ReparsePoint attribute.");
    }

    public static void CreateDirectoryJunctionStatic(string junctionPath, string targetDir)
    {
        var fullJunction = Path.GetFullPath(junctionPath);
        var fullTarget = Path.GetFullPath(targetDir);
        Directory.CreateDirectory(Path.GetDirectoryName(fullJunction)!);

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{fullJunction}\" \"{fullTarget}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);
        if (proc.ExitCode != 0 || !Directory.Exists(fullJunction))
        {
            throw new InvalidOperationException(
                $"mklink /J failed (exit={proc.ExitCode}): stdout='{stdout}', stderr='{stderr}'.");
        }
    }

    public void AssertNoPlaintextSecretInDirectory(string rootDir, string secret)
    {
        if (_batchSession is not null)
        {
            _batchSession.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _batchSession = null;
        }

        Require(!string.IsNullOrEmpty(secret), "Secret needle must be non-empty.");
        var utf8Needle = Encoding.UTF8.GetBytes(secret);
        var utf16LeNeedle = Encoding.Unicode.GetBytes(secret);

        var files = Directory.Exists(rootDir)
            ? Directory.GetFiles(rootDir, "*", SearchOption.AllDirectories)
                .Where(static f => !f.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                .ToArray()
            : [];

        Require(files.Length > 0, $"Expected persisted profile files under '{rootDir}' when scanning for plaintext secrets.");

        foreach (var file in files)
        {
            if (file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            byte[] rawBytes;
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                rawBytes = new byte[fs.Length];
                var offset = 0;
                while (offset < rawBytes.Length)
                {
                    var read = fs.Read(rawBytes, offset, rawBytes.Length - offset);
                    if (read == 0)
                    {
                        break;
                    }

                    offset += read;
                }
            }

            Require(
                rawBytes.AsSpan().IndexOf(utf8Needle) < 0,
                $"Plaintext UTF-8 secret leaked in file '{Path.GetFileName(file)}'.");
            Require(
                rawBytes.AsSpan().IndexOf(utf16LeNeedle) < 0,
                $"Plaintext UTF-16LE secret leaked in file '{Path.GetFileName(file)}'.");
        }
    }

    public static void SafeDeleteDirectory(string rootPath, int maxRetries = 6, int delayMs = 100)
    {
        if (!Directory.Exists(rootPath))
        {
            return;
        }

        for (var attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                UnlinkAllReparsePoints(rootPath);
                ClearReadOnlyAttributes(rootPath);
                if (Directory.Exists(rootPath))
                {
                    Directory.Delete(rootPath, recursive: true);
                }

                return;
            }
            catch when (attempt < maxRetries)
            {
                Thread.Sleep(delayMs);
            }
            catch
            {
                // Best-effort final attempt without failing already passed assertions on transient OS indexing handle.
            }
        }
    }

    private static void UnlinkAllReparsePoints(string currentDir)
    {
        if (!Directory.Exists(currentDir))
        {
            return;
        }

        var attrs = File.GetAttributes(currentDir);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(currentDir, recursive: false);
            return;
        }

        foreach (var subDir in Directory.GetDirectories(currentDir))
        {
            var subAttrs = File.GetAttributes(subDir);
            if ((subAttrs & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(subDir, recursive: false);
            }
            else
            {
                UnlinkAllReparsePoints(subDir);
            }
        }

        foreach (var file in Directory.GetFiles(currentDir))
        {
            var fAttrs = File.GetAttributes(file);
            if ((fAttrs & FileAttributes.ReparsePoint) != 0)
            {
                File.Delete(file);
            }
        }
    }

    private static void ClearReadOnlyAttributes(string currentDir)
    {
        if (!Directory.Exists(currentDir))
        {
            return;
        }

        foreach (var file in Directory.GetFiles(currentDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
            }
            catch
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_batchSession is not null)
        {
            try
            {
                await _batchSession.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            _batchSession = null;
        }

        foreach (var server in _servers)
        {
            try
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _servers.Clear();
        SafeDeleteDirectory(TempRoot);
    }
}
