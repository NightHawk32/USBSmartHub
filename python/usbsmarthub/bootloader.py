"""Firmware updates for the USB Smart Hub over its HID bootloader.

Mirrors firmware/include/boot_protocol.h and, on the PC side,
software/src/UsbSmartHub.Core/Bootloader. docs/firmware-update.md explains
the design.

    from usbsmarthub.bootloader import FirmwareImage, update

    image = FirmwareImage.load("firmware/build/usbSmartHub.bin")
    update(image, serial=None, progress=print)

The steps: check the image file before touching the board; ask the running
firmware to restart into the bootloader; follow the board by serial number
as it re-enumerates under the bootloader's product ID; erase, write, verify
and start the new image; then wait for the firmware to come back and check
its version. An update interrupted at any point leaves the board in the
bootloader, where running the update again finishes it.
"""

from __future__ import annotations

import queue
import struct
import threading
import time
import zlib
from dataclasses import dataclass
from typing import Callable, Optional

from . import protocol as proto
from .hid_transport import HidDeviceInfo, HidError, enumerate_devices, open_device

PROTOCOL_VERSION = 1

USB_PID = 0x5B02
HID_USAGE = 0x0002

REPORT_ID_REQUEST = 0x10
REPORT_ID_RESPONSE = 0x11

APP_BASE = 0x08008000
APP_MAX_SIZE = 0x100000 - 0x8000
HEADER_OFFSET = 0x200
HEADER_SIZE = 32
CRC_FIELD = 12
APP_MAGIC = 0x41485355          # "USHA"
HEADER_VERSION = 1
WRITE_MAX = 48

CMD_INFO, CMD_ERASE, CMD_WRITE, CMD_VERIFY, CMD_BOOT = 1, 2, 3, 4, 5

STATUS_TEXT = {
    0: "ok",
    1: "the bootloader did not recognise the command",
    2: "the address is outside the image area or unaligned",
    3: "flash was not erased there",
    4: "the flash controller reported an error",
    5: "flash did not read back what was written",
    6: "the image was rejected",
}

CHECK_TEXT = {
    0: "the image is valid",
    1: "there is no image header",
    2: "the image size is out of range",
    3: "the image's vector table is implausible",
    4: "the image contents do not match its CRC",
    5: "the image was built for another board revision",
}

ProgressFn = Callable[[str, int, int], None]


class UpdateError(Exception):
    """Anything that stops an update, phrased so the user can act on it."""


# --------------------------------------------------------------------------
# Image
# --------------------------------------------------------------------------

def image_crc(image: bytes, size: int) -> int:
    """CRC-32 over the image with its own CRC field taken as zero."""
    at = HEADER_OFFSET + CRC_FIELD
    crc = zlib.crc32(image[:at])
    crc = zlib.crc32(b"\0\0\0\0", crc)
    return zlib.crc32(image[at + 4:size], crc) & 0xFFFFFFFF


@dataclass(frozen=True)
class FirmwareImage:
    """A sealed application image, as the firmware build writes it."""

    data: bytes
    version: tuple
    hw_rev: int
    proto_version: int
    max_channels: int
    crc: int

    @property
    def size(self) -> int:
        return len(self.data)

    @property
    def version_text(self) -> str:
        return ".".join(map(str, self.version))

    def __str__(self) -> str:
        return (f"firmware {self.version_text} for hardware rev {self.hw_rev}, "
                f"{self.size} bytes, CRC 0x{self.crc:08X}")

    @classmethod
    def load(cls, path: str) -> "FirmwareImage":
        try:
            with open(path, "rb") as f:
                data = f.read()
        except OSError as exc:
            raise UpdateError(f"cannot read {path}: {exc}") from exc
        return cls.parse(data)

    @classmethod
    def parse(cls, data: bytes) -> "FirmwareImage":
        """Validate an image the way the bootloader will."""
        if len(data) < HEADER_OFFSET + HEADER_SIZE:
            raise UpdateError(f"{len(data)} bytes is too short to be a firmware image")

        (magic, version, header_size, size, crc,
         major, minor, patch, hw_rev, proto_ver, max_ch) = struct.unpack_from(
            "<IHHII6B", data, HEADER_OFFSET)

        if magic != APP_MAGIC:
            raise UpdateError("not a USB Smart Hub firmware image: no header at 0x200. "
                              "Use firmware/build/usbSmartHub.bin, not the .hex, .elf or bootloader")
        if version != HEADER_VERSION or header_size != HEADER_SIZE:
            raise UpdateError(f"unsupported image header version {version}")
        if size == 0:
            raise UpdateError("the image was never sealed (size and CRC are zero); build it with make")
        if size != len(data):
            raise UpdateError(f"the header says {size} bytes but the file has {len(data)}")
        if size > APP_MAX_SIZE:
            raise UpdateError(f"{size} bytes does not fit the {APP_MAX_SIZE} byte image area")

        stack, reset = struct.unpack_from("<II", data, 0)
        if not (0x20000000 < stack <= 0x20020000) or not (reset & 1) \
                or not APP_BASE <= (reset & ~1) < APP_BASE + size:
            raise UpdateError("the image's vector table does not point into SRAM and the "
                              "image area; was it linked for 0x08008000?")

        actual = image_crc(data, size)
        if actual != crc:
            raise UpdateError(f"the image is damaged: header says CRC 0x{crc:08X}, "
                              f"contents give 0x{actual:08X}")

        return cls(bytes(data), (major, minor, patch), hw_rev, proto_ver, max_ch, crc)


