# Private NativeLink service on Azure

[main.bicep](main.bicep) creates one ARM64 Ubuntu VM, a private NIC and a network security group. Bazel runs on the client. [NativeLink 1.9.0](https://github.com/TraceMachina/nativelink/releases/tag/v1.9.0) serves the action cache, content store and scheduler. No SDK workers start with the VM.

The client API (50051) and worker registration (50061) listen on loopback. Use SSH forwarding from trusted machines. Anyone with access to the client API can write cache entries and submit arbitrary commands to connected workers. Use a dedicated VM and trusted builds only. The smoke worker runs as a separate user on the same VM and provides no isolation between actions.

## Preview and deploy

Run from this directory in Bash with Azure CLI and Bicep. Use an existing resource group and subnet with outbound HTTPS to GitHub releases and a private SSH route from your machine. Set `RG`, `REGION`, `SUBNET_ID`, `SSH_CIDR` (a narrow administrator source range) and `PUBLIC_KEY_FILE`. Check regional ARM64 capacity and choose an exact image version for `IMAGE_VERSION`.

```bash
az vm image list --location "$REGION" --publisher Canonical --offer ubuntu-24_04-lts \
  --sku server-arm64 --all --query "[?offer=='ubuntu-24_04-lts' && sku=='server-arm64'].version" -o tsv
```

```bash
deployment=(
  --resource-group "$RG" --template-file main.bicep --name nativelink
  --parameters @main.parameters.json location="$REGION" subnetId="$SUBNET_ID"
  sshSourceCidr="$SSH_CIDR" sshPublicKey="$(cat "$PUBLIC_KEY_FILE")"
  ubuntuImageVersion="$IMAGE_VERSION"
)
az deployment group what-if "${deployment[@]}"
```

Review the changes before creating billable resources. The deployment finishes independently of cloud-init. Wait for SSH to become available.

```bash
ip=$(az deployment group create "${deployment[@]}" --query properties.outputs.privateIp.value -o tsv)
host="nativelinkadmin@$ip"
ssh "$host" 'sudo cloud-init status --wait && systemctl is-active nativelink@server'
```

[Bootstrap](bootstrap.sh) runs on first boot and verifies the release SHA-256. Use a new `environmentName` to create a replacement when changing first-boot data. The OS disk holds up to 64 GiB of CAS and 1 GiB of action cache by eviction policy. Deallocation retains the disk and its charges. Deleting the VM removes the disk, cache and NIC. Delete the NSG separately.

## Verify execution and reuse

Keep the following tunnel open in a separate terminal with the same `host` value. Forward only the client port.

```bash
ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:50051:127.0.0.1:50051 "$host"
```

Run the probe with Bazelisk and jq. It forces a remote Linux ARM64 action, then requires a cache hit from a fresh output base and compares the bytes. The temporary worker advertises `rules-msbuild-worker=smoke` and has no SDK toolchain. Stop it before using the service for other builds.

```bash
(
  set -e
  trap 'ssh "$host" sudo systemctl stop nativelink@smoke' EXIT
  ssh "$host" sudo systemctl start nativelink@smoke
  ./smoke.sh
)
```

With the worker stopped, the tunnel still supports `--remote_cache=grpc://127.0.0.1:50051`. Configure a matching worker before enabling `--remote_executor` for other workloads.
