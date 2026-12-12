"""Console application for the USB Smart Hub.

    python -m usbsmarthub list
    python -m usbsmarthub info
    python -m usbsmarthub status
    python -m usbsmarthub ports --json
    python -m usbsmarthub monitor
    python -m usbsmarthub name 3 "Raspberry Pi 5"
    python -m usbsmarthub describe 3 "DUT, boots from the USB SSD on port 4"
    python -m usbsmarthub on 3
    python -m usbsmarthub off 3
    python -m usbsmarthub mask 0x0F
    python -m usbsmarthub identify --blinks 5
    python -m usbsmarthub clear-faults
    python -m usbsmarthub selftest

Every command takes ``--serial`` to pick one board when several are attached;
a unique suffix is enough. ``--config`` points at another settings file than
the one shared with the desktop app.
"""

from __future__ import annotations

import argparse
import json
import shutil
import sys
import textwrap
import time
from typing import Any, Optional

from . import config as cfg
from . import protocol as proto
from .hid_transport import HidError, backend_name
from .hub import DEFAULT_CYCLE_OFF_TIME, SmartHub, find_hub, find_hubs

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


#: The state words the desktop app's Web API uses, so a script or agent that
#: parses either one sees the same vocabulary.
_STATE_KEYS = {
    "ON": "on",
    "off": "off",
    "LIMIT": "currentLimit",
    "FAULT": "fault",
    "NO SENSOR": "sensorMissing",
}


def _colour_state(plain: str) -> str:
    if plain == "FAULT":
        return _red(plain)
    if plain in ("LIMIT", "NO SENSOR"):
        return _yellow(plain)
    if plain == "ON":
        return _green(plain)
    return _dim(plain)


def _channel_state(status: proto.StatusReport, ch: int) -> str:
    return _colour_state(_channel_state_plain(status, ch))


#: Width of the measurement columns, which the rules under the header span.
_TABLE_WIDTH = 62

#: Widest the name column in the status table gets; longer names are cut.
_STATUS_NAME_WIDTH = 20


def _fit(text: str, width: int) -> str:
    """Cut text to a column, marking the cut so nobody mistakes it for the value."""
    return text if len(text) <= width else text[:max(0, width - 3)] + "..."


def _print_status_table(status: proto.StatusReport, header: bool = True,
                        names: Optional[dict[int, str]] = None) -> None:
    """The measurement table; ``names`` adds a NAME column when any is set."""
    names = {ch: n for ch, n in (names or {}).items()
             if n and ch < status.channel_count}
    name_width = min(_STATUS_NAME_WIDTH, max((len(n) for n in names.values()), default=0))
    if name_width:
        name_width = max(name_width, 4)
    name_cell = (lambda text: f"{_fit(text, name_width):<{name_width}}  ") if name_width \
        else (lambda text: "")
    rule = _dim("-" * (_TABLE_WIDTH + (name_width + 2 if name_width else 0)))

    if header:
        print(f"{'CH':>3}  {name_cell('NAME')}{'STATE':<10} {'PG':<4} "
              f"{'VOLTAGE':>10}  {'CURRENT':>12}  {'POWER':>11}")
        print(rule)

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

        print(f"{ch + 1:>3}  {name_cell(names.get(ch, ''))}{state}{pad} {pg} "
              f"{meas.volts:8.3f} V  {_format_amps(meas.amps)}  {_format_watts(meas.watts)}")

    print(rule)
    print(f"{'':>3}  {name_cell('')}{'total':<10} {'':<4} {'':>10}  {'':>12}  "
          f"{_format_watts(status.total_watts)}")


def _warn_about_flags(status: proto.StatusReport) -> None:
    if proto.Flags.CHANNELS_ASSUMED in status.flags:
        print(_yellow(
            "warning: no current monitor answered, so the channel count is the "
            "firmware default rather than a detected value"))
    if proto.Flags.I2C_BUS_ERROR in status.flags:
        print(_yellow("warning: the board reported an I2C error reading its sensors"))


# --------------------------------------------------------------------------
# Port names and descriptions
# --------------------------------------------------------------------------

