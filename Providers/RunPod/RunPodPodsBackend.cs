using Hartsy.Extensions.CloudBackends.Core;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Providers.RunPod;

/// <summary>Backend for RunPod on-demand GPU pods. It only gets a pod running with SwarmUI on it; <see cref="CloudInstanceBackendBase"/> then attaches to the pod's URL as a Swarm backend, which handles models, sessions and generation.</summary>
public class RunPodPodsBackend : CloudInstanceBackendBase
{
    /// <summary>Settings copied in from the card's RunPod GPU Pods section; the card's <see cref="CloudBackendsBackend.Settings"/> documents them.</summary>
    public class Settings : InstanceSettings
    {
        /// <summary>Existing pod to use, or blank to find or create one by <see cref="PodName"/>.</summary>
        public string PodId = "";

        /// <summary>Port SwarmUI listens on inside the pod, exposed as http so RunPod's proxy fronts it.</summary>
        public int SwarmUIPort = 7801;

        /// <summary>If true, releasing a pod this card found or created (Stop, a failsafe, or shutdown) terminates it; if false it is only stopped, so it can resume. A pod named in <see cref="PodId"/> is the user's own and is only ever stopped.</summary>
        public bool DeleteOnStop = true;

        /// <summary>Name for created pods, used to find the pod again. Always set by the card, unique per backend and user.</summary>
        public string PodName = "";

        /// <summary>Docker image for created pods. Ignored when <see cref="TemplateId"/> is set.</summary>
        public string ImageName = "";

        /// <summary>RunPod template to create pods from instead of an image.</summary>
        public string TemplateId = "";

        /// <summary>GPU type for created pods, or blank for the cheapest available.</summary>
        public string GpuTypeId = "";

        /// <summary>GPUs per created pod.</summary>
        public int GpuCount = 1;

        /// <summary>Container disk size in GB.</summary>
        public int ContainerDiskGb = 50;

        /// <summary>Network volume to attach.</summary>
        public string NetworkVolumeId = "";

        /// <summary>Where the volume is mounted inside the pod.</summary>
        public string VolumeMountPath = "/runpod-volume";

        /// <summary>Pod volume size in GB, used only without a network volume.</summary>
        public int VolumeGb = 0;

        /// <summary>SECURE or COMMUNITY.</summary>
        public string CloudType = "SECURE";

        /// <summary>Data center for created pods, used only without a network volume.</summary>
        public string DataCenterId = "";

        /// <summary>Worker token of a pod the user created, or blank to let this backend make one.</summary>
        [ValueIsSecret]
        public string WorkerToken = "";
    }

    /// <inheritdoc/>
    public override InstanceSettings InstanceConfig => (Settings)SettingsRaw;

    /// <summary>This backend's settings, typed.</summary>
    Settings PodConfig => (Settings)SettingsRaw;

    /// <inheritdoc/>
    protected override ICloudInstanceProvider CreateProvider(string apiKey)
    {
        return new RunPodPodsProvider(apiKey, PodConfig, PersistedInstanceId, WorkerToken);
    }

    /// <inheritdoc/>
    protected override string GetApiKey(User user)
    {
        return CloudAccess.RequireApiKey(user, "runpod_api", "RunPod");
    }

    /// <inheritdoc/>
    public override void CheckPermission(Session session)
    {
        CloudAccess.RequirePermission(session, CloudBackends.PermUseRunPodPods, "RunPod GPU Pod");
    }

    /// <inheritdoc/>
    protected override void CheckRequiredConfig()
    {
        Settings config = PodConfig;
        if (string.IsNullOrWhiteSpace(config.PodId)
            && string.IsNullOrWhiteSpace(config.ImageName)
            && string.IsNullOrWhiteSpace(config.TemplateId))
        {
            throw new SwarmReadableErrorException("Nothing to start. Set 'PodId' to use an existing pod, or set an 'ImageName' (or 'TemplateId') so a pod can be created.");
        }
    }

    /// <inheritdoc/>
    protected override string ExistingWorkerToken => PodConfig.WorkerToken;
}
