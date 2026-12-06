using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Threading;
using Velopack;
using Velopack.Sources;

namespace UsbSmartHub.App.ViewModels;

/// <summary>Where the updater currently is, which decides what the rail shows.</summary>
public enum UpdateState
{
    /// <summary>Running from a build folder rather than an installed copy.</summary>
    NotInstalled,
    Idle,
    Checking,
    UpToDate,
    Downloading,
    /// <summary>Downloaded and staged; applied on restart or at the next exit.</summary>
    ReadyToApply,
    Failed,
}

/// <summary>
/// Checks GitHub Releases for a newer build and installs it.
///
/// A new release is downloaded in the background as soon as it is found, but
/// never applied behind the user's back while the app is running: the outputs
/// may be feeding something that should not see the control panel vanish. It
/// is applied either when the user asks for the restart, or quietly when the
/// app next exits, so the following start is already the new version.
/// </summary>
public sealed class UpdateViewModel : ObservableObject, IDisposable
{
    /// <summary>First check after startup, late enough not to slow it down.</summary>
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(15);

    /// <summary>The app usually lives in the tray for days, so keep looking.</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    private readonly SettingsStore _settings;
    private readonly Dispatcher _dispatcher;
    private readonly UpdateManager? _manager;
    private readonly DispatcherTimer _timer;
    private UpdateInfo? _pending;
    private UpdateState _state;
    private string _statusText = string.Empty;
    private int _progress;
    private bool _disposed;

    /// <summary>Raised on the UI thread once an update is staged and ready.</summary>
    public event EventHandler<string>? UpdateReady;

    /// <summary>
    /// Raised just before the process is ended to apply an update, which skips
    /// the normal shutdown path, so whatever must be tidied up does it here.
    /// </summary>
    public event EventHandler? Restarting;

    public UpdateViewModel(SettingsStore settings, Dispatcher dispatcher)
    {
        _settings = settings;
        _dispatcher = dispatcher;

        var repositoryUrl = ReadRepositoryUrl();

        try
        {
            if (!string.IsNullOrEmpty(repositoryUrl))
            {
                var manager = new UpdateManager(new GithubSource(repositoryUrl, accessToken: null, prerelease: false));
                if (manager.IsInstalled)
                {
                    _manager = manager;
                }
            }
        }
        catch (Exception)
        {
            // A damaged install should cost the update check, not the app.
            _manager = null;
        }

        CurrentVersion = _manager?.CurrentVersion?.ToString() ?? AssemblyVersion();

        CheckCommand = new RelayCommand(
            _ => _ = CheckAsync(userInitiated: true),
            _ => _manager is not null && _state is not (UpdateState.Checking or UpdateState.Downloading));

        RestartCommand = new RelayCommand(
            _ => ApplyAndRestart(),
            _ => _state == UpdateState.ReadyToApply);

        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = InitialDelay };
        _timer.Tick += (_, _) =>
        {
            _timer.Interval = CheckInterval;
            if (AutoCheck)
            {
                _ = CheckAsync(userInitiated: false);
            }
        };

