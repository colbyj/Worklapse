using System.Diagnostics;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.Hosting;

namespace Worklapse.App.Host;

/// <summary>
/// The window process, from the host's side: Worklapse's own executable started with <see cref="Argument"/> when a
/// window is wanted, which connects back to the host's socket and exits when its last window closes. At most one runs.
/// What is asked of it before it has connected waits; what is asked while it exits waits for the next one. Used on the
/// host's loop.
/// </summary>
internal sealed class WindowProcess
{
    public const string Argument = "--ui";

    /// <summary>Starts it showing only the settings file's error (see <see cref="Program"/>), with no host to connect to.</summary>
    public const string SettingsErrorArgument = "settings-error";

    /// <summary>How long it has to close its windows when told to before it's killed.</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(10);

    private readonly Action<Action> _post;
    private readonly Action<int> _exited;
    private readonly List<HostMessage> _waiting = []; // for the process to come
    private Process? _process;
    private HostPeer? _peer;
    private bool _closing; // it said it's exiting, or was told to
    private bool _killed;

    /// <param name="post">Runs an action on the host's loop.</param>
    /// <param name="exited">Runs on the loop when the process has exited, with its exit code; not when it was killed.</param>
    public WindowProcess(Action<Action> post, Action<int> exited)
    {
        _post = post;
        _exited = exited;
    }

    /// <summary>Running, connected, and not exiting: what's sent now is shown.</summary>
    public bool IsConnected => _peer is not null && !_closing;

    /// <summary>
    /// Sends <paramref name="message"/> to the window process, starting one when none runs. A new one gets
    /// <paramref name="activationToken"/>, so its first window may take the focus.
    /// </summary>
    public void Ask(HostMessage message, string? activationToken = null)
    {
        if (IsConnected && _peer!.Send(message))
            return;
        _waiting.Add(message);
        if (_process is null)
            Start(activationToken);
        // Otherwise it's starting (what waits is sent once it connects), or exiting (a new one starts once it has).
    }

    /// <summary>Sends <paramref name="message"/> if a window process is connected; nothing otherwise.</summary>
    public void Tell(HostMessage message)
    {
        if (IsConnected)
            _peer!.Send(message);
    }

    /// <summary>
    /// The process this started has connected: true, and <paramref name="greet"/> sends it the host's state before what
    /// was asked of it. Any other window process (one started by hand, say) is told to quit.
    /// </summary>
    public bool Accept(HostPeer peer, Action<HostPeer> greet)
    {
        if (_process is null || _peer is not null || _closing || peer.ProcessId != _process.Id)
        {
            peer.Send(new Quit());
            peer.Close();
            return false;
        }
        _peer = peer;
        greet(peer);
        foreach (var message in _waiting)
            peer.Send(message);
        _waiting.Clear();
        return true;
    }

    /// <summary>It said it's exiting (its last window closed), or its connection ended.</summary>
    public void Closing(HostPeer peer)
    {
        if (peer == _peer)
            _closing = true;
    }

    /// <summary>
    /// Tells it to close its windows and exit, and waits for that (killing it if it takes too long). What was waiting
    /// for it is dropped.
    /// </summary>
    public async Task CloseAsync()
    {
        _waiting.Clear();
        if (_process is not { } process)
            return;
        _peer?.Send(new Quit());
        _closing = true;
        using var timeout = new CancellationTokenSource(CloseTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Log.Error("The window process didn't exit when told to; it was ended.");
            _killed = true;
            try
            {
                process.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
    }

    private void Start(string? activationToken)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The running executable is unknown.");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false };
        // Through the dotnet host in a development run (dotnet Worklapse.dll, dotnet run): the assembly first.
        if (Path.GetFileNameWithoutExtension(executable) == "dotnet")
            info.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        info.ArgumentList.Add(Argument);
        // A Wayland desktop lets a new window take the focus with the token the click came with; X11 toolkits read it
        // as a startup id. Never a stale one: the host's own came with its start.
        info.Environment.Remove("XDG_ACTIVATION_TOKEN");
        info.Environment.Remove("DESKTOP_STARTUP_ID");
        if (activationToken is not null)
        {
            info.Environment["XDG_ACTIVATION_TOKEN"] = activationToken;
            info.Environment["DESKTOP_STARTUP_ID"] = activationToken;
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException($"Couldn't start {executable}.");
        }
        catch (Exception ex)
        {
            Log.Error("The window process couldn't be started.", ex);
            _waiting.Clear();
            return;
        }
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => _post(() => OnExited(process));
        (_process, _peer, _closing, _killed) = (process, null, false, false);
        // It may have exited before Exited was subscribed to.
        if (process.HasExited)
            _post(() => OnExited(process));
    }

    private void OnExited(Process process)
    {
        if (process != _process)
            return; // reported already
        var (code, killed) = (process.ExitCode, _killed);
        process.Dispose();
        (_process, _peer, _closing, _killed) = (null, null, false, false);
        if (!killed)
            _exited(code);
        // Asked for while it was exiting (unless what it exited with has started one already).
        if (_waiting.Count > 0 && _process is null)
            Start(activationToken: null);
    }
}
