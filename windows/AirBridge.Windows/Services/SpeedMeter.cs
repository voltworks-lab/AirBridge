using System.Diagnostics;

namespace AirBridge.Windows.Services;

/// <summary>
/// Rolling-window transfer speed. A lifetime average hides the current rate during
/// ramp-up and after hiccups; this reports what is happening right now.
/// </summary>
public sealed class SpeedMeter
{
    private readonly record struct Sample(long Timestamp, long Bytes);

    private readonly Queue<Sample> _samples = new();
    private readonly long _windowTicks;
    private long _totalBytes;
    private double _smoothed;

    public SpeedMeter(int windowMs = 2000)
    {
        _windowTicks = windowMs * Stopwatch.Frequency / 1000;
    }

    /// <summary>Feeds newly transferred bytes and returns the current MB/s.</summary>
    public double Add(long bytes)
    {
        lock (_samples)
        {
            _totalBytes += bytes;
            long now = Stopwatch.GetTimestamp();
            _samples.Enqueue(new Sample(now, _totalBytes));
            while (_samples.Count > 2 && now - _samples.Peek().Timestamp > _windowTicks)
            {
                _samples.Dequeue();
            }

            Sample first = _samples.Peek();
            double seconds = (now - first.Timestamp) / (double)Stopwatch.Frequency;
            double raw = seconds > 0.05 ? ((_totalBytes - first.Bytes) / 1_048_576.0) / seconds : 0;
            // Light smoothing so the number stays readable without hiding real changes.
            _smoothed = _smoothed <= 0 ? raw : _smoothed * 0.65 + raw * 0.35;
            return _smoothed;
        }
    }
}