def _load_settings(args: argparse.Namespace) -> cfg.Settings:
    """The shared settings file. A broken one reads as empty, with a warning."""
    settings = cfg.Settings.load(getattr(args, "config", None))
    if settings.error:
        print(_yellow(f"warning: {settings.error}; ignoring it"), file=sys.stderr)
    return settings


def _port_names(settings: cfg.Settings, serial: str, count: int) -> dict[int, str]:
    names = {}
    for ch in range(count):
        name = settings.port_name(serial, ch)
        if name:
            names[ch] = name
    return names


def _hub_document(serial: str, product: str, settings: cfg.Settings,
                  status: Optional[proto.StatusReport],
                  error: Optional[str] = None) -> dict[str, Any]:
    """Everything known about a hub's ports, as ``--json`` prints it.

    Keys follow the desktop app's Web API (camelCase, ``number`` 1 based next
    to the 0 based ``index``, the same state words), so one parser reads both.
    Without a status report the electrical fields are null and ``error``
    says why.
    """
    if status is not None:
        count = status.channel_count
    else:
        count = settings.highest_configured_index(serial) + 1

    ports = []
    for ch in range(count):
        port: dict[str, Any] = {
            "number": ch + 1,
            "index": ch,
            "name": settings.port_name(serial, ch),
            "description": settings.port_description(serial, ch),
        }
        if status is not None:
            meas = status.channels[ch]
            port.update({
                "on": status.is_enabled(ch),
                "state": _STATE_KEYS[_channel_state_plain(status, ch)],
                "faulted": status.is_faulted(ch),
                "powerGood": status.is_power_good(ch),
                "sensorOnline": status.is_online(ch),
                "volts": round(meas.volts, 3),
                "amps": round(meas.amps, 4),
                "watts": round(meas.watts, 3),
            })
        else:
            port.update({key: None for key in (
                "on", "state", "faulted", "powerGood", "sensorOnline",
                "volts", "amps", "watts")})
        ports.append(port)

    doc: dict[str, Any] = {
        "serial": serial,
        "name": settings.hub_name(serial),
        "product": product,
        "configPath": str(settings.path),
        "portCount": count,
    }
    if status is not None:
        doc["totalWatts"] = round(status.total_watts, 3)
        doc["uptimeMs"] = status.uptime_ms
        doc["flags"] = [f.name for f in proto.Flags
                        if f.value and f.name and f in status.flags]
    if error is not None:
        doc["error"] = error
    doc["ports"] = ports
    return doc


def _print_json(doc: Any) -> None:
    # ASCII escapes keep the output safe through any console code page; every
    # JSON parser turns them back into the original text.
    print(json.dumps(doc, indent=2))


def _print_ports_table(doc: dict[str, Any]) -> None:
    """Port, state, name and the description wrapped to the terminal."""
    ports = doc["ports"]
    name_width = min(24, max([4] + [len(p["name"] or "") for p in ports]))
    lead = f"{'PORT':>4}  {'STATE':<10}  {'NAME':<{name_width}}  "
    indent = " " * len(lead)
    term = shutil.get_terminal_size((100, 24)).columns
    desc_width = max(24, term - len(lead) - 1)

    title = doc["name"] or doc["product"]
    print(f"{_bold(title)}  {_dim(doc['serial'])}")
    print(f"{lead}DESCRIPTION")
    print(_dim("-" * min(term - 1, len(lead) + desc_width)))

    for p in ports:
        plain = {v: k for k, v in _STATE_KEYS.items()}.get(p["state"], "?")
        state = _colour_state(plain) + " " * max(0, 10 - len(plain))
        name = _fit(p["name"] or "-", name_width)
        lines = textwrap.wrap(p["description"] or "", desc_width) or [_dim("-")]
        print(f"{p['number']:>4}  {state}  {name:<{name_width}}  {lines[0]}")
        for line in lines[1:]:
            print(f"{indent}{line}")


def _resolve_serial(args: argparse.Namespace, settings: cfg.Settings) -> str:
    """The full serial of the hub to name things on, without opening it.

    Enumeration gives the serial and does not claim the device. With no
    matching hub attached, a ``--serial`` that matches exactly one hub in the
    settings file is accepted, so ports can be described before plugging in.
    """
    try:
        info = find_hub(args.serial)
    except HidError:
        if args.serial:
            wanted = args.serial.upper()
            known = [k for k in settings.configured_hubs() if k.upper().endswith(wanted)]
            if len(known) == 1:
                return known[0]
        raise
    if not info.serial_number:
        raise HidError("this hub reports no serial number, so its ports cannot be named")
    return info.serial_number


