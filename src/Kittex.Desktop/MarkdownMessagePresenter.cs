using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kittex.Core;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Kittex.Desktop;

public sealed record RenderedMarkdownLink(
    int SegmentIndex,
    int StartChar,
    int EndChar,
    Uri Uri,
    string DisplayLabel);

/// <summary>
/// Safe, rich Avalonia Markdown block renderer powered by <see cref="Markdig"/>
/// (<c>UsePipeTables().UseEmphasisExtras().UseTaskLists().UseAutoLinks()</c>).
/// Coalesces contiguous headings, paragraphs, lists, and blockquotes into unified descender-safe
/// selectable prose blocks, renders native baseline-aligned inline <see cref="Run"/> links, and coordinates
/// continuous cross-block text selection across prose, fenced code blocks, and pipe tables.
/// </summary>
public sealed class MarkdownMessagePresenter : Border
{
    public const int StreamingCoalesceIntervalMs = 16;
    public const int MaxVisualNestingDepth = 12;
    public const double DefaultProseLineHeight = 24.0;
    private const int MaxIterativeAstSteps = 100_000;

    private sealed record ActiveCopyFeedback(Button Button, DispatcherTimer Timer);
    private sealed record MarkdownLinkSpan(int StartChar, int EndChar, Uri SafeUri, string DisplayLabel);
    private sealed record SegmentMetadata(string SeparatorBefore, IReadOnlyList<MarkdownLinkSpan> Links);
    private sealed record SelectableSegment(SelectableTextBlock Block, string SeparatorBefore, IReadOnlyList<MarkdownLinkSpan> Links);
    private readonly record struct DocumentPosition(int SegmentIndex, int CharIndex);

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseEmphasisExtras()
        .UseTaskLists()
        .UseAutoLinks()
        .Build();

    private static readonly FontFamily DefaultWordmarkFont = new("avares://Kittex/Assets#Lora, Sitka Heading, Georgia, serif");
    private static readonly FontFamily DefaultSansFont = new("Segoe UI Variable Text, Segoe UI, sans-serif");
    private static readonly FontFamily DefaultMonoFont = new("Cascadia Mono, Consolas, monospace");
    private static readonly FontFeatureCollection TabularFeatures = FontFeatureCollection.Parse("tnum");
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor IBeamCursor = new(StandardCursorType.Ibeam);

