using System.Net.Sockets;
using Worklapse.Core.Diagnostics;

namespace Worklapse.Core.Hosting;

/// <summary>A process connected to the host: the window process, or a second start.</summary>
public sealed class HostPeer
{
    private readonly HostConnection _connection;

    internal HostPeer(HostConnection connection, Hello hello)
    {
        _connection = connection;
        Role = hello.Role;
        ProcessId = hello.ProcessId;
    }

    public ClientRole Role { get; }
    public int ProcessId { get; }

    /// <summary>From any thread; false once the peer is gone.</summary>
    public bool Send(HostMessage message) => _connection.Send(message);

    /// <summary>Hangs up; <see cref="HostServer"/> then reports it disconnected.</summary>
    public void Close() => _connection.Dispose();
}

/// <summary>
/// The host's end of its socket. Each connection starts with the client's <see cref="Hello"/>, answered with
/// <see cref="Welcome"/>; a client of another protocol version gets the welcome (so it can tell) and is hung up on. Then
/// every message it sends is handed to the host through <c>post</c> (the host's <see cref="CommandLoop"/>), as are its
/// arrival and its going, in order. A thread per connection reads it.
/// </summary>
public sealed class HostServer : IDisposable
{
    /// <summary>How long a client has to say hello before it's hung up on.</summary>
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);

    private readonly Socket _listener;
    private readonly string _path;
    private readonly Func<Welcome> _welcome;
    private readonly Action<Action> _post;
    private readonly Action<HostPeer> _connected;
    private readonly Action<HostPeer, HostMessage> _received;
    private readonly Action<HostPeer> _disconnected;
    private readonly Thread _accepting;
    private volatile bool _disposed;

    /// <param name="welcome">The host's answer to a hello (its version and what it can do).</param>
    /// <param name="post">Runs the callbacks below in the host's own order (on its loop).</param>
    public HostServer(string path, Func<Welcome> welcome, Action<Action> post,
        Action<HostPeer> connected, Action<HostPeer, HostMessage> received, Action<HostPeer> disconnected)
    {
        _path = path;
        _welcome = welcome;
        _post = post;
        _connected = connected;
        _received = received;
        _disconnected = disconnected;
        _listener = HostEndpoint.Listen(path);
        _accepting = new Thread(Accept) { Name = "Worklapse host socket", IsBackground = true };
        _accepting.Start();
    }

    /// <summary>Stops listening. Connections already made stay until their peers hang up or are closed.</summary>
    public void Dispose()
    {
        _disposed = true;
        _listener.Dispose();
        try
        {
            File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Accept()
    {
        while (!_disposed)
        {
            Socket socket;
            try
            {
                socket = _listener.Accept();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (!_disposed)
                    Log.Error("The host's socket stopped accepting connections.", ex);
                return;
            }
            new Thread(() => Serve(socket)) { Name = "Worklapse host connection", IsBackground = true }.Start();
        }
    }

    private void Serve(Socket socket)
    {
        using var connection = new HostConnection(new NetworkStream(socket, ownsSocket: true));
        HostPeer peer;
        try
        {
            socket.ReceiveTimeout = (int)HelloTimeout.TotalMilliseconds;
            if (connection.Receive() is not Hello hello)
                return; // not a Worklapse, or it gave up
            socket.ReceiveTimeout = 0;
            connection.Send(_welcome());
            if (hello.Version != HostProtocol.Version)
            {
                Log.Info($"A Worklapse of another version (host protocol {hello.Version}, this is {HostProtocol.Version}) tried to connect.");
                return;
            }
            peer = new HostPeer(connection, hello);
        }
        catch (InvalidDataException ex)
        {
            Log.Error("Something that isn't Worklapse connected to its socket.", ex);
            return;
        }

        _post(() => _connected(peer));
        try
        {
            while (connection.Receive() is { } message)
                _post(() => _received(peer, message));
        }
        catch (InvalidDataException ex)
        {
            Log.Error("The host received a message it can't read; it hung up.", ex);
        }
        finally
        {
            _post(() => _disconnected(peer));
        }
    }
}