def _port_text(args: argparse.Namespace, what: str) -> int:
    """Shared body of ``name`` and ``describe``: show, set or clear one value."""
    if not 1 <= args.port <= proto.MAX_CHANNELS:
        raise ValueError(f"port must be 1 to {proto.MAX_CHANNELS}, got {args.port}")
    if args.clear and args.text:
        raise ValueError("give either a text or --clear, not both")

    index = args.port - 1
    settings = _load_settings(args)
    serial = _resolve_serial(args, settings)
    limit = cfg.MAX_NAME_LENGTH if what == "name" else cfg.MAX_DESCRIPTION_LENGTH
    getter = settings.port_name if what == "name" else settings.port_description
    setter = settings.set_port_name if what == "name" else settings.set_port_description

    if not args.clear and not args.text:
        value = getter(serial, index)
        if value is None:
            print(_dim(f"port {args.port} has no {what}"), file=sys.stderr)
        else:
            print(value)
        return 0

    if settings.error:
        raise cfg.ConfigError(f"refusing to write: {settings.error}. Fix or remove the file first.")

    text = None if args.clear else " ".join(args.text)
    stored = setter(serial, index, text)
    if settings.dirty:
        settings.save()

    if stored is None:
        print(f"port {args.port} {what} cleared")
    else:
        print(f"port {args.port} {what}: {stored}")
        if len(text.strip()) > limit:
            print(_yellow(f"note: cut to {limit} characters"), file=sys.stderr)
    print(_dim(f"({settings.path})"), file=sys.stderr)
    return 0


def cmd_name(args: argparse.Namespace) -> int:
    return _port_text(args, "name")


def cmd_describe(args: argparse.Namespace) -> int:
    return _port_text(args, "description")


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
    with SmartHub.open(args.serial, args.config) as hub:
        status = hub.read_status()
        settings = _load_settings(args)
        if args.json:
            _print_json(_hub_document(hub.serial_number, hub.product, settings, status))
            return 0
        _print_status_table(
            status, names=_port_names(settings, hub.serial_number, status.channel_count))
        _warn_about_flags(status)
    return 0


def cmd_ports(args: argparse.Namespace) -> int:
    """Every port with its name and description, and its state when readable.

    The names come from the settings file, so they are worth showing even if
    the board cannot be opened right now; the electrical fields are then null.
    """
    settings = _load_settings(args)
    info = find_hub(args.serial)
    serial = info.serial_number or "unknown"
    status = None
    error = None
    try:
        with SmartHub(info, args.config) as hub:
            status = hub.read_status()
    except HidError as exc:
        error = str(exc)
        print(_yellow(f"warning: could not read the hub ({exc}); showing names only. "
                      "If the desktop app or daemon has it open, use its Web API."),
              file=sys.stderr)

    doc = _hub_document(serial, info.product or "USB Smart Hub", settings, status, error)
    if args.json:
        _print_json(doc)
    else:
        _print_ports_table(doc)
        if status is not None:
            _warn_about_flags(status)
    return 0 if status is not None else 1


def cmd_monitor(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial, args.config) as hub:
        first = True
        try:
            while True:
                status = hub.read_status()
                # Re-read every pass, so a port renamed in the desktop app
                # shows up here; the file is tiny.
                settings = cfg.Settings.load(args.config)
                names = _port_names(settings, hub.serial_number, status.channel_count)

                if not first:
                    # Redraw in place: the table plus its two rules and the
                    # total line. Only when attached to a terminal, so a
                    # redirected run stays a readable log.
                    if _COLOUR:
                        print(f"\033[{status.channel_count + 4}A", end="")
                first = False

                _print_status_table(status, names=names)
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


