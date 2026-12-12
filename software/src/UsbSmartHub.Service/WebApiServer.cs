using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace UsbSmartHub.Service;

/// <summary>
/// A small JSON API over the connected hubs, meant for test automation: a
/// Python test can switch a port and read the current it draws with two calls
/// and no USB library.
///
/// Conventions, chosen so a script written against the Python client reads the
/// same way here:
///  * Ports are numbered from 1, as they are silkscreened.
///  * A hub is addressed by serial number, by a unique suffix of one, or by
///    "default" when only one hub is connected.
///  * Every route that changes something waits for the change to show up in a
///    status report and answers with the resulting state, so a test does not
///    have to sleep before measuring.
/// </summary>
public sealed class WebApiServer : HttpServerBase
{
    public const int DefaultPort = 8765;

    public WebApiServer(IHubAccess hubs) : base(hubs, "Web API")
    {
    }

    protected override void Handle(HttpListenerContext context)
    {
        var request = context.Request;
        var segments = Segments(request);

        if (segments.Length == 0)
        {
            WriteText(context, 200, IndexPage());
            return;
        }

        if (!segments[0].Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            throw HubRequestException.NotFound($"No route for {request.Url?.AbsolutePath}.");
        }

        var route = segments.Length > 1 ? segments[1].ToLowerInvariant() : string.Empty;

        switch (route)
        {
            case "health":
                WriteJson(context, 200, Health());
                return;

            case "hubs":
                HandleHubs(context, segments);
                return;

            default:
                throw HubRequestException.NotFound($"No route for {request.Url?.AbsolutePath}.");
        }
    }

