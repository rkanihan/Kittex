using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Kittex.Desktop;

public partial class SleepingKitten : UserControl
{
    public bool IsReducedMotion => KittexBrandAccents.IsReducedMotionEnabled();

    public SleepingKitten()
    {
        InitializeComponent();
        SyncPresentationForThemeAndMotion();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        SyncPresentationForThemeAndMotion();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) =>
        SyncPresentationForThemeAndMotion();

    public void SyncPresentationForThemeAndMotion()
    {
        bool highContrast = App.IsHighContrastVariant(ActualThemeVariant);
        bool isWarm = App.IsWarmVariant(ActualThemeVariant);
        bool isDark = App.IsDarkVariant(ActualThemeVariant);
        _ = KittexBrandAccents.IsReducedMotionEnabled();
        Transitions = null;
        if (IllustrationCanvas is null)
            return;

        IllustrationCanvas.Transitions = null;
        IllustrationCanvas.Opacity = highContrast ? 0.92 : 1.0;
        foreach (var child in IllustrationCanvas.Children)
        {
            if (child.Classes.Contains("ambient-petal"))
            {
                child.IsVisible = !highContrast;
            }
        }

        if (isDark)
        {
            ApplyPalette(
                haloHex: "#2B2027", haloOpacity: 0.72,
                shadowHex: "#120D10",
                spineHex: "#8D5564", pagesHex: "#D8C9C2", coverHex: "#AC6F7F",
                pageLinesHex: "#9A838A", bookmarkHex: "#E497A8",
                petalFillHex: "#B87284", petalStrokeHex: "#7A4C59",
                bodyHex: "#EADBC8", headHex: "#EFE1CF", pawHex: "#ECDDCB", tailHex: "#DFCAAE",
                gingerHex: "#CFA785", tailGingerHex: "#C59B78", innerEarHex: "#C98595",
                outlineHex: "#281C22", whiskerHex: "#8E7780", noseHex: "#C47D8D", toeHex: "#7E6770");
        }
        else if (isWarm)
        {
            ApplyPalette(
                haloHex: "#E2D2C8", haloOpacity: 0.62,
                shadowHex: "#D6C4B9",
                spineHex: "#C98C99", pagesHex: "#EFE4DC", coverHex: "#E5B7C0",
                pageLinesHex: "#B8A49E", bookmarkHex: "#7A3E51",
                petalFillHex: "#E5B7C0", petalStrokeHex: "#B8A49E",
                bodyHex: "#F5E7D4", headHex: "#F8ECDC", pawHex: "#F6E9D7", tailHex: "#EDD8BE",
                gingerHex: "#E0BC9A", tailGingerHex: "#D8AE89", innerEarHex: "#E5B7C0",
                outlineHex: "#413037", whiskerHex: "#5B454D", noseHex: "#AE6D7B", toeHex: "#7A616A");
        }
        else
        {
            ApplyPalette(
                haloHex: "#F6ECE8", haloOpacity: highContrast ? 0.0 : 0.60,
                shadowHex: highContrast ? "#222222" : "#EDE0DB",
                spineHex: "#D59AA7", pagesHex: "#FFFCF8", coverHex: "#F1C8CD",
                pageLinesHex: "#CCB6B4", bookmarkHex: "#83475A",
                petalFillHex: "#F1C8CD", petalStrokeHex: "#CCB6B4",
                bodyHex: "#FFF6E6", headHex: "#FFF9EE", pawHex: "#FFF7E9", tailHex: "#F8E7D0",
                gingerHex: "#E9C7A7", tailGingerHex: "#E2B996", innerEarHex: "#F1C8CD",
                outlineHex: "#49383E", whiskerHex: "#6E575F", noseHex: "#B97886", toeHex: "#8C737B");
        }
    }

    private void ApplyPalette(
        string haloHex,
        double haloOpacity,
        string shadowHex,
        string spineHex,
        string pagesHex,
        string coverHex,
        string pageLinesHex,
        string bookmarkHex,
        string petalFillHex,
        string petalStrokeHex,
        string bodyHex,
        string headHex,
        string pawHex,
        string tailHex,
        string gingerHex,
        string tailGingerHex,
        string innerEarHex,
        string outlineHex,
        string whiskerHex,
        string noseHex,
        string toeHex)
    {
        IBrush outline = BrushOf(outlineHex);
        IBrush ginger = BrushOf(gingerHex);
        IBrush petalFill = BrushOf(petalFillHex);
        IBrush petalStroke = BrushOf(petalStrokeHex);

        if (StudioHaloEllipse is not null)
        {
            StudioHaloEllipse.Fill = BrushOf(haloHex);
            StudioHaloEllipse.Opacity = haloOpacity;
        }

        if (GroundShadowPath is not null)
            GroundShadowPath.Fill = BrushOf(shadowHex);

        if (NotebookSpinePath is not null)
        {
            NotebookSpinePath.Fill = BrushOf(spineHex);
            NotebookSpinePath.Stroke = outline;
        }

        if (NotebookPagesPath is not null)
        {
            NotebookPagesPath.Fill = BrushOf(pagesHex);
            NotebookPagesPath.Stroke = BrushOf(whiskerHex);
        }

        if (NotebookCoverPath is not null)
        {
            NotebookCoverPath.Fill = BrushOf(coverHex);
            NotebookCoverPath.Stroke = outline;
        }

        if (NotebookPageLinesPath is not null)
            NotebookPageLinesPath.Stroke = BrushOf(pageLinesHex);

        if (NotebookBookmarkPath is not null)
            NotebookBookmarkPath.Fill = BrushOf(bookmarkHex);

        if (PetalLeftPath is not null)
        {
            PetalLeftPath.Fill = petalFill;
            PetalLeftPath.Stroke = petalStroke;
        }

        if (PetalRightPath is not null)
        {
            PetalRightPath.Fill = petalFill;
            PetalRightPath.Stroke = petalStroke;
        }

        if (KittenBodyPath is not null)
        {
            KittenBodyPath.Fill = BrushOf(bodyHex);
            KittenBodyPath.Stroke = outline;
        }

        if (KittenBackPatchPath is not null)
            KittenBackPatchPath.Fill = ginger;

        if (KittenHeadPath is not null)
        {
            KittenHeadPath.Fill = BrushOf(headHex);
            KittenHeadPath.Stroke = outline;
        }

        if (KittenInnerEarsPath is not null)
            KittenInnerEarsPath.Fill = BrushOf(innerEarHex);

        if (KittenForeheadPatchPath is not null)
            KittenForeheadPatchPath.Fill = ginger;

        if (KittenClosedEyesPath is not null)
            KittenClosedEyesPath.Stroke = outline;

        if (KittenNosePath is not null)
            KittenNosePath.Fill = BrushOf(noseHex);

        if (KittenWhiskersPath is not null)
            KittenWhiskersPath.Stroke = BrushOf(whiskerHex);

        if (KittenTailPath is not null)
        {
            KittenTailPath.Fill = BrushOf(tailHex);
            KittenTailPath.Stroke = outline;
        }

        if (KittenTailPatchPath is not null)
            KittenTailPatchPath.Fill = BrushOf(tailGingerHex);

        if (KittenPawPath is not null)
        {
            KittenPawPath.Fill = BrushOf(pawHex);
            KittenPawPath.Stroke = outline;
        }

        if (KittenPawToesPath is not null)
            KittenPawToesPath.Stroke = BrushOf(toeHex);
    }

    private static SolidColorBrush BrushOf(string hex) => new(Color.Parse(hex));
}
