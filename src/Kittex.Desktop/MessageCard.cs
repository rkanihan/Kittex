using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Kittex.Core;

namespace Kittex.Desktop;

internal sealed record ExtractedSandboxLink(
    string Label,
    string RawUri,
    string? FileNameHint);

internal sealed record ExtractedFallbackArtifactBlock(
    string? Title,
    string? Format,
    string Body);

internal sealed class MessageCard : Border
{
    private static readonly Regex ArtifactMarkdownBlockRegex = new(
        @"<artifact_markdown(?<attrs>[^>]*)>(?<body>[\s\S]*?)</artifact_markdown\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StrayArtifactMarkdownTagRegex = new(
        @"</?artifact_markdown[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex XmlAttributeRegex = new(
        @"(?<name>[A-Za-z_][A-Za-z0-9_-]*)\s*=\s*(?:""(?<dval>[^""]*)""|'(?<sval>[^']*)')",
        RegexOptions.Compiled);

    internal static readonly Regex MarkdownLinkScanRegex = new(
        @"\[(?<label>(?:[^\[\]]|\[[^\]]*\])*)\]\([\x00-\x20]*(?:<(?<ang>[^>\r\n]+)>|(?<uri>(?:[^\(\)\x00-\x20]|\((?:[^\(\)\x00-\x20]|\([^\(\)\x00-\x20]*\))*\))+))[\x00-\x20]*(?:""[^""]*""|'[^']*')?[\x00-\x20]*\)",
        RegexOptions.Compiled);

    internal static readonly Regex BareSandboxTokenRegex = new(
        @"(?<!\w)(?:(?:sandbox|attachment|file):/{0,3}(?:[^\s\(\)\]>""'`]|\([^\s\(\)\]>""'`]*\))+|/mnt/data/(?:[^\s\(\)\]>""'`]|\([^\s\(\)\]>""'`]*\))+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly FontFeatureCollection TabularFeatures = FontFeatureCollection.Parse("tnum");

    private readonly SelectableTextBlock _body = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 14,
        LineHeight = 24.0,
        Padding = new Thickness(0, 1, 0, 3),
        ClipToBounds = false
    };

    private readonly MarkdownMessagePresenter _markdownPresenter = new()
    {
        IsVisible = false
    };

    private readonly TextBlock _headingLabel = new()
    {
        FontWeight = FontWeight.SemiBold,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly TextBlock _status = new()
    {
        FontSize = 11.5,
        FontWeight = FontWeight.Medium,
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly Button _regenerate = new()
    {
        Name = "MessageRegenerateButton",
        Content = "Regenerate",
        FontSize = 11.5,
        Padding = new Thickness(8, 3),
        MinHeight = 24,
        IsVisible = false
    };

    private readonly Button _copy = new()
    {
        Content = "Copy reply",
        FontSize = 11.5,
        Padding = new Thickness(8, 3),
        MinHeight = 24,
        IsVisible = false
    };

    private readonly TextBlock _usage = new()
    {
        FontSize = 11.5,
        FontFeatures = TabularFeatures,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly Grid _footerRow = new()
    {
        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        ColumnSpacing = 8,
        Margin = new Thickness(0, 2, 0, 0),
        IsVisible = false
    };

    private readonly WrapPanel _attachmentsPanel = new()
    {
        Orientation = Orientation.Horizontal,
        Margin = new Thickness(0, 2, 0, 1),
        IsVisible = false
    };

    private readonly StackPanel _sandboxLinksPanel = new() { Spacing = 4, IsVisible = false };
    private readonly WrapPanel _citationsPanel = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 1), IsVisible = false };
    private readonly StackPanel _artifactCardsPanel = new() { Spacing = 6, IsVisible = false };
    private readonly Func<ConversationArtifactCard, Task>? _openArtifactCard;
    private readonly Func<ChatAttachment, Task>? _openAttachment;
    private readonly Func<ExternalCitationRecord, Task>? _openCitation;
    private readonly Func<string, string?, Task>? _onSandboxLinkClick;
    private bool _assistant;
    private bool _hasAttachments;
    private IReadOnlyList<ConversationArtifactCard> _artifactCards = [];
    private IReadOnlyList<ExternalCitationRecord> _citations = [];
    private bool _hasArtifactCards;
    private bool _canRegenerate;
    private string _rawReply = "";
    private string _cleanReply = "";
    private string _lastStatus = "complete";
    private TokenUsage? _lastUsage;

    public string TurnId { get; private set; }
    public bool IsAssistant => _assistant;
    public Button RegenerateButton => _regenerate;
    public Button CopyButton => _copy;
    public bool CanRegenerate => _canRegenerate;
    public MarkdownMessagePresenter MarkdownPresenter => _markdownPresenter;
    public string CleanMarkdownText => _cleanReply;
    public string DisplayedBodyText =>
        _assistant && _markdownPresenter.IsVisible
            ? _markdownPresenter.PlainText
            : (_body.Text ?? "");
    public IReadOnlyList<ExternalCitationRecord> Citations => _citations;
    public WrapPanel CitationsPanel => _citationsPanel;

    public MessageCard(
        ChatTurn turn,
        Func<string, Task> copyReply,
        IReadOnlyList<ConversationArtifactCard>? artifactCards = null,
        Func<ConversationArtifactCard, Task>? openArtifactCard = null,
        Func<ChatAttachment, Task>? openAttachment = null,
        Action? onRegenerate = null,
        bool showRegenerate = false,
        Func<string, string?, Task>? onSandboxLinkClick = null,
        IReadOnlyList<ExternalCitationRecord>? citations = null,
        Func<ExternalCitationRecord, Task>? openCitation = null)
    {
        TurnId = turn.Id;
        _assistant = turn.Role == "assistant";
        _hasAttachments = turn.Attachments.Count > 0;
        _openArtifactCard = openArtifactCard;
        _openAttachment = openAttachment;
        _openCitation = openCitation;
        _onSandboxLinkClick = onSandboxLinkClick;
        _canRegenerate = _assistant && showRegenerate;

        _markdownPresenter.CopyCodeHandler = copyReply;

        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);

        var heading = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8
        };
        heading.Children.Add(_headingLabel);
        Grid.SetColumn(_status, 1);
        heading.Children.Add(_status);

