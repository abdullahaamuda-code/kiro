using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Kiro.Interop;
using Kiro.Motion;
using PxRect = System.Drawing.Rectangle;

namespace Kiro.Controls;

/// <summary>
/// Floating call capsule. Non-activating (focus stays in the watched app), draggable, excluded from screen capture,
/// rests at 40 % opacity and returns to 100 % on hover.
///
///   capsule.MuteChanged   += (_, muted)  => mic.Muted = muted;
///   capsule.TargetPicked  += (_, target) => coordinator.Switch(target);
///   capsule.EndRequested  += (_, _)      => coordinator.End();
///   capsule.SetMicLevel(rms01);           // call ~30 Hz from your audio capture (any thread)
/// </summary>
public partial class LiveCallCapsule : Window
{
    public event EventHandler<bool>? MuteChanged;
    public event EventHandler<ScreenTarget>? TargetPicked;
    public event EventHandler? EndRequested;

    public bool IsMuted { get; private set; }

    IntPtr _hwnd;
    PxRect? _pendingMonitor;
    ScreenTarget? _current;
    bool _hovered, _pickerOpen;
    double _level;
    DateTime _startedAt;
    Storyboard? _dotSb;
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(3) };

    static bool Reduce => !SystemParameters.ClientAreaAnimation;

    public LiveCallCapsule()
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeNoActivate(_hwnd);
            Native.ExcludeFromCapture(_hwnd);          // never appears in what Kiro sees or in screen-shares
        };

        Loaded += (_, _) =>
        {
            if (_pendingMonitor is { } m) PositionTopCenter(m);
            ArmIdleFade();
        };

        // Hover/drag only on the pill itself (the shadow margin is just empty window area).
        Pill.MouseEnter += (_, _) => { _hovered = true; _idle.Stop(); FadeTo(1, 160, Ease.Settle); };
        Pill.MouseLeave += (_, _) => { _hovered = false; ArmIdleFade(); };
        Pill.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                try { DragMove(); } catch (InvalidOperationException) { }
        };

        _idle.Tick += (_, _) => { _idle.Stop(); if (!_hovered && !_pickerOpen) FadeTo(0.4, 350, Ease.Exit); };
        _clock.Tick += (_, _) => UpdateTimer();
        DpiChanged += (_, _) => { if (_lastMonitor is { } m) PositionTopCenter(m); };
    }

    // ───────────────────────── call lifecycle ─────────────────────────
    public void StartCall()
    {
        _startedAt = DateTime.UtcNow;
        UpdateTimer();
        _clock.Start();

        // The watching dot breathes on the same clock as the orb and the screen border.
        _dotSb?.Stop(this);
        if (!Reduce)
        {
            var a = BreathClock.Create(0.45, 1.0);
            Storyboard.SetTarget(a, WatchDot);
            Storyboard.SetTargetProperty(a, new PropertyPath(OpacityProperty));
            var sb = new Storyboard();
            Timeline.SetDesiredFrameRate(sb, 20);
            sb.Children.Add(a);
            sb.Begin(this, true);
            _dotSb = sb;
        }
        FadeTo(1, 160, Ease.Settle);
        SetCallStatus("Watching");
        ArmIdleFade();
    }

    public void StopCall()
    {
        _clock.Stop(); _idle.Stop();
        _dotSb?.Stop(this); _dotSb = null;
        SetMicLevel(0);
    }

    public void SetCurrentTarget(ScreenTarget target)
    {
        _current = target;
        ScreenButton.ToolTip = $"Watching: {target.Label}";
    }

    public void SetCallStatus(string status)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetCallStatus(status));
            return;
        }

        var normalized = IsMuted && status is not ("Speaking" or "Thinking" or "Transcribing...")
            ? "Muted"
            : status;
        StatusText.Text = normalized;

        var brushKey = normalized switch
        {
            "Listening" => "Brush.Status.Success",
            "Speaking" => "Brush.Status.Speaking",
            "Thinking" or "Transcribing..." or "Preparing voice..." => "Brush.Status.Warning",
            "Muted" => "Brush.Status.Error",
            _ => "Brush.Status.Watching"
        };
        WatchDot.SetResourceReference(Shape.FillProperty, brushKey);
        WatchDot.ToolTip = $"Call status: {normalized}";
    }

    // ───────────────────────── placement ─────────────────────────
    PxRect? _lastMonitor;

    /// <summary>Centre the pill horizontally on the monitor, 12 DIP below its top edge. Safe to call before Show().</summary>
    public void PositionTopCenter(PxRect monitorPx)
    {
        _lastMonitor = monitorPx;
        if (_hwnd == IntPtr.Zero || !IsLoaded) { _pendingMonitor = monitorPx; return; }

        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int w = (int)Math.Ceiling(ActualWidth * dpi);
        // Root top margin is 12 DIP, so the window top == monitor top puts the pill 12 DIP down.
        Native.MoveTopmost(_hwnd, monitorPx.X + (monitorPx.Width - w) / 2, monitorPx.Y);
    }

    // ───────────────────────── mic ─────────────────────────
    public void ToggleMute() => Mic_Click(MicButton, new RoutedEventArgs());

    public void SetMuted(bool muted, bool raiseEvent = true)
    {
        if (IsMuted == muted)
        {
            return;
        }

        IsMuted = muted;
        MuteSlash.Visibility = IsMuted ? Visibility.Visible : Visibility.Collapsed;
        MicIcon.SetResourceReference(Shape.StrokeProperty, IsMuted ? "Brush.Status.Error" : "Brush.Text.Primary");
        MicButton.ToolTip = IsMuted ? "Unmute microphone" : "Mute microphone";
        if (IsMuted) SetMicLevel(0);
        SetCallStatus(IsMuted ? "Muted" : "Watching");
        if (raiseEvent)
        {
            MuteChanged?.Invoke(this, IsMuted);
        }
    }

    void Mic_Click(object sender, RoutedEventArgs e) => SetMuted(!IsMuted, raiseEvent: true);

    /// <summary>Input level 0..1 (RMS). Fast attack, ~85 % per-call decay → the ring breathes with your voice.</summary>
    public void SetMicLevel(double level)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetMicLevel(level)); return; }
        _level = IsMuted ? 0 : Math.Max(Math.Clamp(level, 0, 1), _level * 0.85);
        LevelRing.Opacity = Math.Min(1, _level * 1.2);
        double s = 1 + 0.22 * _level;
        LevelScale.ScaleX = LevelScale.ScaleY = s;
    }

    // ───────────────────────── screen target ─────────────────────────
    void Screen_Click(object sender, RoutedEventArgs e)
    {
        if (_pickerOpen) return;
        _pickerOpen = true;
        FadeTo(1, 120, Ease.Settle);

        var picker = new TargetPickerWindow(ScreenTargets.Enumerate(), _current);
        picker.Picked += (_, target) => { SetCurrentTarget(target); TargetPicked?.Invoke(this, target); };
        picker.Closed += (_, _) => { _pickerOpen = false; ArmIdleFade(); };
        picker.ShowBelow(ScreenButton);
    }

    void End_Click(object sender, RoutedEventArgs e) => EndRequested?.Invoke(this, EventArgs.Empty);

    // ───────────────────────── small helpers ─────────────────────────
    void UpdateTimer()
    {
        var t = DateTime.UtcNow - _startedAt;
        TimerText.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    void ArmIdleFade()
    {
        _idle.Stop();
        if (!_hovered && !_pickerOpen) _idle.Start();
    }

    void FadeTo(double to, double ms, IEasingFunction ease)
    {
        double from = Root.Opacity;
        Root.Opacity = to;
        if (Reduce || Math.Abs(from - to) < 1e-3) { Root.BeginAnimation(OpacityProperty, null); return; }
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });
    }
}
