#!/bin/sh
# Installs the USB Smart Hub daemon on a Linux machine.
#
#   make daemon                      # on any machine; RID=linux-arm64 for a Pi
#   sudo linux/install.sh            # on the target, from the repository root
#
# or point it at a publish directory copied over from elsewhere:
#
#   sudo linux/install.sh path/to/publish/linux-arm64
#
# What it does, each step safe to repeat:
#   1. creates the "usbsmarthub" system group and account
#   2. copies the daemon to /opt/usbsmarthub
#   3. installs the udev rule, so the account can open the hub's hidraw node
#   4. installs and starts the systemd unit
#   5. adds the invoking sudo user to the group, so "usbsmarthubd update" and
#      the Python client work for them without sudo after their next login
#
# Pass --no-service to stop after step 3, for a machine that only needs the
# command line tools.

set -eu

PREFIX=/opt/usbsmarthub
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(cd "$HERE/.." && pwd)
SERVICE=1
SOURCE=

for arg in "$@"; do
    case "$arg" in
        --no-service) SERVICE=0 ;;
        -h|--help) sed -n '2,22p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) SOURCE=$arg ;;
    esac
done

if [ "$(id -u)" -ne 0 ]; then
    echo "install.sh: run as root (sudo $0)" >&2
    exit 1
fi

if [ -z "$SOURCE" ]; then
    # The newest publish for this machine's architecture.
    case "$(uname -m)" in
        x86_64)  RID=linux-x64 ;;
        aarch64) RID=linux-arm64 ;;
        armv7l)  RID=linux-arm ;;
        *) echo "install.sh: unknown architecture $(uname -m); pass the publish directory" >&2; exit 1 ;;
    esac
    SOURCE="$ROOT/software/publish/$RID"
fi

if [ ! -x "$SOURCE/usbsmarthubd" ]; then
    echo "install.sh: no usbsmarthubd in $SOURCE. Build it first with 'make daemon'." >&2
    exit 1
fi

echo "==> account"
getent group usbsmarthub >/dev/null || groupadd --system usbsmarthub
id usbsmarthub >/dev/null 2>&1 || \
    useradd --system --gid usbsmarthub --home-dir /nonexistent --no-create-home \
            --shell /usr/sbin/nologin usbsmarthub

echo "==> $PREFIX"
if [ "$SERVICE" -eq 1 ] && systemctl is-active --quiet usbsmarthubd 2>/dev/null; then
    systemctl stop usbsmarthubd
fi
mkdir -p "$PREFIX"
cp -R "$SOURCE"/. "$PREFIX"/
chmod 755 "$PREFIX/usbsmarthubd"
[ -f "$ROOT/README.md" ] && cp "$ROOT/README.md" "$PREFIX/"
ln -sf "$PREFIX/usbsmarthubd" /usr/local/bin/usbsmarthubd

echo "==> udev rule"
install -m 644 "$HERE/99-usbsmarthub.rules" /etc/udev/rules.d/99-usbsmarthub.rules
udevadm control --reload
udevadm trigger --subsystem-match=hidraw

if [ -n "${SUDO_USER:-}" ] && [ "$SUDO_USER" != root ]; then
    if ! id -nG "$SUDO_USER" | tr ' ' '\n' | grep -qx usbsmarthub; then
        usermod -aG usbsmarthub "$SUDO_USER"
        echo "    added $SUDO_USER to the usbsmarthub group; log in again for it to apply"
    fi
fi

if [ "$SERVICE" -eq 1 ]; then
    echo "==> systemd unit"
    install -m 644 "$HERE/usbsmarthubd.service" /etc/systemd/system/usbsmarthubd.service
    systemctl daemon-reload
    systemctl enable --now usbsmarthubd
    sleep 2
    systemctl --no-pager --lines=6 status usbsmarthubd || true
fi

echo
echo "Installed. Try:"
echo "    usbsmarthubd list"
[ "$SERVICE" -eq 1 ] && echo "    curl http://127.0.0.1:8765/api/hubs"
echo "    journalctl -u usbsmarthubd -f"
