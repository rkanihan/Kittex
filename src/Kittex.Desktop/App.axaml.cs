using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

namespace Kittex.Desktop;

/// <summary>
/// User-selectable Kittex visual themes (<c>Light</c>, low-glare <c>Warm</c>, and nocturnal <c>Dark</c>).
/// </summary>
public enum KittexVisualMode
{
    Light = 0,
    Warm = 1,
    Dark = 2
}

public partial class App : Application
{
    /// <summary>
    /// Low-glare warm parchment light theme variant inheriting <see cref="ThemeVariant.Light"/> base metrics.
    /// </summary>
    public static readonly ThemeVariant WarmTheme = new("Warm", ThemeVariant.Light);

    /// <summary>
    /// Nocturnal plum-espresso dark theme variant.
    /// </summary>
    public static readonly ThemeVariant DarkTheme = ThemeVariant.Dark;

    /// <summary>
    /// High-contrast accessibility theme variant (<c>m9-a11y</c>, contrast ratio &gt;= 7:1).
    /// </summary>
    public static readonly ThemeVariant HighContrastTheme = new("HighContrast", ThemeVariant.Dark);

    private sealed record PaletteTokenSpec(
        string Key,
        string LightHex,
        string WarmHex,
        string DarkHex,
        string HighContrastHex);

    private static readonly PaletteTokenSpec[] PaletteTokenSpecs =
    [
        new("Paper", "#FFFCF8", "#EDE2DA", "#1C1619", "#000000"),
        new("Sidebar", "#F8EEEA", "#E3D5CC", "#161114", "#0A0A0A"),
        new("Card", "#FFFEFC", "#F3EAE3", "#261E22", "#0D0D0D"),
        new("UserBubble", "#F6ECE8", "#E5D7CE", "#2E2329", "#141414"),
        new("Ink", "#413238", "#38292F", "#F3EAE5", "#FFFFFF"),
        new("InkSoft", "#49383E", "#413037", "#E8DDD8", "#FFFFFF"),
        new("SecondaryInk", "#6E575F", "#5B454D", "#C4B1B8", "#F0F0F0"),
        new("MutedReadableInk", "#735C64", "#644D55", "#B39EA6", "#E6E6E6"),
        new("MutedInk", "#8C737B", "#7A616A", "#947E87", "#D6D6D6"),
        new("OnPrimaryInk", "#FFFCF8", "#F5EDE6", "#1B1418", "#000000"),
        new("AccentRose", "#83475A", "#7A3E51", "#E497A8", "#FFFF00"),
        new("PrimarySurface", "#413238", "#3B2B31", "#E295A6", "#FFFF00"),
        new("PrimaryHover", "#59424A", "#503B43", "#ECA7B7", "#FFF176"),
        new("PrimaryActive", "#31252A", "#2B1F24", "#CE8092", "#FFD600"),
        new("FocusRing", "#83475A", "#7A3E51", "#E497A8", "#FFFF00"),
        new("Blossom", "#F1C8CD", "#E5B7C0", "#472B35", "#2B2500"),
        new("Blush", "#F1E5E1", "#DFD0C7", "#2C2227", "#1F1F1F"),
        new("Rule", "#DFCECC", "#CBBAB4", "#3C2F36", "#FFFFFF"),
        new("RuleStrong", "#CCB6B4", "#B8A49E", "#53414A", "#FFFFFF"),
        new("StatusDot", "#83475A", "#7A3E51", "#E497A8", "#FFFF00"),
        new("CodeSurface", "#F7EFEA", "#E6DBD2", "#161215", "#0F0F0F"),
        new("CodeHeaderSurface", "#F2E6E1", "#DED0C6", "#211A1E", "#1A1A1A"),
        new("StatusSuccessInk", "#235D3A", "#1E5333", "#87DBA6", "#3FF23F"),
        new("StatusSuccessBg", "#ECF6F0", "#DCEBE1", "#16291E", "#061E09"),
        new("StatusSuccessBorder", "#B7DEC6", "#A6CEB6", "#2D593F", "#3FF23F"),
        new("StatusWarningInk", "#7D4910", "#6E3F0B", "#F2C47E", "#FFFF00"),
        new("StatusWarningBg", "#FDF3E6", "#EFE2CE", "#2B2114", "#221D00"),
        new("StatusWarningBorder", "#E8C89E", "#D6B489", "#5C4425", "#FFFF00"),
        new("StatusDangerInk", "#8E2832", "#80212B", "#F598A2", "#FF8080"),
        new("StatusDangerBg", "#FCECEE", "#EED9DC", "#2D171B", "#24060A"),
        new("StatusDangerBorder", "#E6B5BC", "#D6A2AA", "#632F38", "#FF8080"),
        new("DiffAddedBg", "#ECF6F0", "#DCEBE1", "#16291E", "#061E09"),
        new("DiffAddedInk", "#235D3A", "#1E5333", "#87DBA6", "#3FF23F"),
        new("DiffRemovedBg", "#FCECEE", "#EED9DC", "#2D171B", "#24060A"),
        new("DiffRemovedInk", "#8E2832", "#80212B", "#F598A2", "#FF8080")
    ];

