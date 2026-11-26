# Firmware updates

A hub's firmware can be replaced over the same USB cable that controls it,
from Windows or Linux, with no driver to install and no debug probe. A small
bootloader in the first 32 KB of flash takes the new image over USB HID,
checks it, and only then starts it, so an update that is interrupted at any
point leaves the board waiting in the bootloader for another attempt rather
than bricked.

## Updating a board

Build the firmware first: `make firmware` writes `firmware/build/usbSmartHub.bin`,
plus a copy named after its version, such as `usbSmartHub-v1.1.0-hw1.bin`.
That `.bin` is the file every update tool takes. The `.hex` and `.elf` are for
the debugger.

Any of these does the whole update:

| Tool | Command |
| --- | --- |
| Desktop application | **Update firmware…** in the hub's header, then pick the `.bin` |
| Daemon, Windows or Linux | `usbsmarthubd update usbSmartHub.bin [--hub=SERIAL]` |
| Python client | `python -m usbsmarthub [-s SERIAL] update usbSmartHub.bin` |
| From the repository | `make update [HUB=SERIAL]` |

With one board attached the serial can be left out; with several, a unique
suffix of it is enough. `usbsmarthubd list` and `python -m usbsmarthub list`
show every board, including any sitting in the bootloader.

The update takes about ten seconds for the current 30 KB image:

1. **The image is checked** on the PC: header, size, vector table, CRC and
   hardware revision. A wrong or damaged file is refused here, before the
   board is touched.
2. **The firmware restarts into the bootloader.** Every output switches off
   first, because the bootloader does not supervise the load switches.
3. **The board comes back as the bootloader**, under USB product ID 0x5B02
   with the same serial number, which is how the tools follow it.
4. **The old image is erased, the new one written and verified.** The board
   computes the CRC itself and compares it with the image header.
5. **The new firmware starts**, and the tool waits for it to reappear and
   checks that it reports the expected version.

Outputs stay off after the update until something switches them on again.
Plan updates for when the loads can lose power.

### When an update is interrupted

Nothing needs doing beyond running the update again. A cable pulled
mid-write, a crashed tool or a power cut all leave a partial image whose CRC
does not match, so the bootloader refuses to start it and waits. It shows
this with the **red LED lit and the green one blinking**, and `list` shows the
board as *in bootloader*. `update` picks it up directly.

If the firmware asked for the bootloader but no update followed, from a stray
command or a tool killed before it erased anything, the bootloader gives up
after 60 seconds and restarts the intact firmware.

## Boards without a bootloader

Boards flashed before firmware 1.1 carry a single image at 0x08000000 and no
bootloader. `usbsmarthub info` and `usbsmarthubd list` show their bootloader
as *none*, and the update tools refuse them with a message saying so. They
need the bootloader installed once, by either of:

* **SWD**, with a J-Link on the TC2030 header: `make flash` writes the
  bootloader and the firmware in one go. After that, `make flash_app` writes
  only the firmware, and USB updates work.
