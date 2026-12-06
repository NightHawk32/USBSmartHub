"""The settings file shared by every USB Smart Hub application.

The desktop app, the Linux daemon and this client all read and write the same
``settings.json``, so a port named in one shows up in the others. That makes
this module a contract, not an implementation detail: the C# side resolves
the same path, uses the same keys and applies the same limits. Change one,
change both.

The file belongs to the desktop app as much as to us, so a write loads the
whole document, changes only the keys it means to and writes everything else
back untouched. Keys this module has never heard of are some other app's
business.

Layout, with PascalCase keys as System.Text.Json writes them::

    {
      "Version": 1,
      "Hubs": {
        "<USB serial>": {
          "Name": "Bench hub A",
          "ChannelLabels":       { "0": "Raspberry Pi 5" },
          "ChannelDescriptions": { "0": "DUT for the boot tests ..." }
        }
      }
    }

Channel keys are the 0 based channel index as a string and are sparse: a
missing or empty entry means unset.
"""

from __future__ import annotations

import json
import os
import sys
from pathlib import Path
from typing import Any, Mapping, Optional, Union

#: Environment variable holding the full path of the settings file.
ENV_VAR = "USBSMARTHUB_CONFIG"

#: Folder under the per-user config directory, shared with the desktop app.
APP_DIR = "usbSmartHub"
FILE_NAME = "settings.json"

#: Longest port or hub name kept; longer input is truncated.
MAX_NAME_LENGTH = 64
#: Longest port description kept; longer input is truncated.
MAX_DESCRIPTION_LENGTH = 500

#: Written to a file this module creates, matching the desktop app's schema.
SCHEMA_VERSION = 1

_HUBS = "Hubs"
_HUB_NAME = "Name"
_LABELS = "ChannelLabels"
_DESCRIPTIONS = "ChannelDescriptions"

PathLike = Union[str, "os.PathLike[str]"]


class ConfigError(Exception):
    """The settings file cannot be written without risking the user's data."""


# --------------------------------------------------------------------------
# Location
# --------------------------------------------------------------------------

def config_path(override: Optional[PathLike] = None, *,
                environ: Optional[Mapping[str, str]] = None,
                platform: Optional[str] = None) -> Path:
    """Where the shared settings file lives, first match wins.

    1. ``override``, which is what ``--config`` passes.
    2. ``$USBSMARTHUB_CONFIG``, the full path of the file.
    3. Windows: ``%APPDATA%\\usbSmartHub\\settings.json``.
    4. Elsewhere: ``$XDG_CONFIG_HOME/usbSmartHub/settings.json``, or
       ``~/.config/usbSmartHub/settings.json`` when that is unset or empty.

    ``environ`` and ``platform`` exist so the selftest can check every branch
    on any machine.
    """
    env = os.environ if environ is None else environ
    plat = sys.platform if platform is None else platform

    if override:
        return Path(override).expanduser()

    explicit = env.get(ENV_VAR, "").strip()
    if explicit:
        return Path(explicit).expanduser()

    if plat == "win32":
        appdata = env.get("APPDATA", "").strip()
        base = Path(appdata) if appdata else Path.home() / "AppData" / "Roaming"
    else:
        xdg = env.get("XDG_CONFIG_HOME", "").strip()
        base = Path(xdg) if xdg else Path.home() / ".config"

    return base / APP_DIR / FILE_NAME


# --------------------------------------------------------------------------
# Value rules
# --------------------------------------------------------------------------

def normalise(text: Optional[str], limit: int) -> Optional[str]:
    """Trim and cap a value; blank becomes ``None``, which means unset."""
    if text is None:
        return None
    text = str(text).strip()
    if not text:
        return None
    return text[:limit]


def _clean(value: Any) -> Optional[str]:
    """A stored value as the caller should see it: a non-blank string or None.

    Another app may have written something odd; reading never fails on it.
    """
    if not isinstance(value, str):
        return None
    value = value.strip()
    return value or None


def _channel_key(index: int) -> str:
    if not isinstance(index, int) or index < 0:
        raise ValueError(f"channel index must be 0 or more, got {index!r}")
    return str(index)


def _find_hub_key(hubs: Mapping[str, Any], serial: str) -> Optional[str]:
    """The key already used for this serial, compared case-insensitively."""
    wanted = serial.strip().upper()
    for key in hubs:
        if isinstance(key, str) and key.strip().upper() == wanted:
            return key
    return None


