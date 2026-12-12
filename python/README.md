# usbsmarthub, Python client

A console application and a small library for talking to a USB Smart Hub over
its custom HID interface.

## Installing

Nothing is required on Windows: the HID layer falls back to a built-in ctypes
binding over `hid.dll` and `setupapi.dll`, so the tool runs straight from a
checkout.

```sh
cd python
python -m usbsmarthub selftest
```

On Linux nothing is required either: without `hidapi` the transport talks to
the kernel's `hidraw` nodes directly (see [Linux](#linux) below). On macOS,
install `hidapi`, which the transport prefers when it is present on any
platform:

```sh
pip install hidapi
```

To put `usbsmarthub` on your PATH:

```sh
pip install -e .
```

Which backend is in use (`hidapi`, `windows-ctypes` or `linux-hidraw`) is
printed by `python -m usbsmarthub selftest`, and shown by `usbsmarthub list`
when no hub is found.

## Linux

With `hidapi` installed it is used, as everywhere. Without it, the built-in
`linux-hidraw` backend finds the hub through `/sys/class/hidraw`, picks the
vendor interface (usage page 0xFF00) by its report descriptor, and opens
`/dev/hidrawN` directly. No package, no compiler, which suits a headless test
box.

Either way the device node belongs to root by default. To use the hub as a
normal user, add a udev rule as
`/etc/udev/rules.d/70-usbsmarthub.rules`:

```
SUBSYSTEM=="hidraw", ATTRS{idVendor}=="1209", ATTRS{idProduct}=="5b01", MODE="0660", TAG+="uaccess"
```

then reload and replug the hub:

```sh
sudo udevadm control --reload-rules && sudo udevadm trigger
```

`uaccess` grants the user logged in at the seat; for a service account or an
SSH-only machine, add `GROUP="plugdev"` (or a group of your choosing) to the
rule and put the user in it.

## Or use the desktop application's web API

This client talks to the board directly over HID, which is what a test rig with
nothing else running wants. The desktop application (Windows, Linux) and the
Linux headless daemon hold the device while they run, and serve the same hub
over HTTP on `http://127.0.0.1:8765` with no USB library involved at all;
`docs/integrations.md` has the routes. On a machine running one of them,
prefer its Web API over this client, so two programs are not driving the same
board at once.

## Commands

```sh
usbsmarthub list                  # attached hubs
usbsmarthub info                  # firmware, channel count, shunt, unique ID
usbsmarthub status                # one measurement snapshot
usbsmarthub status --json         # the same, machine readable
usbsmarthub ports                 # every port: state, name, description
usbsmarthub ports --json          # the same, for scripts and AI agents
usbsmarthub monitor               # live table, ctrl-c to stop
usbsmarthub monitor -i 0.1        # faster updates

usbsmarthub on 3                  # switch channel 3 on (1 based, as silkscreened)
usbsmarthub off 3
usbsmarthub cycle 3               # off, 2 s, back on
usbsmarthub cycle 3 --off 0.5     # shorter hold, 0.1 to 10 s
usbsmarthub all on
usbsmarthub mask 0x0F             # channels 1..4 on, the rest off

usbsmarthub identify              # blink channel 1 three times, then leave it as it was
usbsmarthub identify --blinks 5   # switches whatever is plugged into channel 1
usbsmarthub clear-faults
usbsmarthub auto-off on           # latch a channel off when it faults
usbsmarthub reset

usbsmarthub name 3 "Raspberry Pi 5"                     # set a port's name
usbsmarthub describe 3 "DUT, boots from the USB SSD on port 4, needs 3 A"
usbsmarthub name 3                # print it
usbsmarthub describe 3 --clear    # remove it

usbsmarthub selftest              # check the protocol parsers, no hardware needed
```

With several hubs attached, pick one with `--serial`. A unique suffix is
enough, which is what `list` prints:

```sh
usbsmarthub --serial 383438 status
```

## Port names and descriptions

Every port can carry a short **name** (up to 64 characters) and a
**description** (up to 500) saying what is plugged in and what it can do or
needs, for example *"Raspberry Pi 5 DUT, boots from USB SSD, needs 3 A"*. They
are written for people and for AI agents alike: `ports --json` hands an agent
everything it needs to decide which port to switch.

```sh
usbsmarthub name 1 "Raspberry Pi 5"
usbsmarthub describe 1 "DUT for the boot tests. Boots from the USB SSD on port 3; needs up to 3 A."
usbsmarthub ports
```

`status` and `monitor` show the name next to the channel number once one is
set. Values are trimmed and cut to the limit; setting an empty text, or
`--clear`, removes the entry. `name` and `describe` only enumerate the hub to
learn its serial number and never open it, so they work while another program
has it; with no hub attached, a `--serial` that matches exactly one hub already
in the settings file is accepted too.

### The settings file, shared with the desktop app

