using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace UsbSmartHub.App;

/// <summary>A small modal question with a cancel and a confirm button.</summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Asks over <paramref name="owner"/> and answers true only for the confirm
    /// button; closing the window or Escape counts as cancel.
    /// </summary>
    public static async Task<bool> AskAsync(Window owner, string title, string message, string confirmText)
    {
        var dialog = new ConfirmDialog { Title = title };
        dialog.HeadingText.Text = title;
        dialog.MessageText.Text = message;
        dialog.ConfirmButton.Content = confirmText;

        return await dialog.ShowDialog<bool?>(owner) == true;
    }

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