# --------------------------------------------------------------------------
# The document
# --------------------------------------------------------------------------

class Settings:
    """One snapshot of the settings file.

    :meth:`load` never raises: a missing file is empty settings, and so is an
    unreadable or corrupt one, with :attr:`error` saying why. :meth:`save`
    refuses to write over a file that was there but could not be parsed,
    because doing so would throw away whatever the user had in it.
    """

    def __init__(self, data: Optional[dict] = None, path: Optional[PathLike] = None,
                 error: Optional[str] = None):
        self.data: dict = data if data is not None else {}
        self.path: Path = Path(path) if path is not None else config_path()
        #: Why the file could not be read, or None when it was fine or absent.
        self.error = error
        #: Set by the setters, so a no-op change need not touch the file.
        self.dirty = False

    @classmethod
    def load(cls, path: Optional[PathLike] = None) -> "Settings":
        resolved = config_path(path)
        try:
            raw = resolved.read_bytes()
        except FileNotFoundError:
            return cls({}, resolved)
        except OSError as exc:
            return cls({}, resolved, f"cannot read {resolved}: {exc.strerror or exc}")

        try:
            # utf-8-sig: tolerate a BOM, which Windows editors like to add.
            data = json.loads(raw.decode("utf-8-sig"))
        except (UnicodeDecodeError, ValueError) as exc:
            return cls({}, resolved, f"{resolved} is not valid JSON: {exc}")

        if not isinstance(data, dict):
            return cls({}, resolved, f"{resolved} does not hold a JSON object")
        return cls(data, resolved)

    def save(self) -> None:
        """Write the whole document atomically: a temp file, then a rename.

        A reader in another process therefore sees the old file or the new
        one, never half of either.
        """
        if self.error is not None:
            raise ConfigError(
                f"refusing to overwrite the settings file: {self.error}. "
                "Fix or remove it first.")

        self.path.parent.mkdir(parents=True, exist_ok=True)
        tmp = self.path.with_name(self.path.name + ".tmp")
        # Two-space indent, the platform's line endings and no final newline:
        # what the desktop app's System.Text.Json writes, so a save from
        # either side does not turn into a whole-file diff. Text mode turns
        # "\n" into os.linesep.
        text = json.dumps(self.data, indent=2, ensure_ascii=False)
        try:
            with open(tmp, "w", encoding="utf-8") as fh:
                fh.write(text)
                fh.flush()
                os.fsync(fh.fileno())
            os.replace(tmp, self.path)
            self.dirty = False
        except OSError as exc:
            try:
                tmp.unlink()
            except OSError:
                pass
            raise ConfigError(f"cannot write {self.path}: {exc.strerror or exc}") from exc

    # -- reading -----------------------------------------------------------

    def _hub(self, serial: Optional[str]) -> Mapping[str, Any]:
        hubs = self.data.get(_HUBS)
        if not serial or not isinstance(hubs, dict):
            return {}
        key = _find_hub_key(hubs, serial)
        entry = hubs.get(key) if key is not None else None
        return entry if isinstance(entry, dict) else {}

    def _channel_value(self, serial: Optional[str], section: str, index: int) -> Optional[str]:
        values = self._hub(serial).get(section)
        if not isinstance(values, dict):
            return None
        return _clean(values.get(_channel_key(index)))

    def hub_name(self, serial: Optional[str]) -> Optional[str]:
        return _clean(self._hub(serial).get(_HUB_NAME))

    def port_name(self, serial: Optional[str], index: int) -> Optional[str]:
        """The name of channel ``index`` (0 based), or None when unset."""
        return self._channel_value(serial, _LABELS, index)

    def port_description(self, serial: Optional[str], index: int) -> Optional[str]:
        """The description of channel ``index`` (0 based), or None when unset."""
        return self._channel_value(serial, _DESCRIPTIONS, index)

    def configured_hubs(self) -> list[str]:
        """Every serial the file has an entry for."""
        hubs = self.data.get(_HUBS)
        return [k for k in hubs if isinstance(k, str)] if isinstance(hubs, dict) else []

    def highest_configured_index(self, serial: Optional[str]) -> int:
        """The largest channel index with a name or description, or -1."""
        hub = self._hub(serial)
        best = -1
        for section in (_LABELS, _DESCRIPTIONS):
            values = hub.get(section)
            if not isinstance(values, dict):
                continue
            for key, value in values.items():
                if _clean(value) is not None and str(key).isdigit():
                    best = max(best, int(key))
        return best

    # -- writing -----------------------------------------------------------

    def _hub_for_write(self, serial: str) -> dict:
        if not serial or not serial.strip():
            raise ValueError("a hub serial number is needed")
        if not self.data:
            self.data["Version"] = SCHEMA_VERSION

        hubs = self.data.setdefault(_HUBS, {})
        if not isinstance(hubs, dict):
            raise ConfigError(f"'{_HUBS}' in {self.path} is not an object; not touching it")

        key = _find_hub_key(hubs, serial)
        if key is None:
            key = serial.strip()
            hubs[key] = {}
        entry = hubs[key]
        if not isinstance(entry, dict):
            raise ConfigError(f"the entry for hub {key} in {self.path} is not an object")
        return entry

    def _set_channel_value(self, serial: str, section: str, index: int,
                           text: Optional[str], limit: int) -> Optional[str]:
        key = _channel_key(index)
        value = normalise(text, limit)
        if value is None:
            # Clearing something that is not there: leave the file alone
            # rather than creating an empty hub entry for it.
            existing = self._hub(serial).get(section)
            if not isinstance(existing, dict) or key not in existing:
                return None
        entry = self._hub_for_write(serial)

        values = entry.get(section)
        if values is None:
            values = entry[section] = {}
        if not isinstance(values, dict):
            raise ConfigError(f"'{section}' for hub {serial} in {self.path} is not an object")

        if value is None:
            values.pop(key, None)
        else:
            values[key] = value
        self.dirty = True
        return value

    def set_port_name(self, serial: str, index: int, text: Optional[str]) -> Optional[str]:
        """Set or, with blank text, remove a name. Returns what was stored."""
        return self._set_channel_value(serial, _LABELS, index, text, MAX_NAME_LENGTH)

    def set_port_description(self, serial: str, index: int,
                             text: Optional[str]) -> Optional[str]:
        """Set or, with blank text, remove a description. Returns what was stored."""
        return self._set_channel_value(serial, _DESCRIPTIONS, index, text,
                                       MAX_DESCRIPTION_LENGTH)

    def set_hub_name(self, serial: str, text: Optional[str]) -> Optional[str]:
        value = normalise(text, MAX_NAME_LENGTH)
        entry = self._hub_for_write(serial)
        if value is None:
            entry.pop(_HUB_NAME, None)
        else:
            entry[_HUB_NAME] = value
        self.dirty = True
        return value