    private static readonly Dictionary<string, PaletteTokenSpec> PaletteSpecByKey =
        PaletteTokenSpecs.ToDictionary(static s => s.Key, StringComparer.Ordinal);

    private readonly Dictionary<string, SolidColorBrush> _livePaletteBrushes = new(StringComparer.Ordinal);
    private KittexVisualMode _selectedVisualMode = KittexVisualMode.Light;
    private bool _syncingPalette;

    public KittexVisualMode SelectedVisualMode => _selectedVisualMode;

    public bool IsHighContrastActive =>
        IsHighContrastVariant(ActualThemeVariant) || IsHighContrastVariant(RequestedThemeVariant);

    public static bool IsHighContrastVariant(ThemeVariant? variant) =>
        variant is not null &&
        string.Equals(variant.Key?.ToString(), "HighContrast", StringComparison.OrdinalIgnoreCase);

    public static bool IsWarmVariant(ThemeVariant? variant) =>
        variant is not null &&
        string.Equals(variant.Key?.ToString(), "Warm", StringComparison.OrdinalIgnoreCase);

    public static bool IsDarkVariant(ThemeVariant? variant) =>
        variant is not null &&
        !IsHighContrastVariant(variant) &&
        string.Equals(variant.Key?.ToString(), "Dark", StringComparison.OrdinalIgnoreCase);

    public static ThemeVariant GetThemeVariantForMode(KittexVisualMode mode) => mode switch
    {
        KittexVisualMode.Warm => WarmTheme,
        KittexVisualMode.Dark => DarkTheme,
        _ => ThemeVariant.Light
    };

    public static string SerializeVisualMode(KittexVisualMode mode) => mode switch
    {
        KittexVisualMode.Warm => "warm",
        KittexVisualMode.Dark => "dark",
        _ => "light"
    };

    public static KittexVisualMode ParseVisualMode(string? raw)
    {
        if (string.Equals(raw?.Trim(), "warm", StringComparison.OrdinalIgnoreCase))
            return KittexVisualMode.Warm;
        if (string.Equals(raw?.Trim(), "dark", StringComparison.OrdinalIgnoreCase))
            return KittexVisualMode.Dark;
        return KittexVisualMode.Light;
    }

    public static string GetVisualModeDisplayName(KittexVisualMode mode) => mode switch
    {
        KittexVisualMode.Warm => "Warm",
        KittexVisualMode.Dark => "Dark",
        _ => "Light"
    };

