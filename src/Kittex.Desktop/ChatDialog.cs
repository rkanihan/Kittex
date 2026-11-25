using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Kittex.Desktop;

internal sealed class ChatDialog : Window
{
    private readonly StackPanel _fields = new() { Spacing = 12 };
    private readonly WrapPanel _actions = new() { HorizontalAlignment = HorizontalAlignment.Right };

    public ChatDialog(string title)
    {
        Title = title;
        Width = 465;
        MaxHeight = 590;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = MainWindow.Palette("Paper");
        Foreground = MainWindow.Palette("Ink");
        var layout = new StackPanel { Margin = new Thickness(22, 17, 22, 18), Spacing = 16 };
        layout.Children.Add(_fields);
        layout.Children.Add(_actions);
        Content = new ScrollViewer { Content = layout, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    public TextBlock AddText(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = MainWindow.Palette("SecondaryInk") };
        _fields.Children.Add(block);
        return block;
    }

    public StackPanel AddField(string label, Control input)
    {
        var field = new StackPanel { Spacing = 5 };
        field.Children.Add(new Label { Content = label, Target = input, Padding = new Thickness(0) });
        field.Children.Add(input);
        _fields.Children.Add(field);
        return field;
    }

    public Button AddButton(string text, bool primary = false)
    {
        var button = new Button { Content = text, Margin = new Thickness(4, 0, 0, 0) };
        button.Classes.Add(primary ? "primary" : "quiet");
        _actions.Children.Add(button);
        return button;
    }

    public Button AddCancel(string text = "Cancel")
    {
        var cancel = AddButton(text);
        cancel.IsCancel = true;
        cancel.Click += (_, _) => Close();
        return cancel;
    }
}