# --------------------------------------------------------------------------
# One-shot helpers
#
# Each setter loads, changes and saves in one go, so the window in which a
# change made by the desktop app could be overwritten is as short as it can be
# without file locking, which the other apps do not do either.
# --------------------------------------------------------------------------

def load(path: Optional[PathLike] = None) -> Settings:
    return Settings.load(path)


def get_hub_name(serial: str, path: Optional[PathLike] = None) -> Optional[str]:
    return Settings.load(path).hub_name(serial)


def get_port_name(serial: str, index: int, path: Optional[PathLike] = None) -> Optional[str]:
    """Name of channel ``index`` (0 based) on the hub with this serial."""
    return Settings.load(path).port_name(serial, index)


def get_port_description(serial: str, index: int,
                         path: Optional[PathLike] = None) -> Optional[str]:
    """Description of channel ``index`` (0 based) on the hub with this serial."""
    return Settings.load(path).port_description(serial, index)


def set_port_name(serial: str, index: int, text: Optional[str],
                  path: Optional[PathLike] = None) -> Optional[str]:
    settings = Settings.load(path)
    stored = settings.set_port_name(serial, index, text)
    if settings.dirty:
        settings.save()
    return stored


def set_port_description(serial: str, index: int, text: Optional[str],
                         path: Optional[PathLike] = None) -> Optional[str]:
    settings = Settings.load(path)
    stored = settings.set_port_description(serial, index, text)
    if settings.dirty:
        settings.save()
    return stored


def set_hub_name(serial: str, text: Optional[str],
                 path: Optional[PathLike] = None) -> Optional[str]:
    settings = Settings.load(path)
    stored = settings.set_hub_name(serial, text)
    if settings.dirty:
        settings.save()
    return stored