def cmd_cycle(args: argparse.Namespace) -> int:
    with SmartHub.open(args.serial) as hub:
        print(f"channel {args.channel} off for {args.off:g} s ...", flush=True)
        try:
            hub.power_cycle(args.channel - 1, off_time=args.off)
        except (HidError, ValueError) as exc:
            print(f"error: {exc}", file=sys.stderr)
            return 1
        print(f"channel {args.channel} on again")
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
        print(f"blinking channel 1 {args.blinks} times", flush=True)
        try:
            hub.identify(args.blinks)
        except ValueError as exc:
            print(f"error: {exc}", file=sys.stderr)
            return 1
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


def _selftest_config(check) -> None:
    """The settings file contract shared with the desktop app, in a temp dir.

    Never touches the user's real file: every path here is explicit.
    """
    import os
    import tempfile
    from pathlib import Path

    # Path resolution, every branch, independent of this machine.
    check("config: --config wins",
          cfg.config_path("/x/override.json", environ={cfg.ENV_VAR: "/x/env.json"}),
          Path("/x/override.json"))
    check("config: env var",
          cfg.config_path(environ={cfg.ENV_VAR: "/x/env.json", "APPDATA": "/appdata"},
                          platform="win32"),
          Path("/x/env.json"))
    check("config: windows appdata",
          cfg.config_path(environ={"APPDATA": "/appdata"}, platform="win32"),
          Path("/appdata") / "usbSmartHub" / "settings.json")
    check("config: xdg",
          cfg.config_path(environ={"XDG_CONFIG_HOME": "/xdg"}, platform="linux"),
          Path("/xdg") / "usbSmartHub" / "settings.json")
    check("config: empty xdg falls back",
          cfg.config_path(environ={"XDG_CONFIG_HOME": ""}, platform="linux"),
          Path.home() / ".config" / "usbSmartHub" / "settings.json")
    check("config: empty env var ignored",
          cfg.config_path(environ={cfg.ENV_VAR: " ", "XDG_CONFIG_HOME": "/xdg"},
                          platform="darwin"),
          Path("/xdg") / "usbSmartHub" / "settings.json")

    with tempfile.TemporaryDirectory() as tmp:
        path = os.path.join(tmp, "sub", "settings.json")

        # Missing file reads as empty; a clear on it writes nothing.
        check("config: missing reads empty", cfg.get_port_name("ABC", 0, path), None)
        cfg.set_port_name("ABC", 0, "  ", path)
        check("config: no-op clear creates no file", os.path.exists(path), False)

        # Round trip, creating the directory on the way.
        cfg.set_port_name("ABC", 0, "  Raspberry Pi 5 ", path)
        cfg.set_port_description("ABC", 0, "Boots from USB", path)
        check("config: name round trip", cfg.get_port_name("ABC", 0, path), "Raspberry Pi 5")
        check("config: description round trip",
              cfg.get_port_description("ABC", 0, path), "Boots from USB")
        check("config: serial case-insensitive", cfg.get_port_name("abc", 0, path),
              "Raspberry Pi 5")
        check("config: other channel unset", cfg.get_port_name("ABC", 1, path), None)
        check("config: no temp file left", os.path.exists(path + ".tmp"), False)

        # Unknown keys, at every level, survive a write.
        with open(path, encoding="utf-8") as fh:
            doc = json.load(fh)
        doc["WebApi"] = {"Enabled": True, "Port": 8765}
        doc["FutureThing"] = [1, 2, 3]
        doc["Hubs"]["ABC"]["Name"] = "Bench hub A"
        doc["Hubs"]["ABC"]["SomethingElse"] = {"x": 1}
        doc["Hubs"]["OTHER"] = {"ChannelLabels": {"3": "keep me"}}
        with open(path, "w", encoding="utf-8") as fh:
            json.dump(doc, fh)
        cfg.set_port_name("abc", 2, "Pixel 8", path)
        with open(path, encoding="utf-8") as fh:
            doc = json.load(fh)
        check("config: unknown top-level key kept", doc.get("WebApi"),
              {"Enabled": True, "Port": 8765})
        check("config: unknown list kept", doc.get("FutureThing"), [1, 2, 3])
        check("config: unknown hub key kept", doc["Hubs"]["ABC"].get("SomethingElse"),
              {"x": 1})
        check("config: other hub kept", doc["Hubs"]["OTHER"], {"ChannelLabels": {"3": "keep me"}})
        check("config: existing serial key reused", sorted(doc["Hubs"]), ["ABC", "OTHER"])
        check("config: hub name", cfg.get_hub_name("ABC", path), "Bench hub A")
        check("config: labels", doc["Hubs"]["ABC"]["ChannelLabels"],
              {"0": "Raspberry Pi 5", "2": "Pixel 8"})

        # Blank removes the key.
        cfg.set_port_name("ABC", 0, "", path)
        cfg.set_port_description("ABC", 0, None, path)
        with open(path, encoding="utf-8") as fh:
            doc = json.load(fh)
        check("config: blank removes name", "0" in doc["Hubs"]["ABC"]["ChannelLabels"], False)
        check("config: None removes description",
              "0" in doc["Hubs"]["ABC"].get("ChannelDescriptions", {}), False)

        # Limits.
        stored = cfg.set_port_description("ABC", 1, "  " + "d" * 600 + "  ", path)
        check("config: description cut to 500", len(stored or ""), cfg.MAX_DESCRIPTION_LENGTH)
        check("config: description stored cut",
              len(cfg.get_port_description("ABC", 1, path) or ""), 500)
        stored = cfg.set_port_name("ABC", 1, "n" * 100, path)
        check("config: name cut to 64", len(stored or ""), cfg.MAX_NAME_LENGTH)
        stored = cfg.set_port_description("ABC", 1, "Gr\u00fc\u00dfe \u2013 3 A", path)
        check("config: non-ascii round trip", cfg.get_port_description("ABC", 1, path),
              "Gr\u00fc\u00dfe \u2013 3 A")

        # A corrupt file reads as empty and is never overwritten.
        with open(path, "w", encoding="utf-8") as fh:
            fh.write("{ not json")
        broken = cfg.Settings.load(path)
        check("config: corrupt reads empty", broken.port_name("ABC", 1), None)
        check("config: corrupt reports error", broken.error is not None, True)
        try:
            cfg.set_port_name("ABC", 0, "x", path)
            refused = False
        except cfg.ConfigError:
            refused = True
        check("config: corrupt refuses write", refused, True)
        with open(path, encoding="utf-8") as fh:
            check("config: corrupt file untouched", fh.read(), "{ not json")


