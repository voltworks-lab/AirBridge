using System.Windows;
using System.Windows.Media.Animation;

namespace AirBridge.Windows;

/// <summary>
/// Material 3 Expressive easing: an exact CSS-style cubic-bezier(x1, y1, x2, y2).
/// WPF's built-in CubicEase has fixed control points, so this solves the bezier
/// for x = time and returns y = progress.
/// </summary>
public sealed class CubicBezierEase : EasingFunctionBase
{
    public static readonly DependencyProperty X1Property = DependencyProperty.Register(
        nameof(X1), typeof(double), typeof(CubicBezierEase), new PropertyMetadata(0.25));

    public static readonly DependencyProperty Y1Property = DependencyProperty.Register(
        nameof(Y1), typeof(double), typeof(CubicBezierEase), new PropertyMetadata(0.1));

    public static readonly DependencyProperty X2Property = DependencyProperty.Register(
        nameof(X2), typeof(double), typeof(CubicBezierEase), new PropertyMetadata(0.25));

    public static readonly DependencyProperty Y2Property = DependencyProperty.Register(
        nameof(Y2), typeof(double), typeof(CubicBezierEase), new PropertyMetadata(1.0));

    public double X1 { get => (double)GetValue(X1Property); set => SetValue(X1Property, value); }
    public double Y1 { get => (double)GetValue(Y1Property); set => SetValue(Y1Property, value); }
    public double X2 { get => (double)GetValue(X2Property); set => SetValue(X2Property, value); }
    public double Y2 { get => (double)GetValue(Y2Property); set => SetValue(Y2Property, value); }

    protected override double EaseInCore(double normalizedTime)
    {
        if (normalizedTime <= 0) return 0;
        if (normalizedTime >= 1) return 1;

        // Solve x(t) = normalizedTime by bisection, then evaluate y(t).
        double lo = 0, hi = 1;
        for (int i = 0; i < 32; i++)
        {
            double mid = (lo + hi) / 2;
            if (Bezier(mid, X1, X2) < normalizedTime) lo = mid;
            else hi = mid;
        }
        return Bezier((lo + hi) / 2, Y1, Y2);
    }

    private static double Bezier(double t, double p1, double p2)
    {
        double u = 1 - t;
        return 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t;
    }

    protected override Freezable CreateInstanceCore() => new CubicBezierEase();
}
