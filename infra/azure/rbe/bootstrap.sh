#!/bin/bash
set -euo pipefail

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
cd "$tmp"
archive=nativelink-1.9.0-aarch64-unknown-linux-musl.tar.gz
curl --fail --location --retry 5 --output "$archive" \
    "https://github.com/TraceMachina/nativelink/releases/download/v1.9.0/$archive"
echo "11142a64f0cc1a02a485e0e16dc22963f98505303eca4268488b384c296b9c64  $archive" | sha256sum --check
tar -xzf "$archive" nativelink
install -m 0755 nativelink /usr/local/bin/nativelink

install -d /etc/nativelink
cat > /etc/nativelink/server.json <<'SERVER'
__SERVER_JSON__
SERVER
cat > /etc/nativelink/smoke.json <<'SMOKE'
__SMOKE_JSON__
SMOKE

cat > /etc/systemd/system/nativelink@.service <<'UNIT'
[Unit]
Description=NativeLink %i
After=network.target

[Service]
ExecStart=/usr/local/bin/nativelink /etc/nativelink/%i.json
DynamicUser=yes
User=nativelink-%i
StateDirectory=nativelink-%i
StateDirectoryMode=0700
WorkingDirectory=/var/lib/nativelink-%i
PrivateTmp=yes
PrivateDevices=yes
ProtectHome=yes
ProtectSystem=strict
NoNewPrivileges=yes
IPAddressDeny=any
IPAddressAllow=localhost
LimitNOFILE=65536
# NativeLink 1.9 exits with 128 + SIGTERM after a graceful stop.
SuccessExitStatus=143
Restart=on-failure
RestartSec=5

[Install]
WantedBy=multi-user.target
UNIT

systemctl daemon-reload
systemctl enable --now nativelink@server.service
