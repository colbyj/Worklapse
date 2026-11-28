using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Worklapse.App.ViewModels;

/// <summary>
/// The update the host has downloaded, for the rail's update button and Settings' About page; the host looks for updates
/// and installs them (see Updates/AppUpdates).
/// </summary>
public sealed partial class UpdatesViewModel(Action updateNow) : ObservableObject
{
    /// <summary>The version downloaded and waiting to be installed; null while there's none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady), nameof(ReadyText))]
    private string? _readyVersion;

    public bool IsReady => ReadyVersion is not null;

    public string ReadyText => $"Worklapse {ReadyVersion} is ready.";

    /// <summary>The releases were read and none is newer than this one.</summary>
    [ObservableProperty]
    private bool _isUpToDate;

    /// <summary>Update Now: Worklapse quits, the update is installed, and Worklapse starts again.</summary>
    [RelayCommand]
    private void Restart() => updateNow();
}
