using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Desktop.Themes;
using Color = System.Windows.Media.Color;
using UserControl = System.Windows.Controls.UserControl;

namespace PersonalPcAgent.Desktop.Controls;

public enum PresenceVisualMode
{
    Idle,
    Listening,
    Thinking,
    Searching,
    ReadingPage,
    Working,
    Verifying,
    Speaking,
    AwaitingApproval,
    CapturingScreen,
    Error
}

public static class PresenceVisualModeHelper
{
    public static PresenceVisualMode FromRuntimeAndStage(AgentRuntimeState state, string? stageText)
    {
        if (state is not (AgentRuntimeState.Idle or AgentRuntimeState.Offline or AgentRuntimeState.Error
            or AgentRuntimeState.AwaitingApproval or AgentRuntimeState.Speaking or AgentRuntimeState.Listening)
            && !string.IsNullOrWhiteSpace(stageText))
        {
            if (stageText.StartsWith("Searching", StringComparison.OrdinalIgnoreCase))
                return PresenceVisualMode.Searching;
            if (stageText.StartsWith("Reading", StringComparison.OrdinalIgnoreCase))
                return PresenceVisualMode.ReadingPage;
            if (stageText.StartsWith("Capturing", StringComparison.OrdinalIgnoreCase))
                return PresenceVisualMode.CapturingScreen;
            if (stageText.StartsWith("Reviewing", StringComparison.OrdinalIgnoreCase) ||
                stageText.StartsWith("Synthesizing", StringComparison.OrdinalIgnoreCase))
                return PresenceVisualMode.ReadingPage;
        }

        return state switch
        {
            AgentRuntimeState.Listening => PresenceVisualMode.Listening,
            AgentRuntimeState.Transcribing or AgentRuntimeState.Interpreting or AgentRuntimeState.Planning => PresenceVisualMode.Thinking,
            AgentRuntimeState.Executing => PresenceVisualMode.Working,
            AgentRuntimeState.Verifying => PresenceVisualMode.Working,
            AgentRuntimeState.Speaking => PresenceVisualMode.Speaking,
            AgentRuntimeState.AwaitingApproval => PresenceVisualMode.AwaitingApproval,
            AgentRuntimeState.Error or AgentRuntimeState.Offline => PresenceVisualMode.Error,
            _ => PresenceVisualMode.Idle
        };
    }
}

public enum AgentCharacterStyle
{
    Bot,
    Wisp,
    Orb
}

/// <summary>
/// Expressive Kiro vector companion with distinct visual silhouettes per state.
/// Stops all animations in Idle mode so idle CPU usage stays at 0%.
/// </summary>
public partial class AgentCharacterControl : UserControl
{
    private Storyboard? _activeStoryboard;
    private PresenceVisualMode _currentMode = PresenceVisualMode.Idle;
    private PresenceVisualMode? _pendingMode;
    private DateTime _modeEnteredUtc = DateTime.MinValue;
    private System.Windows.Threading.DispatcherTimer? _modeHoldTimer;
    private AgentCharacterStyle _style = AgentCharacterStyle.Bot;

    private bool _renderLoopHooked;
    private DateTime _lastRenderUtc = DateTime.UtcNow;
    private DateTime _lastAudioFrameUtc = DateTime.MinValue;
    private readonly SpringAnimator[] _barSprings =
    [
        new(0.22, 320, 20),
        new(0.32, 340, 20),
        new(0.45, 360, 20),
        new(0.32, 340, 20),
        new(0.22, 320, 20)
    ];
    private readonly SpringAnimator[] _micDotSprings =
    [
        new(1.0, 260, 18),
        new(1.0, 290, 18),
        new(1.0, 260, 18)
    ];
    private readonly SpringAnimator _energySpring = new(0.0, 180, 16);

    public AgentCharacterControl()
    {
        InitializeComponent();
        Unloaded += (_, _) => DetachRenderLoop();
        ApplyVisualMode(PresenceVisualMode.Idle);
    }

    public PresenceVisualMode CurrentMode => _currentMode;
    public AgentCharacterStyle CharacterStyle => _style;