def _selftest_hidraw(check) -> None:
    """The Linux hidraw enumeration, against a fake sysfs tree.

    Opening a node needs real Linux, but finding the right one is plain file
    parsing and is checked here on any OS.
    """
    import os
    import tempfile

    from . import hid_transport as ht

    vendor = bytes.fromhex("0600FF 0901 A101 8501 7508 953F 0901 8102 C0".replace(" ", ""))
    keyboard = bytes.fromhex("0501 0906 A101 C0".replace(" ", ""))
    check("hidraw: vendor descriptor", ht.parse_report_descriptor_usage(vendor), (0xFF00, 1))
    check("hidraw: keyboard descriptor", ht.parse_report_descriptor_usage(keyboard), (0x01, 6))
    check("hidraw: empty descriptor", ht.parse_report_descriptor_usage(b""), (0, 0))
    check("hidraw: HIDIOCGFEATURE(64)", hex(ht.hidiocgfeature(64)), "0xc0404807")

    with tempfile.TemporaryDirectory() as tmp:
        def node(name, hid_id, desc, uniq="3E0031001051353232343036"):
            device = os.path.join(tmp, name, "device")
            os.makedirs(device)
            with open(os.path.join(device, "uevent"), "w") as fh:
                fh.write(f"DRIVER=hid-generic\nHID_ID={hid_id}\n"
                         f"HID_NAME=pid.codes USB Smart Hub\nHID_UNIQ={uniq}\n")
            with open(os.path.join(device, "report_descriptor"), "wb") as fh:
                fh.write(desc)

        node("hidraw0", "0003:0000046D:0000C52B", vendor)          # someone else's
        node("hidraw1", "0003:00001209:00005B01", keyboard)        # wrong interface
        node("hidraw2", "0003:00001209:00005B01", vendor)          # the hub
        found = list(ht._hidraw_enumerate(
            proto.USB_VID, proto.USB_PID, proto.HID_USAGE_PAGE, proto.HID_USAGE, sysfs=tmp))
        check("hidraw: one match", [f.path for f in found], ["/dev/hidraw2"])
        if found:
            check("hidraw: serial", found[0].serial_number, "3E0031001051353232343036")
            check("hidraw: product", found[0].product, "pid.codes USB Smart Hub")
            check("hidraw: usage page", found[0].usage_page, 0xFF00)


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

    _selftest_config(check)
    _selftest_hidraw(check)

    print(_bold("Rendered from a synthetic report:"))
    print()
    _print_status_table(status, names={0: "Raspberry Pi 5", 3: "Short-test jig"})
    print()

    if failures:
        print(_red(f"{len(failures)} check(s) failed:"))
        for f in failures:
            print(f"  {f}")
        return 1

    print(_green("all protocol, settings file and hidraw checks passed"))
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
    parser.add_argument(
        "-c", "--config", default=None, metavar="PATH",
        help="settings file holding port names and descriptions (default: "
             f"${cfg.ENV_VAR}, else the file shared with the desktop app)")

    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("list", help="list attached hubs").set_defaults(func=cmd_list)
    sub.add_parser("info", help="show board and firmware details").set_defaults(func=cmd_info)
    p_status = sub.add_parser("status", help="print one measurement snapshot")
    p_status.add_argument("--json", action="store_true",
                          help="print machine-readable JSON instead of a table")
    p_status.set_defaults(func=cmd_status)

    p_ports = sub.add_parser(
        "ports", help="list every port with its state, name and description")
    p_ports.add_argument("--json", action="store_true",
                         help="print machine-readable JSON, for scripts and agents")
    p_ports.set_defaults(func=cmd_ports)

    for command, what, func, example in (
            ("name", "name", cmd_name, '"Raspberry Pi 5"'),
            ("describe", "description", cmd_describe,
             '"DUT, boots from the USB SSD on port 4, needs 3 A"')):
        limit = cfg.MAX_NAME_LENGTH if what == "name" else cfg.MAX_DESCRIPTION_LENGTH
        p_text = sub.add_parser(
            command, help=f"show, set or clear a port's {what}",
            description=f"Without TEXT print the port's {what}; with TEXT set it "
                        f"(trimmed, at most {limit} characters); --clear removes it. "
                        f"Stored in the settings file shared with the desktop app. "
                        f"Example: usbsmarthub {command} 3 {example}")
        p_text.add_argument("port", type=int, help="port number, 1 based")
        p_text.add_argument("text", nargs="*", help="new text; several words are joined")
        p_text.add_argument("--clear", action="store_true", help=f"remove the {what}")
        p_text.set_defaults(func=func)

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

    p_cycle = sub.add_parser(
        "cycle", help="power cycle one channel: off, wait, back on")
    p_cycle.add_argument("channel", type=int, help="channel number, 1 based")
    p_cycle.add_argument("--off", type=float, default=DEFAULT_CYCLE_OFF_TIME,
                         help=f"seconds to keep it off (default "
                              f"{DEFAULT_CYCLE_OFF_TIME:g})")
    p_cycle.set_defaults(func=cmd_cycle)

    p_mask = sub.add_parser("mask", help="set every channel from a bitmask")
    p_mask.add_argument("mask", help="bitmask, e.g. 0x0F or 15")
    p_mask.set_defaults(func=cmd_mask)

    p_all = sub.add_parser("all", help="switch every channel on or off")
    p_all.add_argument("state", choices=["on", "off"])
    p_all.set_defaults(func=cmd_all)

    p_ident = sub.add_parser(
        "identify", help="blink channel 1 to show which hub this is "
                         "(switches whatever is plugged into it)")
    p_ident.add_argument("--blinks", type=int, default=3,
                         help="how many times to blink, 1 to 10 (default 3)")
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
    # Names and descriptions are free text; never let a console code page
    # that cannot show a character turn into a traceback.
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            try:
                stream.reconfigure(errors="replace")
            except (ValueError, OSError):
                pass

    parser = build_parser()
    args = parser.parse_args(argv)

    try:
        return args.func(args)
    except (HidError, cfg.ConfigError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    raise SystemExit(main())
