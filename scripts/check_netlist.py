#!/usr/bin/env python3
"""Check the firmware's board map against the netlist.

The channel table in firmware/src/board.c is hand written from
hardware/*.net. This re-derives it from the netlist and compares, so a board
revision that moves a pin fails here rather than on the bench.

    python scripts/check_netlist.py            # check
    python scripts/check_netlist.py --dump     # print the derived table
    python scripts/check_netlist.py --diff OLD # compare two netlist revisions

Exit code is 0 when everything agrees, 1 otherwise.
"""

from __future__ import annotations

import argparse
import collections
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# STM32F405RGT6, LQFP-64. Only the pins this board uses need naming, but the
# power pins are here too because they are what proves the numbering is right.
LQFP64 = {
    1: "VBAT", 2: "PC13", 3: "PC14", 4: "PC15", 5: "PH0", 6: "PH1", 7: "NRST",
    8: "PC0", 9: "PC1", 10: "PC2", 11: "PC3", 12: "VSSA", 13: "VDDA",
    14: "PA0", 15: "PA1", 16: "PA2", 17: "PA3", 18: "VSS", 19: "VDD",
    20: "PA4", 21: "PA5", 22: "PA6", 23: "PA7", 24: "PC4", 25: "PC5",
    26: "PB0", 27: "PB1", 28: "PB2", 29: "PB10", 30: "PB11", 31: "VCAP_1",
    32: "VDD", 33: "PB12", 34: "PB13", 35: "PB14", 36: "PB15", 37: "PC6",
    38: "PC7", 39: "PC8", 40: "PC9", 41: "PA8", 42: "PA9", 43: "PA10",
    44: "PA11", 45: "PA12", 46: "PA13", 47: "VCAP_2", 48: "VDD", 49: "PA14",
    50: "PA15", 51: "PC10", 52: "PC11", 53: "PC12", 54: "PD2", 55: "PB3",
    56: "PB4", 57: "PB5", 58: "PB6", 59: "PB7", 60: "BOOT0", 61: "PB8",
    62: "PB9", 63: "VSS", 64: "VDD",
}

# Pins whose net is fixed by the package, used to confirm the pin numbering
# before trusting any signal assignment.
POWER_PINS = {
    1: "3.3V_MCU", 7: "RESET", 12: "GND", 13: "3.3V_MCU", 18: "GND",
    19: "3.3V_MCU", 32: "3.3V_MCU", 48: "3.3V_MCU", 63: "GND", 64: "3.3V_MCU",
}

# INA230 / INA226 address from the A1 (pin 1) and A0 (pin 2) strapping, as
# the VSSOP-10 pinout has them. Rev 1 bring-up confirmed this on the bus: the
# six fitted parts answer at 0x40..0x45, which the reverse assumption cannot
# produce.
STRAP_LEVEL = {"GND": "GND", "3.3V_MCU": "VS", "SDA1": "SDA", "SCL1": "SCL"}
ADDRESS_TABLE = {
    ("GND", "GND"): 0x40, ("GND", "VS"): 0x41, ("GND", "SDA"): 0x42, ("GND", "SCL"): 0x43,
    ("VS", "GND"): 0x44, ("VS", "VS"): 0x45, ("VS", "SDA"): 0x46, ("VS", "SCL"): 0x47,
    ("SDA", "GND"): 0x48, ("SDA", "VS"): 0x49, ("SDA", "SDA"): 0x4A, ("SDA", "SCL"): 0x4B,
    ("SCL", "GND"): 0x4C, ("SCL", "VS"): 0x4D, ("SCL", "SDA"): 0x4E, ("SCL", "SCL"): 0x4F,
}

SWITCH_VALUE = "TPS25210LRPWR"
INA_VALUE = "INA230AIDGSR"


