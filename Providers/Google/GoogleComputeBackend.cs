using Hartsy.Extensions.CloudBackends.Core;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary>Backend for Google Compute Engine GPU VMs. It only gets a VM running with SwarmUI's worker on it; <see cref="CloudInstanceBackendBase"/> then attaches to its URL as a Swarm backend, which handles models, sessions and generation.</summary>
public class GoogleComputeBackend : CloudInstanceBackendBase
{
    /// <summary>Settings copied in from the card's Google Compute Engine section; the card's <see cref="CloudBackendsBackend.Settings"/> documents them.</summary>
    public class Settings : InstanceSettings
    {
        /// <summary>Existing VM to use, as <c>zone/name</c>, or blank to find or create one by <see cref="InstanceName"/>.</summary>
        public string InstanceId = "";

        /// <summary>Name for created VMs, used to find the VM again. Set by the card, unique per backend and user, and made safe for Compute Engine when used.</summary>
        public string InstanceName = "";

        /// <summary>If true, releasing a VM this card found or created (Stop, a failsafe, or shutdown) deletes it with its boot disk; if false it is only stopped. A VM named in <see cref="InstanceId"/> is the user's own and is only ever stopped.</summary>
        public bool DeleteOnStop = true;

        /// <summary>Worker image the VM runs. Defaults to the Hartsy worker, HartsyInference.</summary>
        public string Image = CloudBackendTypes.DefaultGoogleImage;

        /// <summary>Region to create the VM in, for example <c>us-central1</c>.</summary>
        public string Region = "us-central1";

        /// <summary>Zone to create the VM in, or blank to use the first zone in the region with free capacity for the GPU.</summary>
        public string Zone = "";

        /// <summary>Curated GPU machine type, for example <c>g2-standard-8</c> (one L4).</summary>
        public string MachineType = "g2-standard-8";

        /// <summary>Use a Spot VM: much cheaper, but Google can reclaim it at any time, which stops it.</summary>
        public bool Spot = false;

        /// <summary>Boot disk size in GB. It holds the worker image, so it must be well above the image size.</summary>
        public int BootDiskGb = 100;

        /// <summary>Source image for the boot disk. The default is Google's Deep Learning VM image with the NVIDIA 580 driver.</summary>
        public string BootImage = "projects/deeplearning-platform-release/global/images/family/common-cu129-ubuntu-2404-nvidia-580";

        /// <summary>Cloud Storage bucket with the models, mounted read-only on the VM. Blank to use the worker image's own models.</summary>
        public string ModelBucket = "";

        /// <summary>Name of a persistent disk for models, kept when the VM is deleted. Created on first start, in one zone, which pins the VM to that zone. Blank for no model disk.</summary>
        public string ModelDiskName = "";

        /// <summary>Size of the model disk when it is created, in GB.</summary>
        public int ModelDiskGb = 200;

        /// <summary>Source CIDR ranges allowed to reach the worker port, comma separated. The worker token travels over plain HTTP, so narrow this to your own IP when you can.</summary>
        public string AllowedSourceRanges = "0.0.0.0/0";

        /// <summary>Port SwarmUI's worker listens on inside the VM.</summary>
        public int SwarmUIPort = 7801;

        /// <summary>Worker token of a VM the user created, or blank to let this backend make one.</summary>
        [ValueIsSecret]
        public string WorkerToken = "";
    }

    /// <inheritdoc/>
    public override InstanceSettings InstanceConfig => (Settings)SettingsRaw;

    /// <summary>This backend's settings, typed.</summary>
    Settings GceConfig => (Settings)SettingsRaw;

    /// <inheritdoc/>
    protected override ICloudInstanceProvider CreateProvider(string apiKey)
    {
        return new GoogleComputeProvider(apiKey, GceConfig, PersistedInstanceId, WorkerToken);
    }

    /// <inheritdoc/>
    protected override string GetApiKey(User user)
    {
        return CloudAccess.RequireApiKey(user, "gcloud_api", "Google Cloud");
    }

    /// <inheritdoc/>
    public override void CheckPermission(Session session)
    {
        CloudAccess.RequirePermission(session, CloudBackends.PermUseGoogleCompute, "Google Compute Engine");
    }

    /// <inheritdoc/>
    protected override void CheckRequiredConfig()
    {
        Settings config = GceConfig;
        if (!string.IsNullOrWhiteSpace(config.InstanceId) && !GoogleComputeProvider.TrySplitKey(config.InstanceId, out _))
        {
            throw new SwarmReadableErrorException($"Instance '{config.InstanceId}' must look like zone/name, such as us-central1-a/swarmui-worker.");
        }
        if (!GoogleComputeApi.IsValidRegion(config.Region))
        {
            throw new SwarmReadableErrorException($"Region '{config.Region}' is not a Google Cloud region. Use a name such as us-central1.");
        }
        if (!string.IsNullOrWhiteSpace(config.Zone) && !config.Zone.StartsWith(config.Region + "-", StringComparison.Ordinal))
        {
            throw new SwarmReadableErrorException($"Zone '{config.Zone}' is not in region '{config.Region}'.");
        }
        if (string.IsNullOrWhiteSpace(config.InstanceId) && GoogleComputeApi.FindMachine(config.MachineType) is null)
        {
            throw new SwarmReadableErrorException($"Machine type '{config.MachineType}' is not one of the GPU machines the card offers.");
        }
        if (!string.IsNullOrWhiteSpace(config.ModelDiskName) && GoogleStartupScript.SafeName(config.ModelDiskName.Trim()) != config.ModelDiskName.Trim())
        {
            throw new SwarmReadableErrorException($"Model disk name '{config.ModelDiskName}' must use lowercase letters, digits and hyphens, start with a letter, and be at most 63 characters.");
        }
        if (!string.IsNullOrWhiteSpace(config.ModelBucket) && !GoogleStartupScript.IsValidBucket(config.ModelBucket))
        {
            throw new SwarmReadableErrorException($"Model bucket '{config.ModelBucket}' is not a valid Cloud Storage bucket name.");
        }
        if (!GoogleStartupScript.IsValidImage(config.Image))
        {
            throw new SwarmReadableErrorException($"Worker image '{config.Image}' is not a valid Docker image name.");
        }
    }

    /// <inheritdoc/>
    protected override string ExistingWorkerToken => GceConfig.WorkerToken;
}
