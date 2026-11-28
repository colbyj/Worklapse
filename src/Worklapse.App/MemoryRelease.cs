using Avalonia.Threading;
using Worklapse.Video;

namespace Worklapse.App;

/// <summary>
/// Gives the memory a view's loading used back to the OS while the window stays open. Reading a period or a day, and
/// working out its suggestions, allocates far more than is kept; the background collections that follow free it but
/// don't compact, and the GC keeps the freed space committed, so the window process stayed hundreds of MB above what it
/// used until the next full collection, which could be many minutes away. (Everything goes back when the process
/// exits.)
/// </summary>
internal static class MemoryRelease
{
    /// <summary>How long loading must have been quiet before <see cref="Soon"/> collects: a burst of loads costs one.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    private static DispatcherTimer? _timer;

    /// <summary>Collects once nothing has asked for <see cref="Quiet"/>; call it on the UI thread when a load is done.</summary>
    public static void Soon()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Quiet };
            _timer.Tick += (_, _) =>
            {
                _timer.Stop();
                Collect();
            };
        }
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>Collects as soon as the UI thread is free (after a dialog with a recording preview is torn down).</summary>
    public static void Now() => Dispatcher.UIThread.Post(Collect, DispatcherPriority.Background);

    /// <summary>
    /// Finalizers run in between, so what they release goes in the second collection; then native memory the drawing
    /// freed is handed back too (on Linux; see <see cref="NativeHeap"/>).
    /// </summary>
    private static void Collect()
    {
        _timer?.Stop();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        NativeHeap.Trim();
    }
}
