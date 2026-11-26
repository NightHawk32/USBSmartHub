# USB Smart Hub

An eight channel switched 5 V distribution board, its STM32 firmware and USB
bootloader, a Windows desktop application, a headless service for Linux and
Windows, and a Python console client to drive it.

Each channel has its own load switch and its own current monitor, so every port
can be switched independently and its voltage, current and power read back
live. The board is controlled either from a PC over a vendor defined USB HID
interface, or from another microcontroller over an I2C slave port. Both paths
reach the same state in the firmware, so a PC and an embedded controller can
share one board without disagreeing about it.

![The desktop application](docs/images/app.png)

## Hardware

| | |
| --- | --- |
| MCU | STM32F405RGT6, 168 MHz, USB FS device |
| Channels | up to 8, TPS25210 load switch with adjustable current limit and FAULT |
| Sensing | INA230 per channel across a 33 mΩ shunt |
| Range | up to about 2.48 A per channel, 100 µA resolution, 1.25 mV bus steps |
| Control | USB HID, and I2C slave at address 0x42 on the H1 connector |
| Updates | over USB, through a 32 KB HID bootloader; BOOT0 button for ROM DFU |
| Debug | TC2030 SWD header, SWD plus SWO trace |

`docs/hardware.md` has the full pin map, the INA230 address derivation, and the
review notes: three findings from the first review are fixed in this netlist
revision, and one is still open.

`make check_netlist` re-derives the channel table from the netlist and compares
it with the firmware, so a board revision that moves a pin fails there rather
than on the bench.

## Repository layout

```
firmware/             STM32F405 firmware, GNU make + arm-none-eabi
firmware/bootloader/  the USB HID bootloader that takes firmware updates
software/             .NET solution: WPF app, headless daemon, shared libraries
python/               console client and library for the same HID interface
linux/                udev rule, systemd unit and installer for the daemon
hardware/             the netlist this design was derived from
docs/                 hardware reference, wire protocol, APIs, firmware updates
scripts/              build helpers, including the image sealer
.vscode/              build tasks and J-Link debug targets
```

## Getting started

### 1. Install the toolchains

Nothing is installed system wide. Everything lands in `./tools`, which is
ignored by git.

```sh
make all_sdk_install
```

That fetches the Arm GNU Toolchain, the four STM32 source packages (CMSIS core,
the F4 CMSIS device, the F4 HAL and the USB device middleware), and the
STM32F405 SVD used by the debugger's register view. Individual targets are
`arm_sdk_install`, `stm32_sdk_install` and `svd_install`.

Requirements: `make`, `curl`, `python3`, and the .NET SDK for the application.

### 2. Build

```sh
make firmware      # -> firmware/build/usbSmartHub.elf, .hex, .bin, and the bootloader
make software      # -> the WPF application and the daemon (the daemon only, on Linux)
make daemon        # -> software/publish/<rid>/usbsmarthubd, see "Linux and headless"
make pytest        # -> checks the python client's protocol parsers and update logic
make selftest      # -> checks the daemon and the update logic, no hardware needed
make all           # firmware and software
```

The firmware is linked to run behind the bootloader, at 0x08008000, and its
image header is sealed with a size and CRC after linking.
`firmware/build/usbSmartHub.bin` is the file firmware updates take.

`make -C firmware DEBUG=0` builds the size optimised firmware. The debug build
is about 28 KB of the 1 MB flash and 6 KB of the 128 KB RAM.

