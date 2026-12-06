# Releases and updates

The desktop application is installed and kept up to date with
[Velopack](https://velopack.io), on Windows and Linux. Every release is a
GitHub release of this repository, built by `.github/workflows/release.yml`.

## What a release contains

| Asset | What it is |
| --- | --- |
| `UsbSmartHub-win-Setup.exe` | Windows installer, x64 |
| `UsbSmartHub-win-Portable.zip` | Windows, runs from any folder |
| `UsbSmartHub.AppImage` | Linux desktop app, x64 |
| `UsbSmartHub-linux-arm64.AppImage` | Linux desktop app, ARM64 |
| `usbsmarthubd-<version>-linux-x64.tar.gz` | headless daemon, with udev rule, systemd unit and `install.sh` |
| `usbsmarthubd-<version>-linux-arm64.tar.gz` | the same for ARM64 |
| `usbsmarthubd-<version>-win-x64.zip` | the daemon for Windows |
| `*.nupkg`, `releases.*.json`, `RELEASES-*`, `assets.*.json` | update packages and feeds, used by installed copies |

The desktop app has one Velopack channel per platform: `win`, `linux` and
`linux-arm64`. Each has its own feed and packages, and an installed copy only
follows its own channel. The daemon does not update itself; replace the binary
and restart the service. Linux setup is in [linux.md](linux.md).

## Installing on Windows

Download `UsbSmartHub-win-Setup.exe` from the latest release and run it. It
installs for the current user into `%LocalAppData%\UsbSmartHub`, so it needs
no administrator rights, and adds Start menu and desktop shortcuts. It is
removed again from *Settings > Apps*.

The release also carries `UsbSmartHub-win-Portable.zip`, which runs from any
folder and also updates itself.

The build is self contained: the .NET runtime ships inside it, so nothing
else has to be installed first.

Settings stay in `%APPDATA%\usbSmartHub\settings.json`, outside the install
folder, so updating or reinstalling keeps them.

## How updates work

An installed copy checks the repository's latest stable release 15 seconds
after it starts and then every 6 hours. When there is a newer one:

1. It downloads in the background. After the first release this is a delta
   package, so it is usually small.
2. The rail shows **Restart to update to x.y.z**, the tray menu gets the same
   entry, the tray tooltip says so, and a notice appears in the corner of the
   window.
3. It is never applied while the app is running unless you ask for it. Use
   the restart button, or exit the app: an update that has already downloaded
   is installed on exit, and the next start runs the new version.

Hub outputs keep their state across the restart, because the firmware holds
the channel state and the app does not switch anything off when it exits.

You can turn automatic checks off with the switch in the rail's **UPDATES**
section. **Check for updates** there, or in the tray menu, checks right away.
A development build (run from `bin/` or from Visual Studio) only shows its
version and never checks.

The app reads the release feed without signing in, so **the repository must
be public**. To point a fork at its own releases, change `UpdateRepositoryUrl`
in `software/src/UsbSmartHub.App/UsbSmartHub.App.csproj`.

## Making a release

```sh
git tag v1.2.0
git push origin v1.2.0
```

The tag, without the `v`, becomes the application version, so it has to be a
semantic version higher than the previous release. The workflow then:

1. on Windows, publishes the app and the daemon self contained for `win-x64`;
   on Linux, the same for `linux-x64` and `linux-arm64`, each on a native
   runner so the daemon can be smoke tested on its own architecture,
2. downloads the previous release of each channel, so it can build delta
   packages,
3. runs `vpk pack` per channel to build the installer or AppImage, the full
   and delta packages and the `releases.<channel>.json` feed,
4. in a final job, runs `vpk upload github --merge` for each channel into one
   draft release, attaches the daemon archives, and publishes the release once
   everything is there.

A tag with a suffix, such as `v1.3.0-rc1`, is published as a GitHub
pre-release. Installed copies ignore pre-releases.

Never delete or replace the assets of a release that has already shipped.
Installed copies use the feed in the latest release, and the next release
builds its delta from them.

## Trying an installer locally

```sh
make installer VERSION=1.2.0-test
```

This runs the same publish and pack steps without uploading anything, and
leaves `software/Releases/UsbSmartHub-win-Setup.exe`. `vpk` is installed into
`./tools/vpk` the first time. `make appimage` and `make daemon` do the same
for Linux, with `RID=linux-arm64` for ARM; both cross-build from Windows.

## Code signing

The packages are not signed, so Windows SmartScreen warns the first time
someone runs the Setup.exe ("More info > Run anyway"). To sign them, add a
certificate or Azure Trusted Signing to the workflow and pass `--signParams`
or `--azureTrustedSignFile` to `vpk pack`.
