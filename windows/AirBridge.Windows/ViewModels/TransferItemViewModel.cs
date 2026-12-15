using System.ComponentModel;
using System.Runtime.CompilerServices;
using AirBridge.Windows.Models;

namespace AirBridge.Windows.ViewModels;

public sealed class TransferItemViewModel : INotifyPropertyChanged
{
    private long _bytesTransferred;
    private double _speedMBps;
    private TransferState _state;
    private bool _sha256Verified;
    private string? _errorMessage;

    public string TransferId { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public TransferDirection Direction { get; init; }
    public long TotalBytes { get; init; }

    public long BytesTransferred
    {
        get => _bytesTransferred;
        set
        {
            if (_bytesTransferred == value) return;
            _bytesTransferred = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressPercent));
            OnPropertyChanged(nameof(StatusLine));
        }
    }

    public double SpeedMBps
    {
        get => _speedMBps;
        set
        {
            _speedMBps = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusLine));
        }
    }

    public TransferState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusLine));
        }
    }

    public bool Sha256Verified
    {
        get => _sha256Verified;
        set
        {
            _sha256Verified = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusLine));
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set
        {
            _errorMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusLine));
        }
    }

    public double ProgressPercent => TotalBytes > 0 ? Math.Min(100.0, (_bytesTransferred * 100.0) / TotalBytes) : 0;

    public string DirectionLabel => Direction == TransferDirection.Send ? "↑ SEND" : "↓ RECV";

    public string StatusLine => State switch
    {
        TransferState.Completed => $"{DirectionLabel} • ✓ DONE • {FormatBytes(TotalBytes)} • {SpeedMBps:F1} MB/s" + (Sha256Verified ? " • SHA-256 ✓" : ""),
        TransferState.Failed => $"{DirectionLabel} • Failed: {ErrorMessage}",
        TransferState.Cancelled => $"{DirectionLabel} • Cancelled",
        _ => $"{DirectionLabel} • {FormatBytes(BytesTransferred)} / {FormatBytes(TotalBytes)} ({ProgressPercent:F0}%) • {SpeedMBps:F1} MB/s"
    };

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes;
        int idx = -1;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return $"{value:F1} {units[idx]}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
