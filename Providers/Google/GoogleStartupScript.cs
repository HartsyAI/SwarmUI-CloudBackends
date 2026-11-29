using System.Text.RegularExpressions;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary>The boot script for a Compute Engine GPU VM, plus the name and value checks the VM's settings need.
/// The script is fixed text: the VM's image, port, worker config, model bucket and model disk are read from instance metadata at boot, never pasted into the script, so nothing user-supplied can reach a shell.</summary>
public static class GoogleStartupScript
{
    /// <summary>Metadata key holding the worker image to run.</summary>
    public const string ImageKey = "swarmui-image";

    /// <summary>Metadata key holding the port the worker listens on.</summary>
    public const string PortKey = "swarmui-port";

    /// <summary>Metadata key holding the encoded <c>SWARMUI_WORKER_CONFIG</c> value.</summary>
    public const string ConfigKey = "swarmui-worker-config";

    /// <summary>Metadata key holding the Cloud Storage bucket with the models. Absent when models are not in a bucket.</summary>
    public const string BucketKey = "swarmui-model-bucket";

    /// <summary>Metadata key holding the device name of the attached model disk. Absent when there is no model disk.</summary>
    public const string ModelDiskKey = "swarmui-model-disk";

    /// <summary>Device name given to the model disk. The VM sees it at <c>/dev/disk/by-id/google-&lt;name&gt;</c>.</summary>
    public const string ModelDeviceName = "swarmui-models";

    /// <summary>Metadata key that holds the boot script itself.</summary>
    public const string ScriptKey = "startup-script";

    /// <summary>Runs on every boot, so a stopped VM comes back with its worker running. Installs Docker and the NVIDIA container toolkit only when they are missing.
    /// Models come from a persistent disk (formatted on first use, seeded once from the bucket when both are set) or, without a disk, from the bucket mounted read-only, then the worker runs in standalone mode.
    /// Not yet run on a real VM: the Phase 2 live test is the first real run of this script.
    /// TODO(https): the gateway speaks plain HTTP. The worker already serves TLS from SWARMUI_TLS_CERT and SWARMUI_TLS_KEY; generate a per-VM certificate here and pin it on the client.</summary>
    public const string Script = """
#!/bin/bash
# SwarmUI Cloud Backends, Google Compute Engine GPU VM. Runs on every boot.
# Settings come from instance metadata, so this script is the same for every VM.
set -euo pipefail

MD="http://metadata.google.internal/computeMetadata/v1/instance/attributes"
attr() { curl -fsS -H "Metadata-Flavor: Google" "$MD/$1"; }

IMAGE="$(attr swarmui-image)"
PORT="$(attr swarmui-port)"
CONFIG="$(attr swarmui-worker-config)"
BUCKET="$(attr swarmui-model-bucket 2>/dev/null || true)"
MODEL_DISK="$(attr swarmui-model-disk 2>/dev/null || true)"

# The Deep Learning VM image ships the NVIDIA driver. Wait until the GPU answers.
until nvidia-smi >/dev/null 2>&1; do sleep 5; done

if ! command -v docker >/dev/null 2>&1; then
  apt-get update
  apt-get install -y docker.io
fi
if ! dpkg -s nvidia-container-toolkit >/dev/null 2>&1; then
  curl -fsSL https://nvidia.github.io/libnvidia-container/gpgkey | gpg --dearmor -o /usr/share/keyrings/nvidia-container-toolkit.gpg
  curl -fsSL https://nvidia.github.io/libnvidia-container/stable/deb/nvidia-container-toolkit.list \
    | sed 's#deb https://#deb [signed-by=/usr/share/keyrings/nvidia-container-toolkit.gpg] https://#g' \
    > /etc/apt/sources.list.d/nvidia-container-toolkit.list
  apt-get update
  apt-get install -y nvidia-container-toolkit
  nvidia-ctk runtime configure --runtime=docker
  systemctl restart docker
fi

MODELS=/mnt/models
BUCKET_MNT=/mnt/model-bucket
VOLUME=""
MODEL_ROOT_IN_CONTAINER=""

install_gcsfuse() {
  if ! command -v gcsfuse >/dev/null 2>&1; then
    echo "deb [signed-by=/usr/share/keyrings/cloud.google.gpg] https://packages.cloud.google.com/apt gcsfuse-$(lsb_release -cs) main" > /etc/apt/sources.list.d/gcsfuse.list
    curl -fsSL https://packages.cloud.google.com/apt/doc/apt-key.gpg | gpg --dearmor -o /usr/share/keyrings/cloud.google.gpg
    apt-get update
    apt-get install -y gcsfuse
  fi
}

mkdir -p "$MODELS"
if [ -n "$MODEL_DISK" ]; then
  # Persistent model disk: formatted once, kept when the VM is deleted, writable by the worker.
  DEV="/dev/disk/by-id/google-$MODEL_DISK"
  # The disk can still be attaching when the VM boots. Wait for its device link.
  for _ in $(seq 1 60); do
    [ -e "$DEV" ] && break
    sleep 2
  done
  if [ ! -e "$DEV" ]; then
    echo "model disk device $DEV did not appear" >&2
    exit 1
  fi
  if ! blkid "$DEV" >/dev/null 2>&1; then
    mkfs.ext4 -m 0 -F "$DEV"
  fi
  if ! mountpoint -q "$MODELS"; then
    mount -o defaults "$DEV" "$MODELS"
  fi
  chown 10001:10001 "$MODELS"
  if [ -n "$BUCKET" ] && [ ! -f "$MODELS/.seeded" ]; then
    # First boot only: copy the bucket's models onto the disk.
    install_gcsfuse
    mkdir -p "$BUCKET_MNT"
    gcsfuse --implicit-dirs --read-only "$BUCKET" "$BUCKET_MNT"
    cp -r "$BUCKET_MNT/." "$MODELS/"
    fusermount -u "$BUCKET_MNT"
    chown -R 10001:10001 "$MODELS"
    touch "$MODELS/.seeded"
  fi
  VOLUME="$MODELS:/models"
elif [ -n "$BUCKET" ]; then
  install_gcsfuse
  if ! mountpoint -q "$MODELS"; then
    gcsfuse --implicit-dirs --read-only -o allow_other "$BUCKET" "$MODELS"
  fi
  VOLUME="$MODELS:/models:ro"
fi

if [ -n "$VOLUME" ]; then
  # The same layouts the worker entrypoints accept: SwarmUI/Models, then Models, then the root.
  ROOT="$MODELS"
  if [ -d "$MODELS/SwarmUI/Models" ]; then
    ROOT="$MODELS/SwarmUI/Models"
  elif [ -d "$MODELS/Models" ]; then
    ROOT="$MODELS/Models"
  fi
  MODEL_ROOT_IN_CONTAINER="/models${ROOT#"$MODELS"}"
fi

docker pull "$IMAGE"
docker rm -f swarmui-worker >/dev/null 2>&1 || true
ARGS=(-d --name swarmui-worker --restart unless-stopped --gpus all -p "$PORT:$PORT" -e "SWARMUI_WORKER_CONFIG=$CONFIG")
if [ -n "$VOLUME" ]; then
  ARGS+=(-v "$VOLUME" -e "SWARMUI_MODEL_ROOT=$MODEL_ROOT_IN_CONTAINER")
fi
docker run "${ARGS[@]}" "$IMAGE"
""";

