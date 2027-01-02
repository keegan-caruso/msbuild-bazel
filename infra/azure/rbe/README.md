# Private NativeLink service on Azure

Deploys one ARM64 Ubuntu VM running [NativeLink 1.9.0](https://github.com/TraceMachina/nativelink/releases/tag/v1.9.0) (64 GiB CAS / 1 GiB AC on OS disk; client API `50051` and worker registration `50061` bound to loopback). Use on a dedicated VM for trusted builds only; connect via [Tailscale](#connect-with-tailscale) or SSH.

## Build the helper

From the repository root, build the static helper with the pinned development
Go toolchain (Bazelisk is required only on the build host):

```bash
bazelisk build //infra/azure/rbe/helper:rbe_helper --platforms=@rules_go//go/toolchain:linux_arm64
cp bazel-bin/infra/azure/rbe/helper/rbe_helper_/rbe_helper /absolute/path/rbe-helper-linux-arm64
```

For x64 workers use `--platforms=@rules_go//go/toolchain:linux_amd64` and keep a
separate binary. The helper uses only the Go standard library; guests need
neither Go nor Python. Pass the binary matching the worker image architecture.

## Run SDK workers

On dedicated Linux Docker hosts (with Bash, `jq`, NativeLink 1.9.0, and the matching [Debian source-build image](../../../docs/support.md#debian-13-arm64-worker-images) matching [server.json](server.json)), forward server ports `50051`/`50061` to Unix sockets `50051`/`50061` readable by UID 1000 and run one supervisor per worker. Use absolute paths for the executable, sockets directory and helper. The launcher checks the NativeLink executable against the Linux musl 1.9.0 release for the image architecture.

```bash
while ./sdk-worker.sh rules_msbuild-debian13-dev:arm64 /usr/local/bin/nativelink /home/builder/links /absolute/path/rbe-helper-linux-arm64; do
    sleep 1
done
```

For multiple workers on a host, set a unique `SDK_WORKER_NAME` and `SDK_CONTAINER_NAME` in each supervisor. The defaults are `sdk-$(hostname)` and `rules-msbuild-sdk`.

Each iteration runs one action in a fresh networkless container (via [rbe-helper](helper/main.go), after the configured loopback ports become ready). Pass `--remote_timeout=7200` to Bazel. Retire an idle worker by stopping the supervisor and running `docker stop "${SDK_CONTAINER_NAME:-rules-msbuild-sdk}"` (never restart a used container).

### Optional host CAS

Run [host-cas.sh](host-cas.sh) once per dedicated Linux host under a separate
supervisor as UID 1000. It requires Bash 5, `flock`, `jq`, `curl`,
`systemd-socket-activate` and `/usr/lib/systemd/systemd-socket-proxyd`. Keep
the socket directory private to UID 1000, with the existing central forwards
active. Reserve loopback ports 50052 and 50053 and a separate cache directory.

```bash
./host-cas.sh /usr/local/bin/nativelink /home/builder/links /home/builder/host-cas
```

Wait for `Host CAS ready`, then set `SDK_HOST_CAS=1` on the worker supervisor
above. Only CAS requests use the new `50052` socket. The scheduler and action
cache stay central. A missing or unreachable local service fails worker startup.
Omit the variable to use the direct path. Containers keep their own writable
files and never mount the host store.

NativeLink 1.9.0 checks the size of cached reads but does not rehash them.
Keep [worker-cas.jq](worker-cas.jq) paired with [host-cas.jq](host-cas.jq).
The worker verifies downloads during action preparation and rejects
same-size corruption. If that happens, retire the affected cache before retrying.

The fourth argument sets the eviction limit in bytes (default 32 GiB).
Set `SDK_HOST_CAS_ZSTD=true` on the host service for upstream compression.
Stop workers before sending SIGTERM to the service. Restart with the same
directory to reuse content. After an unclean stop, check for a running
service before removing a stale `50052` socket.

On an idle host with `grpcurl` 1.9.3, run
`./test/host-cas.sh /usr/local/bin/nativelink` to exercise both bridges,
worker configuration, duplicate startup, shutdown and restart without Docker.
The [worker smoke test](test/host-cas-smoke.sh) checks remote execution
and rejection of damaged inputs. The `test/host-cas-integrity.sh` probe
covers concurrent reads, eviction, interrupted fills and refetch.

To measure a network miss, run central storage on a separate machine. Read a
nonempty blob twice through an idle, empty host CAS and verify its digest
after each read. NativeLink tier counters should show a miss and an upstream
read, then a local hit with no second upstream read. Compare the same edit
with direct access to central storage, an empty host CAS and a host CAS
warmed only by a clean build. Before each edit, restore the same clean
snapshot of central content and action results. Keep compression fixed
and use `--noremote_accept_cached`. Measure elapsed time and count bytes
in both directions on each storage link, excluding scheduler traffic.

## Preview and deploy

Set `RG`, `REGION` (with ARM64 capacity), `PUBLIC_KEY_FILE`, and an exact `IMAGE_VERSION` from `az vm image list --location "$REGION" --publisher Canonical --offer ubuntu-24_04-lts --sku server-arm64 --all --query "[?offer=='ubuntu-24_04-lts' && sku=='server-arm64'].version" -o tsv`. Choose [isolated.bicep](isolated.bicep) (new VNet) or [main.bicep](main.bicep) (existing subnet: also set `SUBNET_ID`, `SSH_CIDR`):

```bash
template=isolated.bicep
deployment=(
  --resource-group "$RG" --template-file "$template" --name nativelink
  --parameters @main.parameters.json location="$REGION"
  sshPublicKey="$(cat "$PUBLIC_KEY_FILE")" ubuntuImageVersion="$IMAGE_VERSION"
)
[[ $template == main.bicep ]] && deployment+=(subnetId="$SUBNET_ID" sshSourceCidr="$SSH_CIDR")
az deployment group what-if "${deployment[@]}"
VM=$(az deployment group create "${deployment[@]}" --query properties.outputs.vmName.value -o tsv)
```

[bootstrap.sh](bootstrap.sh) runs on first boot and verifies the release SHA-256 (wait for `cloud-init` before enrollment; use a new `environmentName` to recreate). Deleting the VM removes disk/NIC; delete NSG/VNet separately.

## Connect with Tailscale

The wrapper embeds a compressed helper, verifies its checksum, and installs it
on the ARM64 VM before running the guest script. With `RG` and `VM` exported, enroll the dedicated userspace node via Azure Run Command ([tailscale.sh](tailscale.sh) / [tailscale-vm.sh](tailscale-vm.sh)):

```bash
export RG VM
export RBE_HELPER=/absolute/path/rbe-helper-linux-arm64
./tailscale.sh enroll   # open sign-in link and approve rbe-server
./tailscale.sh status
```

Run `./tailscale.sh enroll` again to upgrade the private node in place. A change to the pinned binaries or systemd unit restarts the service and preserves its state. Schedule this between builds.

In Tailscale [Access controls](https://console.tailscale.com/admin/acls/file), exclude `ipset:rbe-server` from broad/allow-all rules and add grants for `tcp:50051` (`rbe-client` + `rbe-worker` → `rbe-server`) and `tcp:50061` (`rbe-worker` → `rbe-server`) using both IPv4/IPv6 addresses from `tailscale status --json`. Then verify and publish:

```bash
./tailscale.sh check "$CLIENT_IP" "$WORKER_IP"
./tailscale.sh publish "$CLIENT_IP" "$WORKER_IP"
curl -fsS http://rbe-server:50051/status
```

Clients connect via `--remote_cache=grpc://rbe-server:50051` (or the Tailscale IP). Run `./tailscale.sh unpublish` before retiring devices.

## Verify execution and reuse

[smoke.sh](smoke.sh) runs a remote Linux ARM64 action on a temporary `rules-msbuild-worker=smoke` worker, stops it, and verifies cache recovery in a fresh output base:

```bash
./smoke.sh --azure "$CLIENT_IP" "$WORKER_IP"
```

For SSH instead of Tailscale, forward `50051` (`ssh -N -L 127.0.0.1:50051:127.0.0.1:50051 "nativelinkadmin@$ip"`), start/stop `sudo systemctl start|stop nativelink@smoke` around `./smoke.sh`, and use `--remote_cache=grpc://127.0.0.1:50051`.
