"""Console application for the USB Smart Hub.

    python -m usbsmarthub list
    python -m usbsmarthub info
    python -m usbsmarthub status
    python -m usbsmarthub monitor
    python -m usbsmarthub on 3
    python -m usbsmarthub off 3
    python -m usbsmarthub mask 0x0F
    python -m usbsmarthub identify --seconds 5
    python -m usbsmarthub clear-faults
    python -m usbsmarthub selftest

Every command takes ``--serial`` to pick one board when several are attached;
a unique suffix is enough.
"""

from __future__ import annotations

import argparse
import sys
import time
from typing import Optional

from . import protocol as proto
from .hid_transport import HidError, backend_name
from .hub import SmartHub, find_hubs

# ANSI colours, switched off when the output is redirected so piping to a file
# or another tool gives clean text.
_COLOUR = sys.stdout.isatty()


def _c(text: str, code: str) -> str:
    return f"\033[{code}m{text}\033[0m" if _COLOUR else text


def _green(t: str) -> str:
    return _c(t, "32")


def _red(t: str) -> str:
    return _c(t, "31")


def _yellow(t: str) -> str:
    return _c(t, "33")


def _dim(t: str) -> str:
    return _c(t, "90")


def _bold(t: str) -> str:
    return _c(t, "1")


def _format_amps(amps: float) -> str:
    """Milliamps below one amp, amps above, so both stay readable."""
    if abs(amps) < 1.0:
        return f"{amps * 1000.0:8.1f} mA"
    return f"{amps:8.3f} A "


def _format_watts(watts: float) -> str:
    if abs(watts) < 1.0:
        return f"{watts * 1000.0:7.0f} mW"
    return f"{watts:7.2f} W "


def _channel_state_plain(status: proto.StatusReport, ch: int) -> str:
    """The state word, without colour, so column widths can be computed."""
    if status.is_faulted(ch):
        return "FAULT"
    if status.is_enabled(ch) and not status.is_power_good(ch):
        # The switch is complaining right now but the firmware has not latched
        # a fault yet: this is what current limit looks like as it happens.
        return "LIMIT"
    if not status.is_online(ch):
        return "NO SENSOR"
    return "ON" if status.is_enabled(ch) else "off"


def _channel_state(status: proto.StatusReport, ch: int) -> str:
    plain = _channel_state_plain(status, ch)
    if plain == "FAULT":
        return _red(plain)
    if plain in ("LIMIT", "NO SENSOR"):
        return _yellow(plain)
    if plain == "ON":
        return _green(plain)
    return _dim(plain)


#: Width of the rules under the table header, matching the columns below.
_RULE = "-" * 62


def _print_status_table(status: proto.StatusReport, header: bool = True) -> None:
    if header:
        print(f"{'CH':>3}  {'STATE':<10} {'PG':<4} "
              f"{'VOLTAGE':>10}  {'CURRENT':>12}  {'POWER':>11}")
        print(_dim(_RULE))

    for ch in range(status.channel_count):
        meas = status.channels[ch]

        # The state column carries colour escapes, so pad it by hand: str.ljust
        # would count the escape bytes as visible width.
        plain = _channel_state_plain(status, ch)
        state = _channel_state(status, ch)
        pad = " " * max(0, 10 - len(plain))

        # The raw FAULT pin, which is only meaningful while the channel is on.
        if not status.is_enabled(ch):
            pg = _dim(" -  ")
        elif status.is_power_good(ch):
            pg = _green(" ok ")
        else:
            pg = _red("low ")

        print(f"{ch + 1:>3}  {state}{pad} {pg} "
              f"{meas.volts:8.3f} V  {_format_amps(meas.amps)}  {_format_watts(meas.watts)}")

    print(_dim(_RULE))
    print(f"{'':>3}  {'total':<10} {'':<4} {'':>10}  {'':>12}  "
          f"{_format_watts(status.total_watts)}")


def _warn_about_flags(status: proto.StatusReport) -> None:
    if proto.Flags.CHANNELS_ASSUMED in status.flags:
        print(_yellow(
            "warning: no current monitor answered, so the channel count is the "
            "firmware default rather than a detected value"))
    if proto.Flags.I2C_BUS_ERROR in status.flags:
        print(_yellow("warning: the board reported an I2C error reading its sensors"))


# --------------------------------------------------------------------------
# Commands
# --------------------------------------------------------------------------

def cmd_list(args: argparse.Namespace) -> int:
    hubs = find_hubs()
    if not hubs:
        print("No USB Smart Hub found.")
        print(_dim(f"(HID backend: {backend_name()})"))
        return 1

    print(f"{'SERIAL':<26} {'PRODUCT':<28} {'VID:PID'}")
    for hub in hubs:
        serial = hub.serial_number or "unknown"
        print(f"{serial:<26} {hub.product or '':<28} "
              f"{hub.vendor_id:04X}:{hub.product_id:04X}")
    return 0