def parse_netlist(path):
    """Return (components, nets). Components map refdes -> (footprint, value)."""
    with open(path, encoding="utf-8", errors="replace") as handle:
        text = handle.read().replace("\r\n", "\n")

    components = {}
    for match in re.finditer(r"\[\s*\n(\S+)\s*\n(\S+)\s*\n([^\n]*)\n", text):
        components[match.group(1)] = (match.group(2), match.group(3).strip())

    nets = {}
    for match in re.finditer(r"\(\s*(\S+)\s*\n(.*?)\n\)", text, re.S):
        nets[match.group(1)] = [p.strip() for p in match.group(2).split() if p.strip()]

    return components, nets


def derive_channels(components, nets):
    """Work out the channel table from the netlist alone."""
    pin_to_net = {pin: net for net, pins in nets.items() for pin in pins}

    switches = [r for r, (_fp, v) in components.items() if v == SWITCH_VALUE]
    inas = [r for r, (_fp, v) in components.items() if v == INA_VALUE]

    addresses = {}
    for ina in inas:
        a1 = STRAP_LEVEL[pin_to_net[ina + "-1"]]
        a0 = STRAP_LEVEL[pin_to_net[ina + "-2"]]
        addresses[ina] = ADDRESS_TABLE[(a1, a0)]

    rows = []
    for switch in switches:
        out_net = pin_to_net[switch + "-6"]
        ina = next(u for u in inas if pin_to_net.get(u + "-8") == out_net)

        en_net = pin_to_net[switch + "-1"]
        pg_net = pin_to_net[switch + "-3"]
        en_pin = int(next(p for p in nets[en_net] if p.startswith("U4-")).split("-")[1])
        pg_pin = int(next(p for p in nets[pg_net] if p.startswith("U4-")).split("-")[1])

        rows.append({
            "switch": switch,
            "ina": ina,
            "addr": addresses[ina],
            "en_pin": en_pin,
            "en_port": LQFP64[en_pin],
            "pg_pin": pg_pin,
            "pg_port": LQFP64[pg_pin],
        })

    # Channel order follows the EN net name, which is what the silkscreen uses.
    def channel_index(row):
        net = pin_to_net[row["switch"] + "-1"]
        match = re.search(r"EN_CH(\d+)", net)
        return int(match.group(1)) if match else 99

    rows.sort(key=channel_index)
    return rows, addresses


def parse_board_c(path):
    """Pull the channel table out of firmware/src/board.c."""
    with open(path, encoding="utf-8") as handle:
        text = handle.read()

    body = re.search(r"g_board_channels\[[^\]]*\]\s*=\s*\{(.*?)\n\};", text, re.S)
    if body is None:
        raise SystemExit("could not find g_board_channels in board.c")

    rows = []
    pattern = (r"\{\s*(GPIO[A-Z]),\s*GPIO_PIN_(\d+),\s*"
               r"(GPIO[A-Z]),\s*GPIO_PIN_(\d+),\s*"
               r"0x([0-9A-Fa-f]{2})u,\s*\"([^\"]+)\"\s*\}")
    for m in re.finditer(pattern, body.group(1)):
        rows.append({
            "en_port": "P" + m.group(1)[-1] + m.group(2),
            "pg_port": "P" + m.group(3)[-1] + m.group(4),
            "addr": int(m.group(5), 16),
            "switch": m.group(6),
        })
    return rows


