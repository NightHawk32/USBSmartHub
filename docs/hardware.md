# Hardware reference, rev 1

Everything here is derived from `hardware/usbSmartHub_NetList_2026-09-10.net`.
The firmware's `firmware/include/board.h` and `firmware/src/board.c` follow this
document exactly; if the board is respun, change both together.

The MCU pin numbering below was checked against the LQFP-64 pinout rather than
assumed. Ten pins are fixed by the package and cannot be moved by the board
designer: VBAT on 1, NRST on 7, VSSA and VDDA on 12 and 13, VSS and VDD on 18
and 19, VDD on 32 and 48, and VSS and VDD on 63 and 64. All ten sit on the
expected net in the netlist, and VCAP_1 (31) and VCAP_2 (47) each carry their
own decoupling capacitor as they should. That pins down the numbering, so the
signal assignments below follow from it. `make check_netlist` re-runs this
check.

## Parts

| Function | Part | Reference designators |
| --- | --- | --- |
| MCU | STM32F405RGT6, LQFP-64 | U4 |
| Clock | CSTCE8M00G55Z, 8 MHz ceramic resonator | U3 |
| 3V3 rail | AP2112K-3.3 | U6 |
| Load switch | TPS25210, VQFN-10 | U2, U10, U11, U14, U19, U22, U23, U28 |
| Current monitor | INA230, VSSOP-10 | U7, U9, U12, U15, U18, U21, U24, U27 |
| Shunt | 33 mΩ, 2512 | U1, U8, U13, U16, U17, U20, U25, U26 |
| Upstream USB | 4-pin header, 5 V / D+ / D− / GND | U5 |
| I2C control port | BM04B-GHS (JST GH), 5 V / SCL / SDA / GND | H1 |
| I2C pull-ups | 4k7 to 3V3 on SCL2 and SDA2 | R7, R9 |
| SWD | TC2030-ARMSWD | "1" |
| LEDs | red / green, 0603, 220 Ω series | LED2 / LED3, R33 / R34 |
| BOOT0 button | B3U-1000PM | KEY1 |

133 components, 88 nets, and every component is connected to at least one net.

## Channel map

Each channel is `USB_5V_IN → shunt → TPS25210 → output pad`, with the INA230
measuring current across the shunt and bus voltage at the switch output.

| Ch | Load switch | Shunt | INA230 | I2C addr | EN pin | FAULT pin | Output pad |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | U2  | U1  | U7  | 0x40 | PC0 (8)   | PC1 (9)  | 1+ |
| 2 | U10 | U8  | U9  | 0x41 | PC2 (10)  | PC3 (11) | 2+ |
| 3 | U11 | U13 | U12 | 0x42 | PA4 (20)  | PA5 (21) | 3+ |
| 4 | U14 | U16 | U15 | 0x43 | PA6 (22)  | PA7 (23) | 4+ |
| 5 | U28 | U26 | U27 | 0x44 | PC4 (24)  | PC5 (25) | 5+ |
| 6 | U23 | U25 | U24 | 0x45 | PB0 (26)  | PB1 (27) | 6+ |
| 7 | U22 | U20 | U21 | 0x46 | PB5 (57)  | PB4 (56) | 7+ |
| 8 | U19 | U17 | U18 | 0x47 | PC12 (53) | PD2 (54) | 8+ |

Numbers in brackets are LQFP-64 pin numbers. Pad `n+` is the switched output
and pad `nG` is its ground return.

**Channel 8's enable is PC12, not PB3.** Channels 7 and 8 otherwise sit in a
PB3/PB4/PB5 run, which makes PC12 look like a mistake. It is deliberate: PB3 is
TRACESWO and is needed for the debug console, so channel 8 was moved off it.

### INA230 addressing

The address comes from the A1 (pin 1) and A0 (pin 2) strapping, which puts
channel n at 0x40 + (n − 1):

| A1 \ A0 | GND | VS | SDA | SCL |
| --- | --- | --- | --- | --- |
| **GND** | 0x40 | 0x41 | 0x42 | 0x43 |
| **VS**  | 0x44 | 0x45 | 0x46 | 0x47 |
| **SDA** | 0x48 | 0x49 | 0x4A | 0x4B |
| **SCL** | 0x4C | 0x4D | 0x4E | 0x4F |

