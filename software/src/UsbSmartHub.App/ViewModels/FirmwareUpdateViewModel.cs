using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using UsbSmartHub.Core.Bootloader;

namespace UsbSmartHub.App.ViewModels;

/// <summary>
/// A firmware update as the window shows it: a banner with a stage line and a
/// progress bar.
///
/// It belongs to the main view model rather than to the hub being updated,
/// because that hub's view model is disposed the moment the board drops off
/// USB to restart into the bootloader, and a new one is made when the board
/// comes back with its new firmware. The update has to outlive both.
/// </summary>
public sealed class FirmwareUpdateViewModel : ObservableObject
{
    private CancellationTokenSource? _cancel;
    private bool _isVisible;
    private bool _isRunning;
    private bool _hasFailed;
    private string _title = string.Empty;
    private string _message = string.Empty;
    private double _fraction;
    private bool _isIndeterminate;

    public FirmwareUpdateViewModel()
    {
        DismissCommand = new RelayCommand(_ => IsVisible = false, _ => !IsRunning);
        CancelCommand = new RelayCommand(_ => _cancel?.Cancel(), _ => IsRunning);
    }

    public RelayCommand DismissCommand { get; }

    public RelayCommand CancelCommand { get; }

    public bool IsVisible
    {
        get => _isVisible;
        private set => SetProperty(ref _isVisible, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                CommandManagerRequery();
            }
        }
    }

    public bool HasFailed
    {
        get => _hasFailed;
        private set => SetProperty(ref _hasFailed, value);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    /// <summary>0..1 while writing.</summary>
    public double Fraction
    {
        get => _fraction;
        private set => SetProperty(ref _fraction, value);
    }

    /// <summary>True for the stages that have no measure of progress.</summary>
    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        private set => SetProperty(ref _isIndeterminate, value);
    }

    /// <summary>
    /// Asks for an image and a confirmation, then runs the update. Called on
    /// the UI thread; returns once the update has finished or failed.
    /// </summary>
    public async Task RunAsync(Window? owner, string serial, string boardName)
    {
        if (IsRunning)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Firmware for {boardName}",
            Filter = "USB Smart Hub firmware (*.bin)|*.bin|All files (*.*)|*.*",
        };

        if (dialog.ShowDialog(owner) != true)
        {
            return;
        }

        FirmwareImage image;
        try
        {
            image = FirmwareImage.Load(dialog.FileName);
        }
        catch (BootloaderException ex)
        {
            MessageBox.Show(owner!, ex.Message, "Not a usable firmware image",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(
            owner!,
            $"Update {boardName} to firmware {image.Version.ToString(3)}?\n\n"
            + "Every output on this board switches off while it updates, and stays off "
            + "until something switches it on again. The update takes about ten seconds.",
            "Update firmware",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        Title = $"Updating {boardName} to {image.Version.ToString(3)}";
        Message = "Starting";
        Fraction = 0;
        IsIndeterminate = true;
        HasFailed = false;
        IsVisible = true;
        IsRunning = true;

        _cancel = new CancellationTokenSource();

        // Progress<T> captures this, the UI thread, so reports land here.
        var progress = new Progress<FirmwareUpdateProgress>(OnProgress);

        try
        {
            var version = await Task.Run(
                () => FirmwareUpdater.UpdateAsync(image, serial, progress, _cancel.Token));

            Title = $"{boardName} updated";
            Message = $"Running firmware {version.ToString(3)}.";
            Fraction = 1;
            IsIndeterminate = false;
        }
        catch (OperationCanceledException)
        {
            Fail("Update cancelled. If the board had started erasing, it waits in the bootloader; "
                 + "update it again to finish.");
        }
        catch (BootloaderException ex)
        {
            Fail(ex.Message);
        }
        catch (Exception ex)
        {
            Fail("Unexpected error: " + ex.Message);
        }
        finally
        {
            IsRunning = false;
            _cancel.Dispose();
            _cancel = null;
        }
    }

    private void OnProgress(FirmwareUpdateProgress p)
    {
        Message = p.Message;
        IsIndeterminate = p.Stage != FirmwareUpdateStage.Writing;
        Fraction = p.Fraction;
    }

    private void Fail(string message)
    {
        Title = "Firmware update failed";
        Message = message;
        HasFailed = true;
        IsIndeterminate = false;
    }

    private static void CommandManagerRequery() =>
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
}