def seal(image: bytearray) -> None:
    """Fill in an image's size and CRC, as scripts/fw_seal.py does. For tests."""
    struct.pack_into("<II", image, HEADER_OFFSET + 8, len(image), 0)
    struct.pack_into("<I", image, HEADER_OFFSET + CRC_FIELD, image_crc(bytes(image), len(image)))


# --------------------------------------------------------------------------
# Protocol
# --------------------------------------------------------------------------

@dataclass(frozen=True)
class Response:
    command: int
    sequence: int
    status: int
    detail: int
    value: int
    data: bytes

    @classmethod
    def parse(cls, report: bytes) -> Optional["Response"]:
        if len(report) < 9 or report[0] != REPORT_ID_RESPONSE:
            return None
        command, sequence, status, detail, value = struct.unpack_from("<4BI", report, 1)
        return cls(command, sequence, status, detail, value, bytes(report[9:]))


@dataclass(frozen=True)
class BootloaderInfo:
    version: tuple
    protocol: int
    hw_rev: int
    reason: int
    image_check: int
    write_max: int
    app_base: int
    app_max_size: int
    installed: Optional[tuple]
    uid: bytes

    @classmethod
    def parse(cls, data: bytes) -> "BootloaderInfo":
        (bl_major, bl_minor, bl_patch, protocol, hw_rev, reason, check, write_max,
         app_base, app_max) = struct.unpack_from("<8BII", data, 0)
        installed = tuple(data[16:19])
        return cls((bl_major, bl_minor, bl_patch), protocol, hw_rev, reason, check, write_max,
                   app_base, app_max, None if installed == (0, 0, 0) else installed,
                   bytes(data[20:32]))


def build_request(command: int, sequence: int, argument: int, data: bytes = b"") -> bytes:
    if len(data) > WRITE_MAX:
        raise ValueError("WRITE payload too long")
    report = bytearray(proto.REPORT_TOTAL_SIZE)
    report[0] = REPORT_ID_REQUEST
    struct.pack_into("<BBBBI", report, 1, command, sequence & 0xFF, len(data), 0, argument)
    report[9:9 + len(data)] = data
    return bytes(report)


class _Reader:
    """Reads input reports on a thread so a caller can wait with a timeout.

    The Windows ctypes backend's read() blocks until a report arrives. The hub
    streams status reports, so that never mattered before, but the bootloader
    only ever answers, and a lost answer must not hang the update.
    """

    def __init__(self, device):
        self._device = device
        self._queue: "queue.Queue[bytes]" = queue.Queue()
        self._stop = False
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()

    def _run(self) -> None:
        while not self._stop:
            try:
                data = self._device.read(proto.REPORT_TOTAL_SIZE, 200)
            except Exception:
                return
            if data:
                self._queue.put(bytes(data))

    def get(self, timeout: float) -> Optional[bytes]:
        try:
            return self._queue.get(timeout=max(timeout, 0))
        except queue.Empty:
            return None

    def stop(self) -> None:
        self._stop = True


