#!/bin/bash
# Invoked as root by Azure Run Command on the NativeLink VM.
set -euo pipefail
service=rbe-tailscale
bin=/opt/$service
socket=/run/$service/tailscaled.sock

ts() {
    timeout 25 "$bin/tailscale" --socket="$socket" "$@"
}

install_node() {
    local version=1.106.6
    local sha256=76acc25127c51ea02241030e996e986144d8b9e1097140bba84bd37853ed0c28
    local package=tailscale_${version}_arm64
    test "$(uname -m)" = aarch64
    systemctl is-active --quiet nativelink@server
    if [[ ! -x "$bin/tailscale" || ! -x "$bin/tailscaled" ]]; then
        tmp=$(mktemp -d)
        trap 'rm -rf "$tmp"' EXIT
        curl -fsSL --retry 3 --max-time 90 "https://pkgs.tailscale.com/stable/$package.tgz" -o "$tmp/node.tgz"
        echo "$sha256  $tmp/node.tgz" | sha256sum --check
        tar -xzf "$tmp/node.tgz" -C "$tmp" "$package/tailscale" "$package/tailscaled"
        install -d "$bin"
        install -m 0755 "$tmp/$package/"{tailscale,tailscaled} "$bin/"
    fi
    "$bin/tailscale" version | grep -Fx "$version"
    # Keep the host routes, SSH daemon and any system Tailscale installation separate.
    cat > /etc/systemd/system/rbe-tailscale.service <<'UNIT'
[Unit]
Description=Private NativeLink Tailscale node
After=network-online.target
Wants=network-online.target

[Service]
DynamicUser=yes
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
    systemctl daemon-reload
    systemctl enable --now "$service"
    for _ in {1..20}; do
        if [[ -S "$socket" ]]; then return; fi
        sleep 1
    done
    echo "Tailscale socket unavailable. Check journalctl -u $service." >&2
    exit 1
}

# Resolve the addresses of a visible peer on both IP families.
peer_addresses() {
    ts status --json | python3 -c '
import ipaddress, json, sys
address = str(ipaddress.ip_address(sys.argv[1]))
for peer in json.load(sys.stdin)["Peer"].values():
    if address in peer["TailscaleIPs"]:
        print(*(str(ipaddress.ip_address(ip)) for ip in peer["TailscaleIPs"]))
        break
else:
    sys.exit("Expected a visible Tailscale peer IP")' "$1"
}

# The tailnet policy is the only access control on direct TCP forwards. Check
# the effective rules before touching Serve, including any overlapping grants.
check_grants() {
    local client worker server
    client=$(peer_addresses "$1")
    worker=$(peer_addresses "$2")
    server=$(ts ip)
    ts debug netmap | python3 -c '
import ipaddress as ip
import json
import sys

client, worker, server = [set(map(ip.ip_address, arg.split())) for arg in sys.argv[1:]]
if not client or not worker or not server or client & worker:
    sys.exit("Expected a distinct client, worker and server")
rules = json.load(sys.stdin)["PacketFilter"]
for port, expected in [(50051, client | worker), (50061, worker)]:
    allowed = set()
    for rule in rules:
        if 6 not in rule["IPProto"]:
            continue
        for dst in rule["Dsts"]:
            ports = dst["Ports"]
            destination = ip.ip_network(dst["Net"])
            if ports["First"] <= port <= ports["Last"] and any(a in destination for a in server):
                if rule.get("SrcCaps"):
                    sys.exit(f"Cannot verify capability-based access to TCP {port}")
                for source in rule["Srcs"]:
                    network = ip.ip_network(source)
                    if network.version != destination.version:
                        continue
                    if network.num_addresses > len(expected):
                        sys.exit(f"Broad tailnet access to TCP {port}. Narrow the policy before publishing.")
                    allowed.update(network)
    if allowed != expected:
        sys.exit(f"Unexpected tailnet access to TCP {port}. Check both address families and overlapping grants.")
    print(f"Verified Tailscale access to TCP {port}")' "$client" "$worker" "$server"
}

state() {
    ts status --json | python3 -c 'import json,sys; print(json.load(sys.stdin)["BackendState"])'
}

case "${1-}" in
    enroll)
        install_node
        if [[ $(state) == NeedsLogin ]]; then
            # The daemon keeps the browser sign-in pending after the CLI timeout.
            if ! ts up --hostname=rbe-server --accept-dns=false --timeout=10s >/dev/null 2>&1; then
                ts status --json | python3 -c '
import json, sys
status = json.load(sys.stdin)
url = status.get("AuthURL", "")
if not url.startswith("https://login.tailscale.com/"):
    sys.exit("No sign-in URL available. Check the Tailscale service.")
print("Approve the VM in your browser:", url)'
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
