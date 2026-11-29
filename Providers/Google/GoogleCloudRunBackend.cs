using Hartsy.Extensions.CloudBackends.Core;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary>Backend for Google Cloud Run GPU services. It only gets a service running with SwarmUI's worker on it; <see cref="CloudInstanceBackendBase"/> then attaches to its URL as a Swarm backend, which handles models, sessions and generation.</summary>
public class GoogleCloudRunBackend : CloudInstanceBackendBase
{
    /// <summary>Settings copied in from the card's Google Cloud Run section; the card's <see cref="CloudBackendsBackend.Settings"/> documents them.</summary>
    public class Settings : InstanceSettings
    {
        /// <summary>Name for the service, used to find it again. Set by the card, unique per backend and user, and made safe for Cloud Run when used.</summary>
        public string InstanceName = "";

        /// <summary>Worker image the service runs. Defaults to the Hartsy worker, HartsyInference.</summary>
        public string Image = CloudBackendTypes.DefaultGoogleImage;

        /// <summary>Region for the service, for example <c>us-central1</c>.</summary>
        public string Region = "us-central1";

        /// <summary>GPU to attach, <c>nvidia-l4</c> or <c>nvidia-rtx-pro-6000</c>.</summary>
        public string GpuType = "nvidia-l4";

        /// <summary>vCPUs for the instance. Cloud Run needs at least 4 for an L4 and 20 for an RTX PRO 6000.</summary>
        public int Cpu = 8;

        /// <summary>Memory for the instance, in GB. Cloud Run needs at least 16 for an L4 and 80 for an RTX PRO 6000.</summary>
        public int MemoryGi = 32;

        /// <summary>Cloud Storage bucket with the models, mounted read-only at /models. Blank to use the models inside the worker image.</summary>
        public string ModelBucket = "";

        /// <summary>Port SwarmUI's worker listens on inside the container.</summary>
        public int SwarmUIPort = 7801;

        /// <summary>Whether the GPU runs with zonal redundancy. Off is cheaper and Google grants its quota more readily; on keeps the GPU available across a zone failure.</summary>
        public bool ZonalRedundancy = false;

        /// <summary>Worker token of a service the user created, or blank to let this backend make one.</summary>
        [ValueIsSecret]
        public string WorkerToken = "";
    }

    /// <summary>GPUs this backend offers, with the minimum vCPU and memory Cloud Run requires for each.</summary>
    public static readonly (string GpuType, int MinCpu, int MinMemoryGi)[] GpuTypes =
    [
        ("nvidia-l4", 4, 16),
        ("nvidia-rtx-pro-6000", 20, 80)
    ];

    /// <inheritdoc/>
    public override InstanceSettings InstanceConfig => (Settings)SettingsRaw;

    /// <summary>This backend's settings, typed.</summary>
    Settings RunConfig => (Settings)SettingsRaw;

    /// <inheritdoc/>
    protected override ICloudInstanceProvider CreateProvider(string apiKey)
    {
        return new GoogleCloudRunProvider(apiKey, RunConfig, PersistedInstanceId, WorkerToken);
    }

    /// <inheritdoc/>
    protected override string GetApiKey(User user)
    {
        return CloudAccess.RequireApiKey(user, "gcloud_api", "Google Cloud");
    }

    /// <inheritdoc/>
    public override void CheckPermission(Session session)
    {
        CloudAccess.RequirePermission(session, CloudBackends.PermUseGoogleCloudRun, "Google Cloud Run");
    }

    /// <inheritdoc/>
    protected override void CheckRequiredConfig()
    {
        Settings config = RunConfig;
        if (!GoogleComputeApi.IsValidRegion(config.Region))
        {
            throw new SwarmReadableErrorException($"Region '{config.Region}' is not a Google Cloud region. Use a name such as us-central1.");
        }
        (string GpuType, int MinCpu, int MinMemoryGi) gpu = Array.Find(GpuTypes, g => g.GpuType == config.GpuType);
        if (gpu.GpuType is null)
        {
            throw new SwarmReadableErrorException($"GPU '{config.GpuType}' is not one Cloud Run offers here. Choose nvidia-l4 or nvidia-rtx-pro-6000.");
        }
        if (config.Cpu < gpu.MinCpu || config.MemoryGi < gpu.MinMemoryGi)
        {
            throw new SwarmReadableErrorException($"Cloud Run needs at least {gpu.MinCpu} vCPU and {gpu.MinMemoryGi} GB for {gpu.GpuType}. The card has {config.Cpu} vCPU and {config.MemoryGi} GB.");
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
    protected override string ExistingWorkerToken => RunConfig.WorkerToken;
}
