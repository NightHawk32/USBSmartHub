"""Python client for the USB Smart Hub custom HID device.

    from usbsmarthub import SmartHub

    with SmartHub.open() as hub:
        hub.set_channel(0, True)
        print(hub.read_status())
"""

from .config import (
    MAX_DESCRIPTION_LENGTH,
    MAX_NAME_LENGTH,
    ConfigError,
    Settings,
    config_path,
    get_hub_name,
    get_port_description,
    get_port_name,
    set_hub_name,
    set_port_description,
    set_port_name,
)
from .hid_transport import HidDeviceInfo, HidError, backend_name
from .hub import DEFAULT_CYCLE_OFF_TIME, SmartHub, find_hub, find_hubs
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
    "ConfigError",
    "DEFAULT_CYCLE_OFF_TIME",
    "Flags",
    "HidDeviceInfo",
    "HidError",
    "InfoReport",
    "MAX_CHANNELS",
    "MAX_DESCRIPTION_LENGTH",
    "MAX_NAME_LENGTH",
    "PROTO_VERSION",
    "Settings",
    "SmartHub",
    "StatusReport",
    "backend_name",
    "config_path",
    "find_hub",
    "find_hubs",
    "get_hub_name",
    "get_port_description",
    "get_port_name",
    "set_hub_name",
    "set_port_description",
    "set_port_name",
]

__version__ = "1.0.0"
