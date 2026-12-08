using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

namespace Kittex.Installer;

public enum InstallerVisualMode
{
    Light = 0,
    Warm = 1,
    Dark = 2,
    HighContrast = 3
}

public partial class InstallerApp : Application
{
    public static readonly ThemeVariant WarmTheme = new("Warm", ThemeVariant.Light);
    public static readonly ThemeVariant DarkTheme = ThemeVariant.Dark;
    public static readonly ThemeVariant HighContrastTheme = new("HighContrast", ThemeVariant.Dark);

    private const uint SPI_GETHIGHCONTRAST = 0x0042;
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
    private const uint HCF_HIGHCONTRASTON = 0x00000001;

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
        new("StatusDangerBorder", "#E6B5BC", "#D6A2AA", "#632F38", "#FF8080")
    ];

    private readonly Dictionary<string, SolidColorBrush> _livePaletteBrushes = new(StringComparer.Ordinal);
    private InstallerVisualMode _selectedMode = InstallerVisualMode.Light;
    private bool _syncingPalette;

    public InstallerVisualMode SelectedMode => _selectedMode;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        SyncDirectPaletteDictionary(RequestedThemeVariant ?? ActualThemeVariant ?? ThemeVariant.Light);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (PlatformSettings is { } platformSettings)
        {
            platformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
        }

        string? cliTheme = Program.CurrentCliArguments.InitialTheme;
        if (!string.IsNullOrWhiteSpace(cliTheme))
        {
            ApplyVisualMode(ParseVisualMode(cliTheme));
        }
        else if (DetectSystemHighContrast())
        {
            ApplyVisualMode(InstallerVisualMode.HighContrast);
        }
        else
        {
            ApplyVisualMode(InstallerVisualMode.Light);
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new InstallerWindow(Program.CurrentCliArguments);
        }

        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyVisualMode(InstallerVisualMode mode)
    {
        _selectedMode = mode;
        ThemeVariant target = GetThemeVariantForMode(mode);
        SyncDirectPaletteDictionary(target);
        RequestedThemeVariant = target;
    }

    public static ThemeVariant GetThemeVariantForMode(InstallerVisualMode mode) => mode switch
    {
        InstallerVisualMode.Warm => WarmTheme,
        InstallerVisualMode.Dark => DarkTheme,
        InstallerVisualMode.HighContrast => HighContrastTheme,
        _ => ThemeVariant.Light
    };

    public static InstallerVisualMode ParseVisualMode(string? raw)
    {
        if (string.Equals(raw?.Trim(), "warm", StringComparison.OrdinalIgnoreCase))
            return InstallerVisualMode.Warm;
        if (string.Equals(raw?.Trim(), "dark", StringComparison.OrdinalIgnoreCase))
            return InstallerVisualMode.Dark;
        if (string.Equals(raw?.Trim(), "highcontrast", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw?.Trim(), "high-contrast", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw?.Trim(), "hc", StringComparison.OrdinalIgnoreCase))
        {
            return InstallerVisualMode.HighContrast;
        }

        return InstallerVisualMode.Light;
    }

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

    public static bool DetectSystemHighContrast()
    {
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

        if (OperatingSystem.IsWindows() && QueryWindowsHighContrastEnabled())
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
            }
        }

        return false;
    }

    public static bool IsReducedMotionEnabled()
    {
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
            return QueryWindowsReducedMotionEnabled();
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static bool QueryWindowsHighContrastEnabled()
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
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static bool QueryWindowsReducedMotionEnabled()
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
        }

        return false;
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        SyncDirectPaletteDictionary(ActualThemeVariant);
    }

    private void OnPlatformColorValuesChanged(object? sender, PlatformColorValues values)
    {
        if (values.ContrastPreference == ColorContrastPreference.High || DetectSystemHighContrast())
        {
            ApplyVisualMode(InstallerVisualMode.HighContrast);
        }
    }

    private void SyncDirectPaletteDictionary(ThemeVariant? variant)
    {
        if (_syncingPalette)
            return;

        _syncingPalette = true;
        try
        {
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct HIGHCONTRASTW
    {
        public uint cbSize;
        public uint dwFlags;
        public nint lpszDefaultScheme;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoBool(
        uint uiAction,
        uint uiParam,
        ref int pvParam,
        uint fWinIni);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoHighContrast(
        uint uiAction,
        uint uiParam,
        ref HIGHCONTRASTW pvParam,
        uint fWinIni);
}