* **ST's ROM DFU bootloader**, with no probe at all. Hold the **BOOT0 button
  (KEY1)** while plugging the board in; it enumerates as `0483:DF11`
  "STM32 BOOTLOADER". Then:

  ```sh
  dfu-util -a 0 -s 0x08000000 -D firmware/bootloader/build/usbSmartHubBoot.bin
  dfu-util -a 0 -s 0x08008000:leave -D firmware/build/usbSmartHub.bin
  ```

  On Linux `dfu-util` works as is (with a udev rule for `0483:df11`, or
  under sudo). On Windows the DFU device needs the WinUSB driver bound first,
  with [Zadig](https://zadig.akeo.ie) or by installing STM32CubeProgrammer,
  which can also do the writes itself.

The ROM DFU route is also the last resort if the bootloader itself were ever
damaged, since it lives in the chip's system memory and cannot be erased.

## How it is built

### Flash layout

| Range | Size | Sectors | Contents |
| --- | --- | --- | --- |
| 0x08000000 to 0x08007FFF | 32 KB | 0, 1 | bootloader (about 16.5 KB used) |
| 0x08008000 to 0x080FFFFF | 992 KB | 2 to 11 | firmware image |

The bootloader is never written over USB: the update protocol cannot address
it, so a bad update can never take the means of recovery with it.

The top 16 bytes of SRAM, from 0x2001FFF0, are left out of both linker scripts.
They are the mailbox through which the firmware asks for the bootloader:
SRAM survives a system reset, so the firmware writes a magic word and its
complement there and resets.

### Image header

The firmware carries a 32 byte header at offset 0x200, straight after its
vector table, defined in `firmware/include/boot_protocol.h`:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | magic, `USHA` (0x41485355) |
| 4 | 2 | header version, 1 |
| 6 | 2 | header size, 32 |
| 8 | 4 | image size in bytes |
| 12 | 4 | CRC-32 of the image |
| 16 | 3 | firmware major, minor, patch |
| 19 | 1 | hardware revision the image is for |
| 20 | 1 | wire protocol version |
| 21 | 1 | channels the firmware was built for |
| 22 | 10 | reserved |

The size and CRC are only known once the image is linked, so the build seals
the header afterwards: `scripts/fw_seal.py` computes them from the linked
binary and writes them back into the ELF's `.app_header` section, and only
then are the `.hex` and `.bin` produced. The debugger, `make flash` and the
USB update therefore all load the same sealed image.

The CRC is the standard CRC-32 that zlib computes, over the first *size*
bytes of the image, with the four bytes of the CRC field taken as zero. Gaps
between sections are filled with 0xFF, which is what erased flash holds, so
an image flashed from the `.hex` and one written over USB check out the same.

`python scripts/fw_seal.py --check FILE.bin` validates any image the way the
bootloader will, and `usbsmarthubd check FILE.bin` does the same.

### At reset

The bootloader decides before it touches a single peripheral:

* a request in the mailbox: stay, and wait for an update;
* otherwise, an image whose header, vectors, CRC and hardware revision all
  check out: set VTOR and jump to it, so the firmware starts from a state as
  close to reset as possible;
* otherwise: stay, with the red LED lit.

Checking the current 30 KB image takes about 20 ms at the 16 MHz reset clock.

### USB protocol

The bootloader enumerates as VID 0x1209, PID 0x5B02, usage page 0xFF00,
usage 0x02. 0x5B02 is a placeholder under pid.codes, like the firmware's
0x5B01, and needs registering before boards leave the lab. Its serial number
is the firmware's, derived from the STM32 unique ID.

Two reports, each a report ID and 63 bytes. Requests go out as report 0x10:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | command |
| 1 | 1 | sequence number, echoed in the response |
| 2 | 1 | WRITE: data length, a multiple of 4, at most 48 |
| 3 | 1 | reserved |
| 4 | 4 | argument |
| 8 | 48 | WRITE: data |

Every request gets exactly one response, report 0x11:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 1 | command answered |
| 1 | 1 | sequence number answered |
| 2 | 1 | status |
| 3 | 1 | detail: why an image was rejected |
| 4 | 4 | value |
| 8 | 55 | INFO: description of the bootloader |

| Command | Value | Argument | Does |
| --- | --- | --- | --- |
| `INFO` | 0x01 | | describes the bootloader and the image in flash |
| `ERASE` | 0x02 | image size | erases the sectors that size covers |
| `WRITE` | 0x03 | offset in the image | programs the data, then reads it back |
| `VERIFY` | 0x04 | | checks the image; value is the CRC computed |
| `BOOT` | 0x05 | | starts the image if it checks out |

| Status | Value | Meaning |
| --- | --- | --- |
| OK | 0x00 | |
| COMMAND | 0x01 | unknown command |
| RANGE | 0x02 | outside the image area, or unaligned |
| NOT_ERASED | 0x03 | WRITE where ERASE has not prepared flash |
| FLASH | 0x04 | the flash controller reported an error |
| READBACK | 0x05 | flash did not read back what was written |
| IMAGE | 0x06 | VERIFY or BOOT: the image is unusable; detail says why |

| Detail | Value | Meaning |
| --- | --- | --- |
| OK | 0x00 | |
| NO_HEADER | 0x01 | magic or header version wrong |
| SIZE | 0x02 | size missing or out of range |
| VECTORS | 0x03 | stack pointer or reset vector implausible |
| CRC | 0x04 | contents do not match the header |
| HW_REV | 0x05 | built for another board revision |

The INFO payload carries the bootloader version, protocol version, hardware
revision, why the bootloader is running (requested, or no usable image), the
result of checking the image in flash, the largest WRITE, the image area's
base and size, the version in the installed image's header, and the unique
ID. `firmware/include/boot_protocol.h` has the exact layout.

Some properties the tools rely on:

* **Flow control is USB's own.** The bootloader re-arms its OUT endpoint only
  after carrying a request out, so a host writing faster than flash programs
  is held off by NAKs rather than overrunning anything.
* **Every request may be repeated.** A host that misses a response sends the
  same request again with the same sequence number. WRITE succeeds without
  reprogramming a chunk that is already in flash, so a repeat is harmless.
* **Erase takes time.** About 1 to 2 s per 128 KB sector, during which the
  bootloader cannot answer; the tools allow 40 s for ERASE.
* **The header goes last.** The tools write the chunks holding the header
  after all the others. The CRC already makes a half written image
  unbootable; this means one never even carries a complete header.

### From the firmware

The firmware enters the bootloader on command `ENTER_BOOTLOADER` (0x07) with
arg0 = 0xB7, over USB only. The I2C port refuses it, because an update cannot
be completed from there. It also refuses when no bootloader is present, where
the reset would achieve nothing but dropping every output.

Info report bytes 25 to 27 carry the bootloader's version, read from its
descriptor at 0x08000200, or zero when there is none.

## Testing without a board

`usbsmarthubd selftest` and `python -m usbsmarthub selftest` both run complete
updates against a simulated bootloader that follows `bl_main.c` rule for rule.
That covers a clean update, a link that loses every seventh response, an
interrupted update that must not boot and is then finished, and an image for
the wrong board revision that must be refused before anything is erased.
Given `--image=firmware/build/usbSmartHub.bin`, both also flash the real build
into the simulator, which ties their CRC to the one `fw_seal.py` sealed it
with. `make selftest` runs the daemon's.
