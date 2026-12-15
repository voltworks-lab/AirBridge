using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AirBridge.Windows.Controls;

/// <summary>
/// Decorative halftone dot-wave background. The field (2D sine heightfield,
/// cyan→violet→green shift, radial edge fade) is rasterized once into a bitmap and
/// drawn statically, so it costs nothing while idle. Interaction stays snappy
/// because only event-driven animations (hover/press/slide) run elsewhere.
/// </summary>
public sealed class HalftoneWaveBackground : FrameworkElement
{
    private RenderTargetBitmap? _dotBitmap;
    private Size _cacheSize;

    public double DotSpacing { get; set; } = 16;
    public double MinRadius { get; set; } = 0.7;
    public double MaxRadius { get; set; } = 2.0;
    public double WaveOpacity { get; set; } = 0.3;

    public HalftoneWaveBackground()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        if (_dotBitmap is null || _cacheSize.Width != w || _cacheSize.Height != h)
        {
            BuildDotBitmap(w, h);
        }
        if (_dotBitmap is not null)
        {
            dc.DrawImage(_dotBitmap, new Rect(0, 0, w, h));
        }
    }

    private void BuildDotBitmap(double w, double h)
    {
        _cacheSize = new Size(w, h);
        double spacing = Math.Max(10, DotSpacing);
        int cols = (int)(w / spacing);
        int rows = (int)(h / spacing);
        if (cols <= 0 || rows <= 0)
        {
            _dotBitmap = null;
            return;
        }

        double cx = w / 2;
        double cy = h / 2;
        double maxDistSq = cx * cx + cy * cy;

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            for (int iy = 0; iy < rows; iy++)
            {
                double y = iy * spacing + spacing / 2;
                double dy = y - cy;
                for (int ix = 0; ix < cols; ix++)
                {
                    double x = ix * spacing + spacing / 2;
                    double dx = x - cx;
                    double fade = 1 - (dx * dx + dy * dy) / maxDistSq;
                    if (fade <= 0.05) continue;

                    double wave = Math.Sin(x * 0.021) * Math.Cos(y * 0.027);
                    double radius = MinRadius + (MaxRadius - MinRadius) * (wave * 0.5 + 0.5);

                    double t = x / w;
                    byte r, g, b;
                    if (t < 0.6)
                    {
                        double k = t / 0.6;
                        r = (byte)(34 + (139 - 34) * k);
                        g = (byte)(211 + (92 - 211) * k);
                        b = (byte)(238 + (246 - 238) * k);
                    }
                    else
                    {
                        double k = (t - 0.6) / 0.4;
                        r = (byte)(139 + (74 - 139) * k);
                        g = (byte)(92 + (222 - 92) * k);
                        b = (byte)(246 + (128 - 246) * k);
                    }

                    byte alpha = (byte)Math.Clamp(255 * fade * WaveOpacity, 0, 255);
                    var brush = new SolidColorBrush(Color.FromArgb(alpha, r, g, b));
                    brush.Freeze();
                    dc.DrawEllipse(brush, null, new Point(x, y), radius, radius);
                }
            }
        }

        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(w)),
            Math.Max(1, (int)Math.Ceiling(h)),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        _dotBitmap = bitmap;
    }
}
