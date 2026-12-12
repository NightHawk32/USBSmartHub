using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace UsbSmartHub.Service;

/// <summary>
/// A Model Context Protocol server, so an AI tool can read the hub and switch
/// its ports.
///
/// The transport is Streamable HTTP, one JSON-RPC 2.0 exchange per POST to
/// /mcp, rather than stdio. That is a deliberate choice: a stdio server has to
/// be spawned per client, and this hub is a single owner USB device already
/// held open by this application. One long lived endpoint inside the process
/// that owns the HID handle avoids a second claimant, and it is what lets the
/// server be on by default instead of only while a client happens to run it.
///
/// No session is kept. Every request stands on its own, so a client may
/// reconnect, restart or run several conversations against the same hub without
/// any handshake beyond initialize. Server initiated messages are therefore not
/// offered, and GET /mcp answers 405 as the spec allows.
/// </summary>
public sealed class McpServer : HttpServerBase
{
    public const int DefaultPort = 8766;

    /// <summary>Spec revision this server implements, echoed unless the client asks for another.</summary>
    private const string ProtocolVersion = "2025-06-18";

    private static readonly string[] KnownProtocolVersions =
        ["2025-06-18", "2025-03-26", "2024-11-05"];

    public McpServer(IHubAccess hubs) : base(hubs, "MCP server")
    {
    }

    /// <summary>What a client should put in its MCP configuration.</summary>
    public string Endpoint => BaseUrl + "/mcp";

    protected override void Handle(HttpListenerContext context)
    {
        var request = context.Request;
        var path = (request.Url?.AbsolutePath ?? "/").TrimEnd('/');

        if (path.Length != 0 && !path.Equals("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            throw HubRequestException.NotFound(
                $"This is the MCP endpoint; POST JSON-RPC to {Endpoint}.");
        }

        switch (request.HttpMethod.ToUpperInvariant())
        {
            case "POST":
                Post(context);
                return;

            case "GET":
                // No server initiated stream is offered, which the spec permits
                // as long as we say so plainly.
                context.Response.AddHeader("Allow", "POST, DELETE");
                WriteJson(context, 405, new Dictionary<string, object?>
                {
                    ["error"] = "This server does not offer an event stream; POST JSON-RPC instead.",
                    ["endpoint"] = Endpoint,
                });
                return;

            case "DELETE":
                // Nothing to tear down, but a client closing its session should
                // not be told it failed.
                context.Response.StatusCode = 204;
                return;

            default:
                throw new HubRequestException(405, $"{request.HttpMethod} is not allowed on {Endpoint}.");
        }
    }

    private void Post(HttpListenerContext context)
    {
        var text = ReadBodyText(context.Request);

        if (string.IsNullOrWhiteSpace(text))
        {
            WriteJson(context, 400, ErrorResponse(null, -32600, "Empty request."));
            return;
        }

        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;

        // A batch is no longer part of the spec, but answering one costs little
        // and an older client may still send it.
        if (root.ValueKind == JsonValueKind.Array)
        {
            var responses = root.EnumerateArray()
                .Select(Invoke)
                .Where(r => r is not null)
                .ToList();

            if (responses.Count == 0)
            {
                context.Response.StatusCode = 202;
                return;
            }

            WriteJson(context, 200, responses);
            return;
        }

        var response = Invoke(root);

        if (response is null)
        {
            // A notification. Nothing to say, and saying it is an error.
            context.Response.StatusCode = 202;
            return;
        }

        WriteJson(context, 200, response);
    }

    /// <summary>
    /// Runs one JSON-RPC message. Returns null for a notification, which is any
    /// message without an id.
    /// </summary>
    private object? Invoke(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
        {
            return ErrorResponse(null, -32600, "A JSON-RPC message must be an object.");
        }

        var hasId = message.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null;
        object? requestId = hasId ? IdValue(id) : null;

        if (!message.TryGetProperty("method", out var methodElement) ||
            methodElement.ValueKind != JsonValueKind.String)
        {
            return hasId ? ErrorResponse(requestId, -32600, "No method given.") : null;
        }

        var method = methodElement.GetString() ?? string.Empty;
        var parameters = message.TryGetProperty("params", out var p) ? p : default;

        if (!hasId)
        {
            // notifications/initialized and friends need no reply, and an
            // unknown notification is explicitly not an error.
            return null;
        }

        try
        {
            return method switch
            {
                "initialize" => Result(requestId, Initialize(parameters)),
                "ping" => Result(requestId, new Dictionary<string, object?>()),
                "tools/list" => Result(requestId, new Dictionary<string, object?>
                {
                    ["tools"] = ToolDefinitions(),
                }),
                "tools/call" => Result(requestId, CallTool(parameters)),
                _ => ErrorResponse(requestId, -32601, $"Unknown method '{method}'."),
            };
        }
        catch (HubRequestException ex)
        {
            // A hub that is unplugged or a port that does not exist is a tool
            // failure, not a protocol failure, so the model sees it and can
            // explain it rather than the client showing a transport error.
            return Result(requestId, ToolError(ex.Message));
        }
        catch (Exception ex)
        {
            return ErrorResponse(requestId, -32603, ex.Message);
        }
    }