    private object Health()
    {
        var hubs = Hubs.GetHubs();

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["product"] = "USB Smart Hub",
            ["api"] = 1,
            ["hubCount"] = hubs.Count,
            ["serials"] = hubs.Select(h => h.Serial).ToArray(),
        };
    }

    /// <summary>
    /// Routes everything under /api/hubs. The path is
    /// /api/hubs[/{hub}[/{resource}[/{port}[/name|/cycle]]]], which is shallow enough
    /// to read off the segments rather than build a route table for.
    /// </summary>
    private void HandleHubs(HttpListenerContext context, string[] segments)
    {
        var request = context.Request;
        var method = request.HttpMethod.ToUpperInvariant();
        var writing = method is "POST" or "PUT" or "PATCH";

        // /api/hubs
        if (segments.Length == 2)
        {
            RequireMethod(method, "GET");

            var all = Hubs.GetHubs();
            WriteJson(context, 200, new Dictionary<string, object?>
            {
                ["count"] = all.Count,
                ["hubs"] = all,
            });
            return;
        }

        var hub = Hubs.ResolveHub(segments[2]);

        // /api/hubs/{hub}
        if (segments.Length == 3)
        {
            RequireMethod(method, "GET");
            WriteJson(context, 200, hub);
            return;
        }

        var body = writing ? ReadJsonBody(request) : default;
        var resource = segments[3].ToLowerInvariant();

        switch (resource)
        {
            case "ports":
                HandlePorts(context, segments, hub, method, body);
                return;

            // Everything below changes the board, so none of it answers to GET.
            case "all":
                RequireMethod(method, "POST", "PUT");
                SetAll(context, hub, RequiredBool(request, body, "on"));
                return;

            case "clear-faults":
                RequireMethod(method, "POST");
                Hubs.ClearFaults(hub.Serial);
                WriteJson(context, 200, Hubs.WaitFor(hub.Serial, h => !h.Fault));
                return;

            case "identify":
                RequireMethod(method, "POST");
                var blinks = IntField(request, body, "blinks") ?? Core.PortSequences.DefaultIdentifyBlinks;
                var identified = Hubs.IdentifyByBlinking(hub.Serial, blinks);
                WriteJson(context, 200, new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["serial"] = hub.Serial,
                    ["blinks"] = blinks,
                    ["port"] = identified.Ports.Count > 0 ? identified.Ports[0] : null,
                });
                return;

            case "auto-off":
                RequireMethod(method, "POST", "PUT");
                var enabled = RequiredBool(request, body, "enabled");
                Hubs.SetAutoOff(hub.Serial, enabled);
                WriteJson(context, 200, Hubs.WaitFor(hub.Serial, h => h.AutoOff == enabled));
                return;

            case "name":
                RequireMethod(method, "POST", "PUT");
                Hubs.RenameHub(hub.Serial, StringField(request, body, "name"));
                WriteJson(context, 200, Hubs.ResolveHub(hub.Serial));
                return;

            default:
                throw HubRequestException.NotFound(
                    $"Hub {hub.Serial} has no '{resource}'. Try ports, all, clear-faults, "
                    + "identify, auto-off or name.");
        }
    }

    private void HandlePorts(HttpListenerContext context, string[] segments,
                             HubSnapshot hub, string method, JsonElement body)
    {
        var request = context.Request;

        // /api/hubs/{hub}/ports
        if (segments.Length == 4)
        {
            RequireMethod(method, "GET");
            WriteJson(context, 200, new Dictionary<string, object?>
            {
                ["serial"] = hub.Serial,
                ["name"] = hub.Name,
                ["count"] = hub.PortCount,
                ["ports"] = hub.Ports,
            });
            return;
        }

        if (!int.TryParse(segments[4], NumberStyles.Integer,
                          CultureInfo.InvariantCulture, out var number))
        {
            throw HubRequestException.BadRequest(
                $"'{segments[4]}' is not a port number. Ports count from 1.");
        }

        var port = hub.Port(number);

        // /api/hubs/{hub}/ports/{n}/name
        if (segments.Length == 6 && segments[5].Equals("name", StringComparison.OrdinalIgnoreCase))
        {
            RequireMethod(method, "POST", "PUT");
            Hubs.RenamePort(hub.Serial, port.Index, StringField(request, body, "name"));
            WritePort(context, Hubs.ResolveHub(hub.Serial), port.Index);
            return;
        }

        // /api/hubs/{hub}/ports/{n}/description
        if (segments.Length == 6 && segments[5].Equals("description", StringComparison.OrdinalIgnoreCase))
        {
            if (method == "GET")
            {
                WriteJson(context, 200, new Dictionary<string, object?>
                {
                    ["serial"] = hub.Serial,
                    ["number"] = port.Number,
                    ["name"] = port.Name,
                    ["description"] = port.Description,
                });
                return;
            }

            RequireMethod(method, "POST", "PUT");
            Hubs.DescribePort(hub.Serial, port.Index, StringField(request, body, "description"));
            WritePort(context, Hubs.ResolveHub(hub.Serial), port.Index);
            return;
        }

        // /api/hubs/{hub}/ports/{n}/cycle
        if (segments.Length == 6 && segments[5].Equals("cycle", StringComparison.OrdinalIgnoreCase))
        {
            RequireMethod(method, "POST");
            var offMs = IntField(request, body, "offMs") ?? HubAccess.DefaultCycleOffMs;
            WritePort(context, Hubs.CyclePort(hub.Serial, port.Index, offMs), port.Index);
            return;
        }

        if (segments.Length != 5)
        {
            throw HubRequestException.NotFound($"No route for {request.Url?.AbsolutePath}.");
        }

        // /api/hubs/{hub}/ports/{n}
        if (method == "GET")
        {
            WriteJson(context, 200, port);
            return;
        }

        RequireMethod(method, "POST", "PUT", "PATCH");

        // A name and a description may be set in the same call as the state,
        // which is convenient when a test rig labels its ports as it claims them.
        var name = StringField(request, body, "name");
        if (name is not null)
        {
            Hubs.RenamePort(hub.Serial, port.Index, name);
        }

        var description = StringField(request, body, "description");
        if (description is not null)
        {
            Hubs.DescribePort(hub.Serial, port.Index, description);
        }

        var on = BoolField(request, body, "on");
        if (on is null && name is null && description is null)
        {
            throw HubRequestException.BadRequest(
                "Send a body such as {\"on\": true}, or a name or description to set.");
        }

        if (on is null)
        {
            WritePort(context, Hubs.ResolveHub(hub.Serial), port.Index);
            return;
        }

        Hubs.SetPort(hub.Serial, port.Index, on.Value);

        var settled = Hubs.WaitFor(hub.Serial,
            h => h.Ports.Count > port.Index && h.Ports[port.Index].On == on.Value);

        WritePort(context, settled, port.Index);
    }

    private void SetAll(HttpListenerContext context, HubSnapshot hub, bool on)
    {
        Hubs.SetAllPorts(hub.Serial, on);

        var settled = Hubs.WaitFor(hub.Serial,
            h => h.Ports.All(p => p.On == on));

        WriteJson(context, 200, settled);
    }

    /// <summary>
    /// Answers with one port out of a snapshot taken after the change, and with
    /// the hub's serial alongside it so a caller that said "default" learns
    /// which board it just switched.
    /// </summary>
    private static void WritePort(HttpListenerContext context, HubSnapshot hub, int index)
    {
        if (index >= hub.Ports.Count)
        {
            throw HubRequestException.NotFound(
                $"Port {index + 1} is gone: hub {hub.Serial} now reports {hub.PortCount}.");
        }

        WriteJson(context, 200, new Dictionary<string, object?>
        {
            ["serial"] = hub.Serial,
            ["port"] = hub.Ports[index],
        });
    }

    private static bool RequiredBool(HttpListenerRequest request, JsonElement body, string name) =>
        BoolField(request, body, name)
        ?? throw HubRequestException.BadRequest(
            $"This route needs a '{name}' flag, as {{\"{name}\": true}} or ?{name}=true.");

    private static void RequireMethod(string method, params string[] allowed)
    {
        if (!allowed.Contains(method))
        {
            throw new HubRequestException(405,
                $"{method} is not allowed here; use {string.Join(" or ", allowed)}.");
        }
    }

    /// <summary>
    /// The root path serves its own documentation. Somebody who opens the base
    /// URL in a browser to check the server is up should not then have to go
    /// looking for the route list.
    /// </summary>
    private string IndexPage()
    {
        var hubs = Hubs.GetHubs();

        var lines = new List<string>
        {
            "USB Smart Hub, local test automation API",
            "",
            "Ports are numbered from 1. {hub} is a serial number, a unique suffix",
            "of one, or 'default' when a single hub is connected.",
            "",
            "  GET  /api/health",
            "  GET  /api/hubs",
            "  GET  /api/hubs/{hub}",
            "  GET  /api/hubs/{hub}/ports",
            "  GET  /api/hubs/{hub}/ports/{n}",
            "  PUT  /api/hubs/{hub}/ports/{n}            {\"on\": true}",
            "  PUT  /api/hubs/{hub}/ports/{n}/name       {\"name\": \"DUT 3\"}",
            "  GET  /api/hubs/{hub}/ports/{n}/description",
            "  PUT  /api/hubs/{hub}/ports/{n}/description {\"description\": \"Pi 5, needs 3 A\"}",
            "  POST /api/hubs/{hub}/ports/{n}/cycle      {\"offMs\": 2000}",
            "  POST /api/hubs/{hub}/all                  {\"on\": false}",
            "  POST /api/hubs/{hub}/clear-faults",
            "  POST /api/hubs/{hub}/identify             {\"blinks\": 3}   blinks port 1",
            "  POST /api/hubs/{hub}/auto-off             {\"enabled\": true}",
            "  PUT  /api/hubs/{hub}/name                 {\"name\": \"Bench 2\"}",
            "",
            "Writes wait for the next status report, so the response body is the",
            "state after the change.",
            "",
        };

        if (hubs.Count == 0)
        {
            lines.Add("No hub is connected right now.");
        }
        else
        {
            lines.Add("Connected:");
            lines.AddRange(hubs.Select(h =>
                $"  {h.Serial}  {h.Name}  {h.PortsOn}/{h.PortCount} on"
                + (h.Simulated ? "  (simulated)" : string.Empty)));
        }

        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }
}
