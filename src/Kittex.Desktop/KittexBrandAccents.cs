using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace Kittex.Desktop;

public enum BlossomSprigVariant
{
    EmptyState = 0,
    Corner = 1,
    InlineOrnament = 2
}

public enum KittexArtVariant
{
    WordmarkFlourish = 0,
    SidebarDividerCat = 1,
    InspectorPeekingKitten = 2,
    WelcomeWeepingBough = 3,
    MarginClimbingVineLeft = 4,
    MarginTrailingVineRight = 5,
    FloatingSakuraPetals = 6,
    CamelliaBranch = 7,
    TwinSakuraBuds = 8,
    WildflowerFern = 9,
    StarJasmineVine = 10,
    RosehipCluster = 11
}

/// <summary>
/// Provides restrained Kittex botanical blossom-sprig vector accents for quiet empty states
/// and menu/dialog header corners, alongside OS reduced-motion, OS high-contrast, and WCAG 2.1
/// contrast-ratio utilities.
/// </summary>
public static class KittexBrandAccents
{
    private const uint SPI_GETHIGHCONTRAST = 0x0042;
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
    private const uint HCF_HIGHCONTRASTON = 0x00000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct HIGHCONTRASTW
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr lpszDefaultScheme;
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoBool(
        uint uiAction,
        uint uiParam,
        ref int pvParam,
        uint fWinIni);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoHighContrast(
        uint uiAction,
        uint uiParam,
        ref HIGHCONTRASTW pvParam,
        uint fWinIni);

    /// <summary>
    /// Optional deterministic override for automated accessibility checks.
    /// When null, <see cref="IsReducedMotionEnabled"/> queries the OS preference.
    /// </summary>
    public static bool? ReducedMotionOverride { get; set; }

    /// <summary>
    /// Optional deterministic override for OS High Contrast detection in automated checks.
    /// </summary>
    public static bool? HighContrastOverride { get; set; }

    private static StreamGeometry? _blossomTwigGeometry;
    private static StreamGeometry? _blossomPetalsGeometry;
    private static StreamGeometry? _blossomLeavesGeometry;
    private static StreamGeometry? _blossomStamenGeometry;
    private static StreamGeometry? _cornerTwigGeometry;
    private static StreamGeometry? _cornerPetalsGeometry;
    private static StreamGeometry? _singleBlossomGeometry;

    /// <summary>
    /// Delicate 1.25 px botanical twig arc in a 96x40 coordinate space.
    /// </summary>
    public static StreamGeometry BlossomTwigGeometry =>
        _blossomTwigGeometry ??= StreamGeometry.Parse(
            "M 8,31 Q 30,27 52,19 Q 70,13 88,9 M 38,24 Q 33,17 26,14 M 62,16 Q 67,23 75,25");

    /// <summary>
    /// Two subtle 5-petal blossoms positioned along <see cref="BlossomTwigGeometry"/> (96x40).
    /// </summary>
    public static StreamGeometry BlossomPetalsGeometry =>
        _blossomPetalsGeometry ??= StreamGeometry.Parse(
            "M 50,18 C 45,20 43,15 47,13 C 42,11 45,6 49,8 C 49,3 55,3 55,8 C 59,5 62,10 58,13 C 63,14 60,20 55,18 C 55,23 50,23 50,18 Z " +
            "M 24,15 C 20,16 19,12 22,11 C 18,9 21,5 24,7 C 24,3 29,3 29,7 C 32,5 35,9 31,11 C 35,12 33,16 29,15 C 29,19 24,19 24,15 Z");

    /// <summary>
    /// Small leaf buds along <see cref="BlossomTwigGeometry"/> (96x40).
    /// </summary>
    public static StreamGeometry BlossomLeavesGeometry =>
        _blossomLeavesGeometry ??= StreamGeometry.Parse(
            "M 71,13 Q 77,6 84,8 Q 79,14 71,13 Z M 74,25 Q 81,23 85,27 Q 78,29 74,25 Z M 14,30 Q 19,24 25,26 Q 20,31 14,30 Z");

    /// <summary>
    /// Stamen centers for <see cref="BlossomPetalsGeometry"/> (96x40).
    /// </summary>
    public static StreamGeometry BlossomStamenGeometry =>
        _blossomStamenGeometry ??= StreamGeometry.Parse(
            "M 51.3,13 A 1.5,1.5 0 1 0 54.3,13 A 1.5,1.5 0 1 0 51.3,13 Z " +
            "M 25.5,11 A 1.2,1.2 0 1 0 27.9,11 A 1.2,1.2 0 1 0 25.5,11 Z");

    /// <summary>
    /// Compact corner sprig twig in a 56x28 coordinate space.
    /// </summary>
    public static StreamGeometry CornerTwigGeometry =>
        _cornerTwigGeometry ??= StreamGeometry.Parse(
            "M 52,4 Q 37,11 22,16 Q 13,19 5,20 M 31,13 Q 29,7 33,4");

    /// <summary>
    /// Compact corner blossom petals in a 56x28 coordinate space.
    /// </summary>
    public static StreamGeometry CornerPetalsGeometry =>
        _cornerPetalsGeometry ??= StreamGeometry.Parse(
            "M 22,16 C 18,18 16,13 20,11 C 16,10 18,5 22,7 C 22,3 27,3 27,7 C 31,5 33,9 30,11 C 34,13 31,18 27,16 C 27,20 22,20 22,16 Z");

    /// <summary>
    /// Minimal 5-petal blossom emblem in a 24x24 coordinate space.
    /// </summary>
    public static StreamGeometry SingleBlossomGeometry =>
        _singleBlossomGeometry ??= StreamGeometry.Parse(
            "M 10.5,14.5 C 6.8,16 5.5,11.5 8.8,9.8 C 5.5,8.2 7.8,4 11,6.2 C 11,2.5 15.5,2.5 15.2,6.2 C 18.5,4.2 20.5,8.5 17.2,10 C 20.5,11.5 18.5,16 14.8,14.5 C 14.8,18.2 10.5,18.2 10.5,14.5 Z");

    /// <summary>
    /// Returns true when animations/transitions should be suppressed because Windows client-area
    /// animations are turned off (<c>SPI_GETCLIENTAREAANIMATION</c>), <c>KITTEX_REDUCED_MOTION=1</c>,
    /// or <see cref="ReducedMotionOverride"/> is true.
    /// </summary>
    public static bool IsReducedMotionEnabled()
    {
        if (ReducedMotionOverride.HasValue)
            return ReducedMotionOverride.Value;

        string? env = Environment.GetEnvironmentVariable("KITTEX_REDUCED_MOTION");
        if (!string.IsNullOrWhiteSpace(env))
        {
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(env, "0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                int clientAreaAnimation = 1;
                if (SystemParametersInfoBool(SPI_GETCLIENTAREAANIMATION, 0, ref clientAreaAnimation, 0))
                {
                    return clientAreaAnimation == 0;
                }
            }
            catch
            {
                // Fall back to false if Win32 user32 query is unavailable.
            }
        }

        return false;
    }

