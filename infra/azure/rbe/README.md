# Private NativeLink service on Azure

[main.bicep](main.bicep) creates one ARM64 Ubuntu VM, a private NIC and a network security group. Bazel runs on the client. [NativeLink 1.9.0](https://github.com/TraceMachina/nativelink/releases/tag/v1.9.0) serves the action cache, content store and scheduler. No SDK workers start with the VM.

The client API (50051) and worker registration (50061) listen on loopback. Connect from trusted machines with [Tailscale](#connect-with-tailscale) or SSH forwarding. Anyone with access to the client API can write cache entries and submit arbitrary commands to connected workers. Use a dedicated VM and trusted builds only. The smoke worker runs as a separate user on the same VM and provides no isolation between actions.

## Run SDK workers

Use [sdk-worker.sh](sdk-worker.sh) on dedicated Linux Docker hosts. Install Bash, jq and the matching NativeLink 1.9.0 binary. Load the [Debian source-build image](../../../docs/support.md#debian-13-worker-images) for the host architecture. The scheduler must match the worker tier, manifest digest and architecture as in [server.json](server.json). Check older deployments before mixing architectures.

Forward the server's loopback ports 50051 and 50061 to Unix sockets named `50051` and `50061` in a dedicated directory accessible to UID 1000. Pass absolute paths for the binary and socket directory. Run one supervisor per host, for example from this directory on an ARM64 host with the development image loaded.

```bash
while ./sdk-worker.sh rules_msbuild-debian13-dev:arm64 /usr/local/bin/nativelink /home/builder/links; do
    sleep 1
done
```

Each invocation runs one action in a fresh networkless container. [forward.py](forward.py) connects the worker to the two sockets. The writable layer holds the local CAS, action inputs and private `/tmp`. Provide enough disk for all three. Stop the supervisor and run `docker stop rules-msbuild-sdk` to retire an idle worker. Never restart a used container or share its writable directories.

Pass `--remote_timeout=7200` to Bazel to match the worker's two-hour action limit. The single slot limits concurrent actions per worker. It does not limit CPU use within an action.

## Preview and deploy

Run from this directory in Bash with Azure CLI and Bicep. Set `RG` to an existing resource group, `REGION` to a region with ARM64 capacity and `PUBLIC_KEY_FILE` to an OpenSSH public key. Choose an exact image version for `IMAGE_VERSION`.

```bash
az vm image list --location "$REGION" --publisher Canonical --offer ubuntu-24_04-lts \
  --sku server-arm64 --all --query "[?offer=='ubuntu-24_04-lts' && sku=='server-arm64'].version" -o tsv
```

Choose one network. Both templates deploy the same service.

- [isolated.bicep](isolated.bicep) creates a dedicated VNet and subnet with default outbound access for bootstrap and Tailscale. SSH is limited to the subnet. Override `networkPrefix` and `subnetPrefix` if the default ranges overlap your network.
- [main.bicep](main.bicep) uses an existing subnet in the selected region. Set `SUBNET_ID` and `SSH_CIDR` to its resource ID and a narrow administrator source range. The subnet needs outbound HTTPS to GitHub releases.

```bash
template=isolated.bicep
# For an existing subnet, set template=main.bicep instead.
deployment=(
  --resource-group "$RG" --template-file "$template" --name nativelink
  --parameters @main.parameters.json location="$REGION"
  sshPublicKey="$(cat "$PUBLIC_KEY_FILE")" ubuntuImageVersion="$IMAGE_VERSION"
)
if [[ $template == main.bicep ]]; then
  deployment+=(subnetId="$SUBNET_ID" sshSourceCidr="$SSH_CIDR")
fi
az deployment group what-if "${deployment[@]}"
```

Review the changes before creating billable resources. The deployment finishes independently of cloud-init. Wait for cloud-init before enrollment. The deployment returns the VM name for Run Command.

```bash
VM=$(az deployment group create "${deployment[@]}" --query properties.outputs.vmName.value -o tsv)
```

[Bootstrap](bootstrap.sh) runs on first boot and verifies the release SHA-256. Use a new `environmentName` to create a replacement when changing first-boot data. The OS disk holds up to 64 GiB of CAS and 1 GiB of action cache by eviction policy. Deallocation retains the disk and its charges. Deleting the VM removes the disk, cache and NIC. Delete the NSG and any dedicated VNet separately.

## Connect with Tailscale

Use [tailscale.sh](tailscale.sh) from this directory with Azure CLI access to VM Run Command. Set `RG` and `VM` to the resource group and VM name in the selected subscription. The [VM script](tailscale-vm.sh) verifies a pinned ARM64 release and runs a dedicated userspace node. It needs outbound access to Tailscale. No inbound Azure port, SSH route or reusable auth key is required.

```bash
export RG VM
./tailscale.sh enroll
./tailscale.sh status
```

Open the sign-in link in your browser, approve `rbe-server` on the correct tailnet and check for `Running`. Keep Run Command output private. Repeat enrollment to refresh an expired link. The node persists across reboots. Enrollment alone does not publish NativeLink.

### Restrict access with grants

Set `CLIENT_IP` and `WORKER_IP` to the Tailscale IPv4 addresses of two trusted machines. In [Access controls](https://console.tailscale.com/admin/acls/file), merge the following [grants](https://tailscale.com/docs/reference/syntax/grants) into your policy. Replace the example addresses with both Tailscale addresses of each device. Use `tailscale status --json` to find them.

```json
{
  "ipsets": {
    "ipset:rbe-server": ["100.64.0.1", "fd7a:115c:a1e0::1"],
    "ipset:rbe-client": ["100.64.0.2", "fd7a:115c:a1e0::2"],
    "ipset:rbe-worker": ["100.64.0.3", "fd7a:115c:a1e0::3"]
  },
  "grants": [
    {"src": ["ipset:rbe-client", "ipset:rbe-worker"], "dst": ["ipset:rbe-server"], "ip": ["tcp:50051"]},
    {"src": ["ipset:rbe-worker"], "dst": ["ipset:rbe-server"], "ip": ["tcp:50061"]}
  ]
}
```

Grants add access. Exclude the server from any broader grants or ACLs, including the default allow-all rule. Preserve unrelated access. A tailnet with no subnet routes can replace the wildcard destination with an [IP set](https://tailscale.com/docs/features/tailnet-policy-file/ip-sets) that adds the two tailnet address ranges and removes `ipset:rbe-server`.

```bash
./tailscale.sh check "$CLIENT_IP" "$WORKER_IP"
./tailscale.sh publish "$CLIENT_IP" "$WORKER_IP"
./tailscale.sh status
tailscale ping rbe-server
curl -fsS http://rbe-server:50051/status
```

Both `check` and `publish` verify the VM’s effective TCP rules for both ports before changing any forwarding. [Tailscale Serve](https://tailscale.com/docs/reference/tailscale-cli/serve) forwards directly to the loopback listeners. Run `check` again after policy changes. Unpublish with `./tailscale.sh unpublish` before retiring devices or reassigning their addresses.

Use the node's Tailscale IP if MagicDNS is unavailable. Bazel can use `--remote_cache=grpc://rbe-server:50051`. A worker needs both ports reachable from its execution environment.

## Verify execution and reuse

Run [smoke.sh](smoke.sh) with Bazelisk and jq. It forces a remote Linux ARM64 action, requires a cache hit from a fresh output base and compares the bytes. The temporary worker advertises `rules-msbuild-worker=smoke` and has no SDK toolchain. Configure a matching worker before enabling `--remote_executor` for other workloads.

### Tailscale and Azure Run Command

From the enrolled client, use the same exported `RG` and `VM` as above.

```bash
./smoke.sh --azure "$CLIENT_IP" "$WORKER_IP"
```

Azure Run Command checks the grants, starts the temporary worker and stops it before cache recovery. Bazel connects directly to the VM’s Tailscale address. A five-minute timer stops the worker if the client disconnects. The command refuses to take over a running smoke worker.

### SSH alternative

Use a machine with a private SSH route. Keep this tunnel open and forward only the client port.

```bash
ip=$(az vm show -g "$RG" -n "$VM" --show-details --query privateIps -o tsv)
host="nativelinkadmin@$ip"
ssh "$host" 'sudo cloud-init status --wait && systemctl is-active nativelink@server'
ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:50051:127.0.0.1:50051 "$host"
```

In the other terminal, use the same `host` value and stop the worker on exit.

```bash
(
  set -e
  trap 'ssh "$host" sudo systemctl stop nativelink@smoke' EXIT
  ssh "$host" sudo systemctl start nativelink@smoke
  ./smoke.sh
)
```

With the worker stopped, the tunnel still supports `--remote_cache=grpc://127.0.0.1:50051`.
