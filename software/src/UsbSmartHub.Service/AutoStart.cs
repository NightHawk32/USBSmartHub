using System;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace UsbSmartHub.Service;

/// <summary>
/// Starts the desktop application when the user logs in, hidden in the tray.
///
/// The operating system's own entry is the only record of whether this is on:
/// nothing is kept in settings.json, so the switch in the app always agrees
/// with what will actually happen at the next login, even after the entry was
/// switched off in Task Manager or deleted by hand.
///
/// On Windows that entry is a value under the per user Run key, which needs no
/// administrator rights and shows up in Task Manager's startup list. On Linux it
/// is a desktop file in the XDG autostart folder, which every common desktop
/// honours.
/// </summary>
public abstract class AutoStart
{
    /// <summary>The switch that makes the app start hidden in the tray.</summary>
    public const string BackgroundSwitch = "--background";

    /// <summary>The name of the Run value and of the desktop file.</summary>
    public const string DefaultName = "UsbSmartHub";

    /// <summary>
    /// The implementation for this machine, or null where there is none. The
    /// name is only ever changed by the tests, which must not touch the real
    /// entry.
    /// </summary>
    public static AutoStart? ForCurrentPlatform(string name = DefaultName)
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsAutoStart(name);
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxAutoStart(LinuxAutoStart.DefaultDirectory(), name);
        }

        return null;
    }

    /// <summary>
    /// The file a login should start. An AppImage runs from a temporary mount
    /// that is gone after a reboot, so for one the AppImage itself is used,
    /// which its runtime puts in APPIMAGE.
    /// </summary>
    public static string? CurrentExecutable()
    {
        var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        if (!string.IsNullOrEmpty(appImage) && File.Exists(appImage))
        {
            return appImage;
        }

        return Environment.ProcessPath;
    }

    /// <summary>True when the next login will start the app.</summary>
    public abstract bool IsEnabled { get; }

    /// <summary>The executable the entry starts, or null when there is no entry.</summary>
    public abstract string? RegisteredExecutable { get; }

    /// <summary>Creates or replaces the entry so that it starts this executable.</summary>
    public abstract void Enable(string executable);

    /// <summary>Removes the entry. Doing so when there is none is not an error.</summary>
    public abstract void Disable();

    /// <summary>
    /// Points an existing entry at <paramref name="executable"/> when the file
    /// it names is gone, as after a portable copy was moved. An entry that
    /// still works is left alone, so a development build started next to an
    /// installed copy cannot take the entry over.
    /// </summary>
    /// <returns>True when the entry was rewritten.</returns>
    public bool RepairIfMoved(string executable)
    {
        var registered = RegisteredExecutable;
        if (!IsEnabled || registered is null || File.Exists(registered)
            || string.Equals(registered, executable, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Enable(executable);
        return true;
    }
}

/// <summary>
/// HKCU\Software\Microsoft\Windows\CurrentVersion\Run, plus the flag Task
/// Manager keeps beside it when an entry is disabled there.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAutoStart : AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>
    /// Task Manager and Settings > Apps > Startup switch an entry off here
    /// rather than deleting it. The first byte is even when the entry is on.
    /// </summary>
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private readonly string _name;

    public WindowsAutoStart(string name)
    {
        _name = name;
    }

    public override bool IsEnabled => ReadCommand() is not null && !DisabledInTaskManager();

    public override string? RegisteredExecutable => WindowsRunCommand.ParseExecutable(ReadCommand());

    public override void Enable(string executable)
    {
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey, writable: true))
        {
            run.SetValue(_name, WindowsRunCommand.CommandLine(executable), RegistryValueKind.String);
        }

        // Turning it on here has to win over an earlier "Disable" in Task
        // Manager, or the switch would flip back on the next read.
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
        approved?.DeleteValue(_name, throwOnMissingValue: false);
    }

    public override void Disable()
    {
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
        {
            run?.DeleteValue(_name, throwOnMissingValue: false);
        }

        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
        approved?.DeleteValue(_name, throwOnMissingValue: false);
    }

    private string? ReadCommand()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        return run?.GetValue(_name) as string is { Length: > 0 } command ? command : null;
    }

    private bool DisabledInTaskManager()
    {
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return approved?.GetValue(_name) is byte[] { Length: > 0 } flags && (flags[0] & 1) != 0;
    }
}

