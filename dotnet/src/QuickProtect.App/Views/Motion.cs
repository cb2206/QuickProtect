using System.Diagnostics;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Threading;

namespace QuickProtect.App.Views;

/// <summary>The macOS app's curves and durations, so both versions move alike.</summary>
internal static class Motion
{
    public static readonly TimeSpan Arrange = TimeSpan.FromSeconds(0.25);
    public static readonly TimeSpan Neighbours = TimeSpan.FromSeconds(0.18);
    public static readonly TimeSpan Panel = TimeSpan.FromSeconds(0.42);
    /// <summary>When the focus spring has come to rest.</summary>
    public static readonly TimeSpan Focus = TimeSpan.FromSeconds(0.5);

    private static readonly SplineEasing InOut = new(0.42, 0, 0.58, 1);
    private static readonly SplineEasing Out = new(0, 0, 0.58, 1);
    private static readonly SplineEasing Soft = new(0.22, 1, 0.36, 1);

    private static double Ease(Easing curve, TimeSpan elapsed, TimeSpan duration)
        => elapsed >= duration ? 1 : elapsed <= TimeSpan.Zero ? 0 : curve.Ease(elapsed / duration);

    public static double EaseInOut(TimeSpan elapsed, TimeSpan duration) => Ease(InOut, elapsed, duration);
    public static double EaseOut(TimeSpan elapsed, TimeSpan duration) => Ease(Out, elapsed, duration);
    public static double EasePanel(TimeSpan elapsed) => Ease(Soft, elapsed, Panel);

    /// <summary>SwiftUI's <c>.spring(response: 0.40, dampingFraction: 0.86)</c>.</summary>
    public static double Spring(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero) return 0;
        if (elapsed >= Focus) return 1;
        const double damping = 0.86, frequency = 2 * Math.PI / 0.40;
        var damped = frequency * Math.Sqrt(1 - damping * damping);
        var t = elapsed.TotalSeconds;
        return 1 - Math.Exp(-damping * frequency * t)
            * (Math.Cos(damped * t) + damping * frequency / damped * Math.Sin(damped * t));
    }

    public static double Lerp(double from, double to, double progress) => from + (to - from) * progress;

    public static Rect Lerp(Rect from, Rect to, double progress) => new(
        Lerp(from.X, to.X, progress), Lerp(from.Y, to.Y, progress),
        Math.Max(0, Lerp(from.Width, to.Width, progress)), Math.Max(0, Lerp(from.Height, to.Height, progress)));
}

/// <summary>Calls back once per rendered frame until told to stop.</summary>
internal sealed class FrameClock(Visual owner, Func<TimeSpan, bool> tick)
{
    private readonly Stopwatch _elapsed = new();
    private int _run;

    public bool IsRunning { get; private set; }

    /// <summary>Starts over at zero.</summary>
    public void Start()
    {
        _elapsed.Restart();
        IsRunning = true;
        Next(++_run);
    }

    public void Stop()
    {
        IsRunning = false;
        _run++;
    }

    private void Next(int run)
    {
        if (TopLevel.GetTopLevel(owner) is not { } top) { Stop(); return; }
        top.RequestAnimationFrame(_ =>
        {
            if (run != _run) return;
            if (tick(_elapsed.Elapsed)) Next(run);
            else if (run == _run) Stop();
        });
    }
}

/// <summary>
/// Shows and hides a control with a fade instead of popping. Use
/// <c>Fade.Shown</c> in place of <c>IsVisible</c>; a control that has faded out
/// is invisible, so it takes neither clicks nor keyboard focus.
/// </summary>
public static class Fade
{
    public static readonly AttachedProperty<bool> ShownProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("Shown", typeof(Fade), true);
    /// <summary>Seconds.</summary>
    public static readonly AttachedProperty<double> InProperty =
        AvaloniaProperty.RegisterAttached<Control, double>("In", typeof(Fade), 0.25);
    public static readonly AttachedProperty<double> OutProperty =
        AvaloniaProperty.RegisterAttached<Control, double>("Out", typeof(Fade), 0.25);

    public static bool GetShown(Control c) => c.GetValue(ShownProperty);
    public static void SetShown(Control c, bool value) => c.SetValue(ShownProperty, value);
    public static double GetIn(Control c) => c.GetValue(InProperty);
    public static void SetIn(Control c, double value) => c.SetValue(InProperty, value);
    public static double GetOut(Control c) => c.GetValue(OutProperty);
    public static void SetOut(Control c, double value) => c.SetValue(OutProperty, value);

    static Fade() => ShownProperty.Changed.AddClassHandler<Control>((c, e) => Apply(c, e.GetNewValue<bool>()));

    /// <summary>Counts the changes, so the end of an earlier fade can't cut a later one short.</summary>
    private static readonly AttachedProperty<int> RunProperty =
        AvaloniaProperty.RegisterAttached<Control, int>("Run", typeof(Fade));

    /// <summary>Hides a control whose fade-out has just begun at once.</summary>
    public static void HideNow(Control control) => Set(control, false);

    private static void Set(Control control, bool shown)
    {
        control.SetValue(RunProperty, control.GetValue(RunProperty) + 1);
        control.Transitions = null;
        control.Opacity = shown ? 1 : 0;
        control.IsVisible = shown;
    }

    private static void Apply(Control control, bool shown)
    {
        // Not on screen: nothing to see, so no fade.
        if (TopLevel.GetTopLevel(control) is not { IsVisible: true })
        {
            Set(control, shown);
            return;
        }
        var run = control.GetValue(RunProperty) + 1;
        control.SetValue(RunProperty, run);
        var duration = TimeSpan.FromSeconds(shown ? GetIn(control) : GetOut(control));
        control.Transitions =
        [
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = duration, Easing = new SplineEasing(0, 0, 0.58, 1) }
        ];
        if (shown) control.IsVisible = true;
        control.Opacity = shown ? 1 : 0;
        if (!shown)
            DispatcherTimer.RunOnce(() => { if (control.GetValue(RunProperty) == run) control.IsVisible = false; }, duration);
    }
}
