# Control protocol

The hub is controlled two ways, and both reach the same state in the firmware
(`firmware/src/hub_core.c`), so a PC and an external microcontroller can drive
one board without disagreeing about it.

The definitions live in `firmware/include/hub_protocol.h`, mirrored in
`software/src/UsbSmartHub.Core/Protocol.cs` and `python/usbsmarthub/protocol.py`.
All three must be changed together. All multi-byte fields are little endian.

`python -m usbsmarthub selftest` checks the Python parser against a payload
built byte by byte from this document, which is the cheapest way to catch a
field that has drifted.

## USB HID

| Property | Value |
| --- | --- |
| VID / PID | 0x1209 / 0x5B01 |
| Usage page / usage | 0xFF00 / 0x01 (vendor defined) |
| Endpoints | interrupt IN and OUT, 64 bytes, 1 ms interval |
| Serial number | 24 characters from the STM32 96-bit unique ID |

0x1209 is the pid.codes community vendor ID and 0x5B01 is a placeholder.
Register a PID, or use your own VID, before boards leave the lab.

Every report is one report ID byte followed by 63 payload bytes, so a report
always fits in a single packet.

### Report 0x01, status, device to host

Pushed every 20 ms while configured.

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | sequence, increments per report |
| 1 | 1 | enable mask, bit *n* = channel *n* commanded on |
| 2 | 1 | power good mask, bit set = TPS25210 FAULT pin high |
| 3 | 1 | fault mask, latched, cleared with `CLEAR_FAULTS` |
| 4 | 1 | online mask, bit set = that INA230 is answering |
| 5 | 1 | channel count detected on this board, 1..8 |
| 6 | 1 | flags, see below |
| 7 | 1 | reserved |
| 8 | 4 | uptime in milliseconds |
| 12 | 3 | reserved |
| 15 | 48 | eight channel blocks, 6 bytes each |

There are always eight blocks. Blocks past `channel count` read as zero.

Each channel block is:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 2 | bus voltage, millivolts, unsigned |
| 2 | 2 | current in units of 100 µA, signed |
| 4 | 2 | power, milliwatts, unsigned |

Current is reported in 100 µA units because that is the INA230's configured
current LSB, so the raw register value passes through unscaled. Divide by
10 000 for amps.

Flags:

| Bit | Meaning |
| --- | --- |
| 0 | identify blink in progress |
| 1 | an I2C master has talked to the slave port |
| 2 | auto-off enabled: a fault also latches the channel off |
| 3 | an INA230 I2C error was seen |
| 4 | channel count is the firmware default, not a detected value |

### Report 0x02, command, host to device

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | command |
| 1 | 1 | arg0 |
| 2 | 1 | arg1 |
| 3 | 60 | reserved |

| Command | Value | Arguments |
| --- | --- | --- |
| `NOP` | 0x00 | |
| `SET_CHANNEL` | 0x01 | arg0 = channel 0..7, arg1 = 0 off, non-zero on |
| `SET_MASK` | 0x02 | arg0 = bitmask; channels not in it go off |
| `CLEAR_FAULTS` | 0x03 | arg0 = bitmask of channels to clear |
| `IDENTIFY` | 0x04 | arg0 = seconds, 0 means 3 |
| `RESET` | 0x05 | arg0 must be 0xA5 |
| `SET_AUTO_OFF` | 0x06 | arg0 = 0 report only, non-zero latch off |
| `ENTER_BOOTLOADER` | 0x07 | arg0 must be 0xB7; USB only, see below |

Commands are not acknowledged. The next status report is the confirmation.

Only report ID 0x02 carries commands. A command byte and a report ID share the
same value space, so the firmware rejects anything else rather than guessing
and switching the wrong output.

### Report 0x03, info, feature report

Read with `HidD_GetFeature`.

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | protocol version |
| 1 | 3 | firmware major, minor, patch |
| 4 | 1 | channel count |
| 5 | 1 | hardware revision |
| 6 | 2 | shunt resistance in units of 10 µΩ, 3300 = 33 mΩ |
| 8 | 4 | INA230 current LSB in nanoamps, 100000 |
| 12 | 12 | STM32 unique device ID |
| 24 | 1 | channels this firmware was built for |
| 25 | 3 | bootloader major, minor, patch; all zero when there is none |
| 28 | 35 | reserved |

