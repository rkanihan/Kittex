using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Kittex.Desktop;

/// <summary>
/// Lightweight, zero-allocation continuous sakura petal drift canvas rendered behind the main
/// middle workspace column across <c>Welcome</c> (New Conversation), <c>Chat</c>, and <c>Work</c> modes.
/// Automatically pauses when minimized, hidden, in <c>HighContrast</c>, or when Windows Reduced Motion is active.
/// </summary>
public sealed class AmbientPetalDriftLayer : Control
{
    public const int DefaultPetalCount = 20;
    private const int FrameIntervalMs = 50; // ~20 fps at Background priority to keep idle UI CPU below guardrails
    private const double SpawnMarginTop = 18.0;
    private const double DespawnMarginBottom = 22.0;
    private const double EdgeFadePixels = 26.0;

    private struct PetalParticle
    {
        public int ShapeIndex;
        public int ShadeIndex;
        public double NormX;
        public double Y;
        public double Scale;
        public double BaseOpacity;
        public double FallSpeed;
        public double DriftNormSpeed;
        public double SwayAmplitude;
        public double SwayFrequency;
        public double SwayPhase;
        public double TumbleFrequency;
        public double TumblePhase;
        public double BaseTiltRad;
        public double TiltAmplitudeRad;
        public double SlowSpinRadPerSec;
    }

    // 4 authentic notched/cupped sakura petal silhouettes + optional inner vein geometry centered at (0, 0)
    private static readonly StreamGeometry ClassicCleftSakura = StreamGeometry.Parse(
        "M 0,7.4 C -4.6,4.2 -6.0,-1.4 -3.8,-5.8 C -2.8,-7.4 -1.0,-7.3 0,-5.0 " +
        "C 1.0,-7.3 2.8,-7.4 3.8,-5.8 C 6.0,-1.4 4.6,4.2 0,7.4 Z");

    private static readonly StreamGeometry ClassicCleftVein = StreamGeometry.Parse(
        "M 0,4.8 Q -0.35,0.8 0,-2.7");

    private static readonly StreamGeometry CuppedBreezePetal = StreamGeometry.Parse(
        "M -1.0,7.2 C -4.8,3.8 -5.8,-1.8 -3.0,-6.2 C -1.9,-7.5 -0.2,-7.0 0.5,-4.9 " +
        "C 1.6,-6.8 3.3,-6.5 4.1,-4.8 C 5.6,-0.8 3.6,4.4 -1.0,7.2 Z");

    private static readonly StreamGeometry CuppedBreezeVein = StreamGeometry.Parse(
        "M -0.6,4.7 Q -0.7,0.6 0.2,-2.5");

    private static readonly StreamGeometry CurledProfilePetal = StreamGeometry.Parse(
        "M -6.6,0.8 C -4.4,-4.2 2.4,-4.8 6.6,-0.8 C 4.2,2.0 1.4,3.2 -1.8,3.0 C -4.2,2.8 -5.6,2.0 -6.6,0.8 Z");

    private static readonly StreamGeometry SlenderFlutterPetal = StreamGeometry.Parse(
        "M 0,6.8 C -3.5,3.4 -4.2,-2.2 -2.2,-5.8 C -1.4,-7.0 -0.4,-6.6 0,-4.8 " +
        "C 0.4,-6.6 1.4,-7.0 2.2,-5.8 C 4.2,-2.2 3.5,3.4 0,6.8 Z");

    private static readonly StreamGeometry[] PetalShapes =
    [
        ClassicCleftSakura,
        CuppedBreezePetal,
        CurledProfilePetal,
        SlenderFlutterPetal
    ];