class BootloaderClient:
    """One request and one matching response at a time, resending on silence.

    Every request is safe to repeat: WRITE succeeds without reprogramming a
    chunk already in flash, and the rest simply do their work again.
    """

    ATTEMPTS = 4

    def __init__(self, link):
        """``link`` has send(report) and receive(timeout) -> bytes | None."""
        self._link = link
        self._sequence = 0

    def close(self) -> None:
        self._link.close()

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()

    def _transact(self, command: int, argument: int = 0, data: bytes = b"",
                  timeout: float = 2.0) -> Response:
        self._sequence = (self._sequence + 1) & 0xFF
        request = build_request(command, self._sequence, argument, data)

        for _attempt in range(self.ATTEMPTS):
            try:
                self._link.send(request)
            except Exception as exc:
                raise UpdateError(f"the bootloader went away: {exc}") from exc

            deadline = time.monotonic() + timeout
            while True:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = self._link.receive(remaining)
                if raw is None:
                    break
                response = Response.parse(raw)
                if response and response.command == command and response.sequence == self._sequence:
                    return response

        raise UpdateError(f"the bootloader did not answer command {command} "
                          f"after {self.ATTEMPTS} attempts")

    @staticmethod
    def _expect(response: Response, what: str) -> None:
        if response.status != 0:
            raise UpdateError(f"{what} failed: {STATUS_TEXT.get(response.status, response.status)}")

    def info(self) -> BootloaderInfo:
        response = self._transact(CMD_INFO)
        self._expect(response, "INFO")
        return BootloaderInfo.parse(response.data)

    def erase(self, size: int) -> None:
        # Erasing the whole 992 KB area takes up to about 16 s.
        self._expect(self._transact(CMD_ERASE, size, timeout=40.0), "ERASE")

    def write(self, offset: int, data: bytes) -> None:
        self._expect(self._transact(CMD_WRITE, offset, data), f"WRITE at 0x{offset:X}")

    def verify(self) -> tuple:
        response = self._transact(CMD_VERIFY, timeout=5.0)
        return response.detail, response.value

    def boot(self) -> None:
        response = self._transact(CMD_BOOT, timeout=5.0)
        if response.status != 0:
            raise UpdateError("the bootloader would not start the image: "
                              + CHECK_TEXT.get(response.detail, str(response.detail)))

    def flash(self, image: FirmwareImage, progress: Optional[ProgressFn] = None) -> None:
        """Erase, write, verify and start an image."""
        report = progress or (lambda stage, done, total: None)

        info = self.info()
        if info.protocol != PROTOCOL_VERSION:
            raise UpdateError(f"the bootloader speaks protocol {info.protocol}, "
                              f"this tool speaks {PROTOCOL_VERSION}")
        if image.hw_rev != info.hw_rev:
            raise UpdateError(f"the image is for hardware rev {image.hw_rev}, "
                              f"the board is rev {info.hw_rev}")
        if image.size > info.app_max_size:
            raise UpdateError(f"the image is {image.size} bytes, the board has room for "
                              f"{info.app_max_size}")

        chunk = max(4, min(info.write_max, WRITE_MAX)) & ~3

        report("erase", 0, image.size)
        self.erase(image.size)

        data = image.data
        if len(data) % 4:
            data = data + b"\xff" * (4 - len(data) % 4)

        # The chunks holding the header go last, so an interrupted update never
        # leaves a well formed header over a half written image.
        offsets = list(range(0, len(data), chunk))
        header = [o for o in offsets
                  if o < HEADER_OFFSET + HEADER_SIZE and o + chunk > HEADER_OFFSET]
        offsets = [o for o in offsets if o not in header] + header

        written = 0
        for offset in offsets:
            piece = data[offset:offset + chunk]
            self.write(offset, piece)
            written += len(piece)
            report("write", written, len(data))

        report("verify", 0, 1)
        check, crc = self.verify()
        if check != 0:
            raise UpdateError(f"verification failed: {CHECK_TEXT.get(check, check)} "
                              f"(board computed 0x{crc:08X}, image says 0x{image.crc:08X}). "
                              "The board stays in the bootloader; run the update again")

        report("boot", 0, 1)
        self.boot()


class HidLink:
    """A bootloader link over the board's HID interface."""

    def __init__(self, info: HidDeviceInfo):
        self._device = open_device(info)
        self._reader = _Reader(self._device)

    def send(self, report: bytes) -> None:
        self._device.write(report)

    def receive(self, timeout: float) -> Optional[bytes]:
        return self._reader.get(timeout)

    def close(self) -> None:
        self._reader.stop()
        self._device.close()


# --------------------------------------------------------------------------
# Finding boards and running an update
# --------------------------------------------------------------------------