def cmd_info(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        info = hub.read_info()
        print(f"{_bold('Product')}          {hub.product}")
        print(f"{_bold('Serial')}           {hub.serial_number}")
        print(f"{_bold('Firmware')}         {info.firmware_version}")
        print(f"{_bold('Protocol')}         {info.proto_version}"
              f"{'' if info.proto_version == proto.PROTO_VERSION else _yellow('  (tool expects ' + str(proto.PROTO_VERSION) + ')')}")
        print(f"{_bold('Hardware rev')}     {info.hw_rev}")
        print(f"{_bold('Channels')}         {info.channel_count} detected, "
              f"{info.max_channels} supported by this firmware")
        print(f"{_bold('Shunt')}            {info.shunt_milliohms:.0f} mOhm")
        print(f"{_bold('Current LSB')}      {info.current_lsb_na / 1000.0:.0f} uA")
        print(f"{_bold('Unique ID')}        {info.uid_hex}")
    return 0


def cmd_status(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        status = hub.read_status()
        _print_status_table(status)
        _warn_about_flags(status)
    return 0


def cmd_monitor(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        first = True
        try:
            while True:
                status = hub.read_status()

                if not first:
                    # Redraw in place: the table plus its two rules and the
                    # total line. Only when attached to a terminal, so a
                    # redirected run stays a readable log.
                    if _COLOUR:
                        print(f"\033[{status.channel_count + 4}A", end="")
                first = False

                _print_status_table(status)
                if not _COLOUR:
                    print()

                time.sleep(max(0.05, args.interval))
        except KeyboardInterrupt:
            print()
            return 0


def cmd_on(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        hub.set_channel(args.channel - 1, True)
        print(f"channel {args.channel} on")
    return 0


def cmd_off(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        hub.set_channel(args.channel - 1, False)
        print(f"channel {args.channel} off")
    return 0


def cmd_mask(args: argparse.Namespace) -> int:
    mask = int(args.mask, 0)
    with SmartHub.open(args.serial) as hub:
        hub.set_mask(mask)
        print(f"enable mask set to 0x{mask & 0xFF:02X}")
    return 0


def cmd_all(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        if args.state == "on":
            hub.all_on()
        else:
            hub.all_off()
        print(f"all channels {args.state}")
    return 0


def cmd_identify(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        hub.identify(args.seconds)
        print(f"blinking for {args.seconds} s")
    return 0


def cmd_clear_faults(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        hub.clear_faults()
        print("latched faults cleared")
    return 0


def cmd_auto_off(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        hub.set_auto_off(args.state == "on")
        print(f"auto off {args.state}")
    return 0


def cmd_selftest(args: argparse.Namespace) -> int:
    """Round trip a synthetic report through the real parser.

    This checks the field offsets in protocol.py against a payload built here
    byte by byte, which is the part most likely to drift from the firmware
    header, and it shows the output format with no board attached.
    """
    import struct

    channel_count = 4
    payload = bytearray(proto.REPORT_PAYLOAD_SIZE)
    payload[0] = 0x2A                       # sequence
    payload[1] = 0b0000_1011                # enable mask: 1, 2, 4
    # Power good only on channel 1. Channel 2 is latched faulted, channel 4 is
    # pulling FAULT low without a latch yet, which is the LIMIT state.
    payload[2] = 0b0000_0001
    payload[3] = 0b0000_0010                # fault: channel 2
    payload[4] = 0b0000_1111                # online: all four sensors
    payload[5] = channel_count
    payload[6] = int(proto.Flags.AUTO_OFF)
    struct.pack_into("<I", payload, 8, 1_234_567)

    expected = [
        (5050, 42, 21),                     # 5.050 V, 4.2 mA, 21 mW
        (4918, 24040, 11820),               # a channel in current limit
        (0, 0, 0),                          # switched off
        (5024, 4624, 2324),                 # a typical load
    ]
    for i, (mv, ua100, mw) in enumerate(expected):
        struct.pack_into("<HhH", payload, 15 + i * 6, mv, ua100, mw)

    status = proto.StatusReport.parse(bytes(payload))

    failures = []

    def check(name, got, want):
        if got != want:
            failures.append(f"{name}: got {got!r}, expected {want!r}")

    check("sequence", status.sequence, 0x2A)
    check("channel_count", status.channel_count, channel_count)
    check("uptime_ms", status.uptime_ms, 1_234_567)
    check("flags", status.flags, proto.Flags.AUTO_OFF)
    check("enabled(0)", status.is_enabled(0), True)
    check("enabled(2)", status.is_enabled(2), False)
    check("faulted(1)", status.is_faulted(1), True)
    check("power_good(0)", status.is_power_good(0), True)
    check("power_good(1)", status.is_power_good(1), False)
    check("state ch1", _channel_state_plain(status, 0), "ON")
    check("state ch2", _channel_state_plain(status, 1), "FAULT")
    check("state ch3", _channel_state_plain(status, 2), "off")
    check("state ch4", _channel_state_plain(status, 3), "LIMIT")
    check("online(3)", status.is_online(3), True)
    check("ch0 volts", round(status.channels[0].volts, 3), 5.050)
    check("ch0 amps", round(status.channels[0].amps, 4), 0.0042)
    check("ch1 amps", round(status.channels[1].amps, 4), 2.4040)
    check("ch3 watts", round(status.channels[3].watts, 3), 2.324)
    check("total watts", round(status.total_watts, 3), 14.165)

    # And the info report, whose max_channels field sits at the very end of
    # the fields the parser reads.
    info_payload = bytearray(proto.REPORT_PAYLOAD_SIZE)
    info_payload[0] = proto.PROTO_VERSION
    info_payload[1:4] = bytes((1, 2, 3))
    info_payload[4] = channel_count
    info_payload[5] = 1
    struct.pack_into("<H", info_payload, 6, 3300)
    struct.pack_into("<I", info_payload, 8, 100_000)
    info_payload[12:24] = bytes(range(0xA0, 0xAC))
    info_payload[24] = proto.MAX_CHANNELS

    info = proto.InfoReport.parse(bytes(info_payload))
    check("fw version", info.firmware_version, "1.2.3")
    check("shunt", info.shunt_milliohms, 33.0)
    check("current lsb", info.current_lsb_na, 100_000)
    check("max channels", info.max_channels, proto.MAX_CHANNELS)
    check("uid", info.uid_hex, "A0A1A2A3A4A5A6A7A8A9AAAB")

    # Command encoding is the other half of the contract.
    cmd = proto.build_command(proto.Command.SET_CHANNEL, 2, 1)
    check("command length", len(cmd), proto.REPORT_TOTAL_SIZE)
    check("command bytes", tuple(cmd[:4]),
          (proto.REPORT_ID_COMMAND, int(proto.Command.SET_CHANNEL), 2, 1))

    print(_bold("Rendered from a synthetic report:"))
    print()
    _print_status_table(status)
    print()

    if failures:
        print(_red(f"{len(failures)} check(s) failed:"))
        for f in failures:
            print(f"  {f}")
        return 1

    print(_green("all protocol checks passed"))
    print(_dim(f"HID backend available: {backend_name()}"))
    return 0


def cmd_reset(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        hub.reset()
        print("reset requested; the device will re-enumerate")
    return 0


# --------------------------------------------------------------------------
# Argument parsing
# --------------------------------------------------------------------------

def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="usbsmarthub",
        description="Control a USB Smart Hub over its custom HID interface.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog="Channel numbers are 1 based, matching the board's silkscreen.",
    )
    parser.add_argument(
        "-s", "--serial", default=None,
        help="serial number of the hub to use, or a unique suffix of it")

    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("list", help="list attached hubs").set_defaults(func=cmd_list)
    sub.add_parser("info", help="show board and firmware details").set_defaults(func=cmd_info)
    sub.add_parser("status", help="print one measurement snapshot").set_defaults(func=cmd_status)

    p_monitor = sub.add_parser("monitor", help="continuously print measurements")
    p_monitor.add_argument("-i", "--interval", type=float, default=0.5,
                           help="seconds between updates (default 0.5)")
    p_monitor.set_defaults(func=cmd_monitor)

    p_on = sub.add_parser("on", help="switch one channel on")
    p_on.add_argument("channel", type=int, help="channel number, 1 based")
    p_on.set_defaults(func=cmd_on)

    p_off = sub.add_parser("off", help="switch one channel off")
    p_off.add_argument("channel", type=int, help="channel number, 1 based")
    p_off.set_defaults(func=cmd_off)

    p_mask = sub.add_parser("mask", help="set every channel from a bitmask")
    p_mask.add_argument("mask", help="bitmask, e.g. 0x0F or 15")
    p_mask.set_defaults(func=cmd_mask)

    p_all = sub.add_parser("all", help="switch every channel on or off")
    p_all.add_argument("state", choices=["on", "off"])
    p_all.set_defaults(func=cmd_all)

    p_ident = sub.add_parser("identify", help="blink the board LEDs")
    p_ident.add_argument("--seconds", type=int, default=3)
    p_ident.set_defaults(func=cmd_identify)

    sub.add_parser("clear-faults", help="clear latched faults").set_defaults(
        func=cmd_clear_faults)

    p_auto = sub.add_parser(
        "auto-off", help="latch a channel off when it faults, instead of only reporting")
    p_auto.add_argument("state", choices=["on", "off"])
    p_auto.set_defaults(func=cmd_auto_off)

    sub.add_parser("reset", help="reset the board").set_defaults(func=cmd_reset)

    sub.add_parser(
        "selftest",
        help="check the protocol parsers against a synthetic report, no hardware needed"
    ).set_defaults(func=cmd_selftest)

    return parser


def main(argv: Optional[list[str]] = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)

    try:
        return args.func(args)
    except HidError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    raise SystemExit(main())
