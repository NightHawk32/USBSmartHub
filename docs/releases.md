# Releases and updates

The Windows application is installed and kept up to date with
[Velopack](https://velopack.io). Every release is a GitHub release of this
repository, built by `.github/workflows/release.yml`.

## Installing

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
   entry, and a tray notification says the update is ready.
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

1. publishes the app self contained for `win-x64` with that version,
2. downloads the previous release, so it can build a delta package,
3. runs `vpk pack` to build the Setup.exe, the portable zip, the full and
   delta packages and the `releases.win.json` feed,
4. runs `vpk upload github` to create the GitHub release and attach all of
   them.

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
`./tools/vpk` the first time.

## Code signing

The packages are not signed, so Windows SmartScreen warns the first time
someone runs the Setup.exe ("More info > Run anyway"). To sign them, add a
certificate or Azure Trusted Signing to the workflow and pass `--signParams`
or `--azureTrustedSignFile` to `vpk pack`.