    private static readonly Regex BareForbiddenUriTokenRegex = new(
        @"(?<!\w)(?:(?:sandbox|attachment|file):/{0,3}(?:[^\s\(\)\]>""'`]|\([^\s\(\)\]>""'`]*\))+|/mnt/data/(?:[^\s\(\)\]>""'`]|\([^\s\(\)\]>""'`]*\))+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly StackPanel _blocksRoot = new()
    {
        Background = Brushes.Transparent,
        Spacing = 10,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private readonly List<ActiveCopyFeedback> _activeFeedbackTimers = [];
    private readonly List<SelectableSegment> _selectableSegments = [];
    private readonly List<RenderedMarkdownLink> _renderedLinks = [];
    private DispatcherTimer? _coalesceTimer;
    private string _rawMarkdown = "";
    private string _renderedMarkdown = "";
    private string _pendingMarkdown = "";
    private bool _hasPendingMarkdown;
    private bool _renderedWasStreaming;
    private ThemeVariant? _renderedThemeVariant;
    private string _plainText = "";
    private long _lastRenderStopwatchTimestamp;

    private bool _isDraggingSelection;
    private Point _pressPoint;
    private double _maxDragDistance;
    private RenderedMarkdownLink? _pressedLink;
    private DocumentPosition? _selectionAnchor;
    private (int SegmentIndex, int StartChar, int EndChar)? _multiClickInitialRange;
    private int _focusedLinkIndex = -1;
    private SelectableTextBlock? _lastHoveredBlock;

    public Func<string, Task>? CopyCodeHandler { get; set; }
    public Func<Uri, Task>? ExternalLinkHandler { get; set; }
    public bool AllowDefaultBrowserNavigation { get; set; } = true;
    internal Func<string, Task>? CopySelectionHandler { get; set; }
    internal string? LastCopiedSelection { get; private set; }

    internal int SelectableSegmentCount
    {
        get
        {
            EnsureSegmentsReady();
            return _selectableSegments.Count;
        }
    }

    public string MarkdownText
    {
        get => _rawMarkdown;
        set => SetMarkdown(value, isStreaming: false);
    }

    public string PlainText
    {
        get
        {
            if (_hasPendingMarkdown)
            {
                FlushPendingRender();
            }

            return _plainText;
        }
    }

    public string? LastCopiedCode { get; private set; }
    public Uri? LastActivatedExternalUri { get; private set; }
    public int RenderPassCount { get; private set; }
    public int CoalescedUpdateCount { get; private set; }
    public StackPanel BlocksPanel => _blocksRoot;

    public IReadOnlyList<RenderedMarkdownLink> GetRenderedLinks()
    {
        EnsureSegmentsReady();
        return _renderedLinks;
    }

    internal async Task<bool> ActivateRenderedLinkAsync(int linkIndex)
    {
        EnsureSegmentsReady();
        if (linkIndex < 0 || linkIndex >= _renderedLinks.Count)
            return false;

        _focusedLinkIndex = linkIndex;
        await ActivateExternalUriAsync(_renderedLinks[linkIndex].Uri);
        return true;
    }

    public MarkdownMessagePresenter()
    {
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Focusable = true;
        IsTabStop = false;
        Child = _blocksRoot;

        AddHandler(PointerPressedEvent, OnPresenterTunnelPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnPresenterTunnelPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnPresenterTunnelPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPresenterTunnelKeyDown, RoutingStrategies.Tunnel);
        PointerCaptureLost += OnPresenterPointerCaptureLost;
        PointerExited += OnPresenterPointerExited;
        GotFocus += (_, _) => OnPresenterGotFocus();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeChanged;
        if (_hasPendingMarkdown)
        {
            FlushPendingRender();
        }
        else if (_blocksRoot.Children.Count > 0 &&
                 _renderedThemeVariant != ActualThemeVariant &&
                 _renderedMarkdown.Length > 0)
        {
            RenderBlocksImmediate(_renderedMarkdown, forceRebuild: true);
        }
        else if (_blocksRoot.Children.Count > 0 && _selectableSegments.Count == 0)
        {
            RebuildSelectableSegmentsRegistry();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        StopAllTimers();
        ResetSelectionAndInteractionState(clearRegistry: true);
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Resets transient streaming coalescing, selection, link, and button feedback state before virtualized container reuse.
    /// </summary>
    public void ResetForRecycle()
    {
        StopAllTimers();
        _hasPendingMarkdown = false;
        _pendingMarkdown = "";
        _lastRenderStopwatchTimestamp = 0;
        _renderedWasStreaming = false;
        ResetSelectionAndInteractionState(clearRegistry: true);
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_renderedMarkdown.Length > 0)
        {
            RenderBlocksImmediate(_renderedMarkdown, forceRebuild: true);
        }
    }

    public void SetMarkdown(string? markdown, bool isStreaming = false)
    {
        string normalized = SanitizeAssistantMarkdown(markdown);
        _rawMarkdown = normalized;

        if (!isStreaming)
        {
            bool forceAfterStreaming = _renderedWasStreaming;
            _renderedWasStreaming = false;
            StopCoalesceTimer();
            _hasPendingMarkdown = false;
            _pendingMarkdown = "";
            RenderBlocksImmediate(normalized, forceRebuild: forceAfterStreaming);
            return;
        }

        _renderedWasStreaming = true;
        if (string.Equals(normalized, _renderedMarkdown, StringComparison.Ordinal) && !_hasPendingMarkdown)
            return;

        long now = Stopwatch.GetTimestamp();
        double elapsedMs = _lastRenderStopwatchTimestamp == 0
            ? double.MaxValue
            : Stopwatch.GetElapsedTime(_lastRenderStopwatchTimestamp, now).TotalMilliseconds;

        if (elapsedMs >= StreamingCoalesceIntervalMs)
        {
            StopCoalesceTimer();
            _hasPendingMarkdown = false;
            _pendingMarkdown = "";
            RenderBlocksImmediate(normalized, forceRebuild: false);
            return;
        }

        _pendingMarkdown = normalized;
        _hasPendingMarkdown = true;
        CoalescedUpdateCount++;
        EnsureCoalesceTimerRunning();
    }

    /// <summary>
    /// Immediately flushes any coalesced streaming Markdown update and stops the coalescing timer.
    /// </summary>
    public void FlushPendingRender()
    {
        StopCoalesceTimer();
        if (!_hasPendingMarkdown)
            return;

        string next = _pendingMarkdown;
        _hasPendingMarkdown = false;
        _pendingMarkdown = "";
        RenderBlocksImmediate(next, forceRebuild: false);
    }

    /// <summary>
    /// Validates that a link target is a safe absolute <c>http://</c> or <c>https://</c> URI.
    /// Rejects <c>javascript:</c>, <c>file:</c>, <c>sandbox:</c>, <c>data:</c>, <c>ms-*</c>, and relative URIs.
    /// </summary>
    public static bool TryValidateExternalHttpUri(string? rawUrl, out Uri? safeUri)
    {
        safeUri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        string trimmed = MessageCard.TrimControlAndAngleBrackets(rawUrl);
        if (trimmed.Length == 0 ||
            trimmed.StartsWith("sandbox:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("attachment:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("ms-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed))
            return false;

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
            return false;

        safeUri = parsed;
        return true;
    }

    public static string SanitizeAssistantMarkdown(string? rawMarkdown)
    {
        if (string.IsNullOrEmpty(rawMarkdown))
            return "";

        _ = MessageCard.TryExtractFallbackArtifactMarkdownBlocks(
            rawMarkdown,
            out string withoutArtifactXml,
            out _,
            collapseBodyWhenCardPresent: false);

        string withoutSandboxLinks = MessageCard.RewriteSandboxAndLocalArtifactLinks(withoutArtifactXml, null);
        string cleaned = BareForbiddenUriTokenRegex.Replace(withoutSandboxLinks, match =>
        {
            string rawVal = match.Value;
            string uri = rawVal.TrimEnd('.', ',', ';', ':');
            string trailing = rawVal[uri.Length..];
            return MessageCard.IsSandboxOrLocalArtifactUriNormalized(uri, out string? hint)
                ? (hint ?? "artifact") + trailing
                : rawVal;
        });
        return cleaned.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
    }

    /// <summary>
    /// Extracts clean plain text from Markdown using the same AST rules as visual presentation.
    /// </summary>
    public static string ExtractPlainText(string? rawMarkdown)
    {
        string sanitized = SanitizeAssistantMarkdown(rawMarkdown);
        if (sanitized.Length == 0)
            return "";

        if (TryParseMarkdownDocument(sanitized, out MarkdownDocument? doc) && doc is not null)
        {
            var sb = new StringBuilder(sanitized.Length);
            AppendContainerPlainText(doc, sb);
            return sb.ToString().Trim();
        }

        return BuildFallbackPlainText(sanitized);
    }

    private void EnsureCoalesceTimerRunning()
    {
        if (_coalesceTimer is null)
        {
            _coalesceTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(StreamingCoalesceIntervalMs)
            };
            _coalesceTimer.Tick += (_, _) => FlushPendingRender();
        }

        if (!_coalesceTimer.IsEnabled)
        {
            _coalesceTimer.Start();
        }
    }

    private void StopCoalesceTimer()
    {
        if (_coalesceTimer is { IsEnabled: true })
        {
            _coalesceTimer.Stop();
        }
    }

    private void StopAllTimers()
    {
        StopCoalesceTimer();
        ResetAndStopCopyFeedbackTimers();
    }

    private void ResetAndStopCopyFeedbackTimers()
    {
        foreach (var entry in _activeFeedbackTimers)
        {
            entry.Timer.Stop();
            entry.Button.Content = "Copy code";
            KittexIcons.SetIcon(entry.Button, KittexIcons.Copy);
        }
        _activeFeedbackTimers.Clear();
    }

    private void RenderBlocksImmediate(string normalizedMarkdown, bool forceRebuild)
    {
        if (!forceRebuild &&
            _renderedThemeVariant == ActualThemeVariant &&
            string.Equals(normalizedMarkdown, _renderedMarkdown, StringComparison.Ordinal) &&
            (_blocksRoot.Children.Count > 0 || normalizedMarkdown.Length == 0))
        {
            if (_blocksRoot.Children.Count > 0 && _selectableSegments.Count == 0)
            {
                RebuildSelectableSegmentsRegistry();
            }
            return;
        }

        _renderedMarkdown = normalizedMarkdown;
        _renderedThemeVariant = ActualThemeVariant;
        _lastRenderStopwatchTimestamp = Stopwatch.GetTimestamp();
        RenderPassCount++;

        ResetAndStopCopyFeedbackTimers();
        ResetSelectionAndInteractionState(clearRegistry: true);
        _blocksRoot.Children.Clear();

        if (normalizedMarkdown.Length == 0)
        {
            _plainText = "";
            return;
        }

        if (TryParseMarkdownDocument(normalizedMarkdown, out MarkdownDocument? doc) && doc is not null)
        {
            var plainBuilder = new StringBuilder(normalizedMarkdown.Length);
            AppendContainerPlainText(doc, plainBuilder);
            _plainText = plainBuilder.ToString().Trim();
            RenderDocumentBlocks(doc, _blocksRoot.Children);
            RebuildSelectableSegmentsRegistry();
            return;
        }

        string fallbackText = BuildFallbackPlainText(normalizedMarkdown);
        _plainText = fallbackText;
        if (fallbackText.Length > 0)
        {
            _blocksRoot.Children.Add(CreateSelectableProseBlock(
                literalText: fallbackText,
                fontSize: 14.0,
                lineHeight: ResolveProseLineHeight(),
                foreground: ResolveBrush("InkSoft", "#49383E"),
                fontFamily: ResolveFont("SansFont", DefaultSansFont),
                isProse: true));
            RebuildSelectableSegmentsRegistry();
        }
    }

    private static bool TryParseMarkdownDocument(string normalizedMarkdown, out MarkdownDocument? document)
    {
        try
        {
            document = Markdown.Parse(normalizedMarkdown, Pipeline);
            return true;
        }
        catch (ArgumentException)
        {
            string clamped = ClampExcessiveBlockNestingForParser(normalizedMarkdown);
            try
            {
                document = Markdown.Parse(clamped, Pipeline);
                return true;
            }
            catch (ArgumentException)
            {
                document = null;
                return false;
            }
        }
    }

    private static string ClampExcessiveBlockNestingForParser(string markdown)
    {
        if (string.IsNullOrEmpty(markdown))
            return "";

        const int maxQuoteMarkers = MaxVisualNestingDepth;
        const int maxListIndentSpaces = MaxVisualNestingDepth * 2;

        string[] lines = markdown.Split('\n');
        var sb = new StringBuilder(markdown.Length);
        bool inFence = false;
        char fenceChar = '\0';
        int fenceLen = 0;
        int fenceQuoteDepth = 0;

        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            if (lineIdx > 0)
                sb.Append('\n');

            string line = lines[lineIdx];

            if (inFence)
            {
                int afterFenceQuotes = 0;
                bool stillInQuotedFence = fenceQuoteDepth == 0 ||
                                          TryConsumeLeadingQuoteDepth(line.AsSpan(), fenceQuoteDepth, out afterFenceQuotes);
                if (!stillInQuotedFence)
                {
                    inFence = false;
                    fenceChar = '\0';
                    fenceLen = 0;
                    fenceQuoteDepth = 0;
                }
                else
                {
                    ReadOnlySpan<char> fencedSlice = line.AsSpan(afterFenceQuotes);
                    int closeSpaces = 0;
                    while (closeSpaces < fencedSlice.Length && fencedSlice[closeSpaces] == ' ')
                        closeSpaces++;

                    if (closeSpaces <= 3 && closeSpaces < fencedSlice.Length && fencedSlice[closeSpaces] == fenceChar)
                    {
                        ReadOnlySpan<char> afterSpaces = fencedSlice[closeSpaces..];
                        int closeRun = 0;
                        while (closeRun < afterSpaces.Length && afterSpaces[closeRun] == fenceChar)
                            closeRun++;

                        if (closeRun >= fenceLen && afterSpaces[closeRun..].Trim(" \t").Length == 0)
                        {
                            inFence = false;
                            fenceChar = '\0';
                            fenceLen = 0;
                        }
                    }

                    if (fenceQuoteDepth > maxQuoteMarkers)
                    {
                        sb.Append('>', maxQuoteMarkers);
                        sb.Append(' ');
                        sb.Append(fencedSlice);
                    }
                    else
                    {
                        sb.Append(line);
                    }

                    if (!inFence)
                    {
                        fenceQuoteDepth = 0;
                    }
                    continue;
                }
            }

            // 1. Count CommonMark §5.1 leading '>' blockquote markers (0..3 spaces before '>', optional 1 space/tab after).
            int pos = 0;
            int quoteCount = 0;
            int afterLastQuote = 0;
            while (pos < line.Length)
            {
                int preSpaces = 0;
                int scan = pos;
                while (scan < line.Length && line[scan] == ' ' && preSpaces < 3)
                {
                    scan++;
                    preSpaces++;
                }

                if (scan < line.Length && line[scan] == '>')
                {
                    quoteCount++;
                    scan++;
                    if (scan < line.Length && (line[scan] is ' ' or '\t'))
                        scan++;
                    pos = scan;
                    afterLastQuote = pos;
                }
                else
                {
                    break;
                }
            }

            ReadOnlySpan<char> remainder = quoteCount > 0
                ? line.AsSpan(afterLastQuote)
                : line.AsSpan();

            // 2. CommonMark §4.5 opening code fence detection (0..3 leading spaces, run >= 3, no '`' in backtick info).
            int openSpaces = 0;
            while (openSpaces < remainder.Length && remainder[openSpaces] == ' ')
                openSpaces++;

            if (openSpaces <= 3 && openSpaces < remainder.Length && (remainder[openSpaces] is '`' or '~'))
            {
                char candidateChar = remainder[openSpaces];
                ReadOnlySpan<char> afterOpenSpaces = remainder[openSpaces..];
                int openRun = 0;
                while (openRun < afterOpenSpaces.Length && afterOpenSpaces[openRun] == candidateChar)
                    openRun++;

                ReadOnlySpan<char> infoSpan = afterOpenSpaces[openRun..];
                if (openRun >= 3 && (candidateChar == '~' || !infoSpan.Contains('`')))
                {
                    inFence = true;
                    fenceChar = candidateChar;
                    fenceLen = openRun;
                    fenceQuoteDepth = quoteCount;

                    if (quoteCount > maxQuoteMarkers)
                    {
                        sb.Append('>', maxQuoteMarkers);
                        sb.Append(' ');
                        sb.Append(remainder);
                    }
                    else
                    {
                        sb.Append(line);
                    }
                    continue;
                }
            }

            if (quoteCount > maxQuoteMarkers)
            {
                sb.Append('>', maxQuoteMarkers);
                sb.Append(' ');
            }
            else if (quoteCount > 0)
            {
                sb.Append(line.AsSpan(0, afterLastQuote));
            }

            // 3. Clamp excessive leading indentation before list markers (-, *, +, or ordered 1. / 1)).
            int indentCols = 0;
            int remIdx = 0;
            while (remIdx < remainder.Length)
            {
                if (remainder[remIdx] == ' ')
                {
                    indentCols++;
                    remIdx++;
                }
                else if (remainder[remIdx] == '\t')
                {
                    indentCols += 2;
                    remIdx++;
                }
                else
                {
                    break;
                }
            }

            if (indentCols > maxListIndentSpaces && IsListMarkerStart(remainder[remIdx..]))
            {
                sb.Append(' ', maxListIndentSpaces);
                sb.Append(remainder[remIdx..]);
            }
            else
            {
                sb.Append(remainder);
            }
        }

        return sb.ToString();
    }

    private static bool TryConsumeLeadingQuoteDepth(
        ReadOnlySpan<char> lineSpan,
        int requiredQuotes,
        out int afterQuotesIndex)
    {
        int idx = 0;
        for (int q = 0; q < requiredQuotes; q++)
        {
            int spaces = 0;
            while (idx < lineSpan.Length && lineSpan[idx] == ' ' && spaces < 3)
            {
                idx++;
                spaces++;
            }

            if (idx >= lineSpan.Length || lineSpan[idx] != '>')
            {
                afterQuotesIndex = 0;
                return false;
            }

            idx++;
            if (idx < lineSpan.Length && (lineSpan[idx] is ' ' or '\t'))
            {
                idx++;
            }
        }

        afterQuotesIndex = idx;
        return true;
    }

    private static bool IsListMarkerStart(ReadOnlySpan<char> span)
    {
        if (span.Length >= 2 && (span[0] is '-' or '*' or '+') && (span[1] is ' ' or '\t'))
            return true;

        int d = 0;
        while (d < span.Length && d < 9 && char.IsAsciiDigit(span[d]))
            d++;

        return d > 0 && d + 1 < span.Length && (span[d] is '.' or ')') && (span[d + 1] is ' ' or '\t');
    }

    private static string BuildFallbackPlainText(string normalizedMarkdown)
    {
        string[] lines = normalizedMarkdown.Split('\n');
        var sb = new StringBuilder(normalizedMarkdown.Length);
        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.TrimStart(' ', '\t', '>', '#');
            if (trimmed.StartsWith("```", StringComparison.Ordinal) ||
                trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                continue;
            }

            string inlineClean = trimmed
                .Replace("**", "", StringComparison.Ordinal)
                .Replace("~~", "", StringComparison.Ordinal)
                .Replace("`", "", StringComparison.Ordinal)
                .Trim();

            if (inlineClean.Length > 0)
            {
                AppendPlainBlockLine(sb, inlineClean);
            }
        }

        return sb.ToString().Trim();
    }

    private readonly record struct InlineRunStyle(
        FontFamily? FontFamily,
        double FontSize,
        bool Bold,
        FontWeight BoldWeight,
        bool Italic,
        bool Strikethrough,
        IBrush? Foreground,
        string? HardBreakContinuationPrefix);

    private readonly record struct ProseFlowCheckpoint(
        int RunCount,
        int CharLength,
        int LinkCount,
        int TrailingNewlines,
        double MaxLineHeight);

    private sealed class ProseFlowBuilder(double baseLineHeight)
    {
        private readonly List<Run> _runs = [];
        private readonly List<MarkdownLinkSpan> _links = [];
        private int _charLength;
        private int _trailingNewlines;
        private double _maxLineHeight = baseLineHeight;

        public int CharLength => _charLength;
        public bool HasContent => _charLength > 0;
        public double MaxLineHeight => _maxLineHeight;
        public IReadOnlyList<Run> Runs => _runs;
        public IReadOnlyList<MarkdownLinkSpan> Links => _links;

        public ProseFlowCheckpoint SaveCheckpoint() =>
            new(_runs.Count, _charLength, _links.Count, _trailingNewlines, _maxLineHeight);

        public void RestoreCheckpoint(ProseFlowCheckpoint cp)
        {
            if (_runs.Count > cp.RunCount)
                _runs.RemoveRange(cp.RunCount, _runs.Count - cp.RunCount);
            if (_links.Count > cp.LinkCount)
                _links.RemoveRange(cp.LinkCount, _links.Count - cp.LinkCount);
            _charLength = cp.CharLength;
            _trailingNewlines = cp.TrailingNewlines;
            _maxLineHeight = cp.MaxLineHeight;
        }

        public void RequireMinLineHeight(double minLineHeight)
        {
            if (minLineHeight > _maxLineHeight)
                _maxLineHeight = minLineHeight;
        }

        public void AppendRun(Run run)
        {
            string? text = run.Text;
            if (string.IsNullOrEmpty(text))
                return;

            _runs.Add(run);
            _charLength += text.Length;

            int trailing = 0;
            for (int i = text.Length - 1; i >= 0 && text[i] == '\n'; i--)
                trailing++;

            _trailingNewlines = trailing == text.Length
                ? _trailingNewlines + trailing
                : trailing;
        }

        public void EnsureLineBreak()
        {
            if (_charLength > 0 && _trailingNewlines == 0)
            {
                AppendRun(new Run("\n"));
            }
        }

        public void EnsureParagraphBreak()
        {
            if (_charLength == 0)
                return;

            if (_trailingNewlines == 0)
                AppendRun(new Run("\n\n"));
            else if (_trailingNewlines == 1)
                AppendRun(new Run("\n"));
        }

        public void RecordLink(MarkdownLinkSpan span) => _links.Add(span);
    }

    private readonly record struct FlowStackWorkItem(
        Block? SingleBlock,
        ContainerBlock? Container,
        int ChildIndex,
        int NextOrderedNumber,
        int ListDepth,
        int QuoteDepth,
        bool IsListItem,
        bool SameLineAfterMarker);

    private void RenderDocumentBlocks(ContainerBlock container, Controls targetChildren)
    {
        double proseLh = ResolveProseLineHeight();
        ProseFlowBuilder? activeFlow = null;

        void FlushActiveFlow()
        {
            if (activeFlow is not { HasContent: true })
            {
                activeFlow = null;
                return;
            }

            targetChildren.Add(BuildCoalescedProseControl(activeFlow));
            activeFlow = null;
        }

        foreach (Block block in container)
        {
            if (IsFlowableBlock(block))
            {
                activeFlow ??= new ProseFlowBuilder(proseLh);
                AppendFlowableBlockIterative(block, activeFlow, initialQuoteDepth: 0);
            }
            else
            {
                FlushActiveFlow();
                Control? structural = BuildStructuralOrComplexBlockControl(block, nestingDepth: 0);
                if (structural is not null)
                {
                    targetChildren.Add(structural);
                }
            }
        }

        FlushActiveFlow();
    }

    private SelectableTextBlock BuildCoalescedProseControl(ProseFlowBuilder flow)
    {
        var tb = new SelectableTextBlock
        {
            FontFamily = ResolveFont("SansFont", DefaultSansFont),
            FontSize = 14.0,
            LineHeight = flow.MaxLineHeight,
            Foreground = ResolveBrush("InkSoft", "#49383E"),
            TextWrapping = TextWrapping.Wrap,
            Tag = new SegmentMetadata("\n\n", flow.Links.Count > 0 ? flow.Links.ToArray() : [])
        };
        ConfigureChildSelectableTextBlock(tb, isProse: true);

        if (tb.Inlines is { } inlines)
        {
            foreach (Run run in flow.Runs)
            {
                inlines.Add(run);
            }
        }

        return tb;
    }

    private static bool IsFlowableBlock(Block block) => block switch
    {
        HeadingBlock => true,
        ParagraphBlock => true,
        CodeBlock => false,
        Table => false,
        ThematicBreakBlock => false,
        HtmlBlock => false,
        ListBlock list => !ContainsStructuralSplitBlockIterative(list),
        QuoteBlock quote => !ContainsStructuralSplitBlockIterative(quote),
        LeafBlock leaf => leaf.Inline is not null,
        _ => false
    };

    private static bool ContainsStructuralSplitBlockIterative(ContainerBlock root)
    {
        var stack = new Stack<(ContainerBlock Container, int Index)>();
        stack.Push((root, 0));
        int steps = 0;

        while (stack.Count > 0 && steps++ < MaxIterativeAstSteps)
        {
            var (curr, idx) = stack.Pop();
            if (idx >= curr.Count)
                continue;

            stack.Push((curr, idx + 1));
            Block child = curr[idx];
            if (child is CodeBlock or Table or ThematicBreakBlock or HtmlBlock)
                return true;

            if (child is ContainerBlock sub)
                stack.Push((sub, 0));
        }

        return false;
    }

    private void AppendFlowableBlockIterative(Block rootBlock, ProseFlowBuilder flow, int initialQuoteDepth)
    {
        double proseLh = ResolveProseLineHeight();
        FontFamily displayFont = ResolveFont("DisplayFont", DefaultWordmarkFont);
        IBrush inkBrush = ResolveBrush("Ink", "#413238");
        IBrush inkSoftBrush = ResolveBrush("InkSoft", "#49383E");
        IBrush accentRoseBrush = ResolveBrush("AccentRose", "#83475A");

        var rootCp = flow.SaveCheckpoint();
        flow.EnsureParagraphBreak();
        int charLenAfterRootBreak = flow.CharLength;

        var stack = new Stack<FlowStackWorkItem>();
        stack.Push(new FlowStackWorkItem(
            SingleBlock: rootBlock,
            Container: null,
            ChildIndex: 0,
            NextOrderedNumber: 1,
            ListDepth: 0,
            QuoteDepth: initialQuoteDepth,
            IsListItem: false,
            SameLineAfterMarker: false));

        int steps = 0;
        while (stack.Count > 0 && steps++ < MaxIterativeAstSteps)
        {
            FlowStackWorkItem item = stack.Pop();

            if (item.Container is { } container)
            {
                if (item.ChildIndex >= container.Count)
                    continue;

                if (container is ListBlock listBlock)
                {
                    int idx = item.ChildIndex;
                    while (idx < listBlock.Count && listBlock[idx] is not ListItemBlock)
                        idx++;
                    if (idx >= listBlock.Count)
                        continue;

                    var listItem = (ListItemBlock)listBlock[idx];
                    stack.Push(item with { ChildIndex = idx + 1, NextOrderedNumber = item.NextOrderedNumber + 1 });

                    if (listItem.Count == 0)
                        continue;

                    flow.EnsureLineBreak();
                    EmitQuotePrefixRuns(flow, item.QuoteDepth, accentRoseBrush);
                    int visListDepth = Math.Min(item.ListDepth, MaxVisualNestingDepth);
                    if (visListDepth > 0)
                    {
                        flow.AppendRun(new Run(new string(' ', visListDepth * 3)));
                    }

                    bool? taskState = TryExtractTaskListState(listItem);
                    string marker = taskState.HasValue
                        ? (taskState.Value ? "☑ " : "☐ ")
                        : listBlock.IsOrdered
                            ? $"{item.NextOrderedNumber.ToString(CultureInfo.InvariantCulture)}. "
                            : $"{GetBulletGlyph(visListDepth)} ";
                    IBrush markerBrush = (taskState == true || listBlock.IsOrdered) ? accentRoseBrush : inkSoftBrush;
                    flow.AppendRun(new Run(marker)
                    {
                        FontWeight = FontWeight.SemiBold,
                        Foreground = markerBrush,
                        FontFeatures = TabularFeatures
                    });

                    stack.Push(new FlowStackWorkItem(
                        SingleBlock: null,
                        Container: listItem,
                        ChildIndex: 0,
                        NextOrderedNumber: 1,
                        ListDepth: item.ListDepth + 1,
                        QuoteDepth: item.QuoteDepth,
                        IsListItem: true,
                        SameLineAfterMarker: false));
                }
                else
                {
                    Block child = container[item.ChildIndex];
                    stack.Push(item with { ChildIndex = item.ChildIndex + 1 });
                    bool sameLine = item.IsListItem && item.ChildIndex == 0 &&
                                    child is not (ListBlock or QuoteBlock);
                    stack.Push(new FlowStackWorkItem(
                        SingleBlock: child,
                        Container: null,
                        ChildIndex: 0,
                        NextOrderedNumber: 1,
                        ListDepth: item.ListDepth,
                        QuoteDepth: item.QuoteDepth,
                        IsListItem: false,
                        SameLineAfterMarker: sameLine));
                }

                continue;
            }

            if (item.SingleBlock is not { } block)
                continue;

            switch (block)
            {
                case HeadingBlock heading when heading.Inline is not null:
                {
                    int level = Math.Clamp(heading.Level, 1, 6);
                    (double hSize, double minLh, FontWeight hWeight, bool useDisplay, IBrush hBrush) = level switch
                    {
                        1 => (20.5, Math.Max(proseLh, 27.0), FontWeight.SemiBold, true, inkBrush),
                        2 => (17.5, Math.Max(proseLh, 25.0), FontWeight.Medium, true, inkBrush),
                        3 => (15.5, proseLh, FontWeight.SemiBold, false, inkBrush),
                        4 => (14.5, proseLh, FontWeight.SemiBold, false, inkBrush),
                        5 => (14.0, proseLh, FontWeight.SemiBold, false, inkBrush),
                        _ => (13.5, proseLh, FontWeight.SemiBold, false, inkSoftBrush)
                    };

                    var cp = flow.SaveCheckpoint();
                    EmitFlowBlockLead(flow, item.SameLineAfterMarker, item.ListDepth, item.QuoteDepth, accentRoseBrush);
                    int beforeInline = flow.CharLength;
                    PopulateInlinesIntoFlow(heading.Inline, flow, new InlineRunStyle(
                        FontFamily: useDisplay ? displayFont : null,
                        FontSize: hSize,
                        Bold: true,
                        BoldWeight: hWeight,
                        Italic: item.QuoteDepth > 0,
                        Strikethrough: false,
                        Foreground: hBrush,
                        HardBreakContinuationPrefix: BuildHardBreakContinuation(item.QuoteDepth, item.ListDepth)));

                    if (flow.CharLength == beforeInline)
                        flow.RestoreCheckpoint(cp);
                    else
                        flow.RequireMinLineHeight(minLh);
                    break;
                }

                case ParagraphBlock paragraph when paragraph.Inline is not null:
                {
                    var cp = flow.SaveCheckpoint();
                    EmitFlowBlockLead(flow, item.SameLineAfterMarker, item.ListDepth, item.QuoteDepth, accentRoseBrush);
                    int beforeInline = flow.CharLength;
                    PopulateInlinesIntoFlow(paragraph.Inline, flow, new InlineRunStyle(
                        FontFamily: null,
                        FontSize: 14.0,
                        Bold: false,
                        BoldWeight: FontWeight.SemiBold,
                        Italic: item.QuoteDepth > 0,
                        Strikethrough: false,
                        Foreground: item.QuoteDepth > 0 ? inkSoftBrush : null,
                        HardBreakContinuationPrefix: BuildHardBreakContinuation(item.QuoteDepth, item.ListDepth)));

                    if (flow.CharLength == beforeInline)
                        flow.RestoreCheckpoint(cp);
                    break;
                }

                case ListBlock nestedList:
                {
                    int startNum = 1;
                    if (nestedList.IsOrdered && !string.IsNullOrWhiteSpace(nestedList.OrderedStart) &&
                        int.TryParse(nestedList.OrderedStart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                    {
                        startNum = parsed;
                    }

                    stack.Push(new FlowStackWorkItem(
                        SingleBlock: null,
                        Container: nestedList,
                        ChildIndex: 0,
                        NextOrderedNumber: startNum,
                        ListDepth: item.ListDepth,
                        QuoteDepth: item.QuoteDepth,
                        IsListItem: false,
                        SameLineAfterMarker: false));
                    break;
                }

                case QuoteBlock nestedQuote:
                {
                    stack.Push(new FlowStackWorkItem(
                        SingleBlock: null,
                        Container: nestedQuote,
                        ChildIndex: 0,
                        NextOrderedNumber: 1,
                        ListDepth: item.ListDepth,
                        QuoteDepth: item.QuoteDepth + 1,
                        IsListItem: false,
                        SameLineAfterMarker: false));
                    break;
                }

                case LeafBlock genericLeaf when genericLeaf.Inline is not null:
                {
                    var cp = flow.SaveCheckpoint();
                    EmitFlowBlockLead(flow, item.SameLineAfterMarker, item.ListDepth, item.QuoteDepth, accentRoseBrush);
                    int beforeInline = flow.CharLength;
                    PopulateInlinesIntoFlow(genericLeaf.Inline, flow, new InlineRunStyle(
                        FontFamily: null,
                        FontSize: 14.0,
                        Bold: false,
                        BoldWeight: FontWeight.SemiBold,
                        Italic: item.QuoteDepth > 0,
                        Strikethrough: false,
                        Foreground: item.QuoteDepth > 0 ? inkSoftBrush : null,
                        HardBreakContinuationPrefix: BuildHardBreakContinuation(item.QuoteDepth, item.ListDepth)));

                    if (flow.CharLength == beforeInline)
                        flow.RestoreCheckpoint(cp);
                    break;
                }
            }
        }

        if (flow.CharLength == charLenAfterRootBreak)
        {
            flow.RestoreCheckpoint(rootCp);
        }
    }

    private static void EmitFlowBlockLead(
        ProseFlowBuilder flow,
        bool sameLineAfterMarker,
        int listDepth,
        int quoteDepth,
        IBrush accentRoseBrush)
    {
        if (sameLineAfterMarker)
            return;

        if (listDepth > 0)
        {
            flow.EnsureLineBreak();
            EmitQuotePrefixRuns(flow, quoteDepth, accentRoseBrush);
            int visListDepth = Math.Min(listDepth, MaxVisualNestingDepth);
            flow.AppendRun(new Run(new string(' ', visListDepth * 3)));
        }
        else
        {
            flow.EnsureParagraphBreak();
            EmitQuotePrefixRuns(flow, quoteDepth, accentRoseBrush);
        }
    }

    private static void EmitQuotePrefixRuns(ProseFlowBuilder flow, int quoteDepth, IBrush accentRoseBrush)
    {
        if (quoteDepth <= 0)
            return;

        int barCount = Math.Min(quoteDepth, 4);
        string prefix = barCount == 1 ? "▎ " : string.Concat(Enumerable.Repeat("▎ ", barCount));
        flow.AppendRun(new Run(prefix)
        {
            Foreground = accentRoseBrush,
            FontWeight = FontWeight.SemiBold
        });
    }

    private static string? BuildHardBreakContinuation(int quoteDepth, int listDepth)
    {
        if (quoteDepth <= 0 && listDepth <= 0)
            return null;

        var sb = new StringBuilder();
        if (quoteDepth > 0)
        {
            int barCount = Math.Min(quoteDepth, 4);
            for (int i = 0; i < barCount; i++)
                sb.Append("▎ ");
        }
        if (listDepth > 0)
        {
            sb.Append(' ', Math.Min(listDepth, MaxVisualNestingDepth) * 3);
        }
        return sb.ToString();
    }

    private static string GetBulletGlyph(int depth) => (depth % 3) switch
    {
        0 => "•",
        1 => "◦",
        _ => "▪"
    };

    private Control? BuildStructuralOrComplexBlockControl(Block block, int nestingDepth)
    {
        switch (block)
        {
            case FencedCodeBlock fencedCode:
                return BuildCodeBlockControl(fencedCode, fencedCode.Info);

            case CodeBlock indentedCode:
                return BuildCodeBlockControl(indentedCode, languageInfo: null);

            case Table table:
                return BuildTableControl(table);

            case ThematicBreakBlock:
                return new Border
                {
                    Height = 1,
                    Background = ResolveBrush("Rule", "#DFCECC"),
                    Margin = new Thickness(0, 4)
                };

            case HtmlBlock htmlBlock:
            {
                string literalHtml = ExtractLeafLines(htmlBlock);
                if (string.IsNullOrWhiteSpace(literalHtml))
                    return null;

                return CreateSelectableProseBlock(
                    literalText: literalHtml,
                    fontSize: 13.0,
                    lineHeight: 20.0,
                    foreground: ResolveBrush("InkSoft", "#49383E"),
                    fontFamily: ResolveFont("MonoFont", DefaultMonoFont),
                    isProse: false);
            }

            case ListBlock complexList:
                return BuildComplexListControl(complexList, nestingDepth);

            case QuoteBlock complexQuote:
                return BuildComplexQuoteControl(complexQuote, nestingDepth);

            case ContainerBlock nestedContainer:
            {
                var subStack = new StackPanel { Spacing = 8 };
                RenderNestedContainerBlocks(nestedContainer, subStack.Children, nestingDepth + 1);
                return subStack.Children.Count > 0 ? subStack : null;
            }

            default:
                return null;
        }
    }

    private Control BuildCodeBlockControl(CodeBlock codeBlock, string? languageInfo)
    {
        string codeText = ExtractLeafLines(codeBlock);
        string rawLang = (languageInfo ?? "").Trim();
        int spaceIdx = rawLang.IndexOf(' ');
        if (spaceIdx > 0)
        {
            rawLang = rawLang[..spaceIdx];
        }
        string langLabel = string.IsNullOrWhiteSpace(rawLang) ? "code" : rawLang.ToLowerInvariant();

        var langTextBlock = new TextBlock
        {
            Text = langLabel,
            FontFamily = ResolveFont("MonoFont", DefaultMonoFont),
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ResolveBrush("SecondaryInk", "#6E575F"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var copyBtn = new Button
        {
            Tag = "copy-code",
            Content = "Copy code",
            FontSize = 11.5,
            MinHeight = 24,
            Padding = new Thickness(8, 3),
            VerticalAlignment = VerticalAlignment.Center
        };
        copyBtn.Classes.Add("quiet");
        KittexIcons.SetIcon(copyBtn, KittexIcons.Copy);
        KittexIcons.SetIconSize(copyBtn, 12.5);
        AutomationProperties.SetName(copyBtn, $"Copy {langLabel} code");

        string capturedCode = codeText;
        copyBtn.Click += async (_, _) => await HandleCopyCodeClickedAsync(copyBtn, capturedCode);

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8
        };
        headerGrid.Children.Add(langTextBlock);
        Grid.SetColumn(copyBtn, 1);
        headerGrid.Children.Add(copyBtn);

        var headerBorder = new Border
        {
            Background = ResolveBrush("CodeHeaderSurface", "#F2E6E1"),
            BorderBrush = ResolveBrush("Rule", "#DFCECC"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 5),
            Child = headerGrid
        };

        var codeViewer = new SelectableTextBlock
        {
            Text = codeText,
            FontFamily = ResolveFont("MonoFont", DefaultMonoFont),
            FontSize = 12.5,
            LineHeight = 19.0,
            Foreground = ResolveBrush("Ink", "#413238"),
            Padding = new Thickness(12, 10),
            TextWrapping = TextWrapping.NoWrap,
            Tag = new SegmentMetadata("\n\n", [])
        };
        ConfigureChildSelectableTextBlock(codeViewer, isProse: false);

        var codeScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = codeViewer
        };

        var outerStack = new StackPanel
        {
            Spacing = 0,
            Children = { headerBorder, codeScroll }
        };

        return new Border
        {
            Tag = "markdown-code-block",
            Background = ResolveBrush("CodeSurface", "#F7EFEA"),
            BorderBrush = ResolveBrush("Rule", "#DFCECC"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = outerStack
        };
    }

    private async Task HandleCopyCodeClickedAsync(Button copyBtn, string codeText)
    {
        LastCopiedCode = codeText;
        if (CopyCodeHandler is not null)
        {
            await CopyCodeHandler(codeText);
        }
        else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(codeText);
        }

        for (int i = _activeFeedbackTimers.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_activeFeedbackTimers[i].Button, copyBtn))
            {
                _activeFeedbackTimers[i].Timer.Stop();
                _activeFeedbackTimers.RemoveAt(i);
            }
        }

        copyBtn.Content = "Copied";
        KittexIcons.SetIcon(copyBtn, KittexIcons.Check);

        var resetTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1500)
        };
        var feedbackEntry = new ActiveCopyFeedback(copyBtn, resetTimer);
        resetTimer.Tick += (_, _) =>
        {
            resetTimer.Stop();
            _activeFeedbackTimers.Remove(feedbackEntry);
            copyBtn.Content = "Copy code";
            KittexIcons.SetIcon(copyBtn, KittexIcons.Copy);
        };
        _activeFeedbackTimers.Add(feedbackEntry);
        resetTimer.Start();
    }

    private void RenderNestedContainerBlocks(ContainerBlock container, Controls targetChildren, int nestingDepth)
    {
        if (nestingDepth >= MaxVisualNestingDepth)
        {
            RenderFlattenedContainerBlocksIterative(container, targetChildren);
            return;
        }

        double proseLh = ResolveProseLineHeight();
        ProseFlowBuilder? activeFlow = null;

        void FlushFlow()
        {
            if (activeFlow is not { HasContent: true })
            {
                activeFlow = null;
                return;
            }
            targetChildren.Add(BuildCoalescedProseControl(activeFlow));
            activeFlow = null;
        }

        foreach (Block child in container)
        {
            if (IsFlowableBlock(child))
            {
                activeFlow ??= new ProseFlowBuilder(proseLh);
                AppendFlowableBlockIterative(child, activeFlow, initialQuoteDepth: 0);
            }
            else
            {
                FlushFlow();
                Control? ctrl = BuildStructuralOrComplexBlockControl(child, nestingDepth);
                if (ctrl is not null)
                    targetChildren.Add(ctrl);
            }
        }

        FlushFlow();
    }

    private void RenderFlattenedContainerBlocksIterative(ContainerBlock rootContainer, Controls flatTargetChildren)
    {
        double proseLh = ResolveProseLineHeight();
        ProseFlowBuilder? activeFlow = null;

        void FlushFlow()
        {
            if (activeFlow is not { HasContent: true })
            {
                activeFlow = null;
                return;
            }
            flatTargetChildren.Add(BuildCoalescedProseControl(activeFlow));
            activeFlow = null;
        }

        var workStack = new Stack<(ContainerBlock Container, int Index)>();
        workStack.Push((rootContainer, 0));
        int steps = 0;

        while (workStack.Count > 0 && steps++ < MaxIterativeAstSteps)
        {
            var (curr, idx) = workStack.Pop();
            if (idx >= curr.Count)
                continue;

            workStack.Push((curr, idx + 1));
            Block block = curr[idx];

            if (IsFlowableBlock(block))
            {
                activeFlow ??= new ProseFlowBuilder(proseLh);
                AppendFlowableBlockIterative(block, activeFlow, initialQuoteDepth: 0);
                continue;
            }

            if (block is Table table)
            {
                FlushFlow();
                Control? tblVisual = BuildTableControl(table);
                if (tblVisual is not null)
                    flatTargetChildren.Add(tblVisual);
                continue;
            }

            if (block is ContainerBlock nestedContainer)
            {
                workStack.Push((nestedContainer, 0));
                continue;
            }

            FlushFlow();
            Control? leafVisual = BuildStructuralOrComplexBlockControl(block, MaxVisualNestingDepth);
            if (leafVisual is not null)
                flatTargetChildren.Add(leafVisual);
        }

        FlushFlow();
    }

    private Control? BuildComplexListControl(ListBlock listBlock, int nestingDepth)
    {
        if (nestingDepth >= MaxVisualNestingDepth)
        {
            var flatStack = new StackPanel { Spacing = 5 };
            RenderFlattenedContainerBlocksIterative(listBlock, flatStack.Children);
            return flatStack.Children.Count > 0 ? flatStack : null;
        }

        double proseLh = ResolveProseLineHeight();
        double leftIndent = nestingDepth == 0 ? 2 : (nestingDepth < 4 ? 12 : 6);
        var listStack = new StackPanel
        {
            Spacing = 5,
            Margin = new Thickness(leftIndent, 0, 0, 0)
        };

        int itemNumber = 1;
        if (listBlock.IsOrdered && !string.IsNullOrWhiteSpace(listBlock.OrderedStart) &&
            int.TryParse(listBlock.OrderedStart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedStart))
        {
            itemNumber = parsedStart;
        }

        string bulletGlyph = GetBulletGlyph(nestingDepth);

        foreach (var child in listBlock)
        {
            if (child is not ListItemBlock itemBlock)
                continue;

            bool? taskState = TryExtractTaskListState(itemBlock);
            string markerText = taskState.HasValue
                ? (taskState.Value ? "☑" : "☐")
                : listBlock.IsOrdered
                    ? $"{itemNumber.ToString(CultureInfo.InvariantCulture)}."
                    : bulletGlyph;
            itemNumber++;

            var markerBlock = new TextBlock
            {
                Text = markerText,
                FontFamily = ResolveFont("SansFont", DefaultSansFont),
                FontSize = taskState.HasValue ? 13.5 : 14.0,
                LineHeight = proseLh,
                FontWeight = listBlock.IsOrdered ? FontWeight.SemiBold : FontWeight.Normal,
                FontFeatures = TabularFeatures,
                Foreground = taskState == true
                    ? ResolveBrush("AccentRose", "#83475A")
                    : ResolveBrush("SecondaryInk", "#6E575F"),
                MinWidth = listBlock.IsOrdered ? 22 : 16,
                TextAlignment = listBlock.IsOrdered ? TextAlignment.Right : TextAlignment.Left,
                Margin = new Thickness(0, 1, 8, 0),
                VerticalAlignment = VerticalAlignment.Top
            };

            var itemBodyStack = new StackPanel { Spacing = 5 };
            RenderNestedContainerBlocks(itemBlock, itemBodyStack.Children, nestingDepth + 1);
            if (itemBodyStack.Children.Count == 0)
                continue;

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*")
            };
            rowGrid.Children.Add(markerBlock);
            Grid.SetColumn(itemBodyStack, 1);
            rowGrid.Children.Add(itemBodyStack);
            listStack.Children.Add(rowGrid);
        }

        return listStack.Children.Count > 0 ? listStack : null;
    }

