using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Kiro.Interop;
using Kiro.Motion;
using Application = System.Windows.Application;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Panel = System.Windows.Controls.Panel;
using PxRect = System.Drawing.Rectangle;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace Kiro.Controls;

/// <summary>Names match the Glow.* keys in Tokens.xaml (Glow.MistTeal.Core, Glow.Glacier.Bloom, …).</summary>
public enum GlowPreset { MistTeal, Glacier, Lantern, SageFog }

/// <summary>
/// Copilot-Vision-style frame that hugs a monitor (glow drawn inward from the screen edge) or a window
/// (glow drawn outward from its visible frame). Click-through, never activates, and excluded from screen capture.
///
///   overlay.Preset = GlowPreset.Glacier;
///   overlay.WatchWindow(hwnd);          // or overlay.WatchMonitor(bounds)
///   overlay.Begin();                    // fade in 600 ms, breathe on BreathClock, habituate
///   overlay.PlayShutterSweep();         // capture: flash ring + top→bottom scan
///   overlay.End();                      // fade out 350 ms, hide
///
/// Set the orb to LiveCall BEFORE Begin(): the orb restarts BreathClock and this window joins its phase.
/// </summary>
public partial class ScreenBorderOverlay : Window
{
    // ───────────────────────── public surface ─────────────────────────
    public GlowPreset Preset { get => _preset; set { _preset = value; ApplyPreset(); } }

    /// <summary>Physical-pixel bounds of the watched monitor/window (the glow hugs this rect).</summary>
    public PxRect TargetBoundsPx => _target;

    /// <summary>False on Windows 10 builds older than 2004: the glow may then appear in captures; hide it briefly while grabbing.</summary>
    public bool CaptureExcluded { get; private set; }

    /// <summary>The watched window was closed. Switch target or end the call.</summary>
    public event EventHandler? TargetLost;

    public void WatchMonitor(PxRect boundsPx)
    {
        _mode = Mode.Monitor; _hwnd = IntPtr.Zero; _radius = 0; _lost = false;
        _track.Stop();
        SetTarget(boundsPx);
    }

    public void WatchWindow(IntPtr hwnd)
    {
        _mode = Mode.Window; _hwnd = hwnd; _lost = false;
        Track();                                   // seed _target immediately
        if (_running) _track.Start();
    }

    // ───────────────────────── tuning (read from Tokens.xaml, with defaults) ─────────────────────────
    const double WindowRadiusDip = 8;              // Windows 11 corner radius
    const double BandHeight = 82;                  // ScanBand height in XAML

    static readonly (double lo, double hi)[] Stages =
    {
        (0.55, 0.85),      //  0 – 60 s    full breath
        (0.62, 0.78),      // 60 s – 5 min ±8 %  (habituation)
        (0.67, 0.73),      // 5 min +      nearly still
    };

    readonly double _coreW, _coreOpacity, _bloomW, _bloomPeak, _hazeW, _hazePeak;
    double Depth => _coreW + _hazeW;               // how far the glow reaches from the edge

    // ───────────────────────── state ─────────────────────────
    enum Mode { None, Monitor, Window }
    sealed class RingSpec { public Rectangle Shape = null!; public double Offset, Width; }

    readonly List<RingSpec> _all = new(), _core = new(), _bloom = new();
    RingSpec _flash = null!;
    readonly DispatcherTimer _track = new(DispatcherPriority.Background);
    readonly DispatcherTimer _hab = new();
    readonly Stopwatch _watchClock = new();
    Storyboard? _breathSb;
    int _breathToken, _stage;

    GlowPreset _preset = GlowPreset.MistTeal;
    Mode _mode = Mode.None;
    IntPtr _hwnd, _self;
    PxRect _target;
    double _radius, _marginDip;
    bool _running, _ending, _lost, _hiddenByTarget;
    static readonly bool Win11 = Environment.OSVersion.Version.Build >= 22000;
    static bool Reduce => !SystemParameters.ClientAreaAnimation;

    public ScreenBorderOverlay()
    {
        InitializeComponent();

        _coreW = Dbl("Glow.Core.Thickness", 2);
        _coreOpacity = Dbl("Glow.Core.Opacity", 0.70);
        _bloomW = Dbl("Glow.Bloom.Width", 14);
        _bloomPeak = Dbl("Glow.Bloom.PeakOpacity", 0.28);
        _hazeW = Dbl("Glow.Haze.Width", 40);
        _hazePeak = Dbl("Glow.Haze.PeakOpacity", 0.08);

        BuildRings();
        ApplyPreset();

        SourceInitialized += (_, _) =>
        {
            _self = new WindowInteropHelper(this).Handle;
            Native.MakeClickThrough(_self);                         // WS_EX_TRANSPARENT | LAYERED | NOACTIVATE | TOOLWINDOW
            CaptureExcluded = Native.ExcludeFromCapture(_self);     // WDA_EXCLUDEFROMCAPTURE
        };
        SizeChanged += (_, _) => Layout();
        DpiChanged += (_, _) => Reposition();

        _track.Interval = TimeSpan.FromMilliseconds(33);            // ~30 Hz is plenty for frame tracking
        _track.Tick += (_, _) => Track();
        _hab.Interval = TimeSpan.FromSeconds(1);
        _hab.Tick += (_, _) => Habituate();
    }

