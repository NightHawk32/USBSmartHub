# Linux

There are two ways to run the hub software on Linux, for x64 and ARM64 alike:

| | For | Release asset |
| --- | --- | --- |
| **usbsmarthubd** | headless machines: HITL rigs, CI runners, a Raspberry Pi in a rack | `usbsmarthubd-<version>-linux-x64.tar.gz`, `...-linux-arm64.tar.gz` |
| **Desktop app** | a Linux desktop, the same window as on Windows | `UsbSmartHub.AppImage`, `UsbSmartHub-linux-arm64.AppImage` |

Both serve the same [Web API and MCP server](integrations.md) as the Windows
app, and all three read and write the same settings file, so port names and
descriptions set in one show up in the others. The Python client in `python/`
also works on Linux and shares that file.

Run one of them per machine, not both: they would compete for the same two TCP
ports, and the second one waits until the first lets go.

## USB permissions

The hub is a HID device, reached through `/dev/hidraw*`. By default only root
may open those, so install the udev rule once:

```sh
sudo cp 70-usbsmarthub.rules /etc/udev/rules.d/
sudo udevadm control --reload-rules
sudo udevadm trigger --subsystem-match=hidraw
```

The rule is in the daemon archive and in `packaging/linux/` in this repository.
It gives the hub to the `plugdev` group and to whoever is logged in at the
seat, and matches only the hub's VID and PID. Replug the hub if it was already
connected. Without the rule, the software says it found the hub but was denied
access and names this file.

## The daemon

`usbsmarthubd` is a single self-contained executable: no .NET runtime, no
desktop, nothing else to install. It watches for hubs, connects to every one it
finds, and serves the Web API and the MCP endpoint until stopped with Ctrl+C or
`SIGTERM`.

```sh
tar xzf usbsmarthubd-1.2.0-linux-arm64.tar.gz
cd usbsmarthubd-1.2.0-linux-arm64
sudo ./install.sh              # binary to /usr/local/bin, plus the udev rule
usbsmarthubd                   # run in the foreground
```

```
usbsmarthubd [options]
  --config PATH      settings file
  --web-port N       Web API port (default: from settings, else 8765)
  --mcp-port N       MCP port (default: from settings, else 8766)
  --no-web           do not start the Web API
  --no-mcp           do not start the MCP endpoint
  --bind HOST        listen on HOST instead of loopback; 0.0.0.0 for every interface
  --simulate[=N]     add N simulated hubs (default 1), for testing
  --channels=N       channels per simulated hub (default 8)
  --once             print the connected hubs as JSON and exit
  --version          print the version and exit
```

`--once` is a quick check that the hub is visible and its descriptions are
there, without starting any server:

```sh
usbsmarthubd --once | jq '.[].ports[] | {number, displayName, description}'
```

### As a service

```sh
sudo ./install.sh --service
```

That also creates a `usbsmarthub` system user in `plugdev`, installs
`usbsmarthubd.service` and starts it at boot. The service keeps its settings in
`/var/lib/usbsmarthub/settings.json`; edit names and descriptions through the
Web API or MCP rather than by hand, or stop the service first. Logs go to the
journal:

```sh
systemctl status usbsmarthubd
journalctl -u usbsmarthubd -f
```

To change the ports or bind address, add the options with
`sudo systemctl edit usbsmarthubd`:

```ini
[Service]
ExecStart=
ExecStart=/usr/local/bin/usbsmarthubd --bind 0.0.0.0
```

### Listening on the network

By default both servers listen on loopback only. `--bind 0.0.0.0` opens them to
the network, which a rig controlled from another machine needs. **There is no
authentication**: anyone who can reach the port can cut power to whatever is
plugged in. Only do this on an isolated lab network, or put a proxy with
authentication in front.

### On a CI runner

GitHub's hosted runners have no USB, so hardware in the loop needs a
[self-hosted runner](https://docs.github.com/actions/hosting-your-own-runners)
on the machine the hub is plugged into. Run the daemon as a service there, and
the jobs talk to it over HTTP:

```yaml
jobs:
  hitl:
    runs-on: [self-hosted, linux, usb-smart-hub]
    steps:
      - name: Power the DUT
        run: curl -fsS -X PUT -H 'Content-Type: application/json'
             -d '{"on": true}' http://127.0.0.1:8765/api/hubs/default/ports/3
      # ... flash and test ...
      - name: Power everything off
        if: always()
        run: curl -fsS -X POST -H 'Content-Type: application/json'
             -d '{"on": false}' http://127.0.0.1:8765/api/hubs/default/all
```

On a hosted runner, `usbsmarthubd --simulate` gives tests a hub to talk to with
no hardware at all.

## The desktop app

Download the AppImage for your architecture from the latest release, make it
executable and run it:

```sh
chmod +x UsbSmartHub.AppImage
./UsbSmartHub.AppImage
```

The AppImage is the installed app: keep it somewhere you can write to, such as
`~/Applications`. It updates itself from GitHub releases like the Windows app
does, on its own `linux` or `linux-arm64` channel, by replacing that file.
Install the udev rule above as well; the AppImage cannot do that without root.
Older distributions may need `libfuse2` to run AppImages at all.

It is the same app as on Windows, with the same features. Differences:

- **The window uses the desktop's title bar** instead of drawing its own, so
  resizing, snapping and tiling window managers behave normally.
- **The tray icon needs a StatusNotifierItem host.** KDE, Xfce, Cinnamon and
  most others have one. Stock GNOME does not; install the *AppIndicator and
  KStatusNotifierItem Support* extension, which Ubuntu ships enabled. Without a
  tray, closing the window still leaves the app running; launching it again
  brings the window back.
- **Update notices** appear in the corner of the window rather than as a
  desktop notification.

## Building from source

The .NET 8 SDK builds everything for Linux from Linux or Windows:

```sh
make daemon                     # software/daemon/linux-x64/usbsmarthubd
make daemon RID=linux-arm64     # cross-built, no ARM machine needed
make appimage RID=linux-arm64   # software/Releases/UsbSmartHub-linux-arm64.AppImage
```

The desktop app needs what any desktop already has (X11 or XWayland,
fontconfig) plus `libicu`. The daemon is built with invariant globalisation,
so it needs only glibc, which suits minimal and container images.