    private static object? IdValue(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => id.TryGetInt64(out var number) ? number : id.GetDouble(),
        _ => id.GetString(),
    };

    private object Initialize(JsonElement parameters)
    {
        // Echo the client's revision when we know it, so an older client is not
        // told to speak a newer one.
        var requested = parameters.ValueKind == JsonValueKind.Object &&
                        parameters.TryGetProperty("protocolVersion", out var v) &&
                        v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

        var version = requested is not null && KnownProtocolVersions.Contains(requested)
            ? requested
            : ProtocolVersion;

        var assemblyVersion = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

        return new Dictionary<string, object?>
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new Dictionary<string, object?>
            {
                ["tools"] = new Dictionary<string, object?> { ["listChanged"] = false },
            },
            ["serverInfo"] = new Dictionary<string, object?>
            {
                ["name"] = "usb-smart-hub",
                ["title"] = "USB Smart Hub",
                ["version"] = assemblyVersion,
            },
            ["instructions"] =
                "Controls USB Smart Hub boards: eight switched 5 V ports, each with its own "
                + "current monitor. Ports are numbered from 1, as they are on the board. "
                + "The hub argument may be left out when one hub is connected; otherwise pass a "
                + "serial number from list_hubs. Each port has a name and may have a description "
                + "the user wrote about the device plugged into it and what that device can do; "
                + "read them with list_ports and use them to work out which port the user means, "
                + "and what is safe to do with it. Switching a port off cuts power to whatever is "
                + "plugged into it, so confirm with the user before switching ports they did not ask about.",
        };
    }

    /// <summary>
    /// The tool surface. It mirrors what the UI can do to a hub, minus reset,
    /// which is deliberately left out: rebooting the board drops every output
    /// and is not something a model should reach for.
    /// </summary>
    private static List<object> ToolDefinitions()
    {
        return
        [
            Tool("list_hubs",
                "Lists the connected USB Smart Hub boards with their serial numbers, names, "
                + "firmware and how many ports each has. Start here when several hubs may be attached.",
                Schema()),

            Tool("list_ports",
                "Reads every port on a hub: its number, the name the user gave it, the description "
                + "of the device plugged into it and what it can do, whether it is on, and its live "
                + "voltage, current and power. Read this first to find the right port.",
                Schema(HubArgument)),

            Tool("get_port",
                "Reads one port: its name, its description of the attached device, state and live "
                + "voltage, current and power.",
                Schema(HubArgument, PortArgument), "port"),

            Tool("set_port",
                "Switches one port on or off. This cuts or restores 5 V to whatever is plugged "
                + "into it. Answers with the port's state once the board has confirmed it.",
                Schema(HubArgument, PortArgument, BoolArgument("on", "True to switch the port on, false to switch it off.")),
                "port", "on"),

            Tool("power_cycle_port",
                "Power cycles one port: switches it off, keeps it off for off_ms, then switches it "
                + "back on. Use it to reboot or re-enumerate the device plugged into that port. The "
                + "port ends up on even if it was off before. Answers once the board reports the "
                + "port on again; if it stays off, for example behind a latched fault, the result "
                + "shows that.",
                Schema(HubArgument, PortArgument,
                    IntArgument("off_ms",
                        $"How long to keep the port off, {HubAccess.MinCycleOffMs} to "
                        + $"{HubAccess.MaxCycleOffMs} ms. Defaults to {HubAccess.DefaultCycleOffMs}.")),
                "port"),

            Tool("set_all_ports",
                "Switches every port on a hub on or off at once.",
                Schema(HubArgument, BoolArgument("on", "True to switch all ports on, false for all off.")),
                "on"),

            Tool("rename_port",
                "Sets the label for a port, which is what the desktop application shows and what "
                + "list_ports reports. An empty name clears it.",
                Schema(HubArgument, PortArgument,
                    StringArgument("name", "The new label, for example 'DUT 3'. Empty clears it.")),
                "port", "name"),

            Tool("describe_port",
                "Sets the description of a port: a sentence or two on what is plugged into it and "
                + "what that device can do or needs, for example 'Raspberry Pi 5 test target, boots "
                + "from the SSD on port 3, draws up to 3 A'. People and other agents read it to pick "
                + "the right port, so only change it when the user asks or confirms. An empty "
                + $"description clears it. At most {AppSettings.MaxDescriptionLength} characters.",
                Schema(HubArgument, PortArgument,
                    StringArgument("description", "The new description. Empty clears it.")),
                "port", "description"),

            Tool("clear_faults",
                "Clears the latched over current faults on a hub. A port that tripped stays off "
                + "until its fault is cleared or it is switched off and on again.",
                Schema(HubArgument)),

            Tool("identify_hub",
                "Identifies a hub by blinking port 1: its output is switched away from its current "
                + "state and back, a few times, then left as it was. Whatever is plugged into port 1 "
                + "loses or gains power briefly, so confirm with the user first.",
                Schema(HubArgument,
                    IntArgument("blinks",
                        $"How many times to blink, 1 to {Core.PortSequences.MaxIdentifyBlinks}. "
                        + $"Defaults to {Core.PortSequences.DefaultIdentifyBlinks}."))),

            Tool("set_auto_off",
                "When enabled, the firmware latches a port off as soon as it faults instead of "
                + "only reporting the fault.",
                Schema(HubArgument, BoolArgument("enabled", "True to latch a faulting port off.")),
                "enabled"),
        ];
    }

    private object CallTool(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String)
        {
            throw HubRequestException.BadRequest("tools/call needs a tool name.");
        }

        var name = nameElement.GetString()!;
        var arguments = parameters.TryGetProperty("arguments", out var a) ? a : default;

        var hubArgument = Text(arguments, "hub");

        switch (name)
        {
            case "list_hubs":
            {
                var hubs = Hubs.GetHubs();

                return ToolResult(new Dictionary<string, object?>
                {
                    ["count"] = hubs.Count,
                    ["hubs"] = hubs.Select(h => new Dictionary<string, object?>
                    {
                        ["serial"] = h.Serial,
                        ["name"] = h.Name,
                        ["firmware"] = h.Firmware,
                        ["simulated"] = h.Simulated,
                        ["portCount"] = h.PortCount,
                        ["portsOn"] = h.PortsOn,
                        ["fault"] = h.Fault,
                        ["totalWatts"] = h.TotalWatts,
                    }).ToArray(),
                });
            }

            case "list_ports":
                return ToolResult(Hubs.ResolveHub(hubArgument));

            case "get_port":
            {
                var hub = Hubs.ResolveHub(hubArgument);
                return ToolResult(PortResult(hub, hub.Port(Number(arguments, "port")).Index));
            }

            case "set_port":
            {
                var hub = Hubs.ResolveHub(hubArgument);
                var port = hub.Port(Number(arguments, "port"));
                var on = Flag(arguments, "on");

                Hubs.SetPort(hub.Serial, port.Index, on);

                var settled = Hubs.WaitFor(hub.Serial,
                    h => h.Ports.Count > port.Index && h.Ports[port.Index].On == on);

                return ToolResult(PortResult(settled, port.Index));
            }

            case "power_cycle_port":
            {
                var hub = Hubs.ResolveHub(hubArgument);
                var port = hub.Port(Number(arguments, "port"));
                var offMs = Number(arguments, "off_ms", HubAccess.DefaultCycleOffMs);

                return ToolResult(PortResult(Hubs.CyclePort(hub.Serial, port.Index, offMs), port.Index));
            }

            case "set_all_ports":
            {
                var hub = Hubs.ResolveHub(hubArgument);
                var on = Flag(arguments, "on");

                Hubs.SetAllPorts(hub.Serial, on);

                return ToolResult(Hubs.WaitFor(hub.Serial, h => h.Ports.All(p => p.On == on)));
            }

            case "rename_port":
            {
                var hub = Hubs.ResolveHub(hubArgument);
                var port = hub.Port(Number(arguments, "port"));

                Hubs.RenamePort(hub.Serial, port.Index, Text(arguments, "name") ?? string.Empty);

                return ToolResult(PortResult(Hubs.ResolveHub(hub.Serial), port.Index));
            }

            case "describe_port":
            {
                var hub = Hubs.ResolveHub(hubArgument);
                var port = hub.Port(Number(arguments, "port"));

                Hubs.DescribePort(hub.Serial, port.Index, Text(arguments, "description") ?? string.Empty);

                return ToolResult(PortResult(Hubs.ResolveHub(hub.Serial), port.Index));
            }

            case "clear_faults":
            {
                var hub = Hubs.ResolveHub(hubArgument);
                Hubs.ClearFaults(hub.Serial);

                return ToolResult(Hubs.WaitFor(hub.Serial, h => !h.Fault));
            }

            case "identify_hub":
            {
                var hub = Hubs.ResolveHub(hubArgument);
                var blinks = Number(arguments, "blinks", Core.PortSequences.DefaultIdentifyBlinks);

                var identified = Hubs.IdentifyByBlinking(hub.Serial, blinks);

                return ToolResult(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["serial"] = hub.Serial,
                    ["name"] = hub.Name,
                    ["blinks"] = blinks,
                    ["port"] = identified.Ports.Count > 0 ? identified.Ports[0] : null,
                });
            }

            case "set_auto_off":
            {
                var hub = Hubs.ResolveHub(hubArgument);
                var enabled = Flag(arguments, "enabled");

                Hubs.SetAutoOff(hub.Serial, enabled);

                return ToolResult(Hubs.WaitFor(hub.Serial, h => h.AutoOff == enabled));
            }

            default:
                throw HubRequestException.NotFound($"There is no tool called '{name}'.");
        }
    }

    private static object PortResult(HubSnapshot hub, int index)
    {
        if (index >= hub.Ports.Count)
        {
            throw HubRequestException.NotFound(
                $"Port {index + 1} is gone: hub {hub.Serial} now reports {hub.PortCount}.");
        }

        return new Dictionary<string, object?>
        {
            ["serial"] = hub.Serial,
            ["hubName"] = hub.Name,
            ["port"] = hub.Ports[index],
        };
    }

    // ------------------------------------------------------------------
    // JSON-RPC and MCP envelopes
    // ------------------------------------------------------------------

    private static Dictionary<string, object?> Result(object? id, object result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static Dictionary<string, object?> ErrorResponse(object? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    /// <summary>
    /// Tool results carry the payload twice on purpose: as text, which every
    /// client can show, and as structured content for those that parse it.
    /// </summary>
    private static object ToolResult(object payload) => new Dictionary<string, object?>
    {
        ["content"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = JsonSerializer.Serialize(payload, Json),
            },
        },
        ["structuredContent"] = payload,
        ["isError"] = false,
    };

    private static object ToolError(string message) => new Dictionary<string, object?>
    {
        ["content"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = message,
            },
        },
        ["isError"] = true,
    };

    // ------------------------------------------------------------------
    // Tool declaration helpers
    // ------------------------------------------------------------------

    private static object Tool(string name, string description,
                               Dictionary<string, object?> properties,
                               params string[] required) =>
        new Dictionary<string, object?>
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new Dictionary<string, object?>
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = required,
            },
        };

    private static Dictionary<string, object?> Schema(
        params KeyValuePair<string, object?>[] arguments)
    {
        var properties = new Dictionary<string, object?>();

        foreach (var argument in arguments)
        {
            properties[argument.Key] = argument.Value;
        }

        return properties;
    }

    private static KeyValuePair<string, object?> HubArgument => new("hub",
        new Dictionary<string, object?>
        {
            ["type"] = "string",
            ["description"] = "Serial number of the hub, or a unique suffix of one. "
                + "Leave it out when a single hub is connected.",
        });

    private static KeyValuePair<string, object?> PortArgument => new("port",
        new Dictionary<string, object?>
        {
            ["type"] = "integer",
            ["minimum"] = 1,
            ["maximum"] = Core.Protocol.MaxChannels,
            ["description"] = "Port number, counting from 1 as the board is labelled.",
        });

    private static KeyValuePair<string, object?> BoolArgument(string name, string description) =>
        new(name, new Dictionary<string, object?>
        {
            ["type"] = "boolean",
            ["description"] = description,
        });

    private static KeyValuePair<string, object?> IntArgument(string name, string description) =>
        new(name, new Dictionary<string, object?>
        {
            ["type"] = "integer",
            ["description"] = description,
        });

    private static KeyValuePair<string, object?> StringArgument(string name, string description) =>
        new(name, new Dictionary<string, object?>
        {
            ["type"] = "string",
            ["description"] = description,
        });

    // ------------------------------------------------------------------
    // Argument reading. Models send "3" for 3 often enough to accept it.
    // ------------------------------------------------------------------

    private static string? Text(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.ToString(),
        };
    }

    private static int Number(JsonElement arguments, string name, int? fallback = null)
    {
        if (arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty(name, out var value))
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

        return fallback ?? throw HubRequestException.BadRequest($"'{name}' is required and must be a number.");
    }

    private static bool Flag(JsonElement arguments, string name)
    {
        if (arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty(name, out var value))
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
                    var text = value.GetString()?.Trim().ToLowerInvariant();
                    if (text is "true" or "on" or "1" or "yes")
                    {
                        return true;
                    }

                    if (text is "false" or "off" or "0" or "no")
                    {
                        return false;
                    }

                    break;
            }
        }

        throw HubRequestException.BadRequest($"'{name}' is required and must be true or false.");
    }
}
