using System.Threading.Channels;
using Worklapse.Core.Diagnostics;

namespace Worklapse.Core.Hosting;

/// <summary>
/// The host process's own thread of work, as the UI thread was when Worklapse was one process. The main thread runs
/// <see cref="Run"/>, and everything the host does is posted to it: tray commands (which arrive on the tray's threads),
/// the window process's messages, the recorder's and the encoder's events. So the host's state is only touched there.
/// Inside a posted action, <c>await</c> comes back to the loop (<see cref="Context"/>). An action that throws is logged
/// and the loop carries on.
/// </summary>
public sealed class CommandLoop
{
    private readonly Channel<Action> _queue = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private int _threadId = -1; // the thread in Run

    public CommandLoop() => Context = new LoopContext(this);

    /// <summary>Posts to the loop; current on the loop's thread while it runs.</summary>
    public SynchronizationContext Context { get; }

    public bool IsOnLoop => Environment.CurrentManagedThreadId == Volatile.Read(ref _threadId);

    /// <summary>Queues an action, from any thread. False once the loop has been told to exit: the action is dropped.</summary>
    public bool Post(Action action) => _queue.Writer.TryWrite(action);

    /// <summary>
    /// Runs an async action on the loop, from another thread; the task ends when the action does, even if the action
    /// makes the loop exit (cancelled if the loop had exited before it could start).
    /// </summary>
    public Task InvokeAsync(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = Post(() =>
        {
            Task task;
            try
            {
                task = action();
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
                return;
            }
            // Not awaited here: an await would come back through the loop, which may have exited by then.
            task.ContinueWith(finished =>
            {
                if (finished.Exception is { } failure)
                    done.TrySetException(failure.InnerExceptions);
                else if (finished.IsCanceled)
                    done.TrySetCanceled();
                else
                    done.TrySetResult();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        });
        if (!posted)
            done.TrySetCanceled();
        return done.Task;
    }

    /// <summary>Lets <see cref="Run"/> return once the actions queued before it have run. Later posts are dropped.</summary>
    public void Exit() => _queue.Writer.TryComplete();

    /// <summary>Runs the posted actions on the calling thread, one at a time, until <see cref="Exit"/>.</summary>
    public void Run()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(Context);
        Volatile.Write(ref _threadId, Environment.CurrentManagedThreadId);
        try
        {
            var reader = _queue.Reader;
            while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var action))
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Something the background work was doing failed.", ex);
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _threadId, -1);
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class LoopContext(CommandLoop loop) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => loop.Post(() => callback(state));

        public override void Send(SendOrPostCallback callback, object? state)
        {
            if (loop.IsOnLoop)
            {
                callback(state);
                return;
            }
            using var done = new ManualResetEventSlim();
            Exception? failure = null;
            var posted = loop.Post(() =>
            {
                try
                {
                    callback(state);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    done.Set();
                }
            });
            if (!posted)
                throw new InvalidOperationException("The loop has exited.");
            done.Wait();
            if (failure is not null)
                throw new AggregateException(failure);
        }

        public override SynchronizationContext CreateCopy() => this;
    }
}
