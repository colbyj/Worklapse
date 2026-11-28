using System.Net.Sockets;

namespace Worklapse.Core.Hosting;

/// <summary>
/// One end of a connection to the host: messages are sent from any thread, one at a time, and read by one thread.
/// </summary>
public sealed class HostConnection : IDisposable
{
    private readonly Stream _stream;
    private readonly Lock _sending = new();

    public HostConnection(Stream stream) => _stream = stream;

    /// <summary>Sends a message; false if the connection is gone (the other process exited, or this end was closed).</summary>
    public bool Send(HostMessage message)
    {
        lock (_sending)
        {
            try
            {
                HostProtocol.Write(_stream, message);
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
            {
                return false;
            }
        }
    }

    /// <summary>The next message, waiting for it; null once the connection is gone.</summary>
    /// <exception cref="InvalidDataException">The other side sent something that isn't a message.</exception>
    public HostMessage? Receive()
    {
        try
        {
            return HostProtocol.Read(_stream);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            return null;
        }
    }

    /// <summary>Closes the connection; a <see cref="Receive"/> waiting on another thread returns null.</summary>
    public void Dispose() => _stream.Dispose();
}