For a board populated with fewer than eight channels, cap the firmware with
`make firmware CHANNELS=4`. That is only an upper bound; see
[Channel count](#channel-count) below.

### 3. Flash and debug

```sh
make flash         # J-Link, SWD: the bootloader and the firmware
make flash_app     # J-Link: the firmware only
make update        # over USB, no probe: see "Firmware updates" below
```

A board needs `make flash` once, to put the bootloader on it. From then on the
firmware can be updated over USB.

In VS Code, install the recommended extensions and pick **Firmware: debug
(J-Link)**. It builds first, loads, and breaks at `main`, with the peripheral
register view populated from the SVD.

The debug console runs over SWO. Board rev 1 wires the TC2030's SWO pin to
PB3/TRACESWO, so trace comes back over the same four wire cable used for
flashing; `firmware/src/trace.c` prints the detected channel count at start up.
Earlier boards routed SWO to PA15 where nothing could drive it.

## The desktop application

`software/UsbSmartHub.sln` opens in Visual Studio 2022 or later, and builds with
`dotnet build` on the command line. It targets .NET 8 and has **no NuGet
dependencies**: the HID transport is written directly against the Win32 HID API
and Linux hidraw, so a restore works offline.

| Project | Runs on | What it is |
| --- | --- | --- |
| `UsbSmartHub.Core` | Windows, Linux | protocol, HID transport, discovery, simulator, firmware updater |
| `UsbSmartHub.Service` | Windows, Linux | the local web API, the MCP server, settings |
| `UsbSmartHub.App` | Windows | the WPF user interface |
| `UsbSmartHub.Daemon` | Windows, Linux | `usbsmarthubd`, the same servers with no window |

What it does:

- **Finds hubs on its own.** It watches for device arrival and removal and
  connects without being asked. Several hubs on one machine are supported and
  listed side by side; they are told apart by the serial number the firmware
  derives from the STM32 unique device ID.
- **Runs in the background.** Closing the window hides it in the notification
  area and monitoring continues. Exit from the tray menu. `--background` starts
  it hidden.
- **Shows voltage, current and power per channel**, with a bar scaled to the
  2.5 A the sensing hardware can express, and switches each channel on or off.
- **Shows the switch's own status**: `LIMIT` while a channel is pulling its
  FAULT pin low, `FAULT` once that has latched, and `NO SENSOR` when a current
  monitor is not answering.
- **Names ports.** Every channel and every hub can be given a label, saved per
  serial number so it follows the board to a different USB port.
- **Serves a web API and an MCP server**, both on by default, so test scripts
  and AI tools can read the ports and switch them. See below.
- **Updates firmware.** **Update firmware…** in a hub's header writes a new
  image over USB. See [Firmware updates](#firmware-updates).
- **Simulates hardware.** See below.

### Launch options

| Switch | Effect |
| --- | --- |
| `--simulate` | start with one simulated hub |
| `--simulate=3` | start with three |
| `--channels=4` | give each simulated hub four channels |
| `--background` | start hidden in the notification area |
| `--no-web`, `--no-mcp` | leave that server off for this run |
| `--web-port=9100`, `--mcp-port=9101` | bind a server elsewhere |

Visual Studio's launch profile dropdown offers all of these.

### Simulation mode

The **Simulation** switch at the bottom of the device list adds a synthetic hub,
so the whole application can be driven with no hardware attached.

It is not a stub returning fixed numbers. It models the parts that shape what
the display shows: a 5.05 V rail, the 33 mΩ shunt plus the switch's on
resistance so voltage sags under load, a first order current ramp when a channel
is switched on, noise at roughly the INA230's resolution, and a current limit
that latches a fault. Each channel is given a plausible load, and one of them
deliberately draws more than the limit so the fault path is reachable.

Simulated hubs go through exactly the same interface as real ones, so nothing
downstream special cases them, and they are marked with a `SIM` badge so they
are never mistaken for hardware.

### Web API and MCP server

The application hosts two local servers, **both on by default**, so the hub can
be driven by something other than the window:

| | For | Default address |
| --- | --- | --- |
| Web API | test automation, scripts, CI | `http://127.0.0.1:8765` |
| MCP server | AI tools and agents | `http://127.0.0.1:8766/mcp` |

The **INTEGRATIONS** block at the bottom of the device rail switches each one on
or off, shows the port it listens on, which can be edited there, and says where
it ended up or why it could not bind.

Both listen on loopback only, address a hub by serial number or `default`, and
number ports from 1 as the board is silkscreened. A route that changes something
waits for the board to confirm it, so a test can switch a port on and measure it
in the next line:

```python
import json, urllib.request

def call(path, data=None, method="GET"):
    body = json.dumps(data).encode() if data is not None else None
    request = urllib.request.Request(
        "http://127.0.0.1:8765/api/hubs/default" + path,
        data=body, method=method, headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=5) as response:
        return json.load(response)

port = call("/ports/3", {"on": True}, "PUT")["port"]
print(f"{port['displayName']}: {port['amps'] * 1000:.1f} mA")
```

The MCP server speaks Streamable HTTP, so a client is pointed straight at it:

```sh
claude mcp add --transport http usb-smart-hub http://127.0.0.1:8766/mcp
```

It offers nine tools, covering what the UI can do to a hub: read the ports and
their names, switch them, rename them, clear faults and identify a board.

`docs/integrations.md` has the routes, the tools and the reasoning.

### Settings

Written to `%APPDATA%\usbSmartHub\settings.json`, or
`~/.config/usbSmartHub/settings.json` for the daemon on Linux (the systemd
service keeps its own in `/var/lib/usbsmarthub`):

```json
{
  "Version": 1,
  "StartMinimised": false,
  "SimulationEnabled": false,
  "WebApi": { "Enabled": true, "Port": 8765 },
  "Mcp": { "Enabled": true, "Port": 8766 },
  "Hubs": {
    "2F0031000E51383438353334": {
      "Name": "Bench hub A",
      "ChannelLabels": { "0": "Raspberry Pi 5", "1": "Pixel 8 charger" }
    }
  }
}
```

Saves are debounced and written through a temporary file, so typing a label does
not hit the disk on every keystroke and an interrupted write cannot leave a
half written config behind. A damaged file is discarded and replaced with
defaults rather than stopping the application from starting.

## Linux and headless

`usbsmarthubd` runs the Web API and the MCP server with no window, through the
same code as the desktop application, so a script or an AI client cannot tell
the two apart. It is what a Linux machine, a Raspberry Pi on a test bench or a
CI runner uses, and it works on Windows too.

```sh
make daemon                     # this machine; RID=linux-arm64 for a Pi
sudo linux/install.sh           # account, udev rule, systemd unit, started
usbsmarthubd list               # boards attached, in either mode
journalctl -u usbsmarthubd -f   # the service's log
```

`make daemon` publishes a self contained build, so the target needs no .NET
runtime: build on any machine with `RID=linux-arm64` and copy
`software/publish/linux-arm64` to the Pi. `SELF_CONTAINED=0` builds against an
installed .NET 8 runtime instead.

Run by hand rather than as a service, it takes the desktop application's
switches:

```sh
usbsmarthubd serve --web-port=9100 --no-mcp
usbsmarthubd serve --simulate=2 --channels=4    # no hardware needed
```

On Linux the hub is reached through `/dev/hidrawN`, which belongs to root
unless `linux/99-usbsmarthub.rules` is installed. The rule gives the
`usbsmarthub` group read and write access, and the user at the desktop access
via `uaccess`; `install.sh` sets it up and adds the invoking user to the group.
The Python client needs the same rule, plus `pip install hidapi`.

The servers listen on 127.0.0.1 only, as in the desktop application. To use
them from another machine, tunnel rather than expose them:
`ssh -L 8765:127.0.0.1:8765 -L 8766:127.0.0.1:8766 user@bench-pi`.

Run either the desktop application or the daemon on one machine, not both:
they would compete for the same ports.

## Firmware updates

The firmware is updated over USB, with no driver and no debug probe, by any of
the PC tools:

```sh
usbsmarthubd update firmware/build/usbSmartHub.bin --hub=4E9C1B
python -m usbsmarthub -s 4E9C1B update firmware/build/usbSmartHub.bin
make update HUB=4E9C1B
```

or **Update firmware…** in the desktop application. Every output switches off
for the ten seconds or so the update takes. The new image is checked against
its CRC before the bootloader starts it, so an interrupted update leaves the
board waiting in the bootloader (red LED lit, green blinking) until it is run
again, never with half an image.

Boards flashed before firmware 1.1 have no bootloader yet and need one
`make flash`, or ST's ROM DFU via the BOOT0 button.
`docs/firmware-update.md` has the details, the flash layout, the image format
and the bootloader's protocol.

## Controlling the hub from your own code

The full wire protocol is in `docs/protocol.md`. The short version:

**Over USB HID**, the device enumerates as VID `0x1209` PID `0x5B01` on vendor
usage page `0xFF00`. It pushes a 64 byte status report every 20 ms and accepts
command reports back.

**Over I2C**, it answers at 7-bit address `0x42` on the H1 connector. Write a
register pointer, then read or write; the pointer auto-increments. To switch
channel 3 on:

```
S 0x84 0x12 0x01 0x02 0x01 P
```

To read all eight channels in one burst:

```
S 0x84 0x20 Sr 0x85 <read 48 bytes> P
```

R7 and R9 pull that bus up on the board, so a master needs none of its own.

**Over HTTP**, while the desktop application or the daemon is running, at
`http://127.0.0.1:8765`. See `docs/integrations.md`.

**From Python**, see below.

## The Python client

`python/` holds a console application and a library for the same HID interface.
On Windows it needs nothing installed: the transport falls back to a built-in
ctypes binding over `hid.dll`. On Linux and macOS, `pip install hidapi`.

```sh
cd python
python -m usbsmarthub list          # attached hubs
python -m usbsmarthub info          # firmware, channel count, shunt, unique ID
python -m usbsmarthub monitor       # live table
python -m usbsmarthub on 3          # channel 3 on, 1 based as silkscreened
python -m usbsmarthub mask 0x0F     # channels 1..4 on, rest off
python -m usbsmarthub update usbSmartHub.bin   # new firmware over USB
python -m usbsmarthub selftest      # check the parsers, no hardware needed
```

As a library:

```python
from usbsmarthub import SmartHub

with SmartHub.open() as hub:
    hub.set_channel(0, True)
    status = hub.read_status()
    print(f"{status.channels[0].amps:.4f} A")
```

`python/README.md` has the rest.

## Channel count

A board may be populated with fewer than eight channels, so nothing should
assume eight.

The firmware works it out at start up by probing the INA230 addresses on I2C,
and reports the answer in every status report. The count is the highest
populated index plus one rather than the number of sensors that answered, so a
dead sensor in the middle leaves the ports either side with their original
numbers instead of renumbering everything below it; the gap shows up in the
online mask instead.

If nothing answers, the I2C bus is broken rather than the board being empty.
The switches still work, so the firmware falls back to its build-time maximum
and raises a flag saying the count is assumed, rather than reporting a hub with
no channels that cannot be operated.

`make firmware CHANNELS=n` sets that build-time maximum. It only caps the
search and the size of the channel table; the reported count still comes from
the bus. All three clients follow the reported count and cope with it changing
while running.

## A note on USB identifiers

`0x1209` is the [pid.codes](https://pid.codes) community vendor ID, and
`0x5B01` (firmware) and `0x5B02` (bootloader) are placeholders. Register
product IDs, or use your own vendor ID, before these boards leave the lab. They
are defined once in `firmware/include/hub_protocol.h` and `boot_protocol.h`,
and mirrored in `Protocol.cs`, `BootProtocol.cs`, `protocol.py`,
`bootloader.py` and `linux/99-usbsmarthub.rules`.