    private static bool? TryExtractTaskListState(ListItemBlock itemBlock)
    {
        if (itemBlock.Count > 0 &&
            itemBlock[0] is ParagraphBlock { Inline.FirstChild: TaskList taskInline })
        {
            return taskInline.Checked;
        }

        return null;
    }

    private Control? BuildComplexQuoteControl(QuoteBlock quoteBlock, int nestingDepth)
    {
        var innerStack = new StackPanel { Spacing = 6 };
        if (nestingDepth >= MaxVisualNestingDepth)
        {
            RenderFlattenedContainerBlocksIterative(quoteBlock, innerStack.Children);
            return innerStack.Children.Count > 0 ? innerStack : null;
        }

        RenderNestedContainerBlocks(quoteBlock, innerStack.Children, nestingDepth + 1);
        if (innerStack.Children.Count == 0)
            return null;

        Thickness quotePad = nestingDepth < 3
            ? new Thickness(12, 8)
            : new Thickness(6, 4);

        return new Border
        {
            Tag = "markdown-blockquote",
            Background = ResolveBrush("Blush", "#F1E5E1"),
            BorderBrush = ResolveBrush("AccentRose", "#83475A"),
            BorderThickness = new Thickness(nestingDepth < 4 ? 3 : 2, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 6, 6, 0),
            Padding = quotePad,
            Child = innerStack
        };
    }

