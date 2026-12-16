using System;
using UsbSmartHub.Service;

namespace UsbSmartHub.App.ViewModels;

/// <summary>
/// The "start with the system" switch in the rail. Turning it on makes the app
/// start at login, hidden in the tray; the operating system's own entry is the
/// state, so the switch is read back from it rather than from settings.json.
/// </summary>
public sealed class AutoStartViewModel : ObservableObject
{
    private readonly AutoStart? _autoStart;
    private string _statusText = string.Empty;

    public AutoStartViewModel(AutoStart? autoStart)
    {
        _autoStart = autoStart;

        // A portable copy that was moved leaves an entry pointing at nothing;
        // follow it to wherever this copy now lives.
        try
        {
            var executable = AutoStart.CurrentExecutable();
            if (_autoStart is not null && executable is not null)
            {
                _autoStart.RepairIfMoved(executable);
            }
        }
        catch (Exception)
        {
            // Not worth a word at startup; the switch shows the real state.
        }
    }

    public bool IsSupported => _autoStart is not null;

    public string Title => OperatingSystem.IsWindows() ? "Start with Windows" : "Start at login";

    public string Subtitle => "Opens minimised to the tray";

    public string StatusText => _statusText;

    public bool HasError => _statusText.Length > 0;

    public bool Enabled
    {
        get
        {
            try
            {
                return _autoStart?.IsEnabled ?? false;
            }
            catch (Exception)
            {
                return false;
            }
        }
        set
        {
            if (_autoStart is null || value == Enabled)
            {
                return;
            }

            try
            {
                if (value)
                {
                    var executable = AutoStart.CurrentExecutable()
                        ?? throw new InvalidOperationException("the app's own path is unknown");
                    _autoStart.Enable(executable);
                }
                else
                {
                    _autoStart.Disable();
                }

                SetStatus(string.Empty);
            }
            catch (Exception ex)
            {
                SetStatus($"Could not change the startup entry: {ex.Message}");
            }

            // Read back, so a failed write shows the switch where it really is.
            OnPropertyChanged();
        }
    }

    private void SetStatus(string text)
    {
        _statusText = text;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasError));
    }
}
