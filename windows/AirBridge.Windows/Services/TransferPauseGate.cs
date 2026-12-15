namespace AirBridge.Windows.Services;

/// <summary>
/// Client-side pause gate: while paused, no new chunks are dispatched.
/// In-flight chunks finish normally and the server session is kept,
/// so resuming continues from the next unsent offset.
/// </summary>
public sealed class TransferPauseGate
{
    private readonly ManualResetEventSlim _resume = new(initialState: true);

    public bool IsPaused => !_resume.IsSet;

    public void Pause() => _resume.Reset();

    public void Resume() => _resume.Set();

    /// <summary>Returns immediately while running; waits (cancellably) while paused.</summary>
    public async Task WaitAsync(CancellationToken ct)
    {
        while (!_resume.IsSet)
        {
            await Task.Delay(50, ct);
        }
    }
}
