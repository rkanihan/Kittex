using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace Kittex.Desktop;

/// <summary>
/// Cohesive 1.5 px stroke vector icon set on a uniform 24x24 coordinate grid,
/// paired with attached properties so <see cref="Button"/> controls can render crisp
/// vector icons in their <c>ControlTheme</c> template while keeping string <c>.Content</c>
/// intact for Windows UI Automation and self-checks.
/// </summary>
public static class KittexIcons
{
    public const string IconControlClass = "kittex-icon";
    public const string ButtonHasIconClass = "has-kittex-icon";
    public const string ButtonHasIconWithLabelClass = "has-kittex-icon-with-label";

    public static readonly AttachedProperty<StreamGeometry?> IconProperty =
        AvaloniaProperty.RegisterAttached<Control, StreamGeometry?>(
            "Icon",
            typeof(KittexIcons),
            defaultValue: null);

    public static readonly AttachedProperty<double> IconSizeProperty =
        AvaloniaProperty.RegisterAttached<Control, double>(
            "IconSize",
            typeof(KittexIcons),
            defaultValue: 14.0);

    static KittexIcons()
    {
        IconProperty.Changed.AddClassHandler<Button>(OnButtonIconOrContentChanged);
        ContentControl.ContentProperty.Changed.AddClassHandler<Button>(OnButtonIconOrContentChanged);
    }

    public static StreamGeometry? GetIcon(AvaloniaObject element) =>
        element.GetValue(IconProperty);

    public static void SetIcon(AvaloniaObject element, StreamGeometry? value) =>
        element.SetValue(IconProperty, value);

    public static double GetIconSize(AvaloniaObject element) =>
        element.GetValue(IconSizeProperty);

    public static void SetIconSize(AvaloniaObject element, double value) =>
        element.SetValue(IconSizeProperty, value);

    private static void OnButtonIconOrContentChanged(Button button, AvaloniaPropertyChangedEventArgs _)
    {
        bool hasIcon = GetIcon(button) is not null;
        bool hasContent = button.Content switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            _ => true
        };

