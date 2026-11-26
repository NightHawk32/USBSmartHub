#!/usr/bin/env python3
"""Seal a USB Smart Hub application image, or check one.

The application carries a 32 byte header at offset 0x200 (see
firmware/include/boot_protocol.h). Its size and CRC fields can only be known
once the image is linked, so the firmware build runs three steps straight
after the link:

    objcopy -O binary usbSmartHub.elf raw.bin
    fw_seal.py --header raw.bin header.bin
    objcopy --update-section .app_header=header.bin usbSmartHub.elf

and only then produces the .bin and .hex from the sealed ELF. Sealing the ELF
itself, rather than only the .bin, matters: the debugger and "make flash" load
the ELF and the .hex, and the bootloader refuses an unsealed image.

objcopy stays in the makefile rather than being run from here because under
MSYS make hands out /c/... style paths that a native Windows Python cannot
open.

    fw_seal.py --check usbSmartHub.bin

validates an image the same way the bootloader and the host update tools do,
and prints what it describes.

The CRC is the standard CRC-32 (zlib.crc32) over the first image_size bytes,
with the four bytes of the CRC field itself taken as zero.
"""

from __future__ import annotations

import argparse
import os
import shutil
import struct
import sys
import zlib

HEADER_OFFSET = 0x200
HEADER_SIZE = 32
CRC_FIELD = 12
APP_MAGIC = 0x41485355            # "USHA"
HEADER_VERSION = 1
APP_MAX_SIZE = 0x100000 - 0x8000  # 992 KB behind the 32 KB bootloader
APP_BASE = 0x08008000
RAM_START = 0x20000000
RAM_END = 0x20020000

# magic, header_version, header_size, image_size, image_crc32,
# fw_major, fw_minor, fw_patch, hw_rev, proto_version, max_channels, reserved[10]
HEADER = struct.Struct("<IHHII6B10s")
assert HEADER.size == HEADER_SIZE


def image_crc(image: bytes, size: int) -> int:
    """CRC-32 over the image with the CRC field zeroed."""
    at = HEADER_OFFSET + CRC_FIELD
    crc = zlib.crc32(image[:at])
    crc = zlib.crc32(b"\0\0\0\0", crc)
    crc = zlib.crc32(image[at + 4:size], crc)
    return crc & 0xFFFFFFFF


def describe(image: bytes) -> dict:
    """Parse and validate an image. Raises ValueError naming what is wrong."""
    if len(image) < HEADER_OFFSET + HEADER_SIZE:
        raise ValueError(f"{len(image)} bytes is too short to hold an image header")

    (magic, version, header_size, size, crc,
     major, minor, patch, hw_rev, proto, max_channels, _reserved) = HEADER.unpack_from(
        image, HEADER_OFFSET)

    if magic != APP_MAGIC:
        raise ValueError("no USB Smart Hub image header at offset 0x200; "
                         "is this the application .bin?")
    if version != HEADER_VERSION or header_size != HEADER_SIZE:
        raise ValueError(f"unsupported image header version {version}")
    if size == 0:
        raise ValueError("the image was never sealed (size and CRC are zero)")
    if size != len(image):
        raise ValueError(f"header says {size} bytes, the file has {len(image)}")
    if size > APP_MAX_SIZE:
        raise ValueError(f"{size} bytes does not fit the {APP_MAX_SIZE} byte image area")

    stack, reset = struct.unpack_from("<II", image, 0)
    if not RAM_START < stack <= RAM_END:
        raise ValueError(f"initial stack pointer 0x{stack:08X} is not in SRAM")
    if not (reset & 1) or not APP_BASE <= (reset & ~1) < APP_BASE + size:
        raise ValueError(f"reset vector 0x{reset:08X} is not inside the image")

    actual = image_crc(image, size)
    if actual != crc:
        raise ValueError(f"CRC mismatch: header says 0x{crc:08X}, contents give 0x{actual:08X}")

    return {
        "version": f"{major}.{minor}.{patch}",
        "hw_rev": hw_rev,
        "proto": proto,
        "max_channels": max_channels,
        "size": size,
        "crc": crc,
    }


def make_header(raw: bytes) -> bytes:
    """The sealed header for an image extracted from a freshly linked ELF."""
    if len(raw) < HEADER_OFFSET + HEADER_SIZE:
        raise SystemExit("fw_seal: image too short to carry a header")

    fields = list(HEADER.unpack_from(raw, HEADER_OFFSET))
    if fields[0] != APP_MAGIC:
        raise SystemExit("fw_seal: no image header at offset 0x200; "
                         "is app_header.c linked and the .app_header section kept?")

    size = len(raw)
    if size > APP_MAX_SIZE:
        raise SystemExit(f"fw_seal: image is {size} bytes, the limit is {APP_MAX_SIZE}")

    image = bytearray(raw)
    fields[3] = size   # image_size
    fields[4] = 0      # image_crc32, zero while the CRC is taken
    HEADER.pack_into(image, HEADER_OFFSET, *fields)
    fields[4] = image_crc(bytes(image), size)
    return HEADER.pack(*fields)


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Seal or check a USB Smart Hub application image.")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--header", nargs=2, metavar=("RAW_BIN", "HEADER_OUT"),
                      help="compute the sealed header for a freshly linked image")
    mode.add_argument("--check", metavar="BIN", help="validate an image and describe it")
    parser.add_argument("--release-dir",
                        help="with --check: also copy the image here, named after its version")
    args = parser.parse_args()

    if args.header:
        raw_path, out_path = args.header
        with open(raw_path, "rb") as f:
            header = make_header(f.read())
        with open(out_path, "wb") as f:
            f.write(header)
        return 0

    with open(args.check, "rb") as f:
        image = f.read()
    try:
        info = describe(image)
    except ValueError as exc:
        print(f"{args.check}: {exc}", file=sys.stderr)
        return 1

    print(f"  SEAL     {os.path.basename(args.check)}  v{info['version']}  "
          f"hw rev {info['hw_rev']}  proto {info['proto']}  {info['size']} bytes  "
          f"crc 0x{info['crc']:08X}")

    if args.release_dir:
        name = f"usbSmartHub-v{info['version']}-hw{info['hw_rev']}.bin"
        shutil.copyfile(args.check, os.path.join(args.release_dir, name))
    return 0


if __name__ == "__main__":
    sys.exit(main())
