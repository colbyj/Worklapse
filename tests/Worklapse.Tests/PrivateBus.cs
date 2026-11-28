using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace Worklapse.Tests;

/// <summary>
/// A D-Bus daemon of the test's own (dbus-daemon, on Linux), so D-Bus code can be tried without the desktop's session
/// bus. Tests using it are skipped where there is no dbus-daemon.
/// </summary>
internal sealed class PrivateBus : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly Process _daemon;

    private PrivateBus()
    {
        var config = Path.Combine(_folder.Path, "bus.conf");
        File.WriteAllText(config, $"""
            <busconfig>
              <type>session</type>
              <listen>unix:path={Path.Combine(_folder.Path, "bus")}</listen>
              <auth>EXTERNAL</auth>
              <policy context="default">
                <allow send_destination="*" eavesdrop="true"/>
                <allow eavesdrop="true"/>
                <allow own="*"/>
              </policy>
            </busconfig>
            """);
        _daemon = Process.Start(new ProcessStartInfo("dbus-daemon", ["--config-file", config, "--nofork", "--print-address=1"])
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        Address = _daemon.StandardOutput.ReadLine() ?? throw new InvalidOperationException("dbus-daemon didn't start.");
    }

    public string Address { get; }

    /// <summary>A bus of its own, or the test is skipped (not Linux, or no dbus-daemon).</summary>
    public static PrivateBus Start()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/dbus-daemon") && !File.Exists("/bin/dbus-daemon"))
            Assert.Skip("Needs dbus-daemon (Linux).");
        return new PrivateBus();
    }

    public async Task<DBusConnection> ConnectAsync()
    {
        var connection = new DBusConnection(Address);
        await connection.ConnectAsync();
        return connection;
    }

    public void Dispose()
    {
        try
        {
            _daemon.Kill();
            _daemon.WaitForExit();
        }
        catch (InvalidOperationException)
        {
        }
        _daemon.Dispose();
        _folder.Dispose();
    }
}
