using Worklapse.Core.Diagnostics;

namespace Worklapse.Core.Platform;

/// <summary>A monitor's pixels as captured (packed I420), and their hash: equal hashes mean an unchanged screen.</summary>
public sealed record CapturedScreen(byte[] I420, int Width, int Height, ulong Hash)
{
    /// <summary>The primary monitor (or the first, where none is marked) as it looks now, copied; null if it can't be read.</summary>
    public static CapturedScreen? OfPrimary(IScreenSource source)
    {
        try
        {
            var monitors = source.GetMonitors();
            var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            return primary is not null && source.Capture(primary) is { } capture
                ? new CapturedScreen(capture.Frame.ToArray(), capture.Width, capture.Height, capture.Hash)
                : null;
        }
        catch (Exception ex)
        {
            // KWin refusing a screenshot, say: Settings and the welcome window then just have no preview. The recorder
            // reports it as the reason it isn't recording.
            Log.Error("The recording preview can't capture the screen.", ex);
            return null;
        }
    }
}
