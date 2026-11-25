using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Kittex.Core;

namespace Kittex.Desktop;

internal sealed class MessageCard : Border
{
    private readonly SelectableTextBlock _body = new() { TextWrapping = TextWrapping.Wrap, FontSize = 15 };
    private readonly TextBlock _status = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _copy = new() { Content = "Copy reply" };
    private readonly TextBlock _usage = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly bool _assistant;
    private readonly bool _hasAttachments;
    private string _reply = "";

    public MessageCard(ChatTurn turn, Func<string, Task> copyReply)
    {
        _assistant = turn.Role == "assistant";
        _hasAttachments = turn.Attachments.Count > 0;
        var destination = turn.ConnectionName.Length == 0 || turn.ConnectionName == MainWindow.ProviderName(turn.Provider)
            ? MainWindow.ProviderName(turn.Provider)
            : $"{MainWindow.ProviderName(turn.Provider)} · {turn.ConnectionName}";
        var label = $"{(_assistant ? "" : "You · ")}{destination} · {turn.Model}";

        Padding = new Thickness(15, 11);
        CornerRadius = new CornerRadius(9);
        BorderThickness = new Thickness(1);
        BorderBrush = MainWindow.Palette("Rule");
        Background = MainWindow.Palette(_assistant ? "Card" : "Sidebar");
        _status.Foreground = MainWindow.Palette("SecondaryInk");
        _usage.Foreground = MainWindow.Palette("SecondaryInk");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);

        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 7 };
        heading.Children.Add(new TextBlock
        {
            Text = label,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(_status, 1);
        heading.Children.Add(_status);
        if (_assistant)
        {
            _copy.Classes.Add("quiet");
            _copy.FontSize = 12;
            _copy.Click += async (_, _) => await copyReply(_reply);
            Grid.SetColumn(_copy, 2);
            heading.Children.Add(_copy);
        }

        var content = new StackPanel { Spacing = 5, Children = { heading } };
        if (_hasAttachments)
        {
            var chips = new WrapPanel { Margin = new Thickness(0, 2, 0, 1) };
            foreach (var attachment in turn.Attachments)
            {
                var kindLabel = attachment.Kind switch
                {
                    ChatAttachmentKind.Image => "Image",
                    ChatAttachmentKind.Pdf => "PDF",
                    _ => "Text"
                };
                var badgeText = $"{kindLabel} · {attachment.FileName} · {ChatAttachmentValidator.FormatSize(attachment.ByteLength)}";
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(1),
                    BorderBrush = MainWindow.Palette("Rule"),
                    Background = MainWindow.Palette(_assistant ? "Sidebar" : "Card"),
                    Padding = new Thickness(8, 3),
                    Margin = new Thickness(0, 0, 6, 4),
                    Child = new TextBlock
                    {
                        Text = badgeText,
                        FontSize = 12,
                        Foreground = MainWindow.Palette("SecondaryInk"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = 340
                    }
                };
                ToolTip.SetTip(badge, $"{attachment.FileName} ({attachment.MediaType}, {ChatAttachmentValidator.FormatSize(attachment.ByteLength)})");
                chips.Children.Add(badge);
            }

            content.Children.Add(chips);
        }

        content.Children.Add(_body);
        content.Children.Add(_usage);
        Child = content;
        Update(turn.Text, turn.Status, turn.Usage);
    }

    public void Update(string text, string status, TokenUsage? usage)
    {
        _reply = text;
        if (!_assistant && text.Length == 0 && _hasAttachments)
        {
            _body.Text = "";
            _body.IsVisible = false;
        }
        else
        {
            _body.IsVisible = true;
            _body.Text = text.Length > 0 ? text : status switch
            {
                "streaming" => "Waiting for reply…",
                "complete" => "Empty reply",
                "failed" => "No reply received",
                _ => "Stopped before a reply arrived",
            };
        }

        _status.Text = status switch
        {
            "streaming" => "Replying…",
            "interrupted" => "Interrupted",
            "failed" => "Failed",
            _ => "",
        };
        _status.IsVisible = !string.IsNullOrEmpty(_status.Text);
        _copy.IsVisible = _assistant && text.Length > 0;
        _usage.IsVisible = usage is { InputTokens: not null } or { OutputTokens: not null };
        _usage.Text = (usage?.InputTokens, usage?.OutputTokens) switch
        {
            ({ } input, { } output) => $"Provider-reported tokens · {input:N0} in · {output:N0} out",
            ({ } input, null) => $"Provider-reported input tokens · {input:N0}",
            (null, { } output) => $"Provider-reported output tokens · {output:N0}",
            _ => "",
        };
    }
}