    public void SetStyle(AgentCharacterStyle style)
    {
        _style = AgentCharacterStyle.Bot;
        ApplyVisualMode(_currentMode);
    }

    public void SetStyleByName(string? name) => SetStyle(AgentCharacterStyle.Bot);

    public void UpdateAudioReactiveBands(float[] bands)
    {
        if (_currentMode != PresenceVisualMode.Speaking || bands is null || bands.Length < 5)
        {
            return;
        }

        _lastAudioFrameUtc = DateTime.UtcNow;
        double sum = 0;
        for (var i = 0; i < 5; i++)
        {
            var clamped = Math.Clamp(bands[i], 0f, 1f);
            _barSprings[i].Target = 0.16 + clamped * 0.94;
            sum += clamped;
        }
        _energySpring.Target = sum / 5.0;
    }

    public void UpdateListeningAudioBands(float[] bands)
    {
        if (_currentMode != PresenceVisualMode.Listening || bands is null || bands.Length < 5)
        {
            return;
        }

        _lastAudioFrameUtc = DateTime.UtcNow;
        var avg = (bands[0] + bands[1] + bands[2] + bands[3] + bands[4]) / 5.0;
        _micDotSprings[0].Target = 0.85 + Math.Clamp((bands[0] + bands[1]) / 2.0, 0, 1) * 1.25;
        _micDotSprings[1].Target = 0.90 + Math.Clamp(bands[2], 0, 1) * 1.55;
        _micDotSprings[2].Target = 0.85 + Math.Clamp((bands[3] + bands[4]) / 2.0, 0, 1) * 1.25;
        _energySpring.Target = Math.Clamp(avg, 0, 1);
    }

    public void SetRuntimeState(AgentRuntimeState state) =>
        ApplyVisualMode(PresenceVisualModeHelper.FromRuntimeAndStage(state, null));

    public void ApplyVisualMode(PresenceVisualMode mode)
    {
        if (_currentMode == mode && (_activeStoryboard is not null || mode == PresenceVisualMode.Idle))
        {
            _pendingMode = null;
            return;
        }

        // Give transient action animations (camera shutter, search radar, reading, working, verifying)
        // a brief minimum hold so fast tools don't flash invisibly.
        var isImmediate = mode is PresenceVisualMode.Error or PresenceVisualMode.AwaitingApproval
            or PresenceVisualMode.Listening or PresenceVisualMode.Speaking;
        var currentIsTransient = _currentMode is PresenceVisualMode.CapturingScreen or PresenceVisualMode.Searching
            or PresenceVisualMode.ReadingPage or PresenceVisualMode.Working or PresenceVisualMode.Verifying;

        if (!isImmediate && currentIsTransient)
        {
            var minHoldMs = _currentMode == PresenceVisualMode.CapturingScreen ? 650 : 480;
            var elapsedMs = (DateTime.UtcNow - _modeEnteredUtc).TotalMilliseconds;
            if (elapsedMs < minHoldMs)
            {
                _pendingMode = mode;
                if (_modeHoldTimer is null)
                {
                    _modeHoldTimer = new System.Windows.Threading.DispatcherTimer();
                    _modeHoldTimer.Tick += (_, _) =>
                    {
                        _modeHoldTimer.Stop();
                        if (_pendingMode is { } next)
                        {
                            _pendingMode = null;
                            ApplyVisualModeNow(next);
                        }
                    };
                }
                _modeHoldTimer.Stop();
                _modeHoldTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(40, minHoldMs - elapsedMs));
                _modeHoldTimer.Start();
                return;
            }
        }

