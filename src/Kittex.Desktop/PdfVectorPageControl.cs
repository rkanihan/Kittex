using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Kittex.Core;

namespace Kittex.Desktop;

public enum PreviewZoomMode
{
    FitWidth = 0,
    FitPage = 1,
    ExplicitZoom = 2
}

public enum PreviewActiveDrawer
{
    None = 0,
    Edit = 1,
    Comment = 2,
    Compare = 3,
    AskAi = 4
}

public sealed class PdfVectorPageControl : Control
{
    private const double StageMargin = 8.0;

    private static readonly FontFamily ProportionalFamily = new("Inter, Segoe UI, Arial, sans-serif");
    private static readonly FontFamily MonospaceFamily = new("Consolas, Courier New, monospace");
    private static readonly IBrush PagePaperBrush = Brushes.White;
    private static readonly IPen PageBorderPen = new Pen(new SolidColorBrush(Color.Parse("#D5DCE6")), 1.0);
    private static readonly IBrush AnnotationFillBrush = new SolidColorBrush(Color.FromArgb(46, 214, 90, 120));
    private static readonly IPen AnnotationBorderPen = new Pen(new SolidColorBrush(Color.Parse("#D65A78")), 1.25);
    private static readonly IBrush AnnotationPinBrush = new SolidColorBrush(Color.Parse("#D65A78"));

    private readonly List<(Rect Bounds, PdfAnnotationPreview Annotation)> _annotationHitBoxes = [];
    private PdfPagePreview? _page;
    private double _zoomFactor = 1.0;

