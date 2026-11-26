"""Wire protocol for the USB Smart Hub.

Mirrors firmware/include/hub_protocol.h. Keep the two in step and bump
``PROTO_VERSION`` together with HUB_PROTO_VERSION on any breaking change.

All multi-byte fields are little endian.
"""

from __future__ import annotations

import struct
from dataclasses import dataclass, field
from enum import IntEnum, IntFlag

PROTO_VERSION = 1

#: Largest number of channels the wire format can carry. A board may populate
#: fewer and reports what it found in :attr:`StatusReport.channel_count`.
MAX_CHANNELS = 8

USB_VID = 0x1209
USB_PID = 0x5B01

HID_USAGE_PAGE = 0xFF00
HID_USAGE = 0x0001

REPORT_ID_STATUS = 0x01
REPORT_ID_COMMAND = 0x02
REPORT_ID_INFO = 0x03

#: Report payload size, excluding the leading report ID byte.
REPORT_PAYLOAD_SIZE = 63

#: Report ID plus payload, which is what the OS exchanges.
REPORT_TOTAL_SIZE = REPORT_PAYLOAD_SIZE + 1

RESET_MAGIC = 0xA5

#: arg0 of :attr:`Command.ENTER_BOOTLOADER`.
BOOTLOADER_MAGIC = 0xB7

#: 7-bit address the hub answers to on its I2C slave port.
I2C_SLAVE_ADDRESS = 0x42


class Command(IntEnum):
    """Commands accepted on HID report 2 and on the I2C command register."""

    NOP = 0x00
    SET_CHANNEL = 0x01
    SET_MASK = 0x02
    CLEAR_FAULTS = 0x03
    IDENTIFY = 0x04
    RESET = 0x05
    SET_AUTO_OFF = 0x06
    #: arg0 must be BOOTLOADER_MAGIC. Every output goes off and the board
    #: restarts into its bootloader for a firmware update. USB only.
    ENTER_BOOTLOADER = 0x07


class Flags(IntFlag):
    """Bits of :attr:`StatusReport.flags`."""

    NONE = 0
    IDENTIFY = 1 << 0
    I2C_SLAVE_SEEN = 1 << 1
    AUTO_OFF = 1 << 2
    I2C_BUS_ERROR = 1 << 3
    CHANNELS_ASSUMED = 1 << 4


@dataclass(frozen=True)
class ChannelMeasurement:
    """One channel's measurements, 6 bytes on the wire."""

    bus_mv: int
    current_100ua: int
    power_mw: int

    @property
    def volts(self) -> float:
        return self.bus_mv / 1000.0

    @property
    def amps(self) -> float:
        # The device reports 100 uA units, so a count is a ten thousandth of
        # an amp. That is the INA230's configured current LSB, which is why
        # the raw register value passes through unscaled.
        return self.current_100ua / 10000.0

    @property
    def watts(self) -> float:
        return self.power_mw / 1000.0


@dataclass
class StatusReport:
    """HID report 1, pushed by the device roughly every 20 ms."""

    sequence: int
    enable_mask: int
    pg_mask: int
    fault_mask: int
    online_mask: int
    channel_count: int
    flags: Flags
    uptime_ms: int
    channels: list[ChannelMeasurement] = field(default_factory=list)

    def is_enabled(self, channel: int) -> bool:
        return bool(self.enable_mask & (1 << channel))

    def is_power_good(self, channel: int) -> bool:
        return bool(self.pg_mask & (1 << channel))

    def is_faulted(self, channel: int) -> bool:
        return bool(self.fault_mask & (1 << channel))

    def is_online(self, channel: int) -> bool:
        return bool(self.online_mask & (1 << channel))

    @property
    def total_watts(self) -> float:
        return sum(c.watts for c in self.channels[: self.channel_count])

    @classmethod
    def parse(cls, payload: bytes) -> "StatusReport":
        """Parse a payload that excludes the report ID."""
        if len(payload) < REPORT_PAYLOAD_SIZE:
            raise ValueError(
                f"status report too short: {len(payload)} < {REPORT_PAYLOAD_SIZE}"
            )

        (seq, enable, pg, fault, online, count, flags) = struct.unpack_from(
            "<7B", payload, 0
        )
        (uptime,) = struct.unpack_from("<I", payload, 8)

        channels = [
            ChannelMeasurement(*struct.unpack_from("<HhH", payload, 15 + i * 6))
            for i in range(MAX_CHANNELS)
        ]

        return cls(
            sequence=seq,
            enable_mask=enable,
            pg_mask=pg,
            fault_mask=fault,
            online_mask=online,
            channel_count=count,
            flags=Flags(flags),
            uptime_ms=uptime,
            channels=channels,
        )


@dataclass
class InfoReport:
    """HID feature report 3, describing the board."""

    proto_version: int
    fw_major: int
    fw_minor: int
    fw_patch: int
    channel_count: int
    hw_rev: int
    shunt_uohm_x10: int
    current_lsb_na: int
    uid: bytes
    max_channels: int
    #: Bootloader version as (major, minor, patch), or None when the board has
    #: none and cannot be updated over USB. Firmware before 1.1 leaves these
    #: bytes zero, so it reads as None.
    bootloader: "tuple[int, int, int] | None" = None

    @property
    def bootloader_version(self) -> str:
        return "none" if self.bootloader is None else ".".join(map(str, self.bootloader))

    @property
    def firmware_version(self) -> str:
        return f"{self.fw_major}.{self.fw_minor}.{self.fw_patch}"

    @property
    def shunt_milliohms(self) -> float:
        return self.shunt_uohm_x10 / 100.0

    @property
    def uid_hex(self) -> str:
        return self.uid.hex().upper()

    @classmethod
    def parse(cls, payload: bytes) -> "InfoReport":
        """Parse a payload that excludes the report ID."""
        if len(payload) < 25:
            raise ValueError(f"info report too short: {len(payload)} < 25")

        (proto, major, minor, patch, count, hw) = struct.unpack_from("<6B", payload, 0)
        (shunt,) = struct.unpack_from("<H", payload, 6)
        (lsb,) = struct.unpack_from("<I", payload, 8)
        uid = bytes(payload[12:24])
        max_channels = payload[24]
        bootloader = tuple(payload[25:28]) if len(payload) >= 28 else (0, 0, 0)

        return cls(
            proto_version=proto,
            fw_major=major,
            fw_minor=minor,
            fw_patch=patch,
            channel_count=count,
            hw_rev=hw,
            shunt_uohm_x10=shunt,
            current_lsb_na=lsb,
            uid=uid,
            max_channels=max_channels,
            bootloader=None if bootloader == (0, 0, 0) else bootloader,
        )


def build_command(command: Command, arg0: int = 0, arg1: int = 0) -> bytes:
    """Build an output report carrying one command."""
    report = bytearray(REPORT_TOTAL_SIZE)
    report[0] = REPORT_ID_COMMAND
    report[1] = int(command)
    report[2] = arg0 & 0xFF
    report[3] = arg1 & 0xFF
    return bytes(report)