    // ───────────────────────── lifecycle ─────────────────────────
    public void Begin(bool breathe = true)
    {
        if (_mode == Mode.None)
            throw new InvalidOperationException("Call WatchMonitor() or WatchWindow() before Begin().");

        _ending = false; _lost = false; _hiddenByTarget = false;
        if (_running) return;
        _running = true;

        if (!IsVisible) { Root.Opacity = 0; Show(); }               // SourceInitialized wires click-through + exclusion
        Reposition();
        if (_mode == Mode.Window) _track.Start();

        FadeRoot(1, 600, Ease.Settle);                              // enter: 600 ms decelerate

        if (breathe && !Reduce)
        {
            _watchClock.Restart();
            _stage = 0;
            StartBreathing(Stages[0].lo, Stages[0].hi, 600, instant: true);
            _hab.Start();
        }
        else
        {
            BloomLayer.BeginAnimation(OpacityProperty, null);
            BloomLayer.Opacity = 0.70;                              // static glow (reduce-motion or one-shot flash)
        }
    }

    public void End()
    {
        if (!_running) return;
        _running = false; _ending = true;
        _hab.Stop(); _track.Stop();
        _breathToken++;                                             // cancels any pending ramp → loop handoff

        FadeRoot(0, 350, Ease.Exit, () =>                           // exit: 350 ms accelerate
        {
            if (!_ending) return;                                   // Begin() was called again meanwhile
            _ending = false;
            _breathSb?.Stop(this); _breathSb = null;
            Hide();
        });
    }

    /// <summary>
    ///   0–60 ms     4 px mist ring pops over the core line (snap)
    ///   60–380 ms   2 px scan line + 80 px trail travels top→bottom (snap), 5 % veil
    ///   380–900 ms  everything settles back to the preset colour
    /// Triggers the 900 ms shutter flash + top-to-bottom sweep for explicit one-off captures.
    /// </summary>
    public void PlayShutterSweep()
    {
        if (!_running || _hiddenByTarget) return;

        double ah = ShutterHost.Height;
        var sb = new Storyboard();

        var flash = Frames((0, 0, null), (1, 60, Ease.Snap), (1, 380, null), (0, 900, Ease.Settle));
        Aim(flash, FlashLayer, OpacityProperty);
        sb.Children.Add(flash);

        if (!Reduce)
        {
            var veil = Frames((0, 0, null), (0.05, 60, Ease.Snap), (0.05, 380, null), (0, 900, Ease.Settle));
            Aim(veil, Veil, OpacityProperty);
            sb.Children.Add(veil);

            var bandOpacity = Frames((0, 0, null), (1, 60, null), (1, 370, null), (0, 380, null));
            Aim(bandOpacity, ScanBand, OpacityProperty);
            sb.Children.Add(bandOpacity);

            var bandY = Frames((-BandHeight, 0, null), (-BandHeight, 60, null), (ah, 380, Ease.Snap));
            Aim(bandY, ScanShift, TranslateTransform.YProperty);
            sb.Children.Add(bandY);
        }

        sb.Begin(this);
    }

    // ───────────────────────── rings ─────────────────────────
    void BuildRings()
    {
        CoreLayer.Opacity = _coreOpacity;
        _core.Add(AddRing(CoreLayer, 0, _coreW));

        // One family of rings whose alpha is the SUM of the bloom and haze falloffs (quadratic, sampled at ring centre):
        // continuous from the core line outward — no visible step where bloom ends and haze begins.
        double Falloff(double x) =>
            _bloomPeak * Sq(Math.Max(0, 1 - x / _bloomW)) + _hazePeak * Sq(Math.Max(0, 1 - x / _hazeW));

        void Band(double from, double to, double approxStep)
        {
            if (to <= from) return;
            int n = Math.Max(1, (int)Math.Ceiling((to - from) / approxStep));
            double step = (to - from) / n;
            for (int i = 0; i < n; i++)
            {
                double a = from + i * step;
                var ring = AddRing(BloomLayer, _coreW + a, step + 0.5);   // +0.5 overlap hides anti-aliasing seams
                ring.Shape.Opacity = Falloff(a + step / 2);
                _bloom.Add(ring);
            }
        }
        Band(0, _bloomW, 2);                 // fine steps where the gradient is steep
        Band(_bloomW, _hazeW, 5);            // coarse steps in the faint tail

        _flash = AddRing(FlashLayer, 0, 4);
        _flash.Shape.Stroke = Solid("#EAF3F1");
    }

