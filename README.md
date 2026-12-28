<div align="center">

# NetMonitor

**An open-source, lightweight network monitor and firewall for Windows, Linux and Android — inspired by GlassWire.**

See which apps use your network, where they connect in the world, and block them with one click.
Built to stay small: a native background service plus a tray UI that frees its memory when you close it.

![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6?logo=windows)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet)
![UI](https://img.shields.io/badge/UI-WPF-5C2D91)
![License](https://img.shields.io/badge/license-MIT-green)
![Status](https://img.shields.io/badge/status-early%20development-orange)

<p><a href="https://github.com/NitroXander/Net-Monitor/releases/latest"><b>Download the latest release</b></a></p>

<img src="docs/screenshots/traffic-monitor.png" alt="NetMonitor Traffic Monitor showing download and upload traffic" width="100%">

</div>

---

## Contents

- [Screenshots](#screenshots)
- [Features](#features)
- [How it works](#how-it-works)
- [Requirements](#requirements)
- [Build it yourself](#build-it-yourself)
  - [1. Get the code](#1-get-the-code)
  - [2. Build](#2-build)
  - [3. Run it from the build output](#3-run-it-from-the-build-output)
  - [4. Make a release package](#4-make-a-release-package)
  - [5. Optional: native (AOT) service](#5-optional-native-aot-service)
- [Installing and uninstalling](#installing-and-uninstalling)
- [Linux and Android](#linux-and-android)
- [Service command line](#service-command-line)
- [Project layout](#project-layout)
- [Where data is stored](#where-data-is-stored)
- [Privacy](#privacy)
- [Performance](#performance)
- [Troubleshooting](#troubleshooting)
- [Roadmap](#roadmap)
- [Credits and data sources](#credits-and-data-sources)
- [License](#license)

---

## Screenshots

Screenshots use sample data.

### World map

![World map showing connections to different countries](docs/screenshots/map.png)

### Usage

![Usage by app, host, traffic type and country](docs/screenshots/usage.png)

### Firewall Protect

![Firewall Protect with allowed, blocked, local-only and rate-limited apps](docs/screenshots/firewall.png)

### Hardware Resources

![Hardware Resources showing CPU, memory, disk and GPU usage](docs/screenshots/hardware.png)

### Data Plan

<img src="docs/screenshots/data-plan.png" alt="Data Plan settings with daily and monthly limits" width="640">

---

## Features

| Tab | What it does |
| --- | --- |
| **Traffic Monitor** | Four views of the same time range. **Graph**: live incoming/outgoing traffic with smooth curves and app bubbles where an app starts using the network. **Usage**: Apps, Hosts, Traffic Type (HTTPS, DNS, QUIC…) and Countries side by side. **Map**: which countries your apps talk to, with curved lines from your location and a collapsible countries list. **Connections**: every connection live, plus searchable history with CSV export. Pick 5 minutes, 3 hours, 24 hours, 7 or 30 days, a calendar day/week/month, or a **custom range** between two dates with optional start and end times, filter by app, and drag the timeline strip at the bottom to look back. Drag either edge of the highlighted window to pick a custom range; double-click the strip to go back to the selected range. The footer shows download/upload totals, a split gauge, and Internet (WAN) versus local network (LAN) traffic. |
| **Firewall Protect** | Turn the firewall on or off, switch **profiles** (Home, Public Wi-Fi, Work or your own; each remembers its own rules) and pick a mode: **Click to Block**, **Ask to Connect** or **Block All**. Every app is listed under Apps, Windows and services, or Uninstalled apps, with separate **In** and **Out** connection pills (Allowed / Blocked / Local network only / Rate limit), the hosts it talks to and its recent traffic. Click an app to expand every host it exchanged data with (country, downloaded, uploaded, connected now) for the last hour, 24 hours, 7 or 30 days. Right-click an app to block or allow it **temporarily** (1 hour, 8 hours or until restart), check it with **VirusTotal**, hide it from history (**incognito**) or open its folder. A profile can be set to switch on **automatically** when the PC joins a given network, and **Blocked connections** lists the attempts the Windows firewall stopped. |
| **Log Analysis** | Alerts grouped by day with unread highlighting and a badge on the tab: new apps, apps blocked by ask-to-connect, uploads while you're away, unusual traffic, data limits, start-up entries, hosts file changes, encrypted DNS, new devices on your network, network security changes, changed app files and VirusTotal detections. Filter by type, mark all as read. |
| **Network Scanner** | Devices on your local network (router, this computer, phones with private Wi-Fi addresses and others), found with an ARP sweep that catches phones that ignore ping. Shows the Wi-Fi name, search, and optional auto-scan every 10 minutes. |
| **Hardware Resources** | Live CPU, memory, disk read/write, and load and memory for each GPU (including integrated and discrete laptop GPUs) for the last five minutes. |

The app menu (click **NetMonitor ⌄** at the top left) has **Check for updates**, the theme picker, the **Mini Viewer** (a small always-on-top traffic graph), **Snooze alerts for 1 hour**, and **Settings**: start with Windows, map location, history retention, alert types, block lists, country blocking, data plan limits and service install/uninstall.

Protection and alerts:

- **Domain names** — the service listens to the Windows DNS client (ETW) and remembers which domain each IP address was looked up for, so hosts show as `downloads.example.com` instead of a bare IP.
- **Ask to connect (lockdown)** — optional. A new app is blocked in Windows Firewall as soon as it first uses the network, and a notification with **Allow** / **Keep blocked** buttons lets you decide. Windows components are never blocked automatically.
- **Away-from-PC uploads** — an alert when an app uploads 20 MB or more in a minute after 5 minutes without mouse or keyboard input.
- **Unusual traffic** — an alert when an app uses at least 200 MB in an hour and five times its usual hourly amount over the last 14 days.
- **Data limits** — daily and monthly caps in MB or GB, with a configurable early warning (80% by default) and an alert at 100%. Choose the day the monthly plan starts and whether to exclude local network traffic. Settings shows usage, remaining data and reset dates, and can send a test notification.
- **Rate limits** — in Firewall Protect, choose **Rate limit…** on an app's In or Out pill and enter a maximum speed in bps, kbps, mbps or gbps. Limits apply to TCP and UDP traffic, are saved across profiles and restarts, and pause while the NetMonitor firewall is off. The WinDivert driver is loaded only while at least one rate limit is active. Choose **Allowed** to remove a limit.
- **System changes** — alerts when a program is added to start-up (Run / RunOnce registry keys or Startup folders, all users) or the hosts file changes.
- **Block lists** — optional ads/trackers ([StevenBlack hosts](https://github.com/StevenBlack/hosts)) and malware ([URLhaus](https://urlhaus.abuse.ch)) lists plus your own domains, written to a NetMonitor section of the hosts file so they apply to every app that uses Windows DNS. Refreshed weekly.
- **Country blocking** — block all traffic to and from chosen countries with Windows Firewall rules built from the offline GeoIP database.
- **DNS bypass detection** — connections that use encrypted DNS (DoH to well-known resolvers, DNS over TLS) or an app's own DNS server are flagged in Connections, with an alert for encrypted DNS, which also escapes the block lists.
- **New devices** — the service scans the local network every 5 minutes and alerts when a device it hasn't seen on that network joins. The first scan of a network learns its devices silently.
- **Network security** — alerts when the router's hardware address changes on the same connection (a sign of ARP spoofing), when the DNS servers of a known network change, when the Windows or a user's proxy settings change, and when someone connects to this PC with Remote Desktop.
- **App file changes** — each app's file is hashed (SHA-256) and its signature checked when it first uses the network. You get an alert if a file loses its signature, is signed by someone else, or an unsigned file changes. Normal signed updates are silent.
- **VirusTotal (bring your own key)** — paste a free [VirusTotal API key](https://www.virustotal.com/gui/join-us) in *Settings → Protect* and apps are looked up by hash, never uploaded. Results show as a badge on each app (green when clean), with an alert when 3 or more engines flag one. Lookups stay within the free limits (4 a minute, 500 a day) and are repeated every 30 days.
- **Temporary rules** — block or allow an app for 1 hour, 8 hours or until restart; it then returns to its previous setting.
- **Automatic profiles** — tie a firewall profile to a network (identified by its router), and NetMonitor switches to it whenever you join.
- **Incognito apps** — keep chosen apps out of the history; their traffic still counts in the totals.
- **Blocked connections log** — optional. Turns on the Windows "Filtering Platform Connection" failure audit and lists blocked attempts (app, direction, address, port, attempts) for the last hour to 30 days.
- **Password lock** — optional (*Settings → General*). Changing settings, firewall rules, profiles or app modes, and clearing alerts, then needs a password. The service enforces it and stores only a salted PBKDF2 hash, so other accounts on the PC can't bypass it through the UI. Watching traffic stays open.
- **Host details** — select a connection and click **Host details** (or right-click a host in an app's details on Firewall Protect) to see who owns the address: network name, address range, organisation, abuse contact and registry, from the public RDAP (whois) records.
- **Usage by network** — *Settings → Data Plan* shows how much each Wi-Fi or wired network used today, this month, in the last 30 days or 12 months.

Also:

- **Connection map** — country bubbles sized by traffic, curved lines from "You" to every country (hover or click a country to highlight its line), mouse-wheel zoom up to 12× with drag to pan.
- **Themes** — a bright flat **Daylight** theme, a frosted **Light glass** theme (Windows 11 acrylic backdrop), **Dark**, or the same as Windows.
- **Window transparency** — a slider (up to 60%) that fades the whole window so the apps behind show through.
- **Modern window** — rounded corners and cards, and round blue / green / red window buttons that reveal their icon on hover.
- **Custom notifications** — stacked toasts with the app's icon that slide in and fade out slowly.
- **Speed on the taskbar** — turn on *Show speed on taskbar* in the app menu or tray menu to see download and upload speed next to the clock. Right-click it to switch to bits per second (Mbps); double-click to open NetMonitor. It hides itself during full-screen apps and with an auto-hiding taskbar.
- **Tray icon** — closing the window keeps monitoring in the background and releases UI memory. Hover it for the current download and upload speed; right-click to turn the firewall or Block All on or off, switch profiles, or snooze alerts.
- **Offline GeoIP** — country lookups for remote hosts use a local database; those addresses never leave your PC. Only your own location is looked up online (optional, see [Privacy](#privacy)).

## How it works

NetMonitor is split into two processes so that monitoring never depends on the window being open:

```mermaid
flowchart LR
    subgraph Kernel["Windows kernel"]
        ETW["ETW TCP/IP + UDP events"]
    end
    subgraph Service["NetMonitor.Service (Windows service, runs as SYSTEM)"]
        Capture["Kernel trace session"] --> Agg["Per-app / per-host aggregator"]
        Agg --> Ring["5-minute live ring"]
        Agg --> DB[("SQLite usage history")]
        Geo["GeoIP (DB-IP Lite)"] --> DB
        FW["Windows Firewall (COM)"]
        Pipe["Named pipe server"]
    end
    subgraph UI["NetMonitor (WPF tray app, runs as you)"]
        Views["Traffic Monitor · Firewall Protect · Log Analysis · Network Scanner · Hardware Resources"]
    end
    ETW --> Capture
    Ring --> Pipe
    DB --> Pipe
    Pipe <-->|"JSON over \\.\pipe\NetMonitor.Service.v1"| Views
    Views -->|"block / unblock"| Pipe --> FW
```

- **Capture** — a private kernel ETW "system logger" session (TCP/IP and UDP events) reports bytes sent and received per process and remote address. No packet capture driver is installed and packet contents are never read.
- **Storage** — traffic is rolled up per minute, per app, per remote host into SQLite (WAL mode). Old data is pruned according to the retention setting.
- **IPC** — the UI talks to the service over a local named pipe using line-delimited JSON (source-generated serializers, so the service can be compiled with NativeAOT).
- **Firewall** — blocking adds a pair of Windows Firewall rules named `NetMonitor Block (out|in) - <path>` through the `INetFwPolicy2` COM API. On start-up the service reconciles its "blocked" flags with the rules that actually exist.

## Requirements

**To run**

- Windows 10 (1809+) or Windows 11, x64
- Administrator rights once, to install the service
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) for the UI (not needed if you publish self-contained)

**To build**

| Tool | Needed for | Notes |
| --- | --- | --- |
| [.NET SDK 10](https://dotnet.microsoft.com/download) or newer | Everything | Newer SDKs (for example 11) can build the `net10.0` projects. Check with `dotnet --list-sdks`. |
| Git | Getting the code | Or download the ZIP from GitHub. |
| Visual Studio Build Tools — **C++** components | Only the optional [native service build](#5-optional-native-aot-service) | Not needed for normal builds. |
| PowerShell 5.1+ | Only regenerating map assets | `tools/build-map-assets.ps1`; the generated files are already committed. |

Any editor works. Visual Studio 2022/2026, Rider and VS Code with C# Dev Kit can all open `NetMonitor.slnx`.

## Build it yourself

### 1. Get the code

```powershell
git clone https://github.com/NitroXander/Net-Monitor.git
cd Net-Monitor
```

### 2. Build

```powershell
dotnet build NetMonitor.slnx -c Release
```

This builds three projects:

| Project | Output |
| --- | --- |
| `NetMonitor.Core` | Shared protocol models (library) |
| `NetMonitor.Service` | `src/NetMonitor.Service/bin/Release/net10.0-windows/NetMonitor.Service.exe` |
| `NetMonitor.App` | `src/NetMonitor.App/bin/Release/net10.0-windows/NetMonitor.exe` |

### 3. Run it from the build output

The capture needs administrator rights, so the service runs elevated while the UI runs normally.

**Option A — quick test (console mode, nothing installed):**

```powershell
# Terminal 1 (run as Administrator): the service, logging to the console. Ctrl+C to stop.
.\src\NetMonitor.Service\bin\Release\net10.0-windows\NetMonitor.Service.exe --console

# Terminal 2 (normal): the UI
.\src\NetMonitor.App\bin\Release\net10.0-windows\NetMonitor.exe
```

**Option B — from the UI:** start `NetMonitor.exe`. If the service isn't running, a banner offers
**Install service** or **Run once (console)**. Both ask for administrator permission. In a development
build, the UI finds the service in its sibling `bin` folder automatically.

### 4. Make a release package

The quickest way: `powershell -File tools\build-release.ps1` publishes everything and writes
`publish\release\NetMonitor-<version>-win-x64.zip` and the installer `NetMonitor-<version>-Setup.exe`
(needs the step 5 C++ tools and [Inno Setup 6](https://jrsoftware.org/isinfo.php): `winget install JRSoftware.InnoSetup`).
The installer puts NetMonitor in Program Files, installs the service, downloads the .NET 10 Desktop Runtime if it's
missing, and its uninstaller removes the service and everything NetMonitor changed in Windows.

Or by hand:

Publish both apps into **one folder** — the UI looks for `NetMonitor.Service.exe` next to itself.

```powershell
# Service (uses NativeAOT by default; see step 5. Without the C++ tools, add -p:PublishAot=false)
dotnet publish src/NetMonitor.Service -c Release -r win-x64 -p:PublishAot=false -o publish

# UI (framework-dependent: needs the .NET 10 Desktop Runtime on the target PC)
dotnet publish src/NetMonitor.App -c Release -r win-x64 --self-contained false -o publish
```

Want a package that runs without installing .NET? Publish the UI self-contained instead (larger, about 150 MB):

```powershell
dotnet publish src/NetMonitor.App -c Release -r win-x64 --self-contained true -o publish
```

The `publish` folder is your app: copy it anywhere (for example `C:\Program Files\NetMonitor`),
run `NetMonitor.exe`, and click **Install service**.

> **Tip:** install the service from its final location. The Windows service points at the exe path
> you installed it from, so moving the folder later means uninstalling and installing again.

### 5. Optional: native (AOT) service

The service is written to be NativeAOT-compatible: it compiles to a single native exe that starts
instantly and uses less memory. This needs the Microsoft C++ linker.

**Install the C++ tools** with the [Visual Studio Build Tools](https://visualstudio.microsoft.com/visual-cpp-build-tools/)
(or Visual Studio). Either pick the **Desktop development with C++** workload, or choose
**Individual components**:

- **MSVC v143 (or newer) – VS C++ x64/x86 build tools (Latest)**
- **Windows 11 SDK** (any recent version, for example 10.0.26100)

That's all NativeAOT needs. ARM64 builds also need the **MSVC … ARM64/ARM64EC build tools** component.

Then publish without the `-p:PublishAot=false` switch:

```powershell
dotnet publish src/NetMonitor.Service -c Release -r win-x64 -o publish
```

If you see `Platform linker not found`, the C++ components are missing. Re-run the installer, or
open a **Developer PowerShell for VS** and publish from there.

## Installing and uninstalling

- **Install** — *Settings → Service → Install / restart service*, or run
  `NetMonitor.Service.exe --install` as administrator. This registers a `NetMonitor` service
  (automatic start, restarts on failure) and starts it.
- **Start with Windows** — *Settings → General* adds the tray app to your sign-in (per user, `HKCU\...\Run`).
- **Uninstall** — *Settings → Service → Uninstall service*, or `NetMonitor.Service.exe --uninstall` as administrator.
  This also removes everything NetMonitor changed in Windows: its firewall rules (blocked apps, Block All,
  countries), its block list section in the hosts file, and firewall auditing if the blocked log turned it on.
  Your history stays in the data folder (below), so reinstalling picks up where you left off. To remove
  everything, delete the app folder and the data folder too.

## Linux and Android

- **Linux** — the same desktop interface as Windows, with a systemd service. Packages are available for x64 and ARM64 as `.deb` and `.tar.gz`. See [NetMonitor for Linux](docs/linux.md).
- **Android** — a mobile interface for Android 10 and later, with traffic monitoring, data plans, alerts, and a firewall that uses a local VPN. No root access is required. See [NetMonitor for Android](docs/android.md).

## Service command line

| Command | Description |
| --- | --- |
| *(none)* | Runs as a Windows service when started by the Service Control Manager; otherwise falls back to console mode. |
| `--install` | Installs and starts the `NetMonitor` service. |
| `--uninstall` | Stops and removes the service. |
| `--console` | Runs in the foreground with console logging (administrator). |
| `--loadtest [seconds rate hosts]` | Synthetic load test against a throw-away database; reports memory every 5 s. No capture or admin needed. |
| `--selftest-firewall` | Blocks and unblocks a copy of `PING.EXE` to verify firewall integration (administrator). |

## Project layout

```text
Net-Monitor/
├─ NetMonitor.slnx
├─ src/
│  ├─ NetMonitor.Core/          Shared IPC protocol (requests, responses, models) + formatting helpers
│  ├─ NetMonitor.Service/       Background service (NativeAOT-compatible)
│  │  ├─ Capture/               Kernel ETW session, DNS client trace, event parsing, traffic aggregator
│  │  ├─ Monitoring/            Monitor engine, alerts, system (start-up / hosts) watcher, resolvers
│  │  ├─ Storage/               SQLite schema and queries
│  │  ├─ Geo/                   Offline GeoIP (DB-IP Lite) download and lookups
│  │  ├─ Firewall/              Windows Firewall COM interop (app modes, country rules)
│  │  ├─ Protection/            Hosts-file block lists and country blocking
│  │  ├─ Devices/               Local network (ARP) scanner
│  │  └─ Ipc/                   Named pipe server
│  └─ NetMonitor.App/           WPF tray UI
│     ├─ Controls/              Custom-drawn TrafficGraph and WorldMap
│     ├─ Views/                 Traffic Monitor, Protect, Connections, Log Analysis, Network Scanner, Hardware
│     ├─ Infrastructure/        Service client, live store, tray, toasts, theme manager
│     ├─ Themes/                Dark and Light colour palettes
│     └─ Assets/                World outlines and country label points
└─ tools/
   └─ build-map-assets.ps1      Regenerates Assets/ from Natural Earth data
```

## Where data is stored

| What | Location |
| --- | --- |
| Usage history, apps, alerts, settings | `%ProgramData%\NetMonitor\netmonitor.db` |
| GeoIP database (after you opt in) | `%ProgramData%\NetMonitor\geo.db` |
| Service log (rotated at 1 MB) | `%ProgramData%\NetMonitor\service.log` |
| Last seen start-up entries and hosts file summary | `%ProgramData%\NetMonitor\system-snapshot.txt` |
| Downloaded block lists | `%ProgramData%\NetMonitor\blocklist-*.txt` |
| Active block list | NetMonitor section at the end of `%WINDIR%\System32\drivers\etc\hosts` |
| UI theme choice | `HKCU\Software\NetMonitor` |

*Settings → General → Open data folder* takes you there.

## Privacy

- Everything stays on your PC. There is no account, telemetry or cloud service.
- Only connection metadata is recorded (app, remote IP, byte counts per minute), never packet contents.
- The only download is the optional GeoIP database from `download.db-ip.com`, which you start yourself
  from the Map view. It refreshes monthly. Lookups happen locally.
- To place "You" on the map, the UI asks `ipwho.is` (fallback `ipapi.co`) for the location of your public IP
  every few hours or when your network changes. Turn it off under Settings > General.
- To check for updates, the UI asks `api.github.com` for the latest NetMonitor release. This happens daily by default;
  under **Settings > Updates** you can choose daily, weekly, monthly or turn automatic checks off. **Check for updates**
  in the app menu checks immediately. The notification shows what's new, and you can download the update within NetMonitor
  or skip that version. A downloaded update is verified with SHA-256 and applied when NetMonitor restarts, without running
  the installer. The installed service verifies the release again before replacing the app and service files.
- Reverse DNS lookups for remote hosts go through your normal DNS resolver.
- Domain names come from DNS lookups Windows already makes; NetMonitor only reads the answers locally and stores the name next to the IP.
- Block lists are downloaded only when you turn them on (from `raw.githubusercontent.com` and `urlhaus.abuse.ch`), then weekly.
- Connection history (app, remote address, port, bytes, start and end time) is kept for the same retention period as usage history.
- VirusTotal is only contacted if you add your own API key. Only SHA-256 hashes of app files are sent (to `www.virustotal.com`), never the files. The key stays in the service's database and is never sent back to the UI.
- **Host details** contacts `rdap.org` (which forwards to the regional internet registry: ARIN, RIPE, APNIC, LACNIC or AFRINIC) only when you click it, and sends only that one IP address. Private and local addresses are never looked up.

## Performance

Memory is a design goal (target: under 150 MB in total under heavy use). Measured on a development build:

| Scenario | Memory (private working set) |
| --- | --- |
| Service, normal use | ~10 MB |
| Service, load test: 200,000 events/s for 60 s | 33–40 MB, stable |
| UI, window open | ~64 MB |
| UI, closed to tray | ~7 MB |

How: a fixed-size live ring instead of unbounded history in memory, per-minute rollups flushed to SQLite
every 15 s, workstation non-concurrent GC with `GCConserveMemory`, a 64 MB heap limit on the service,
custom-drawn charts with frozen geometry, and the UI freeing its window and caches when closed.

## Troubleshooting

| Problem | Fix |
| --- | --- |
| Banner says the service isn't running | Install it from the banner or *Settings*, or run `NetMonitor.Service.exe --console` as administrator. |
| "Network capture is unavailable" | The service must run elevated or as SYSTEM. The exact error is shown in the banner and in `service.log`. |
| `NETSDK1045: The current .NET SDK does not support targeting .NET 10.0` | Install the .NET 10 SDK (or newer) and check `dotnet --list-sdks`. |
| `Platform linker not found` when publishing | Install the C++ components listed in [step 5](#5-optional-native-aot-service), or add `-p:PublishAot=false`. |
| Build fails because files are locked | A running copy of NetMonitor or its service is holding the output folder. Close or stop it, or build with `-o <another folder>`. |
| Network Scanner only shows the router | Other devices may be asleep, or the router isolates Wi-Fi clients (common on guest and mesh networks). |
| Block list shows "Could not update the hosts file" | Security software (or Defender's tamper protection) is guarding the hosts file. Allow NetMonitor.Service.exe in that product, or use only country and app blocking. |
| A blocked domain still loads in a browser | The browser probably uses secure (encrypted) DNS. Turn it off in the browser's settings, or block the app's DNS resolver; NetMonitor flags these connections. |
| An app stays blocked after uninstalling | Remove the rules: `Get-NetFirewallRule -DisplayName "NetMonitor Block*" \| Remove-NetFirewallRule` (administrator). |

Details of any failed request are written to `service.log`.

## Roadmap

- Signed installer
- Ask-to-connect per domain (needs a Windows Filtering Platform driver)
- Wildcard domain blocking (subdomains), which the hosts file can't do

Ideas and pull requests are welcome.

## Code signing policy

Release builds are made by [GitHub Actions](.github/workflows/release.yml) from this repository's source and
code-signed through the [SignPath Foundation](https://signpath.org/) open-source program (application in progress;
until it is approved, releases are unsigned).

- Committers and reviewers: [NitroXander](https://github.com/NitroXander)
- Approvers (sign off each signed release): [NitroXander](https://github.com/NitroXander)

All team members use multi-factor authentication on GitHub.

Privacy: NetMonitor does not send information to other networked systems except for the features described under
[Privacy](#privacy), each of which the user can turn off or starts themselves.

## Credits and data sources

- **IP geolocation by [DB-IP](https://db-ip.com)** — *IP to Country Lite* database, licensed under
  [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Downloaded on demand; not bundled.
- **Map data from [Natural Earth](https://www.naturalearthdata.com)** — public domain.
- **Block lists** — [StevenBlack/hosts](https://github.com/StevenBlack/hosts) (MIT) and [URLhaus](https://urlhaus.abuse.ch) by abuse.ch (CC0). Downloaded on demand; not bundled.
- **[WinDivert](https://reqrypt.org/windivert.html) 2.2.2** — used for rate limits, licensed under LGPL-3.0 or GPL-2.0. The unmodified binaries are bundled; the license is in `third_party/WinDivert/LICENSE` (installed as `WinDivert-LICENSE.txt`). Source: [WinDivert 2.2.2](https://github.com/basil00/WinDivert/releases/tag/v2.2.2).
- **[Microsoft.Data.Sqlite](https://learn.microsoft.com/dotnet/standard/data/sqlite/)** — MIT.
- UI and feature set inspired by [GlassWire](https://www.glasswire.com). NetMonitor is an independent
  project and is not affiliated with GlassWire.

## License

NetMonitor is released under the [MIT License](LICENSE). Third-party data keeps its own license (see above).