    public PdfVectorPageControl()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Arrow);
        AutomationProperties.SetName(this, "Vector PDF page canvas");
    }

    public PdfPagePreview? Page
    {
        get => _page;
        set
        {
            if (ReferenceEquals(_page, value))
                return;

            _page = value;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public double ZoomFactor
    {
        get => _zoomFactor;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.35, 3.0) : 1.0;
            if (Math.Abs(_zoomFactor - clamped) < 0.0005)
                return;

            _zoomFactor = clamped;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public Action<PdfAnnotationPreview>? AnnotationClicked { get; set; }

    internal int LastRenderedRectCount { get; private set; }
    internal int LastRenderedLineCount { get; private set; }
    internal int LastRenderedTextRunCount { get; private set; }
    internal int LastRenderedAnnotationCount { get; private set; }
    internal Size RenderedCardSize { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_page is not { WidthPt: > 0, HeightPt: > 0 } page)
            return default;

        double cardW = Math.Max(1.0, page.WidthPt * _zoomFactor);
        double cardH = Math.Max(1.0, page.HeightPt * _zoomFactor);
        return new Size(cardW + StageMargin * 2.0, cardH + StageMargin * 2.0);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _annotationHitBoxes.Clear();

        if (_page is not { WidthPt: > 0, HeightPt: > 0 } page)
        {
            LastRenderedRectCount = 0;
            LastRenderedLineCount = 0;
            LastRenderedTextRunCount = 0;
            LastRenderedAnnotationCount = 0;
            RenderedCardSize = default;
            return;
        }

        double z = _zoomFactor;
        double cardW = Math.Max(1.0, page.WidthPt * z);
        double cardH = Math.Max(1.0, page.HeightPt * z);
        RenderedCardSize = new Size(cardW, cardH);

        double offsetX = Bounds.Width > cardW + StageMargin * 2.0
            ? Math.Floor((Bounds.Width - cardW) * 0.5)
            : StageMargin;
        double offsetY = StageMargin;

        var pageRect = new Rect(offsetX, offsetY, cardW, cardH);
        context.DrawRectangle(PagePaperBrush, PageBorderPen, pageRect);

        int rectCount = 0;
        int lineCount = 0;
        int textCount = 0;
        int annCount = 0;

        using (context.PushClip(pageRect))
        {
            if (page.VectorRects is { Count: > 0 } rects)
            {
                foreach (var r in rects)
                {
                    if (r.Width <= 0 || r.Height <= 0)
                        continue;

                    IBrush? fill = TryParseBrush(r.FillHex);
                    IPen? stroke = !string.IsNullOrWhiteSpace(r.StrokeHex) && TryParseBrush(r.StrokeHex) is { } sb
                        ? new Pen(sb, Math.Max(0.75, r.StrokeWidth * z))
                        : null;
                    if (fill is null && stroke is null)
                        continue;

                    var target = new Rect(
                        offsetX + r.X * z,
                        offsetY + r.YTop * z,
                        Math.Max(0.5, r.Width * z),
                        Math.Max(0.5, r.Height * z));
                    context.DrawRectangle(fill, stroke, target);
                    rectCount++;
                }
            }

            if (page.VectorLines is { Count: > 0 } lines)
            {
                foreach (var l in lines)
                {
                    IBrush strokeBrush = TryParseBrush(l.StrokeHex) ?? new SolidColorBrush(Color.Parse("#BFC7D1"));
                    var pen = new Pen(strokeBrush, Math.Max(0.75, l.StrokeWidth * z));
                    context.DrawLine(
                        pen,
                        new Point(offsetX + l.X1 * z, offsetY + l.Y1Top * z),
                        new Point(offsetX + l.X2 * z, offsetY + l.Y2Top * z));
                    lineCount++;
                }
            }

            if (page.VectorTextRuns is { Count: > 0 } runs)
            {
                foreach (var run in runs)
                {
                    if (string.IsNullOrEmpty(run.Text))
                        continue;

                    FontFamily family = run.IsMonospace ? MonospaceFamily : ProportionalFamily;
                    FontWeight weight = run.IsBold ? FontWeight.Bold : FontWeight.Normal;
                    FontStyle style = run.IsItalic ? FontStyle.Italic : FontStyle.Normal;
                    var typeface = new Typeface(family, style, weight);
                    double fontPx = Math.Max(6.0, run.FontSizePt * z);
                    IBrush fg = TryParseBrush(run.FillHex) ?? Brushes.Black;

                    var formatted = new FormattedText(
                        run.Text,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typeface,
                        fontPx,
                        fg);

                    context.DrawText(formatted, new Point(offsetX + run.X * z, offsetY + run.YTop * z));
                    textCount++;
                }
            }

            if (page.Annotations is { Count: > 0 } annotations)
            {
                foreach (var ann in annotations)
                {
                    double wPt = Math.Max(18.0, ann.Rect.Width);
                    double hPt = Math.Max(14.0, ann.Rect.Height);
                    double xPt = Math.Clamp(ann.Rect.X, 0, Math.Max(0, page.WidthPt - wPt));
                    double yTopPt = ann.Rect.Y + hPt <= page.HeightPt + 1.0
                        ? page.HeightPt - (ann.Rect.Y + hPt)
                        : ann.Rect.Y;
                    yTopPt = Math.Clamp(yTopPt, 0, Math.Max(0, page.HeightPt - hPt));

                    var box = new Rect(
                        offsetX + xPt * z,
                        offsetY + yTopPt * z,
                        wPt * z,
                        hPt * z);
                    context.DrawRectangle(AnnotationFillBrush, AnnotationBorderPen, box, 4.0, 4.0);

                    if (!string.IsNullOrWhiteSpace(ann.Contents))
                    {
                        string snippet = ann.Contents.Length > 34 ? ann.Contents[..34] + "…" : ann.Contents;
                        var noteFt = new FormattedText(
                            "💬 " + snippet,
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            new Typeface(ProportionalFamily, FontStyle.Normal, FontWeight.SemiBold),
                            Math.Clamp(9.5 * z, 8.0, 14.0),
                            AnnotationPinBrush);
                        context.DrawText(noteFt, new Point(box.X + 4.0, box.Y + 2.0));
                    }

                    _annotationHitBoxes.Add((box, ann));
                    annCount++;
                }
            }
        }

        LastRenderedRectCount = rectCount;
        LastRenderedLineCount = lineCount;
        LastRenderedTextRunCount = textCount;
        LastRenderedAnnotationCount = annCount;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_annotationHitBoxes.Count == 0 || AnnotationClicked is null)
            return;

        Point pt = e.GetPosition(this);
        for (int i = _annotationHitBoxes.Count - 1; i >= 0; i--)
        {
            if (_annotationHitBoxes[i].Bounds.Contains(pt))
            {
                AnnotationClicked(_annotationHitBoxes[i].Annotation);
                e.Handled = true;
                return;
            }
        }
    }

    private static IBrush? TryParseBrush(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return null;

        return Color.TryParse(hex.Trim(), out Color parsed)
            ? new SolidColorBrush(parsed)
            : null;
    }
}
