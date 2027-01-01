#!/usr/bin/env bash
# Exercise the guest script offline. Never invoke systemd, Azure or Tailscale.
set -euo pipefail
script=$1
export RBE_HELPER=$2
export calls="${TEST_TMPDIR:?}/serve.log"

systemctl() { [[ $* == 'is-active --quiet nativelink@server' ]]; }

# The guest runs "timeout 25 tailscale --socket=... <command>".
timeout() {
    shift 3
    case "$1" in
        status)
            echo '{"BackendState":"Running","Peer":{"a":{"TailscaleIPs":["100.64.0.1","fd00::1"]},"b":{"TailscaleIPs":["100.64.0.2","fd00::2"]}}}'
            ;;
        ip) printf '%s\n' 100.64.0.3 fd00::3 ;;
        debug)
            [[ $2 == netmap ]]
            local both='"100.64.0.1/32","fd00::1/128","100.64.0.2/32","fd00::2/128"'
            local worker='"100.64.0.2/32","fd00::2/128"'
            local extra=''
            local proto=',"IPProto":[6]'
            local v6=fd00::3/128
            case "$scenario" in
                empty-proto) proto=',"IPProto":[]' ;;
                omitted-proto) proto='' ;;
                wildcard-broad) extra=',{"Srcs":["100.64.0.0/10"],"Dsts":[{"Net":"0.0.0.0/0","Ports":{"First":0,"Last":65535}}]}' ;;
                broad) extra=',{"Srcs":["100.64.0.0/10"],"Dsts":[{"Net":"0.0.0.0/0","Ports":{"First":0,"Last":65535}}],"IPProto":[6]}' ;;
                overlap) extra=',{"Srcs":["100.64.0.1/32"],"Dsts":[{"Net":"100.64.0.3/32","Ports":{"First":50060,"Last":50062}}],"IPProto":[6]}' ;;
                wrong-server) v6=fd00::4/128 ;;
                missing) worker='"100.64.0.2/32"' ;;
                ipv6) both+=',"fd00::4/128"' ;;
            esac
            cat <<JSON
{"PacketFilter":[
  {"Srcs":[$both],"Dsts":[{"Net":"100.64.0.3/32","Ports":{"First":50051,"Last":50051}},{"Net":"$v6","Ports":{"First":50051,"Last":50051}}]$proto},
  {"Srcs":[$worker],"Dsts":[{"Net":"100.64.0.3/32","Ports":{"First":50061,"Last":50061}},{"Net":"$v6","Ports":{"First":50061,"Last":50061}}]$proto}
  $extra
]}
JSON
            ;;
        serve)
            echo "$*" >> "$calls"
            [[ $scenario != fail-second || $* != *--tcp=50061* ]]
            ;;
        *) return 1 ;;
    esac
}
export -f systemctl timeout
export scenario

run_guest() {
    bash "$script" "$1" 100.64.0.1 100.64.0.2
}

: > "$calls"
for scenario in broad wildcard-broad overlap missing ipv6 wrong-server; do
    if run_guest publish; then
        echo "Unexpectedly published with $scenario rules" >&2
        exit 1
    fi
done
for scenario in valid empty-proto omitted-proto; do
    run_guest check
done
scenario=valid
[[ ! -s $calls ]]
run_guest publish
for port in 50051 50061; do
    grep -Fx "serve --bg --yes --tcp=$port tcp://127.0.0.1:$port" "$calls"
done

scenario=fail-second
: > "$calls"
if run_guest publish; then
    echo 'Publishing succeeded despite the failed worker forward' >&2
    exit 1
fi
grep -F -- '--tcp=50061' "$calls"
tail -1 "$calls" | grep -Fx 'serve reset'
