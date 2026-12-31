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

script=$(dirname "$0")/tailscale-vm.sh
result=$(az vm run-command invoke --resource-group "${RG:?Set RG}" --name "${VM:?Set VM}" \
    --command-id RunShellScript --scripts @"$script" --parameters "${args[@]}" \
    --query 'value[].message' -o tsv)
# Run Command can report successful delivery even when the script failed.
printf '%s\n' "$result"
grep -qx 'RBE_TAILSCALE_OK' <<<"$result"