        _regenerate.Classes.Add("quiet");
        KittexIcons.SetIcon(_regenerate, KittexIcons.Refresh);
        KittexIcons.SetIconSize(_regenerate, 12.0);
        AutomationProperties.SetName(_regenerate, "Regenerate reply");
        ToolTip.SetTip(_regenerate, "Regenerate reply (Ctrl+Shift+R)");
        if (onRegenerate is not null)
        {
            _regenerate.Click += (_, _) => onRegenerate();
        }

        _copy.Classes.Add("quiet");
        KittexIcons.SetIcon(_copy, KittexIcons.Copy);
        KittexIcons.SetIconSize(_copy, 12.0);
        AutomationProperties.SetName(_copy, "Copy reply");
        _copy.Click += async (_, _) => await copyReply(_cleanReply.Length > 0 ? _cleanReply : _rawReply);

        var actionButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _regenerate, _copy }
        };
        Grid.SetColumn(_usage, 0);
        Grid.SetColumn(actionButtons, 1);
        _footerRow.Children.Add(_usage);
        _footerRow.Children.Add(actionButtons);

        var content = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                heading,
                _attachmentsPanel,
                _markdownPresenter,
                _body,
                _citationsPanel,
                _sandboxLinksPanel,
                _artifactCardsPanel,
                _footerRow
            }
        };
        Child = content;

        BindTurn(turn, artifactCards, showRegenerate, citations);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        ApplyThemeChrome();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) => ApplyThemeChrome();

    private void ApplyThemeChrome()
    {
        _headingLabel.Foreground = App.ResolveBrush("SecondaryInk", "#6E575F");
        _status.Foreground = _lastStatus == "failed"
            ? App.ResolveBrush("StatusDangerInk", "#8E2832")
            : App.ResolveBrush("AccentRose", "#83475A");
        _usage.Foreground = App.ResolveBrush("SecondaryInk", "#6E575F");

        if (_assistant)
        {
            // Calm borderless editorial assistant reply on warm #FFFCF8 paper
            Padding = new Thickness(4, 8, 4, 10);
            CornerRadius = new CornerRadius(10);
            BorderThickness = new Thickness(0);
            BorderBrush = Brushes.Transparent;
            Background = Brushes.Transparent;
            _body.Foreground = App.ResolveBrush("SecondaryInk", "#6E575F");
        }
        else
        {
            // Warm #F6ECE8 blush user card with harmonized 14 px corner radius
            Padding = new Thickness(16, 12);
            CornerRadius = new CornerRadius(14);
            BorderThickness = new Thickness(1);
            BorderBrush = App.ResolveBrush("Rule", "#DFCECC");
            Background = App.ResolveBrush("UserBubble", "#F6ECE8");
            _body.Foreground = App.ResolveBrush("Ink", "#413238");
        }
    }

    /// <summary>
    /// Binds or re-binds a <see cref="ChatTurn"/> onto this card (supports virtualized container recycling).
    /// </summary>
    public void BindTurn(
        ChatTurn turn,
        IReadOnlyList<ConversationArtifactCard>? artifactCards = null,
        bool showRegenerate = false,
        IReadOnlyList<ExternalCitationRecord>? citations = null)
    {
        ArgumentNullException.ThrowIfNull(turn);
        TurnId = turn.Id;
        _assistant = turn.Role == "assistant";
        _hasAttachments = turn.Attachments.Count > 0;
        _canRegenerate = _assistant && showRegenerate;

        var destination = turn.ConnectionName.Length == 0 || turn.ConnectionName == MainWindow.ProviderName(turn.Provider)
            ? MainWindow.ProviderName(turn.Provider)
            : $"{MainWindow.ProviderName(turn.Provider)} · {turn.ConnectionName}";
        _headingLabel.Text = $"{(_assistant ? "" : "You · ")}{destination} · {turn.Model}";

        _markdownPresenter.ResetForRecycle();
        ApplyThemeChrome();
        PopulateAttachments(turn.Attachments);

        _rawReply = turn.Text;
        _lastStatus = turn.Status;
        _lastUsage = turn.Usage;
        SetCitations(citations);
        SetArtifactCards(artifactCards);
        Update(turn.Text, turn.Status, turn.Usage);
    }

    private void PopulateAttachments(IReadOnlyList<ChatAttachment> attachments)
    {
        _attachmentsPanel.Children.Clear();
        if (attachments.Count == 0)
        {
            _attachmentsPanel.IsVisible = false;
            return;
        }

        foreach (var attachment in attachments)
        {
            var kindLabel = FormatAttachmentKindBadge(attachment);
            var badgeText = $"{kindLabel} · {attachment.FileName} · {ChatAttachmentValidator.FormatSize(attachment.ByteLength)}";

            if (_openAttachment is not null && attachment.Kind != ChatAttachmentKind.Image)
            {
                var capturedAtt = attachment;
                var openBtn = new Button
                {
                    Tag = capturedAtt,
                    Content = badgeText,
                    FontSize = 12,
                    Padding = new Thickness(9, 4),
                    MinHeight = 26,
                    Margin = new Thickness(0, 0, 6, 4)
                };
                openBtn.Classes.Add("pill");
                KittexIcons.SetIcon(openBtn, KittexIcons.File);
                KittexIcons.SetIconSize(openBtn, 12.5);
                AutomationProperties.SetName(openBtn, $"Preview attachment {attachment.FileName}");
                ToolTip.SetTip(openBtn, $"Open {attachment.FileName} in Document Preview ({attachment.MediaType}, {ChatAttachmentValidator.FormatSize(attachment.ByteLength)})");
                openBtn.Click += async (_, _) => await _openAttachment(capturedAtt);
                _attachmentsPanel.Children.Add(openBtn);
            }
            else
            {
                var badge = new Border
                {
                    Tag = attachment,
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    BorderBrush = App.ResolveBrush("Rule", "#DFCECC"),
                    Background = App.ResolveBrush("Card", "#FFFEFC"),
                    Padding = new Thickness(8, 3),
                    Margin = new Thickness(0, 0, 6, 4),
                    Child = new TextBlock
                    {
                        Text = badgeText,
                        FontSize = 12,
                        FontFeatures = TabularFeatures,
                        Foreground = App.ResolveBrush("SecondaryInk", "#6E575F"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = 340
                    }
                };
                ToolTip.SetTip(badge, $"{attachment.FileName} ({attachment.MediaType}, {ChatAttachmentValidator.FormatSize(attachment.ByteLength)})");
                _attachmentsPanel.Children.Add(badge);
            }
        }

        _attachmentsPanel.IsVisible = true;
    }

    public void SetCitations(IReadOnlyList<ExternalCitationRecord>? citations)
    {
        _citations = citations ?? [];
        _citationsPanel.Children.Clear();
        if (_citations.Count > 0)
        {
            PopulateCitationBadges(_citationsPanel, _citations, _openCitation);
            _citationsPanel.IsVisible = true;
        }
        else
        {
            _citationsPanel.IsVisible = false;
        }
    }

    public void SetCanRegenerate(bool canRegenerate)
    {
        _canRegenerate = _assistant && canRegenerate;
        SyncFooterVisibility();
    }

    public void SetArtifactCards(IReadOnlyList<ConversationArtifactCard>? cards)
    {
        _artifactCards = cards ?? [];
        _artifactCardsPanel.Children.Clear();
        if (_artifactCards.Count > 0)
        {
            foreach (var card in _artifactCards)
            {
                _artifactCardsPanel.Children.Add(BuildArtifactCardControl(card, _openArtifactCard));
            }
            _hasArtifactCards = true;
            _artifactCardsPanel.IsVisible = true;
        }
        else
        {
            _hasArtifactCards = false;
            _artifactCardsPanel.IsVisible = false;
        }

        if (_assistant && _rawReply.Length > 0)
        {
            Update(_rawReply, _lastStatus, _lastUsage);
        }
    }

    public void Update(string text, string status, TokenUsage? usage)
    {
        _rawReply = text ?? "";
        _lastStatus = status;
        _lastUsage = usage;

        string displayText = _rawReply;
        IReadOnlyList<ExtractedSandboxLink> sandboxLinks = [];
        if (_assistant && _rawReply.Length > 0)
        {
            (displayText, sandboxLinks) = PrepareAssistantDisplayContent(_rawReply, _artifactCards);
        }
        _cleanReply = displayText;

        _sandboxLinksPanel.Children.Clear();
        if (_assistant && sandboxLinks.Count > 0)
        {
            var wrap = BuildSandboxLinkButtonsWrap(
                sandboxLinks,
                TurnId,
                _onSandboxLinkClick,
                _artifactCards,
                _openArtifactCard);
            _sandboxLinksPanel.Children.Add(wrap);
            _sandboxLinksPanel.IsVisible = true;
        }
        else
        {
            _sandboxLinksPanel.IsVisible = false;
        }

        bool isStreaming = string.Equals(status, "streaming", StringComparison.OrdinalIgnoreCase);

        if (_assistant)
        {
            if (displayText.Length > 0)
            {
                _body.Text = "";
                _body.IsVisible = false;
                _markdownPresenter.IsVisible = true;
                _markdownPresenter.SetMarkdown(displayText, isStreaming: isStreaming);
            }
            else if (status == "complete" && (_hasArtifactCards || sandboxLinks.Count > 0 || _citations.Count > 0))
            {
                _markdownPresenter.SetMarkdown("", isStreaming: false);
                _markdownPresenter.IsVisible = false;
                _body.Text = "";
                _body.IsVisible = false;
            }
            else
            {
                _markdownPresenter.SetMarkdown("", isStreaming: false);
                _markdownPresenter.IsVisible = false;
                _body.IsVisible = true;
                _body.Foreground = App.ResolveBrush("SecondaryInk", "#6E575F");
                _body.Text = status switch
                {
                    "streaming" => "Waiting for reply…",
                    "complete" => "Empty reply",
                    "failed" => "No reply received",
                    _ => "Stopped before a reply arrived",
                };
            }
        }
        else
        {
            _markdownPresenter.SetMarkdown("", isStreaming: false);
            _markdownPresenter.IsVisible = false;
            if (displayText.Length == 0 && (_hasAttachments || _citations.Count > 0))
            {
                _body.Text = "";
                _body.IsVisible = false;
            }
            else
            {
                _body.IsVisible = true;
                _body.Foreground = App.ResolveBrush("Ink", "#413238");
                _body.Text = displayText;
            }
        }

        _status.Foreground = status == "failed"
            ? App.ResolveBrush("StatusDangerInk", "#8E2832")
            : App.ResolveBrush("AccentRose", "#83475A");
        _status.Text = status switch
        {
            "streaming" => "Replying…",
            "interrupted" => "Interrupted",
            "failed" => "Failed",
            _ => "",
        };
        _status.IsVisible = !string.IsNullOrEmpty(_status.Text);
        _copy.IsVisible = _assistant && (_cleanReply.Length > 0 || _rawReply.Length > 0);
        _usage.IsVisible = usage is { InputTokens: not null } or { OutputTokens: not null };
        _usage.Text = (usage?.InputTokens, usage?.OutputTokens) switch
        {
            ({ } input, { } output) => $"Provider-reported tokens · {input:N0} in · {output:N0} out",
            ({ } input, null) => $"Provider-reported input tokens · {input:N0}",
            (null, { } output) => $"Provider-reported output tokens · {output:N0}",
            _ => "",
        };
        SyncFooterVisibility();
    }

    private void SyncFooterVisibility()
    {
        _regenerate.IsVisible = _assistant && _canRegenerate && _lastStatus != "streaming";
        _copy.IsVisible = _assistant && (_cleanReply.Length > 0 || _rawReply.Length > 0);
        _footerRow.IsVisible = _usage.IsVisible || (_assistant && (_copy.IsVisible || _regenerate.IsVisible));
    }

    internal static bool TryExtractFallbackArtifactMarkdownBlocks(
        string? rawText,
        out string textWithoutXmlTags,
        out IReadOnlyList<ExtractedFallbackArtifactBlock> blocks,
        bool collapseBodyWhenCardPresent = false)
    {
        if (string.IsNullOrEmpty(rawText) || !rawText.Contains("<artifact_markdown", StringComparison.OrdinalIgnoreCase))
        {
            textWithoutXmlTags = rawText ?? "";
            blocks = [];
            return false;
        }

        var extracted = new List<ExtractedFallbackArtifactBlock>();
        string outsideProbe = ArtifactMarkdownBlockRegex.Replace(rawText, "").Trim();
        outsideProbe = StrayArtifactMarkdownTagRegex.Replace(outsideProbe, "").Trim();
        bool hasSurroundingProse = outsideProbe.Length > 0;

        string replaced = ArtifactMarkdownBlockRegex.Replace(rawText, match =>
        {
            string attrs = match.Groups["attrs"].Value;
            string body = match.Groups["body"].Value.Trim();
            string? title = null;
            string? format = null;

            foreach (Match attrMatch in XmlAttributeRegex.Matches(attrs))
            {
                string attrName = attrMatch.Groups["name"].Value;
                string attrVal = attrMatch.Groups["dval"].Success
                    ? attrMatch.Groups["dval"].Value
                    : attrMatch.Groups["sval"].Value;

                if (string.Equals(attrName, "title", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(attrVal))
                    title = attrVal.Trim();
                else if (string.Equals(attrName, "format", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(attrVal))
                    format = attrVal.Trim();
            }

            if (body.Length > 0)
            {
                extracted.Add(new ExtractedFallbackArtifactBlock(title, format, body));
            }

            if (collapseBodyWhenCardPresent && hasSurroundingProse)
                return "";

            return body;
        });

        textWithoutXmlTags = StrayArtifactMarkdownTagRegex.Replace(replaced, "").Trim();
        blocks = extracted;
        return extracted.Count > 0 || !string.Equals(textWithoutXmlTags, rawText, StringComparison.Ordinal);
    }

    internal static string TrimControlAndAngleBrackets(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "";

        int start = 0;
        int end = raw.Length - 1;
        while (start <= end && raw[start] <= 0x20)
            start++;
        while (end >= start && raw[end] <= 0x20)
            end--;

        if (start <= end && raw[start] == '<' && raw[end] == '>')
        {
            start++;
            end--;
            while (start <= end && raw[start] <= 0x20)
                start++;
            while (end >= start && raw[end] <= 0x20)
                end--;
        }

        return start <= end ? raw[start..(end + 1)] : "";
    }

    internal static bool IsSandboxOrLocalArtifactUriNormalized(string? rawUri, out string? fileNameHint)
    {
        fileNameHint = null;
        string normalized = TrimControlAndAngleBrackets(rawUri);
        if (normalized.Length == 0)
            return false;

        if (ChatArtifactCoordinator.IsSandboxOrLocalArtifactUri(normalized, out fileNameHint))
            return true;

        string? remainder = null;
        if (normalized.StartsWith("sandbox:", StringComparison.OrdinalIgnoreCase))
            remainder = normalized["sandbox:".Length..];
        else if (normalized.StartsWith("attachment:", StringComparison.OrdinalIgnoreCase))
            remainder = normalized["attachment:".Length..];
        else if (normalized.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            remainder = normalized["file:".Length..];
        else if (normalized.StartsWith("/mnt/data/", StringComparison.OrdinalIgnoreCase))
            remainder = normalized["/mnt/data/".Length..];

        if (remainder is null)
            return false;

        remainder = remainder.TrimStart('/');
        int qIdx = remainder.IndexOfAny(['?', '#']);
        if (qIdx >= 0)
            remainder = remainder[..qIdx];

        try
        {
            remainder = Uri.UnescapeDataString(remainder);
        }
        catch (UriFormatException)
        {
        }

        string cleanPath = remainder.Replace('\\', '/').TrimEnd('/');
        int slash = cleanPath.LastIndexOf('/');
        string name = (slash >= 0 ? cleanPath[(slash + 1)..] : cleanPath).Trim().TrimEnd('.', ',', ';', ':');
        if (name.Length > 0)
            fileNameHint = name;

        return true;
    }

    internal static string RewriteSandboxAndLocalArtifactLinks(
        string? markdownText,
        IReadOnlyList<ConversationArtifactCard>? turnCards = null)
    {
        if (string.IsNullOrEmpty(markdownText))
            return markdownText ?? "";

        string rewritten = MarkdownLinkScanRegex.Replace(markdownText, match =>
        {
            string rawUri = match.Groups["ang"].Success
                ? match.Groups["ang"].Value
                : match.Groups["uri"].Value;
            string uri = TrimControlAndAngleBrackets(rawUri);
            if (!IsSandboxOrLocalArtifactUriNormalized(uri, out string? hint))
                return match.Value;

            var matchedCard = ChatArtifactCoordinator.MatchArtifactCardForSandboxUri(uri, turnCards);
            string label = match.Groups["label"].Value.Trim();
            if (string.IsNullOrWhiteSpace(label) || IsSandboxOrLocalArtifactUriNormalized(label, out _))
            {
                return matchedCard?.FileName ?? hint ?? matchedCard?.Title ?? "artifact";
            }

            return label;
        });

        rewritten = BareSandboxTokenRegex.Replace(rewritten, match =>
        {
            string rawVal = match.Value;
            string uri = rawVal.TrimEnd('.', ',', ';', ':');
            string trailing = rawVal[uri.Length..];
            if (!IsSandboxOrLocalArtifactUriNormalized(uri, out string? hint))
                return rawVal;

            var matchedCard = ChatArtifactCoordinator.MatchArtifactCardForSandboxUri(uri, turnCards);
            string replacement = matchedCard?.FileName ?? hint ?? matchedCard?.Title ?? "artifact";
            return replacement + trailing;
        });

        return ChatArtifactCoordinator.RewriteOrStripSandboxLinks(rewritten, turnCards);
    }

    internal static (string CleanDisplayText, IReadOnlyList<ExtractedSandboxLink> SandboxLinks) PrepareAssistantDisplayContent(
        string? rawText,
        IReadOnlyList<ConversationArtifactCard>? turnCards = null)
    {
        if (string.IsNullOrEmpty(rawText))
            return ("", []);

        bool hasCards = turnCards is { Count: > 0 };
        _ = TryExtractFallbackArtifactMarkdownBlocks(
            rawText,
            out string withoutXml,
            out _,
            collapseBodyWhenCardPresent: hasCards);

        var links = new List<ExtractedSandboxLink>();
        var seenUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in MarkdownLinkScanRegex.Matches(withoutXml))
        {
            string rawUri = m.Groups["ang"].Success
                ? m.Groups["ang"].Value
                : m.Groups["uri"].Value;
            string uri = TrimControlAndAngleBrackets(rawUri);
            if (!IsSandboxOrLocalArtifactUriNormalized(uri, out string? hint))
                continue;

            var matchedCard = ChatArtifactCoordinator.MatchArtifactCardForSandboxUri(uri, turnCards);
            if (matchedCard is null && uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!seenUris.Add(uri))
                continue;

            string rawLabel = m.Groups["label"].Value.Trim();
            string displayLabel = !string.IsNullOrWhiteSpace(rawLabel) && !IsSandboxOrLocalArtifactUriNormalized(rawLabel, out _)
                ? rawLabel
                : (matchedCard?.FileName ?? hint ?? matchedCard?.Title ?? "Open artifact in Preview");

            links.Add(new ExtractedSandboxLink(displayLabel, uri, hint));
        }

        string withoutMarkdownLinks = MarkdownLinkScanRegex.Replace(withoutXml, match =>
        {
            string rawUri = match.Groups["ang"].Success
                ? match.Groups["ang"].Value
                : match.Groups["uri"].Value;
            string uri = TrimControlAndAngleBrackets(rawUri);
            return IsSandboxOrLocalArtifactUriNormalized(uri, out _) ? "" : match.Value;
        });

        foreach (Match m in BareSandboxTokenRegex.Matches(withoutMarkdownLinks))
        {
            string uri = TrimControlAndAngleBrackets(m.Value.TrimEnd('.', ',', ';', ':'));
            if (!IsSandboxOrLocalArtifactUriNormalized(uri, out string? hint))
                continue;

            var matchedCard = ChatArtifactCoordinator.MatchArtifactCardForSandboxUri(uri, turnCards);
            if (matchedCard is null && uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!seenUris.Add(uri))
                continue;

            string displayLabel = matchedCard?.FileName ?? hint ?? matchedCard?.Title ?? "Open artifact in Preview";
            links.Add(new ExtractedSandboxLink(displayLabel, uri, hint));
        }

        string cleanText = RewriteSandboxAndLocalArtifactLinks(withoutXml, turnCards);
        return (cleanText, links);
    }

    internal static WrapPanel BuildSandboxLinkButtonsWrap(
        IReadOnlyList<ExtractedSandboxLink> links,
        string? turnId,
        Func<string, string?, Task>? onSandboxLinkClick,
        IReadOnlyList<ConversationArtifactCard>? fallbackCards = null,
        Func<ConversationArtifactCard, Task>? openArtifactCard = null)
    {
        var wrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 1)
        };

        foreach (var link in links)
        {
            var captured = link;
            var btn = new Button
            {
                Tag = "sandbox-link:" + captured.RawUri,
                Content = $"↗ {captured.Label}",
                FontSize = 12,
                MinHeight = 26,
                Padding = new Thickness(10, 4),
                Margin = new Thickness(0, 0, 6, 4)
            };
            btn.Classes.Add("pill");
            KittexIcons.SetIcon(btn, KittexIcons.ExternalLink);
            KittexIcons.SetIconSize(btn, 12.0);
            AutomationProperties.SetName(btn, $"Open {captured.Label} in Preview");
            ToolTip.SetTip(btn, $"Open {captured.FileNameHint ?? captured.Label} in Document Preview");
            btn.Click += async (_, _) =>
            {
                if (onSandboxLinkClick is not null)
                {
                    await onSandboxLinkClick(captured.RawUri, turnId);
                }
                else if (openArtifactCard is not null &&
                         ChatArtifactCoordinator.MatchArtifactCardForSandboxUri(captured.RawUri, fallbackCards) is { } card)
                {
                    await openArtifactCard(card);
                }
            };
            wrap.Children.Add(btn);
        }

        return wrap;
    }

    internal static string FormatAttachmentKindBadge(ChatAttachment attachment)
    {
        if (attachment.Kind == ChatAttachmentKind.Image)
            return "Image";
        if (attachment.Kind == ChatAttachmentKind.Pdf)
            return "PDF";
        if (string.Equals(attachment.MediaType, ArtifactFormatters.DocxMediaType, StringComparison.OrdinalIgnoreCase))
            return "DOCX";
        if (string.Equals(attachment.MediaType, ArtifactFormatters.XlsxMediaType, StringComparison.OrdinalIgnoreCase))
            return "XLSX";
        if (string.Equals(attachment.MediaType, ArtifactFormatters.PptxMediaType, StringComparison.OrdinalIgnoreCase))
            return "PPTX";
        return "Text";
    }

    internal static Control BuildArtifactCardControl(
        ConversationArtifactCard card,
        Func<ConversationArtifactCard, Task>? openArtifactCard)
    {
        var badges = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        badges.Children.Add(KittexIcons.Create(
            KittexIcons.File,
            size: 14.0,
            foreground: App.ResolveBrush("AccentRose", "#83475A")));
        badges.Children[0].Margin = new Thickness(0, 0, 6, 0);
        badges.Children.Add(WorkspaceDialogs.CreateBadge(ArtifactFormatters.FormatBadgeLabel(card.Format), highlight: true));
        badges.Children.Add(WorkspaceDialogs.CreateBadge($"v{card.RevisionNumber.ToString(CultureInfo.InvariantCulture)}"));
        badges.Children.Add(new TextBlock
        {
            Text = card.Title,
            FontWeight = FontWeight.SemiBold,
            FontSize = 13,
            Foreground = App.ResolveBrush("Ink", "#413238"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 6, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 340
        });
        badges.Children.Add(new TextBlock
        {
            Text = $"({card.FileName})",
            FontSize = 11.5,
            Foreground = App.ResolveBrush("SecondaryInk", "#6E575F"),
            VerticalAlignment = VerticalAlignment.Center
        });

        var openBtn = new Button
        {
            Tag = card,
            Content = "Open in Document Preview",
            FontSize = 11.5,
            MinHeight = 28,
            Padding = new Thickness(11, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        openBtn.Classes.Add("primary");
        KittexIcons.SetIcon(openBtn, KittexIcons.ExternalLink);
        KittexIcons.SetIconSize(openBtn, 12.0);
        AutomationProperties.SetName(openBtn, $"Open {card.Title} v{card.RevisionNumber} in Document Preview");
        if (openArtifactCard is not null)
        {
            var captured = card;
            openBtn.Click += async (_, _) => await openArtifactCard(captured);
        }

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8
        };
        headerGrid.Children.Add(badges);
        Grid.SetColumn(openBtn, 1);
        headerGrid.Children.Add(openBtn);

        var stack = new StackPanel { Spacing = 4, Children = { headerGrid } };
        if (!string.IsNullOrWhiteSpace(card.ActionLabel))
        {
            stack.Children.Add(new TextBlock
            {
                Text = card.ActionLabel,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = App.ResolveBrush("AccentRose", "#83475A")
            });
        }
        if (!string.IsNullOrWhiteSpace(card.Summary))
        {
            stack.Children.Add(new SelectableTextBlock
            {
                Text = card.Summary,
                FontSize = 12,
                LineHeight = 18.5,
                Foreground = App.ResolveBrush("SecondaryInk", "#6E575F"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        var border = new Border
        {
            Tag = card,
            Background = App.ResolveBrush("Card", "#FFFEFC"),
            BorderBrush = App.ResolveBrush("Rule", "#DFCECC"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10),
            Child = stack
        };
        AutomationProperties.SetName(border, $"Artifact {card.Title} v{card.RevisionNumber}");
        return border;
    }

    internal static string FormatCitationBadgeLabel(ExternalCitationRecord citation)
    {
        ArgumentNullException.ThrowIfNull(citation);
        string provider = string.IsNullOrWhiteSpace(citation.ProviderLabel) ? citation.ProviderId : citation.ProviderLabel.Trim();
        string title = string.IsNullOrWhiteSpace(citation.Title) ? citation.ResourceUri : citation.Title.Trim();
        return string.IsNullOrWhiteSpace(citation.RemoteRevisionId)
            ? $"{provider} · {title}"
            : $"{provider} · {title} · {citation.RemoteRevisionId.Trim()}";
    }

    internal static WrapPanel BuildCitationBadgesWrap(
        IReadOnlyList<ExternalCitationRecord> citations,
        Func<ExternalCitationRecord, Task>? openCitation)
    {
        var wrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 1)
        };
        PopulateCitationBadges(wrap, citations, openCitation);
        return wrap;
    }

    private static void PopulateCitationBadges(
        WrapPanel target,
        IReadOnlyList<ExternalCitationRecord> citations,
        Func<ExternalCitationRecord, Task>? openCitation)
    {
        foreach (var citation in citations)
        {
            var captured = citation;
            string label = FormatCitationBadgeLabel(captured);
            var btn = new Button
            {
                Tag = captured,
                Content = $"↗ {label}",
                FontSize = 11.5,
                MinHeight = 25,
                Padding = new Thickness(9, 3),
                Margin = new Thickness(0, 0, 6, 4)
            };
            btn.Classes.Add("pill");
            AutomationProperties.SetName(btn, $"Open cited source {label} in Preview");
            string revNote = string.IsNullOrWhiteSpace(captured.RemoteRevisionId)
                ? ""
                : $" · rev {captured.RemoteRevisionId}";
            ToolTip.SetTip(btn, $"{captured.ProviderLabel} · {captured.Title}{revNote}\n{captured.ResourceUri} ({captured.MediaType})");
            if (openCitation is not null)
            {
                btn.Click += async (_, _) => await openCitation(captured);
            }
            target.Children.Add(btn);
        }
    }
}
