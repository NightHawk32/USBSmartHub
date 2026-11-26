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

On Linux and macOS, install `hidapi`, which the transport prefers when it is
present on any platform:

```sh
pip install hidapi
```

On Linux the hub's `/dev/hidrawN` belongs to root until the udev rule in
`linux/99-usbsmarthub.rules` is installed; that file says how, and
`linux/install.sh` does it for you.

To put `usbsmarthub` on your PATH:

```sh
pip install -e .
```

Which backend is in use is printed by `python -m usbsmarthub selftest`, and
shown by `usbsmarthub list` when no hub is found.

## Or use the desktop application's web API

This client talks to the board directly over HID, which is what a test rig with
nothing else running wants. If the Windows desktop application is already open,
it serves the same hub over HTTP on `http://127.0.0.1:8765` with no USB library
involved at all; `docs/integrations.md` has the routes. Only one process can
hold the HID device, so pick one path or the other on a given machine.

## Commands

```sh
usbsmarthub list                  # attached hubs
usbsmarthub info                  # firmware, channel count, shunt, unique ID
usbsmarthub status                # one measurement snapshot
usbsmarthub monitor               # live table, ctrl-c to stop
usbsmarthub monitor -i 0.1        # faster updates

usbsmarthub on 3                  # switch channel 3 on (1 based, as silkscreened)
usbsmarthub off 3
usbsmarthub all on
usbsmarthub mask 0x0F             # channels 1..4 on, the rest off

usbsmarthub identify --seconds 5  # blink the board LEDs
usbsmarthub clear-faults
usbsmarthub auto-off on           # latch a channel off when it faults
usbsmarthub reset

usbsmarthub update usbSmartHub.bin   # new firmware over USB; outputs go off meanwhile
usbsmarthub update usbSmartHub.bin --yes   # no question asked, for scripts

usbsmarthub selftest              # check the protocol parsers and the update logic
usbsmarthub selftest --image ../firmware/build/usbSmartHub.bin
```

`update` follows the board by serial number into its bootloader and back, and
also finishes an update that was interrupted earlier. `list` shows boards
waiting in the bootloader. `docs/firmware-update.md` in the repository root
describes the whole process.

With several hubs attached, pick one with `--serial`. A unique suffix is
enough, which is what `list` prints:

```sh
usbsmarthub --serial 383438 status
```

## As a library

```python
from usbsmarthub import SmartHub

with SmartHub.open() as hub:
    info = hub.read_info()
    print(f"{info.channel_count} channels, firmware {info.firmware_version}")

    hub.set_channel(0, True)

    status = hub.read_status()
    for ch in range(status.channel_count):
        m = status.channels[ch]
        print(f"ch{ch + 1}: {m.volts:.3f} V  {m.amps:.4f} A  {m.watts:.3f} W")
```

`SmartHub.open()` takes the same optional serial suffix as `--serial`.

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

`usbsmarthub selftest` builds a report payload byte by byte from the layout in
`docs/protocol.md` and runs it through the real parser, so a field that has
drifted shows up without a board on the desk.
