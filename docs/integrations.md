# Web API and MCP server

The desktop application, on Windows and Linux, hosts two local servers, so the
hub can be driven by something other than the window in front of you. The
headless daemon `usbsmarthubd` serves exactly the same two; see
[linux.md](linux.md).

| | For | Default | Toggle |
| --- | --- | --- | --- |
| **Web API** | test automation, scripts, CI | `http://127.0.0.1:8765` | rail, bottom left |
| **MCP server** | AI tools and agents | `http://127.0.0.1:8766/mcp` | rail, bottom left |

**Both are on by default.** The **INTEGRATIONS** block at the bottom of the
device rail has a switch for each, shows the port it listens on, and says where
it ended up or why it could not bind. The port is editable: click it, type
another, press Enter, and the listener moves. Switches and ports are saved to
`settings.json`, so a server turned off stays off.

They drive the same view models as the window does. A port switched over HTTP
lights up in the UI immediately, and a port renamed in the UI is the name the
API reports.

## Shared rules

**Ports count from 1**, as they are silkscreened, the same as the Python client
and unlike the zero based index in the wire protocol. Every port also carries
its zero based `index` if that is what you want.

**A hub is addressed** by serial number, by a unique suffix of one, or by
`default` when exactly one hub is connected. With several connected, `default`
answers `409` and lists the serials rather than guessing.

**Writes settle before answering.** Commands are fire and forget on the wire, so
a route that changes something waits for the next status report to confirm it,
up to 400 ms, and answers with the state that resulted. A test can switch a port
on and measure it in the next line without sleeping. If the board refuses, for
example a latched fault with auto off enabled, the response says `"on": false`
rather than failing.

**Both listen on loopback only** in the desktop app. That is partly deliberate and partly forced:
any other prefix needs an `http.sys` URL reservation and therefore an elevated
process, and an unauthenticated API that cuts power to hardware has no business
on a shared network. There is no authentication, because on loopback there is
nobody to authenticate. To reach the hub from another machine, put your own
proxy in front and secure that, or run the daemon with `--bind 0.0.0.0` on an
isolated lab network.

## Port descriptions

Every port can carry a **description** next to its name: a sentence or two on
what is plugged in and what it can do or needs, for example *"Raspberry Pi 5
test target, boots from the SSD, draws up to 3 A, serial console on port 4"*.
The name says which port is which; the description is what lets an agent, or a
colleague, pick the right port for a task without asking. It is typed into the
field under the port's name in the app, and set and read through both servers
below and the Python client.

Descriptions live in the settings file on each PC, keyed by the hub's serial
number, so they follow the board to another USB socket but not to another
machine. The app, the daemon and the Python client all share that file, and a
change made by one is picked up by the others while they run. They are capped
at 500 characters.

**A failed bind retries** every second five times and every ten seconds after
that, for as long as the switch is on, so restarting the application while the
old process still holds the port sorts itself out, and so does another program
releasing it later. The rail shows the reason in red while it is failing.

## Web API

`GET http://127.0.0.1:8765/` prints the route list. Ports are 1 based and
`{hub}` is a serial, a unique suffix or `default`.

| Route | Body | Answers with |
| --- | --- | --- |
| `GET /api/health` | | server and hub count |
| `GET /api/hubs` | | every hub, with its ports |
| `GET /api/hubs/{hub}` | | one hub, with its ports |
| `GET /api/hubs/{hub}/ports` | | the ports |
| `GET /api/hubs/{hub}/ports/{n}` | | one port |
| `PUT /api/hubs/{hub}/ports/{n}` | `{"on": true}` | the port once it settled |
| `PUT /api/hubs/{hub}/ports/{n}/name` | `{"name": "DUT 3"}` | the port |
| `GET /api/hubs/{hub}/ports/{n}/description` | | the port's description |
| `PUT /api/hubs/{hub}/ports/{n}/description` | `{"description": "Pi 5, 3 A"}` | the port |
| `POST /api/hubs/{hub}/ports/{n}/cycle` | `{"offMs": 2000}`, optional | the port once it is on again |
| `POST /api/hubs/{hub}/all` | `{"on": false}` | the hub |
| `POST /api/hubs/{hub}/clear-faults` | | the hub |
| `POST /api/hubs/{hub}/identify` | `{"blinks": 3}`, optional | ok, and port 1 once it is back as it was |
| `POST /api/hubs/{hub}/auto-off` | `{"enabled": true}` | the hub |
| `PUT /api/hubs/{hub}/name` | `{"name": "Bench 2"}` | the hub |

`PUT /api/hubs/{hub}/ports/{n}` also accepts `name` and `description` in the
same body as `on`. An empty string clears either.

Flags may be given as query parameters instead of a body, which is handy from a
shell, but `http.sys` rejects a body-bearing method with no `Content-Length`, so
send an empty body with it:

```sh
curl -X PUT -H 'Content-Length: 0' 'http://127.0.0.1:8765/api/hubs/default/ports/3?on=true'
```

`true`, `1`, `on` and `yes` are all accepted, as are their opposites.

`cycle` switches the port off, keeps it off for `offMs` once the board has
confirmed it is off (default 2000, allowed 100 to 10000), then switches it back
on. The port ends on even if it was off before. The request blocks for the whole
cycle, and since requests are served one at a time, so does every other caller.
It answers `409` and leaves the port alone if the port never went off.