@dataclass(frozen=True)
class Target:
    serial: str
    in_bootloader: bool
    info: HidDeviceInfo


def find_targets() -> list:
    """Every board attached, running firmware or sitting in the bootloader."""
    targets = [Target(i.serial_number or "unknown", False, i) for i in enumerate_devices(
        proto.USB_VID, proto.USB_PID, proto.HID_USAGE_PAGE, proto.HID_USAGE)]
    targets += [Target(i.serial_number or "unknown", True, i) for i in enumerate_devices(
        proto.USB_VID, USB_PID, proto.HID_USAGE_PAGE, HID_USAGE)]
    return targets


def resolve_target(serial: Optional[str]) -> Target:
    targets = find_targets()
    if not targets:
        raise UpdateError("no USB Smart Hub attached, in either firmware or bootloader mode")

    if not serial:
        if len(targets) > 1:
            raise UpdateError(f"{len(targets)} boards attached; pick one with --serial: "
                              + ", ".join(t.serial for t in targets))
        return targets[0]

    wanted = serial.upper()
    matches = [t for t in targets if t.serial.upper() == wanted] or \
              [t for t in targets if t.serial.upper().endswith(wanted)]
    if not matches:
        raise UpdateError(f"no board matches '{serial}'. Attached: "
                          + ", ".join(t.serial for t in targets))
    if len(matches) > 1:
        raise UpdateError(f"'{serial}' matches {len(matches)} boards, be more specific")
    return matches[0]


def _wait_for(serial: str, in_bootloader: bool, timeout: float = 15.0) -> Optional[Target]:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        time.sleep(0.25)
        try:
            for target in find_targets():
                if target.in_bootloader == in_bootloader and target.serial.upper() == serial.upper():
                    time.sleep(0.25)   # the node can appear a moment before it opens
                    return target
        except HidError:
            pass
    return None


def _read_info(info: HidDeviceInfo) -> Optional[proto.InfoReport]:
    try:
        dev = open_device(info)
        try:
            raw = dev.get_feature(proto.REPORT_ID_INFO, proto.REPORT_TOTAL_SIZE)
            return proto.InfoReport.parse(raw[1:])
        finally:
            dev.close()
    except Exception:
        return None


def update(image: FirmwareImage, serial: Optional[str] = None,
           progress: Optional[ProgressFn] = None, message: Callable[[str], None] = print) -> str:
    """Update one board. Returns the firmware version it reports afterwards."""
    target = resolve_target(serial)
    board = target.serial

    if not target.in_bootloader:
        running = _read_info(target.info)
        if running is not None:
            if running.bootloader is None:
                raise UpdateError(
                    f"board {board} runs firmware {running.firmware_version} with no bootloader, "
                    "so it cannot be updated over USB. Flash it once with 'make flash' or over "
                    "ROM DFU with the BOOT0 button; see docs/firmware-update.md")
            if running.hw_rev != image.hw_rev:
                raise UpdateError(f"the image is for hardware rev {image.hw_rev}, "
                                  f"board {board} is rev {running.hw_rev}")

        dev = open_device(target.info)
        try:
            dev.write(proto.build_command(proto.Command.ENTER_BOOTLOADER, proto.BOOTLOADER_MAGIC))
        finally:
            dev.close()

        message("Restarting into the bootloader; every output is off until the update finishes")
        target = _wait_for(board, in_bootloader=True)
        if target is None:
            raise UpdateError("the board did not come back as a bootloader")

    with BootloaderClient(HidLink(target.info)) as client:
        client.flash(image, progress)

    back = _wait_for(board, in_bootloader=False)
    if back is None:
        raise UpdateError("the new firmware was written and verified, but the board did not "
                          "come back; unplug it and plug it in again")

    info = _read_info(back.info)
    version = info.firmware_version if info else image.version_text
    if info and version != image.version_text:
        raise UpdateError(f"the board reports firmware {version}, not {image.version_text}")
    return version


# --------------------------------------------------------------------------
# Simulation, for the self test
# --------------------------------------------------------------------------

