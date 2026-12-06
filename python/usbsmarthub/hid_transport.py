"""HID transport for the USB Smart Hub.

Three backends, picked automatically:

* ``hidapi`` if it is installed (``pip install hidapi``), which works on
  Windows, Linux and macOS.
* Otherwise, on Windows, a small ctypes layer over ``hid.dll`` and
  ``setupapi.dll``, so the tool runs with nothing installed at all.
* Otherwise, on Linux, the kernel's ``hidraw`` nodes, found through sysfs and
  driven with plain ``os.read``/``os.write`` and one ioctl. Again nothing to
  install, which matters on a headless test box.

All present the same :class:`HidDeviceInfo` / device object pair, so nothing
above this module needs to know which one is in use.
"""

from __future__ import annotations

import glob
import os
import sys
from dataclasses import dataclass
from typing import Iterator, Optional


@dataclass(frozen=True)
class HidDeviceInfo:
    """What enumeration found out about a HID interface, before opening it."""

    path: str
    vendor_id: int
    product_id: int
    usage_page: int
    usage: int
    serial_number: Optional[str]
    product: Optional[str]
    manufacturer: Optional[str]


class HidError(Exception):
    """Raised when a device cannot be opened or a transfer fails."""


# --------------------------------------------------------------------------
# hidapi backend
# --------------------------------------------------------------------------

def _hidapi_available() -> bool:
    try:
        import hid  # noqa: F401
    except Exception:
        return False
    return True


class _HidApiDevice:
    def __init__(self, info: HidDeviceInfo):
        import hid

        self.info = info
        self._dev = hid.device()
        try:
            self._dev.open_path(info.path.encode() if isinstance(info.path, str) else info.path)
        except Exception as exc:  # pragma: no cover - needs hardware
            raise HidError(f"could not open {info.path}: {exc}") from exc

    def read(self, length: int, timeout_ms: int = 1000) -> bytes:
        data = self._dev.read(length, timeout_ms)
        return bytes(data)

    def write(self, report: bytes) -> None:
        self._dev.write(report)

    def get_feature(self, report_id: int, length: int) -> bytes:
        return bytes(self._dev.get_feature_report(report_id, length))

    def close(self) -> None:
        try:
            self._dev.close()
        except Exception:
            pass

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()


def _hidapi_enumerate(vid: Optional[int], pid: Optional[int],
                      usage_page: Optional[int], usage: Optional[int]
                      ) -> Iterator[HidDeviceInfo]:
    import hid

    for entry in hid.enumerate(vid or 0, pid or 0):
        info = HidDeviceInfo(
            path=entry["path"].decode() if isinstance(entry["path"], bytes) else entry["path"],
            vendor_id=entry["vendor_id"],
            product_id=entry["product_id"],
            usage_page=entry.get("usage_page", 0),
            usage=entry.get("usage", 0),
            serial_number=entry.get("serial_number") or None,
            product=entry.get("product_string") or None,
            manufacturer=entry.get("manufacturer_string") or None,
        )
        if usage_page is not None and info.usage_page not in (0, usage_page):
            continue
        if usage is not None and info.usage not in (0, usage):
            continue
        yield info


# --------------------------------------------------------------------------
# Windows ctypes backend
# --------------------------------------------------------------------------