    /// <summary>
    /// Queries Windows <c>SPI_GETHIGHCONTRAST</c> (or <see cref="HighContrastOverride"/> / <c>KITTEX_HIGH_CONTRAST</c>).
    /// </summary>
    public static bool IsWindowsHighContrastEnabled()
    {
        if (HighContrastOverride.HasValue)
            return HighContrastOverride.Value;

        string? env = Environment.GetEnvironmentVariable("KITTEX_HIGH_CONTRAST");
        if (!string.IsNullOrWhiteSpace(env))
        {
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(env, "0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                var hc = new HIGHCONTRASTW
                {
                    cbSize = (uint)Marshal.SizeOf<HIGHCONTRASTW>()
                };
                if (SystemParametersInfoHighContrast(SPI_GETHIGHCONTRAST, hc.cbSize, ref hc, 0))
                {
                    return (hc.dwFlags & HCF_HIGHCONTRASTON) != 0;
                }
            }
            catch
            {
                // Ignore if unavailable.
            }
        }

        return false;
    }

    /// <summary>
    /// Computes WCAG 2.1 sRGB relative luminance in [0.0, 1.0].
    /// </summary>
    public static double ComputeRelativeLuminance(Color color)
    {
        static double Linearize(byte channel)
        {
            double srgb = channel / 255.0;
            return srgb <= 0.04045
                ? srgb / 12.92
                : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }

        double r = Linearize(color.R);
        double g = Linearize(color.G);
        double b = Linearize(color.B);
        return (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
    }

    /// <summary>
    /// Computes the WCAG 2.1 contrast ratio in [1.0, 21.0] between <paramref name="foreground"/>
    /// (alpha-composited over <paramref name="background"/> when semi-transparent) and <paramref name="background"/>.
    /// </summary>
    public static double ComputeContrastRatio(Color foreground, Color background)
    {
        Color effectiveFg = foreground.A < 255
            ? CompositeOver(foreground, background)
            : foreground;

        double lum1 = ComputeRelativeLuminance(effectiveFg);
        double lum2 = ComputeRelativeLuminance(background);
        double lighter = Math.Max(lum1, lum2);
        double darker = Math.Min(lum1, lum2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>
    /// Computes the WCAG 2.1 contrast ratio between two hex color strings (e.g. <c>#413238</c> and <c>#FFFCF8</c>).
    /// </summary>
    public static double ComputeContrastRatio(string foregroundHex, string backgroundHex) =>
        ComputeContrastRatio(Color.Parse(foregroundHex), Color.Parse(backgroundHex));

    /// <summary>
    /// Computes the WCAG 2.1 contrast ratio between two <see cref="ISolidColorBrush"/> instances.
    /// </summary>
    public static double ComputeContrastRatio(IBrush? foreground, IBrush? background)
    {
        if (foreground is ISolidColorBrush fgSolid && background is ISolidColorBrush bgSolid)
        {
            return ComputeContrastRatio(fgSolid.Color, bgSolid.Color);
        }

        return 21.0;
    }

    private static Color CompositeOver(Color fg, Color bg)
    {
        double alpha = fg.A / 255.0;
        byte r = (byte)Math.Clamp(Math.Round((fg.R * alpha) + (bg.R * (1.0 - alpha))), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round((fg.G * alpha) + (bg.G * (1.0 - alpha))), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round((fg.B * alpha) + (bg.B * (1.0 - alpha))), 0, 255);
        return Color.FromArgb(255, r, g, b);
    }

    /// <summary>
    /// Maps a modal dialog or surface title deterministically to a context-appropriate botanical motif.
    /// </summary>
    public static KittexArtVariant ResolveDialogArtVariant(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return KittexArtVariant.RosehipCluster;

        if (ContainsAny(title, "Connector", "Plugin", "MCP", "Cloud", "Write back"))
            return KittexArtVariant.StarJasmineVine;

        if (ContainsAny(title, "Memor", "Library", "Sharing", "Outbound"))
            return KittexArtVariant.WildflowerFern;

        if (ContainsAny(title, "Connection", "Account", "API", "Sign", "Switch", "Destination"))
            return KittexArtVariant.TwinSakuraBuds;

        if (ContainsAny(title, "Project", "Workspace", "Folder", "Relink"))
            return KittexArtVariant.CamelliaBranch;

        return KittexArtVariant.RosehipCluster;
    }

    private static bool ContainsAny(string text, params string[] tokens)
    {
        foreach (string token in tokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Creates a delicate botanical blossom-sprig ornament for quiet empty states.
    /// </summary>
    public static BlossomSprigAccent CreateEmptyStateSprig(
        double width = 124,
        double height = 44,
        KittexArtVariant? artVariant = null) =>
        new()
        {
            Variant = BlossomSprigVariant.EmptyState,
            ArtVariant = artVariant ?? KittexArtVariant.WelcomeWeepingBough,
            Width = width,
            Height = height,
            HorizontalAlignment = HorizontalAlignment.Center
        };

    /// <summary>
    /// Creates a subtle corner botanical detail for dialog/popover headers or empty cards.
    /// </summary>
    public static BlossomSprigAccent CreateCornerSprig(
        double width = 56,
        double height = 28,
        HorizontalAlignment horizontalAlignment = HorizontalAlignment.Right,
        KittexArtVariant? artVariant = null) =>
        new()
        {
            Variant = BlossomSprigVariant.Corner,
            ArtVariant = artVariant ?? KittexArtVariant.RosehipCluster,
            Width = width,
            Height = height,
            HorizontalAlignment = horizontalAlignment,
            VerticalAlignment = VerticalAlignment.Top
        };

    /// <summary>
    /// Creates a quiet hairline divider centered around a delicate sakura flourish for welcome/empty states.
    /// </summary>
    public static Control CreateSectionOrnament(double maxWidth = 180, KittexArtVariant? artVariant = null)
    {
        var leftRule = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Center
        };
        leftRule.Bind(Border.BackgroundProperty, Application.Current!.GetResourceObservable("Rule"));

        var rightRule = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Center
        };
        rightRule.Bind(Border.BackgroundProperty, Application.Current!.GetResourceObservable("Rule"));

        var center = new BlossomSprigAccent
        {
            Variant = BlossomSprigVariant.InlineOrnament,
            ArtVariant = artVariant ?? KittexArtVariant.TwinSakuraBuds,
            Width = 34,
            Height = 18,
            Margin = new Thickness(8, 0)
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,*"),
            MaxWidth = maxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
            Focusable = false
        };
        AutomationProperties.SetAccessibilityView(grid, AccessibilityView.Raw);
        grid.Children.Add(leftRule);
        Grid.SetColumn(center, 1);
        grid.Children.Add(center);
        Grid.SetColumn(rightRule, 2);
        grid.Children.Add(rightRule);
        return grid;
    }
}

/// <summary>
/// Lightweight vector botanical sprig control rendered purely for quiet empty states and menu corners.
/// Non-interactive and automatically adapts to <c>Light</c> and <c>HighContrast</c> theme variants.
/// </summary>
public sealed class BlossomSprigAccent : ContentControl
{
    public static readonly StyledProperty<BlossomSprigVariant> VariantProperty =
        AvaloniaProperty.Register<BlossomSprigAccent, BlossomSprigVariant>(
            nameof(Variant),
            BlossomSprigVariant.EmptyState);

    public static readonly StyledProperty<KittexArtVariant?> ArtVariantProperty =
        AvaloniaProperty.Register<BlossomSprigAccent, KittexArtVariant?>(
            nameof(ArtVariant),
            defaultValue: null);

    private double _autoMaxWidth = double.PositiveInfinity;
    private double _autoMaxHeight = double.PositiveInfinity;
    private double _autoOpacity = -1.0;
    private bool _autoHorizontalAlignment = true;
    private bool _autoVerticalAlignment = true;
    private bool _applyingDefaults;

    public BlossomSprigVariant Variant
    {
        get => GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    public KittexArtVariant? ArtVariant
    {
        get => GetValue(ArtVariantProperty);
        set => SetValue(ArtVariantProperty, value);
    }

    public KittexArtVariant EffectiveArtVariant =>
        ArtVariant ?? Variant switch
        {
            BlossomSprigVariant.InlineOrnament => KittexArtVariant.WordmarkFlourish,
            BlossomSprigVariant.Corner => KittexArtVariant.RosehipCluster,
            _ => KittexArtVariant.WelcomeWeepingBough
        };

    public BlossomSprigAccent()
    {
        IsHitTestVisible = false;
        Focusable = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        RebuildVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_applyingDefaults)
        {
            if (change.Property == MaxWidthProperty)
                _autoMaxWidth = double.NaN;
            else if (change.Property == MaxHeightProperty)
                _autoMaxHeight = double.NaN;
            else if (change.Property == HorizontalAlignmentProperty)
                _autoHorizontalAlignment = false;
            else if (change.Property == VerticalAlignmentProperty)
                _autoVerticalAlignment = false;
            else if (change.Property == OpacityProperty)
                _autoOpacity = -1.0;
        }

        if (change.Property == VariantProperty || change.Property == ArtVariantProperty)
        {
            RebuildVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeVariantChanged;
        RebuildVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeVariantChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e) => RebuildVisual();

    private void RebuildVisual()
    {
        bool highContrast = App.IsHighContrastVariant(ActualThemeVariant);
        bool isDark = App.IsDarkVariant(ActualThemeVariant);
        bool isWarm = App.IsWarmVariant(ActualThemeVariant);
        KittexArtVariant art = EffectiveArtVariant;

        (double maxW, double maxH, HorizontalAlignment defaultHAlign, VerticalAlignment defaultVAlign, double lightOpacity) = art switch
        {
            KittexArtVariant.WordmarkFlourish => (28.0, 20.0, HorizontalAlignment.Center, VerticalAlignment.Center, 0.80),
            KittexArtVariant.SidebarDividerCat => (double.PositiveInfinity, 28.0, HorizontalAlignment.Stretch, VerticalAlignment.Center, 1.0),
            KittexArtVariant.InspectorPeekingKitten => (96.0, 40.0, HorizontalAlignment.Center, VerticalAlignment.Center, 0.88),
            KittexArtVariant.WelcomeWeepingBough => (136.0, 50.0, HorizontalAlignment.Center, VerticalAlignment.Center, 0.72),
            KittexArtVariant.MarginClimbingVineLeft => (34.0, 220.0, HorizontalAlignment.Left, VerticalAlignment.Bottom, 0.38),
            KittexArtVariant.MarginTrailingVineRight => (34.0, 210.0, HorizontalAlignment.Right, VerticalAlignment.Top, 0.38),
            KittexArtVariant.FloatingSakuraPetals => (148.0, 44.0, HorizontalAlignment.Center, VerticalAlignment.Center, 0.92),
            KittexArtVariant.CamelliaBranch => (58.0, 30.0, HorizontalAlignment.Right, VerticalAlignment.Top, 0.78),
            KittexArtVariant.TwinSakuraBuds => (56.0, 28.0, HorizontalAlignment.Right, VerticalAlignment.Top, 0.78),
            KittexArtVariant.WildflowerFern => (58.0, 28.0, HorizontalAlignment.Right, VerticalAlignment.Top, 0.78),
            KittexArtVariant.StarJasmineVine => (58.0, 28.0, HorizontalAlignment.Right, VerticalAlignment.Top, 0.78),
            _ => (56.0, 28.0, HorizontalAlignment.Right, VerticalAlignment.Top, 0.78)
        };

        double targetOpacity = highContrast
            ? (art == KittexArtVariant.SidebarDividerCat ? 1.0 :
               art is KittexArtVariant.MarginClimbingVineLeft or KittexArtVariant.MarginTrailingVineRight or KittexArtVariant.FloatingSakuraPetals ? 0.0 : 0.92)
            : (isDark && art is KittexArtVariant.MarginClimbingVineLeft or KittexArtVariant.MarginTrailingVineRight ? 0.34 : lightOpacity);

        _applyingDefaults = true;
        try
        {
            if (double.IsPositiveInfinity(MaxWidth) || (!double.IsNaN(_autoMaxWidth) && Math.Abs(MaxWidth - _autoMaxWidth) < 0.0001))
            {
                MaxWidth = maxW;
                _autoMaxWidth = maxW;
            }

            if (double.IsPositiveInfinity(MaxHeight) || (!double.IsNaN(_autoMaxHeight) && Math.Abs(MaxHeight - _autoMaxHeight) < 0.0001))
            {
                MaxHeight = maxH;
                _autoMaxHeight = maxH;
            }

            if (_autoHorizontalAlignment)
                HorizontalAlignment = defaultHAlign;

            if (_autoVerticalAlignment)
                VerticalAlignment = defaultVAlign;

            if (_autoOpacity < 0.0 ? !IsSet(OpacityProperty) : Math.Abs(Opacity - _autoOpacity) < 0.0001)
            {
                Opacity = targetOpacity;
                _autoOpacity = targetOpacity;
            }
        }
        finally
        {
            _applyingDefaults = false;
        }

        if (art == KittexArtVariant.SidebarDividerCat)
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Center;
            ClipToBounds = false;
            Content = new SidebarDividerCatSurface(highContrast, isWarm, isDark, ResolveBrush("Rule", highContrast ? "#FFFFFF" : "#DFCECC"));
            return;
        }

        Canvas artCanvas = BuildMotifCanvas(art, highContrast, isWarm, isDark);
        Content = new Viewbox
        {
            MaxWidth = maxW,
            MaxHeight = maxH,
            Stretch = Stretch.Uniform,
            Child = artCanvas
        };
    }

    private Canvas BuildMotifCanvas(KittexArtVariant art, bool highContrast, bool isWarm, bool isDark)
    {
        IBrush twigStroke = ResolveBrush("MutedInk", highContrast ? "#D6D6D6" : "#8C737B");
        IBrush petalFill = isDark
            ? new SolidColorBrush(Color.Parse("#A26273"))
            : ResolveBrush("Blossom", highContrast ? "#2B2500" : "#F1C8CD");
        IBrush petalStroke = isDark
            ? new SolidColorBrush(Color.Parse("#744754"))
            : ResolveBrush("RuleStrong", highContrast ? "#FFFF00" : "#CCB6B4");
        IBrush leafFill = new SolidColorBrush(Color.Parse(highContrast ? "#383838" : isDark ? "#3A483B" : isWarm ? "#CED5BF" : "#DCE2CE"));
        IBrush stamenFill = ResolveBrush("AccentRose", highContrast ? "#FFFF00" : "#83475A");
        IBrush ruleStroke = ResolveBrush("Rule", highContrast ? "#FFFFFF" : "#DFCECC");

        return art switch
        {
            KittexArtVariant.WordmarkFlourish => BuildWordmarkFlourish(twigStroke, petalFill, petalStroke, leafFill, stamenFill),
            KittexArtVariant.InspectorPeekingKitten => BuildInspectorPeekingKitten(highContrast, isWarm, isDark, twigStroke, petalFill, petalStroke, leafFill, stamenFill, ruleStroke),
            KittexArtVariant.WelcomeWeepingBough => BuildWelcomeWeepingBough(twigStroke, petalFill, petalStroke, leafFill, stamenFill),
            KittexArtVariant.MarginClimbingVineLeft => BuildMarginClimbingVineLeft(twigStroke, petalFill, petalStroke, leafFill, stamenFill),
            KittexArtVariant.MarginTrailingVineRight => BuildMarginTrailingVineRight(twigStroke, petalFill, petalStroke, leafFill, stamenFill),
            KittexArtVariant.FloatingSakuraPetals => BuildFloatingSakuraPetals(petalFill, petalStroke, stamenFill),
            _ => BuildDialogMotifCanvas(art, twigStroke, petalFill, petalStroke, leafFill, stamenFill)
        };
    }

    private static void AddPath(
        Canvas canvas,
        string pathData,
        IBrush? fill,
        IBrush? stroke,
        double strokeThickness = 1.15,
        double opacity = 1.0)
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = StreamGeometry.Parse(pathData),
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = strokeThickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Opacity = opacity
        };
        canvas.Children.Add(path);
    }

    private static Canvas BuildWordmarkFlourish(IBrush twig, IBrush petal, IBrush petalStroke, IBrush leaf, IBrush stamen)
    {
        var c = new Canvas { Width = 30, Height = 22 };
        AddPath(c, "M 7,15.5 C 10.5,19 16.5,18.2 18.5,14.2 C 14.5,13 10.5,13.2 7,15.5 Z", leaf, twig, 0.85);
        AddPath(c, "M 2,17.5 C 8,17.2 11.5,10.5 18,6.5 C 21.5,4.5 24.5,4.8 27,6.2 M 13.5,11.5 C 12.2,7.5 14,4.8 16.5,4", null, twig, 1.25);
        AddPath(c,
            "M 17.2,10.8 C 13.8,12 12.6,8.2 15.2,6.8 C 12.8,5.2 15,2 17.6,3.8 C 18,1 22,1.2 21.6,4.2 C 24.4,2.8 25.8,6.2 23,7.6 C 25.5,9.2 23.4,12.4 20.4,11 C 20,13.8 16.8,13.6 17.2,10.8 Z",
            petal, petalStroke, 0.95);
        AddPath(c, "M 24.5,6.2 C 26.8,4.2 29,5.5 27.8,7.8 C 26.4,9 24.2,8.2 24.5,6.2 Z", petal, stamen, 0.85);
        AddPath(c, "M 18.4,7.2 A 1.2,1.2 0 1 0 20.8,7.2 A 1.2,1.2 0 1 0 18.4,7.2 Z", stamen, null, 0);
        return c;
    }

    private static Canvas BuildInspectorPeekingKitten(
        bool highContrast,
        bool isWarm,
        bool isDark,
        IBrush twig,
        IBrush petal,
        IBrush petalStroke,
        IBrush leaf,
        IBrush stamen,
        IBrush rule)
    {
        var c = new Canvas { Width = 96, Height = 40 };
        AddPath(c, "M 8,33.5 H 27 M 65,33.5 H 88", null, rule, 1.15);
        if (highContrast)
        {
            AddPath(c, "M 28,33.5 H 64", null, rule, 1.15);
            return c;
        }

        IBrush cream = new SolidColorBrush(Color.Parse(isDark ? "#EADBC8" : isWarm ? "#F5E7D4" : "#FFF6E6"));
        IBrush ginger = new SolidColorBrush(Color.Parse(isDark ? "#CFA785" : isWarm ? "#E0BC9A" : "#E9C7A7"));
        IBrush ink = new SolidColorBrush(Color.Parse(isDark ? "#281C22" : isWarm ? "#413037" : "#49383E"));

        AddPath(c, "M 70,31 Q 76,24 84,22 M 75,27 Q 74,21 78,18", null, twig, 1.05);
        AddPath(c, "M 78,24 Q 83,21 86,25 Q 81,27 78,24 Z", leaf, twig, 0.75);
        AddPath(c, "M 77,19 C 74,20 73.5,16.5 76,15.5 C 74,14 76,11.5 78,13 C 78.5,10.5 81.5,10.5 81.5,13 C 83.5,11.8 84.8,14.5 82.8,15.8 C 84.5,17 83,19.8 80.5,18.8 Z", petal, petalStroke, 0.85);

        AddPath(c,
            "M 31,33.2 Q 29.5,24.5 32.5,18.5 L 32.8,9.5 Q 33.2,7.8 35,9.2 L 40.5,14.2 Q 46,12.5 51.5,14.2 L 57,9.2 Q 58.8,7.8 59.2,9.5 L 59.5,18.5 Q 62.5,24.5 61,33.2 Z",
            cream, ink, 1.35);
        AddPath(c, "M 34.4,11.5 L 34.8,17.2 L 39.2,14.8 Z M 57.6,11.5 L 57.2,17.2 L 52.8,14.8 Z", petal, null, 0);
        AddPath(c, "M 42.5,13.6 Q 46,12.8 49.5,13.6 Q 48.2,17.2 46,18.4 Q 46,15.8 44.6,15.2 Q 43.8,17.4 42.2,17.8 Z", ginger, null, 0);
        AddPath(c, "M 38.2,23.2 A 1.7,1.7 0 1 0 41.6,23.2 A 1.7,1.7 0 1 0 38.2,23.2 Z M 50.4,23.2 A 1.7,1.7 0 1 0 53.8,23.2 A 1.7,1.7 0 1 0 50.4,23.2 Z", ink, null, 0);
        AddPath(c, "M 44.7,26.2 Q 46,25 47.3,26.2 Q 46.8,27.6 46,27.8 Q 45.2,27.6 44.7,26.2 Z", stamen, null, 0);
        AddPath(c, "M 46,27.8 Q 44.2,29.6 42.6,28.8 M 46,27.8 Q 47.8,29.6 49.4,28.8 M 32,26.5 L 23.5,25.2 M 32,28.8 L 24,29.6 M 60,26.5 L 68.5,25.2 M 60,28.8 L 68,29.6", null, twig, 0.95);
        AddPath(c, "M 28.5,33.2 C 28.5,29.8 35.5,29.8 35.5,33.2 C 35.5,35.2 28.5,35.2 28.5,33.2 Z M 56.5,33.2 C 56.5,29.8 63.5,29.8 63.5,33.2 C 63.5,35.2 56.5,35.2 56.5,33.2 Z", cream, ink, 1.3);
        return c;
    }

    private static Canvas BuildWelcomeWeepingBough(IBrush twig, IBrush petal, IBrush petalStroke, IBrush leaf, IBrush stamen)
    {
        var c = new Canvas { Width = 136, Height = 50 };
        AddPath(c, "M 18,12 Q 25,5 33,8 Q 27,14 18,12 Z M 58,15 Q 66,8 73,12 Q 66,18 58,15 Z M 97,24 Q 106,18 113,23 Q 105,28 97,24 Z M 43,32 Q 36,38 29,36 Q 35,29 43,32 Z", leaf, twig, 0.85);
        AddPath(c, "M 6,11 C 36,8 68,14 102,25 C 114,29 123,34 130,39 M 48,12 C 42,21 34,29 24,35 M 84,20 C 81,30 74,37 64,42 M 104,26 C 108,19 115,16 122,16", null, twig, 1.3);
        AddPath(c,
            "M 44,17 C 38,19 36,13 40,11 C 36,8 39,3 44,5 C 44,0.5 51,0.5 51,5 C 56,3 59,8 54,11 C 59,13 56,19 50,17 C 50,22 44,22 44,17 Z " +
            "M 80,25 C 75,27 74,22 77,20 C 74,18 76,13 80,15 C 80,11 86,11 86,15 C 90,13 92,18 89,20 C 93,22 90,27 85,25 C 85,29 80,29 80,25 Z " +
            "M 20,37 C 16,38.5 15,34 18,32.5 C 15,31 17,27 20,28.5 C 20,25 25,25 25,28.5 C 28,27 30,31 27,32.5 C 30,34 28,38.5 24,37 C 24,40.5 20,40.5 20,37 Z",
            petal, petalStroke, 1.0);
        AddPath(c, "M 61,42 C 58,40 60,36 64,38 C 66,41 64,44 61,42 Z M 121,16 C 124,13 128,15 126,18 C 124,20 120,19 121,16 Z", petal, stamen, 0.85);
        AddPath(c, "M 45.8,11 A 1.7,1.7 0 1 0 49.2,11 A 1.7,1.7 0 1 0 45.8,11 Z M 81.6,20 A 1.4,1.4 0 1 0 84.4,20 A 1.4,1.4 0 1 0 81.6,20 Z M 21.3,33 A 1.2,1.2 0 1 0 23.7,33 A 1.2,1.2 0 1 0 21.3,33 Z", stamen, null, 0);
        AddPath(c, "M 98,39 Q 103,35 107,38 Q 103,43 98,39 Z M 114,43 Q 119,40 122,43 Q 118,47 114,43 Z", petal, petalStroke, 0.75, 0.75);
        return c;
    }

    private static Canvas BuildMarginClimbingVineLeft(IBrush twig, IBrush petal, IBrush petalStroke, IBrush leaf, IBrush stamen)
    {
        var c = new Canvas { Width = 34, Height = 220 };
        AddPath(c, "M 13,194 Q 5,188 7,180 Q 14,184 13,194 Z M 17,154 Q 26,148 27,139 Q 18,143 17,154 Z M 11,122 Q 3,115 5,106 Q 13,111 11,122 Z M 18,84 Q 27,78 28,69 Q 19,73 18,84 Z M 12,50 Q 4,44 6,35 Q 14,40 12,50 Z", leaf, twig, 0.8);
        AddPath(c, "M 14,214 C 6,180 24,148 13,114 C 4,82 23,50 15,12 M 18,162 C 25,158 28,151 24,147 M 10,94 C 4,89 3,82 7,79 M 16,28 C 22,22 24,16 21,12", null, twig, 1.2);
        AddPath(c,
            "M 15,175 C 11,176 10,172 13,170 C 10,168 12,164 15,166 C 15,162 20,162 20,166 C 23,164 25,168 22,170 C 25,172 23,176 19,175 C 19,179 15,179 15,175 Z " +
            "M 11,110 C 7,111 6,107 9,105 C 6,103 8,99 11,101 C 11,97 16,97 16,101 C 19,99 21,103 18,105 C 21,107 19,111 15,110 C 15,114 11,114 11,110 Z " +
            "M 14,42 C 10,43 9,39 12,37 C 9,35 11,31 14,33 C 14,29 19,29 19,33 C 22,31 24,35 21,37 C 24,39 22,43 18,42 C 18,46 14,46 14,42 Z",
            petal, petalStroke, 0.9);
        AddPath(c, "M 16.3,170.5 A 1.2,1.2 0 1 0 18.7,170.5 A 1.2,1.2 0 1 0 16.3,170.5 Z M 12.3,105.5 A 1.2,1.2 0 1 0 14.7,105.5 A 1.2,1.2 0 1 0 12.3,105.5 Z M 15.3,37.5 A 1.2,1.2 0 1 0 17.7,37.5 A 1.2,1.2 0 1 0 15.3,37.5 Z", stamen, null, 0);
        return c;
    }

    private static Canvas BuildMarginTrailingVineRight(IBrush twig, IBrush petal, IBrush petalStroke, IBrush leaf, IBrush stamen)
    {
        var c = new Canvas { Width = 34, Height = 210 };
        AddPath(c, "M 22,26 Q 30,32 28,41 Q 20,37 22,26 Z M 15,66 Q 6,72 7,81 Q 15,77 15,66 Z M 22,102 Q 30,108 28,117 Q 20,112 22,102 Z M 14,142 Q 6,148 8,157 Q 15,152 14,142 Z", leaf, twig, 0.8);
        AddPath(c, "M 21,8 C 28,42 9,74 20,108 C 29,138 11,166 18,190 M 16,52 C 9,56 7,63 11,67 M 23,124 C 29,129 30,136 26,139", null, twig, 1.2);
        AddPath(c,
            "M 12,52 C 8,53 7,49 10,47 C 7,45 9,41 12,43 C 12,39 17,39 17,43 C 20,41 22,45 19,47 C 22,49 20,53 16,52 C 16,56 12,56 12,52 Z " +
            "M 19,126 C 15,127 14,123 17,121 C 14,119 16,115 19,117 C 19,113 24,113 24,117 C 27,115 29,119 26,121 C 29,123 27,127 23,126 C 23,130 19,130 19,126 Z",
            petal, petalStroke, 0.9);
        AddPath(c, "M 13.3,47.5 A 1.2,1.2 0 1 0 15.7,47.5 A 1.2,1.2 0 1 0 13.3,47.5 Z M 20.3,121.5 A 1.2,1.2 0 1 0 22.7,121.5 A 1.2,1.2 0 1 0 20.3,121.5 Z", stamen, null, 0);
        AddPath(c, "M 16,168 C 13,172 15,177 19,175 C 21,172 19,167 16,168 Z M 18,188 C 15,191 17,196 20,194 C 22,191 20,187 18,188 Z", petal, stamen, 0.8);
        AddPath(c, "M 10,198 Q 14,195 17,199 Q 13,203 10,198 Z M 22,203 Q 26,200 28,204 Q 24,207 22,203 Z", petal, petalStroke, 0.7, 0.72);
        return c;
    }

    private static Canvas BuildFloatingSakuraPetals(IBrush petal, IBrush petalStroke, IBrush vein)
    {
        var c = new Canvas { Width = 148, Height = 44 };
        // 7 distinct curved & heart-notched sakura petals at varied angles and 0.20..0.42 opacities
        AddPath(c, "M 10,16 C 12,9 20,8 23,12 L 20.5,14 L 23.5,15.5 C 20,20 12,20 10,16 Z", petal, petalStroke, 0.75, 0.34);
        AddPath(c, "M 13,15.5 Q 16.5,14.5 19.5,14", null, vein, 0.6, 0.24);
        AddPath(c, "M 36,31 C 39,26 45,26 47,30 L 45,31.2 L 47,33 C 43,36 38,35 36,31 Z", petal, petalStroke, 0.7, 0.24);
        AddPath(c, "M 58,11 C 62,5 70,6 72,11 L 69.5,12.2 L 71.8,14.2 C 67,18 60,16 58,11 Z", petal, petalStroke, 0.75, 0.40);
        AddPath(c, "M 61,11.5 Q 65,11.5 68.5,12", null, vein, 0.6, 0.28);
        AddPath(c, "M 82,27 C 84,22 91,21 94,25 C 91,29 85,31 82,27 Z", petal, petalStroke, 0.7, 0.28);
        AddPath(c, "M 105,13 C 109,8 117,9 119,14 L 116.5,15 L 118.5,17 C 114,20 107,18 105,13 Z", petal, petalStroke, 0.75, 0.38);
        AddPath(c, "M 124,32 C 127,28 133,28 135,31 L 133.2,32.2 L 134.8,33.8 C 131,36 126,35 124,32 Z", petal, petalStroke, 0.7, 0.22);
        AddPath(c, "M 136,15 C 138,12 143,12 144,15 C 142,18 138,18 136,15 Z", petal, petalStroke, 0.65, 0.20);
        return c;
    }

    private static Canvas BuildDialogMotifCanvas(KittexArtVariant art, IBrush twig, IBrush petal, IBrush petalStroke, IBrush leaf, IBrush stamen)
    {
        if (art == KittexArtVariant.CamelliaBranch)
        {
            var c = new Canvas { Width = 58, Height = 30 };
            AddPath(c, "M 8,17 C 19,16 32,16 53,19", null, twig, 1.3);
            AddPath(c, "M 13,17 C 15,9 24,7 28,13 C 23,18 16,19 13,17 Z M 39,18 C 43,24 51,25 54,19 C 49,15 43,15 39,18 Z", leaf, twig, 0.9);
            AddPath(c, "M 17,14 L 25,13 M 42,19 L 50,20", null, twig, 0.7);
            AddPath(c, "M 24,15 C 22,9 28,4 33,6 C 38,4 44,9 42,15 C 44,21 38,26 33,24 C 28,26 22,21 24,15 Z", petal, petalStroke, 1.0);
            AddPath(c, "M 27.5,15 C 26.5,11 30,8.5 33,9.8 C 36,8.5 39.5,11 38.5,15 C 39.5,19 36,21.5 33,20.2 C 30,21.5 26.5,19 27.5,15 Z", petal, stamen, 0.75, 0.9);
            AddPath(c, "M 31.2,15 A 1.8,1.8 0 1 0 34.8,15 A 1.8,1.8 0 1 0 31.2,15 Z", stamen, null, 0);
            return c;
        }

        if (art == KittexArtVariant.TwinSakuraBuds)
        {
            var c = new Canvas { Width = 56, Height = 28 };
            AddPath(c, "M 51,22 C 39,20 28,16 17,11 M 32,17 C 28,11 23,7 16,6", null, twig, 1.25);
            AddPath(c, "M 35,19 Q 41,25 47,23 Q 43,17 35,19 Z", leaf, twig, 0.85);
            AddPath(c, "M 17,11 C 12,8 7,9 6,13 C 9,16 14,15 17,11 Z M 16,6 C 12,3 7,3.5 6,7 C 9,10 13,9 16,6 Z", petal, petalStroke, 0.95);
            AddPath(c, "M 18,12 L 14,10 L 16,14 Z M 17,7 L 13,5 L 15,9 Z", leaf, twig, 0.75);
            AddPath(c, "M 8,12 Q 11,11.5 14,11.5 M 8,6.5 Q 11,6 13.5,6.2", null, stamen, 0.75);
            return c;
        }

        if (art == KittexArtVariant.WildflowerFern)
        {
            var c = new Canvas { Width = 58, Height = 28 };
            AddPath(c, "M 53,23 C 39,19 25,13 8,8 M 36,17 C 37,11 41,7 46,7 M 23,13 C 24,8 28,5 32,5", null, twig, 1.15);
            AddPath(c,
                "M 46,21 Q 43,25 39,24 Q 42,19 46,21 Z M 38,18 Q 35,23 31,22 Q 34,17 38,18 Z " +
                "M 29,15 Q 26,20 22,19 Q 25,14 29,15 Z M 19,12 Q 16,16 12,15 Q 15,10 19,12 Z " +
                "M 16,10 Q 17,5 21,6 Q 19,10 16,10 Z",
                leaf, twig, 0.8);
            AddPath(c, "M 45,7 C 47,4 52,5 52,9 L 49,8.5 L 48,11 C 45,10 44,8.5 45,7 Z M 31,5 C 33,2.5 37.5,3.5 37.5,7 L 35,6.6 L 34,8.8 C 31.5,8 30.5,6.5 31,5 Z", petal, petalStroke, 0.9);
            AddPath(c, "M 50,8.5 L 52.5,10.5 M 36,6.8 L 38,8.5", null, stamen, 0.85);
            return c;
        }

        if (art == KittexArtVariant.StarJasmineVine)
        {
            var c = new Canvas { Width = 58, Height = 28 };
            AddPath(c, "M 54,19 C 44,9 35,25 24,14 C 17,7 10,11 4,16 M 37,17 C 35,10 41,7 43,12 C 44,15 40,18 37,17", null, twig, 1.15);
            AddPath(c, "M 46,15 Q 50,8 55,10 Q 51,16 46,15 Z M 9,13 Q 5,8 3,12 Q 6,16 9,13 Z", leaf, twig, 0.8);
            AddPath(c,
                "M 22,8 L 23.6,12.2 L 28,12.5 L 24.5,15.2 L 25.8,19.4 L 22,16.8 L 18.2,19.4 L 19.5,15.2 L 16,12.5 L 20.4,12.2 Z " +
                "M 12,15 L 13,17.8 L 16,18 L 13.7,19.8 L 14.5,22.6 L 12,20.9 L 9.5,22.6 L 10.3,19.8 L 8,18 L 11,17.8 Z",
                petal, petalStroke, 0.9);
            AddPath(c, "M 20.8,14.2 A 1.2,1.2 0 1 0 23.2,14.2 A 1.2,1.2 0 1 0 20.8,14.2 Z M 11.1,19.1 A 0.9,0.9 0 1 0 12.9,19.1 A 0.9,0.9 0 1 0 11.1,19.1 Z", stamen, null, 0);
            return c;
        }

        // RosehipCluster
        var rc = new Canvas { Width = 56, Height = 28 };
        AddPath(rc, "M 52,7 C 39,10 26,15 10,20 M 34,12 L 28,7 M 25,15 L 20,22 M 18,17 L 12,13", null, twig, 1.2);
        AddPath(rc, "M 40,10 Q 45,4 50,6 Q 46,12 40,10 Z M 33,13 Q 38,19 44,18 Q 40,12 33,13 Z", leaf, twig, 0.85);
        AddPath(rc, "M 23,5.5 C 23,3 28.5,3 28.5,6.5 C 28.5,9.5 23,9.5 23,5.5 Z M 16.5,22 C 16.5,19.2 22,19.2 22,22.5 C 22,25.5 16.5,25.5 16.5,22 Z M 7.5,12 C 7.5,9.4 13,9.4 13,12.5 C 13,15.5 7.5,15.5 7.5,12 Z", petal, stamen, 1.0);
        AddPath(rc, "M 23,5.5 L 21,4.5 M 23,6 L 20.8,6.5 M 16.8,23 L 15,24.5 M 17.5,23.6 L 16.5,25.5 M 7.5,12 L 5.5,11 M 7.5,12.6 L 5.5,13.5", null, twig, 0.85);
        return rc;
    }

    private IBrush ResolveBrush(string key, string fallbackHex)
    {
        if (Application.Current is { } app &&
            app.TryFindResource(key, ActualThemeVariant, out object? res) &&
            res is IBrush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Color.Parse(fallbackHex));
    }

    private sealed class SidebarDividerCatSurface : Control
    {
        private static readonly StreamGeometry TailGeometry = StreamGeometry.Parse(
            "M 43.5,16.5 C 49.5,17.2 53.5,20.8 49.4,22.5 C 45.6,23.8 40.4,22.0 41.2,19.4 C 41.8,18.0 44.5,18.4 46.8,19.6 C 48.2,20.2 48.8,19.2 47.0,18.2");

        private static readonly StreamGeometry TailPatchGeometry = StreamGeometry.Parse(
            "M 47.2,19.8 C 49.5,19.5 51.2,20.8 49.6,22.2 C 47.8,23.1 45.8,22.4 46.0,20.9 Z");

        private static readonly StreamGeometry BodyLoafGeometry = StreamGeometry.Parse(
            "M 16.5,18.5 C 15.8,10.6 23.2,6.0 33.4,6.2 C 42.2,6.4 48.4,11.0 47.8,17.2 C 47.6,18.3 45.8,18.5 43.6,18.5 Z");

        private static readonly StreamGeometry BackGingerPatchGeometry = StreamGeometry.Parse(
            "M 28.0,6.4 Q 36.2,6.0 41.8,9.2 Q 38.6,12.0 33.6,11.6 Q 34.2,9.2 31.6,8.6 Q 29.8,10.4 27.4,9.8 Z");

        private static readonly StreamGeometry HeadGeometry = StreamGeometry.Parse(
            "M 7.6,14.5 Q 6.8,11.5 8.5,9.2 L 8.8,4.2 Q 9.1,3.2 10.3,4.1 L 13.8,7.1 Q 16.8,6.2 19.8,7.1 L 23.3,4.1 Q 24.5,3.2 24.7,4.3 L 24.3,9.4 Q 25.8,11.8 24.6,15.0 Q 23.0,18.2 16.2,18.4 Q 9.2,18.3 7.6,14.5 Z");

        private static readonly StreamGeometry InnerEarsGeometry = StreamGeometry.Parse(
            "M 9.8,5.6 L 10.0,8.9 L 12.8,7.4 Z M 23.6,5.6 L 23.4,8.9 L 20.6,7.4 Z");

        private static readonly StreamGeometry ForeheadPatchGeometry = StreamGeometry.Parse(
            "M 14.3,6.9 Q 16.8,6.4 19.3,6.9 Q 18.4,9.2 16.8,9.9 Q 16.8,8.3 15.9,7.9 Q 15.2,9.3 14.1,9.5 Z");

        private static readonly StreamGeometry FaceSleepDetailsGeometry = StreamGeometry.Parse(
            "M 10.8,12.6 Q 12.4,14.0 14.0,12.6 M 18.2,12.5 Q 19.8,13.9 21.4,12.5");

        private static readonly StreamGeometry WhiskersGeometry = StreamGeometry.Parse(
            "M 16.1,14.3 Q 15.0,15.5 13.9,15.0 M 16.1,14.3 Q 17.2,15.5 18.3,15.0 " +
            "M 8.2,13.4 L 3.8,12.6 M 8.2,14.8 L 4.0,15.3 M 24.0,13.4 L 28.2,12.6 M 24.0,14.8 L 28.0,15.3");

        private static readonly StreamGeometry PawsGeometry = StreamGeometry.Parse(
            "M 9.6,18.2 C 9.6,16.1 14.6,16.1 14.6,18.2 C 14.6,19.4 9.6,19.4 9.6,18.2 Z " +
            "M 18.0,18.2 C 18.0,16.1 23.0,16.1 23.0,18.2 C 23.0,19.4 18.0,19.4 18.0,18.2 Z");

        private static readonly StreamGeometry NearbyPetalsGeometry = StreamGeometry.Parse(
            "M -10.5,15.8 C -9.2,13.4 -5.8,13.6 -5.0,15.8 C -6.8,17.4 -9.4,17.2 -10.5,15.8 Z " +
            "M 53.5,16.2 C 55.0,14.0 58.2,14.2 59.0,16.4 C 57.2,17.8 54.6,17.6 53.5,16.2 Z");

        private static readonly ISolidColorBrush CoatCreamBrush = new SolidColorBrush(Color.Parse("#FFF6E6"));
        private static readonly ISolidColorBrush GingerPatchBrush = new SolidColorBrush(Color.Parse("#E9C7A7"));
        private static readonly ISolidColorBrush BlossomAccentBrush = new SolidColorBrush(Color.Parse("#F1C8CD"));
        private static readonly ISolidColorBrush NoseRoseBrush = new SolidColorBrush(Color.Parse("#83475A"));
        private static readonly IPen InkPen = new Pen(new SolidColorBrush(Color.Parse("#49383E")), 1.35, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        private static readonly IPen WhiskerPen = new Pen(new SolidColorBrush(Color.Parse("#6E575F")), 0.9, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        private static readonly IPen PetalPen = new Pen(new SolidColorBrush(Color.Parse("#CCB6B4")), 0.75, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        private static readonly ISolidColorBrush WarmCoatCreamBrush = new SolidColorBrush(Color.Parse("#F5E7D4"));
        private static readonly ISolidColorBrush WarmGingerPatchBrush = new SolidColorBrush(Color.Parse("#E0BC9A"));
        private static readonly ISolidColorBrush WarmBlossomAccentBrush = new SolidColorBrush(Color.Parse("#E5B7C0"));
        private static readonly ISolidColorBrush WarmNoseRoseBrush = new SolidColorBrush(Color.Parse("#7A3E51"));
        private static readonly IPen WarmInkPen = new Pen(new SolidColorBrush(Color.Parse("#413037")), 1.35, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        private static readonly IPen WarmWhiskerPen = new Pen(new SolidColorBrush(Color.Parse("#5B454D")), 0.9, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        private static readonly IPen WarmPetalPen = new Pen(new SolidColorBrush(Color.Parse("#B8A49E")), 0.75, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        private static readonly ISolidColorBrush DarkCoatCreamBrush = new SolidColorBrush(Color.Parse("#EADBC8"));
        private static readonly ISolidColorBrush DarkGingerPatchBrush = new SolidColorBrush(Color.Parse("#CFA785"));
        private static readonly ISolidColorBrush DarkBlossomAccentBrush = new SolidColorBrush(Color.Parse("#B87284"));
        private static readonly ISolidColorBrush DarkNoseRoseBrush = new SolidColorBrush(Color.Parse("#C47D8D"));
        private static readonly IPen DarkInkPen = new Pen(new SolidColorBrush(Color.Parse("#281C22")), 1.35, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        private static readonly IPen DarkWhiskerPen = new Pen(new SolidColorBrush(Color.Parse("#8E7780")), 0.9, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        private static readonly IPen DarkPetalPen = new Pen(new SolidColorBrush(Color.Parse("#744754")), 0.75, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        private readonly bool _highContrast;
        private readonly bool _isWarm;
        private readonly bool _isDark;
        private readonly IPen _rulePen;

        static SidebarDividerCatSurface()
        {
            AffectsRender<SidebarDividerCatSurface>(BoundsProperty);
        }

        public SidebarDividerCatSurface(bool highContrast, bool isWarm, bool isDark, IBrush ruleBrush)
        {
            _highContrast = highContrast;
            _isWarm = isWarm;
            _isDark = isDark;
            _rulePen = new Pen(ruleBrush, 1.0);
            Height = 24.0;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            ClipToBounds = false;
            IsHitTestVisible = false;
            Focusable = false;
            AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double w = double.IsInfinity(availableSize.Width) ? 232.0 : Math.Max(0.0, availableSize.Width);
            return new Size(w, 24.0);
        }

        public override void Render(DrawingContext context)
        {
            double w = Bounds.Width > 8.0 ? Bounds.Width : 232.0;
            const double lineY = 18.5;

            if (_highContrast || w < 96.0)
            {
                context.DrawLine(_rulePen, new Point(0.0, lineY), new Point(w, lineY));
                return;
            }

            double catOriginX = Math.Clamp(w - 78.0, 20.0, Math.Max(20.0, w - 64.0));
            double gapLeft = Math.Max(0.0, catOriginX + 5.5);
            double gapRight = Math.Min(w, catOriginX + 49.5);

            if (gapLeft > 0.5)
                context.DrawLine(_rulePen, new Point(0.0, lineY), new Point(gapLeft, lineY));
            if (gapRight < w - 0.5)
                context.DrawLine(_rulePen, new Point(gapRight, lineY), new Point(w, lineY));

            ISolidColorBrush coat = _isDark ? DarkCoatCreamBrush : _isWarm ? WarmCoatCreamBrush : CoatCreamBrush;
            ISolidColorBrush ginger = _isDark ? DarkGingerPatchBrush : _isWarm ? WarmGingerPatchBrush : GingerPatchBrush;
            ISolidColorBrush blossom = _isDark ? DarkBlossomAccentBrush : _isWarm ? WarmBlossomAccentBrush : BlossomAccentBrush;
            ISolidColorBrush nose = _isDark ? DarkNoseRoseBrush : _isWarm ? WarmNoseRoseBrush : NoseRoseBrush;
            IPen inkPen = _isDark ? DarkInkPen : _isWarm ? WarmInkPen : InkPen;
            IPen whiskerPen = _isDark ? DarkWhiskerPen : _isWarm ? WarmWhiskerPen : WhiskerPen;
            IPen petalPen = _isDark ? DarkPetalPen : _isWarm ? WarmPetalPen : PetalPen;

            using (context.PushTransform(Matrix.CreateTranslation(catOriginX, 0.0)))
            {
                context.DrawGeometry(blossom, petalPen, NearbyPetalsGeometry);
                context.DrawGeometry(coat, inkPen, TailGeometry);
                context.DrawGeometry(ginger, null, TailPatchGeometry);
                context.DrawGeometry(coat, inkPen, BodyLoafGeometry);
                context.DrawGeometry(ginger, null, BackGingerPatchGeometry);
                context.DrawGeometry(coat, inkPen, HeadGeometry);
                context.DrawGeometry(blossom, null, InnerEarsGeometry);
                context.DrawGeometry(ginger, null, ForeheadPatchGeometry);
                context.DrawEllipse(blossom, null, new Point(10.5, 14.2), 1.6, 1.0);
                context.DrawEllipse(blossom, null, new Point(21.7, 14.2), 1.6, 1.0);
                context.DrawGeometry(null, inkPen, FaceSleepDetailsGeometry);
                context.DrawEllipse(nose, null, new Point(16.1, 13.7), 1.05, 0.8);
                context.DrawGeometry(null, whiskerPen, WhiskersGeometry);
                context.DrawGeometry(coat, inkPen, PawsGeometry);
            }
        }
    }
}
