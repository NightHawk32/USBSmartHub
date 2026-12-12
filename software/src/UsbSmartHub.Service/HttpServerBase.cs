using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace UsbSmartHub.Service;

/// <summary>
/// Shared plumbing for the two local servers.
///
/// Both are built on <see cref="HttpListener"/> rather than a web framework
/// because this solution carries no NuGet dependencies, and because the whole
/// job is a handful of routes served to one machine.
///
/// Both bind the loopback interface unless told otherwise. That is not just
/// caution: on Windows any other prefix needs an http.sys URL reservation, and
/// an unauthenticated API that switches power rails has no business on a
/// shared network. The headless daemon can set <see cref="BindHost"/> for a
/// test rig whose controller sits on another machine.
/// </summary>
public abstract class HttpServerBase : IDisposable
{
    /// <summary>
    /// One shared shape for every response body: camel case names, indented so
    /// a curl session stays readable, and nulls kept so a caller can tell an
    /// unnamed port from a missing field.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// A failed bind is retried for as long as the server is switched on:
    /// briskly at first, then once every ten seconds.
    ///
    /// The case the quick tries exist for is restarting the application, where
    /// http.sys releases the previous process's port a moment after it exits,
    /// so the first bind can lose a race it would win a second later. The slow
    /// ones cover the other case, some other program holding the port: this is
    /// a tray application that runs for days, and it should come back by itself
    /// once that program exits. Nothing is hidden by retrying, because the rail
    /// says what went wrong for as long as it is going wrong.
    /// </summary>
    private const int QuickRetries = 5;

    private static readonly TimeSpan QuickRetryDelay = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan SlowRetryDelay = TimeSpan.FromSeconds(10);

    private readonly object _lock = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Timer? _retryTimer;
    private int _failedAttempts;
    private bool _wanted;
    private bool _disposed;

    protected HttpServerBase(IHubAccess hubs, string displayName)
    {
        Hubs = hubs;
        DisplayName = displayName;
    }

    /// <summary>Raised whenever <see cref="IsListening"/> or <see cref="LastError"/> changes.</summary>
    public event EventHandler? StateChanged;

    protected IHubAccess Hubs { get; }

    /// <summary>Short name for the UI and for log lines, such as "Web API".</summary>
    public string DisplayName { get; }

    /// <summary>The port currently bound, or the last one attempted.</summary>
    public int Port { get; private set; }

    public bool IsListening { get; private set; }

    /// <summary>Why the last <see cref="Start"/> failed, or null after a good start.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Null or empty for loopback only; otherwise the address or host name to
    /// listen on, with "0.0.0.0", "*" and "+" meaning every interface. Takes
    /// effect at the next <see cref="Start"/>.
    /// </summary>
    public string? BindHost { get; set; }

    private bool BindsLoopbackOnly => string.IsNullOrWhiteSpace(BindHost)
        || BindHost is "127.0.0.1" or "localhost";