    private Control? BuildTableControl(Table table)
    {
        var rows = table.OfType<TableRow>().ToList();
        if (rows.Count == 0)
            return null;

        int colCount = Math.Max(1, Math.Max(
            table.ColumnDefinitions?.Count ?? 0,
            rows.Max(static r => r.OfType<TableCell>().Count())));

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("Auto", colCount))),
            RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("Auto", rows.Count)))
        };

        for (int r = 0; r < rows.Count; r++)
        {
            var tableRow = rows[r];
            bool isHeader = tableRow.IsHeader;
            var cells = tableRow.OfType<TableCell>().ToList();

            for (int c = 0; c < colCount; c++)
            {
                TextAlignment alignment = TextAlignment.Left;
                if (table.ColumnDefinitions is not null && c < table.ColumnDefinitions.Count)
                {
                    alignment = table.ColumnDefinitions[c].Alignment switch
                    {
                        TableColumnAlign.Center => TextAlignment.Center,
                        TableColumnAlign.Right => TextAlignment.Right,
                        _ => TextAlignment.Left
                    };
                }

                string cellSep = c > 0 ? "\t" : (r == 0 ? "\n\n" : "\n");
                Control cellContent;
                if (c < cells.Count)
                {
                    cellContent = BuildTableCellContent(cells[c], isHeader, alignment, cellSep);
                }
                else
                {
                    var emptyCell = new SelectableTextBlock
                    {
                        Text = "",
                        Tag = new SegmentMetadata(cellSep, [])
                    };
                    ConfigureChildSelectableTextBlock(emptyCell, isProse: false);
                    cellContent = emptyCell;
                }

                var cellBorder = new Border
                {
                    Background = isHeader
                        ? ResolveBrush("Sidebar", "#F8EEEA")
                        : ResolveBrush("Card", "#FFFEFC"),
                    BorderBrush = ResolveBrush("Rule", "#DFCECC"),
                    BorderThickness = new Thickness(
                        c == 0 ? 0 : 1,
                        0,
                        0,
                        r == rows.Count - 1 ? 0 : 1),
                    Padding = new Thickness(10, 6),
                    MinWidth = 64,
                    Child = cellContent
                };

                Grid.SetRow(cellBorder, r);
                Grid.SetColumn(cellBorder, c);
                grid.Children.Add(cellBorder);
            }
        }

        var tableScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = grid
        };

        return new Border
        {
            Tag = "markdown-table",
            Background = ResolveBrush("Card", "#FFFEFC"),
            BorderBrush = ResolveBrush("Rule", "#DFCECC"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = tableScroll
        };
    }

    private Control BuildTableCellContent(
        TableCell cell,
        bool isHeader,
        TextAlignment alignment,
        string separatorBefore)
    {
        var cellFlow = new ProseFlowBuilder(20.0);
        IBrush inkBrush = ResolveBrush("Ink", "#413238");

        foreach (var sub in cell)
        {
            if (sub is LeafBlock { Inline: { } inlineContainer })
            {
                cellFlow.EnsureLineBreak();
                PopulateInlinesIntoFlow(inlineContainer, cellFlow, new InlineRunStyle(
                    FontFamily: null,
                    FontSize: 13.0,
                    Bold: isHeader,
                    BoldWeight: FontWeight.SemiBold,
                    Italic: false,
                    Strikethrough: false,
                    Foreground: inkBrush,
                    HardBreakContinuationPrefix: null));
            }
            else if (sub is CodeBlock cb)
            {
                string code = ExtractLeafLines(cb);
                if (code.Length > 0)
                {
                    cellFlow.EnsureLineBreak();
                    cellFlow.AppendRun(new Run(code)
                    {
                        FontFamily = ResolveFont("MonoFont", DefaultMonoFont),
                        FontSize = 12.0,
                        Foreground = inkBrush
                    });
                }
            }
        }

        var tb = new SelectableTextBlock
        {
            FontFamily = ResolveFont("SansFont", DefaultSansFont),
            FontSize = 13.0,
            LineHeight = 20.0,
            FontWeight = isHeader ? FontWeight.SemiBold : FontWeight.Normal,
            FontFeatures = TabularFeatures,
            Foreground = inkBrush,
            TextAlignment = alignment,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(0, 1, 0, 2),
            ClipToBounds = false,
            MaxWidth = 360,
            Tag = new SegmentMetadata(separatorBefore, cellFlow.Links.Count > 0 ? cellFlow.Links.ToArray() : [])
        };
        ConfigureChildSelectableTextBlock(tb, isProse: false);

        if (tb.Inlines is { } inlines)
        {
            foreach (Run run in cellFlow.Runs)
            {
                inlines.Add(run);
            }
        }

        return tb;
    }

    private void PopulateInlinesIntoFlow(
        ContainerInline container,
        ProseFlowBuilder flow,
        InlineRunStyle baseStyle)
    {
        if (container.FirstChild is null)
            return;

        var stack = new Stack<(Markdig.Syntax.Inlines.Inline Current, InlineRunStyle Style)>();
        stack.Push((container.FirstChild, baseStyle));
        int steps = 0;

        while (stack.Count > 0 && steps++ < MaxIterativeAstSteps)
        {
            var (current, curStyle) = stack.Pop();
            if (current.NextSibling is not null)
            {
                stack.Push((current.NextSibling, curStyle));
            }

            switch (current)
            {
                case TaskList:
                    break;

                case LiteralInline literal:
                {
                    string text = literal.Content.ToString();
                    if (text.Length > 0)
                    {
                        flow.AppendRun(CreateStyledFlowRun(text, curStyle));
                    }
                    break;
                }

                case CodeInline codeInline:
                {
                    string code = codeInline.Content;
                    if (code.Length > 0)
                    {
                        var codeRun = new Run(code)
                        {
                            FontFamily = ResolveFont("MonoFont", DefaultMonoFont),
                            FontSize = Math.Max(11.5, curStyle.FontSize - 1.5),
                            Background = ResolveBrush("CodeSurface", "#F7EFEA"),
                            Foreground = ResolveBrush("AccentRose", "#83475A"),
                            FontWeight = curStyle.Bold ? FontWeight.SemiBold : FontWeight.Normal
                        };
                        if (curStyle.Strikethrough)
                        {
                            codeRun.TextDecorations = CreateStrikethroughDecoration();
                        }
                        flow.AppendRun(codeRun);
                    }
                    break;
                }

                case EmphasisInline emphasis:
                {
                    bool addBold = emphasis.DelimiterChar is '*' or '_' && emphasis.DelimiterCount >= 2;
                    bool addItalic = emphasis.DelimiterChar is '*' or '_' && emphasis.DelimiterCount is 1 or 3;
                    bool addStrike = emphasis.DelimiterChar == '~';
                    if (emphasis.FirstChild is not null)
                    {
                        FontWeight nextWeight = addBold
                            ? (curStyle.Bold && curStyle.BoldWeight == FontWeight.Medium ? FontWeight.Bold : curStyle.BoldWeight)
                            : curStyle.BoldWeight;
                        stack.Push((emphasis.FirstChild, curStyle with
                        {
                            Bold = curStyle.Bold || addBold,
                            BoldWeight = nextWeight,
                            Italic = curStyle.Italic || addItalic,
                            Strikethrough = curStyle.Strikethrough || addStrike
                        }));
                    }
                    break;
                }

                case LineBreakInline lineBreak:
                {
                    if (lineBreak.IsHard)
                    {
                        flow.AppendRun(new Run("\n"));
                        if (!string.IsNullOrEmpty(curStyle.HardBreakContinuationPrefix))
                        {
                            flow.AppendRun(new Run(curStyle.HardBreakContinuationPrefix)
                            {
                                Foreground = ResolveBrush("AccentRose", "#83475A"),
                                FontWeight = FontWeight.SemiBold
                            });
                        }
                    }
                    else
                    {
                        flow.AppendRun(CreateStyledFlowRun(" ", curStyle));
                    }
                    break;
                }

                case HtmlInline htmlInline:
                {
                    string literalTag = htmlInline.Tag;
                    if (!string.IsNullOrEmpty(literalTag))
                    {
                        flow.AppendRun(CreateStyledFlowRun(literalTag, curStyle));
                    }
                    break;
                }

                case HtmlEntityInline entityInline:
                {
                    string decoded = entityInline.Transcoded.ToString();
                    if (decoded.Length > 0)
                    {
                        flow.AppendRun(CreateStyledFlowRun(decoded, curStyle));
                    }
                    break;
                }

                case AutolinkInline autoLink:
                {
                    string rawUrl = autoLink.Url ?? "";
                    EmitLinkOrPlainTextIntoFlow(
                        label: rawUrl,
                        rawUrl: autoLink.IsEmail ? $"mailto:{rawUrl}" : rawUrl,
                        isImage: false,
                        flow: flow,
                        style: curStyle);
                    break;
                }

                case LinkInline linkInline:
                {
                    var labelBuilder = new StringBuilder();
                    AppendInlineContainerPlainText(linkInline, labelBuilder);
                    string label = labelBuilder.ToString().Trim();
                    string rawUrl = linkInline.Url ?? "";

                    if (label.Length == 0)
                    {
                        label = TryValidateExternalHttpUri(rawUrl, out Uri? fallbackUri) && fallbackUri is not null
                            ? fallbackUri.AbsoluteUri
                            : "";
                    }

                    EmitLinkOrPlainTextIntoFlow(
                        label: label,
                        rawUrl: rawUrl,
                        isImage: linkInline.IsImage,
                        flow: flow,
                        style: curStyle);
                    break;
                }

                case ContainerInline genericContainer:
                    if (genericContainer.FirstChild is not null)
                    {
                        stack.Push((genericContainer.FirstChild, curStyle));
                    }
                    break;
            }
        }
    }

    private void EmitLinkOrPlainTextIntoFlow(
        string label,
        string rawUrl,
        bool isImage,
        ProseFlowBuilder flow,
        InlineRunStyle style)
    {
        if (isImage)
        {
            string altLabel = string.IsNullOrWhiteSpace(label) ? "[Image]" : $"[Image: {label}]";
            flow.AppendRun(CreateStyledFlowRun(altLabel, style with { Italic = true }));
            return;
        }

        if (TryValidateExternalHttpUri(rawUrl, out Uri? safeUri) && safeUri is not null)
        {
            string display = string.IsNullOrWhiteSpace(label) ? safeUri.AbsoluteUri : label;
            var linkRun = new Run(display)
            {
                Foreground = ResolveBrush("AccentRose", "#83475A"),
                FontWeight = style.Bold ? FontWeight.Bold : FontWeight.Medium,
                FontStyle = style.Italic ? FontStyle.Italic : FontStyle.Normal,
                TextDecorations = CreateUnderlineDecoration(style.Strikethrough)
            };
            if (style.FontFamily is not null)
            {
                linkRun.FontFamily = style.FontFamily;
            }
            if (Math.Abs(style.FontSize - 14.0) > 0.01)
            {
                linkRun.FontSize = style.FontSize;
            }

            int startChar = flow.CharLength;
            flow.AppendRun(linkRun);
            int endChar = flow.CharLength;
            if (endChar > startChar)
            {
                flow.RecordLink(new MarkdownLinkSpan(startChar, endChar, safeUri, display));
            }
            return;
        }

        // Unsafe / disallowed scheme (javascript:, file:, sandbox:, data:, vbscript:, ms-*, etc.):
        // render strictly as a plain non-clickable Run.
        if (!string.IsNullOrWhiteSpace(label))
        {
            string safeLabel = MessageCard.IsSandboxOrLocalArtifactUriNormalized(label, out string? labelHint)
                ? (labelHint ?? "")
                : label;
            if (!string.IsNullOrWhiteSpace(safeLabel))
            {
                flow.AppendRun(CreateStyledFlowRun(safeLabel, style));
            }
        }
    }

    private async Task ActivateExternalUriAsync(Uri safeUri)
    {
        if (!string.Equals(safeUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(safeUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        LastActivatedExternalUri = safeUri;

        if (ExternalLinkHandler is not null)
        {
            await ExternalLinkHandler(safeUri);
            return;
        }

        if (!AllowDefaultBrowserNavigation)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(safeUri.AbsoluteUri)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore OS shell launch failure in restricted environments.
        }
    }

    private static Run CreateStyledFlowRun(string text, InlineRunStyle style)
    {
        var run = new Run(text)
        {
            FontWeight = style.Bold ? style.BoldWeight : FontWeight.Normal,
            FontStyle = style.Italic ? FontStyle.Italic : FontStyle.Normal
        };
        if (style.FontFamily is not null)
        {
            run.FontFamily = style.FontFamily;
        }
        if (Math.Abs(style.FontSize - 14.0) > 0.01)
        {
            run.FontSize = style.FontSize;
        }
        if (style.Foreground is not null)
        {
            run.Foreground = style.Foreground;
        }
        if (style.Strikethrough)
        {
            run.TextDecorations = CreateStrikethroughDecoration();
        }
        return run;
    }

    private static TextDecorationCollection CreateStrikethroughDecoration()
    {
        var collection = new TextDecorationCollection
        {
            new TextDecoration { Location = TextDecorationLocation.Strikethrough }
        };
        return collection;
    }

    private static TextDecorationCollection CreateUnderlineDecoration(bool includeStrikethrough)
    {
        var collection = new TextDecorationCollection
        {
            new TextDecoration { Location = TextDecorationLocation.Underline }
        };
        if (includeStrikethrough)
        {
            collection.Add(new TextDecoration { Location = TextDecorationLocation.Strikethrough });
        }
        return collection;
    }

    private static void ConfigureChildSelectableTextBlock(SelectableTextBlock tb, bool isProse)
    {
        tb.SelectionForegroundBrush = null;
        tb.Focusable = false;
        tb.IsTabStop = false;
        tb.ContextMenu = null;

        if (isProse)
        {
            tb.Padding = new Thickness(0, 1, 0, 3);
            tb.ClipToBounds = false;
        }
    }

    private static SelectableTextBlock CreateSelectableProseBlock(
        string literalText,
        double fontSize,
        double lineHeight,
        IBrush foreground,
        FontFamily fontFamily,
        bool isProse)
    {
        var tb = new SelectableTextBlock
        {
            Text = literalText,
            FontSize = fontSize,
            LineHeight = lineHeight,
            Foreground = foreground,
            FontFamily = fontFamily,
            TextWrapping = TextWrapping.Wrap,
            Tag = new SegmentMetadata("\n\n", [])
        };
        ConfigureChildSelectableTextBlock(tb, isProse);
        return tb;
    }

    private static string ExtractLeafLines(LeafBlock leafBlock)
    {
        if (leafBlock.Lines.Lines is null || leafBlock.Lines.Count == 0)
            return "";

        var sb = new StringBuilder();
        for (int i = 0; i < leafBlock.Lines.Count; i++)
        {
            if (i > 0)
                sb.Append('\n');
            sb.Append(leafBlock.Lines.Lines[i].Slice.ToString());
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static void AppendPlainBlockLine(StringBuilder sink, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        if (sink.Length > 0)
            sink.Append('\n');
        sink.Append(text.TrimEnd());
    }

    private static void AppendContainerPlainText(ContainerBlock rootContainer, StringBuilder sink)
    {
        var workStack = new Stack<(ContainerBlock Container, int Index)>();
        workStack.Push((rootContainer, 0));
        int steps = 0;

        while (workStack.Count > 0 && steps++ < MaxIterativeAstSteps)
        {
            var (curr, idx) = workStack.Pop();
            if (idx >= curr.Count)
                continue;

            workStack.Push((curr, idx + 1));
            Block block = curr[idx];

            switch (block)
            {
                case HeadingBlock h when h.Inline is not null:
                {
                    var line = new StringBuilder();
                    AppendInlineContainerPlainText(h.Inline, line);
                    AppendPlainBlockLine(sink, line.ToString());
                    break;
                }
                case ParagraphBlock p when p.Inline is not null:
                {
                    var line = new StringBuilder();
                    AppendInlineContainerPlainText(p.Inline, line);
                    AppendPlainBlockLine(sink, line.ToString());
                    break;
                }
                case CodeBlock cb:
                    AppendPlainBlockLine(sink, ExtractLeafLines(cb));
                    break;
                case HtmlBlock hb:
                    AppendPlainBlockLine(sink, ExtractLeafLines(hb));
                    break;
                case Table tbl:
                {
                    foreach (var row in tbl.OfType<TableRow>())
                    {
                        var cells = new List<string>();
                        foreach (var cell in row.OfType<TableCell>())
                        {
                            var cellBuf = new StringBuilder();
                            AppendCellPlainTextIterative(cell, cellBuf);
                            if (cellBuf.Length > 0)
                                cells.Add(cellBuf.ToString().Trim());
                        }
                        if (cells.Count > 0)
                            AppendPlainBlockLine(sink, string.Join(" | ", cells));
                    }
                    break;
                }
                case ContainerBlock sub:
                    workStack.Push((sub, 0));
                    break;
            }
        }
    }

    private static void AppendCellPlainTextIterative(ContainerBlock cellContainer, StringBuilder sink)
    {
        var cellStack = new Stack<(ContainerBlock Container, int Index)>();
        cellStack.Push((cellContainer, 0));
        int steps = 0;

        while (cellStack.Count > 0 && steps++ < MaxIterativeAstSteps)
        {
            var (curr, idx) = cellStack.Pop();
            if (idx >= curr.Count)
                continue;

            cellStack.Push((curr, idx + 1));
            Block b = curr[idx];
            if (b is LeafBlock { Inline: { } inl })
            {
                var line = new StringBuilder();
                AppendInlineContainerPlainText(inl, line);
                AppendPlainBlockLine(sink, line.ToString());
            }
            else if (b is CodeBlock cb)
            {
                AppendPlainBlockLine(sink, ExtractLeafLines(cb));
            }
            else if (b is ContainerBlock sub)
            {
                cellStack.Push((sub, 0));
            }
        }
    }

    private static void AppendInlineContainerPlainText(ContainerInline container, StringBuilder sink)
    {
        if (container.FirstChild is null)
            return;

        var stack = new Stack<Markdig.Syntax.Inlines.Inline>();
        stack.Push(container.FirstChild);
        int steps = 0;

        while (stack.Count > 0 && steps++ < MaxIterativeAstSteps)
        {
            Markdig.Syntax.Inlines.Inline current = stack.Pop();
            if (current.NextSibling is not null)
            {
                stack.Push(current.NextSibling);
            }

            switch (current)
            {
                case TaskList:
                    break;
                case LiteralInline lit:
                    sink.Append(lit.Content.ToString());
                    break;
                case CodeInline code:
                    sink.Append(code.Content);
                    break;
                case LineBreakInline lb:
                    sink.Append(lb.IsHard ? '\n' : ' ');
                    break;
                case HtmlInline html:
                    sink.Append(html.Tag);
                    break;
                case HtmlEntityInline ent:
                    sink.Append(ent.Transcoded.ToString());
                    break;
                case AutolinkInline auto:
                    if (!MessageCard.IsSandboxOrLocalArtifactUriNormalized(auto.Url, out string? autoHint))
                        sink.Append(auto.Url);
                    else if (!string.IsNullOrWhiteSpace(autoHint))
                        sink.Append(autoHint);
                    break;
                case LinkInline link:
                {
                    var sub = new StringBuilder();
                    if (link.FirstChild is not null)
                    {
                        AppendInlineSubtreePlainTextIterative(link.FirstChild, sub);
                    }
                    string label = sub.ToString();
                    if (label.Length > 0)
                    {
                        if (!MessageCard.IsSandboxOrLocalArtifactUriNormalized(label, out string? lblHint))
                        {
                            sink.Append(label);
                        }
                        else if (!string.IsNullOrWhiteSpace(lblHint))
                        {
                            sink.Append(lblHint);
                        }
                    }
                    else if (TryValidateExternalHttpUri(link.Url, out Uri? u) && u is not null)
                    {
                        sink.Append(u.AbsoluteUri);
                    }
                    break;
                }
                case ContainerInline inner:
                    if (inner.FirstChild is not null)
                    {
                        stack.Push(inner.FirstChild);
                    }
                    break;
            }
        }
    }

    private static void AppendInlineSubtreePlainTextIterative(Markdig.Syntax.Inlines.Inline firstChild, StringBuilder sink)
    {
        var subStack = new Stack<Markdig.Syntax.Inlines.Inline>();
        subStack.Push(firstChild);
        int steps = 0;

        while (subStack.Count > 0 && steps++ < MaxIterativeAstSteps)
        {
            Markdig.Syntax.Inlines.Inline cur = subStack.Pop();
            if (cur.NextSibling is not null)
            {
                subStack.Push(cur.NextSibling);
            }

            switch (cur)
            {
                case LiteralInline lit:
                    sink.Append(lit.Content.ToString());
                    break;
                case CodeInline code:
                    sink.Append(code.Content);
                    break;
                case LineBreakInline lb:
                    sink.Append(lb.IsHard ? '\n' : ' ');
                    break;
                case HtmlInline html:
                    sink.Append(html.Tag);
                    break;
                case HtmlEntityInline ent:
                    sink.Append(ent.Transcoded.ToString());
                    break;
                case ContainerInline inner when inner.FirstChild is not null:
                    subStack.Push(inner.FirstChild);
                    break;
            }
        }
    }

    private double ResolveProseLineHeight()
    {
        if (Application.Current is { } app &&
            app.TryFindResource("ProseLineHeight", ActualThemeVariant, out object? found) &&
            found is double lh &&
            lh >= DefaultProseLineHeight)
        {
            return lh;
        }

        return DefaultProseLineHeight;
    }

    private void EnsureSegmentsReady()
    {
        if (_hasPendingMarkdown)
        {
            FlushPendingRender();
        }
        else if (_blocksRoot.Children.Count > 0 && _selectableSegments.Count == 0)
        {
            RebuildSelectableSegmentsRegistry();
        }
    }

    private void ResetSelectionAndInteractionState(bool clearRegistry)
    {
        _isDraggingSelection = false;
        _pressedLink = null;
        _selectionAnchor = null;
        _multiClickInitialRange = null;
        _maxDragDistance = 0.0;
        _focusedLinkIndex = -1;
        ClearHoveredLinkFeedback();
        ClearSelection();
        ContextMenu = null;

        if (clearRegistry)
        {
            _selectableSegments.Clear();
            _renderedLinks.Clear();
            IsTabStop = false;
            AutomationProperties.SetHelpText(this, null);
        }
    }

    private void RebuildSelectableSegmentsRegistry()
    {
        _selectableSegments.Clear();
        _renderedLinks.Clear();

        var walkStack = new Stack<Control>();
        for (int i = _blocksRoot.Children.Count - 1; i >= 0; i--)
        {
            walkStack.Push(_blocksRoot.Children[i]);
        }

        while (walkStack.Count > 0)
        {
            Control node = walkStack.Pop();
            if (node is SelectableTextBlock tb)
            {
                ConfigureChildSelectableTextBlock(tb, isProse: false);
                SegmentMetadata meta = tb.Tag as SegmentMetadata ?? new SegmentMetadata("\n\n", []);
                int segIdx = _selectableSegments.Count;
                _selectableSegments.Add(new SelectableSegment(tb, meta.SeparatorBefore, meta.Links));

                foreach (MarkdownLinkSpan span in meta.Links)
                {
                    _renderedLinks.Add(new RenderedMarkdownLink(
                        SegmentIndex: segIdx,
                        StartChar: span.StartChar,
                        EndChar: span.EndChar,
                        Uri: span.SafeUri,
                        DisplayLabel: span.DisplayLabel));
                }
                continue;
            }

            if (node is Panel panel)
            {
                for (int i = panel.Children.Count - 1; i >= 0; i--)
                {
                    walkStack.Push(panel.Children[i]);
                }
            }
            else if (node is ContentControl { Content: Control contentCtrl })
            {
                walkStack.Push(contentCtrl);
            }
            else if (node is Decorator { Child: Control childCtrl })
            {
                walkStack.Push(childCtrl);
            }
        }

        IsTabStop = _renderedLinks.Count > 0;
        if (_renderedLinks.Count == 0)
        {
            _focusedLinkIndex = -1;
            AutomationProperties.SetHelpText(this, null);
        }
        else if (_focusedLinkIndex >= _renderedLinks.Count)
        {
            _focusedLinkIndex = 0;
        }
    }

    private static string GetSegmentText(SelectableTextBlock tb) =>
        tb.Inlines is { Count: > 0 } inl
            ? (inl.Text ?? "")
            : (tb.Text ?? "");

    private static int GetSegmentTextLength(SelectableTextBlock tb) =>
        tb.Inlines is { Count: > 0 } inl
            ? (inl.Text?.Length ?? 0)
            : (tb.Text?.Length ?? 0);

    internal IReadOnlyList<SelectableTextBlock> GetSelectableBlocksForSelfCheck()
    {
        if (_hasPendingMarkdown)
            FlushPendingRender();
        if (_blocksRoot.Children.Count > 0 && _selectableSegments.Count == 0)
            RebuildSelectableSegmentsRegistry();

        var blocks = new SelectableTextBlock[_selectableSegments.Count];
        for (int i = 0; i < _selectableSegments.Count; i++)
            blocks[i] = _selectableSegments[i].Block;
        return blocks;
    }

    internal void SelectAllText()
    {
        if (_hasPendingMarkdown)
            FlushPendingRender();
        if (_blocksRoot.Children.Count > 0 && _selectableSegments.Count == 0)
            RebuildSelectableSegmentsRegistry();
        if (_selectableSegments.Count == 0)
            return;

        int lastIdx = _selectableSegments.Count - 1;
        int lastLen = GetSegmentTextLength(_selectableSegments[lastIdx].Block);
        _selectionAnchor = new DocumentPosition(0, 0);
        ApplySelectionRange(new DocumentPosition(0, 0), new DocumentPosition(lastIdx, lastLen));
    }

    internal void SelectAcrossSegmentsForSelfCheck(int startSegment, int startChar, int endSegment, int endChar)
    {
        if (_hasPendingMarkdown)
            FlushPendingRender();
        if (_blocksRoot.Children.Count > 0 && _selectableSegments.Count == 0)
            RebuildSelectableSegmentsRegistry();
        if (_selectableSegments.Count == 0)
            return;

        int sSeg = Math.Clamp(startSegment, 0, _selectableSegments.Count - 1);
        int eSeg = Math.Clamp(endSegment, 0, _selectableSegments.Count - 1);
        var startPos = new DocumentPosition(sSeg, startChar);
        var endPos = new DocumentPosition(eSeg, endChar);
        _selectionAnchor = startPos;
        ApplySelectionRange(startPos, endPos);
    }

    internal void ClearSelection()
    {
        foreach (SelectableSegment seg in _selectableSegments)
        {
            seg.Block.SelectionStart = 0;
            seg.Block.SelectionEnd = 0;
        }
    }

    internal bool HasNonEmptySelection()
    {
        foreach (SelectableSegment seg in _selectableSegments)
        {
            int segLen = GetSegmentTextLength(seg.Block);
            int s = Math.Clamp(Math.Min(seg.Block.SelectionStart, seg.Block.SelectionEnd), 0, segLen);
            int e = Math.Clamp(Math.Max(seg.Block.SelectionStart, seg.Block.SelectionEnd), 0, segLen);
            if (e > s)
                return true;
        }
        return false;
    }

    internal string GetSelectedText()
    {
        if (_selectableSegments.Count == 0)
            return "";

        var sb = new StringBuilder();
        bool hasEmittedAny = false;
        string pendingSeparator = "";

        foreach (SelectableSegment seg in _selectableSegments)
        {
            string fullText = GetSegmentText(seg.Block);
            int segLen = fullText.Length;
            int s = Math.Clamp(Math.Min(seg.Block.SelectionStart, seg.Block.SelectionEnd), 0, segLen);
            int e = Math.Clamp(Math.Max(seg.Block.SelectionStart, seg.Block.SelectionEnd), 0, segLen);

            if (e <= s)
            {
                if (hasEmittedAny && segLen == 0)
                {
                    pendingSeparator = MergeSegmentSeparators(pendingSeparator, seg.SeparatorBefore);
                }
                continue;
            }

            if (hasEmittedAny)
            {
                string sep = pendingSeparator.Length > 0
                    ? MergeSegmentSeparators(pendingSeparator, seg.SeparatorBefore)
                    : seg.SeparatorBefore;
                sb.Append(sep);
                pendingSeparator = "";
            }

            sb.Append(fullText, s, e - s);
            hasEmittedAny = true;
        }

        return sb.ToString();
    }

    private static string MergeSegmentSeparators(string first, string second)
    {
        if (first == "\n\n" || second == "\n\n")
            return "\n\n";
        if (first == "\n" || second == "\n")
            return "\n";
        return second.Length > 0 ? second : first;
    }

    internal async Task<string> CopySelectionAsync()
    {
        string selected = GetSelectedText();
        if (selected.Length == 0)
            return "";

        LastCopiedSelection = selected;
        if (CopySelectionHandler is not null)
        {
            await CopySelectionHandler(selected);
        }
        else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(selected);
        }

        return selected;
    }

    private void ApplySelectionRange(DocumentPosition posA, DocumentPosition posB)
    {
        if (_selectableSegments.Count == 0)
            return;

        (DocumentPosition minPos, DocumentPosition maxPos) = ComparePositions(posA, posB) <= 0
            ? (posA, posB)
            : (posB, posA);

        int minSeg = Math.Clamp(minPos.SegmentIndex, 0, _selectableSegments.Count - 1);
        int maxSeg = Math.Clamp(maxPos.SegmentIndex, 0, _selectableSegments.Count - 1);

        for (int i = 0; i < _selectableSegments.Count; i++)
        {
            SelectableTextBlock tb = _selectableSegments[i].Block;
            int segLen = GetSegmentTextLength(tb);

            if (i < minSeg || i > maxSeg)
            {
                tb.SelectionStart = 0;
                tb.SelectionEnd = 0;
            }
            else if (minSeg == maxSeg)
            {
                int s = Math.Clamp(minPos.CharIndex, 0, segLen);
                int e = Math.Clamp(maxPos.CharIndex, 0, segLen);
                tb.SelectionStart = Math.Min(s, e);
                tb.SelectionEnd = Math.Max(s, e);
            }
            else if (i == minSeg)
            {
                tb.SelectionStart = Math.Clamp(minPos.CharIndex, 0, segLen);
                tb.SelectionEnd = segLen;
            }
            else if (i == maxSeg)
            {
                tb.SelectionStart = 0;
                tb.SelectionEnd = Math.Clamp(maxPos.CharIndex, 0, segLen);
            }
            else
            {
                tb.SelectionStart = 0;
                tb.SelectionEnd = segLen;
            }
        }
    }

    private static int ComparePositions(DocumentPosition a, DocumentPosition b)
    {
        int segCmp = a.SegmentIndex.CompareTo(b.SegmentIndex);
        return segCmp != 0 ? segCmp : a.CharIndex.CompareTo(b.CharIndex);
    }

    internal async Task<bool> SimulatePointerGestureForSelfCheckAsync(Point pressInPresenter, Point releaseInPresenter)
    {
        if (_hasPendingMarkdown)
            FlushPendingRender();
        if (_blocksRoot.Children.Count > 0 && _selectableSegments.Count == 0)
            RebuildSelectableSegmentsRegistry();

        double dragDistance = EuclideanDistance(pressInPresenter, releaseInPresenter);
        RenderedMarkdownLink? pressedLink = ResolveLinkAtPresenterPoint(pressInPresenter, out _);
        DocumentPosition anchor = ResolveDocumentPosition(pressInPresenter);

        _pressPoint = pressInPresenter;
        _maxDragDistance = dragDistance;
        _pressedLink = pressedLink;
        _selectionAnchor = anchor;
        _isDraggingSelection = false;
        ClearSelection();

        if (dragDistance >= 4.0 || (pressedLink is null && dragDistance > 0.5))
        {
            DocumentPosition endPos = ResolveDocumentPosition(releaseInPresenter);
            ApplySelectionRange(anchor, endPos);
        }

        RenderedMarkdownLink? releasedLink = ResolveLinkAtPresenterPoint(releaseInPresenter, out _);
        if (pressedLink is not null &&
            dragDistance < 4.0 &&
            !HasNonEmptySelection() &&
            releasedLink is not null &&
            releasedLink.SegmentIndex == pressedLink.SegmentIndex &&
            releasedLink.StartChar == pressedLink.StartChar)
        {
            await ActivateExternalUriAsync(pressedLink.Uri);
            return true;
        }

        return false;
    }

    private Rect GetSegmentRectInPresenter(SelectableTextBlock tb)
    {
        if (tb.TranslatePoint(default, this) is { } translated)
        {
            return new Rect(translated, tb.Bounds.Size);
        }

        double x = 0.0;
        double y = 0.0;
        Visual? cur = tb;
        while (cur is not null && !ReferenceEquals(cur, this))
        {
            x += cur.Bounds.X;
            y += cur.Bounds.Y;
            cur = cur.GetVisualParent();
        }
        return new Rect(x, y, tb.Bounds.Width, tb.Bounds.Height);
    }

    private static MarkdownLinkSpan? HitTestLinkAtPoint(
        SelectableTextBlock tb,
        IReadOnlyList<MarkdownLinkSpan> links,
        Point ptInTb)
    {
        if (links.Count == 0)
            return null;

        Point layoutPt = new(ptInTb.X - tb.Padding.Left, ptInTb.Y - tb.Padding.Top);
        TextLayout layout = tb.TextLayout;
        double maxLayoutX = Math.Max(
            layout.WidthIncludingTrailingWhitespace,
            Math.Max(0.0, tb.Bounds.Width - tb.Padding.Left - tb.Padding.Right));
        if (layoutPt.X < 0 || layoutPt.Y < 0 ||
            layoutPt.X > maxLayoutX + 2.0 ||
            layoutPt.Y > layout.Height + 2.0)
        {
            return null;
        }

        TextHitTestResult hit = layout.HitTestPoint(layoutPt);
        if (!hit.IsInside)
            return null;

        int hitChar = hit.CharacterHit.FirstCharacterIndex;
        foreach (MarkdownLinkSpan span in links)
        {
            if (hitChar >= span.StartChar && hitChar < span.EndChar)
                return span;
        }

        return null;
    }

    private RenderedMarkdownLink? ResolveLinkAtPresenterPoint(
        Point ptInPresenter,
        out SelectableTextBlock? hitBlock)
    {
        hitBlock = null;
        for (int i = 0; i < _selectableSegments.Count; i++)
        {
            SelectableSegment seg = _selectableSegments[i];
            Rect rect = GetSegmentRectInPresenter(seg.Block);
            if (!rect.Contains(ptInPresenter))
                continue;

            hitBlock = seg.Block;
            if (seg.Links.Count == 0)
                return null;

            Point ptInTb = ptInPresenter - rect.Position;
            MarkdownLinkSpan? span = HitTestLinkAtPoint(seg.Block, seg.Links, ptInTb);
            if (span is null)
                return null;

            return new RenderedMarkdownLink(
                SegmentIndex: i,
                StartChar: span.StartChar,
                EndChar: span.EndChar,
                Uri: span.SafeUri,
                DisplayLabel: span.DisplayLabel);
        }

        return null;
    }

    private static int ResolveCharIndexInBlock(SelectableTextBlock tb, Point ptInTb)
    {
        int segLen = GetSegmentTextLength(tb);
        if (segLen == 0)
            return 0;

        TextLayout layout = tb.TextLayout;
        double maxLayoutX = Math.Max(
            layout.WidthIncludingTrailingWhitespace,
            Math.Max(0.0, tb.Bounds.Width - tb.Padding.Left - tb.Padding.Right));
        double lx = Math.Clamp(ptInTb.X - tb.Padding.Left, 0.0, maxLayoutX);
        double ly = Math.Clamp(ptInTb.Y - tb.Padding.Top, 0.0, Math.Max(0.0, layout.Height - 0.1));
        TextHitTestResult hit = layout.HitTestPoint(new Point(lx, ly));
        int caret = hit.CharacterHit.FirstCharacterIndex + hit.CharacterHit.TrailingLength;
        return Math.Clamp(caret, 0, segLen);
    }

    private DocumentPosition ResolveDocumentPosition(Point ptInPresenter)
    {
        if (_selectableSegments.Count == 0)
            return new DocumentPosition(0, 0);

        int count = _selectableSegments.Count;
        var rects = new Rect[count];
        for (int i = 0; i < count; i++)
        {
            rects[i] = GetSegmentRectInPresenter(_selectableSegments[i].Block);
            if (rects[i].Contains(ptInPresenter))
            {
                return new DocumentPosition(
                    i,
                    ResolveCharIndexInBlock(_selectableSegments[i].Block, ptInPresenter - rects[i].Position));
            }
        }

        if (ptInPresenter.Y < rects[0].Top)
            return new DocumentPosition(0, 0);

        int lastIdx = count - 1;
        if (ptInPresenter.Y > rects[lastIdx].Bottom)
            return new DocumentPosition(lastIdx, GetSegmentTextLength(_selectableSegments[lastIdx].Block));

        // Check segments sharing the vertical band (prose/code row or multi-column table row)
        int bandFirst = -1;
        int bandLast = -1;
        for (int i = 0; i < count; i++)
        {
            if (ptInPresenter.Y >= rects[i].Top - 1.0 && ptInPresenter.Y <= rects[i].Bottom + 1.0)
            {
                if (bandFirst < 0)
                    bandFirst = i;
                bandLast = i;
            }
        }

        if (bandFirst >= 0)
        {
            for (int i = bandFirst; i <= bandLast; i++)
            {
                if (ptInPresenter.X <= rects[i].Right)
                {
                    if (ptInPresenter.X < rects[i].Left && i > bandFirst)
                    {
                        int prev = i - 1;
                        return new DocumentPosition(prev, GetSegmentTextLength(_selectableSegments[prev].Block));
                    }
                    return new DocumentPosition(
                        i,
                        ResolveCharIndexInBlock(_selectableSegments[i].Block, ptInPresenter - rects[i].Position));
                }
            }

            return new DocumentPosition(
                bandLast,
                ResolveCharIndexInBlock(_selectableSegments[bandLast].Block, ptInPresenter - rects[bandLast].Position));
        }

        // Pointer is in the vertical gap between two rows/blocks
        int aboveIdx = 0;
        for (int i = 0; i < count; i++)
        {
            if (rects[i].Bottom <= ptInPresenter.Y)
                aboveIdx = i;
        }
        return new DocumentPosition(aboveIdx, GetSegmentTextLength(_selectableSegments[aboveIdx].Block));
    }

    private void SelectWordOrLineAt(DocumentPosition hit, bool selectWholeLine)
    {
        if (hit.SegmentIndex < 0 || hit.SegmentIndex >= _selectableSegments.Count)
            return;

        string text = GetSegmentText(_selectableSegments[hit.SegmentIndex].Block);
        if (text.Length == 0)
            return;

        int pos = Math.Clamp(hit.CharIndex, 0, text.Length - 1);
        if (pos > 0 && char.IsLowSurrogate(text[pos]) && char.IsHighSurrogate(text[pos - 1]))
            pos--;

        int start = pos;
        int end = (pos + 1 < text.Length && char.IsHighSurrogate(text[pos]) && char.IsLowSurrogate(text[pos + 1]))
            ? pos + 2
            : pos + 1;

        if (selectWholeLine)
        {
            while (start > 0 && text[start - 1] != '\n')
                start--;
            while (end < text.Length && text[end] != '\n')
                end++;
            if (start > 0 && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
                start--;
            if (end > 0 && end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
                end++;
        }
        else
        {
            static bool IsWordCodePointAt(string s, int index, out int charCount)
            {
                if (char.IsHighSurrogate(s[index]) && index + 1 < s.Length && char.IsLowSurrogate(s[index + 1]))
                {
                    charCount = 2;
                    return char.IsLetterOrDigit(s, index);
                }

                charCount = 1;
                char c = s[index];
                return char.IsLetterOrDigit(c) || c == '_';
            }

            if (IsWordCodePointAt(text, pos, out _))
            {
                while (start > 0)
                {
                    int stepBack = (start >= 2 && char.IsLowSurrogate(text[start - 1]) && char.IsHighSurrogate(text[start - 2]))
                        ? 2
                        : 1;
                    if (!IsWordCodePointAt(text, start - stepBack, out _))
                        break;
                    start -= stepBack;
                }

                while (end < text.Length)
                {
                    if (!IsWordCodePointAt(text, end, out int stepFwd))
                        break;
                    end += stepFwd;
                }
            }
        }

        var anchor = new DocumentPosition(hit.SegmentIndex, start);
        var tail = new DocumentPosition(hit.SegmentIndex, end);
        _selectionAnchor = anchor;
        _multiClickInitialRange = (hit.SegmentIndex, start, end);
        ApplySelectionRange(anchor, tail);
    }

    private static double EuclideanDistance(Point a, Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private bool IsInteractiveChildSource(object? source)
    {
        Visual? cur = source as Visual;
        while (cur is not null && !ReferenceEquals(cur, this))
        {
            if (cur is Button or ScrollBar or Thumb or Track or MenuItem)
                return true;
            cur = cur.GetVisualParent();
        }
        return false;
    }

    private void ClearHoveredLinkFeedback()
    {
        if (_lastHoveredBlock is not null)
        {
            ToolTip.SetTip(_lastHoveredBlock, null);
            _lastHoveredBlock = null;
        }
        Cursor = null;
    }

    private void UpdateHoveredLinkFeedback(Point ptInPresenter)
    {
        RenderedMarkdownLink? link = ResolveLinkAtPresenterPoint(ptInPresenter, out SelectableTextBlock? hitBlock);
        if (_lastHoveredBlock is not null && !ReferenceEquals(_lastHoveredBlock, hitBlock))
        {
            ToolTip.SetTip(_lastHoveredBlock, null);
            _lastHoveredBlock = null;
        }

        if (link is not null && hitBlock is not null)
        {
            Cursor = HandCursor;
            ToolTip.SetTip(hitBlock, link.Uri.AbsoluteUri);
            _lastHoveredBlock = hitBlock;
        }
        else if (hitBlock is not null)
        {
            Cursor = IBeamCursor;
            ToolTip.SetTip(hitBlock, null);
        }
        else
        {
            ClearHoveredLinkFeedback();
        }
    }

    private void OnPresenterTunnelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        EnsureSegmentsReady();
        if (_selectableSegments.Count == 0 || IsInteractiveChildSource(e.Source))
            return;

        PointerPoint point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed)
        {
            Focus(NavigationMethod.Pointer);
            RenderedMarkdownLink? hoveredLink = ResolveLinkAtPresenterPoint(point.Position, out _);
            ContextMenu = BuildPresenterContextMenu(hoveredLink);
            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
            return;

        Focus(NavigationMethod.Pointer);
        Point pressPt = point.Position;
        _pressPoint = pressPt;
        _maxDragDistance = 0.0;
        _pressedLink = ResolveLinkAtPresenterPoint(pressPt, out _);

        DocumentPosition hitPos = ResolveDocumentPosition(pressPt);
        if (e.ClickCount >= 3)
        {
            _pressedLink = null;
            SelectWordOrLineAt(hitPos, selectWholeLine: true);
        }
        else if (e.ClickCount == 2)
        {
            _pressedLink = null;
            SelectWordOrLineAt(hitPos, selectWholeLine: false);
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _selectionAnchor is { } existingAnchor)
        {
            _pressedLink = null;
            _multiClickInitialRange = null;
            ApplySelectionRange(existingAnchor, hitPos);
        }
        else
        {
            _multiClickInitialRange = null;
            _selectionAnchor = hitPos;
            ClearSelection();
        }

        e.Pointer.Capture(this);
        _isDraggingSelection = true;
        e.Handled = true;
    }

    private void OnPresenterTunnelPointerMoved(object? sender, PointerEventArgs e)
    {
        EnsureSegmentsReady();
        if (_selectableSegments.Count == 0)
            return;

        Point curPt = e.GetPosition(this);
        if (_isDraggingSelection)
        {
            _maxDragDistance = Math.Max(_maxDragDistance, EuclideanDistance(curPt, _pressPoint));
            if (_multiClickInitialRange is { } initRange)
            {
                if (_maxDragDistance < 4.0)
                {
                    e.Handled = true;
                    return;
                }

                DocumentPosition curPos = ResolveDocumentPosition(curPt);
                var rangeStart = new DocumentPosition(initRange.SegmentIndex, initRange.StartChar);
                var rangeEnd = new DocumentPosition(initRange.SegmentIndex, initRange.EndChar);
                if (ComparePositions(curPos, rangeStart) < 0)
                    ApplySelectionRange(curPos, rangeEnd);
                else if (ComparePositions(curPos, rangeEnd) > 0)
                    ApplySelectionRange(rangeStart, curPos);
                else
                    ApplySelectionRange(rangeStart, rangeEnd);

                e.Handled = true;
                return;
            }

            if (_selectionAnchor is { } anchor && (_pressedLink is null || _maxDragDistance >= 4.0))
            {
                DocumentPosition curPos = ResolveDocumentPosition(curPt);
                ApplySelectionRange(anchor, curPos);
            }
            e.Handled = true;
            return;
        }

        if (IsInteractiveChildSource(e.Source))
        {
            ClearHoveredLinkFeedback();
            return;
        }

        UpdateHoveredLinkFeedback(curPt);
    }

    private void OnPresenterTunnelPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isDraggingSelection && e.InitialPressMouseButton == MouseButton.Left)
        {
            Point releasePt = e.GetPosition(this);
            _maxDragDistance = Math.Max(_maxDragDistance, EuclideanDistance(releasePt, _pressPoint));
            _isDraggingSelection = false;
            _multiClickInitialRange = null;
            e.Pointer.Capture(null);
            e.Handled = true;

            RenderedMarkdownLink? pressed = _pressedLink;
            _pressedLink = null;
            RenderedMarkdownLink? released = ResolveLinkAtPresenterPoint(releasePt, out _);

            if (pressed is not null &&
                _maxDragDistance < 4.0 &&
                !HasNonEmptySelection() &&
                released is not null &&
                released.SegmentIndex == pressed.SegmentIndex &&
                released.StartChar == pressed.StartChar)
            {
                _ = ActivateExternalUriAsync(pressed.Uri);
            }

            UpdateHoveredLinkFeedback(releasePt);
            return;
        }

        if (e.InitialPressMouseButton == MouseButton.Right && !IsInteractiveChildSource(e.Source))
        {
            RenderedMarkdownLink? hoveredLink = ResolveLinkAtPresenterPoint(e.GetPosition(this), out _);
            ContextMenu = BuildPresenterContextMenu(hoveredLink);
        }
    }

    private void OnPresenterPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isDraggingSelection = false;
        _pressedLink = null;
        _multiClickInitialRange = null;
    }

    private void OnPresenterPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingSelection)
        {
            ClearHoveredLinkFeedback();
        }
    }

    private void OnPresenterGotFocus()
    {
        EnsureSegmentsReady();
        if (_renderedLinks.Count > 0 && _focusedLinkIndex < 0)
        {
            _focusedLinkIndex = 0;
            UpdateFocusedLinkAutomationHelp();
        }
    }

    private void OnPresenterTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsInteractiveChildSource(e.Source))
            return;

        EnsureSegmentsReady();
        KeyModifiers mods = e.KeyModifiers;
        if (mods == KeyModifiers.Control && e.Key == Key.A)
        {
            SelectAllText();
            e.Handled = true;
            return;
        }

        if (mods == KeyModifiers.Control && (e.Key == Key.C || e.Key == Key.Insert))
        {
            if (HasNonEmptySelection())
            {
                _ = CopySelectionAsync();
                e.Handled = true;
            }
            return;
        }

        if (_renderedLinks.Count > 0)
        {
            if (mods == KeyModifiers.Alt && e.Key == Key.Down)
            {
                _focusedLinkIndex = _focusedLinkIndex < 0 ? 0 : (_focusedLinkIndex + 1) % _renderedLinks.Count;
                UpdateFocusedLinkAutomationHelp();
                e.Handled = true;
                return;
            }

            if (mods == KeyModifiers.Alt && e.Key == Key.Up)
            {
                _focusedLinkIndex = _focusedLinkIndex <= 0 ? _renderedLinks.Count - 1 : _focusedLinkIndex - 1;
                UpdateFocusedLinkAutomationHelp();
                e.Handled = true;
                return;
            }

            if (mods == KeyModifiers.None && e.Key == Key.Enter)
            {
                int idx = Math.Clamp(_focusedLinkIndex < 0 ? 0 : _focusedLinkIndex, 0, _renderedLinks.Count - 1);
                _ = ActivateRenderedLinkAsync(idx);
                e.Handled = true;
            }
        }
    }

    private void UpdateFocusedLinkAutomationHelp()
    {
        if (_renderedLinks.Count == 0)
        {
            AutomationProperties.SetHelpText(this, null);
            return;
        }

        int idx = Math.Clamp(_focusedLinkIndex < 0 ? 0 : _focusedLinkIndex, 0, _renderedLinks.Count - 1);
        RenderedMarkdownLink link = _renderedLinks[idx];
        AutomationProperties.SetHelpText(
            this,
            $"Link {idx + 1} of {_renderedLinks.Count}: {link.DisplayLabel} ({link.Uri.AbsoluteUri}). Press Enter to open or Alt+Up/Down to switch.");
    }

    private ContextMenu BuildPresenterContextMenu(RenderedMarkdownLink? hoveredLink)
    {
        var items = new List<object>();

        var copyItem = new MenuItem
        {
            Header = "Copy",
            InputGesture = new KeyGesture(Key.C, KeyModifiers.Control),
            IsEnabled = HasNonEmptySelection()
        };
        copyItem.Click += async (_, _) => await CopySelectionAsync();
        items.Add(copyItem);

        var selectAllItem = new MenuItem
        {
            Header = "Select all",
            InputGesture = new KeyGesture(Key.A, KeyModifiers.Control),
            IsEnabled = _selectableSegments.Count > 0
        };
        selectAllItem.Click += (_, _) => SelectAllText();
        items.Add(selectAllItem);

        RenderedMarkdownLink? activeLink = hoveredLink ??
            (_renderedLinks.Count > 0
                ? _renderedLinks[Math.Clamp(_focusedLinkIndex < 0 ? 0 : _focusedLinkIndex, 0, _renderedLinks.Count - 1)]
                : null);

        if (activeLink is not null)
        {
            items.Add(new Separator());
            string shortLabel = activeLink.DisplayLabel.Length > 42
                ? activeLink.DisplayLabel[..39] + "…"
                : activeLink.DisplayLabel;
            Uri targetUri = activeLink.Uri;

            var openLinkItem = new MenuItem
            {
                Header = $"Open link: {shortLabel}"
            };
            openLinkItem.Click += async (_, _) => await ActivateExternalUriAsync(targetUri);
            items.Add(openLinkItem);

            var copyLinkItem = new MenuItem
            {
                Header = "Copy link address"
            };
            copyLinkItem.Click += async (_, _) =>
            {
                string addr = targetUri.AbsoluteUri;
                if (CopySelectionHandler is not null)
                    await CopySelectionHandler(addr);
                else if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
                    await cb.SetTextAsync(addr);
            };
            items.Add(copyLinkItem);
        }

        return new ContextMenu { ItemsSource = items };
    }

    private IBrush ResolveBrush(string key, string fallbackHex)
    {
        if (Application.Current is { } app &&
            app.TryFindResource(key, ActualThemeVariant, out object? found) &&
            found is IBrush brush)
        {
            return brush;
        }

        return App.ResolveBrush(key, fallbackHex);
    }

    private FontFamily ResolveFont(string key, FontFamily fallback)
    {
        if (Application.Current is { } app &&
            app.TryFindResource(key, ActualThemeVariant, out object? found) &&
            found is FontFamily font)
        {
            return font;
        }

        return fallback;
    }
}