class SimulatedLink:
    """The bootloader's protocol against flash held in memory.

    Follows firmware/bootloader/src/bl_main.c: whole-sector erase, word
    aligned writes into erased flash unless repeating what is there, and the
    same image check. ``drop_every`` loses every n-th response.
    """

    def __init__(self, hw_rev: int = 1, drop_every: int = 0):
        self.hw_rev = hw_rev
        self.drop_every = drop_every
        self.flash = bytearray(b"\xff" * APP_MAX_SIZE)
        self.erased = 0
        self.requests = 0
        self.dropped = 0
        self.booted = False
        self._pending: list = []

    def close(self) -> None:
        pass

    def receive(self, timeout: float) -> Optional[bytes]:
        return self._pending.pop(0) if self._pending else None

    def send(self, report: bytes) -> None:
        command, sequence, length, _r, argument = struct.unpack_from("<4BI", report, 1)
        data = bytes(report[9:9 + min(length, WRITE_MAX)])
        self.requests += 1

        status, detail, value, payload = 0, 0, 0, b""
        if command == CMD_INFO:
            payload = struct.pack("<8BII", 1, 0, 0, PROTOCOL_VERSION, self.hw_rev, 1,
                                  self._check()[0], WRITE_MAX, APP_BASE, APP_MAX_SIZE)
            payload += b"\0" * 4 + bytes(12)
        elif command == CMD_ERASE:
            status = self._erase(argument)
            value = self.erased
        elif command == CMD_WRITE:
            status = self._write(argument, data)
            value = argument + length
        elif command in (CMD_VERIFY, CMD_BOOT):
            detail, value = self._check()
            status = 0 if detail == 0 else 6
            if command == CMD_BOOT and status == 0:
                self.booted = True
        else:
            status = 1

        response = bytearray(proto.REPORT_TOTAL_SIZE)
        response[0] = REPORT_ID_RESPONSE
        struct.pack_into("<4BI", response, 1, command, sequence, status, detail, value)
        response[9:9 + len(payload)] = payload

        if self.drop_every and self.requests % self.drop_every == 0:
            self.dropped += 1
            return
        self._pending.append(bytes(response))

    def _erase(self, size: int) -> int:
        if size == 0 or size > APP_MAX_SIZE:
            return 2
        last = APP_BASE + size - 1
        if last < 0x0800C000:
            end = 0x0800C000
        elif last < 0x08010000:
            end = 0x08010000
        elif last < 0x08020000:
            end = 0x08020000
        else:
            end = 0x08020000 + ((last - 0x08020000) // 0x20000 + 1) * 0x20000
        end -= APP_BASE
        self.flash[:end] = b"\xff" * end
        self.erased = end
        return 0

    def _write(self, offset: int, data: bytes) -> int:
        if not data or len(data) % 4 or offset % 4 or offset + len(data) > APP_MAX_SIZE:
            return 2
        if offset + len(data) > self.erased:
            return 3
        for i in range(0, len(data), 4):
            have = self.flash[offset + i:offset + i + 4]
            want = data[i:i + 4]
            if have == want:
                continue
            if have != b"\xff\xff\xff\xff":
                return 3
            self.flash[offset + i:offset + i + 4] = want
        return 0

    def _check(self) -> tuple:
        magic, version, header_size, size, crc = struct.unpack_from(
            "<IHHII", self.flash, HEADER_OFFSET)
        if magic != APP_MAGIC or version != HEADER_VERSION or header_size != HEADER_SIZE:
            return 1, 0
        if not HEADER_OFFSET + HEADER_SIZE <= size <= APP_MAX_SIZE:
            return 2, 0
        stack, reset = struct.unpack_from("<II", self.flash, 0)
        if not (0x20000000 < stack <= 0x20020000) or not (reset & 1) \
                or not APP_BASE <= (reset & ~1) < APP_BASE + size:
            return 3, 0
        actual = image_crc(bytes(self.flash[:size]), size)
        if actual != crc:
            return 4, actual
        if self.flash[HEADER_OFFSET + 19] != self.hw_rev:
            return 5, actual
        return 0, actual


def make_test_image(size: int, version: tuple = (2, 3, 4), hw_rev: int = 1) -> bytes:
    """A plausible sealed image with random contents, for tests."""
    import random
    rng = random.Random(7)
    image = bytearray(rng.getrandbits(8) for _ in range(size))
    struct.pack_into("<II", image, 0, 0x2001FFF0, APP_BASE + 0x401)
    header = struct.pack("<IHHII6B10s", APP_MAGIC, HEADER_VERSION, HEADER_SIZE, 0, 0,
                         version[0], version[1], version[2], hw_rev, proto.PROTO_VERSION,
                         proto.MAX_CHANNELS, bytes(10))
    image[HEADER_OFFSET:HEADER_OFFSET + HEADER_SIZE] = header
    seal(image)
    return bytes(image)