    public static StreamGeometry GetVisualModeIcon(KittexVisualMode mode) => mode switch
    {
        KittexVisualMode.Warm => KittexIcons.WarmGlow,
        KittexVisualMode.Dark => KittexIcons.Moon,
        _ => KittexIcons.Sun
    };

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        SyncDirectPaletteDictionary(ResolveActiveVariantForPalette());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (PlatformSettings is { } platformSettings)
        {
            platformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
        }

        if (DetectSystemHighContrast())
        {
            ApplyHighContrastTheme(true);
        }
        else
        {
            SyncDirectPaletteDictionary(ResolveActiveVariantForPalette());
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Detects whether Windows High Contrast (<c>SPI_GETHIGHCONTRAST</c>) or Avalonia
    /// <see cref="ColorContrastPreference.High"/> is currently enabled.
    /// </summary>
    public static bool DetectSystemHighContrast()
    {
        if (KittexBrandAccents.IsWindowsHighContrastEnabled())
            return true;

        if (Current?.PlatformSettings is { } ps)
        {
            try
            {
                if (ps.GetColorValues().ContrastPreference == ColorContrastPreference.High)
                    return true;
            }
            catch
            {
                // Ignore if platform settings are not available in headless context.
            }
        }

        return false;
    }

    /// <summary>
    /// Applies the user-selected visual mode (<c>Light</c>, <c>Warm</c>, or <c>Dark</c>).
    /// If system/programmatic <c>HighContrast</c> is active, remembers the selection so exiting
    /// <c>HighContrast</c> restores it cleanly.
    /// </summary>
    public void ApplyVisualMode(KittexVisualMode mode)
    {
        _selectedVisualMode = mode;
        if (IsHighContrastActive)
            return;

        ThemeVariant target = GetThemeVariantForMode(mode);
        SyncDirectPaletteDictionary(target);
        RequestedThemeVariant = target;
    }

    /// <summary>
    /// Static helper to switch <see cref="Application.Current"/> across <c>Light</c>, <c>Warm</c>, and <c>Dark</c>.
    /// </summary>
    public static void SetVisualMode(KittexVisualMode mode)
    {
        if (Current is App app)
        {
            app.ApplyVisualMode(mode);
        }
        else if (Current is { } current)
        {
            current.RequestedThemeVariant = GetThemeVariantForMode(mode);
        }
    }

    public static KittexVisualMode GetCurrentVisualMode() =>
        Current is App app
            ? app.SelectedVisualMode
            : (IsWarmVariant(Current?.ActualThemeVariant) ? KittexVisualMode.Warm :
               IsDarkVariant(Current?.ActualThemeVariant) ? KittexVisualMode.Dark :
               KittexVisualMode.Light);

    /// <summary>
    /// Programmatically switches Kittex between the selected visual mode and <c>HighContrast</c>.
    /// </summary>
    public void ApplyHighContrastTheme(bool enabled)
    {
        ThemeVariant target = enabled ? HighContrastTheme : GetThemeVariantForMode(_selectedVisualMode);
        SyncDirectPaletteDictionary(target);
        RequestedThemeVariant = target;
    }

    /// <summary>
    /// Static helper to switch <see cref="Application.Current"/> between the active visual mode and <c>HighContrast</c>.
    /// </summary>
    public static void SetHighContrastTheme(bool enabled)
    {
        if (Current is App app)
        {
            app.ApplyHighContrastTheme(enabled);
        }
        else if (Current is { } current)
        {
            current.RequestedThemeVariant = enabled ? HighContrastTheme : ThemeVariant.Light;
        }
    }

    /// <summary>
    /// Theme-aware brush lookup helper resolving against <see cref="Application.ActualThemeVariant"/>.
    /// For known Kittex palette keys, returns a live mutable <see cref="SolidColorBrush"/> that repaints
    /// imperative controls automatically whenever the visual mode changes.
    /// </summary>
    public static IBrush ResolveBrush(string resourceKey, string fallbackHex = "#413238")
    {
        if (Current is App kittexApp && PaletteSpecByKey.TryGetValue(resourceKey, out PaletteTokenSpec? spec))
        {
            ThemeVariant activeVariant = kittexApp.ResolveActiveVariantForPalette();
            Color targetColor = Color.Parse(SelectHexForVariant(spec, activeVariant));
            if (!kittexApp._livePaletteBrushes.TryGetValue(resourceKey, out SolidColorBrush? liveBrush))
            {
                if (kittexApp.Resources.MergedDictionaries.Count > 0 &&
                    kittexApp.Resources.MergedDictionaries[0] is ResourceDictionary fallbackDict &&
                    fallbackDict.TryGetValue(resourceKey, out object? existingObj) &&
                    existingObj is SolidColorBrush existingSolid)
                {
                    liveBrush = existingSolid;
                }
                else
                {
                    liveBrush = new SolidColorBrush(targetColor);
                }

                kittexApp._livePaletteBrushes[resourceKey] = liveBrush;
            }

            if (liveBrush.Color != targetColor)
            {
                liveBrush.Color = targetColor;
            }

            return liveBrush;
        }

        if (Current is { } app)
        {
            if (app.TryFindResource(resourceKey, app.ActualThemeVariant, out object? found) && found is IBrush themedBrush)
                return themedBrush;

            if (app.Resources.TryGetValue(resourceKey, out object? direct) && direct is IBrush directBrush)
                return directBrush;
        }

        return new SolidColorBrush(Color.Parse(fallbackHex));
    }

    private ThemeVariant ResolveActiveVariantForPalette() =>
        RequestedThemeVariant ?? ActualThemeVariant ?? ThemeVariant.Light;

    private static string SelectHexForVariant(PaletteTokenSpec spec, ThemeVariant? variant)
    {
        if (IsHighContrastVariant(variant))
            return spec.HighContrastHex;
        if (IsWarmVariant(variant))
            return spec.WarmHex;
        if (IsDarkVariant(variant))
            return spec.DarkHex;
        return spec.LightHex;
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        SyncDirectPaletteDictionary(ActualThemeVariant);
    }

    private void OnPlatformColorValuesChanged(object? sender, PlatformColorValues values)
    {
        bool hc = values.ContrastPreference == ColorContrastPreference.High ||
                  KittexBrandAccents.IsWindowsHighContrastEnabled();
        ApplyHighContrastTheme(hc);
    }

    private void SyncDirectPaletteDictionary(ThemeVariant? variant)
    {
        if (_syncingPalette)
            return;

        _syncingPalette = true;
        try
        {
            // MergedDictionaries[0] holds non-themed direct brushes so imperative callers using
            // Application.Current.Resources["Paper"] or MainWindow.Palette(...) stay 100% synchronized
            // and repaint live alongside DynamicResource lookups in MergedDictionaries[1].ThemeDictionaries.
            ResourceDictionary? fallbackDict = Resources.MergedDictionaries.Count > 0
                ? Resources.MergedDictionaries[0] as ResourceDictionary
                : null;

            foreach (PaletteTokenSpec spec in PaletteTokenSpecs)
            {
                Color targetColor = Color.Parse(SelectHexForVariant(spec, variant));
                if (!_livePaletteBrushes.TryGetValue(spec.Key, out SolidColorBrush? brush))
                {
                    if (fallbackDict is not null &&
                        fallbackDict.TryGetValue(spec.Key, out object? existingObj) &&
                        existingObj is SolidColorBrush existingSolid)
                    {
                        brush = existingSolid;
                    }
                    else
                    {
                        brush = new SolidColorBrush(targetColor);
                    }

                    _livePaletteBrushes[spec.Key] = brush;
                }

                if (brush.Color != targetColor)
                {
                    brush.Color = targetColor;
                }

                if (fallbackDict is not null && !ReferenceEquals(fallbackDict[spec.Key], brush))
                {
                    fallbackDict[spec.Key] = brush;
                }
            }
        }
        finally
        {
            _syncingPalette = false;
        }
    }
}