    // Light mode: 3 depth-layered warm sakura shades calibrated for #FFFCF8 warm paper
    private static readonly SolidColorBrush NearFill = new(Color.Parse("#EEB4BF"));
    private static readonly Pen NearStroke = new(new SolidColorBrush(Color.Parse("#CE8897")), 0.68, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen NearVeinPen = new(new SolidColorBrush(Color.Parse("#DF9AA8")), 0.46, lineCap: PenLineCap.Round);

    private static readonly SolidColorBrush MidFill = new(Color.Parse("#F2C2CA"));
    private static readonly Pen MidStroke = new(new SolidColorBrush(Color.Parse("#D898A5")), 0.60, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static readonly SolidColorBrush FarFill = new(Color.Parse("#F5D1D7"));
    private static readonly Pen FarStroke = new(new SolidColorBrush(Color.Parse("#DFABB5")), 0.52, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    // Warm mode: softly tinted parchment-rose sakura shades calibrated for #EDE2DA low-glare paper
    private static readonly SolidColorBrush WarmNearFill = new(Color.Parse("#E19DAA"));
    private static readonly Pen WarmNearStroke = new(new SolidColorBrush(Color.Parse("#BF7887")), 0.68, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen WarmNearVeinPen = new(new SolidColorBrush(Color.Parse("#CE8998")), 0.46, lineCap: PenLineCap.Round);

    private static readonly SolidColorBrush WarmMidFill = new(Color.Parse("#E7ADBA"));
    private static readonly Pen WarmMidStroke = new(new SolidColorBrush(Color.Parse("#C98695")), 0.60, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static readonly SolidColorBrush WarmFarFill = new(Color.Parse("#ECBEC8"));
    private static readonly Pen WarmFarStroke = new(new SolidColorBrush(Color.Parse("#D297A4")), 0.52, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    // Dark mode: soft moonlight-sakura shades calibrated for #1C1619 nocturnal plum paper
    private static readonly SolidColorBrush DarkNearFill = new(Color.Parse("#C7788B"));
    private static readonly Pen DarkNearStroke = new(new SolidColorBrush(Color.Parse("#DF93A5")), 0.64, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen DarkNearVeinPen = new(new SolidColorBrush(Color.Parse("#E5A3B3")), 0.44, lineCap: PenLineCap.Round);

    private static readonly SolidColorBrush DarkMidFill = new(Color.Parse("#AE6577"));
    private static readonly Pen DarkMidStroke = new(new SolidColorBrush(Color.Parse("#C87F91")), 0.56, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static readonly SolidColorBrush DarkFarFill = new(Color.Parse("#945464"));
    private static readonly Pen DarkFarStroke = new(new SolidColorBrush(Color.Parse("#B06B7C")), 0.48, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private readonly PetalParticle[] _petals = new PetalParticle[DefaultPetalCount];
    private DispatcherTimer? _timer;
    private Window? _attachedWindow;
    private bool _seeded;
    private double _seededHeight;
    private long _lastTickTimestamp;

    public double SimulationElapsedSeconds { get; private set; }
    public int PetalCount => _petals.Length;
    public bool IsDriftTimerActive => _timer is { IsEnabled: true };

    public AmbientPetalDriftLayer()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeOrWindowStateChanged;
        if (TopLevel.GetTopLevel(this) is Window win)
        {
            _attachedWindow = win;
            win.PropertyChanged += OnHostWindowPropertyChanged;
        }

        EnsureSeeded(Bounds.Height > 40 ? Bounds.Height : 680.0);
        SyncAnimationTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeOrWindowStateChanged;
        if (_attachedWindow is not null)
        {
            _attachedWindow.PropertyChanged -= OnHostWindowPropertyChanged;
            _attachedWindow = null;
        }

        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
        {
            double h = Bounds.Height;
            if (h > 40 && (!_seeded || _seededHeight <= 0))
            {
                EnsureSeeded(h);
            }

            SyncAnimationTimerState();
        }
        else if (change.Property == IsVisibleProperty)
        {
            SyncAnimationTimerState();
        }
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == Visual.IsVisibleProperty)
        {
            SyncAnimationTimerState();
        }
    }

    private void OnThemeOrWindowStateChanged(object? sender, EventArgs e)
    {
        SyncAnimationTimerState();
        InvalidateVisual();
    }

    public void SyncAnimationTimerState()
    {
        bool highContrast = App.IsHighContrastVariant(ActualThemeVariant);
        bool reducedMotion = KittexBrandAccents.IsReducedMotionEnabled();
        bool hostVisible = _attachedWindow is { IsVisible: true } &&
                           _attachedWindow.WindowState != WindowState.Minimized;
        bool shouldAnimate = IsVisible &&
                             !highContrast &&
                             !reducedMotion &&
                             hostVisible &&
                             Bounds.Width > 24 &&
                             Bounds.Height > 24;

        if (!shouldAnimate)
        {
            StopTimer();
            return;
        }

        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(FrameIntervalMs)
            };
            _timer.Tick += OnAnimationTick;
        }

        if (!_timer.IsEnabled)
        {
            _lastTickTimestamp = Stopwatch.GetTimestamp();
            _timer.Start();
        }
    }

    private void StopTimer()
    {
        if (_timer is { IsEnabled: true })
        {
            _timer.Stop();
        }
        _lastTickTimestamp = 0;
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (App.IsHighContrastVariant(ActualThemeVariant) ||
            KittexBrandAccents.IsReducedMotionEnabled() ||
            _attachedWindow is not { IsVisible: true } ||
            _attachedWindow.WindowState == WindowState.Minimized)
        {
            StopTimer();
            InvalidateVisual();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = _lastTickTimestamp == 0
            ? (FrameIntervalMs / 1000.0)
            : Stopwatch.GetElapsedTime(_lastTickTimestamp, now).TotalSeconds;
        _lastTickTimestamp = now;

        // Clamp delta so sleep/resume or debugger pauses never jump petals abruptly
        dt = Math.Clamp(dt, 0.004, 0.085);
        StepParticles(dt, Math.Max(320.0, Bounds.Height));
        InvalidateVisual();
    }

    /// <summary>
    /// Deterministically advances the petal simulation (used by headless UI self-checks to verify
    /// continuous cross-mode motion without relying on wall-clock window timers).
    /// </summary>
    public void AdvanceSimulation(double deltaSeconds)
    {
        if (deltaSeconds <= 0)
            return;

        double height = Bounds.Height > 40 ? Bounds.Height : 680.0;
        EnsureSeeded(height);

        const double maxStep = 0.04;
        double remaining = deltaSeconds;
        while (remaining > 0.0001)
        {
            double step = Math.Min(maxStep, remaining);
            StepParticles(step, height);
            remaining -= step;
        }

        InvalidateVisual();
    }

    public (double X, double Y) GetSamplePetalPosition(int index = 0)
    {
        double w = Bounds.Width > 40 ? Bounds.Width : 900.0;
        double h = Bounds.Height > 40 ? Bounds.Height : 680.0;
        EnsureSeeded(h);
        int clamped = Math.Clamp(index, 0, _petals.Length - 1);
        ref readonly PetalParticle p = ref _petals[clamped];
        return (ComputePetalPixelX(in p, w, SimulationElapsedSeconds), p.Y);
    }

    private void EnsureSeeded(double viewportHeight)
    {
        if (_seeded)
            return;

        _seeded = true;
        _seededHeight = Math.Max(320.0, viewportHeight);
        double totalSpan = _seededHeight + SpawnMarginTop + DespawnMarginBottom;

        // Golden-ratio quasi-random low-discrepancy distribution so petals never clump together
        for (int i = 0; i < _petals.Length; i++)
        {
            double u1 = Frac(0.137 + (i * 0.61803398875));
            double u2 = Frac(0.293 + (i * 0.75487766625));
            double u3 = Frac(0.519 + (i * 0.56984029099));

            // Tier: 0 = Near (6), 1 = Mid (8), 2 = Far (6)
            int shade = (i % 10) switch
            {
                0 or 4 or 8 => 0,       // Near
                1 or 3 or 6 or 9 => 1,  // Mid
                _ => 2                  // Far
            };

            (double minScale, double maxScale, double minOpacity, double maxOpacity, double minSpeed, double maxSpeed) = shade switch
            {
                0 => (1.02, 1.22, 0.46, 0.56, 25.0, 33.0),
                1 => (0.80, 0.98, 0.37, 0.47, 19.0, 26.0),
                _ => (0.60, 0.75, 0.28, 0.36, 14.5, 19.5)
            };

            _petals[i] = new PetalParticle
            {
                ShapeIndex = i % PetalShapes.Length,
                ShadeIndex = shade,
                NormX = u1,
                Y = -SpawnMarginTop + (((i + 0.35 * u2) / _petals.Length) * totalSpan),
                Scale = Lerp(minScale, maxScale, u2),
                BaseOpacity = Lerp(minOpacity, maxOpacity, u3),
                FallSpeed = Lerp(minSpeed, maxSpeed, u2),
                DriftNormSpeed = Lerp(-0.0045, 0.0095, u3),
                SwayAmplitude = Lerp(16.0, 38.0, u1),
                SwayFrequency = Lerp(0.52, 1.04, u2),
                SwayPhase = u3 * Math.Tau,
                TumbleFrequency = Lerp(0.68, 1.38, u1),
                TumblePhase = u2 * Math.Tau,
                BaseTiltRad = Lerp(-0.48, 0.48, u3),
                TiltAmplitudeRad = Lerp(0.26, 0.54, u1),
                SlowSpinRadPerSec = Lerp(-0.18, 0.22, u2)
            };
        }
    }

    private void StepParticles(double dt, double viewportHeight)
    {
        SimulationElapsedSeconds += dt;
        double bottomLimit = viewportHeight + DespawnMarginBottom;

        for (int i = 0; i < _petals.Length; i++)
        {
            ref PetalParticle p = ref _petals[i];
            p.SwayPhase += p.SwayFrequency * dt;
            p.TumblePhase += p.TumbleFrequency * dt;

            // Natural leaf-glide aerodynamics: momentarily floats near sway turnaround, glides faster mid-arc
            double glideFactor = 0.84 + (0.24 * Math.Abs(Math.Cos(p.SwayPhase)));
            p.Y += p.FallSpeed * glideFactor * dt;

            // Gentle horizontal prevailing breeze + slow room-wide wave
            double globalBreeze = 0.0028 * Math.Sin((SimulationElapsedSeconds * 0.26) + (p.Y * 0.0035));
            p.NormX = Frac(p.NormX + ((p.DriftNormSpeed + globalBreeze) * dt));

            if (p.Y > bottomLimit)
            {
                p.Y = -SpawnMarginTop - (4.0 * Frac(p.SwayPhase * 0.37));
                p.NormX = Frac(p.NormX + 0.38196601125);
            }
        }
    }

    private static double ComputePetalPixelX(in PetalParticle p, double width, double elapsed)
    {
        double sway = (p.SwayAmplitude * Math.Sin(p.SwayPhase)) +
                      (0.24 * p.SwayAmplitude * Math.Sin(2.0 * p.SwayPhase));
        double rawX = (p.NormX * width) + sway + (5.0 * Math.Sin((elapsed * 0.21) + (p.NormX * 4.0)));
        double paddedSpan = width + 36.0;
        double wrapped = ((rawX + 18.0) % paddedSpan + paddedSpan) % paddedSpan - 18.0;
        return wrapped;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (App.IsHighContrastVariant(ActualThemeVariant))
            return;

        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 16 || h <= 16)
            return;

        EnsureSeeded(h);
        bool isDark = App.IsDarkVariant(ActualThemeVariant);
        bool isWarm = App.IsWarmVariant(ActualThemeVariant);
        double themeAlphaScale = isDark ? 0.64 : isWarm ? 0.94 : 1.0;
        Pen activeVeinPen = isDark ? DarkNearVeinPen : isWarm ? WarmNearVeinPen : NearVeinPen;

        // Draw far -> mid -> near for natural depth layering
        for (int passShade = 2; passShade >= 0; passShade--)
        {
            (SolidColorBrush fill, Pen stroke) = passShade switch
            {
                0 => isDark ? (DarkNearFill, DarkNearStroke) : isWarm ? (WarmNearFill, WarmNearStroke) : (NearFill, NearStroke),
                1 => isDark ? (DarkMidFill, DarkMidStroke) : isWarm ? (WarmMidFill, WarmMidStroke) : (MidFill, MidStroke),
                _ => isDark ? (DarkFarFill, DarkFarStroke) : isWarm ? (WarmFarFill, WarmFarStroke) : (FarFill, FarStroke)
            };

            for (int i = 0; i < _petals.Length; i++)
            {
                ref readonly PetalParticle p = ref _petals[i];
                if (p.ShadeIndex != passShade)
                    continue;

                double y = p.Y;
                if (y < -SpawnMarginTop || y > h + DespawnMarginBottom)
                    continue;

                // Smooth fade-in beneath top header and fade-out at bottom edge
                double edgeAlpha = 1.0;
                if (y < EdgeFadePixels)
                {
                    edgeAlpha = Math.Clamp((y + SpawnMarginTop) / (EdgeFadePixels + SpawnMarginTop), 0.0, 1.0);
                }
                else if (y > h - EdgeFadePixels)
                {
                    edgeAlpha = Math.Clamp((h + DespawnMarginBottom - y) / (EdgeFadePixels + DespawnMarginBottom), 0.0, 1.0);
                }

                double opacity = p.BaseOpacity * edgeAlpha * themeAlphaScale;
                if (opacity <= 0.02)
                    continue;

                double x = ComputePetalPixelX(in p, w, SimulationElapsedSeconds);
                double angle = p.BaseTiltRad +
                               (p.TiltAmplitudeRad * Math.Cos(p.SwayPhase)) +
                               (p.SlowSpinRadPerSec * SimulationElapsedSeconds);

                // Soft 3D foreshortening along one axis as the petal banks in the air
                double tumble = 0.62 + (0.38 * (0.5 + (0.5 * Math.Sin(p.TumblePhase))));
                double sx = p.Scale * tumble;
                double sy = p.Scale;

                double cos = Math.Cos(angle);
                double sin = Math.Sin(angle);
                var transform = new Matrix(
                    sx * cos,
                    sx * sin,
                    -sy * sin,
                    sy * cos,
                    x,
                    y);

                StreamGeometry shape = PetalShapes[p.ShapeIndex];
                using (context.PushTransform(transform))
                using (context.PushOpacity(opacity))
                {
                    context.DrawGeometry(fill, stroke, shape);
                    if (passShade == 0 && (p.ShapeIndex == 0 || p.ShapeIndex == 1))
                    {
                        context.DrawGeometry(null, activeVeinPen, p.ShapeIndex == 0 ? ClassicCleftVein : CuppedBreezeVein);
                    }
                }
            }
        }
    }

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    private static double Frac(double value) => value - Math.Floor(value);
}