    RingSpec AddRing(Panel host, double offset, double width)
    {
        var shape = new Rectangle { Fill = null, StrokeThickness = width, IsHitTestVisible = false, SnapsToDevicePixels = false };
        host.Children.Add(shape);
        var spec = new RingSpec { Shape = shape, Offset = offset, Width = width };
        _all.Add(spec);
        return spec;
    }

    void ApplyPreset()
    {
        string name = _preset.ToString();
        var (coreFallback, bloomFallback) = _preset switch
        {
            GlowPreset.Glacier => ("#8CC7D9", "#5E9FB8"),
            GlowPreset.Lantern => ("#E0AE62", "#B98443"),
            GlowPreset.SageFog => ("#A9C3A4", "#7E9C7C"),
            _ => ("#66BEB4", "#4FA39A"),
        };
        var core = new SolidColorBrush(Res($"Glow.{name}.Core", (Color)ColorConverter.ConvertFromString(coreFallback)));
        var bloom = new SolidColorBrush(Res($"Glow.{name}.Bloom", (Color)ColorConverter.ConvertFromString(bloomFallback)));
        core.Freeze(); bloom.Freeze();
        foreach (var r in _core) r.Shape.Stroke = core;
        foreach (var r in _bloom) r.Shape.Stroke = bloom;
    }