Names and descriptions live in one `settings.json` that the desktop app, the
Linux daemon and this client all read and write, so a port named in one shows
up in the others. It is found, first match wins, at:

1. `--config PATH` on the command line,
2. the `USBSMARTHUB_CONFIG` environment variable (full path to the file),
3. Windows: `%APPDATA%\usbSmartHub\settings.json`,
4. elsewhere: `$XDG_CONFIG_HOME/usbSmartHub/settings.json`, or
   `~/.config/usbSmartHub/settings.json` when that is unset.

The relevant part, keyed by the hub's USB serial number and the 0 based channel
index:

```json
{
  "Hubs": {
    "2F0031000E51383438353334": {
      "Name": "Bench hub A",
      "ChannelLabels": { "0": "Raspberry Pi 5" },
      "ChannelDescriptions": { "0": "DUT for the boot tests. Boots from the USB SSD on port 3; needs up to 3 A." }
    }
  }
}
```

Writes change only those keys and keep everything else in the file, which the
other apps own, and replace the file atomically. A file that cannot be parsed
is read as empty, with a warning, and is never overwritten: fix or remove it
first.

### `ports --json`

One object per hub, with the same keys and state words as the desktop app's
Web API, so one parser reads both. Electrical fields are `null` (and `error`
says why, exit code 1) if the hub was found but could not be read.

```json
{
  "serial": "3E0031001051353232343036",
  "name": "Bench hub A",
  "product": "USB Smart Hub",
  "configPath": "C:\\Users\\me\\AppData\\Roaming\\usbSmartHub\\settings.json",
  "portCount": 6,
  "totalWatts": 0.625,
  "uptimeMs": 2201521,
  "flags": [],
  "ports": [
    {
      "number": 1,
      "index": 0,
      "name": "Raspberry Pi 5",
      "description": "DUT for the boot tests. Boots from the USB SSD on port 3; needs up to 3 A.",
      "on": true,
      "state": "on",
      "faulted": false,
      "powerGood": true,
      "sensorOnline": true,
      "volts": 5.047,
      "amps": 0.1238,
      "watts": 0.625
    }
  ]
}
```

`state` is one of `off`, `on`, `currentLimit`, `fault` or `sensorMissing`.
`name` and `description` are `null` when unset. `status --json` prints the same
document.

## As a library

```python
from usbsmarthub import SmartHub

with SmartHub.open() as hub:
    info = hub.read_info()
    print(f"{info.channel_count} channels, firmware {info.firmware_version}")

    hub.set_channel(0, True)
    hub.power_cycle(2)                 # channel 3: off, 2 s, back on
    hub.power_cycle(2, off_time=0.5)   # raises HidError if it does not come back

    status = hub.read_status()
    for ch in range(status.channel_count):
        m = status.channels[ch]
        print(f"ch{ch + 1}: {m.volts:.3f} V  {m.amps:.4f} A  {m.watts:.3f} W")
```

`SmartHub.open()` takes the same optional serial suffix as `--serial`, and an
optional `config_path` for the settings file.

Names and descriptions use the same **0 based** channel index as
`set_channel()`; only the command line counts from 1:

```python
with SmartHub.open() as hub:
    print(hub.port_name(0), "-", hub.port_description(0))
    hub.set_port_description(0, "Raspberry Pi 5 DUT, boots from USB SSD, needs 3 A")
```

Without a hub, `usbsmarthub.get_port_name(serial, index)`,
`get_port_description`, `set_port_name`, `set_port_description` and
`get_hub_name` work on the settings file directly, and `Settings.load()` gives
the whole document.

## Reading the state column

| State | Meaning |
| --- | --- |
| `ON` | output on, load switch reports power good |
| `off` | output off |
| `LIMIT` | on, and the switch is pulling FAULT low right now: current limit |
| `FAULT` | the fault has latched; clear it or switch the channel off and on |
| `NO SENSOR` | the current monitor is not answering, the output still switches |

The separate `PG` column is the raw FAULT pin, shown as `-` when the channel is
off because the pin means nothing then.

## Channel count

Do not assume eight. The firmware detects how many channels a board carries by
probing its current monitors, so read `status.channel_count` and iterate to
that. It can also change while running if a sensor drops off or comes back.

`Flags.CHANNELS_ASSUMED` means no sensor answered and the count is the
firmware's build-time default rather than a measurement; the outputs still
switch, but the readings are not there.

## Keeping in step with the firmware

`protocol.py` mirrors `firmware/include/hub_protocol.h`. When the firmware
changes, change both, along with `software/src/UsbSmartHub.Core/Protocol.cs`,
and bump `PROTO_VERSION`.

`config.py` is the same kind of contract for the settings file: the desktop
app and the daemon resolve the same path, use the same keys and apply the same
limits, so a change there has to be made on the C# side too.

`usbsmarthub selftest` builds a report payload byte by byte from the layout in
`docs/protocol.md` and runs it through the real parser, so a field that has
drifted shows up without a board on the desk.