`identify` blinks port 1 rather than the board LEDs, so it can be seen on any
board: port 1 is switched away from its current state and back `blinks` times
(default 3, at most 10, 0.3 s each way) and left as it was. Whatever is plugged
into port 1 loses or gains power for those moments. The desktop application
asks before doing it; the API does not.

A port looks like this:

```json
{
  "index": 2,
  "number": 3,
  "name": "DUT 3",
  "displayName": "DUT 3",
  "description": "Raspberry Pi 5 test target, boots from SSD, draws up to 3 A",
  "on": true,
  "faulted": false,
  "powerGood": true,
  "sensorOnline": true,
  "state": "on",
  "volts": 5.047,
  "amps": 0.1238,
  "watts": 0.625
}
```

`state` is one of `off`, `on`, `currentLimit`, `fault` or `sensorMissing`, which
is the same distinction the UI's status chip makes: `powerGood` follows the
load switch's FAULT pin right now, `faulted` is the latched version.

Errors are `{"error": "...", "status": n}` with a matching HTTP status: `400` a
bad argument, `404` no such hub or route, `405` wrong method, `409` an ambiguous
hub, `503` the application is shutting down.

### From Python

Nothing to install, no USB library, no driver:

```python
import json
import urllib.request

BASE = "http://127.0.0.1:8765/api/hubs/default"


def call(path="", data=None, method="GET"):
    body = json.dumps(data).encode() if data is not None else None
    request = urllib.request.Request(
        BASE + path, data=body, method=method,
        headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=5) as response:
        return json.load(response)


hub = call()
print(f"{hub['name']} ({hub['serial']}), {hub['portCount']} ports")

port = call("/ports/3", {"on": True}, "PUT")["port"]
print(f"port 3 is {port['state']}, drawing {port['amps'] * 1000:.1f} mA")

call("/ports/3", {"on": False}, "PUT")
```

For a test rig that needs no application running, drive the board directly with
the `usbsmarthub` package in `python/` instead. The web API is the better fit
when the desktop application is already open, when the test machine should show
what it is doing, or when the language is not Python.

## MCP server

The endpoint is `http://127.0.0.1:8766/mcp`, Streamable HTTP, JSON-RPC 2.0 over
`POST`. Register it with a client:

```sh
claude mcp add --transport http usb-smart-hub http://127.0.0.1:8766/mcp
```

or, in a client configured by file:

```json
{
  "mcpServers": {
    "usb-smart-hub": {
      "type": "http",
      "url": "http://127.0.0.1:8766/mcp"
    }
  }
}
```

### Tools

| Tool | Arguments | Does |
| --- | --- | --- |
| `list_hubs` | | lists the boards, with serials and port counts |
| `list_ports` | `hub?` | every port, its name, description, state and readings |
| `get_port` | `hub?`, `port` | one port |
| `set_port` | `hub?`, `port`, `on` | switches a port |
| `power_cycle_port` | `hub?`, `port`, `off_ms?` | off, hold (default 2000 ms), back on |
| `set_all_ports` | `hub?`, `on` | switches every port on a hub |
| `rename_port` | `hub?`, `port`, `name` | relabels a port, empty clears it |
| `describe_port` | `hub?`, `port`, `description` | sets what is plugged in and what it can do, empty clears it |
| `clear_faults` | `hub?` | clears latched faults |
| `identify_hub` | `hub?`, `blinks?` | blinks port 1, then leaves it as it was |
| `set_auto_off` | `hub?`, `enabled` | latch a faulting port off |

`hub` may be left out when one hub is connected. Results come back both as text
and as `structuredContent`.

`reset` is deliberately not exposed: rebooting the board drops every output at
once, which is not something a model should reach for on its own. The server's
`instructions` also ask the client to confirm before switching ports the user
did not mention, since every port has something plugged into it, and to read
the port descriptions to find the right port. A model is told to change a
description only when the user asks for it, because people rely on them.

Transport notes: the server keeps no session, so nothing needs re-initialising
after a client restart. `GET /mcp` answers `405`, which the spec allows, as no
server initiated stream is offered. A request carrying an `Origin` header from
anywhere but this machine is refused, which is the DNS rebinding guard the spec
asks for.

### Why HTTP and not stdio

A stdio server is spawned per client. This hub is a single owner USB device that
the desktop application already holds open, so a second process claiming it
would have to take it away. One long lived endpoint inside the process that owns
the HID handle avoids that, and it is what makes "on by default" mean anything:
the server is up because the application is up, not because a client happened to
launch it.

## Command line

Useful when a test rig launches its own instance of the desktop app (the
daemon's options are in [linux.md](linux.md)):

| Switch | Effect |
| --- | --- |
| `--no-web`, `--no-mcp` | leave that server off for this run |
| `--web`, `--mcp` | turn it on for this run |
| `--web-port=9100` | bind the web API elsewhere |
| `--mcp-port=9101` | bind the MCP endpoint elsewhere |

The on and off switches apply to one run and do not change the saved setting. A
port given on the command line is saved, because it has to survive the restart
that applying it causes.
