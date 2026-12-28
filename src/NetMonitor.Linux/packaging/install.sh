#!/bin/sh
set -eu

if [ "$(id -u)" -ne 0 ]; then
    echo "Run this installer with sudo." >&2
    exit 1
fi

USER_NAME=""
READ_ONLY=0
while [ "$#" -gt 0 ]; do
    case "$1" in
        --user)
            [ "$#" -ge 2 ] || { echo "--user requires a user name" >&2; exit 1; }
            USER_NAME=$2
            shift 2
            ;;
        --read-only)
            READ_ONLY=1
            shift
            ;;
        *)
            echo "Usage: sudo ./install.sh [--user USER] [--read-only]" >&2
            exit 1
            ;;
    esac
done

SOURCE=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
if [ ! -x "$SOURCE/netmonitor-service" ] || [ ! -x "$SOURCE/netmonitor" ]; then
    echo "NetMonitor binaries were not found next to install.sh." >&2
    exit 1
fi
if ! command -v nft >/dev/null 2>&1; then
    echo "Install the nftables package first." >&2
    exit 1
fi
if [ -n "$USER_NAME" ]; then
    id "$USER_NAME" >/dev/null
fi

getent group netmonitor >/dev/null 2>&1 || groupadd --system netmonitor
getent group netmonitor-admin >/dev/null 2>&1 || groupadd --system netmonitor-admin

if command -v systemctl >/dev/null 2>&1; then
    systemctl stop netmonitor.service 2>/dev/null || true
fi

mkdir -p /opt/netmonitor
if [ "$SOURCE" != /opt/netmonitor ]; then
    # Remove the previous installation only after stopping the service.
    rm -rf /opt/netmonitor
    mkdir -p /opt/netmonitor
    cp -a "$SOURCE/." /opt/netmonitor/
fi
chown -R root:root /opt/netmonitor
chmod -R go-w,a+rX /opt/netmonitor

install -m 0644 "$SOURCE/netmonitor.service" /etc/systemd/system/netmonitor.service
install -m 0644 "$SOURCE/netmonitor.desktop" /usr/share/applications/netmonitor.desktop
if [ -f "$SOURCE/netmonitor.png" ]; then
    install -D -m 0644 "$SOURCE/netmonitor.png" /usr/share/icons/hicolor/256x256/apps/netmonitor.png
fi
ln -sf /opt/netmonitor/netmonitor /usr/local/bin/netmonitor

if [ -n "$USER_NAME" ]; then
    usermod -a -G netmonitor "$USER_NAME"
    if [ "$READ_ONLY" -eq 0 ]; then
        usermod -a -G netmonitor-admin "$USER_NAME"
    fi
fi

systemctl daemon-reload
systemctl enable --now netmonitor.service

echo "NetMonitor installed."
if [ -n "$USER_NAME" ]; then
    echo "Log out and back in as $USER_NAME to apply the new group membership."
else
    echo "Grant access with: sudo usermod -a -G netmonitor,netmonitor-admin USER"
fi
