using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Kittex.Desktop;

internal sealed class ChatDialog : Window
{
    private readonly StackPanel _fields = new() { Spacing = 13 };
    private readonly WrapPanel _actions = new() { HorizontalAlignment = HorizontalAlignment.Right };
    private IInputElement? _capturedOwnerTrigger;

    public KittexArtVariant HeaderArtVariant { get; }

    public ChatDialog(string title, double width = 480, double maxHeight = 660, KittexArtVariant? artVariant = null)
    {
        Title = title;
        HeaderArtVariant = artVariant ?? KittexBrandAccents.ResolveDialogArtVariant(title);
        Width = width;
        MaxHeight = maxHeight;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = MainWindow.Palette("Paper");
        Foreground = MainWindow.Palette("Ink");
        AutomationProperties.SetName(this, title);

        var titleText = new TextBlock
        {
            Text = title,
            FontFamily = ResolveDisplayFont(),
            FontSize = 21,
            FontWeight = FontWeight.Medium,
            LineHeight = 27,
            Foreground = MainWindow.Palette("Ink"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };

        var ornament = new BlossomSprigAccent
        {
            Variant = BlossomSprigVariant.Corner,
            ArtVariant = HeaderArtVariant,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.82
        };
        Grid.SetColumn(ornament, 1);

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Children = { titleText, ornament }
        };

        var headerRule = new Border
        {
            Height = 1,
            Background = MainWindow.Palette("Rule"),
            Margin = new Thickness(0, 2, 0, 2)
        };

        var actionsFooterRule = new Border
        {
            Height = 1,
            Background = MainWindow.Palette("Rule"),
            Margin = new Thickness(0, 2, 0, 0)
        };

        var layout = new StackPanel
        {
            Margin = new Thickness(24, 20, 24, 20),
            Spacing = 14,
            Children =
            {
                headerGrid,
                headerRule,
                _fields,
                actionsFooterRule,
                _actions
            }
        };

        Content = new ScrollViewer
        {
            Content = layout,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        AddHandler(KeyDownEvent, OnDialogKeyDown, RoutingStrategies.Tunnel);
        Opened += OnDialogOpened;
        Closed += OnDialogClosed;
    }

    private static FontFamily ResolveDisplayFont()
    {
        if (Application.Current?.TryFindResource("DisplayFont", out object? res) == true && res is FontFamily ff)
            return ff;
        return new FontFamily("avares://Kittex/Assets#Lora, Sitka Heading, Georgia, serif");
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnDialogOpened(object? sender, EventArgs e)
    {
        if (Owner is TopLevel ownerTop)
        {
            _capturedOwnerTrigger = ownerTop.FocusManager?.GetFocusedElement();
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (FocusManager?.GetFocusedElement() is not null)
                return;

            foreach (var child in _fields.Children)
            {
                if (TryFocusFirstInput(child))
                    return;
            }

            for (int i = _actions.Children.Count - 1; i >= 0; i--)
            {
                if (_actions.Children[i] is Button { IsEnabled: true, IsVisible: true } btn)
                {
                    btn.Focus();
                    return;
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private static bool TryFocusFirstInput(Control control)
    {
        if (control is InputElement { Focusable: true, IsEnabled: true, IsVisible: true } ie and (TextBox or ComboBox or CheckBox or ListBox or Button))
        {
            ie.Focus();
            return true;
        }

        if (control is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (TryFocusFirstInput(child))
                    return true;
            }
        }
        else if (control is Decorator { Child: { } decChild })
        {
            return TryFocusFirstInput(decChild);
        }

        return false;
    }

    private void OnDialogClosed(object? sender, EventArgs e)
    {
        if (Owner is MainWindow mw)
        {
            mw.RestoreRememberedFocus(_capturedOwnerTrigger);
        }
        else if (_capturedOwnerTrigger is InputElement { IsVisible: true, IsEnabled: true, Focusable: true } target)
        {
            Dispatcher.UIThread.Post(() => target.Focus(), DispatcherPriority.Input);
        }
    }

    public T AddControl<T>(T control) where T : Control
    {
        _fields.Children.Add(control);
        return control;
    }

    public TextBlock AddText(string text)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 13,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
            Foreground = MainWindow.Palette("SecondaryInk")
        };
        _fields.Children.Add(block);
        return block;
    }

    public StackPanel AddField(string label, Control input)
    {
        var lbl = new Label
        {
            Content = label,
            Target = input,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = MainWindow.Palette("InkSoft"),
            Padding = new Thickness(0)
        };
        var field = new StackPanel
        {
            Spacing = 5,
            Children = { lbl, input }
        };
        _fields.Children.Add(field);
        return field;
    }

    public Button AddButton(string text, bool primary = false)
    {
        var button = new Button
        {
            Content = text,
            MinHeight = 32,
            Padding = new Thickness(13, 6),
            Margin = new Thickness(6, 2, 0, 0)
        };
        button.Classes.Add(primary ? "primary" : "secondary");
        AutomationProperties.SetName(button, text);
        _actions.Children.Add(button);
        return button;
    }

    public Button AddCancel(string text = "Cancel")
    {
        var cancel = new Button
        {
            Content = text,
            MinHeight = 32,
            Padding = new Thickness(12, 6),
            Margin = new Thickness(6, 2, 0, 0),
            IsCancel = true
        };
        cancel.Classes.Add("quiet");
        AutomationProperties.SetName(cancel, text);
        cancel.Click += (_, _) => Close();
        _actions.Children.Add(cancel);
        return cancel;
    }
}
