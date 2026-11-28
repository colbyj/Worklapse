using Worklapse.Core.Hosting;
using Worklapse.Video;

namespace Worklapse.App.ViewModels;

/// <summary>
/// Read Past Days as the window process sees it: it runs in the host (<see cref="BackgroundScreenReading"/>), which sends
/// where it stands when that changes and its progress every second while it runs; what's asked of it goes to the host.
/// Used on the UI thread.
/// </summary>
public sealed class RemotePastReading(Action<PastReadingCommand> send) : IPastReading
{
    public event EventHandler? Changed;

    public PastReadingState State { get; private set; }
    public PastReadingProgress Progress { get; private set; }
    public string? Problem { get; private set; }
    public int Threads { get; private set; } = 1;

    public void Start() => send(new PastReadingCommand(PastReadingAction.Start, 0));

    public void Stop() => send(new PastReadingCommand(PastReadingAction.Stop, 0));

    public void SetThreads(int threads) => send(new PastReadingCommand(PastReadingAction.SetThreads, threads));

    /// <summary>What the host sent; raises <see cref="Changed"/> when more than the progress changed.</summary>
    public void Update(PastReadingChanged update)
    {
        var state = (PastReadingState)update.State;
        var changed = state != State || update.Problem != Problem || update.Threads != Threads;
        (State, Problem, Threads) = (state, update.Problem, update.Threads);
        Progress = new PastReadingProgress(update.TrainingDone, update.TrainingTotal, update.Done, update.Total);
        if (changed)
            Changed?.Invoke(this, EventArgs.Empty);
    }
}