All eight parts land on distinct addresses, so a single I2C1 bus reaches every
channel with no muxing. The firmware uses this to work out how many channels a
board is populated with, rather than assuming eight.

## Other pins

| Net | Pin | Notes |
| --- | --- | --- |
| USB_DM / USB_DP | PA11 (44) / PA12 (45) | 22 Ω series, R8 / R6, to U5 |
| SCL1 / SDA1 | PB6 (58) / PB7 (59) | INA230 bus, 4k7 pull-ups R11 / R10 |
| SCL2 / SDA2 | PB10 (29) / PB11 (30) | H1 control port, 4k7 pull-ups R7 / R9 |
| LED1_GN | PC14 (3) | green, LED3, anode to pin, 220 Ω to GND |
| LED2_RD | PC15 (4) | red, LED2, same arrangement |
| NRST | 7 | TC2030 pin 3, 100 nF (C36) and 10k pull-up (R14) |
| BOOT0 | 60 | KEY1 to 3V3, 10k pulldown R13 |
| SWDIO / SWCLK | PA13 (46) / PA14 (49) | TC2030 pins 2 / 4 |
| SWO | PB3 (55) | TC2030 pin 6, TRACESWO |

VBUS is **not** routed to PA9, so the USB core must be configured with VBUS
sensing disabled or it never leaves the suspended state. PA15, PC10 and PC11
are unused.

## Power

The board is fed from `USB_5V_IN`, which is bridged between the upstream USB
header (U5 pin 1) and the H1 connector (pin 1). That same rail feeds all eight
shunts and the AP2112K that makes 3V3, so a hub delivering several amps should
be powered through H1 rather than through the upstream data cable.

## Scaling

With a 33 mΩ shunt and the INA230's ±81.92 mV shunt range, the highest current
the part can express is 2.482 A. The firmware picks a 100 µA current LSB, which
gives `CAL = 0.00512 / (100e-6 × 0.033) = 1551`, and a matching 2.5 mW power
LSB. Bus voltage is a fixed 1.25 mV per count.

## Review notes

### Resolved in this revision

The netlist has been revised since the first review, and three findings are now
fixed. They are recorded here so the reasoning is not lost.

**SWO now works.** It was routed to PA15, where nothing can drive trace output,
while PB3/TRACESWO was consumed by `EN_CH8`. The revision swaps them: `SWO` is
now PB3 and `EN_CH8` moved to PC12. The debug console runs over SWO/ITM as a
result, and `firmware/src/trace.c` uses it.

**Output pad labelling was corrected.** Previously pad `nG` carried the
switched output while `n+` went to ground, the opposite of what the names
imply. Now `n+` is the output and `nG` is ground.

**The I2C control port has pull-ups.** R7 and R9 (4k7 to 3V3) were added on
SCL2 and SDA2, so a master on H1 no longer has to bring its own.

### Still open

**LED drive is over spec.** PC13, PC14 and PC15 are the backup domain pins and
are limited to about 3 mA of sink or source. With 220 Ω (R33, R34) to a 3.3 V
rail the LEDs ask for roughly 5 mA. They will light, and the firmware only ever
drives one hard at a time, but 470 Ω to 1 kΩ would bring this inside the
datasheet limit on the next spin.

## Checking this document against a new netlist

The tables above were derived by parsing the netlist rather than by reading it,
and `scripts/check_netlist.py` does the same derivation on demand:

```sh
make check_netlist                                    # verify board.c matches
python scripts/check_netlist.py --dump                # print the derived table
python scripts/check_netlist.py --diff old.net        # what changed since old.net
```

The check confirms the LQFP-64 pin numbering against the ten power and reset
pins first, then re-derives every channel's switch, monitor, I2C address and
GPIO assignments and compares them with `firmware/src/board.c`. A moved pin
fails the check instead of surfacing on the bench: reverting channel 8's enable
to its pre-revision PB3 reports

```
channel 8 EN pin: board.c has PB3, netlist says PC12
```

The `--diff` mode compares the parsed structure of two revisions, which is how
the three fixes above were spotted. A textual diff of a 9000 line netlist would
not have shown them.
