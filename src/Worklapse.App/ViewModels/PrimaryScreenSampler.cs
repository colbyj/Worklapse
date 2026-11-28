using Worklapse.Core.Platform;

namespace Worklapse.App.ViewModels;

/// <summary>
/// Captures the primary monitor for the recording preview. The host captures it, with a screen source of its own (the
/// recorder's is used on the recorder's thread and reuses its buffers; on KDE only the host may talk to KWin), and sends
/// it over; disposing tells the host the preview is done with it.
/// </summary>
/// <param name="capture">Asks the host for a capture; null if it can't be read.</param>
/// <param name="done">Tells the host the preview has closed.</param>
public sealed class PrimaryScreenSampler(Func<CapturedScreen?> capture, Action done) : IDisposable
{
    private int _disposed;

    /// <summary>The primary monitor as it looks now (a copy); null if it can't be read.</summary>
    public CapturedScreen? Capture() => capture();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            done();
    }
}
