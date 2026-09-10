"""Python client for the USB Smart Hub custom HID device.

    from usbsmarthub import SmartHub

    with SmartHub.open() as hub:
        hub.set_channel(0, True)
        print(hub.read_status())
"""

from .hid_transport import HidDeviceInfo, HidError, backend_name
from .hub import SmartHub, find_hubs
from .protocol import (
    MAX_CHANNELS,
    PROTO_VERSION,
    ChannelMeasurement,
    Command,
    Flags,
    InfoReport,
    StatusReport,
)

__all__ = [
    "ChannelMeasurement",
    "Command",
    "Flags",
    "HidDeviceInfo",
    "HidError",
    "InfoReport",
    "MAX_CHANNELS",
    "PROTO_VERSION",
    "SmartHub",
    "StatusReport",
    "backend_name",
    "find_hubs",
]

__version__ = "1.0.0"
