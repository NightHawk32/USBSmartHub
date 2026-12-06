using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UsbSmartHub.App;

/// <summary>
/// Keeps one copy of the application per user, on Windows and Linux alike.
///
/// Ownership is an exclusively opened lock file: the operating system releases
/// it when the process dies, however it dies, so a crash never leaves a stale
/// lock behind. Activation goes over a named pipe, which .NET maps to a pipe on
/// Windows and to a Unix domain socket on Linux.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private static readonly string PipeName = $"usbSmartHub-{Sanitise(Environment.UserName)}";

    private readonly FileStream _lock;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>Raised on a thread pool thread when another launch asked for the window.</summary>
    public event EventHandler? ActivationRequested;

    private SingleInstance(FileStream lockFile)
    {
        _lock = lockFile;
        _ = Task.Run(() => ListenAsync(_cts.Token));
    }

    /// <summary>Returns the instance, or null when another copy already runs.</summary>
    public static SingleInstance? TryAcquire()
    {
        try
        {
            var path = LockPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new SingleInstance(stream);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // An unusable lock location should not stop the app; run unguarded.
            return new SingleInstance(new FileStream(Path.GetTempFileName(), FileMode.Open,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
        }
    }

    /// <summary>Asks the running copy to show its window. Best effort.</summary>
    public static void SignalFirstInstance(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(2000);
            var message = Encoding.UTF8.GetBytes("show\n");
            client.Write(message, 0, message.Length);
            client.Flush();
        }
        catch (Exception)
        {
            // The first copy is starting up or shutting down; nothing to do.
        }
    }

    private async Task ListenAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(token).ConfigureAwait(false);

                var buffer = new byte[64];
                var read = await server.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read > 0 && Encoding.UTF8.GetString(buffer, 0, read).StartsWith("show", StringComparison.Ordinal))
                {
                    ActivationRequested?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                // A client that hung up half way; listen again after a breath.
                await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static string LockPath()
    {
        var root = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime
                ? runtime
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");

        return Path.Combine(root, "usbSmartHub", "instance.lock");
    }

    private static string Sanitise(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            builder.Append(char.IsLetterOrDigit(c) ? c : '_');
        }

        return builder.ToString();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _lock.Dispose();
    }
}
