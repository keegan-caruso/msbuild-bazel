#!/usr/bin/env bash
set -euo pipefail

args=("action=${1-}")
case "${1-}" in
    enroll|status|unpublish) ;;
    smoke-stop)
        [[ ${2-} =~ ^[0-9a-f]{32}$ ]] || exit 2
        args+=("lease=$2")
        ;;
    check|publish|smoke-start)
        if [[ $# != 3 || ! $2 =~ ^[0-9.]+$ || ! $3 =~ ^[0-9.]+$ ]]; then
            echo 'Provide the client and worker Tailscale IPv4 addresses.' >&2
            exit 2
        fi
        args+=("client=$2" "worker=$3")
        ;;
    *) echo 'Usage: RG=... VM=... ./tailscale.sh enroll|status|unpublish|(check|publish) CLIENT_IP WORKER_IP' >&2; exit 2 ;;
esac

dir=$(cd "$(dirname "$0")" && pwd)
helper=${RBE_HELPER:?Set RBE_HELPER to the static Linux ARM64 rbe-helper binary}
[[ -x $helper ]]
script=$(mktemp)
trap 'rm -f "$script"' EXIT
# Run Command receives a self-contained script, including the verified helper.
# No Go compiler or Python runtime is needed on the VM.
checksum=$(shasum -a 256 "$helper" | cut -d ' ' -f 1)
{
    cat <<'INSTALL'
#!/bin/bash
set -euo pipefail
test "$(uname -m)" = aarch64
install -d /opt/rbe-tailscale
helper_tmp=$(mktemp /opt/rbe-tailscale/helper.XXXXXXXX)
trap 'rm -f "$helper_tmp"' EXIT
base64 -d <<'RBE_HELPER_BINARY' | gzip -d > "$helper_tmp"
INSTALL
    gzip -c < "$helper" | base64
    echo RBE_HELPER_BINARY
    printf 'echo "%s  $helper_tmp" | sha256sum -c -\n' "$checksum"
    cat <<'INSTALL'
chmod 0755 "$helper_tmp"
mv "$helper_tmp" /opt/rbe-tailscale/rbe-helper
trap - EXIT
INSTALL
    cat "$dir/tailscale-vm.sh"
} > "$script"
result=$(az vm run-command invoke --resource-group "${RG:?Set RG}" --name "${VM:?Set VM}" \
    --command-id RunShellScript --scripts @"$script" --parameters "${args[@]}" \
    --query 'value[].message' -o tsv)
# Run Command can report successful delivery even when the script failed.
printf '%s\n' "$result"
grep -qx 'RBE_TAILSCALE_OK' <<<"$result"
