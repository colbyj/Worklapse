using Velopack;
using Velopack.Sources;
using Worklapse.Core.Diagnostics;

namespace Worklapse.App.Updates;

/// <summary>
/// Updates from the repository's GitHub releases, in the host process: looked for at start and then every few hours
/// (Worklapse can stay in the tray for days), downloaded in the background, then installed when the host exits, or at
/// once from the main window's bar (which restarts it). Once one is downloaded it stops looking. Only an installed
/// Worklapse updates; one run from a build or a publish folder has nothing to update and never looks. Used from the
/// host's loop: <see cref="Changed"/> is raised there, and the checks' timer posts there.
/// </summary>
public sealed class AppUpdates : IDisposable
{
    private const string Repository = "https://github.com/colbyj/Worklapse";
    // GitHub allows 60 unauthenticated API requests an hour per address; this is far below that.
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);

    private readonly Action<Action> _post;
    private UpdateManager? _manager; // null until an installed Worklapse has looked
    private VelopackAsset? _downloaded;
    private Timer? _timer;
    private bool _checking;

    /// <summary>This Worklapse's version (the release's, which <c>release/release.ps1</c> packs under).</summary>
    public static string CurrentVersion { get; } = typeof(AppUpdates).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// <param name="post">Runs an action on the host's loop.</param>
    public AppUpdates(Action<Action> post) => _post = post;

    /// <summary>The version downloaded and waiting to be installed; null while there's none.</summary>
    public string? ReadyVersion { get; private set; }

    /// <summary>The releases were read and none is newer than this one.</summary>
    public bool IsUpToDate { get; private set; }

    /// <summary><see cref="ReadyVersion"/> or <see cref="IsUpToDate"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Looks for an update now, then every <see cref="CheckInterval"/> until one is downloaded.</summary>
    public void Start()
    {
        _timer = new Timer(_ => _post(() => _ = CheckAsync()), null, CheckInterval, CheckInterval);
        _ = CheckAsync();
    }

    public void Dispose() => _timer?.Dispose();

    /// <summary>
    /// Downloads a newer release if there is one. Failing (offline, say) is only logged; the next check tries again.
    /// </summary>
    private async Task CheckAsync()
    {
        if (_checking || _downloaded is not null)
            return;
        _checking = true;
        try
        {
            var manager = _manager
                ?? new UpdateManager(new GithubSource(Repository, accessToken: null, prerelease: false));
            if (!manager.IsInstalled)
            {
                _timer?.Dispose(); // a build or a publish folder: there's nothing to update, now or later
                return;
            }
            _manager = manager;
            if (await manager.CheckForUpdatesAsync() is not { } update)
            {
                Set(null, upToDate: true);
                return;
            }
            Set(null, upToDate: false);
            await manager.DownloadUpdatesAsync(update);
            _downloaded = update.TargetFullRelease;
            _timer?.Dispose();
            Set(_downloaded.Version.ToString(), upToDate: false);
            Log.Info($"Worklapse {ReadyVersion} is downloaded; it installs when Worklapse quits.");
        }
        catch (Exception ex)
        {
            Log.Error("Looking for an update failed.", ex);
        }
        finally
        {
            _checking = false;
        }
    }

    private void Set(string? readyVersion, bool upToDate)
    {
        if (readyVersion == ReadyVersion && upToDate == IsUpToDate)
            return;
        (ReadyVersion, IsUpToDate) = (readyVersion, upToDate);
        Changed?.Invoke();
    }

    /// <summary>
    /// Has the downloaded update installed once this process has exited (Velopack's updater waits up to a minute for
    /// that), then Worklapse started again if <paramref name="restart"/>. Does nothing when there's no update. The host
    /// calls it last, once the window process has exited.
    /// </summary>
    public void InstallAfterExit(bool restart)
    {
        if (_manager is null || _downloaded is null)
            return;
        try
        {
            // Its progress window shows only when the developer asked for the restart.
            _manager.WaitExitThenApplyUpdates(_downloaded, silent: !restart, restart, restartArgs: []);
        }
        catch (Exception ex)
        {
            Log.Error("The update couldn't be started.", ex);
        }
    }
}