    /// <summary>
    /// Anchor = the watched rect inside this window. Monitor mode: rings step INWARD from the anchor edge.
    /// Window mode: the window is inflated by the glow depth and rings step OUTWARD. Corner radii grow/shrink with the offset.
    /// A WPF Rectangle draws its stroke inside its layout bounds, so each ring's layout rect is its outer boundary.
    /// </summary>
    void Layout()
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 1 || h < 1) return;

        double m = _mode == Mode.Window ? _marginDip : 0;
        double ax = m, ay = m, aw = w - 2 * m, ah = h - 2 * m;
        if (aw < 1 || ah < 1) return;
        int dir = _mode == Mode.Window ? -1 : +1;           // +1 inward, −1 outward

        foreach (var s in _all)
        {
            double d = dir > 0 ? s.Offset : s.Offset + s.Width;
            double rw = aw - 2 * dir * d, rh = ah - 2 * dir * d;
            if (rw <= s.Width * 2 || rh <= s.Width * 2) { s.Shape.Visibility = Visibility.Hidden; continue; }

            s.Shape.Visibility = Visibility.Visible;
            Canvas.SetLeft(s.Shape, ax + dir * d);
            Canvas.SetTop(s.Shape, ay + dir * d);
            s.Shape.Width = rw;
            s.Shape.Height = rh;
            s.Shape.RadiusX = s.Shape.RadiusY = Math.Max(0, _radius - dir * (s.Offset + s.Width / 2));
        }

        Canvas.SetLeft(ShutterHost, ax);
        Canvas.SetTop(ShutterHost, ay);
        ShutterHost.Width = aw;
        ShutterHost.Height = ah;
        ShutterHost.Clip = new RectangleGeometry(new Rect(0, 0, aw, ah), _radius, _radius);
        Veil.Width = aw; Veil.Height = ah;
        ScanBand.Width = aw;
        ScanShift.Y = -BandHeight - 10;
    }

    // ───────────────────────── placement + tracking ─────────────────────────
    void SetTarget(PxRect r)
    {
        _target = r;
        Reposition();
    }

    void Reposition()
    {
        if (_self == IntPtr.Zero || _target.IsEmpty) return;

        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int m = _mode == Mode.Window ? (int)Math.Ceiling((Depth + 1) * dpi) : 0;
        _marginDip = m / dpi;

        Native.PlaceTopmost(_self, new PxRect(_target.X - m, _target.Y - m, _target.Width + 2 * m, _target.Height + 2 * m));
        Layout();                                           // SizeChanged re-runs it once WPF has applied the new size
    }

    void Track()
    {
        if (_mode != Mode.Window) return;

        if (!Native.Exists(_hwnd))
        {
            if (_lost) return;
            _lost = true;
            _track.Stop();
            TargetLost?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (Native.Minimized(_hwnd)) { SetHidden(true); return; }
        if (!Native.GetFrameBounds(_hwnd, out var r) || r.Width <= 0 || r.Height <= 0) return;
        SetHidden(false);

        bool fullscreen = r == Native.MonitorBoundsOf(_hwnd);
        double radius = Win11 && !Native.Maximized(_hwnd) && !fullscreen ? WindowRadiusDip : 0;

        if (r != _target || radius != _radius)
        {
            _radius = radius;
            SetTarget(r);
        }
    }

    void SetHidden(bool hide)
    {
        if (hide == _hiddenByTarget || _ending || !_running) return;
        _hiddenByTarget = hide;
        if (hide) FadeRoot(0, 150, Ease.Exit); else FadeRoot(1, 300, Ease.Settle);
    }

    // ───────────────────────── breathing + habituation ─────────────────────────
    /// <summary>
    /// Eases the bloom to where the shared clock will be after <paramref name="leadMs"/>, then hands over to the
    /// phase-locked loop — so changing amplitude never pops. Loop runs at 20 fps: a 4.4 s opacity fade doesn't need more,
    /// and every frame of a layered window is a full-window copy.
    /// </summary>
    void StartBreathing(double lo, double hi, double leadMs, bool instant)
    {
        double from = BloomLayer.Opacity;                           // read before stopping the running loop
        _breathSb?.Stop(this); _breathSb = null;
        int token = ++_breathToken;

        var lead = TimeSpan.FromMilliseconds(leadMs);
        double target = BreathValue(lo, hi, lead);
        if (instant) from = target;

        BloomLayer.BeginAnimation(OpacityProperty, null);
        BloomLayer.Opacity = target;
        if (Reduce) return;

        var ramp = new DoubleAnimation(from, target, lead) { EasingFunction = Ease.Settle, FillBehavior = FillBehavior.Stop };
        ramp.Completed += (_, _) => { if (token == _breathToken && _running) RunBreathLoop(lo, hi); };
        BloomLayer.BeginAnimation(OpacityProperty, ramp);
    }

    void RunBreathLoop(double lo, double hi)
    {
        var anim = BreathClock.Create(lo, hi);                      // same 4.4 s asymmetric clock as the orb
        var sb = new Storyboard();
        Timeline.SetDesiredFrameRate(sb, 20);
        Aim(anim, BloomLayer, OpacityProperty);
        sb.Children.Add(anim);
        sb.Begin(this, true);
        _breathSb = sb;
    }

    static double BreathValue(double lo, double hi, TimeSpan startsIn)
    {
        double phase = (-BreathClock.PhaseOffset(startsIn)).TotalMilliseconds;
        double inhale = BreathClock.Inhale.TotalMilliseconds, period = BreathClock.Period.TotalMilliseconds;
        return phase < inhale
            ? lo + (hi - lo) * Ease.Breathe.Ease(phase / inhale)
            : hi - (hi - lo) * Ease.Breathe.Ease((phase - inhale) / (period - inhale));
    }

    /// <summary>
    /// Anti-fatigue: full breath for the first minute, ±8 % until 5 minutes, then nearly still.
    /// The period stays locked at 4.4 s (not stretched to 6 s) so the orb, capsule dot and frame keep one shared phase.
    /// </summary>
    void Habituate()
    {
        var t = _watchClock.Elapsed;
        int stage = t >= TimeSpan.FromMinutes(5) ? 2 : t >= TimeSpan.FromSeconds(60) ? 1 : 0;
        if (stage == _stage) return;
        _stage = stage;
        StartBreathing(Stages[stage].lo, Stages[stage].hi, 800, instant: false);
    }

    // ───────────────────────── helpers ─────────────────────────
    void FadeRoot(double to, double ms, IEasingFunction ease, Action? done = null)
    {
        double from = Root.Opacity;
        Root.Opacity = to;
        if (Reduce || ms <= 0 || Math.Abs(from - to) < 1e-3)
        {
            Root.BeginAnimation(OpacityProperty, null);
            done?.Invoke();
            return;
        }
        var a = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        if (done is not null) a.Completed += (_, _) => done();
        Root.BeginAnimation(OpacityProperty, a);
    }

    static void Aim(Timeline t, DependencyObject target, DependencyProperty prop)
    {
        Storyboard.SetTarget(t, target);
        Storyboard.SetTargetProperty(t, new PropertyPath(prop));
    }

    static DoubleAnimationUsingKeyFrames Frames(params (double v, double atMs, IEasingFunction? e)[] f)
    {
        var a = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        foreach (var k in f)
            a.KeyFrames.Add(new EasingDoubleKeyFrame(k.v, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(k.atMs)), k.e));
        return a;
    }

    static double Sq(double v) => v * v;
    static double Dbl(string key, double fallback) => Application.Current?.TryFindResource(key) is double d ? d : fallback;
    static Color Res(string key, Color fallback) => Application.Current?.TryFindResource(key) is Color c ? c : fallback;
    static SolidColorBrush Solid(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
}
