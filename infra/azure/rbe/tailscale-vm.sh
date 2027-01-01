#!/bin/bash
# Invoked as root by Azure Run Command on the NativeLink VM.
set -euo pipefail
service=rbe-tailscale
bin=/opt/$service
socket=/run/$service/tailscaled.sock
helper=${RBE_HELPER:-/opt/rbe-tailscale/rbe-helper}

ts() {
    timeout 25 "$bin/tailscale" --socket="$socket" "$@"
}

install_node() {
    local version=1.106.6
    local sha256=76acc25127c51ea02241030e996e986144d8b9e1097140bba84bd37853ed0c28
    local package=tailscale_${version}_arm64
    test "$(uname -m)" = aarch64
    systemctl is-active --quiet nativelink@server
    local unit=/etc/systemd/system/rbe-tailscale.service action=start
    install -d "$bin"
    tmp=$(mktemp -d "$bin/install.XXXXXXXX")
    trap 'rm -rf "$tmp"' EXIT
    if [[ ! -x $bin/tailscale || ! -x $bin/tailscaled ]] ||
        ! "$bin/tailscale" version | grep -Fx "$version" ||
        ! "$bin/tailscaled" --version | grep -Fx "$version"; then
        curl -fsSL --retry 3 --max-time 90 "https://pkgs.tailscale.com/stable/$package.tgz" -o "$tmp/node.tgz"
        echo "$sha256  $tmp/node.tgz" | sha256sum --check
        tar --no-same-owner -xzf "$tmp/node.tgz" -C "$tmp" "$package/tailscale" "$package/tailscaled"
        chmod 0755 "$tmp/$package/"{tailscale,tailscaled}
        "$tmp/$package/tailscale" version | grep -Fx "$version"
        "$tmp/$package/tailscaled" --version | grep -Fx "$version"
        # Rename on the same filesystem so a running daemon can finish cleanly.
        mv "$tmp/$package/tailscale" "$bin/tailscale"
        mv "$tmp/$package/tailscaled" "$bin/tailscaled"
        action=restart
    fi
    # Keep the host routes, SSH daemon and any system Tailscale installation separate.
    cat > "$tmp/service" <<'UNIT'
[Unit]
Description=Private NativeLink Tailscale node
After=network-online.target
Wants=network-online.target

[Service]
DynamicUser=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectHome=yes
ProtectSystem=strict
NoNewPrivileges=yes
StateDirectory=rbe-tailscale
StateDirectoryMode=0700
RuntimeDirectory=rbe-tailscale
RuntimeDirectoryMode=0700
WorkingDirectory=/var/lib/rbe-tailscale
ExecStart=/opt/rbe-tailscale/tailscaled --tun=userspace-networking --socket=/run/rbe-tailscale/tailscaled.sock --state=/var/lib/rbe-tailscale/tailscaled.state
Restart=on-failure
RestartSec=5

[Install]
WantedBy=multi-user.target
UNIT
    if ! cmp -s "$tmp/service" "$unit"; then
        install -m 0644 "$tmp/service" "$unit"
        action=restart
    fi
    systemctl daemon-reload
    systemctl enable "$service"
    systemctl "$action" "$service"
    for _ in {1..20}; do
        if [[ -S "$socket" ]]; then return; fi
        sleep 1
    done
    echo "Tailscale socket unavailable. Check journalctl -u $service." >&2
    exit 1
}

# Resolve the addresses of a visible peer on both IP families.
peer_addresses() {
    ts status --json | "$helper" peer "$1"
}

# The tailnet policy is the only access control on direct TCP forwards. Check
# the effective rules before touching Serve, including any overlapping grants.
check_grants() {
    local client worker server
    client=$(peer_addresses "$1")
    worker=$(peer_addresses "$2")
    server=$(ts ip)
    ts debug netmap | "$helper" grants "$client" "$worker" "$server"
}

state() {
    ts status --json | "$helper" state
}

case "${1-}" in
    enroll)
        install_node
        if [[ $(state) == NeedsLogin ]]; then
            # The daemon keeps the browser sign-in pending after the CLI timeout.
            if ! ts up --hostname=rbe-server --accept-dns=false --timeout=10s >/dev/null 2>&1; then
                ts status --json | "$helper" auth-url
            fi
        fi
        ;;
    smoke-stop)
        # Refuse cleanup if a later probe owns the timer.
        if [[ $(systemctl show -p InvocationID --value rbe-smoke-stop.timer) != "${2:?Missing timer ID}" ]]; then
            echo 'Smoke worker lease expired or changed.' >&2
            exit 1
        fi
        systemctl stop nativelink@smoke
        systemctl stop rbe-smoke-stop.timer
        test "$(systemctl is-active nativelink@smoke || true)" = inactive
        ;;
    check|publish|smoke-start)
        if [[ $(state) != Running ]]; then
            echo 'Complete browser enrollment before publishing.' >&2
            exit 1
        fi
        systemctl is-active --quiet nativelink@server
        check_grants "${2:?Missing client IP}" "${3:?Missing worker IP}"
        if [[ $1 == smoke-start ]]; then
            # Bound the lifetime even if the client loses its connection to Azure.
            test "$(systemctl is-active nativelink@smoke || true)" = inactive || {
                echo 'A smoke worker is already running.' >&2
                exit 1
            }
            systemd-run --unit=rbe-smoke-stop --on-active=5m --collect /usr/bin/systemctl stop nativelink@smoke
            systemctl start nativelink@smoke
            systemctl is-active --quiet nativelink@smoke
            echo "RBE_LEASE=$(systemctl show -p InvocationID --value rbe-smoke-stop.timer)"
            echo "RBE_HOST=$(ts ip -4)"
        fi
        if [[ $1 != publish ]]; then
            echo RBE_TAILSCALE_OK
            exit 0
        fi
        # Drop previous forwarding options before switching to raw TCP.
        ts serve reset
        # Never leave a partially configured node after a failed publish.
        for port in 50051 50061; do
            if ! ts serve --bg --yes --tcp="$port" "tcp://127.0.0.1:$port"; then
                ts serve reset
                exit 1
            fi
        done
        ;;
    unpublish)
        ts serve reset
        ;;
    status) ;;
    *) echo 'Expected enroll, status, check, publish or unpublish.' >&2; exit 2 ;;
esac
current=$(state)
echo "Node state: $current"
if [[ $current == Running ]]; then
    ts ip -4
    ts serve status
fi
echo RBE_TAILSCALE_OK
