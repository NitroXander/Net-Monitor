# NetMonitor for Linux

NetMonitor for Linux provides the same desktop interface as the Windows version, with Traffic Monitor, Firewall Protect, Log Analysis, Network Scanner, and Hardware Resources. The Avalonia desktop app loads the original XAML and uses the original UI code through a compatibility layer. It includes the Daylight, Light glass, and Dark themes, the tray menu, Mini Viewer, speed meter, notifications, and in-app updates.

The service runs under systemd. It captures packets with Linux packet sockets, attributes traffic to applications through `/proc`, and enforces firewall rules with nftables. It supports usage history and custom date ranges, connections, the world map, firewall modes and profiles, temporary rules, upload and download limits, data plans, alerts, domain and country blocking, and local network discovery.

## Requirements

- A 64-bit x64 or ARM64 Linux distribution with glibc and systemd. Ubuntu 24.04 is the distribution tested by CI.
- nftables and an X11 desktop session. On Wayland, use XWayland.
- The packages are self-contained, so installing .NET is unnecessary.

## Install the Debian package

```bash
sudo apt install ./netmonitor_0.2.0_amd64.deb
sudo usermod -a -G netmonitor,netmonitor-admin "$USER"
```

For ARM64, use `netmonitor_0.2.0_arm64.deb`. Log out and back in, then open **NetMonitor** from the applications menu or run `netmonitor`.

## Install the tarball

Install nftables first, for example with `sudo dnf install nftables` on Fedora or `sudo pacman -S nftables` on Arch Linux. The desktop app also needs fontconfig, X11, and a font such as DejaVu Sans.

```bash
tar -xzf NetMonitor-0.2.0-linux-x64.tar.gz
cd NetMonitor-0.2.0-linux-x64
sudo ./install.sh --user "$USER"
```

Use `--read-only` together with `--user` to grant viewing access only. Log out and back in after installation.

To verify downloaded packages:

```bash
sha256sum -c --ignore-missing SHA256SUMS-cross-platform.txt
```

## Permissions and files

| Access | Permission |
| --- | --- |
| View traffic, history, devices, and settings | `netmonitor` group |
| Change firewall rules and settings | `netmonitor-admin` group; also add the user to `netmonitor` for compatibility with systems without socket ACLs |
| Full access | root |

| Location | Contents |
| --- | --- |
| `/opt/netmonitor` | Service and desktop application |
| `/var/lib/netmonitor` | Service database, settings, and logs |
| `/run/netmonitor/netmonitor.sock` | Local communication between the desktop app and service |
| `~/.config/NetMonitor/preferences.json` | Desktop preferences |
| `~/.config/autostart/netmonitor.desktop` | Start at sign-in, when enabled |

## Service management

```bash
systemctl status netmonitor.service
sudo systemctl restart netmonitor.service
journalctl -u netmonitor.service -f
sudo /opt/netmonitor/netmonitor-service --request snapshot
```

NetMonitor creates its own `inet netmonitor` nftables table. While no restrictions are set, it briefly holds the first packet of each new outgoing connection to identify the application; this step lets traffic through if NetMonitor is unavailable. When firewall restrictions are active, traffic sent to the service is dropped if the service stops unexpectedly. A normal service shutdown removes the table. To remove NetMonitor's firewall rules and its section of `/etc/hosts` manually:

```bash
sudo systemctl stop netmonitor.service
sudo /opt/netmonitor/netmonitor-service --remove-firewall
```

## Updates

Use **Settings → Updates**. The app downloads the Debian package or tarball matching the installation and architecture from GitHub releases, verifies its SHA-256 checksum, and restores the previous version if installation fails. In-app updates require a published release that includes Linux packages.

## Uninstall

Debian package, keeping history:

```bash
sudo apt remove netmonitor
```

Debian package, deleting history:

```bash
sudo apt purge netmonitor
```

Tarball installation:

```bash
sudo /opt/netmonitor/uninstall.sh
```

Add `--purge` to delete the service data. Uninstalling also removes NetMonitor's firewall table and hosts-file entries.

## Build

Install a .NET SDK capable of building .NET 10 and Python 3. The build works on Windows and Linux.

```bash
python tools/build-linux.py --arch all
python tools/verify-linux-packages.py --arch all
```

Use `--arch x64` or `--arch arm64` to build one architecture. Output is written to `artifacts/linux/`.

## Test

```bash
dotnet build NetMonitor.CrossPlatform.slnx -c Release
dotnet src/NetMonitor.Linux/bin/Release/net10.0/netmonitor-service.dll --self-test
dotnet build tests/NetMonitor.Linux.UiTests -c Release
dotnet tests/NetMonitor.Linux.UiTests/bin/Release/net10.0/NetMonitor.Linux.UiTests.dll artifacts/linux-ui
```

The UI tests render the desktop interface headlessly and save screenshots. They run on Windows and Linux.

On Linux, extract a built tarball and run the integration tests. These tests create temporary users and isolated network namespaces:

```bash
sudo env "PATH=$PATH" DOTNET_ROOT="$DOTNET_ROOT" python3 tools/test-linux-integration.py /path/to/extracted/netmonitor-service \
  --ui-tests tests/NetMonitor.Linux.UiTests/bin/Release/net10.0/NetMonitor.Linux.UiTests.dll \
  --ui-output artifacts/linux-ui-service
```

`.github/workflows/cross-platform.yml` runs these tests on native x64 and ARM64 Ubuntu runners. It also installs and removes both package types and launches the installed desktop app under Xvfb. Screenshots and logs are uploaded as workflow artifacts.

## Platform differences

- Interface icons are bundled ISC-licensed Lucide vector icons, because Linux does not include Microsoft's Segoe icon fonts. The license is included as `Lucide-LICENSE.txt`.
- Font rendering and some icon shapes differ slightly from Windows. Light glass uses desktop blur when available and a solid fallback otherwise.
- Application icons are read from Linux desktop entries and raster icon files. Applications without a matching icon use a generic icon.
- The tray icon requires a desktop with StatusNotifier support. GNOME users may need the AppIndicator extension.
- The speed meter appears as a small desktop window. Window positioning depends on the desktop environment.
- Hardware monitoring reads `/proc` and `/sys`. GPU usage depends on the driver; NVIDIA usage requires `nvidia-smi`.
- Linux applications generally do not have Windows Authenticode signatures, so publisher information is usually unavailable.
- Installing or removing the service from the desktop app uses `pkexec`, which requires polkit and an authentication agent.