    /// <summary>A Compute Engine instance name: lowercase letters, digits and hyphens, starting with a letter, at most 63 characters, not ending in a hyphen.</summary>
    /// <param name="raw">Name to make safe, such as the card's unique name for a user.</param>
    internal static string SafeName(string raw)
    {
        string name = Regex.Replace((raw ?? "").ToLowerInvariant(), "[^a-z0-9-]", "-");
        name = Regex.Replace(name, "-+", "-").Trim('-');
        if (name.Length == 0)
        {
            name = "swarmui-instance";
        }
        else if (!char.IsLetter(name[0]))
        {
            name = "swarmui-" + name;
        }
        if (name.Length > 63)
        {
            name = name[..63];
        }
        return name.TrimEnd('-');
    }

    /// <summary>True for a Cloud Storage bucket name, which is what the model bucket setting must be.</summary>
    /// <param name="bucket">Bucket name to check.</param>
    internal static bool IsValidBucket(string bucket)
    {
        return Regex.IsMatch(bucket ?? "", "^[a-z0-9][a-z0-9._-]{1,61}[a-z0-9]$");
    }

    /// <summary>True for a Docker image reference made of the characters a registry path allows, so it can go into metadata and the boot script safely.</summary>
    /// <param name="image">Image reference to check, for example <c>kalebbroo/swarmui-worker-base:edge-hartsyinference</c>.</param>
    internal static bool IsValidImage(string image)
    {
        return Regex.IsMatch(image ?? "", "^[A-Za-z0-9][A-Za-z0-9._/:@-]*$");
    }
}
