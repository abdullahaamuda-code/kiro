using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Animation;

namespace Kiro.Motion;

/// <summary>CSS-style cubic-bezier easing (WPF only ships preset easings).</summary>
public sealed class BezierEase : EasingFunctionBase
{
    readonly double _x1, _y1, _x2, _y2;

    public BezierEase() : this(0.25, 0.1, 0.25, 1) { }
    public BezierEase(double x1, double y1, double x2, double y2) { _x1 = x1; _y1 = y1; _x2 = x2; _y2 = y2; }

    protected override double EaseInCore(double t)
    {
        if (t <= 0 || t >= 1) return t;
        double lo = 0, hi = 1, s = t;                       // solve x(s) = t by bisection
        for (int i = 0; i < 20; i++)
        {
            s = (lo + hi) / 2;
            if (Bez(s, _x1, _x2) < t) lo = s; else hi = s;
        }
        return Bez(s, _y1, _y2);
    }

    static double Bez(double s, double p1, double p2)
    {
        double u = 1 - s;
        return 3 * u * u * s * p1 + 3 * u * s * s * p2 + s * s * s;
    }

    protected override Freezable CreateInstanceCore() => new BezierEase(_x1, _y1, _x2, _y2);
}

/// <summary>The four-easing vocabulary used by every Kiro animation (mirrors Ease.* KeySplines in Tokens.xaml).</summary>
public static class Ease
{
    public static readonly IEasingFunction Settle  = Frozen(0.20, 0, 0, 1);       // entrances, expansions
    public static readonly IEasingFunction Exit    = Frozen(0.40, 0, 1, 1);       // fades out, collapses
    public static readonly IEasingFunction Breathe = Frozen(0.37, 0, 0.63, 1);    // all loops (sine in-out)
    public static readonly IEasingFunction Snap    = Frozen(0.40, 0, 0.20, 1);    // shutter, saccades

    static IEasingFunction Frozen(double a, double b, double c, double d)
    {
        var e = new BezierEase(a, b, c, d);
        e.Freeze();
        return e;
    }
}

/// <summary>
/// One shared 4.4 s asymmetric breath (inhale 1.9 s / exhale 2.5 s) for the orb's LiveCall loop
/// AND the screen-border glow, so they pulse in the same phase.
///
/// Usage in the border window:
///   var a = BreathClock.Create(lo: 0.55, hi: 0.85, startsIn: TimeSpan.Zero);
///   Storyboard.SetTarget(a, bloomLayer); Storyboard.SetTargetProperty(a, new PropertyPath(UIElement.OpacityProperty));
/// Order matters: set the orb to LiveCall first (it calls Restart()), then show the border.
/// </summary>
public static class BreathClock
{
    public static readonly TimeSpan Period = TimeSpan.FromMilliseconds(4400);
    public static readonly TimeSpan Inhale = TimeSpan.FromMilliseconds(1900);

    static Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>Phase 0 = start of an inhale. Call when a live call begins.</summary>
    public static void Restart() => _clock = Stopwatch.StartNew();

    /// <summary>Negative BeginTime that puts a timeline starting <paramref name="startsIn"/> from now in phase.</summary>
    public static TimeSpan PhaseOffset(TimeSpan startsIn) =>
        -TimeSpan.FromTicks((_clock.Elapsed + startsIn).Ticks % Period.Ticks);

    /// <summary>lo → hi (inhale, Breathe) → lo (exhale, Breathe), repeating forever, phase-locked to the clock.</summary>
    public static DoubleAnimationUsingKeyFrames Create(double lo, double hi, TimeSpan startsIn = default)
    {
        var a = new DoubleAnimationUsingKeyFrames
        {
            RepeatBehavior = RepeatBehavior.Forever,
            BeginTime = PhaseOffset(startsIn)
        };
        a.KeyFrames.Add(new EasingDoubleKeyFrame(lo, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(hi, KeyTime.FromTimeSpan(Inhale), Ease.Breathe));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(lo, KeyTime.FromTimeSpan(Period), Ease.Breathe));
        return a;
    }
}
