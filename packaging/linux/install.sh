#!/bin/sh
# Installs usbsmarthubd from this folder.
#
#   sudo ./install.sh            binary and udev rule
#   sudo ./install.sh --service  also run it as a systemd service at boot
#
# Settings for the service live in /var/lib/usbsmarthub/settings.json. When
# you run usbsmarthubd yourself, it uses ~/.config/usbSmartHub/settings.json,
# the same file as the desktop app and the Python client.
set -eu

here=$(cd "$(dirname "$0")" && pwd)

if [ "$(id -u)" -ne 0 ]; then
    echo "Run as root: sudo $0 $*" >&2
    exit 1
fi

install -m 0755 "$here/usbsmarthubd" /usr/local/bin/usbsmarthubd
echo "installed /usr/local/bin/usbsmarthubd"

getent group plugdev >/dev/null || groupadd --system plugdev
install -m 0644 "$here/70-usbsmarthub.rules" /etc/udev/rules.d/70-usbsmarthub.rules
udevadm control --reload-rules 2>/dev/null || true
udevadm trigger --subsystem-match=hidraw 2>/dev/null || true
echo "installed /etc/udev/rules.d/70-usbsmarthub.rules (replug the hub if it was connected)"

if [ "${1:-}" = "--service" ]; then
    id usbsmarthub >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin --groups plugdev usbsmarthub
    install -m 0644 "$here/usbsmarthubd.service" /etc/systemd/system/usbsmarthubd.service
    systemctl daemon-reload
    systemctl enable --now usbsmarthubd
    echo "usbsmarthubd is running: systemctl status usbsmarthubd, journalctl -u usbsmarthubd -f"
fi