        _modeHoldTimer?.Stop();
        _pendingMode = null;
        ApplyVisualModeNow(mode);
    }

    private void ApplyVisualModeNow(PresenceVisualMode mode)
    {
        _currentMode = mode;
        _modeEnteredUtc = DateTime.UtcNow;
        StopActiveAnimation();
        ResetTransforms();

        var accentColor = Color.FromRgb(0x4F, 0xA3, 0x9A);
        var brightAccent = Color.FromRgb(0x66, 0xBE, 0xB4);
        var searchBlueTeal = Color.FromRgb(0x5B, 0xB8, 0xD9);
        var amberColor = Color.FromRgb(0xD9, 0x9B, 0x4E);
        var coralColor = Color.FromRgb(0xD4, 0x6A, 0x6A);

        NormalEyesPanel.Visibility = Visibility.Visible;
        NormalEyesPanel.Opacity = 1.0;
        FocusedBrowsPanel.Visibility = Visibility.Collapsed;
        VerifiedCheckPath.Visibility = Visibility.Collapsed;
        CameraLensPanel.Visibility = Visibility.Collapsed;
        ErrorEyesPanel.Visibility = Visibility.Collapsed;
        IdleMouthLine.Visibility = Visibility.Collapsed;
        ThinkDotsPanel.Visibility = Visibility.Collapsed;
        ListenMeterPanel.Visibility = Visibility.Collapsed;
        ReadingLinesPanel.Visibility = Visibility.Collapsed;
        SpeakBarsPanel.Visibility = Visibility.Collapsed;
        StatusBadge.Visibility = Visibility.Collapsed;

        ScanBeam.Opacity = 0;
        ViewfinderPanel.Opacity = 0;
        OuterHalo.Opacity = 0;
        RippleRing1.Opacity = 0;
        RippleRing2.Opacity = 0;
        ListenWaveLeft.Opacity = 0;
        ListenWaveRight.Opacity = 0;
        WorkArc.Opacity = 0;

        switch (mode)
        {
            case PresenceVisualMode.Idle:
                // Friendly calm rounded eyes with soft glint + gentle smile, zero running CPU animations
                SetEyeAppearance(brightAccent, width: 9.0, height: 8.5, cornerRadius: 4.2, showGlint: true);
                NormalEyesPanel.Opacity = 0.92;
                IdleMouthLine.Visibility = Visibility.Visible;
                SetAccentTrim(accentColor, opacity: 0.55);
                Visor.BorderBrush = new SolidColorBrush(Color.FromRgb(0x36, 0x44, 0x56));
                break;

            case PresenceVisualMode.Listening:
                // Wide bright alert eyes + outer acoustic arcs + real mic-reactive bottom dots
                SetEyeAppearance(brightAccent, width: 10.0, height: 12.0, cornerRadius: 5.0, showGlint: true);
                SetAccentTrim(brightAccent, opacity: 1.0);
                Visor.BorderBrush = new SolidColorBrush(brightAccent);
                ListenMeterPanel.Visibility = Visibility.Visible;
                ListenWaveLeft.Opacity = 0.75;
                ListenWaveRight.Opacity = 0.75;
                OuterHalo.Stroke = new SolidColorBrush(brightAccent);
                StartListeningAnimation(brightAccent);
                break;

            case PresenceVisualMode.Thinking:
                // Clean symmetrical thoughtful eyes + animated • • • thought pips + gentle float
                SetEyeAppearance(brightAccent, width: 9.5, height: 7.5, cornerRadius: 3.75, showGlint: true);
                NormalEyesPanel.Opacity = 1.0;
                PodTilt.Angle = 0;
                ThinkDotsPanel.Visibility = Visibility.Visible;
                SetAccentTrim(accentColor, opacity: 0.9);
                Visor.BorderBrush = new SolidColorBrush(brightAccent);
                OuterHalo.Stroke = new SolidColorBrush(accentColor);
                StartThinkingAnimation();
                break;

            case PresenceVisualMode.Searching:
                // Focused radar scan: determined brows + bright cyan-teal radar ring + sweeping scan beam
                SetEyeAppearance(searchBlueTeal, width: 11.0, height: 6.5, cornerRadius: 3.2, showGlint: true);
                FocusedBrowsPanel.Visibility = Visibility.Visible;
                SetAccentTrim(searchBlueTeal, opacity: 1.0);
                Visor.BorderBrush = new SolidColorBrush(searchBlueTeal);
                WorkArc.Stroke = new SolidColorBrush(searchBlueTeal);
                WorkArc.Opacity = 0.95;
                ScanBeam.Opacity = 0.85;
                StartSearchingAnimation();
                break;

            case PresenceVisualMode.ReadingPage:
                // Distinct document text lines visible inside visor + narrow focused eyes scanning line by line
                SetEyeAppearance(brightAccent, width: 10.5, height: 5.5, cornerRadius: 2.8, showGlint: true);
                ReadingLinesPanel.Visibility = Visibility.Visible;
                SetAccentTrim(accentColor, opacity: 0.95);
                Visor.BorderBrush = new SolidColorBrush(brightAccent);
                ScanBeam.Opacity = 0.95;
                OuterHalo.Stroke = new SolidColorBrush(accentColor);
                OuterHalo.Opacity = 0.42;
                StartReadingPageAnimation();
                break;

            case PresenceVisualMode.Working:
                // Focused determined brows + crisp rotating dual progress arcs
                SetEyeAppearance(brightAccent, width: 10.5, height: 6.5, cornerRadius: 3.25, showGlint: true);
                FocusedBrowsPanel.Visibility = Visibility.Visible;
                SetAccentTrim(brightAccent, opacity: 1.0);
                Visor.BorderBrush = new SolidColorBrush(brightAccent);
                WorkArc.Stroke = new SolidColorBrush(brightAccent);
                WorkArc.Opacity = 0.95;
                StartWorkingAnimation();
                break;

            case PresenceVisualMode.Verifying:
                // Crisp verification checkmark glyph inside visor + emerald halo pulse
                NormalEyesPanel.Visibility = Visibility.Collapsed;
                VerifiedCheckPath.Visibility = Visibility.Visible;
                SetAccentTrim(brightAccent, opacity: 1.0);
                Visor.BorderBrush = new SolidColorBrush(brightAccent);
                OuterHalo.Stroke = new SolidColorBrush(brightAccent);
                StartVerifyingAnimation();
                break;

            case PresenceVisualMode.CapturingScreen:
                // Camera iris inside visor + bright viewfinder corner brackets
                NormalEyesPanel.Visibility = Visibility.Collapsed;
                CameraLensPanel.Visibility = Visibility.Visible;
                ViewfinderPanel.Opacity = 0.95;
                SetAccentTrim(brightAccent, opacity: 1.0);
                Visor.BorderBrush = new SolidColorBrush(brightAccent);
                OuterHalo.Stroke = new SolidColorBrush(brightAccent);
                OuterHalo.Opacity = 0.4;
                StartCapturingAnimation();
                break;

            case PresenceVisualMode.Speaking:
                // Real-time PCM audio-reactive equalizer mouth + expressive blinking eyes
                SetEyeAppearance(brightAccent, width: 9.5, height: 9.5, cornerRadius: 4.75, showGlint: true);
                SetAccentTrim(brightAccent, opacity: 1.0);
                Visor.BorderBrush = new SolidColorBrush(brightAccent);
                SpeakBarsPanel.Visibility = Visibility.Visible;
                OuterHalo.Stroke = new SolidColorBrush(brightAccent);
                StartSpeakingAnimation();
                break;

            case PresenceVisualMode.AwaitingApproval:
                // Warm amber expectant look + tilt + '?' attention badge
                SetEyeAppearance(amberColor, width: 10.5, height: 11.5, cornerRadius: 5.0, showGlint: true);
                PodTilt.Angle = -4.5;
                SetAccentTrim(amberColor, opacity: 1.0);
                Visor.BorderBrush = new SolidColorBrush(amberColor);
                OuterHalo.Stroke = new SolidColorBrush(amberColor);
                OuterHalo.Opacity = 0.78;
                StatusBadge.Background = new SolidColorBrush(amberColor);
                StatusBadgeText.Text = "?";
                StatusBadge.Visibility = Visibility.Visible;
                StartApprovalPulseAnimation();
                break;

            case PresenceVisualMode.Error:
                // Sad slanted '× ×' + downturned curved frown + tilted body + coral '!'
                NormalEyesPanel.Visibility = Visibility.Collapsed;
                ErrorEyesPanel.Visibility = Visibility.Visible;
                SetAccentTrim(coralColor, opacity: 0.95);
                Visor.BorderBrush = new SolidColorBrush(coralColor);
                OuterHalo.Stroke = new SolidColorBrush(coralColor);
                OuterHalo.Opacity = 0.52;
                PodTilt.Angle = 7;
                StatusBadge.Background = new SolidColorBrush(coralColor);
                StatusBadgeText.Text = "!";
                StatusBadge.Visibility = Visibility.Visible;
                break;
        }
    }

    private void SetAsymmetricThinkingEyes(Color color)
    {
        var brush = new SolidColorBrush(color);
        LeftEye.Background = brush;
        RightEye.Background = brush;
        LeftEye.Width = 10.0;
        LeftEye.Height = 11.5;
        LeftEye.CornerRadius = new CornerRadius(5.0);
        RightEye.Width = 11.0;
        RightEye.Height = 5.0;
        RightEye.CornerRadius = new CornerRadius(2.5);
        LeftGlint.Visibility = Visibility.Visible;
        RightGlint.Visibility = Visibility.Collapsed;
    }

    private void SetEyeAppearance(Color color, double width, double height, double cornerRadius, bool showGlint)
    {
        var brush = new SolidColorBrush(color);
        LeftEye.Background = brush;
        RightEye.Background = brush;
        LeftEye.Width = width;
        RightEye.Width = width;
        LeftEye.Height = height;
        RightEye.Height = height;
        LeftEye.CornerRadius = new CornerRadius(cornerRadius);
        RightEye.CornerRadius = new CornerRadius(cornerRadius);
        LeftGlint.Visibility = showGlint ? Visibility.Visible : Visibility.Collapsed;
        RightGlint.Visibility = showGlint ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetAccentTrim(Color color, double opacity)
    {
        var brush = new SolidColorBrush(color);
        LeftEarGlow.Background = brush;
        RightEarGlow.Background = brush;
        LeftEarGlow.Opacity = opacity;
        RightEarGlow.Opacity = opacity;
    }

    private void StopActiveAnimation()
    {
        DetachRenderLoop();
        if (_activeStoryboard is not null)
        {
            _activeStoryboard.Stop(this);
            _activeStoryboard = null;
        }
    }

    private void AttachRenderLoop()
    {
        if (!_renderLoopHooked)
        {
            _renderLoopHooked = true;
            _lastRenderUtc = DateTime.UtcNow;
            CompositionTarget.Rendering += OnAudioReactiveRendering;
        }
    }

    private void DetachRenderLoop()
    {
        if (_renderLoopHooked)
        {
            _renderLoopHooked = false;
            CompositionTarget.Rendering -= OnAudioReactiveRendering;
        }
    }

    private void OnAudioReactiveRendering(object? sender, EventArgs e)
    {
        if (_currentMode != PresenceVisualMode.Speaking && _currentMode != PresenceVisualMode.Listening)
        {
            DetachRenderLoop();
            return;
        }

        var now = DateTime.UtcNow;
        var dt = (now - _lastRenderUtc).TotalSeconds;
        _lastRenderUtc = now;

        if (_currentMode == PresenceVisualMode.Listening)
        {
            if ((now - _lastAudioFrameUtc).TotalMilliseconds > 160)
            {
                _micDotSprings[0].Target = 0.85;
                _micDotSprings[1].Target = 0.90;
                _micDotSprings[2].Target = 0.85;
                _energySpring.Target = 0.05;
            }

            var d1 = Math.Clamp(_micDotSprings[0].Update(dt), 0.7, 2.2);
            var d2 = Math.Clamp(_micDotSprings[1].Update(dt), 0.7, 2.4);
            var d3 = Math.Clamp(_micDotSprings[2].Update(dt), 0.7, 2.2);
            ListenDot1Scale.ScaleX = d1; ListenDot1Scale.ScaleY = d1;
            ListenDot2Scale.ScaleX = d2; ListenDot2Scale.ScaleY = d2;
            ListenDot3Scale.ScaleX = d3; ListenDot3Scale.ScaleY = d3;

            var micEnergy = Math.Clamp(_energySpring.Update(dt), 0.0, 1.0);
            ListenDot1.Opacity = 0.35 + micEnergy * 0.65;
            ListenDot2.Opacity = 0.45 + micEnergy * 0.55;
            ListenDot3.Opacity = 0.35 + micEnergy * 0.65;

            ListenWaveLeft.Opacity = 0.28 + micEnergy * 0.72;
            ListenWaveRight.Opacity = 0.28 + micEnergy * 0.72;
            OuterHalo.Opacity = 0.16 + micEnergy * 0.72;
            HaloScale.ScaleX = 0.96 + micEnergy * 0.18;
            HaloScale.ScaleY = 0.96 + micEnergy * 0.18;
            LeftEarGlow.Opacity = 0.5 + micEnergy * 0.5;
            RightEarGlow.Opacity = 0.5 + micEnergy * 0.5;
            PodOffset.Y = -micEnergy * 3.0;
            PodScale.ScaleX = 1.0 + micEnergy * 0.04;
            PodScale.ScaleY = 1.0 + micEnergy * 0.04;
            return;
        }

        if ((now - _lastAudioFrameUtc).TotalMilliseconds > 180)
        {
            var t = now.TimeOfDay.TotalSeconds;
            for (var i = 0; i < 5; i++)
            {
                _barSprings[i].Target = 0.25 + 0.45 * Math.Abs(Math.Sin(t * (4.8 + i * 0.9) + i * 0.8));
            }
            _energySpring.Target = 0.45 + 0.25 * Math.Sin(t * 5.0);
        }

        SpeakBar1Scale.ScaleY = Math.Max(0.14, _barSprings[0].Update(dt));
        SpeakBar2Scale.ScaleY = Math.Max(0.14, _barSprings[1].Update(dt));
        SpeakBar3Scale.ScaleY = Math.Max(0.14, _barSprings[2].Update(dt));
        SpeakBar4Scale.ScaleY = Math.Max(0.14, _barSprings[3].Update(dt));
        SpeakBar5Scale.ScaleY = Math.Max(0.14, _barSprings[4].Update(dt));

        var energy = Math.Clamp(_energySpring.Update(dt), 0.0, 1.0);
        OuterHalo.Opacity = 0.15 + energy * 0.65;
        HaloScale.ScaleX = 0.96 + energy * 0.14;
        HaloScale.ScaleY = 0.96 + energy * 0.14;

        PodOffset.Y = -energy * 3.5;
        PodTilt.Angle = (energy - 0.35) * 4.5;
        ShadowScale.ScaleX = 1.0 - energy * 0.12;
    }

    private void ResetTransforms()
    {
        HaloScale.ScaleX = 1; HaloScale.ScaleY = 1;
        Ripple1Scale.ScaleX = 1; Ripple1Scale.ScaleY = 1;
        Ripple2Scale.ScaleX = 1; Ripple2Scale.ScaleY = 1;
        WorkArcRotate.Angle = 0;
        ScanBeamY.Y = 2;
        PodScale.ScaleX = 1; PodScale.ScaleY = 1;
        PodTilt.Angle = 0;
        PodOffset.X = 0; PodOffset.Y = 0;
        EyeBlinkScale.ScaleY = 1;
        EyeGazeOffset.X = 0; EyeGazeOffset.Y = 0;
        ShadowScale.ScaleX = 1;
        ListenDot1Scale.ScaleX = 1; ListenDot1Scale.ScaleY = 1;
        ListenDot2Scale.ScaleX = 1; ListenDot2Scale.ScaleY = 1;
        ListenDot3Scale.ScaleX = 1; ListenDot3Scale.ScaleY = 1;
        ThinkDot1.Opacity = 0.35; ThinkDot2.Opacity = 0.35; ThinkDot3.Opacity = 0.35;
    }

    private void StartListeningAnimation(Color color)
    {
        foreach (var s in _micDotSprings) s.Reset(0.9);
        _energySpring.Reset(0.05);
        _lastAudioFrameUtc = DateTime.MinValue;
        AttachRenderLoop();

        var brush = new SolidColorBrush(color);
        RippleRing1.Stroke = brush;
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        AddRipple(sb, RippleRing1, "ScaleX", "ScaleY", beginMs: 0);
        _activeStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private static void AddRipple(Storyboard sb, DependencyObject target, string sxProp, string syProp, int beginMs)
    {
        var begin = TimeSpan.FromMilliseconds(beginMs);
        var dur = TimeSpan.FromMilliseconds(1250);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var op = new DoubleAnimation(0.65, 0.0, dur) { BeginTime = begin, EasingFunction = ease };
        Storyboard.SetTarget(op, target);
        Storyboard.SetTargetProperty(op, new PropertyPath(OpacityProperty));
        sb.Children.Add(op);

        var sx = new DoubleAnimation(0.88, 1.28, dur) { BeginTime = begin, EasingFunction = ease };
        Storyboard.SetTarget(sx, target);
        Storyboard.SetTargetProperty(sx, new PropertyPath($"RenderTransform.{sxProp}"));
        sb.Children.Add(sx);

        var sy = new DoubleAnimation(0.88, 1.28, dur) { BeginTime = begin, EasingFunction = ease };
        Storyboard.SetTarget(sy, target);
        Storyboard.SetTargetProperty(sy, new PropertyPath($"RenderTransform.{syProp}"));
        sb.Children.Add(sy);
    }

    private void StartThinkingAnimation()
    {
        var sb = new Storyboard();

        var halo = new DoubleAnimation(0.18, 0.60, TimeSpan.FromMilliseconds(950))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(halo, OuterHalo);
        Storyboard.SetTargetProperty(halo, new PropertyPath(OpacityProperty));
        sb.Children.Add(halo);

        // Subtle symmetrical pondering glance
        var gazeX = new DoubleAnimation(-1.5, 1.5, TimeSpan.FromMilliseconds(1500))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(gazeX, NormalEyesPanel);
        Storyboard.SetTargetProperty(gazeX, new PropertyPath("RenderTransform.Children[1].X"));
        sb.Children.Add(gazeX);

        // Sequential • • • thought dot pulse
        UIElement[] dots = [ThinkDot1, ThinkDot2, ThinkDot3];
        for (var i = 0; i < 3; i++)
        {
            var dotAnim = new DoubleAnimation(0.28, 1.0, TimeSpan.FromMilliseconds(420))
            {
                BeginTime = TimeSpan.FromMilliseconds(i * 220),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Storyboard.SetTarget(dotAnim, dots[i]);
            Storyboard.SetTargetProperty(dotAnim, new PropertyPath(OpacityProperty));
            sb.Children.Add(dotAnim);
        }

        AddSmoothFloat(sb, amplitudeY: -2.0, durationMs: 1100);
        _activeStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void StartWorkingAnimation()
    {
        var sb = new Storyboard();

        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1050))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(spin, WorkArc);
        Storyboard.SetTargetProperty(spin, new PropertyPath("RenderTransform.Angle"));
        sb.Children.Add(spin);

        AddSmoothFloat(sb, amplitudeY: -2.2, durationMs: 850);
        _activeStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void StartSearchingAnimation()
    {
        var sb = new Storyboard();

        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(800))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(spin, WorkArc);
        Storyboard.SetTargetProperty(spin, new PropertyPath("RenderTransform.Angle"));
        sb.Children.Add(spin);

        var scanGaze = new DoubleAnimation(-4.5, 4.5, TimeSpan.FromMilliseconds(600))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(scanGaze, NormalEyesPanel);
        Storyboard.SetTargetProperty(scanGaze, new PropertyPath("RenderTransform.Children[1].X"));
        sb.Children.Add(scanGaze);

        var beam = new DoubleAnimation(4, 24, TimeSpan.FromMilliseconds(820))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(beam, ScanBeam);
        Storyboard.SetTargetProperty(beam, new PropertyPath("RenderTransform.Y"));
        sb.Children.Add(beam);

        _activeStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void StartReadingPageAnimation()
    {
        var sb = new Storyboard();

        var beam = new DoubleAnimation(3, 27, TimeSpan.FromMilliseconds(1050))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(beam, ScanBeam);
        Storyboard.SetTargetProperty(beam, new PropertyPath("RenderTransform.Y"));
        sb.Children.Add(beam);

        var lineRead = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(1300),
            RepeatBehavior = RepeatBehavior.Forever
        };
        lineRead.KeyFrames.Add(new LinearDoubleKeyFrame(-4.5, KeyTime.FromPercent(0.0)));
        lineRead.KeyFrames.Add(new LinearDoubleKeyFrame(4.5, KeyTime.FromPercent(0.84)));
        lineRead.KeyFrames.Add(new SplineDoubleKeyFrame(-4.5, KeyTime.FromPercent(1.0), new KeySpline(0.2, 0.9, 0.2, 1)));
        Storyboard.SetTarget(lineRead, NormalEyesPanel);
        Storyboard.SetTargetProperty(lineRead, new PropertyPath("RenderTransform.Children[1].X"));
        sb.Children.Add(lineRead);

        _activeStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void StartVerifyingAnimation()
    {
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var pulse = new DoubleAnimation(0.28, 0.88, TimeSpan.FromMilliseconds(460))
        {
            AutoReverse = true,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(pulse, OuterHalo);
        Storyboard.SetTargetProperty(pulse, new PropertyPath(OpacityProperty));
        sb.Children.Add(pulse);

        _activeStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void StartCapturingAnimation()
    {
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var flash = new DoubleAnimation(0.45, 1.0, TimeSpan.FromMilliseconds(420))
        {
            AutoReverse = true,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(flash, ViewfinderPanel);
        Storyboard.SetTargetProperty(flash, new PropertyPath(OpacityProperty));
        sb.Children.Add(flash);

        _activeStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void StartSpeakingAnimation()
    {
        foreach (var s in _barSprings) s.Reset(0.22);
        _energySpring.Reset(0.2);
        _lastAudioFrameUtc = DateTime.MinValue;
        AttachRenderLoop();

        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var blink = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(2800) };
        blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(1.0, KeyTime.FromPercent(0.0)));
        blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(1.0, KeyTime.FromPercent(0.92)));
        blink.KeyFrames.Add(new LinearDoubleKeyFrame(0.08, KeyTime.FromPercent(0.95)));
        blink.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.99)));
        Storyboard.SetTarget(blink, NormalEyesPanel);
        Storyboard.SetTargetProperty(blink, new PropertyPath("RenderTransform.Children[0].ScaleY"));
        sb.Children.Add(blink);

        _activeStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }

    private void AddSmoothFloat(Storyboard sb, double amplitudeY, int durationMs)
    {
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var dur = TimeSpan.FromMilliseconds(durationMs);

        var botFloat = new DoubleAnimation(0, amplitudeY, dur)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };
        Storyboard.SetTarget(botFloat, BotStyleRoot);
        Storyboard.SetTargetProperty(botFloat, new PropertyPath("RenderTransform.Children[2].Y"));
        sb.Children.Add(botFloat);

        var shadow = new DoubleAnimation(1.0, 0.86, dur)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };
        Storyboard.SetTarget(shadow, GroundShadow);
        Storyboard.SetTargetProperty(shadow, new PropertyPath("RenderTransform.ScaleX"));
        sb.Children.Add(shadow);
    }

    private void StartApprovalPulseAnimation()
    {
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var halo = new DoubleAnimation(0.35, 0.88, TimeSpan.FromMilliseconds(850))
        {
            AutoReverse = true,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(halo, OuterHalo);
        Storyboard.SetTargetProperty(halo, new PropertyPath(OpacityProperty));
        sb.Children.Add(halo);

        _activeStoryboard = sb;
        sb.Begin(this, isControllable: true);
    }
}