        if (_manager is null)
        {
            SetState(UpdateState.NotInstalled, "Development build, updates are off");
        }
        else
        {
            SetState(UpdateState.Idle, string.Empty);
            _timer.Start();
        }
    }

    /// <summary>The running version, as the installer recorded it.</summary>
    public string CurrentVersion { get; }

    public string VersionText => $"Version {CurrentVersion}";

    /// <summary>False in a development build, which hides the update controls.</summary>
    public bool IsSupported => _manager is not null;

    public UpdateState State => _state;

    public string StatusText => _statusText;

    /// <summary>Download progress, 0 to 100.</summary>
    public int Progress => _progress;

    public bool IsReadyToApply => _state == UpdateState.ReadyToApply;

    /// <summary>The manual check is replaced by the restart button once staged.</summary>
    public bool ShowCheckButton => IsSupported && !IsReadyToApply;

    public bool HasError => _state == UpdateState.Failed;

    /// <summary>The version waiting to be applied, or null.</summary>
    public string? PendingVersion => _pending?.TargetFullRelease.Version.ToString();

    public bool AutoCheck
    {
        get => _settings.Settings.CheckForUpdates;
        set
        {
            if (_settings.Settings.CheckForUpdates == value)
            {
                return;
            }

            _settings.Settings.CheckForUpdates = value;
            _settings.SaveDeferred();
            OnPropertyChanged();
        }
    }

    public RelayCommand CheckCommand { get; }

    public RelayCommand RestartCommand { get; }

    /// <summary>
    /// Looks for a newer release and, when there is one, downloads it. A check
    /// started by the timer stays silent when it fails, since a laptop that is
    /// offline is not news; one the user asked for says what went wrong.
    /// </summary>
    public async Task CheckAsync(bool userInitiated)
    {
        if (_manager is null || _disposed
            || _state is UpdateState.Checking or UpdateState.Downloading or UpdateState.ReadyToApply)
        {
            return;
        }

        SetState(UpdateState.Checking, "Checking for updates...");

        try
        {
            var info = await _manager.CheckForUpdatesAsync().ConfigureAwait(true);

            if (info is null)
            {
                SetState(UpdateState.UpToDate, $"Up to date, checked {DateTime.Now:HH:mm}");
                return;
            }

            var version = info.TargetFullRelease.Version.ToString();
            SetProgress(0);
            SetState(UpdateState.Downloading, $"Downloading {version}...");

            await _manager.DownloadUpdatesAsync(info, p => _dispatcher.BeginInvoke(() =>
            {
                SetProgress(p);
                if (_state == UpdateState.Downloading)
                {
                    SetStatus($"Downloading {version}... {p}%");
                }
            })).ConfigureAwait(true);

            _pending = info;
            OnPropertyChanged(nameof(PendingVersion));
            SetState(UpdateState.ReadyToApply, $"Version {version} is ready");

            UpdateReady?.Invoke(this, version);
        }
        catch (Exception ex)
        {
            SetState(
                userInitiated ? UpdateState.Failed : UpdateState.Idle,
                userInitiated ? $"Update check failed: {Shorten(ex.Message)}" : string.Empty);
        }
    }

    /// <summary>Applies the staged update now and starts the new version.</summary>
    public void ApplyAndRestart()
    {
        if (_manager is null || _pending is null)
        {
            return;
        }

        try
        {
            // Pass the window state on, so a tray only instance comes back
            // as one rather than popping a window up after an update.
            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();

            // Settings first: the update helper ends this process without
            // running the usual shutdown path.
            _settings.SaveNow();
            Restarting?.Invoke(this, EventArgs.Empty);
            _manager.ApplyUpdatesAndRestart(_pending, args);
        }
        catch (Exception ex)
        {
            SetState(UpdateState.Failed, $"Could not apply the update: {Shorten(ex.Message)}");
        }
    }

    /// <summary>
    /// Called on the way out: a staged update is handed to the Velopack helper,
    /// which waits for this process to end, swaps the files in and does not
    /// restart, so exiting stays exiting.
    /// </summary>
    public void ApplyOnExit()
    {
        if (_manager is null || _pending is null)
        {
            return;
        }

        try
        {
            _manager.WaitExitThenApplyUpdates(_pending, silent: true, restart: false);
        }
        catch (Exception)
        {
            // Nothing to tell anyone at this point; the next check finds it again.
        }
    }

    private void SetState(UpdateState state, string status)
    {
        _state = state;
        _statusText = status;
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsReadyToApply));
        OnPropertyChanged(nameof(ShowCheckButton));
        OnPropertyChanged(nameof(HasError));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void SetStatus(string status)
    {
        _statusText = status;
        OnPropertyChanged(nameof(StatusText));
    }

    private void SetProgress(int progress)
    {
        _progress = progress;
        OnPropertyChanged(nameof(Progress));
    }

    private static string Shorten(string message)
    {
        var line = message.Split('\n')[0].Trim();
        return line.Length > 120 ? line[..117] + "..." : line;
    }

    private static string? ReadRepositoryUrl() =>
        typeof(UpdateViewModel).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "UpdateRepositoryUrl")?.Value;

    private static string AssemblyVersion()
    {
        var info = typeof(UpdateViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (string.IsNullOrEmpty(info))
        {
            return typeof(UpdateViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        // Drop the "+commit" suffix the SDK appends.
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
    }
}
