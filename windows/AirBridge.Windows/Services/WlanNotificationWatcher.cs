using AirBridge.Windows.Native;

namespace AirBridge.Windows.Services;

/// <summary>
/// Turns native Wi-Fi notifications (connect/disconnect, signal changes, scan results)
/// into a single throttled event, so the UI refreshes when something actually changes
/// instead of polling on a timer.
/// </summary>
public sealed class WlanNotificationWatcher : IDisposable
{
    private IntPtr _handle;
    private WlanNative.WlanNotificationCallback? _callback; // must stay alive while registered
    private DateTime _lastRaisedUtc = DateTime.MinValue;

    /// <summary>Raised (on a WLAN worker thread) when the Wi-Fi state changed. Throttled to 2 s.</summary>
    public event Action? StateChanged;

    public bool TryStart()
    {
        if (_handle != IntPtr.Zero) return true;
        if (WlanNative.WlanOpenHandle(WlanNative.WlanClientVersionVista, IntPtr.Zero, out _, out _handle) != WlanNative.ErrorSuccess)
        {
            _handle = IntPtr.Zero;
            return false;
        }

        _callback = OnNotification;
        // Connection state (ACM) + signal/radio state (MSM) only: scan-list and
        // other sources fire far too often for a status card.
        const uint sources = 0x00000008 | 0x00000010;
        uint result = WlanNative.WlanRegisterNotification(
            _handle,
            sources,
            bIgnoreDuplicate: true,
            _callback,
            IntPtr.Zero,
            IntPtr.Zero,
            out _);
        if (result != WlanNative.ErrorSuccess)
        {
            WlanNative.WlanCloseHandle(_handle, IntPtr.Zero);
            _handle = IntPtr.Zero;
            _callback = null;
            return false;
        }
        return true;
    }

    private void OnNotification(ref WlanNative.WlanNotificationData data, IntPtr context)
    {
        // Wi-Fi emits bursts of notifications (signal updates arrive constantly);
        // collapse them so the UI repaints at most every 10 seconds.
        DateTime now = DateTime.UtcNow;
        if ((now - _lastRaisedUtc).TotalSeconds < 10) return;
        _lastRaisedUtc = now;
        try
        {
            StateChanged?.Invoke();
        }
        catch
        {
            // A subscriber failure must not unwind into native code.
        }
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        try
        {
            WlanNative.WlanRegisterNotification(
                _handle, 0, false, null, IntPtr.Zero, IntPtr.Zero, out _);
        }
        catch
        {
        }
        WlanNative.WlanCloseHandle(_handle, IntPtr.Zero);
        _handle = IntPtr.Zero;
        _callback = null;
    }
}
