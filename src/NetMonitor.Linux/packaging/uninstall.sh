#!/bin/sh
set -eu
if [ "$(id -u)" -ne 0 ]; then
    echo "Run this uninstaller with sudo." >&2
    exit 1
fi

systemctl disable --now netmonitor.service 2>/dev/null || true
if [ -x /opt/netmonitor/netmonitor-service ]; then
    /opt/netmonitor/netmonitor-service --remove-firewall || true
fi
rm -f /etc/systemd/system/netmonitor.service /usr/share/applications/netmonitor.desktop /usr/share/icons/hicolor/256x256/apps/netmonitor.png
if [ -L /usr/local/bin/netmonitor ] && [ "$(readlink /usr/local/bin/netmonitor)" = /opt/netmonitor/netmonitor ]; then
    rm -f /usr/local/bin/netmonitor
fi
rm -rf /opt/netmonitor
systemctl daemon-reload

if [ "${1:-}" = "--purge" ]; then
    rm -rf /var/lib/netmonitor
    echo "NetMonitor and its data were removed."
else
    echo "NetMonitor was removed. History remains in /var/lib/netmonitor."
fi
