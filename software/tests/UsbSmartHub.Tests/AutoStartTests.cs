using System;
using System.IO;
using UsbSmartHub.Service;
using Xunit;

namespace UsbSmartHub.Tests;

public sealed class AutoStartTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "usbsmarthub-autostart-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Linux_entry_round_trips_and_starts_in_the_background()
    {
        var autoStart = new LinuxAutoStart(_dir, "UsbSmartHub");
        Assert.False(autoStart.IsEnabled);
        Assert.Null(autoStart.RegisteredExecutable);

        autoStart.Enable("/opt/USB Smart Hub/UsbSmartHub.AppImage");

        Assert.True(autoStart.IsEnabled);
        Assert.Equal("/opt/USB Smart Hub/UsbSmartHub.AppImage", autoStart.RegisteredExecutable);
        Assert.EndsWith("usbsmarthub.desktop", autoStart.FilePath);

        var text = File.ReadAllText(autoStart.FilePath);
        Assert.StartsWith("[Desktop Entry]\n", text);
        Assert.Contains("Exec=\"/opt/USB Smart Hub/UsbSmartHub.AppImage\" --background\n", text);

        autoStart.Disable();
        Assert.False(autoStart.IsEnabled);
        Assert.False(File.Exists(autoStart.FilePath));

        // Removing what is not there is not an error.
        autoStart.Disable();
    }

    [Theory]
    [InlineData("/home/a/plain")]
    [InlineData("/home/a/with space/app")]
    [InlineData("/home/a/odd\"quote$dollar`tick\\slash%percent/app")]
    public void Linux_exec_quoting_survives_awkward_paths(string path)
    {
        var exec = LinuxAutoStart.QuoteExecArgument(path) + " --background";
        Assert.Equal(path, LinuxAutoStart.ParseExecutable(exec));
    }

    [Theory]
    [InlineData("Hidden=true")]
    [InlineData("X-GNOME-Autostart-enabled=false")]
    public void Linux_entry_switched_off_by_the_desktop_reads_as_off(string flag)
    {
        var autoStart = new LinuxAutoStart(_dir, "UsbSmartHub");
        autoStart.Enable("/usr/bin/app");

        var text = File.ReadAllText(autoStart.FilePath).Replace("X-GNOME-Autostart-enabled=true", flag);
        File.WriteAllText(autoStart.FilePath, text);

        Assert.False(autoStart.IsEnabled);

        // Turning it on from the app wins again.
        autoStart.Enable("/usr/bin/app");
        Assert.True(autoStart.IsEnabled);
    }

    [Fact]
    public void Repair_follows_a_moved_copy_but_leaves_a_working_entry_alone()
    {
        var autoStart = new LinuxAutoStart(_dir, "UsbSmartHub");
        var here = Path.Combine(_dir, "here");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(here, string.Empty);

        // Not enabled: nothing is created.
        Assert.False(autoStart.RepairIfMoved(here));
        Assert.False(autoStart.IsEnabled);

        // Points at a file that exists: a second copy must not take it over.
        autoStart.Enable(here);
        Assert.False(autoStart.RepairIfMoved("/somewhere/else"));
        Assert.Equal(here, autoStart.RegisteredExecutable);

        // Points at a file that is gone: follow this copy.
        autoStart.Enable(Path.Combine(_dir, "moved-away"));
        Assert.True(autoStart.RepairIfMoved(here));
        Assert.Equal(here, autoStart.RegisteredExecutable);
    }

    [Theory]
    [InlineData("\"C:\\Users\\a\\AppData\\Local\\UsbSmartHub\\current\\UsbSmartHub.exe\" --background",
                "C:\\Users\\a\\AppData\\Local\\UsbSmartHub\\current\\UsbSmartHub.exe")]
    [InlineData("C:\\Tools\\UsbSmartHub.exe --background", "C:\\Tools\\UsbSmartHub.exe")]
    [InlineData("C:\\Tools\\UsbSmartHub.exe", "C:\\Tools\\UsbSmartHub.exe")]
    [InlineData("", null)]
    public void Windows_run_value_parses_back_to_the_executable(string command, string? expected)
    {
        Assert.Equal(expected, WindowsRunCommand.ParseExecutable(command));
    }

    [Fact]
    public void Windows_command_line_is_quoted_and_starts_in_the_background()
    {
        Assert.Equal("\"C:\\Program Files\\Hub\\UsbSmartHub.exe\" --background",
                     WindowsRunCommand.CommandLine("C:\\Program Files\\Hub\\UsbSmartHub.exe"));
    }

    /// <summary>
    /// The real HKCU Run key, under a name nothing else uses, so the user's
    /// own entry is never touched.
    /// </summary>
    [Fact]
    public void Windows_run_key_round_trips()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var autoStart = new WindowsAutoStart("UsbSmartHubTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.False(autoStart.IsEnabled);

            autoStart.Enable(@"C:\Some Folder\UsbSmartHub.exe");
            Assert.True(autoStart.IsEnabled);
            Assert.Equal(@"C:\Some Folder\UsbSmartHub.exe", autoStart.RegisteredExecutable);

            autoStart.Disable();
            Assert.False(autoStart.IsEnabled);
            Assert.Null(autoStart.RegisteredExecutable);
        }
        finally
        {
            autoStart.Disable();
        }
    }
}
