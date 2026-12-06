"""High level access to a USB Smart Hub."""

from __future__ import annotations

from typing import Optional

from . import config as cfg
from . import protocol as proto
from .hid_transport import HidDeviceInfo, HidError, enumerate_devices, open_device


def find_hubs() -> list[HidDeviceInfo]:
    """Every USB Smart Hub currently attached."""
    return enumerate_devices(
        vendor_id=proto.USB_VID,
        product_id=proto.USB_PID,
        usage_page=proto.HID_USAGE_PAGE,
        usage=proto.HID_USAGE,
    )


def find_hub(serial: Optional[str] = None) -> HidDeviceInfo:
    """The first attached hub, or the one whose serial matches, without opening it.

    The serial may be given in full or as a unique suffix, which is what the
    tables in this tool print. Enumeration does not claim the device, so this
    works while another program has it open.
    """
    hubs = find_hubs()
    if not hubs:
        raise HidError("no USB Smart Hub found")

    if serial is None:
        return hubs[0]

    wanted = serial.upper()
    matches = [h for h in hubs
               if h.serial_number and h.serial_number.upper().endswith(wanted)]
    if not matches:
        known = ", ".join(h.serial_number or "?" for h in hubs)
        raise HidError(f"no hub matching serial '{serial}'. Found: {known}")
    if len(matches) > 1:
        raise HidError(f"serial '{serial}' matches {len(matches)} hubs, be more specific")

    return matches[0]


class SmartHub:
    """One connected hub.

    Commands are fire and forget, exactly as on the device: nothing is
    acknowledged, and the next status report is the confirmation.

    Use as a context manager so the handle is always released::

        with SmartHub.open() as hub:
            hub.set_channel(0, True)
            print(hub.read_status())
    """

    def __init__(self, info: HidDeviceInfo, config_path: Optional[str] = None):
        self.info = info
        #: Settings file for port names and descriptions; None means the
        #: shared default, see :func:`usbsmarthub.config.config_path`.
        self.config_path = config_path
        self._dev = open_device(info)
        self._cached_info: Optional[proto.InfoReport] = None

    # -- lifecycle ---------------------------------------------------------

    @classmethod
    def open(cls, serial: Optional[str] = None,
             config_path: Optional[str] = None) -> "SmartHub":
        """Open the first hub, or the one whose serial number matches.

        The serial may be given in full or as a unique suffix, which is what
        the tables in this tool print. ``config_path`` overrides where port
        names and descriptions are read from.
        """
        return cls(find_hub(serial), config_path)

    def close(self) -> None:
        self._dev.close()

    def __enter__(self) -> "SmartHub":
        return self

    def __exit__(self, *exc) -> None:
        self.close()

    # -- identity ----------------------------------------------------------

    @property
    def serial_number(self) -> str:
        return self.info.serial_number or "unknown"

    @property
    def product(self) -> str:
        return self.info.product or "USB Smart Hub"

    def read_info(self, refresh: bool = False) -> proto.InfoReport:
        """Read the feature report describing the board. Cached after the first call."""
        if self._cached_info is None or refresh:
            raw = self._dev.get_feature(proto.REPORT_ID_INFO, proto.REPORT_TOTAL_SIZE)
            self._cached_info = proto.InfoReport.parse(raw[1:])
        return self._cached_info

    # -- names and descriptions ---------------------------------------------
    #
    # These live in the settings file shared with the desktop app, not on the
    # board, so they follow the hub's serial number. Channels are 0 based, like
    # set_channel(); the CLI adds one, as it does everywhere.

    def settings(self) -> cfg.Settings:
        """A fresh snapshot of the shared settings file."""
        return cfg.Settings.load(self.config_path)

    def hub_name(self) -> Optional[str]:
        return self.settings().hub_name(self.serial_number)

    def port_name(self, channel: int) -> Optional[str]:
        """Short name of a channel, index 0 based, or None when unset."""
        return self.settings().port_name(self.serial_number, channel)

    def port_description(self, channel: int) -> Optional[str]:
        """What is plugged into a channel and what it needs, index 0 based."""
        return self.settings().port_description(self.serial_number, channel)

    def set_port_name(self, channel: int, text: Optional[str]) -> Optional[str]:
        """Store a channel name, index 0 based; blank or None removes it."""
        return cfg.set_port_name(self.serial_number, channel, text, self.config_path)

    def set_port_description(self, channel: int, text: Optional[str]) -> Optional[str]:
        """Store a channel description, index 0 based; blank or None removes it."""
        return cfg.set_port_description(self.serial_number, channel, text, self.config_path)

    # -- status ------------------------------------------------------------

    def read_status(self, timeout_ms: int = 1000) -> proto.StatusReport:
        """Wait for the next status report.

        The device pushes one every 20 ms, so this normally returns
        immediately. Reports with any other ID are skipped.
        """
        for _ in range(16):
            data = self._dev.read(proto.REPORT_TOTAL_SIZE, timeout_ms)
            if not data:
                raise HidError("timed out waiting for a status report")
            if data[0] != proto.REPORT_ID_STATUS:
                continue
            return proto.StatusReport.parse(data[1:])

        raise HidError("no status report seen")

    # -- control -----------------------------------------------------------

    def _send(self, command: proto.Command, arg0: int = 0, arg1: int = 0) -> None:
        self._dev.write(proto.build_command(command, arg0, arg1))

    def set_channel(self, channel: int, on: bool) -> None:
        """Switch one channel, index 0 based."""
        if not 0 <= channel < proto.MAX_CHANNELS:
            raise ValueError(f"channel out of range: {channel}")
        self._send(proto.Command.SET_CHANNEL, channel, 1 if on else 0)

    def set_mask(self, mask: int) -> None:
        """Set every channel at once; channels not in the mask go off."""
        self._send(proto.Command.SET_MASK, mask & 0xFF)

    def all_on(self) -> None:
        self.set_mask(0xFF)

    def all_off(self) -> None:
        self.set_mask(0x00)

    def clear_faults(self, mask: int = 0xFF) -> None:
        self._send(proto.Command.CLEAR_FAULTS, mask & 0xFF)

    def identify(self, seconds: int = 3) -> None:
        """Blink both board LEDs so this hub can be picked out of a rack."""
        self._send(proto.Command.IDENTIFY, seconds & 0xFF)

    def set_auto_off(self, enabled: bool) -> None:
        """When enabled, a faulting channel is also latched off."""
        self._send(proto.Command.SET_AUTO_OFF, 1 if enabled else 0)

    def reset(self) -> None:
        """Reset the board. The USB connection drops and re-enumerates."""
        self._send(proto.Command.RESET, proto.RESET_MAGIC)
