# NetMonitor for Android

NetMonitor for Android is a native app for Android 10 (API 29) and later. It does not require root access.

## Build

Install a JDK, Python 3, Android SDK platform 36, and Android build-tools. The build script detects the SDK from `ANDROID_HOME`, `ANDROID_SDK_ROOT`, or `%LOCALAPPDATA%\Android\Sdk`.

```powershell
python tools/build-android.py
```

The default output is `artifacts/android/NetMonitor-<version>-android-debug.apk`. This APK is signed and can be installed directly. The debug key is stored outside the repository in `~/.netmonitor/android-debug.keystore`. Keep this key to install later builds over the existing app.

For a release build, set:

- `NETMONITOR_ANDROID_KEYSTORE`: path to the release keystore. Alternatively, set `NETMONITOR_ANDROID_KEYSTORE_BASE64`.
- `NETMONITOR_ANDROID_KEYSTORE_PASSWORD`: keystore password.
- `NETMONITOR_ANDROID_KEY_ALIAS`: key alias, `netmonitor` by default.
- `NETMONITOR_ANDROID_KEY_PASSWORD`: optional key password, if different from the keystore password.

Never commit signing keys. Debug and release APKs signed with different keys cannot update one another.

## Install and grant permissions

Copy the APK to the phone and open it, allowing installation from that source when Android asks. Or install over USB:

```powershell
& "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe" install -r artifacts/android/NetMonitor-0.2.0-android-debug.apk
```

1. **Usage access**: open NetMonitor and tap **Grant usage access**, then enable access for NetMonitor. This allows per-app usage and history through `NetworkStatsManager`.
2. **Notifications**: allow notifications when prompted, or use **More → Settings → Notification permissions**. This is required for alerts on Android 13 and later.
3. **Firewall**: open **Firewall**, tap **Start firewall**, and approve Android's VPN connection request.
4. **Wi-Fi name** (optional): open **More → Network** and tap **Show Wi-Fi name**. Android requires precise location permission and enabled location services to reveal the Wi-Fi name. NetMonitor does not record the device's location.
5. **Updates** (optional): when installing an update downloaded by NetMonitor, allow NetMonitor to install apps if Android asks.

## Features

- **Overview**: live device-wide download and upload graph, historical traffic, and top applications.
- **Apps**: per-app usage filtered by Wi-Fi, mobile, or Ethernet. Time ranges include recent periods, today, this week, this month, and a custom range with dates and times.
- **Connections**: searchable connection history with application, host, address, protocol, country, and bytes. Connections can be filtered to active or blocked ones and exported as CSV.
- **Map**: zoomable world map of destination countries. Download the optional DB-IP country database from this screen. Lookups are performed offline.
- **Firewall**: allow, block, or restrict each app to the local network. Rules can be temporary. Separate download and upload rate limits are available for each app. **Block all applications** blocks every app routed through the VPN.
- **Data plan**: daily and monthly limits, billing day, mobile-only counting, early warning, and limit notifications.
- **Alerts**: new applications, high traffic, blocked connections, data limits, and network or DNS changes. Alerts can be filtered, marked as read, or snoozed.
- **Network** and **Hardware**: network interfaces, addresses, DNS, device details, memory, CPU, storage, battery, and thermal status.
- **Settings**: Dark, Daylight, Light glass, and system themes; background monitoring; history retention; and updates.

Portrait phones use bottom navigation. Landscape and wider screens use a side navigation rail. The layout accounts for system bars, display cutouts, and the keyboard.

## Updates

NetMonitor checks GitHub releases daily by default. In **More → Settings → Updates**, choose Daily, Weekly, Monthly, or Never, or check manually. When a newer release contains an Android APK, choose **Download** or **Skip this version**. The downloaded APK is checked against its SHA-256 checksum, package name, version, and signing certificate before Android's installer opens.

## Background operation and firewall behavior

Android checks usage approximately every 15 minutes in the background. Enable continuous background monitoring in Settings for checks about every minute. The firewall also checks usage while it is active. Previously enabled services are restored after a restart unless that option is disabled.

The firewall routes IPv4 and IPv6 traffic through a local VPN and forwards allowed TCP and UDP connections directly from the device. No remote VPN server is used. NetMonitor itself is excluded from the VPN so it can download updates and the country database.

To block traffic if the VPN is stopped or the app process is terminated, enable **Always-on VPN** and **Block connections without VPN** for NetMonitor in Android's VPN settings.

## Limitations

- Android allows only one active VPN at a time. Starting another VPN stops NetMonitor's firewall.
- Connection details and the map require the firewall to be running. Usage monitoring works without it.
- The local VPN forwards TCP and UDP. ICMP, including ping, and fragmented packets are not forwarded. Multicast discovery may not work while the firewall is active.
- The firewall controls connections initiated by apps. Android does not allow an ordinary app to implement the Windows firewall's separate inbound rules.
- Some system services and apps that Android excludes from VPNs may not be filtered. Connections whose owner Android cannot identify are allowed by default to preserve connectivity; the Firewall screen has an option to block them.
- Android records historical usage in coarse intervals, often one or two hours. Short historical ranges are therefore estimates.
- Without root, Android restricts access to system-wide CPU, disk, and GPU statistics. The hardware screen shows the values Android makes available.
- The Windows features for scanning the local network, Windows Firewall profiles, and Windows-specific system alerts are not included.
- Forwarding traffic through a user-space VPN uses additional battery and can reduce maximum throughput.
