using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Worklapse.Core.Settings;

namespace Worklapse.Core.Hosting;

/// <summary>
/// Where the host is found: the single-instance mutex's name, and the local socket the window process and second starts
/// connect to (a Unix domain socket, which Windows 10 1803 and later have too). Both are per user, and per settings
/// folder when WORKLAPSE_CONFIG_DIR moves it, so a test run beside the real Worklapse is a separate instance.
/// </summary>
public static class HostEndpoint
{
    /// <summary>The name of this user's (and settings folder's) Worklapse, for the mutex and the socket.</summary>
    public static string InstanceName { get; } = MakeInstanceName();

    /// <summary>
    /// The socket's path: in the user's runtime folder on Linux (only they can reach it), in their temporary folder on
    /// Windows (under their profile; a Unix socket path there may be at most 108 characters long).
    /// </summary>
    public static string SocketPath { get; } = Path.Combine(
        !OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime ? runtime : Path.GetTempPath(),
        InstanceName + ".sock");

    /// <summary>
    /// Listens on <paramref name="path"/>, replacing a socket file left there by a host that crashed. Only the process
    /// holding the single-instance mutex may call it.
    /// </summary>
    /// <exception cref="IOException">Another process is listening there.</exception>
    public static Socket Listen(string path)
    {
        if (File.Exists(path))
        {
            using (var stream = Connect(path, TimeSpan.Zero))
            {
                if (stream is not null)
                    throw new IOException($"Another Worklapse is listening on {path}.");
            }
            File.Delete(path);
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(path));
            socket.Listen(8);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects to the host listening on <paramref name="path"/>, trying again until <paramref name="timeout"/> passes
    /// (the host may be starting); null if it couldn't.
    /// </summary>
    public static Stream? Connect(string path, TimeSpan timeout)
    {
        var until = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Connect(new UnixDomainSocketEndPoint(path));
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
                if (Environment.TickCount64 >= until)
                    return null;
                Thread.Sleep(100);
            }
        }
    }

    private static string MakeInstanceName()
    {
        var name = $"Worklapse-{Environment.UserName}";
        if (Environment.GetEnvironmentVariable("WORKLAPSE_CONFIG_DIR") is not { Length: > 0 })
            return name;
        var folder = Path.GetFullPath(SettingsStore.ConfigFolder);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder));
        return $"{name}-{Convert.ToHexStringLower(hash.AsSpan(0, 4))}";
    }
}