/// <summary>
/// The text of a Windows Run value. Plain string handling, kept apart from
/// <see cref="WindowsAutoStart"/> so it can be used and tested anywhere.
/// </summary>
public static class WindowsRunCommand
{
    /// <summary>The Run value as written, quoted path and switch.</summary>
    public static string CommandLine(string executable) => $"\"{executable}\" {AutoStart.BackgroundSwitch}";

    /// <summary>The path out of a Run value, quoted or not.</summary>
    public static string? ParseExecutable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        command = command.Trim();
        if (command[0] == '"')
        {
            var end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : null;
        }

        var space = command.IndexOf(' ');
        return space > 0 ? command[..space] : command;
    }
}

/// <summary>
/// A desktop file in $XDG_CONFIG_HOME/autostart, per the freedesktop.org
/// Desktop Application Autostart specification.
/// </summary>
public sealed class LinuxAutoStart : AutoStart
{
    private readonly string _path;

    public LinuxAutoStart(string directory, string name)
    {
        _path = Path.Combine(directory, name.ToLowerInvariant() + ".desktop");
    }

    public string FilePath => _path;

    public static string DefaultDirectory()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config))
        {
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }

        return Path.Combine(config, "autostart");
    }

    public override bool IsEnabled
    {
        get
        {
            var text = ReadFile();
            if (text is null || ExecLine(text) is null)
            {
                return false;
            }

            // Both are how a desktop's own startup settings switch an entry off
            // without deleting it.
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Equals("Hidden=true", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("X-GNOME-Autostart-enabled=false", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
    }

    public override string? RegisteredExecutable
    {
        get
        {
            var exec = ExecLine(ReadFile());
            return exec is null ? null : ParseExecutable(exec);
        }
    }

    public override void Enable(string executable)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = _path + ".tmp";
        File.WriteAllText(temp, DesktopFile(executable), new UTF8Encoding(false));
        File.Move(temp, _path, overwrite: true);
    }

    public override void Disable()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    public static string DesktopFile(string executable) =>
        "[Desktop Entry]\n"
        + "Type=Application\n"
        + "Name=USB Smart Hub\n"
        + "Comment=Starts the USB Smart Hub control panel in the tray\n"
        + $"Exec={QuoteExecArgument(executable)} {BackgroundSwitch}\n"
        + "Icon=usbsmarthub\n"
        + "Terminal=false\n"
        + "X-GNOME-Autostart-enabled=true\n";

    /// <summary>
    /// Quotes one Exec argument. Inside the quotes ", `, $ and \ take a
    /// backslash; the whole value is then a desktop file string, where a
    /// backslash is itself escaped, and % is the field code marker.
    /// </summary>
    public static string QuoteExecArgument(string argument)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in argument)
        {
            if (c is '"' or '`' or '$' or '\\')
            {
                quoted.Append('\\');
            }

            quoted.Append(c);
        }

        quoted.Append('"');

        return quoted.ToString().Replace("\\", "\\\\").Replace("%", "%%");
    }

    /// <summary>The first argument of an Exec value, undoing <see cref="QuoteExecArgument"/>.</summary>
    public static string? ParseExecutable(string exec)
    {
        exec = exec.Replace("%%", "%").Replace("\\\\", "\\").Trim();
        if (exec.Length == 0)
        {
            return null;
        }

        if (exec[0] != '"')
        {
            var space = exec.IndexOf(' ');
            return space > 0 ? exec[..space] : exec;
        }

        var result = new StringBuilder();
        for (var i = 1; i < exec.Length; i++)
        {
            var c = exec[i];
            if (c == '\\' && i + 1 < exec.Length)
            {
                result.Append(exec[++i]);
            }
            else if (c == '"')
            {
                return result.ToString();
            }
            else
            {
                result.Append(c);
            }
        }

        return null;
    }

    private string? ReadFile()
    {
        try
        {
            return File.Exists(_path) ? File.ReadAllText(_path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string? ExecLine(string? text)
    {
        if (text is null)
        {
            return null;
        }

        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Exec=", StringComparison.Ordinal))
            {
                return trimmed[5..];
            }
        }

        return null;
    }
}