def check(netlist_path, board_c_path, dump=False):
    components, nets = parse_netlist(netlist_path)
    pin_to_net = {pin: net for net, pins in nets.items() for pin in pins}
    problems = []

    # 1. The pin numbering itself.
    for pin, expected in POWER_PINS.items():
        got = pin_to_net.get(f"U4-{pin}")
        if got != expected:
            problems.append(
                f"pin {pin} ({LQFP64[pin]}) is on net {got!r}, expected {expected!r}. "
                f"The LQFP-64 pin numbering assumption is wrong.")

    derived, addresses = derive_channels(components, nets)

    # 2. Addresses must be unique or two parts answer at once.
    duplicates = [a for a, n in collections.Counter(addresses.values()).items() if n > 1]
    for addr in duplicates:
        sharing = [u for u, a in addresses.items() if a == addr]
        problems.append(f"INA230 address 0x{addr:02X} is shared by {', '.join(sharing)}")

    if dump:
        print(f"{'Ch':>2}  {'Switch':<6} {'INA':<5} {'Addr':<5} "
              f"{'EN':<12} {'FAULT':<12}")
        for i, row in enumerate(derived, 1):
            print(f"{i:>2}  {row['switch']:<6} {row['ina']:<5} 0x{row['addr']:02X}  "
                  f"{row['en_port']} ({row['en_pin']:>2})   "
                  f"{row['pg_port']} ({row['pg_pin']:>2})")
        print()

    # 3. board.c must match.
    firmware = parse_board_c(board_c_path)
    if len(firmware) != len(derived):
        problems.append(
            f"board.c lists {len(firmware)} channels, the netlist has {len(derived)}")
    else:
        for i, (fw, net) in enumerate(zip(firmware, derived), 1):
            for field, label in (("en_port", "EN pin"),
                                 ("pg_port", "FAULT pin"),
                                 ("addr", "INA230 address"),
                                 ("switch", "load switch")):
                if fw[field] != net[field]:
                    got = fw[field]
                    want = net[field]
                    if field == "addr":
                        got, want = f"0x{got:02X}", f"0x{want:02X}"
                    problems.append(
                        f"channel {i} {label}: board.c has {got}, netlist says {want}")

    return problems


def diff(old_path, new_path):
    """Report what changed between two netlist revisions."""
    old_c, old_n = parse_netlist(old_path)
    new_c, new_n = parse_netlist(new_path)

    print(f"components: {len(old_c)} -> {len(new_c)}")
    print(f"nets:       {len(old_n)} -> {len(new_n)}")

    added = sorted(set(new_c) - set(old_c))
    removed = sorted(set(old_c) - set(new_c))
    if added:
        print("\nadded components:")
        for r in added:
            print(f"  {r}  {new_c[r][1]}")
    if removed:
        print("\nremoved components:", ", ".join(removed))

    changed_values = [r for r in set(old_c) & set(new_c) if old_c[r] != new_c[r]]
    if changed_values:
        print("\nchanged components:")
        for r in sorted(changed_values):
            print(f"  {r}: {old_c[r][1]} -> {new_c[r][1]}")

    old_sets = {n: set(p) for n, p in old_n.items()}
    new_sets = {n: set(p) for n, p in new_n.items()}

    if set(new_sets) - set(old_sets):
        print("\nadded nets:", ", ".join(sorted(set(new_sets) - set(old_sets))))
    if set(old_sets) - set(new_sets):
        print("removed nets:", ", ".join(sorted(set(old_sets) - set(new_sets))))

    print("\nchanged nets:")
    any_change = False
    for name in sorted(set(old_sets) & set(new_sets)):
        if old_sets[name] != new_sets[name]:
            any_change = True
            gone = sorted(old_sets[name] - new_sets[name])
            came = sorted(new_sets[name] - old_sets[name])
            print(f"  {name}:  -{gone}  +{came}")
    if not any_change:
        print("  none")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--netlist", default=None, help="netlist to check")
    parser.add_argument("--board", default=os.path.join(ROOT, "firmware", "src", "board.c"))
    parser.add_argument("--dump", action="store_true", help="print the derived table")
    parser.add_argument("--diff", metavar="OLD", default=None,
                        help="compare an older netlist revision against the current one")
    args = parser.parse_args(argv)

    netlist = args.netlist
    if netlist is None:
        candidates = sorted(
            os.path.join(ROOT, "hardware", f)
            for f in os.listdir(os.path.join(ROOT, "hardware"))
            if f.endswith(".net"))
        if not candidates:
            sys.exit("no netlist found in hardware/")
        netlist = candidates[-1]

    if args.diff:
        diff(args.diff, netlist)
        return 0

    problems = check(netlist, args.board, dump=args.dump)

    if problems:
        print(f"{len(problems)} problem(s) found in {os.path.basename(netlist)}:")
        for p in problems:
            print(f"  - {p}")
        return 1

    print(f"board.c agrees with {os.path.basename(netlist)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
