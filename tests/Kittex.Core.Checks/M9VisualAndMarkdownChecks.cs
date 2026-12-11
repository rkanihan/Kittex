using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal static class M9VisualAndMarkdownChecks
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly string[] ExpectedArtVariants =
    [
        "WordmarkFlourish",
        "SidebarDividerCat",
        "InspectorPeekingKitten",
        "WelcomeWeepingBough",
        "MarginClimbingVineLeft",
        "MarginTrailingVineRight",
        "FloatingSakuraPetals",
        "CamelliaBranch",
        "TwinSakuraBuds",
        "WildflowerFern",
        "StarJasmineVine",
        "RosehipCluster"
    ];

    public static async Task RunAsync(string? rawFilter = null)
    {
        string repoRoot = FindRepoRoot();
        string artifactsExe = Path.Combine(repoRoot, "artifacts", "win-x64", "Kittex.exe");
        bool artifactsExistedBefore = File.Exists(artifactsExe);
        DateTime? artifactsMtimeBefore = artifactsExistedBefore ? File.GetLastWriteTimeUtc(artifactsExe) : null;
        string? artifactsShaBefore = artifactsExistedBefore ? ComputeFileSha256Hex(artifactsExe) : null;

        string sub = ExtractSubFilter(rawFilter);
        bool sourceOnly = sub is "source" or "core";

        VerifyConcentricPillsAndSegmentedTabs(repoRoot);
        VerifyBotanicalAndFelineArtworkSystem(repoRoot);
        VerifyDiagnosticsAndSmallGridIcons(repoRoot);
        VerifyBundledLoraSerifTypography(repoRoot);
        VerifyNativeMarkdownLinksAndCrossBlockSelection(repoRoot);

        if (!sourceOnly && OperatingSystem.IsWindows())
        {
            string? kittexExe = FindNewestDesktopExecutable(repoRoot);
            if (kittexExe is not null)
            {
                VerifyCompiledDesktopResourceParity(kittexExe, repoRoot);
                await VerifyLiveUiSelfCheckAndHighDpiSnapshotsAsync(kittexExe, repoRoot);
            }
        }

        Require(File.Exists(artifactsExe) == artifactsExistedBefore,
            "artifacts/win-x64/Kittex.exe existence changed during M9VisualAndMarkdownChecks!");
        if (artifactsExistedBefore)
        {
            Require(File.GetLastWriteTimeUtc(artifactsExe) == artifactsMtimeBefore &&
                    ComputeFileSha256Hex(artifactsExe) == artifactsShaBefore,
                "CRITICAL: artifacts/win-x64/Kittex.exe was modified during M9VisualAndMarkdownChecks!");
        }
    }

    // ==================== 1. m9-visual-concentric-pills ====================

    private static void VerifyConcentricPillsAndSegmentedTabs(string repoRoot)
    {
        string desktopDir = Path.Combine(repoRoot, "src", "Kittex.Desktop");
        XDocument appDoc = LoadXmlDocument(Path.Combine(desktopDir, "App.axaml"));
        XDocument mainDoc = LoadXmlDocument(Path.Combine(desktopDir, "MainWindow.axaml"));

        // 1A. Theme tokens across MergedDictionaries[0] fallback + Default + Light + HighContrast
        var mergedContainer = appDoc.Descendants().FirstOrDefault(static e => e.Name.LocalName == "ResourceDictionary.MergedDictionaries")
            ?? throw new InvalidOperationException("App.axaml is missing ResourceDictionary.MergedDictionaries.");
        var mergedDicts = mergedContainer.Elements().Where(static e => e.Name.LocalName == "ResourceDictionary").ToArray();
        Require(mergedDicts.Length >= 2, "App.axaml expected at least 2 merged ResourceDictionaries.");

        XElement fallbackDict = mergedDicts[0];
        var themeDictsContainer = mergedDicts[1].Elements().FirstOrDefault(static e => e.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
            ?? throw new InvalidOperationException("App.axaml is missing ResourceDictionary.ThemeDictionaries.");

        XElement defaultThemeDict = FindKeyedElement(themeDictsContainer, "Default")
            ?? throw new InvalidOperationException("App.axaml ThemeDictionaries missing x:Key='Default'.");
        XElement lightThemeDict = FindKeyedElement(themeDictsContainer, "Light")
            ?? throw new InvalidOperationException("App.axaml ThemeDictionaries missing x:Key='Light'.");
        XElement hcThemeDict = themeDictsContainer.Elements()
            .FirstOrDefault(e => (e.Attribute(XamlNs + "Key")?.Value ?? "").Contains("HighContrastTheme", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("App.axaml ThemeDictionaries missing HighContrastTheme.");

        foreach (var (dictName, dict) in new[] { ("Fallback", fallbackDict), ("Default", defaultThemeDict), ("Light", lightThemeDict) })
        {
            string segBorder = GetResourceValue(dict, "SegmentedActiveBorder");
            string segShadow = GetResourceValue(dict, "ShadowSegmentedPill");
            Require(string.Equals(segBorder, "Transparent", StringComparison.OrdinalIgnoreCase) ||
                    segBorder.StartsWith("#00", StringComparison.OrdinalIgnoreCase),
                $"App.axaml {dictName} dictionary SegmentedActiveBorder expected Transparent, got '{segBorder}'.");
            Require(segShadow == "0 1 3 0 #14413238",
                $"App.axaml {dictName} dictionary ShadowSegmentedPill expected '0 1 3 0 #14413238', got '{segShadow}'.");
        }

        string hcSegBorder = GetResourceValue(hcThemeDict, "SegmentedActiveBorder");
        string hcSegShadow = GetResourceValue(hcThemeDict, "ShadowSegmentedPill");
        Require(string.Equals(hcSegBorder, "#FFFFFF", StringComparison.OrdinalIgnoreCase),
            $"App.axaml HighContrast SegmentedActiveBorder expected '#FFFFFF', got '{hcSegBorder}'.");
        Require(hcSegShadow is "0 0 0 0 #00000000" or "none",
            $"App.axaml HighContrast ShadowSegmentedPill expected zero shadow, got '{hcSegShadow}'.");

        // 1B. Button.segmented & Button.segmented.active capsule styling
        XElement segmentedStyle = FindStyleByExactSelector(appDoc, "Button.segmented")
            ?? throw new InvalidOperationException("App.axaml missing Style Selector='Button.segmented'.");
        Require(GetSetterValue(segmentedStyle, "CornerRadius") == "{DynamicResource RadiusPill}",
            "Button.segmented must set CornerRadius='{DynamicResource RadiusPill}'.");
        Require(GetSetterValue(segmentedStyle, "Padding") == "12,4",
            $"Button.segmented expected Padding='12,4', got '{GetSetterValue(segmentedStyle, "Padding")}'.");
        Require(GetSetterValue(segmentedStyle, "MinHeight") == "26",
            $"Button.segmented expected MinHeight='26', got '{GetSetterValue(segmentedStyle, "MinHeight")}'.");

        bool hasSegmentedPillFocusRing = appDoc.Descendants()
            .Where(static e => e.Name.LocalName == "Style")
            .Any(e =>
            {
                string sel = e.Attribute("Selector")?.Value ?? "";
                return sel.Contains("Button.segmented", StringComparison.Ordinal) &&
                       sel.Contains("PART_FocusRing", StringComparison.Ordinal) &&
                       GetSetterValue(e, "CornerRadius") == "999";
            });
        Require(hasSegmentedPillFocusRing,
            "App.axaml must set CornerRadius='999' on Button.segmented /template/ Border#PART_FocusRing.");

        XElement segmentedActiveStyle = FindStyleByExactSelector(appDoc, "Button.segmented.active")
            ?? throw new InvalidOperationException("App.axaml missing Style Selector='Button.segmented.active'.");
        Require(GetSetterValue(segmentedActiveStyle, "Background") == "{DynamicResource Card}" &&
                GetSetterValue(segmentedActiveStyle, "BorderBrush") == "{DynamicResource SegmentedActiveBorder}" &&
                GetSetterValue(segmentedActiveStyle, "Foreground") == "{DynamicResource Ink}" &&
                GetSetterValue(segmentedActiveStyle, "FontWeight") == "SemiBold",
            "Button.segmented.active must set Card background, SegmentedActiveBorder, Ink foreground, and SemiBold weight.");

        bool hasSegmentedActivePillShadow = appDoc.Descendants()
            .Where(static e => e.Name.LocalName == "Style")
            .Any(e =>
            {
                string sel = e.Attribute("Selector")?.Value ?? "";
                return sel.Contains("Button.segmented.active", StringComparison.Ordinal) &&
                       sel.Contains("PART_Border", StringComparison.Ordinal) &&
                       GetSetterValue(e, "BoxShadow") == "{DynamicResource ShadowSegmentedPill}";
            });
        Require(hasSegmentedActivePillShadow,
            "Button.segmented.active /template/ Border#PART_Border must apply ShadowSegmentedPill.");

        // 1C. Concentric TabControl (10 px outer, 3 px padding) & TabItem (10 - 3 = 7 px inner, hidden PART_SelectedPipe)
        XElement tabControlTheme = FindControlTheme(appDoc, "TabControl")
            ?? throw new InvalidOperationException("App.axaml missing ControlTheme for TabControl.");
        XElement tabStripBorder = FindNamedElement(tabControlTheme, "PART_TabStripBorder")
            ?? throw new InvalidOperationException("TabControl template missing Border#PART_TabStripBorder.");
        int outerTabRadius = ParseUniformIntMetric(tabStripBorder.Attribute("CornerRadius")?.Value, "PART_TabStripBorder.CornerRadius");
        int outerTabPadding = ParseUniformIntMetric(tabStripBorder.Attribute("Padding")?.Value, "PART_TabStripBorder.Padding");
        Require(outerTabRadius == 10 && outerTabPadding == 3,
            $"PART_TabStripBorder expected CornerRadius=10 and Padding=3, got CornerRadius={outerTabRadius}, Padding={outerTabPadding}.");

        XElement tabItemTheme = FindControlTheme(appDoc, "TabItem")
            ?? throw new InvalidOperationException("App.axaml missing ControlTheme for TabItem.");
        int innerTabRadius = ParseUniformIntMetric(GetSetterValue(tabItemTheme, "CornerRadius"), "TabItem.CornerRadius");
        Require(innerTabRadius == 7 && outerTabRadius - outerTabPadding == innerTabRadius,
            $"TabItem expected concentric CornerRadius=7 (10 - 3), got {innerTabRadius}.");

        bool hasSelectedTabShadow = tabItemTheme.Descendants()
            .Where(static e => e.Name.LocalName == "Style")
            .Any(e =>
            {
                string sel = e.Attribute("Selector")?.Value ?? "";
                return sel.Contains(":selected", StringComparison.Ordinal) &&
                       sel.Contains("PART_TabBorder", StringComparison.Ordinal) &&
                       GetSetterValue(e, "BorderBrush") == "{DynamicResource SegmentedActiveBorder}" &&
                       GetSetterValue(e, "BoxShadow") == "{DynamicResource ShadowSegmentedPill}";
            });
        Require(hasSelectedTabShadow,
            "TabItem:selected /template/ Border#PART_TabBorder must use SegmentedActiveBorder and ShadowSegmentedPill.");

        XElement selectedPipe = FindNamedElement(tabItemTheme, "PART_SelectedPipe")
            ?? throw new InvalidOperationException("TabItem template missing Border#PART_SelectedPipe.");
        Require(string.Equals(selectedPipe.Attribute("IsVisible")?.Value, "False", StringComparison.OrdinalIgnoreCase),
            "TabItem template PART_SelectedPipe must default to IsVisible='False'.");
        bool anyPipeShownOnSelect = tabItemTheme.Descendants()
            .Where(static e => e.Name.LocalName == "Style")
            .Any(e =>
            {
                string sel = e.Attribute("Selector")?.Value ?? "";
                return sel.Contains("PART_SelectedPipe", StringComparison.Ordinal) &&
                       string.Equals(GetSetterValue(e, "IsVisible"), "True", StringComparison.OrdinalIgnoreCase);
            });
        Require(!anyPipeShownOnSelect,
            "TabItem:selected must keep PART_SelectedPipe IsVisible='False' so no bottom bar collides with rounded tab borders.");

        // 1D. MainWindow segmented tracks & complete removal of "● " active prefixes on segmented pills
        XElement modeBorder = FindNamedElement(mainDoc, "ModeSwitcherBorder")
            ?? throw new InvalidOperationException("MainWindow.axaml missing ModeSwitcherBorder.");
        Require(modeBorder.Attribute("CornerRadius")?.Value == "{DynamicResource RadiusPill}" &&
                ParseUniformIntMetric(modeBorder.Attribute("Padding")?.Value, "ModeSwitcherBorder.Padding") == 3,
            "ModeSwitcherBorder must have CornerRadius='{DynamicResource RadiusPill}' and Padding='3'.");

        XElement filesBorder = FindNamedElement(mainDoc, "FilesModeSwitcherBorder")
            ?? throw new InvalidOperationException("MainWindow.axaml missing FilesModeSwitcherBorder.");
        Require(filesBorder.Attribute("CornerRadius")?.Value == "{DynamicResource RadiusPill}" &&
                ParseUniformIntMetric(filesBorder.Attribute("Padding")?.Value, "FilesModeSwitcherBorder.Padding") == 3,
            "FilesModeSwitcherBorder must have CornerRadius='{DynamicResource RadiusPill}' and Padding='3'.");

        XElement autoBorder = FindNamedElement(mainDoc, "AutomationInspectSwitcherBorder")
            ?? throw new InvalidOperationException("MainWindow.axaml missing AutomationInspectSwitcherBorder.");
        Require(autoBorder.Attribute("CornerRadius")?.Value == "{DynamicResource RadiusPill}",
            "AutomationInspectSwitcherBorder must have CornerRadius='{DynamicResource RadiusPill}'.");

        (string ButtonName, string ExpectedLabel)[] segmentedButtons =
        [
            ("ChatModeButton", "Chat"),
            ("WorkModeButton", "Work"),
            ("FilesTreeModeButton", "Tree"),
            ("FilesFolderModeButton", "Folder"),
            ("FilesSearchModeButton", "Search"),
            ("FilesLibraryModeButton", "Library"),
            ("AutomationInspectElementsTabButton", "Elements"),
            ("AutomationInspectHistoryTabButton", "History")
        ];

        foreach (var (btnName, expectedLabel) in segmentedButtons)
        {
            XElement btn = FindNamedElement(mainDoc, btnName)
                ?? throw new InvalidOperationException($"MainWindow.axaml missing button '{btnName}'.");
            string classes = btn.Attribute("Classes")?.Value ?? "";
            string content = btn.Attribute("Content")?.Value ?? "";
            Require(classes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("segmented", StringComparer.Ordinal),
                $"Button '{btnName}' must include 'segmented' class, got Classes='{classes}'.");
            Require(content == expectedLabel,
                $"Segmented button '{btnName}' expected clean symmetric Content='{expectedLabel}', got '{content}'.");
        }

        foreach (XElement btn in mainDoc.Descendants().Where(static e => e.Name.LocalName == "Button"))
        {
            string classes = btn.Attribute("Classes")?.Value ?? "";
            if (classes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("segmented", StringComparer.Ordinal))
            {
                string content = btn.Attribute("Content")?.Value ?? "";
                Require(!content.Contains('●'),
                    $"Segmented button '{btn.Attribute(XamlNs + "Name")?.Value}' still contains a '●' prefix: '{content}'.");
            }
        }

        string workCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "MainWindow.Work.cs"), Encoding.UTF8));
        string workPanelsCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "MainWindow.WorkPanels.cs"), Encoding.UTF8));
        string m8Cs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "MainWindow.M8.cs"), Encoding.UTF8));

        foreach (string forbidden in new[] { "\"● Chat\"", "\"● Work\"", "\"● Tree\"", "\"● Folder\"", "\"● Search\"", "\"● Library\"", "\"● Elements\"", "\"● History\"" })
        {
            Require(!workCs.Contains(forbidden, StringComparison.Ordinal) &&
                    !workPanelsCs.Contains(forbidden, StringComparison.Ordinal) &&
                    !m8Cs.Contains(forbidden, StringComparison.Ordinal),
                $"Segmented button code-behind still contains redundant bullet prefix {forbidden}.");
        }
        Require(!workPanelsCs.Contains("$\"● {label}\"", StringComparison.Ordinal),
            "MainWindow.WorkPanels.cs StyleFilesModeButton still prepends '● ' to active segmented labels.");
    }

    // ==================== 2. m9-visual-botanical-variety & m9-visual-vines-petals-cats ====================

    private static void VerifyBotanicalAndFelineArtworkSystem(string repoRoot)
    {
        string desktopDir = Path.Combine(repoRoot, "src", "Kittex.Desktop");
        string accentsCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "KittexBrandAccents.cs"), Encoding.UTF8));
        string chatDialogCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "ChatDialog.cs"), Encoding.UTF8));
        string sleepingKittenCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "SleepingKitten.axaml.cs"), Encoding.UTF8));
        string mainWindowCode =
            StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "MainWindow.axaml.cs"), Encoding.UTF8)) + "\n" +
            StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "MainWindow.Work.cs"), Encoding.UTF8));

        XDocument mainDoc = LoadXmlDocument(Path.Combine(desktopDir, "MainWindow.axaml"));
        XDocument kittenDoc = LoadXmlDocument(Path.Combine(desktopDir, "SleepingKitten.axaml"));

        // 2A. 12 distinct KittexArtVariant motifs + backward-compatible BlossomSprigVariant seams
        Require(accentsCs.Contains("enum KittexArtVariant", StringComparison.Ordinal),
            "KittexBrandAccents.cs must define public enum KittexArtVariant.");
        foreach (string variant in ExpectedArtVariants)
        {
            Require(Regex.IsMatch(accentsCs, $@"\b{Regex.Escape(variant)}\b"),
                $"KittexBrandAccents.cs KittexArtVariant is missing motif '{variant}'.");
        }
        Require(ExpectedArtVariants.Length == 12, "Expected 12 canonical KittexArtVariant motifs.");

        foreach (string preservedMember in new[]
        {
            "enum BlossomSprigVariant",
            "EmptyState",
            "Corner",
            "InlineOrnament",
            "ArtVariantProperty",
            "EffectiveArtVariant",
            "ResolveDialogArtVariant",
            "IsReducedMotionEnabled",
            "ReducedMotionOverride",
            "IsWindowsHighContrastEnabled",
            "ComputeContrastRatio"
        })
        {
            Require(accentsCs.Contains(preservedMember, StringComparison.Ordinal),
                $"KittexBrandAccents.cs is missing required seam/member '{preservedMember}'.");
        }

        // 2B. Strictly non-interactive, zero background timers, and warm SidebarDividerCat palette
        Require(Regex.IsMatch(accentsCs, @"\bIsHitTestVisible\s*=\s*false\b") &&
                Regex.IsMatch(accentsCs, @"\bFocusable\s*=\s*false\b") &&
                accentsCs.Contains("AccessibilityView.Raw", StringComparison.Ordinal),
            "BlossomSprigAccent must enforce IsHitTestVisible=false, Focusable=false, and AccessibilityView.Raw.");
        Require(!accentsCs.Contains("DispatcherTimer", StringComparison.Ordinal),
            "KittexBrandAccents.cs must not run background DispatcherTimer animations (idle CPU < 1% guardrail).");

        foreach (string catColor in new[] { "#FFF6E6", "#E9C7A7", "#F1C8CD", "#49383E" })
        {
            Require(accentsCs.Contains(catColor, StringComparison.OrdinalIgnoreCase),
                $"SidebarDividerCat in KittexBrandAccents.cs is missing warm palette color '{catColor}'.");
        }

        // 2C. SidebarDividerCat in LeftSidebarBorder Grid.Row="7" above WorkspaceToggleButton
        XElement leftSidebar = FindNamedElement(mainDoc, "LeftSidebarBorder")
            ?? throw new InvalidOperationException("MainWindow.axaml missing LeftSidebarBorder.");
        XElement sidebarCat = leftSidebar.Descendants()
            .FirstOrDefault(static e => e.Name.LocalName == "BlossomSprigAccent" &&
                                        e.Attribute("ArtVariant")?.Value == "SidebarDividerCat")
            ?? throw new InvalidOperationException("LeftSidebarBorder is missing BlossomSprigAccent ArtVariant='SidebarDividerCat'.");
        Require(HasGridRowInSubtree(sidebarCat, leftSidebar, "7"),
            "SidebarDividerCat must be placed at Grid.Row='7' in LeftSidebarBorder above Workspace inspector.");

        // 2D. Auto-collapsing margin vines + empty-state peeking kitten & floating sakura petals
        XElement leftVine = FindNamedElement(mainDoc, "CenterLeftMarginVine")
            ?? throw new InvalidOperationException("MainWindow.axaml missing CenterLeftMarginVine.");
        XElement rightVine = FindNamedElement(mainDoc, "CenterRightMarginVine")
            ?? throw new InvalidOperationException("MainWindow.axaml missing CenterRightMarginVine.");
        Require(leftVine.Attribute("ArtVariant")?.Value == "MarginClimbingVineLeft" &&
                rightVine.Attribute("ArtVariant")?.Value == "MarginTrailingVineRight",
            "CenterLeftMarginVine / CenterRightMarginVine must wire MarginClimbingVineLeft and MarginTrailingVineRight.");

        Require(mainWindowCode.Contains("SyncMarginVinesVisibility", StringComparison.Ordinal) &&
                mainWindowCode.Contains("IsHighContrastVariant", StringComparison.Ordinal) &&
                mainWindowCode.Contains("960", StringComparison.Ordinal) &&
                mainWindowCode.Contains("820", StringComparison.Ordinal),
            "MainWindow must implement SyncMarginVinesVisibility honoring HighContrast, window >= 960, and center column >= 820.");

        string mainWindowPanelsCode = mainWindowCode + "\n" +
            StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "MainWindow.WorkPanels.cs"), Encoding.UTF8));
        var mainArtVariantsUsed = mainDoc.Descendants()
            .Where(static e => e.Name.LocalName == "BlossomSprigAccent")
            .Select(static e => e.Attribute("ArtVariant")?.Value ?? e.Attribute("Variant")?.Value ?? "")
            .Where(static v => !string.IsNullOrWhiteSpace(v))
            .ToHashSet(StringComparer.Ordinal);
        Require((mainArtVariantsUsed.Contains("InspectorPeekingKitten") ||
                 mainWindowPanelsCode.Contains("KittexArtVariant.InspectorPeekingKitten", StringComparison.Ordinal)) &&
                (mainArtVariantsUsed.Contains("FloatingSakuraPetals") ||
                 mainWindowPanelsCode.Contains("KittexArtVariant.FloatingSakuraPetals", StringComparison.Ordinal)),
            "MainWindow empty states/whitespace must wire InspectorPeekingKitten and FloatingSakuraPetals.");

        // 2E. SleepingKitten ambient petals & ChatDialog deterministic HeaderArtVariant
        bool hasAmbientPetalInKitten = kittenDoc.Descendants()
            .Any(static e => (e.Attribute("Classes")?.Value ?? "").Contains("ambient-petal", StringComparison.Ordinal));
        Require(hasAmbientPetalInKitten,
            "SleepingKitten.axaml must include subtle static ambient-petal sakura accents.");
        Require(sleepingKittenCs.Contains("IsReducedMotionEnabled", StringComparison.Ordinal),
            "SleepingKitten.axaml.cs must honor KittexBrandAccents.IsReducedMotionEnabled().");

        Require(chatDialogCs.Contains("HeaderArtVariant", StringComparison.Ordinal) &&
                chatDialogCs.Contains("ResolveDialogArtVariant", StringComparison.Ordinal),
            "ChatDialog.cs must expose HeaderArtVariant and map dialog titles via KittexBrandAccents.ResolveDialogArtVariant.");
    }

    // ==================== 3. m9-visual-diagnostics-icons ====================

    private static void VerifyDiagnosticsAndSmallGridIcons(string repoRoot)
    {
        string desktopDir = Path.Combine(repoRoot, "src", "Kittex.Desktop");
        string iconsCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "KittexIcons.cs"), Encoding.UTF8));
        XDocument mainDoc = LoadXmlDocument(Path.Combine(desktopDir, "MainWindow.axaml"));

        Require(iconsCs.Contains("public static StreamGeometry Diagnostics", StringComparison.Ordinal) &&
                iconsCs.Contains("public static StreamGeometry Stethoscope", StringComparison.Ordinal),
            "KittexIcons.cs must expose both public static StreamGeometry Diagnostics and Stethoscope.");
        Require(iconsCs.Contains("nameof(Diagnostics)", StringComparison.Ordinal) &&
                iconsCs.Contains("nameof(Stethoscope)", StringComparison.Ordinal),
            "KittexIcons.Catalog must register both nameof(Diagnostics) and nameof(Stethoscope).");

        foreach (string buttonName in new[] { "DiagnosticButton", "ExportDiagnosticsMenuButton" })
        {
            XElement btn = FindNamedElement(mainDoc, buttonName)
                ?? throw new InvalidOperationException($"MainWindow.axaml missing '{buttonName}'.");
            string iconAttr = btn.Attributes().FirstOrDefault(static a => a.Name.LocalName == "KittexIcons.Icon")?.Value ?? "";
            Require(iconAttr.Contains("KittexIcons.Diagnostics", StringComparison.Ordinal),
                $"MainWindow.axaml '{buttonName}' must bind local:KittexIcons.Icon to KittexIcons.Diagnostics, got '{iconAttr}'.");
        }
    }

    // ==================== 4. m9-visual-serif-typography ====================

    private static void VerifyBundledLoraSerifTypography(string repoRoot)
    {
        string desktopDir = Path.Combine(repoRoot, "src", "Kittex.Desktop");
        string assetsDir = Path.Combine(desktopDir, "Assets");

        // 4A. Binary OpenType SFNT & OS/2 weight verification on Lora static TTF files
        (string FileName, int ExpectedWeight)[] expectedLoraFonts =
        [
            ("Lora-Regular.ttf", 400),
            ("Lora-Medium.ttf", 500),
            ("Lora-SemiBold.ttf", 600)
        ];

        foreach (var (fileName, expectedWeight) in expectedLoraFonts)
        {
            string fullPath = Path.Combine(assetsDir, fileName);
            Require(File.Exists(fullPath), $"Missing font file '{fullPath}'.");
            var (weightClass, containsLoraName) = InspectOpenTypeFontFile(fullPath);
            Require(weightClass == expectedWeight,
                $"Font '{fileName}' OS/2 usWeightClass expected {expectedWeight}, got {weightClass}.");
            Require(containsLoraName,
                $"Font '{fileName}' OpenType 'name' table did not contain family name 'Lora'.");
        }

        Require(File.Exists(Path.Combine(assetsDir, "InstrumentSerif-Regular.ttf")) &&
                File.Exists(Path.Combine(assetsDir, "Kittex.ico")),
            "InstrumentSerif-Regular.ttf and Kittex.ico must remain intact in src/Kittex.Desktop/Assets.");

        // 4B. <AvaloniaResource> & OFL.txt packaging + OpenType NameID 0 attribution
        XDocument csprojDoc = LoadXmlDocument(Path.Combine(desktopDir, "Kittex.Desktop.csproj"));
        string avaloniaResourcesJoined = string.Join(";",
            csprojDoc.Descendants()
                .Where(static e => e.Name.LocalName == "AvaloniaResource")
                .Select(static e => e.Attribute("Include")?.Value ?? ""));
        foreach (string requiredAsset in new[]
        {
            "Assets/Lora-Regular.ttf",
            "Assets/Lora-Medium.ttf",
            "Assets/Lora-SemiBold.ttf",
            "Assets/InstrumentSerif-Regular.ttf",
            "Assets/Kittex.ico"
        })
        {
            Require(avaloniaResourcesJoined.Contains(requiredAsset, StringComparison.Ordinal),
                $"Kittex.Desktop.csproj <AvaloniaResource> must include '{requiredAsset}'.");
        }

        bool preservesOflCopy = csprojDoc.Descendants()
            .Where(static e => e.Name.LocalName == "None")
            .Any(static e =>
                (e.Attribute("Update")?.Value == "Assets/OFL.txt" || e.Attribute("Include")?.Value == "Assets/OFL.txt") &&
                e.Attribute("CopyToOutputDirectory")?.Value == "PreserveNewest" &&
                e.Attribute("CopyToPublishDirectory")?.Value == "PreserveNewest");
        Require(preservesOflCopy,
            "Kittex.Desktop.csproj must keep Assets/OFL.txt CopyToOutputDirectory/CopyToPublishDirectory='PreserveNewest'.");

        string oflText = File.ReadAllText(Path.Combine(assetsDir, "OFL.txt"), Encoding.UTF8);
        Require(oflText.Contains("The Lora Project Authors", StringComparison.Ordinal) &&
                oflText.Contains("Reserved Font Name \"Lora\"", StringComparison.Ordinal) &&
                oflText.Contains("The Instrument Serif Project Authors", StringComparison.Ordinal) &&
                oflText.Contains("SIL OPEN FONT LICENSE Version 1.1", StringComparison.Ordinal),
            "Assets/OFL.txt must contain both Lora (with Reserved Font Name \"Lora\") and Instrument Serif notices above the full SIL OFL 1.1 text.");

        // 4C. App.axaml, MainWindow.axaml & ChatDialog.cs calibrated optical sizes
        XDocument appDoc = LoadXmlDocument(Path.Combine(desktopDir, "App.axaml"));
        XElement fallbackDict = appDoc.Descendants()
            .First(static e => e.Name.LocalName == "ResourceDictionary.MergedDictionaries")
            .Elements()
            .First(static e => e.Name.LocalName == "ResourceDictionary");

        string wordmarkToken = GetResourceValue(fallbackDict, "Wordmark");
        string displayFontToken = GetResourceValue(fallbackDict, "DisplayFont");
        string proseLineHeightToken = GetResourceValue(fallbackDict, "ProseLineHeight");

        Require(wordmarkToken.StartsWith("avares://Kittex/Assets#Lora", StringComparison.Ordinal) &&
                !wordmarkToken.Contains("Instrument Serif", StringComparison.Ordinal),
            $"App.axaml Wordmark token must target bundled Lora, got '{wordmarkToken}'.");
        Require(displayFontToken.StartsWith("avares://Kittex/Assets#Lora", StringComparison.Ordinal) &&
                !displayFontToken.Contains("Instrument Serif", StringComparison.Ordinal),
            $"App.axaml DisplayFont token must target bundled Lora, got '{displayFontToken}'.");
        Require(double.TryParse(proseLineHeightToken, NumberStyles.Float, CultureInfo.InvariantCulture, out double proseLh) &&
                Math.Abs(proseLh - 24.0) < 0.01,
            $"App.axaml ProseLineHeight expected 24, got '{proseLineHeightToken}'.");

        XDocument mainDoc = LoadXmlDocument(Path.Combine(desktopDir, "MainWindow.axaml"));
        XElement leftSidebar = FindNamedElement(mainDoc, "LeftSidebarBorder")!;
        XElement wordmarkBlock = leftSidebar.Descendants()
            .FirstOrDefault(static e => e.Name.LocalName == "TextBlock" && e.Attribute("Text")?.Value == "Kittex")
            ?? throw new InvalidOperationException("LeftSidebarBorder missing 'Kittex' wordmark TextBlock.");
        Require(wordmarkBlock.Attribute("FontFamily")?.Value == "{DynamicResource Wordmark}" &&
                wordmarkBlock.Attribute("FontSize")?.Value == "30" &&
                wordmarkBlock.Attribute("FontWeight")?.Value == "SemiBold" &&
                wordmarkBlock.Attribute("LineHeight")?.Value == "36",
            "MainWindow 'Kittex' sidebar wordmark must use Wordmark, FontSize='30', FontWeight='SemiBold', LineHeight='36'.");

        XElement threadHeading = FindNamedElement(mainDoc, "ThreadHeading")
            ?? throw new InvalidOperationException("MainWindow.axaml missing ThreadHeading.");
        Require(threadHeading.Attribute("FontFamily")?.Value == "{DynamicResource DisplayFont}" &&
                threadHeading.Attribute("FontSize")?.Value == "18.5" &&
                threadHeading.Attribute("FontWeight")?.Value == "Medium" &&
                threadHeading.Attribute("LineHeight")?.Value == "25",
            "MainWindow ThreadHeading must use DisplayFont, FontSize='18.5', FontWeight='Medium', LineHeight='25'.");

        XElement welcomeRoot = FindNamedElement(mainDoc, "Welcome")
            ?? throw new InvalidOperationException("MainWindow.axaml missing Welcome ScrollViewer.");
        XElement welcomeHeading = welcomeRoot.Descendants()
            .FirstOrDefault(static e => e.Name.LocalName == "TextBlock" && e.Attribute("Text")?.Value == "Start a conversation")
            ?? throw new InvalidOperationException("Welcome heading must preserve exact Text='Start a conversation'.");
        Require(welcomeHeading.Attribute("FontFamily")?.Value == "{DynamicResource DisplayFont}" &&
                welcomeHeading.Attribute("FontSize")?.Value == "32" &&
                welcomeHeading.Attribute("FontWeight")?.Value == "Medium" &&
                welcomeHeading.Attribute("LineHeight")?.Value == "40",
            "Welcome 'Start a conversation' heading must use DisplayFont, FontSize='32', FontWeight='Medium', LineHeight='40'.");

        string chatDialogCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "ChatDialog.cs"), Encoding.UTF8));
        Require(chatDialogCs.Contains("DisplayFont", StringComparison.Ordinal) &&
                chatDialogCs.Contains("avares://Kittex/Assets#Lora", StringComparison.Ordinal) &&
                chatDialogCs.Contains("FontSize = 21", StringComparison.Ordinal) &&
                chatDialogCs.Contains("FontWeight.Medium", StringComparison.Ordinal) &&
                chatDialogCs.Contains("LineHeight = 27", StringComparison.Ordinal),
            "ChatDialog.cs modal title must use DisplayFont/Lora with FontSize=21, FontWeight.Medium, LineHeight=27.");
    }

    // ==================== 5. m9-visual-markdown-selection ====================

    private static void VerifyNativeMarkdownLinksAndCrossBlockSelection(string repoRoot)
    {
        string desktopDir = Path.Combine(repoRoot, "src", "Kittex.Desktop");
        string mdCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "MarkdownMessagePresenter.cs"), Encoding.UTF8));
        string cardCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "MessageCard.cs"), Encoding.UTF8));
        string workStreamCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "MainWindow.WorkStream.cs"), Encoding.UTF8));

        // 5A. Zero InlineUIContainer in MarkdownMessagePresenter (eliminates baseline jumps & U+FFFC)
        Require(!mdCs.Contains("InlineUIContainer", StringComparison.Ordinal),
            "MarkdownMessagePresenter.cs must contain zero InlineUIContainer usages.");

        // 5B. Preserved & newly required link + cross-block selection seams
        foreach (string requiredToken in new[]
        {
            "record RenderedMarkdownLink",
            "GetRenderedLinks",
            "ActivateRenderedLinkAsync",
            "TryValidateExternalHttpUri",
            "ExternalLinkHandler",
            "AllowDefaultBrowserNavigation",
            "LastActivatedExternalUri",
            "ResetForRecycle",
            "RoutingStrategies.Tunnel",
            "HitTestPoint",
            "IsInside",
            "SelectAllText",
            "GetSelectedText",
            "CopySelectionAsync",
            "SimulatePointerGestureForSelfCheckAsync",
            "avares://Kittex/Assets#Lora"
        })
        {
            Require(mdCs.Contains(requiredToken, StringComparison.Ordinal),
                $"MarkdownMessagePresenter.cs is missing required native link/selection contract '{requiredToken}'.");
        }

        Require(Regex.IsMatch(mdCs, @"\bSelectionForegroundBrush\s*=\s*null\b") &&
                Regex.IsMatch(mdCs, @"\bFocusable\s*=\s*false\b") &&
                Regex.IsMatch(mdCs, @"\bIsTabStop\s*=\s*false\b") &&
                Regex.IsMatch(mdCs, @"\bClipToBounds\s*=\s*false\b"),
            "MarkdownMessagePresenter.cs must set SelectionForegroundBrush=null, Focusable=false, IsTabStop=false, and ClipToBounds=false on child SelectableTextBlocks.");

        Require(!mdCs.Contains("Instrument Serif", StringComparison.Ordinal) &&
                !mdCs.Contains("21.7", StringComparison.Ordinal),
            "MarkdownMessagePresenter.cs must update fallback display font to Lora and prose line height from 21.7 to 24.");

        // 5C. Gate 2 Shard 1 edge-case regressions in MarkdownMessagePresenter.cs & UiSelfCheckRunner.cs
        // (1) HtmlBlock literal text must use InkSoft (>= 4.5:1 AA over Blossom selection), never SecondaryInk (#6E575F == 4.35:1 < 4.5:1)
        string htmlBlockSlice = ExtractSwitchCaseSlice(mdCs, "case HtmlBlock");
        Require(htmlBlockSlice.Contains("InkSoft", StringComparison.Ordinal) &&
                !htmlBlockSlice.Contains("SecondaryInk", StringComparison.Ordinal) &&
                !htmlBlockSlice.Contains("#6E575F", StringComparison.OrdinalIgnoreCase),
            "MarkdownMessagePresenter.cs HtmlBlock must use InkSoft (never SecondaryInk #6E575F, which drops below 4.5:1 over Blossom selection).");

        // (2) HitTestLinkAtPoint must use CharacterHit.FirstCharacterIndex (never hit.IsTrailing ? ... : hit.TextPosition) and bound X with Bounds.Width
        string hitTestLinkBody = ExtractMethodBody(mdCs, "HitTestLinkAtPoint");
        Require(hitTestLinkBody.Contains("FirstCharacterIndex", StringComparison.Ordinal) &&
                !hitTestLinkBody.Contains("IsTrailing", StringComparison.Ordinal) &&
                !hitTestLinkBody.Contains("TextPosition", StringComparison.Ordinal) &&
                hitTestLinkBody.Contains("Bounds.Width", StringComparison.Ordinal),
            "HitTestLinkAtPoint must resolve glyph hits via CharacterHit.FirstCharacterIndex (without IsTrailing/TextPosition mid-line drift) and bound X against Bounds.Width for aligned table cells.");

        if (TryExtractMethodBody(mdCs, "ResolveCharIndexInBlock", out string resolveCharBody))
        {
            Require(resolveCharBody.Contains("Bounds.Width", StringComparison.Ordinal) &&
                    resolveCharBody.Contains("FirstCharacterIndex", StringComparison.Ordinal) &&
                    resolveCharBody.Contains("TrailingLength", StringComparison.Ordinal),
                "ResolveCharIndexInBlock must bound X against Bounds.Width (supporting right/center-aligned table cells) and compute caret from FirstCharacterIndex + TrailingLength.");
        }

        // (3) SelectWordOrLineAt surrogate-pair safety & multi-click < 4.0 px jitter protection
        string selectWordBody = ExtractMethodBody(mdCs, "SelectWordOrLineAt");
        bool guardsSurrogatePairs =
            (selectWordBody.Contains("IsLowSurrogate", StringComparison.Ordinal) &&
             selectWordBody.Contains("IsHighSurrogate", StringComparison.Ordinal)) ||
            selectWordBody.Contains("IsSurrogatePair", StringComparison.Ordinal) ||
            selectWordBody.Contains("Rune", StringComparison.Ordinal);
        Require(guardsSurrogatePairs,
            "SelectWordOrLineAt must guard UTF-16 surrogate pairs so double-clicking astral symbols/emoji never splits a surrogate pair.");

        if (TryExtractMethodBody(mdCs, "OnPresenterTunnelPointerMoved", out string pointerMovedBody))
        {
            Require(pointerMovedBody.Contains("_multiClickInitialRange", StringComparison.Ordinal) &&
                    Regex.IsMatch(pointerMovedBody, @"_maxDragDistance\s*<\s*4\.0"),
                "OnPresenterTunnelPointerMoved must guard multi-click word/line selections against < 4.0 px pointer jitter before release.");
        }

        // (4) Recycling identical Markdown (ResetForRecycle -> SetMarkdown(sameText)) & theme-variant rebuild
        string resetRecycleBody = ExtractMethodBody(mdCs, "ResetForRecycle");
        string renderImmediateBody = ExtractMethodBody(mdCs, "RenderBlocksImmediate");
        bool rebuildsAfterIdenticalRecycle =
            resetRecycleBody.Contains("_renderedMarkdown", StringComparison.Ordinal) ||
            renderImmediateBody.Contains("RebuildSelectableSegmentsRegistry", StringComparison.Ordinal) ||
            renderImmediateBody.Contains("_selectableSegments.Count", StringComparison.Ordinal) ||
            renderImmediateBody.Contains("_renderedThemeVariant", StringComparison.Ordinal);
        Require(rebuildsAfterIdenticalRecycle,
            "MarkdownMessagePresenter must rebuild _selectableSegments and _renderedLinks when rebinding identical Markdown after ResetForRecycle().");

        // (5) UiSelfCheckRunner.cs live coverage of Work-mode cross-block selection, ResetForRecycle identical rebind, and right-aligned (---:) table cells
        string uiSelfCheckCs = StripCSharpComments(File.ReadAllText(Path.Combine(desktopDir, "UiSelfCheckRunner.cs"), Encoding.UTF8));
        Require(uiSelfCheckCs.Contains("WorkSurfaceMode.Work", StringComparison.Ordinal) &&
                uiSelfCheckCs.Contains("ResetForRecycle", StringComparison.Ordinal) &&
                uiSelfCheckCs.Contains("---:", StringComparison.Ordinal),
            "UiSelfCheckRunner.cs must verify WorkSurfaceMode.Work cross-block selection, ResetForRecycle identical-text rebind, and right-aligned ('---:') Markdown table hit-testing/selection.");

        // 5D. Descender-safe metrics in MessageCard.cs & WorkStream standalone cards
        Require(!cardCs.Contains("21.7", StringComparison.Ordinal) &&
                cardCs.Contains("24", StringComparison.Ordinal) &&
                cardCs.Contains("ClipToBounds = false", StringComparison.Ordinal),
            "MessageCard.cs user body SelectableTextBlock must use descender-safe LineHeight=24 and ClipToBounds=false.");

        Require(!workStreamCs.Contains("21.7", StringComparison.Ordinal) &&
                workStreamCs.Contains("24", StringComparison.Ordinal) &&
                workStreamCs.Contains("MarkdownMessagePresenter", StringComparison.Ordinal),
            "MainWindow.WorkStream.cs standalone cards must use LineHeight=24 and MarkdownMessagePresenter.");
    }

    // ==================== 6. Compiled Resource Parity & Live --ui-self-check + High-DPI Snapshot Audit ====================

    private static void VerifyCompiledDesktopResourceParity(string kittexExe, string repoRoot)
    {
        string exeDir = Path.GetDirectoryName(kittexExe)!;
        string kittexDll = Path.Combine(exeDir, "Kittex.dll");
        if (File.Exists(kittexDll))
        {
            byte[] dllBytes = ReadAllBytesShared(kittexDll);
            string dllLatin1 = Encoding.Latin1.GetString(dllBytes);
            foreach (string embeddedFont in new[]
            {
                "Lora-Regular.ttf",
                "Lora-Medium.ttf",
                "Lora-SemiBold.ttf",
                "InstrumentSerif-Regular.ttf"
            })
            {
                Require(dllLatin1.Contains(embeddedFont, StringComparison.Ordinal),
                    $"Compiled '{kittexDll}' does not embed AvaloniaResource '{embeddedFont}' — rebuild Kittex.Desktop!");
            }
        }

        string repoOfl = Path.Combine(repoRoot, "src", "Kittex.Desktop", "Assets", "OFL.txt");
        string bundledOfl = Path.Combine(exeDir, "Assets", "OFL.txt");
        Require(File.Exists(bundledOfl), $"Bundled '{bundledOfl}' was not copied alongside '{kittexExe}'.");
        Require(ComputeFileSha256Hex(bundledOfl) == ComputeFileSha256Hex(repoOfl),
            $"Bundled '{bundledOfl}' SHA-256 does not match '{repoOfl}'.");
    }

    private static async Task VerifyLiveUiSelfCheckAndHighDpiSnapshotsAsync(string kittexExe, string repoRoot)
    {
        string scratchParent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kittex-M9VisualChecks-Tmp");
        string runRoot = Path.Combine(scratchParent, "run-" + Guid.NewGuid().ToString("N"));
        string selfScratch = Path.Combine(runRoot, "selfcheck-scratch");
        string snapshotDir = Path.Combine(runRoot, "snapshots");
        Directory.CreateDirectory(selfScratch);
        Directory.CreateDirectory(snapshotDir);

        try
        {
            var psi = new ProcessStartInfo(kittexExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = repoRoot,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            DesktopAndChecklistChecks.ConfigureDotnetEnvironment(psi, repoRoot);
            psi.ArgumentList.Add("--ui-self-check");
            psi.ArgumentList.Add("--scratch-dir");
            psi.ArgumentList.Add(selfScratch);
            psi.ArgumentList.Add("--ui-snapshot-dir");
            psi.ArgumentList.Add(snapshotDir);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{kittexExe}'.");
            proc.StandardInput.Close();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(240));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                throw new TimeoutException($"'{kittexExe} --ui-self-check --ui-snapshot-dir' timed out after 240s.");
            }

            string stdout = (await stdoutTask).Trim();
            string stderr = (await stderrTask).Trim();
            Require(proc.ExitCode == 0,
                $"Kittex.exe --ui-self-check --ui-snapshot-dir failed (exit={proc.ExitCode}): stdout='{stdout}', stderr='{stderr}'.");

            using (var doc = JsonDocument.Parse(stdout))
            {
                Require(doc.RootElement.GetProperty("ok").GetBoolean(),
                    $"--ui-self-check reported ok=false: {stdout}");
                int checksPassed = doc.RootElement.GetProperty("checksPassed").GetInt32();
                Require(checksPassed >= 53,
                    $"Expected --ui-self-check checksPassed >= 53, got {checksPassed}: {stdout}");
            }

            string[] pngFiles = Directory.GetFiles(snapshotDir, "*.png", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Require(pngFiles.Length >= 10,
                $"Expected >= 10 rendered M9 visual audit PNG snapshots in '{snapshotDir}', found {pngFiles.Length}.");

            foreach (string pngPath in pngFiles)
            {
                var (width, height, byteLen) = InspectPngFile(pngPath);
                Require(width >= 360 && height >= 200 && byteLen > 4096,
                    $"Snapshot '{Path.GetFileName(pngPath)}' had invalid dimensions ({width}x{height}) or suspiciously small payload ({byteLen} bytes).");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(runRoot))
                    Directory.Delete(runRoot, recursive: true);
                if (Directory.Exists(scratchParent) && !Directory.EnumerateFileSystemEntries(scratchParent).Any())
                    Directory.Delete(scratchParent, recursive: false);
            }
            catch
            {
            }
        }
    }

    // ==================== Binary, XML & C# Comment-Stripping Helpers ====================

    private static (int WeightClass, bool ContainsLoraName) InspectOpenTypeFontFile(string fontPath)
    {
        byte[] data = ReadAllBytesShared(fontPath);
        Require(data.Length >= 64, $"Font file '{fontPath}' is too short ({data.Length} bytes).");

        uint sfntVersion = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0, 4));
        Require(sfntVersion is 0x00010000u or 0x4F54544Fu,
            $"Font file '{fontPath}' has invalid SFNT header 0x{sfntVersion:X8}.");

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4, 2));
        Require(numTables >= 8 && 12 + (numTables * 16) <= data.Length,
            $"Font file '{fontPath}' has invalid table count {numTables}.");

        int weightClass = -1;
        bool hasLoraName = false;

        for (int i = 0; i < numTables; i++)
        {
            int recOffset = 12 + (i * 16);
            string tag = Encoding.ASCII.GetString(data, recOffset, 4);
            uint tableOffset = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(recOffset + 8, 4));
            uint tableLength = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(recOffset + 12, 4));
            Require((ulong)tableOffset + tableLength <= (ulong)data.Length,
                $"Font table '{tag}' in '{fontPath}' exceeds file bounds.");

            if (tag == "OS/2" && tableLength >= 6)
            {
                weightClass = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan((int)tableOffset + 4, 2));
            }
            else if (tag == "name" && tableLength >= 6)
            {
                ReadOnlySpan<byte> nameSpan = data.AsSpan((int)tableOffset, (int)tableLength);
                string asciiView = Encoding.Latin1.GetString(nameSpan);
                string utf16BeLora = "\0L\0o\0r\0a";
                hasLoraName = asciiView.Contains("Lora", StringComparison.Ordinal) ||
                              asciiView.Contains(utf16BeLora, StringComparison.Ordinal);
            }
        }

        return (weightClass, hasLoraName);
    }

    private static (int Width, int Height, long ByteLength) InspectPngFile(string pngPath)
    {
        byte[] bytes = ReadAllBytesShared(pngPath);
        ReadOnlySpan<byte> expectedSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Require(bytes.Length >= 57 && bytes.AsSpan(0, 8).SequenceEqual(expectedSig),
            $"File '{pngPath}' does not start with a valid 8-byte PNG signature.");
        Require(Encoding.ASCII.GetString(bytes, 12, 4) == "IHDR",
            $"File '{pngPath}' first chunk is not IHDR.");

        int width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        string latin1 = Encoding.Latin1.GetString(bytes);
        Require(latin1.Contains("IDAT", StringComparison.Ordinal) &&
                latin1.Contains("IEND", StringComparison.Ordinal),
            $"PNG '{pngPath}' is missing IDAT or IEND chunk.");

        return (width, height, bytes.LongLength);
    }

    private static string StripCSharpComments(string source)
    {
        var sb = new StringBuilder(source.Length);
        int i = 0;
        bool inLineComment = false;
        bool inBlockComment = false;
        bool inNormalString = false;
        bool inVerbatimString = false;
        int rawStringQuoteCount = 0;
        bool inChar = false;

        while (i < source.Length)
        {
            char c = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (rawStringQuoteCount > 0)
            {
                if (c == '"')
                {
                    int run = 0;
                    while (i + run < source.Length && source[i + run] == '"')
                        run++;
                    sb.Append('"', run);
                    i += run;
                    if (run >= rawStringQuoteCount)
                        rawStringQuoteCount = 0;
                    continue;
                }
                sb.Append(c);
                i++;
                continue;
            }

            if (inLineComment)
            {
                if (c is '\r' or '\n')
                {
                    inLineComment = false;
                    sb.Append(c);
                }
                i++;
                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && next == '/')
                {
                    inBlockComment = false;
                    i += 2;
                    sb.Append(' ');
                    continue;
                }
                if (c is '\r' or '\n')
                    sb.Append(c);
                i++;
                continue;
            }

            if (inVerbatimString)
            {
                sb.Append(c);
                if (c == '"' && next == '"')
                {
                    sb.Append(next);
                    i += 2;
                    continue;
                }
                if (c == '"')
                    inVerbatimString = false;
                i++;
                continue;
            }

            if (inNormalString)
            {
                sb.Append(c);
                if (c == '\\' && next != '\0')
                {
                    sb.Append(next);
                    i += 2;
                    continue;
                }
                if (c == '"')
                    inNormalString = false;
                i++;
                continue;
            }

            if (inChar)
            {
                sb.Append(c);
                if (c == '\\' && next != '\0')
                {
                    sb.Append(next);
                    i += 2;
                    continue;
                }
                if (c == '\'')
                    inChar = false;
                i++;
                continue;
            }

            if (c == '/' && next == '/')
            {
                inLineComment = true;
                i += 2;
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i += 2;
                continue;
            }

            if (c == '@' && next == '"')
            {
                inVerbatimString = true;
                sb.Append(c);
                sb.Append(next);
                i += 2;
                continue;
            }

            if (c == '$' && next == '@' && i + 2 < source.Length && source[i + 2] == '"')
            {
                inVerbatimString = true;
                sb.Append("$@\"");
                i += 3;
                continue;
            }

            if (c == '"')
            {
                int quoteRun = 0;
                while (i + quoteRun < source.Length && source[i + quoteRun] == '"')
                    quoteRun++;
                if (quoteRun >= 3)
                {
                    rawStringQuoteCount = quoteRun;
                    sb.Append('"', quoteRun);
                    i += quoteRun;
                    continue;
                }

                inNormalString = true;
                sb.Append(c);
                i++;
                continue;
            }

            if (c == '\'')
            {
                inChar = true;
                sb.Append(c);
                i++;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static string ExtractSwitchCaseSlice(string commentStrippedCs, string caseHeader)
    {
        int start = commentStrippedCs.IndexOf(caseHeader, StringComparison.Ordinal);
        Require(start >= 0, $"Could not locate '{caseHeader}' in source.");
        int searchFrom = start + caseHeader.Length;
        Match nextCase = Regex.Match(commentStrippedCs[searchFrom..], @"\b(?:case\s+[A-Za-z0-9_]+|default\s*:)", RegexOptions.CultureInvariant);
        int end = nextCase.Success ? searchFrom + nextCase.Index : Math.Min(commentStrippedCs.Length, searchFrom + 800);
        return commentStrippedCs[start..end];
    }

    private static string ExtractMethodBody(string commentStrippedCs, string methodName)
    {
        Require(TryExtractMethodBody(commentStrippedCs, methodName, out string body),
            $"Could not locate method '{methodName}' in source.");
        return body;
    }

    private static bool TryExtractMethodBody(string commentStrippedCs, string methodName, out string body)
    {
        body = "";
        Match sigMatch = Regex.Match(
            commentStrippedCs,
            $@"\b(?:public|private|protected|internal)\s+(?:static\s+|override\s+|async\s+|sealed\s+)*[A-Za-z0-9_<>,\?\.\[\]\s]+\b{Regex.Escape(methodName)}\s*\(",
            RegexOptions.CultureInvariant);
        if (!sigMatch.Success)
            return false;

        int i = sigMatch.Index + sigMatch.Length;
        int parenDepth = 1;
        while (i < commentStrippedCs.Length && parenDepth > 0)
        {
            char ch = commentStrippedCs[i++];
            if (ch == '(') parenDepth++;
            else if (ch == ')') parenDepth--;
        }

        while (i < commentStrippedCs.Length && char.IsWhiteSpace(commentStrippedCs[i]))
            i++;

        if (i < commentStrippedCs.Length - 1 && commentStrippedCs[i] == '=' && commentStrippedCs[i + 1] == '>')
        {
            int semi = commentStrippedCs.IndexOf(';', i + 2);
            body = semi >= 0 ? commentStrippedCs[i..(semi + 1)] : commentStrippedCs[i..];
            return true;
        }

        int openBrace = commentStrippedCs.IndexOf('{', i);
        if (openBrace < 0)
            return false;

        int braceDepth = 1;
        int pos = openBrace + 1;
        while (pos < commentStrippedCs.Length && braceDepth > 0)
        {
            char ch = commentStrippedCs[pos++];
            if (ch == '\'')
            {
                while (pos < commentStrippedCs.Length)
                {
                    char cc = commentStrippedCs[pos++];
                    if (cc == '\\' && pos < commentStrippedCs.Length) { pos++; continue; }
                    if (cc == '\'') break;
                }
                continue;
            }
            if (ch == '"' && (pos < 2 || commentStrippedCs[pos - 2] != '$'))
            {
                while (pos < commentStrippedCs.Length)
                {
                    char sc = commentStrippedCs[pos++];
                    if (sc == '\\' && pos < commentStrippedCs.Length) { pos++; continue; }
                    if (sc == '"') break;
                }
                continue;
            }
            if (ch == '{') braceDepth++;
            else if (ch == '}') braceDepth--;
        }

        body = commentStrippedCs[openBrace..pos];
        return true;
    }

    private static XDocument LoadXmlDocument(string path)
    {
        Require(File.Exists(path), $"Missing XML/XAML file '{path}'.");
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return XDocument.Load(fs);
    }

    private static XElement? FindKeyedElement(XContainer parent, string key) =>
        parent.Elements().FirstOrDefault(e => e.Attribute(XamlNs + "Key")?.Value == key);

    private static string GetResourceValue(XContainer resourceDict, string key)
    {
        XElement el = FindKeyedElement(resourceDict, key)
            ?? throw new InvalidOperationException($"ResourceDictionary is missing x:Key='{key}'.");
        return (el.Attribute("Color")?.Value ?? el.Attribute("Value")?.Value ?? el.Value).Trim();
    }

    private static XElement? FindStyleByExactSelector(XContainer root, string selector) =>
        root.Descendants().FirstOrDefault(e =>
            e.Name.LocalName == "Style" &&
            string.Equals(e.Attribute("Selector")?.Value, selector, StringComparison.Ordinal));

    private static XElement? FindControlTheme(XContainer root, string targetTypeName) =>
        root.Descendants().FirstOrDefault(e =>
            e.Name.LocalName == "ControlTheme" &&
            ((e.Attribute("TargetType")?.Value?.EndsWith(targetTypeName, StringComparison.Ordinal) ?? false) ||
             (e.Attribute(XamlNs + "Key")?.Value?.Contains(targetTypeName, StringComparison.Ordinal) ?? false)));

    private static XElement? FindNamedElement(XContainer root, string xName) =>
        root.Descendants().FirstOrDefault(e =>
            e.Attribute(XamlNs + "Name")?.Value == xName ||
            e.Attribute("Name")?.Value == xName);

    private static string? GetSetterValue(XElement styleOrTheme, string propertyName) =>
        styleOrTheme.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "Setter" && e.Attribute("Property")?.Value == propertyName)
            ?.Attribute("Value")
            ?.Value;

    private static bool HasGridRowInSubtree(XElement element, XElement stopAncestor, string expectedRow)
    {
        XElement? cur = element;
        while (cur is not null && !ReferenceEquals(cur, stopAncestor))
        {
            string? gridRow = cur.Attributes().FirstOrDefault(static a => a.Name.LocalName == "Grid.Row")?.Value;
            if (gridRow == expectedRow)
                return true;
            cur = cur.Parent;
        }
        return false;
    }

    private static int ParseUniformIntMetric(string? raw, string context)
    {
        Require(!string.IsNullOrWhiteSpace(raw), $"Missing numeric metric for {context}.");
        string[] parts = raw!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Require(parts.Length is 1 or 2 or 4, $"Unexpected component count in {context}='{raw}'.");
        int first = int.Parse(parts[0], CultureInfo.InvariantCulture);
        Require(parts.All(p => int.Parse(p, CultureInfo.InvariantCulture) == first),
            $"Expected uniform metric for {context}, got '{raw}'.");
        return first;
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] buf = new byte[fs.Length];
        fs.ReadExactly(buf);
        return buf;
    }

    private static string ComputeFileSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static string? FindNewestDesktopExecutable(string repoRoot)
    {
        string[] candidates =
        [
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "win-x64", "Kittex.exe"),
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "Kittex.exe")
        ];

        return candidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static string ExtractSubFilter(string? rawFilter)
    {
        if (string.IsNullOrWhiteSpace(rawFilter))
            return "";
        string trimmed = rawFilter.Trim();
        int colon = trimmed.IndexOf(':');
        if (colon < 0 || colon == trimmed.Length - 1)
            return "";
        return trimmed[(colon + 1)..].Trim().ToLowerInvariant();
    }

    private static string FindRepoRoot()
    {
        string[] seeds = [AppContext.BaseDirectory, Directory.GetCurrentDirectory()];
        foreach (string seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed))
                continue;
            var cur = new DirectoryInfo(Path.GetFullPath(seed));
            while (cur is not null)
            {
                if (File.Exists(Path.Combine(cur.FullName, "Kittex.slnx")))
                    return cur.FullName;
                cur = cur.Parent;
            }
        }
        throw new InvalidOperationException("Could not locate Kittex.slnx.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