        button.Classes.Set(ButtonHasIconClass, hasIcon);
        button.Classes.Set(ButtonHasIconWithLabelClass, hasIcon && hasContent);
    }

    /// <summary>
    /// Creates a standalone 1.5 px stroke <see cref="PathIcon"/> using the <c>kittex-icon</c> template.
    /// </summary>
    public static PathIcon Create(StreamGeometry geometry, double size = 14.0, IBrush? foreground = null)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var icon = new PathIcon
        {
            Data = geometry,
            Width = size,
            Height = size,
            IsHitTestVisible = false,
            Focusable = false
        };
        icon.Classes.Add(IconControlClass);
        if (foreground is not null)
        {
            icon.Foreground = foreground;
        }
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        return icon;
    }

    // ==================== 24x24 1.5 px Stroke Geometries ====================

    private static StreamGeometry? _plus;
    public static StreamGeometry Plus =>
        _plus ??= StreamGeometry.Parse("M 12,5 V 19 M 5,12 H 19");

    private static StreamGeometry? _sendArrow;
    public static StreamGeometry SendArrow =>
        _sendArrow ??= StreamGeometry.Parse("M 12,19 V 5 M 6,11 L 12,5 L 18,11");

    public static StreamGeometry ArrowUp => SendArrow;

    private static StreamGeometry? _stopSquare;
    public static StreamGeometry StopSquare =>
        _stopSquare ??= StreamGeometry.Parse("M 7,7 H 17 V 17 H 7 Z");

    public static StreamGeometry SquareStop => StopSquare;

    private static StreamGeometry? _mic;
    public static StreamGeometry Mic =>
        _mic ??= StreamGeometry.Parse(
            "M 12,3 A 3,3 0 0 0 9,6 V 11 A 3,3 0 0 0 15,11 V 6 A 3,3 0 0 0 12,3 Z " +
            "M 19,10 V 11 A 7,7 0 0 1 5,11 V 10 M 12,18 V 21 M 8,21 H 16");

    private static StreamGeometry? _sliders;
    public static StreamGeometry Sliders =>
        _sliders ??= StreamGeometry.Parse(
            "M 4,6 H 10 M 14,6 H 20 M 12,4 A 2,2 0 1 0 12,8 A 2,2 0 1 0 12,4 Z " +
            "M 4,12 H 14 M 18,12 H 20 M 16,10 A 2,2 0 1 0 16,14 A 2,2 0 1 0 16,10 Z " +
            "M 4,18 H 6 M 10,18 H 20 M 8,16 A 2,2 0 1 0 8,20 A 2,2 0 1 0 8,16 Z");

    private static StreamGeometry? _spark;
    public static StreamGeometry Spark =>
        _spark ??= StreamGeometry.Parse(
            "M 12,3 L 14.2,9.8 L 21,12 L 14.2,14.2 L 12,21 L 9.8,14.2 L 3,12 L 9.8,9.8 Z");

    private static StreamGeometry? _brain;
    public static StreamGeometry Brain =>
        _brain ??= StreamGeometry.Parse(
            "M 12,4.5 A 3.4,3.4 0 0 0 6.2,6.8 A 4,4 0 0 0 4.8,13.6 A 3.8,3.8 0 0 0 7.4,19.2 A 3.2,3.2 0 0 0 12,19.5 V 4.5 Z " +
            "M 12,4.5 A 3.4,3.4 0 0 1 17.8,6.8 A 4,4 0 0 1 19.2,13.6 A 3.8,3.8 0 0 1 16.6,19.2 A 3.2,3.2 0 0 1 12,19.5");

    private static StreamGeometry? _memory;
    public static StreamGeometry Memory =>
        _memory ??= StreamGeometry.Parse(
            "M 6,4 H 18 A 2,2 0 0 1 20,6 V 20 L 12,16 L 4,20 V 6 A 2,2 0 0 1 6,4 Z");

    private static StreamGeometry? _sidebar;
    public static StreamGeometry Sidebar =>
        _sidebar ??= StreamGeometry.Parse(
            "M 4,5 H 20 A 1,1 0 0 1 21,6 V 18 A 1,1 0 0 1 20,19 H 4 A 1,1 0 0 1 3,18 V 6 A 1,1 0 0 1 4,5 Z M 9,5 V 19");

    private static StreamGeometry? _inspector;
    public static StreamGeometry Inspector =>
        _inspector ??= StreamGeometry.Parse(
            "M 4,5 H 20 A 1,1 0 0 1 21,6 V 18 A 1,1 0 0 1 20,19 H 4 A 1,1 0 0 1 3,18 V 6 A 1,1 0 0 1 4,5 Z M 15,5 V 19");

    public static StreamGeometry PanelRight => Inspector;

    private static StreamGeometry? _folder;
    public static StreamGeometry Folder =>
        _folder ??= StreamGeometry.Parse(
            "M 3,7 A 2,2 0 0 1 5,5 H 9.5 L 11.5,7.5 H 19 A 2,2 0 0 1 21,9.5 V 17.5 A 2,2 0 0 1 19,19.5 H 5 A 2,2 0 0 1 3,17.5 Z");

    private static StreamGeometry? _file;
    public static StreamGeometry File =>
        _file ??= StreamGeometry.Parse(
            "M 14,3 H 7 A 2,2 0 0 0 5,5 V 19 A 2,2 0 0 0 7,21 H 17 A 2,2 0 0 0 19,19 V 8 Z M 14,3 V 8 H 19");

    private static StreamGeometry? _diff;
    public static StreamGeometry Diff =>
        _diff ??= StreamGeometry.Parse(
            "M 12,4 V 12 M 8,8 H 16 M 8,17 H 16 M 4,3 H 20 V 21 H 4 Z");

    private static StreamGeometry? _terminal;
    public static StreamGeometry Terminal =>
        _terminal ??= StreamGeometry.Parse(
            "M 4,17 L 10,11 L 4,5 M 12,19 H 20");

    private static StreamGeometry? _globe;
    public static StreamGeometry Globe =>
        _globe ??= StreamGeometry.Parse(
            "M 12,3 A 9,9 0 1 0 12,21 A 9,9 0 1 0 12,3 Z M 3.5,12 H 20.5 " +
            "M 12,3 C 14.8,5.6 16,8.7 16,12 C 16,15.3 14.8,18.4 12,21 C 9.2,18.4 8,15.3 8,12 C 8,8.7 9.2,5.6 12,3 Z");

    private static StreamGeometry? _externalLink;
    public static StreamGeometry ExternalLink =>
        _externalLink ??= StreamGeometry.Parse(
            "M 14,4 H 20 V 10 M 20,4 L 10,14 M 18,13.5 V 18.5 A 1.5,1.5 0 0 1 16.5,20 H 5.5 A 1.5,1.5 0 0 1 4,18.5 V 7.5 A 1.5,1.5 0 0 1 5.5,6 H 10.5");

    private static StreamGeometry? _chevronRight;
    public static StreamGeometry ChevronRight =>
        _chevronRight ??= StreamGeometry.Parse("M 9,6 L 15,12 L 9,18");

    private static StreamGeometry? _chevronLeft;
    public static StreamGeometry ChevronLeft =>
        _chevronLeft ??= StreamGeometry.Parse("M 15,6 L 9,12 L 15,18");

    private static StreamGeometry? _chevronDown;
    public static StreamGeometry ChevronDown =>
        _chevronDown ??= StreamGeometry.Parse("M 6,9 L 12,15 L 18,9");

    private static StreamGeometry? _chevronUp;
    public static StreamGeometry ChevronUp =>
        _chevronUp ??= StreamGeometry.Parse("M 6,15 L 12,9 L 18,15");

    private static StreamGeometry? _refresh;
    public static StreamGeometry Refresh =>
        _refresh ??= StreamGeometry.Parse(
            "M 20,11 A 8,8 0 0 0 5.6,7.2 L 4,9 M 4,4 V 9 H 9 " +
            "M 4,13 A 8,8 0 0 0 18.4,16.8 L 20,15 M 20,20 V 15 H 15");

    private static StreamGeometry? _copy;
    public static StreamGeometry Copy =>
        _copy ??= StreamGeometry.Parse(
            "M 9,9 H 18 A 1.5,1.5 0 0 1 19.5,10.5 V 19.5 A 1.5,1.5 0 0 1 18,21 H 9 A 1.5,1.5 0 0 1 7.5,19.5 V 10.5 A 1.5,1.5 0 0 1 9,9 Z " +
            "M 5.5,15 H 5 A 1.5,1.5 0 0 1 3.5,13.5 V 5 A 1.5,1.5 0 0 1 5,3.5 H 13.5 A 1.5,1.5 0 0 1 15,5 V 5.5");

    private static StreamGeometry? _check;
    public static StreamGeometry Check =>
        _check ??= StreamGeometry.Parse("M 20,6 L 9,17 L 4,12");

    private static StreamGeometry? _close;
    public static StreamGeometry Close =>
        _close ??= StreamGeometry.Parse("M 6,6 L 18,18 M 18,6 L 6,18");

    private static StreamGeometry? _moreHorizontal;
    public static StreamGeometry MoreHorizontal =>
        _moreHorizontal ??= StreamGeometry.Parse(
            "M 5,11 A 1,1 0 1 0 5,13 A 1,1 0 1 0 5,11 Z " +
            "M 12,11 A 1,1 0 1 0 12,13 A 1,1 0 1 0 12,11 Z " +
            "M 19,11 A 1,1 0 1 0 19,13 A 1,1 0 1 0 19,11 Z");

    private static StreamGeometry? _search;
    public static StreamGeometry Search =>
        _search ??= StreamGeometry.Parse(
            "M 11,4 A 7,7 0 1 0 11,18 A 7,7 0 1 0 11,4 Z M 16.2,16.2 L 20.5,20.5");

    private static StreamGeometry? _edit;
    public static StreamGeometry Edit =>
        _edit ??= StreamGeometry.Parse(
            "M 16.5,3.5 A 2.1,2.1 0 0 1 19.5,6.5 L 7.5,18.5 L 3.5,19.5 L 4.5,15.5 Z");

    private static StreamGeometry? _trash;
    public static StreamGeometry Trash =>
        _trash ??= StreamGeometry.Parse(
            "M 4,6 H 20 M 9,6 V 4 A 1,1 0 0 1 10,3 H 14 A 1,1 0 0 1 15,4 V 6 " +
            "M 6.5,6 L 7.3,19 A 1.5,1.5 0 0 0 8.8,20.5 H 15.2 A 1.5,1.5 0 0 0 16.7,19 L 17.5,6 " +
            "M 10,10.5 V 16.5 M 14,10.5 V 16.5");

    private static StreamGeometry? _zoomIn;
    public static StreamGeometry ZoomIn =>
        _zoomIn ??= StreamGeometry.Parse(
            "M 11,4 A 7,7 0 1 0 11,18 A 7,7 0 1 0 11,4 Z M 16.2,16.2 L 20.5,20.5 M 11,8 V 14 M 8,11 H 14");

    private static StreamGeometry? _zoomOut;
    public static StreamGeometry ZoomOut =>
        _zoomOut ??= StreamGeometry.Parse(
            "M 11,4 A 7,7 0 1 0 11,18 A 7,7 0 1 0 11,4 Z M 16.2,16.2 L 20.5,20.5 M 8,11 H 14");

    private static StreamGeometry? _fitWidth;
    public static StreamGeometry FitWidth =>
        _fitWidth ??= StreamGeometry.Parse(
            "M 4,5 V 19 M 20,5 V 19 M 7,12 H 17 M 10,9 L 7,12 L 10,15 M 14,9 L 17,12 L 14,15");

    private static StreamGeometry? _maximize;
    public static StreamGeometry Maximize =>
        _maximize ??= StreamGeometry.Parse(
            "M 8,3 H 4 A 1,1 0 0 0 3,4 V 8 M 16,3 H 20 A 1,1 0 0 1 21,4 V 8 " +
            "M 3,16 V 20 A 1,1 0 0 0 4,21 H 8 M 21,16 V 20 A 1,1 0 0 1 20,21 H 16");

    private static StreamGeometry? _shield;
    public static StreamGeometry Shield =>
        _shield ??= StreamGeometry.Parse(
            "M 12,3 L 19,6 V 11.5 C 19,16.2 15.9,19.8 12,21 C 8.1,19.8 5,16.2 5,11.5 V 6 Z");

    private static StreamGeometry? _plug;
    public static StreamGeometry Plug =>
        _plug ??= StreamGeometry.Parse(
            "M 9,3 V 8 M 15,3 V 8 M 6,8 H 18 V 12 A 6,6 0 0 1 6,12 Z M 12,18 V 21");

    private static StreamGeometry? _bookOpen;
    public static StreamGeometry BookOpen =>
        _bookOpen ??= StreamGeometry.Parse(
            "M 2.5,5.5 H 8.5 A 3.5,3.5 0 0 1 12,9 V 19.5 A 2.8,2.8 0 0 0 9.2,17 H 2.5 Z " +
            "M 21.5,5.5 H 15.5 A 3.5,3.5 0 0 0 12,9 V 19.5 A 2.8,2.8 0 0 1 14.8,17 H 21.5 Z");

    private static StreamGeometry? _key;
    public static StreamGeometry Key =>
        _key ??= StreamGeometry.Parse(
            "M 8.2,10.2 A 4.8,4.8 0 1 0 8.2,19.8 A 4.8,4.8 0 1 0 8.2,10.2 Z M 11.7,11.7 L 20.2,3.2 M 16.2,7.2 L 19.2,10.2 M 18.8,4.6 L 21.2,7");

    private static StreamGeometry? _diagnostics;
    public static StreamGeometry Diagnostics =>
        _diagnostics ??= StreamGeometry.Parse(
            "M 9,3.5 H 15 A 1,1 0 0 1 16,4.5 V 6 H 8 V 4.5 A 1,1 0 0 1 9,3.5 Z " +
            "M 8,5 H 6 A 2,2 0 0 0 4,7 V 19.5 A 2,2 0 0 0 6,21.5 H 18 A 2,2 0 0 0 20,19.5 V 7 A 2,2 0 0 0 18,5 H 16 " +
            "M 7.5,13.5 H 9.8 L 11.2,9.8 L 12.9,17.2 L 14.3,13.5 H 16.5");

    public static StreamGeometry Stethoscope => Diagnostics;

    private static StreamGeometry? _messageSquare;
    public static StreamGeometry MessageSquare =>
        _messageSquare ??= StreamGeometry.Parse(
            "M 20,15 A 2,2 0 0 1 18,17 H 8 L 4,21 V 6 A 2,2 0 0 1 6,4 H 18 A 2,2 0 0 1 20,6 Z");

    private static StreamGeometry? _briefcase;
    public static StreamGeometry Briefcase =>
        _briefcase ??= StreamGeometry.Parse(
            "M 4,7 H 20 A 1.5,1.5 0 0 1 21.5,8.5 V 18.5 A 1.5,1.5 0 0 1 20,20 H 4 A 1.5,1.5 0 0 1 2.5,18.5 V 8.5 A 1.5,1.5 0 0 1 4,7 Z " +
            "M 9,7 V 5 A 1.5,1.5 0 0 1 10.5,3.5 H 13.5 A 1.5,1.5 0 0 1 15,5 V 7 M 2.5,12.5 H 21.5");

    private static StreamGeometry? _atSign;
    public static StreamGeometry AtSign =>
        _atSign ??= StreamGeometry.Parse(
            "M 12,8.5 A 3.5,3.5 0 1 0 12,15.5 A 3.5,3.5 0 1 0 12,8.5 Z " +
            "M 15.5,8.5 V 13.5 A 2.2,2.2 0 0 0 19.9,13.5 V 12 A 7.9,7.9 0 1 0 15.5,19.1");

    private static StreamGeometry? _sun;
    public static StreamGeometry Sun =>
        _sun ??= StreamGeometry.Parse(
            "M 12,7.5 A 4.5,4.5 0 1 0 12,16.5 A 4.5,4.5 0 1 0 12,7.5 Z " +
            "M 12,2.5 V 4.5 M 12,19.5 V 21.5 M 2.5,12 H 4.5 M 19.5,12 H 21.5 " +
            "M 5.3,5.3 L 6.7,6.7 M 17.3,17.3 L 18.7,18.7 M 18.7,5.3 L 17.3,6.7 M 6.7,17.3 L 5.3,18.7");

    private static StreamGeometry? _warmGlow;
    public static StreamGeometry WarmGlow =>
        _warmGlow ??= StreamGeometry.Parse(
            "M 4,16.5 H 20 M 6.5,19.5 H 17.5 M 7,16.5 A 5,5 0 0 1 17,16.5 " +
            "M 12,6.5 V 8.5 M 6.3,8.8 L 7.8,10.3 M 17.7,8.8 L 16.2,10.3");

    private static StreamGeometry? _moon;
    public static StreamGeometry Moon =>
        _moon ??= StreamGeometry.Parse(
            "M 20.2,14.6 A 8.2,8.2 0 0 1 9.4,3.8 A 8.2,8.2 0 1 0 20.2,14.6 Z");

    private static StreamGeometry? _radio;
    public static StreamGeometry Radio =>
        _radio ??= StreamGeometry.Parse(
            "M 12,10.5 A 1.5,1.5 0 1 0 12,13.5 A 1.5,1.5 0 1 0 12,10.5 Z " +
            "M 8.46,8.46 A 5,5 0 0 0 8.46,15.54 M 15.54,8.46 A 5,5 0 0 1 15.54,15.54 " +
            "M 5.99,5.99 A 8.5,8.5 0 0 0 5.99,18.01 M 18.01,5.99 A 8.5,8.5 0 0 1 18.01,18.01");

    /// <summary>
    /// All named icons in the Kittex catalog for self-check enumeration and visual inspection.
    /// </summary>
    public static IReadOnlyDictionary<string, StreamGeometry> Catalog { get; } =
        new Dictionary<string, StreamGeometry>(StringComparer.Ordinal)
        {
            [nameof(Plus)] = Plus,
            [nameof(SendArrow)] = SendArrow,
            [nameof(ArrowUp)] = ArrowUp,
            [nameof(StopSquare)] = StopSquare,
            [nameof(SquareStop)] = SquareStop,
            [nameof(Mic)] = Mic,
            [nameof(Sliders)] = Sliders,
            [nameof(Spark)] = Spark,
            [nameof(Brain)] = Brain,
            [nameof(Memory)] = Memory,
            [nameof(Sidebar)] = Sidebar,
            [nameof(Inspector)] = Inspector,
            [nameof(PanelRight)] = PanelRight,
            [nameof(Folder)] = Folder,
            [nameof(File)] = File,
            [nameof(Diff)] = Diff,
            [nameof(Terminal)] = Terminal,
            [nameof(Globe)] = Globe,
            [nameof(ExternalLink)] = ExternalLink,
            [nameof(ChevronRight)] = ChevronRight,
            [nameof(ChevronLeft)] = ChevronLeft,
            [nameof(ChevronDown)] = ChevronDown,
            [nameof(ChevronUp)] = ChevronUp,
            [nameof(Refresh)] = Refresh,
            [nameof(Copy)] = Copy,
            [nameof(Check)] = Check,
            [nameof(Close)] = Close,
            [nameof(MoreHorizontal)] = MoreHorizontal,
            [nameof(Search)] = Search,
            [nameof(Edit)] = Edit,
            [nameof(Trash)] = Trash,
            [nameof(ZoomIn)] = ZoomIn,
            [nameof(ZoomOut)] = ZoomOut,
            [nameof(FitWidth)] = FitWidth,
            [nameof(Maximize)] = Maximize,
            [nameof(Shield)] = Shield,
            [nameof(Plug)] = Plug,
            [nameof(BookOpen)] = BookOpen,
            [nameof(Key)] = Key,
            [nameof(Diagnostics)] = Diagnostics,
            [nameof(Stethoscope)] = Stethoscope,
            [nameof(MessageSquare)] = MessageSquare,
            [nameof(Briefcase)] = Briefcase,
            [nameof(AtSign)] = AtSign,
            [nameof(Sun)] = Sun,
            [nameof(WarmGlow)] = WarmGlow,
            [nameof(Moon)] = Moon,
            [nameof(Radio)] = Radio
        };
}