    public string BaseUrl => "http://"
        + (BindsLoopbackOnly || BindHost is "0.0.0.0" or "*" or "+" ? "127.0.0.1" : BindHost)
        + ":" + Port.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Binds the loopback interface and begins serving. Returns false and sets
    /// <see cref="LastError"/> rather than throwing, because a port already in
    /// use is a normal thing for the user to fix in the UI, not a reason to
    /// take the application down.
    /// </summary>
    public bool Start(int port)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return false;
            }

            StopLocked();

            Port = port;
            _wanted = true;
            _failedAttempts = 0;

            return TryBind();
        }
    }

    /// <summary>One attempt at binding <see cref="Port"/>. Call under the lock.</summary>
    private bool TryBind()
    {
        var port = Port;

        if (port is < 1 or > 65535)
        {
            LastError = port + " is not a usable port number.";
            IsListening = false;
            Announce();
            return false;
        }

        var listener = new HttpListener();

        if (BindsLoopbackOnly)
        {
            // Two prefixes for one socket: the literal address and the name,
            // because http.sys matches on the Host header the client sent.
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Prefixes.Add($"http://localhost:{port}/");
        }
        else
        {
            var host = BindHost is "0.0.0.0" or "*" ? "+" : BindHost;
            listener.Prefixes.Add($"http://{host}:{port}/");
        }

        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            listener.Close();

            // 183 is ERROR_ALREADY_EXISTS, 32 is ERROR_SHARING_VIOLATION;
            // both mean somebody else holds the port.
            LastError = ex is HttpListenerException { ErrorCode: 183 or 32 }
                ? $"port {port} is already in use"
                : ex.Message;

            IsListening = false;
            _failedAttempts++;

            LastError += ", retrying";
            ScheduleRetry();

            Announce();
            return false;
        }

        _listener = listener;
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoop(listener, _cts.Token));

        IsListening = true;
        LastError = null;
        Announce();
        return true;
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (!IsListening && _listener is null)
            {
                return;
            }

            StopLocked();
            LastError = null;
            Announce();
        }
    }

    private void ScheduleRetry()
    {
        var delay = _failedAttempts <= QuickRetries ? QuickRetryDelay : SlowRetryDelay;

        _retryTimer ??= new Timer(_ => Retry(), null, Timeout.Infinite, Timeout.Infinite);
        _retryTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void Retry()
    {
        lock (_lock)
        {
            // Stop or a new Start may have overtaken this tick.
            if (_disposed || !_wanted || IsListening)
            {
                return;
            }

            TryBind();
        }
    }

    private void StopLocked()
    {
        _wanted = false;
        _failedAttempts = 0;
        _retryTimer?.Change(Timeout.Infinite, Timeout.Infinite);

        _cts?.Cancel();

        // Closing the listener is what wakes the accept loop; it observes the
        // resulting exception and returns.
        _listener?.Close();
        _listener = null;

        _cts?.Dispose();
        _cts = null;

        IsListening = false;
    }

    private void Announce() => StateChanged?.Invoke(this, EventArgs.Empty);

    private async Task AcceptLoop(HttpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext context;

            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The listener was closed, or http.sys tore the request down.
                return;
            }

            try
            {
                Dispatch(context);
            }
            catch (Exception)
            {
                // A failed response must never end the loop.
            }
        }
    }

    /// <summary>
    /// Requests are served one at a time. Every handler either reads a
    /// snapshot or posts a fire and forget command, so it returns in well under
    /// a millisecond, and serial execution means two clients can never
    /// interleave halfway through one. The exceptions are a port power cycle,
    /// which holds the queue for its off time, capped at
    /// <see cref="HubAccess.MaxCycleOffMs"/>, and identify, which holds it for
    /// its blinks, at most about six seconds.
    /// </summary>
    private void Dispatch(HttpListenerContext context)
    {
        try
        {
            if (!OriginIsLocal(context.Request))
            {
                // Stops a web page in the user's browser from reaching this
                // server, which is what the MCP transport spec asks for.
                WriteError(context, 403, "Cross origin requests are refused.");
                return;
            }

            if (context.Request.HttpMethod == "OPTIONS")
            {
                context.Response.StatusCode = 204;
                context.Response.AddHeader("Allow", "GET, POST, PUT, OPTIONS");
                return;
            }

            Handle(context);
        }
        catch (HubRequestException ex)
        {
            WriteError(context, ex.StatusCode, ex.Message);
        }
        catch (JsonException ex)
        {
            WriteError(context, 400, "The request body is not valid JSON: " + ex.Message);
        }
        catch (Exception ex)
        {
            WriteError(context, 500, ex.Message);
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch (Exception)
            {
                // The client hung up first.
            }
        }
    }

    /// <summary>Serves one request. Exceptions are turned into error responses for you.</summary>
    protected abstract void Handle(HttpListenerContext context);

    /// <summary>
    /// True when the request carries no Origin, which is every non browser
    /// client, or one that names this machine.
    /// </summary>
    private static bool OriginIsLocal(HttpListenerRequest request)
    {
        var origin = request.Headers["Origin"];
        if (string.IsNullOrEmpty(origin) || origin == "null")
        {
            return true;
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
               (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The path split into non empty segments, so /api/hubs/ gives two.</summary>
    protected static string[] Segments(HttpListenerRequest request) =>
        (request.Url?.AbsolutePath ?? "/").Split('/', StringSplitOptions.RemoveEmptyEntries);

    protected static string ReadBodyText(HttpListenerRequest request)
    {
        if (!request.HasEntityBody)
        {
            return string.Empty;
        }

        using var reader = new StreamReader(
            request.InputStream, request.ContentEncoding ?? Encoding.UTF8);

        return reader.ReadToEnd();
    }

    /// <summary>
    /// Parses the body as JSON. An empty body is not an error: it gives an
    /// undefined element, and the field helpers below then fall back to the
    /// query string, so PUT .../ports/3?on=true works from a shell.
    /// </summary>
    protected static JsonElement ReadJsonBody(HttpListenerRequest request)
    {
        var text = ReadBodyText(request);
        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        using var document = JsonDocument.Parse(text);

        // Cloned so it outlives the document this using block disposes.
        return document.RootElement.Clone();
    }

    private static bool TryField(JsonElement body, string name, out JsonElement value)
    {
        value = default;

        return body.ValueKind == JsonValueKind.Object &&
               body.TryGetProperty(name, out value);
    }

    /// <summary>
    /// Reads a flag from the body, or failing that from the query string.
    /// Accepts true and false, 1 and 0, and the words on, off, yes and no,
    /// because a test script written in a hurry uses whichever came to mind.
    /// </summary>
    protected static bool? BoolField(HttpListenerRequest request, JsonElement body, string name)
    {
        if (TryField(body, name, out var value))
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Number:
                    return value.GetDouble() != 0;
                case JsonValueKind.String:
                    return ParseBool(value.GetString());
            }
        }

        return ParseBool(request.QueryString[name]);
    }

    private static bool? ParseBool(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "on" or "yes" => true,
        "0" or "false" or "off" or "no" => false,
        _ => null,
    };

    protected static string? StringField(HttpListenerRequest request, JsonElement body, string name)
    {
        if (TryField(body, name, out var value))
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Null => string.Empty,
                _ => value.ToString(),
            };
        }

        return request.QueryString[name];
    }

    protected static int? IntField(HttpListenerRequest request, JsonElement body, string name)
    {
        if (TryField(body, name, out var value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String &&
                int.TryParse(value.GetString(), NumberStyles.Integer,
                             CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return int.TryParse(request.QueryString[name], NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out var fromQuery)
            ? fromQuery
            : null;
    }

    protected static void WriteJson(HttpListenerContext context, int statusCode, object? payload)
    {
        Write(context, statusCode, "application/json; charset=utf-8",
              JsonSerializer.Serialize(payload, Json));
    }

    protected static void WriteText(HttpListenerContext context, int statusCode, string text) =>
        Write(context, statusCode, "text/plain; charset=utf-8", text);

    protected static void Write(HttpListenerContext context, int statusCode,
                                string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// One error shape for the whole API: a status code and a sentence someone
    /// can act on, never a stack trace.
    /// </summary>
    protected static void WriteError(HttpListenerContext context, int statusCode, string message)
    {
        try
        {
            WriteJson(context, statusCode, new Dictionary<string, object>
            {
                ["error"] = message,
                ["status"] = statusCode,
            });
        }
        catch (Exception)
        {
            // Nothing more can be said if even the error will not go out.
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopLocked();

            _retryTimer?.Dispose();
            _retryTimer = null;
        }
    }
}
