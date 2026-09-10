# Hardware reference, rev 1

Everything here is derived from `hardware/usbSmartHub_NetList_2026-09-10.net`.
The firmware's `firmware/include/board.h` and `firmware/src/board.c` follow this
document exactly; if the board is respun, change both together.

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
| SWD | TC2030-ARMSWD | "1" |
| LEDs | red / green, 0603, 220 Ω series | LED2 / LED3, R33 / R34 |
| BOOT0 button | B3U-1000PM | KEY1 |

## Channel map

Each channel is `USB_5V_IN → shunt → TPS25210 → output pad`, with the INA230
measuring current across the shunt and bus voltage at the switch output.

| Ch | Load switch | Shunt | INA230 | I2C addr | EN pin | FAULT pin |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | U2  | U1  | U7  | 0x40 | PC0 (8)  | PC1 (9)  |
| 2 | U10 | U8  | U9  | 0x44 | PC2 (10) | PC3 (11) |
| 3 | U11 | U13 | U12 | 0x48 | PA4 (20) | PA5 (21) |
| 4 | U14 | U16 | U15 | 0x4C | PA6 (22) | PA7 (23) |
| 5 | U28 | U26 | U27 | 0x41 | PC4 (24) | PC5 (25) |
| 6 | U23 | U25 | U24 | 0x45 | PB0 (26) | PB1 (27) |
| 7 | U22 | U20 | U21 | 0x49 | PB5 (57) | PB4 (56) |
| 8 | U19 | U17 | U18 | 0x4D | PB3 (55) | PD2 (54) |

Numbers in brackets are LQFP-64 pin numbers, so the table can be checked
against the netlist without a pinout to hand.

### INA230 addressing

The address comes from the A0 (pin 1) and A1 (pin 2) strapping:

| A1 \ A0 | GND | VS | SDA | SCL |
| --- | --- | --- | --- | --- |
| **GND** | 0x40 | 0x41 | 0x42 | 0x43 |
| **VS**  | 0x44 | 0x45 | 0x46 | 0x47 |
| **SDA** | 0x48 | 0x49 | 0x4A | 0x4B |
| **SCL** | 0x4C | 0x4D | 0x4E | 0x4F |

All eight parts land on distinct addresses, so a single I2C1 bus reaches every
channel with no muxing.

## Other pins

| Net | Pin | Notes |
| --- | --- | --- |
| USB_DM / USB_DP | PA11 (44) / PA12 (45) | 22 Ω series, R8 / R6 |
| SCL1 / SDA1 | PB6 (58) / PB7 (59) | INA230 bus, 4k7 pull-ups R11 / R10 |
| SCL2 / SDA2 | PB10 (29) / PB11 (30) | H1 control port, no pull-ups fitted |
| LED1_GN | PC14 (3) | green, LED3 |
| LED2_RD | PC15 (4) | red, LED2 |
| NRST | pin 7 | TC2030 pin 3, 100 nF (C36) and 10k (R14) |
| BOOT0 | pin 60 | KEY1 to 3V3, 10k pulldown R13 |
| SWDIO / SWCLK | PA13 (46) / PA14 (49) | TC2030 pins 2 / 4 |

## Scaling

With a 33 mΩ shunt and the INA230's ±81.92 mV shunt range, the highest current
the part can express is 2.482 A. The firmware picks a 100 µA current LSB, which
gives `CAL = 0.00512 / (100e-6 × 0.033) = 1551`, and a matching 2.5 mW power
LSB. Bus voltage is a fixed 1.25 mV per count.

## Review notes

Four things in this netlist are worth confirming before the next build.

**SWO is not usable.** The TC2030 header brings SWO out on pin 6, which is
wired to PA15 (net `SWO`, pin 50). Trace output needs PB3/TRACESWO, and PB3 is
already taken by `EN_CH8`. Nothing can drive that header pin, so plan on
J-Link RTT for a debug console rather than SWO. `.vscode/launch.json` is set up
for RTT for this reason.

**LED drive is over spec.** PC13, PC14 and PC15 are backup domain pins limited
to about 3 mA of sink or source. With 220 Ω to a 3.3 V rail the LEDs ask for
roughly 5 mA. They will light, but consider 470 Ω to 1 kΩ on the next spin.

**Check the output pad labelling.** Electrically, pad `nG` carries the switched
output (it joins the TPS25210 OUT pin) and pad `n+` is ground. That is the
opposite of what the names suggest, so either the silkscreen or the net names
look swapped.

**H1 has no bus pull-ups.** Any master on the I2C control port must supply its
own. The firmware enables the STM32's internal pull-ups so the lines are not
left floating, but those are far too weak for 400 kHz.
