using System.Collections.Concurrent;
using Worklapse.Core.Diagnostics;

namespace Worklapse.Core.Hosting;

/// <summary>
/// The window process's (or a second start's) connection to the host. After <see cref="Start"/>, a thread of its own
/// reads the host's messages and hands them on, except replies, which go to the <see cref="Request"/> waiting for them.
/// </summary>
public sealed class HostClient : IDisposable
{
    private readonly HostConnection _connection;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<HostMessage?>> _waiting = new();
    private int _lastRequest;
    private volatile bool _closed;

    private HostClient(HostConnection connection, Welcome welcome)
    {
        _connection = connection;
        Welcome = welcome;
    }

    /// <summary>The host's answer to the hello: what it can do.</summary>
    public Welcome Welcome { get; }

    /// <summary>
    /// Connects to the host at <paramref name="path"/> and says hello, trying until <paramref name="timeout"/> passes;
    /// null when no host answered, or one of another version did (logged).
    /// </summary>
    public static HostClient? Connect(string path, ClientRole role, TimeSpan timeout)
    {
        if (HostEndpoint.Connect(path, timeout) is not { } stream)
            return null;
        var connection = new HostConnection(stream);
        try
        {
            if (!connection.Send(new Hello(HostProtocol.Version, role, Environment.ProcessId)) || connection.Receive() is not Welcome welcome)
            {
                connection.Dispose();
                return null;
            }
            if (welcome.Version != HostProtocol.Version)
            {
                Log.Info($"The Worklapse running is another version (host protocol {welcome.Version}, this is {HostProtocol.Version}).");
                connection.Dispose();
                return null;
            }
            return new HostClient(connection, welcome);
        }
        catch (InvalidDataException ex)
        {
            Log.Error("What answered on Worklapse's socket isn't Worklapse.", ex);
            connection.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Starts reading the host's messages on a thread of its own: each one goes to <paramref name="received"/> (on that
    /// thread), and <paramref name="closed"/> runs once when the connection ends.
    /// </summary>
    public void Start(Action<HostMessage> received, Action closed)
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (_connection.Receive() is { } message)
                {
                    if (message is IHostReply reply && _waiting.TryRemove(reply.RequestId, out var waiting))
                        waiting.TrySetResult(message);
                    else
                        received(message);
                }
            }
            catch (InvalidDataException ex)
            {
                Log.Error("A message from the host couldn't be read; the connection was closed.", ex);
            }
            finally
            {
                _closed = true;
                foreach (var id in _waiting.Keys)
                {
                    if (_waiting.TryRemove(id, out var waiting))
                        waiting.TrySetResult(null);
                }
                _connection.Dispose();
                closed();
            }
        }) { Name = "Worklapse host messages", IsBackground = true };
        thread.Start();
    }

    /// <summary>From any thread; false once the host is gone.</summary>
    public bool Send(HostMessage message) => !_closed && _connection.Send(message);

    /// <summary>
    /// Sends the request <paramref name="make"/> makes with a new id and waits for its reply; null when the host is gone
    /// or doesn't answer within <paramref name="timeout"/>. Only after <see cref="Start"/>.
    /// </summary>
    public HostMessage? Request(Func<int, HostMessage> make, TimeSpan timeout)
    {
        var id = Interlocked.Increment(ref _lastRequest);
        var waiting = new TaskCompletionSource<HostMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = waiting;
        if (_closed || !_connection.Send(make(id)))
        {
            _waiting.TryRemove(id, out _);
            return null;
        }
        if (waiting.Task.Wait(timeout))
            return waiting.Task.Result;
        _waiting.TryRemove(id, out _);
        return null;
    }

    public void Dispose() => _connection.Dispose();
}
