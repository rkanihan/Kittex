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
    private string _reply = "";

    public MessageCard(ChatTurn turn, Func<string, Task> copyReply)
    {
        var assistant = turn.Role == "assistant";
        var label = !assistant ? "You"
            : turn.ConnectionId == "openai-api" ? $"OpenAI API · {turn.Model}"
            : $"Local demo · {turn.Model}";

        Padding = new Thickness(15, 11);
        CornerRadius = new CornerRadius(9);
        BorderThickness = new Thickness(1);
        BorderBrush = MainWindow.Palette("Rule");
        Background = MainWindow.Palette(assistant ? "Card" : "Sidebar");
        _status.Foreground = MainWindow.Palette("SecondaryInk");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);

        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 7 };
        heading.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(_status, 1);
        heading.Children.Add(_status);
        if (assistant)
        {
            _copy.Classes.Add("quiet");
            _copy.FontSize = 12;
            _copy.Click += async (_, _) => await copyReply(_reply);
            Grid.SetColumn(_copy, 2);
            heading.Children.Add(_copy);
        }

        var content = new StackPanel { Spacing = 5, Children = { heading, _body } };
        Child = content;
        Update(turn.Text, turn.Status);
    }

    public void Update(string text, string status)
    {
        _reply = text;
        _body.Text = text.Length > 0 ? text : status switch
        {
            "streaming" => "Waiting for reply…",
            "complete" => "Empty reply",
            "failed" => "No reply received",
            _ => "Stopped before a reply arrived",
        };
        _status.Text = status switch
        {
            "streaming" => "Replying…",
            "interrupted" => "Interrupted",
            "failed" => "Failed",
            _ => "",
        };
        _status.IsVisible = !string.IsNullOrEmpty(_status.Text);
        _copy.IsVisible = text.Length > 0;
    }
}