if sys.platform == "win32":
    import ctypes
    from ctypes import wintypes

    _hid = ctypes.WinDLL("hid")
    _setupapi = ctypes.WinDLL("setupapi")
    _kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)

    INVALID_HANDLE_VALUE = wintypes.HANDLE(-1).value
    GENERIC_READ = 0x80000000
    GENERIC_WRITE = 0x40000000
    FILE_SHARE_READ = 0x00000001
    FILE_SHARE_WRITE = 0x00000002
    OPEN_EXISTING = 3
    DIGCF_PRESENT = 0x00000002
    DIGCF_DEVICEINTERFACE = 0x00000010
    HIDP_STATUS_SUCCESS = 0x00110000

    class _GUID(ctypes.Structure):
        _fields_ = [
            ("Data1", ctypes.c_ulong),
            ("Data2", ctypes.c_ushort),
            ("Data3", ctypes.c_ushort),
            ("Data4", ctypes.c_ubyte * 8),
        ]

    class _SP_DEVICE_INTERFACE_DATA(ctypes.Structure):
        _fields_ = [
            ("cbSize", wintypes.DWORD),
            ("InterfaceClassGuid", _GUID),
            ("Flags", wintypes.DWORD),
            ("Reserved", ctypes.POINTER(ctypes.c_ulong)),
        ]

    class _HIDD_ATTRIBUTES(ctypes.Structure):
        _fields_ = [
            ("Size", ctypes.c_ulong),
            ("VendorID", ctypes.c_ushort),
            ("ProductID", ctypes.c_ushort),
            ("VersionNumber", ctypes.c_ushort),
        ]

    class _HIDP_CAPS(ctypes.Structure):
        _fields_ = [
            ("Usage", ctypes.c_ushort),
            ("UsagePage", ctypes.c_ushort),
            ("InputReportByteLength", ctypes.c_ushort),
            ("OutputReportByteLength", ctypes.c_ushort),
            ("FeatureReportByteLength", ctypes.c_ushort),
            ("Reserved", ctypes.c_ushort * 17),
            ("NumberLinkCollectionNodes", ctypes.c_ushort),
            ("NumberInputButtonCaps", ctypes.c_ushort),
            ("NumberInputValueCaps", ctypes.c_ushort),
            ("NumberInputDataIndices", ctypes.c_ushort),
            ("NumberOutputButtonCaps", ctypes.c_ushort),
            ("NumberOutputValueCaps", ctypes.c_ushort),
            ("NumberOutputDataIndices", ctypes.c_ushort),
            ("NumberFeatureButtonCaps", ctypes.c_ushort),
            ("NumberFeatureValueCaps", ctypes.c_ushort),
            ("NumberFeatureDataIndices", ctypes.c_ushort),
        ]

    _hid.HidD_GetHidGuid.argtypes = [ctypes.POINTER(_GUID)]
    _hid.HidD_GetHidGuid.restype = None
    _hid.HidD_GetAttributes.argtypes = [wintypes.HANDLE, ctypes.POINTER(_HIDD_ATTRIBUTES)]
    _hid.HidD_GetAttributes.restype = wintypes.BOOLEAN
    _hid.HidD_GetPreparsedData.argtypes = [wintypes.HANDLE, ctypes.POINTER(ctypes.c_void_p)]
    _hid.HidD_GetPreparsedData.restype = wintypes.BOOLEAN
    _hid.HidD_FreePreparsedData.argtypes = [ctypes.c_void_p]
    _hid.HidD_FreePreparsedData.restype = wintypes.BOOLEAN
    _hid.HidP_GetCaps.argtypes = [ctypes.c_void_p, ctypes.POINTER(_HIDP_CAPS)]
    _hid.HidP_GetCaps.restype = ctypes.c_long
    for _name in ("HidD_GetProductString", "HidD_GetManufacturerString",
                  "HidD_GetSerialNumberString"):
        _fn = getattr(_hid, _name)
        _fn.argtypes = [wintypes.HANDLE, ctypes.c_void_p, ctypes.c_ulong]
        _fn.restype = wintypes.BOOLEAN
    _hid.HidD_GetFeature.argtypes = [wintypes.HANDLE, ctypes.c_void_p, ctypes.c_ulong]
    _hid.HidD_GetFeature.restype = wintypes.BOOLEAN
    _hid.HidD_SetNumInputBuffers.argtypes = [wintypes.HANDLE, ctypes.c_ulong]
    _hid.HidD_SetNumInputBuffers.restype = wintypes.BOOLEAN

    _setupapi.SetupDiGetClassDevsW.argtypes = [
        ctypes.POINTER(_GUID), ctypes.c_void_p, wintypes.HWND, wintypes.DWORD]
    _setupapi.SetupDiGetClassDevsW.restype = wintypes.HANDLE
    _setupapi.SetupDiEnumDeviceInterfaces.argtypes = [
        wintypes.HANDLE, ctypes.c_void_p, ctypes.POINTER(_GUID), wintypes.DWORD,
        ctypes.POINTER(_SP_DEVICE_INTERFACE_DATA)]
    _setupapi.SetupDiEnumDeviceInterfaces.restype = wintypes.BOOL
    _setupapi.SetupDiGetDeviceInterfaceDetailW.argtypes = [
        wintypes.HANDLE, ctypes.POINTER(_SP_DEVICE_INTERFACE_DATA), ctypes.c_void_p,
        wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
    _setupapi.SetupDiGetDeviceInterfaceDetailW.restype = wintypes.BOOL
    _setupapi.SetupDiDestroyDeviceInfoList.argtypes = [wintypes.HANDLE]
    _setupapi.SetupDiDestroyDeviceInfoList.restype = wintypes.BOOL

    _kernel32.CreateFileW.argtypes = [
        wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p,
        wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
    _kernel32.CreateFileW.restype = wintypes.HANDLE
    _kernel32.ReadFile.argtypes = [
        wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD,
        ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
    _kernel32.ReadFile.restype = wintypes.BOOL
    _kernel32.WriteFile.argtypes = [
        wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD,
        ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
    _kernel32.WriteFile.restype = wintypes.BOOL
    _kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    _kernel32.CloseHandle.restype = wintypes.BOOL

    def _read_hid_string(handle, getter) -> Optional[str]:
        buf = ctypes.create_string_buffer(254)
        if not getter(handle, buf, len(buf)):
            return None
        text = buf.raw.decode("utf-16-le", errors="ignore").split("\0", 1)[0]
        return text or None

    def _win_query(path: str) -> Optional[tuple]:
        """Open a device with no access rights, just to read its identity."""
        handle = _kernel32.CreateFileW(
            path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, None, OPEN_EXISTING, 0, None)
        if handle == INVALID_HANDLE_VALUE:
            return None
        try:
            attrs = _HIDD_ATTRIBUTES()
            attrs.Size = ctypes.sizeof(_HIDD_ATTRIBUTES)
            if not _hid.HidD_GetAttributes(handle, ctypes.byref(attrs)):
                return None

            preparsed = ctypes.c_void_p()
            if not _hid.HidD_GetPreparsedData(handle, ctypes.byref(preparsed)):
                return None
            try:
                caps = _HIDP_CAPS()
                if _hid.HidP_GetCaps(preparsed, ctypes.byref(caps)) != HIDP_STATUS_SUCCESS:
                    return None
                usage_page, usage = caps.UsagePage, caps.Usage
                lengths = (caps.InputReportByteLength,
                           caps.OutputReportByteLength,
                           caps.FeatureReportByteLength)
            finally:
                _hid.HidD_FreePreparsedData(preparsed)

            info = HidDeviceInfo(
                path=path,
                vendor_id=attrs.VendorID,
                product_id=attrs.ProductID,
                usage_page=usage_page,
                usage=usage,
                serial_number=_read_hid_string(handle, _hid.HidD_GetSerialNumberString),
                product=_read_hid_string(handle, _hid.HidD_GetProductString),
                manufacturer=_read_hid_string(handle, _hid.HidD_GetManufacturerString),
            )
            return info, lengths
        finally:
            _kernel32.CloseHandle(handle)

    def _win_enumerate(vid, pid, usage_page, usage) -> Iterator[HidDeviceInfo]:
        guid = _GUID()
        _hid.HidD_GetHidGuid(ctypes.byref(guid))

        dev_info = _setupapi.SetupDiGetClassDevsW(
            ctypes.byref(guid), None, None, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE)
        if dev_info == INVALID_HANDLE_VALUE:
            return

        try:
            iface = _SP_DEVICE_INTERFACE_DATA()
            iface.cbSize = ctypes.sizeof(_SP_DEVICE_INTERFACE_DATA)
            index = 0
            while _setupapi.SetupDiEnumDeviceInterfaces(
                    dev_info, None, ctypes.byref(guid), index, ctypes.byref(iface)):
                index += 1

                required = wintypes.DWORD(0)
                _setupapi.SetupDiGetDeviceInterfaceDetailW(
                    dev_info, ctypes.byref(iface), None, 0, ctypes.byref(required), None)
                if required.value == 0:
                    continue

                buf = ctypes.create_string_buffer(required.value)
                # cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W: a DWORD plus one
                # WCHAR, padded to the platform's pointer alignment.
                ctypes.memmove(buf, ctypes.byref(
                    wintypes.DWORD(8 if ctypes.sizeof(ctypes.c_void_p) == 8 else 6)), 4)
                if not _setupapi.SetupDiGetDeviceInterfaceDetailW(
                        dev_info, ctypes.byref(iface), buf, required.value,
                        ctypes.byref(required), None):
                    continue

                path = ctypes.wstring_at(ctypes.addressof(buf) + 4)
                queried = _win_query(path)
                if queried is None:
                    continue
                info, _lengths = queried

                if vid is not None and info.vendor_id != vid:
                    continue
                if pid is not None and info.product_id != pid:
                    continue
                if usage_page is not None and info.usage_page != usage_page:
                    continue
                if usage is not None and info.usage != usage:
                    continue

                yield info
        finally:
            _setupapi.SetupDiDestroyDeviceInfoList(dev_info)

    class _WinHidDevice:
        def __init__(self, info: HidDeviceInfo):
            queried = _win_query(info.path)
            if queried is None:
                raise HidError(f"could not query {info.path}")
            _info, lengths = queried
            self.info = info
            (self._in_len, self._out_len, self._feat_len) = lengths

            self._handle = _kernel32.CreateFileW(
                info.path, GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE, None, OPEN_EXISTING, 0, None)
            if self._handle == INVALID_HANDLE_VALUE:
                raise HidError(
                    f"could not open {info.path}: "
                    f"error {ctypes.get_last_error()}")

            # Deepen the driver's ring buffer: the hub pushes a report every
            # 20 ms and a slow consumer should not cost us one.
            _hid.HidD_SetNumInputBuffers(self._handle, 64)

        def read(self, length: int, timeout_ms: int = 1000) -> bytes:
            # Synchronous handle, so ReadFile blocks until a report arrives.
            # The device sends continuously, so this returns within ~20 ms.
            del timeout_ms
            size = max(length, self._in_len)
            buf = ctypes.create_string_buffer(size)
            got = wintypes.DWORD(0)
            if not _kernel32.ReadFile(self._handle, buf, size, ctypes.byref(got), None):
                raise HidError(f"read failed: error {ctypes.get_last_error()}")
            return buf.raw[: got.value]

        def write(self, report: bytes) -> None:
            payload = bytearray(report)
            if len(payload) < self._out_len:
                payload.extend(b"\0" * (self._out_len - len(payload)))
            elif len(payload) > self._out_len:
                del payload[self._out_len:]

            buf = ctypes.create_string_buffer(bytes(payload), len(payload))
            written = wintypes.DWORD(0)
            if not _kernel32.WriteFile(
                    self._handle, buf, len(payload), ctypes.byref(written), None):
                raise HidError(f"write failed: error {ctypes.get_last_error()}")

        def get_feature(self, report_id: int, length: int) -> bytes:
            size = max(length, self._feat_len)
            if size == 0:
                raise HidError("device declares no feature reports")
            buf = ctypes.create_string_buffer(size)
            buf[0] = bytes([report_id])
            if not _hid.HidD_GetFeature(self._handle, buf, size):
                raise HidError(
                    f"feature report {report_id} failed: "
                    f"error {ctypes.get_last_error()}")
            return buf.raw[:size]

        def close(self) -> None:
            if self._handle not in (None, INVALID_HANDLE_VALUE):
                _kernel32.CloseHandle(self._handle)
                self._handle = INVALID_HANDLE_VALUE

        def __enter__(self):
            return self

        def __exit__(self, *exc):
            self.close()


# --------------------------------------------------------------------------
# Linux hidraw backend
#
# Enumeration only reads sysfs, so it is plain Python that runs anywhere; the
# selftest feeds it a fake sysfs tree. Only opening a node needs Linux.
# --------------------------------------------------------------------------

#: Where the kernel lists hidraw nodes, and where their device files live.
HIDRAW_SYSFS = "/sys/class/hidraw"
HIDRAW_DEV = "/dev"


def parse_report_descriptor_usage(desc: bytes) -> tuple[int, int]:
    """Usage page and usage of the first top-level collection, or (0, 0).

    That pair is what hidapi and Windows report for an interface, and it is
    what tells the hub's vendor interface (page 0xFF00, bytes ``06 00 FF``)
    apart from any other HID interface on the same device.
    """
    usage_page = 0
    usage = 0
    i = 0
    while i < len(desc):
        prefix = desc[i]
        if prefix == 0xFE:                         # long item: skip it whole
            if i + 1 >= len(desc):
                break
            i += 3 + desc[i + 1]
            continue

        size = (0, 1, 2, 4)[prefix & 0x03]
        data = desc[i + 1:i + 1 + size]
        if len(data) < size:
            break
        value = int.from_bytes(data, "little")
        tag = prefix & 0xFC

        if tag == 0x04:                            # global: Usage Page
            usage_page = value
        elif tag == 0x08:                          # local: Usage
            if size == 4:                          # extended usage carries its page
                usage_page, usage = value >> 16, value & 0xFFFF
            else:
                usage = value
        elif tag == 0xA0:                          # main: Collection
            return usage_page, usage

        i += 1 + size
    return usage_page, usage


def _read_text(path: str) -> Optional[str]:
    try:
        with open(path, "r", encoding="utf-8", errors="replace") as fh:
            return fh.read().strip()
    except OSError:
        return None


def _usb_strings(hid_device_dir: str) -> tuple[Optional[str], Optional[str]]:
    """Product and manufacturer from the USB device above a HID device.

    sysfs nests hidrawN/device (the HID device) under the USB interface,
    which sits under the USB device that carries the string descriptors.
    HID_NAME in uevent glues the two together, so prefer these when found.
    """
    current = os.path.realpath(hid_device_dir)
    for _ in range(3):
        current = os.path.dirname(current)
        if os.path.isfile(os.path.join(current, "idVendor")):
            return (_read_text(os.path.join(current, "product")) or None,
                    _read_text(os.path.join(current, "manufacturer")) or None)
    return None, None


def _hidraw_enumerate(vid: Optional[int], pid: Optional[int],
                      usage_page: Optional[int], usage: Optional[int],
                      sysfs: str = HIDRAW_SYSFS, dev: str = HIDRAW_DEV
                      ) -> Iterator[HidDeviceInfo]:
    for node in sorted(glob.glob(os.path.join(sysfs, "hidraw*"))):
        device_dir = os.path.join(node, "device")
        uevent = _read_text(os.path.join(device_dir, "uevent"))
        if uevent is None:
            continue
        fields = dict(line.split("=", 1) for line in uevent.splitlines() if "=" in line)

        # HID_ID=0003:00001209:00005B01, bus:vendor:product in hex.
        parts = fields.get("HID_ID", "").split(":")
        if len(parts) != 3:
            continue
        try:
            node_vid, node_pid = int(parts[1], 16), int(parts[2], 16)
        except ValueError:
            continue
        if vid is not None and node_vid != vid:
            continue
        if pid is not None and node_pid != pid:
            continue

        try:
            with open(os.path.join(device_dir, "report_descriptor"), "rb") as fh:
                page, use = parse_report_descriptor_usage(fh.read())
        except OSError:
            page, use = 0, 0
        # Strict on purpose: an interface whose descriptor cannot be read is
        # not one we can claim is the vendor interface.
        if usage_page is not None and page != usage_page:
            continue
        if usage is not None and use != usage:
            continue

        product, manufacturer = _usb_strings(device_dir)
        yield HidDeviceInfo(
            path=os.path.join(dev, os.path.basename(node)).replace("\\", "/"),
            vendor_id=node_vid,
            product_id=node_pid,
            usage_page=page,
            usage=use,
            serial_number=fields.get("HID_UNIQ", "").strip() or None,
            product=product or fields.get("HID_NAME", "").strip() or None,
            manufacturer=manufacturer,
        )


def _ioc(direction: int, type_char: str, nr: int, size: int) -> int:
    """Linux _IOC() for the asm-generic layout (x86, ARM, RISC-V).

    MIPS, PowerPC and SPARC encode ioctl numbers differently; hidapi is the
    answer there.
    """
    return (direction << 30) | (size << 16) | (ord(type_char) << 8) | nr


_IOC_WRITE = 1
_IOC_READ = 2


def hidiocgfeature(length: int) -> int:
    """HIDIOCGFEATURE(len) from linux/hidraw.h."""
    return _ioc(_IOC_READ | _IOC_WRITE, "H", 0x07, length)


class _HidrawDevice:
    def __init__(self, info: HidDeviceInfo):
        self.info = info
        try:
            self._fd: Optional[int] = os.open(info.path, os.O_RDWR | getattr(os, "O_CLOEXEC", 0))
        except OSError as exc:
            hint = ""
            if exc.errno in (1, 13):               # EPERM, EACCES
                hint = (" (permission denied: install the udev rule from the "
                        "README, or run as root)")
            raise HidError(f"could not open {info.path}: {exc.strerror}{hint}") from exc

    def _require_open(self) -> int:
        if self._fd is None:
            raise HidError("device is closed")
        return self._fd

    def read(self, length: int, timeout_ms: int = 1000) -> bytes:
        """One input report, report ID first, or b"" on timeout."""
        import select

        fd = self._require_open()
        poller = select.poll()
        poller.register(fd, select.POLLIN)
        try:
            ready = poller.poll(None if timeout_ms < 0 else timeout_ms)
            if not ready:
                return b""
            return os.read(fd, length)
        except OSError as exc:
            raise HidError(f"read failed: {exc.strerror}") from exc

    def write(self, report: bytes) -> None:
        """hidraw wants the report ID as the first byte, as the report carries."""
        fd = self._require_open()
        try:
            written = os.write(fd, bytes(report))
        except OSError as exc:
            raise HidError(f"write failed: {exc.strerror}") from exc
        if written != len(report):
            raise HidError(f"short write: {written} of {len(report)} bytes")

    def get_feature(self, report_id: int, length: int) -> bytes:
        """Report ID first, like the other backends; the ioctl fills the rest."""
        import fcntl

        fd = self._require_open()
        buf = bytearray(length)
        buf[0] = report_id
        try:
            got = fcntl.ioctl(fd, hidiocgfeature(length), buf, True)
        except OSError as exc:
            raise HidError(f"feature report {report_id} failed: {exc.strerror}") from exc
        return bytes(buf[:got]) if 0 < got <= length else bytes(buf)

    def close(self) -> None:
        if self._fd is not None:
            try:
                os.close(self._fd)
            finally:
                self._fd = None

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()


# --------------------------------------------------------------------------
# Public API
# --------------------------------------------------------------------------

def backend_name() -> str:
    """Which backend will be used, for diagnostics."""
    if _hidapi_available():
        return "hidapi"
    if sys.platform == "win32":
        return "windows-ctypes"
    if sys.platform.startswith("linux"):
        return "linux-hidraw"
    return "none"


def enumerate_devices(vendor_id: Optional[int] = None,
                      product_id: Optional[int] = None,
                      usage_page: Optional[int] = None,
                      usage: Optional[int] = None) -> list[HidDeviceInfo]:
    """List present HID interfaces matching the given filters."""
    if _hidapi_available():
        return list(_hidapi_enumerate(vendor_id, product_id, usage_page, usage))

    if sys.platform == "win32":
        return list(_win_enumerate(vendor_id, product_id, usage_page, usage))

    if sys.platform.startswith("linux"):
        return list(_hidraw_enumerate(vendor_id, product_id, usage_page, usage))

    raise HidError(
        "no HID backend available. Install hidapi with 'pip install hidapi'.")


def open_device(info: HidDeviceInfo):
    """Open a device for reading and writing."""
    if _hidapi_available():
        return _HidApiDevice(info)

    if sys.platform == "win32":
        return _WinHidDevice(info)

    if sys.platform.startswith("linux"):
        return _HidrawDevice(info)

    raise HidError(
        "no HID backend available. Install hidapi with 'pip install hidapi'.")
