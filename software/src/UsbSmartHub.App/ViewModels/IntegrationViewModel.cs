using System;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using UsbSmartHub.Service;

namespace UsbSmartHub.App.ViewModels;

/// <summary>
/// One of the two local servers as the UI sees it: a switch, an editable port
/// number and a line saying where it is listening or why it is not.
///
/// The port is editable because the defaults will sometimes be taken already,
/// and a server that silently failed to bind is the kind of thing that costs an
/// afternoon. Editing it restarts the listener as soon as the number parses.
/// </summary>
public sealed class IntegrationViewModel : ObservableObject, IDisposable
{
    private readonly HttpServerBase _server;
    private readonly ServerSettings _settings;
    private readonly SettingsStore _store;
    private readonly Dispatcher _dispatcher;
    private readonly int _defaultPort;

    private string _portText;
    private bool _disposed;

    /// <param name="title">Name shown in the rail, such as "Web API".</param>
    /// <param name="subtitle">One line saying who the server is for.</param>
    /// <param name="urlSuffix">
    /// Appended to the base URL to make the address a user should actually use,
    /// which for MCP is the /mcp endpoint rather than the root.
    /// </param>
    /// <param name="enabledOverride">
    /// Set by a command line switch, which wins over the saved preference for
    /// this run without overwriting it.
    /// </param>
    public IntegrationViewModel(string title, string subtitle, string urlSuffix,
                                HttpServerBase server, ServerSettings settings,
                                int defaultPort, SettingsStore store, Dispatcher dispatcher,
                                bool? enabledOverride = null, int? portOverride = null)
    {
        Title = title;
        Subtitle = subtitle;
        UrlSuffix = urlSuffix;

        _server = server;
        _settings = settings;
        _store = store;
        _dispatcher = dispatcher;
        _defaultPort = defaultPort;

        // A port of zero means the settings file never carried one, so the
        // built in default applies.
        if (portOverride is { } forcedPort)
        {
            _settings.Port = forcedPort;
        }
        else if (_settings.Port is < 1 or > 65535)
        {
            _settings.Port = defaultPort;
        }

        _portText = _settings.Port.ToString(CultureInfo.InvariantCulture);

        // The switch drives a command and reads its state one way, the same way
        // the channel switches do. A two way IsChecked binding inside a data
        // template can push the control's own default back into the view model
        // before the template has a data context, which would quietly stop a
        // server the user never touched.
        ToggleCommand = new RelayCommand(() => Enabled = !Enabled);

        CopyUrlCommand = new RelayCommand(CopyUrl, _ => _server.IsListening);
        ResetPortCommand = new RelayCommand(() => PortText = _defaultPort.ToString(CultureInfo.InvariantCulture));

        _server.StateChanged += OnServerStateChanged;

        if (enabledOverride is { } forcedEnabled)
        {
            _settings.Enabled = forcedEnabled;
        }

        if (_settings.Enabled)
        {
            _server.Start(_settings.Port);
        }
    }

    public string Title { get; }

    public string Subtitle { get; }

    /// <summary>Appended to the base URL, empty for the web API and /mcp for MCP.</summary>
    public string UrlSuffix { get; }

    /// <summary>Starts or stops the server, driven by the switch in the rail.</summary>
    public RelayCommand ToggleCommand { get; }

    public RelayCommand CopyUrlCommand { get; }

    public RelayCommand ResetPortCommand { get; }

    /// <summary>
    /// Drives the switch in the rail. Persisted, so a server turned off stays
    /// off across restarts.
    /// </summary>
    public bool Enabled
    {
        get => _settings.Enabled;
        set
        {
            if (_settings.Enabled == value)
            {
                return;
            }

            _settings.Enabled = value;
            _store.SaveDeferred();

            if (value)
            {
                _server.Start(_settings.Port);
            }
            else
            {
                _server.Stop();
            }

            OnPropertyChanged();
            RaiseStatus();
        }
    }

    /// <summary>
    /// The listening port as the UI edits it. Kept as text so a half typed
    /// number does not thrash the listener; a value outside 1..65535 is left in
    /// the box and simply not applied.
    /// </summary>
    public string PortText
    {
        get => _portText;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (!SetProperty(ref _portText, trimmed))
            {
                return;
            }

            if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ||
                port is < 1 or > 65535 ||
                port == _settings.Port)
            {
                RaiseStatus();
                return;
            }

            _settings.Port = port;
            _store.SaveDeferred();

            if (Enabled)
            {
                _server.Start(port);
            }

            RaiseStatus();
        }
    }

    public bool IsListening => _server.IsListening;

    /// <summary>True when the server was asked to run and could not.</summary>
    public bool HasError => Enabled && !_server.IsListening;

    /// <summary>The address to hand a client, valid only while listening.</summary>
    public string Url => _server.BaseUrl + UrlSuffix;

    /// <summary>
    /// The one line under the title: the address when all is well, the reason
    /// when it is not.
    /// </summary>
    public string StatusText
    {
        get
        {
            if (!Enabled)
            {
                return "off";
            }

            if (_server.IsListening)
            {
                return Url;
            }

            return _server.LastError is { Length: > 0 } error
                ? error
                : "not listening";
        }
    }

    private void CopyUrl(object? _)
    {
        try
        {
            Clipboard.SetText(Url);
        }
        catch (Exception)
        {
            // The clipboard is occasionally locked by another process, and
            // failing to copy a URL is not worth a dialog.
        }
    }

    private void OnServerStateChanged(object? sender, EventArgs e)
    {
        // The server raises this from its own thread when a bind fails.
        if (_dispatcher.CheckAccess())
        {
            RaiseStatus();
        }
        else if (!_dispatcher.HasShutdownStarted)
        {
            _dispatcher.BeginInvoke(RaiseStatus);
        }
    }

    private void RaiseStatus()
    {
        OnPropertyChanged(nameof(IsListening));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Url));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _server.StateChanged -= OnServerStateChanged;
        _server.Dispose();
    }
}