### Entering the bootloader

`ENTER_BOOTLOADER` switches every output off and restarts the board into its
bootloader, which then takes a new firmware image over USB. It is refused over
I2C, where an update could not be completed, and on a board with no
bootloader. Both additions are backwards compatible, so the protocol version
stays 1: firmware before 1.1 ignores the command and reports zero in bytes 25
to 27. The update itself, and the bootloader's own protocol, are described in
`docs/firmware-update.md`.

## I2C slave

The hub answers at 7-bit address **0x42** on I2C2, brought out on H1. R7 and
R9 pull both lines to 3V3 on the board, so a master needs none of its own.

Write one register pointer byte, then either keep writing data bytes or issue a
repeated start and read. The pointer auto-increments after every data byte and
wraps at 0x50, so a master can pull the whole map in one burst.

| Register | Access | Contents |
| --- | --- | --- |
| 0x00 | R | 0x55 |
| 0x01 | R | 0x48 |
| 0x02 | R | protocol version |
| 0x03..0x05 | R | firmware major, minor, patch |
| 0x06 | R | channel count detected on this board |
| 0x07 | R | hardware revision |
| 0x08 | R/W | enable mask; writing switches channels |
| 0x09 | R | power good mask |
| 0x0A | R | latched fault mask |
| 0x0B | R | INA230 online mask |
| 0x0C | R | flags |
| 0x0D | R | sequence counter |
| 0x0E..0x11 | R | uptime in milliseconds |
| 0x12 | W | command |
| 0x13 | W | arg0 |
| 0x14 | W | arg1, and writing it executes the command |
| 0x15 | R | channels this firmware was built for |
| 0x20..0x4F | R | eight channel blocks, 6 bytes each, same layout as HID |

Commands need all three bytes: writing arg1 is what fires them. To switch
channel 3 on, write `0x12 0x01 0x02 0x01`.

Reads are served from a snapshot that is only refreshed between transactions,
so a burst read never straddles two different sets of measurements.

### Examples

Read the enable mask and the eight measurement blocks in one go:

```
S 0x84 0x08 Sr 0x85 <read 1 byte>  P     # enable mask
S 0x84 0x20 Sr 0x85 <read 48 bytes> P    # all channels
```

Switch every channel off:

```
S 0x84 0x08 0x00 P
```

Blink the LEDs for five seconds:

```
S 0x84 0x12 0x04 0x05 P
```

## How many channels are there

A board may be populated with fewer than eight channels. The firmware works out
how many by probing the INA230 addresses on I2C1 at start up, and reports the
answer in `channel count` in both the status and info reports.

The count is the highest populated index plus one, not the number of sensors
that answered. Boards are populated from channel 1 upwards, so on a healthy
board these are the same number, but if one sensor in the middle dies the ports
either side keep their numbers instead of everything below it shifting down.
The gap shows up in `online mask`.

If no sensor answers at all, the I2C bus is broken rather than the board being
empty. The switches still work, so the firmware falls back to the number of
channels it was built for and sets the `channels assumed` flag, rather than
reporting a hub with no channels that cannot be operated.

The build-time upper bound is set with `make firmware CHANNELS=n`, which only
caps the search and the size of the channel table. A host should always trust
the reported `channel count` rather than assuming eight, and should be ready
for it to change while running: plugging a sensor back in raises it.

## Fault handling

The TPS25210's FAULT pin is open drain with a 47 kΩ pull-up, so it reads low
while the switch is in current limit or thermal shutdown. The firmware only
believes it while the channel is enabled, debounces it for 20 ms, then latches
a fault bit.

By default a fault is reported but the channel is left on, because the switch
already limits the current itself. `SET_AUTO_OFF` changes that to latching the
channel off instead. Switching a channel back on clears its latched fault,
since that is an explicit request to retry.

Two separate things are reported, and a host should show both:

* **power good mask** is the FAULT pin as it reads right now. It is only
  meaningful while the channel is enabled. A channel that is on with this bit
  clear is in current limit at this instant.
* **fault mask** is the latched result, set after the pin has been low for
  20 ms, and stays set until it is cleared.

The desktop application shows the first as a `LIMIT` state and the second as
`FAULT`; `usbsmarthub status` gives the latched state a column and the raw pin
its own `PG` column.
