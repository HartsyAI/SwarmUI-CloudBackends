using FreneticUtilities.FreneticDataSyntax;
using Hartsy.Extensions.CloudBackends.Providers.Google;
using Hartsy.Extensions.CloudBackends.Providers.RunPod;
using Hartsy.Extensions.CloudBackends.Providers.VastAI;
using SwarmUI.Backends;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Builds the hidden <see cref="BackendHandler.BackendType"/> records for the provider child backends (RunPod Serverless, RunPod GPU Pods, Vast.ai Serverless, Vast.ai Instances) without registering them,
/// so they never appear in "Add new backend" or the BackendType parameter. <see cref="CloudBackendsBackend"/> creates them as nonreal children through <see cref="BackendHandler.AddNewNonrealBackend"/>.</summary>
public static class CloudBackendTypes
{
    /// <summary>Default worker image for RunPod pods: the Hartsy RunPod worker, pinned to the release this version was tested with.</summary>
    public const string DefaultRunPodImage = "kalebbroo/swarmui-worker-runpod:2.0.0-hartsyinference";

    /// <summary>Default worker image for Vast.ai instances: the Hartsy Vast.ai worker, pinned to the release this version was tested with.</summary>
    public const string DefaultVastImage = "kalebbroo/swarmui-worker-vast:1.0.0-hartsyinference";

    /// <summary>Default worker image for Google Compute Engine VMs: the Hartsy worker base, HartsyInference. Pinned to an edge build until a versioned tag is published.</summary>
    public const string DefaultGoogleImage = "kalebbroo/swarmui-worker-base:edge-hartsyinference";

    /// <summary>The Hartsy worker images the card suggests for each instance section's image field.</summary>
    public static readonly Dictionary<string, (string Image, string Label)[]> WorkerImages = new()
    {
        ["RunPodPods_"] = [(DefaultRunPodImage, "Hartsy worker, HartsyInference (needs a CUDA 13 GPU host)"), ("kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", "Hartsy worker, ComfyUI")],
        ["VastAIInstance_"] = [(DefaultVastImage, "Hartsy worker, HartsyInference (needs a CUDA 13 GPU host)"), ("kalebbroo/swarmui-worker-vast:1.0.0-comfyui", "Hartsy worker, ComfyUI")],
        ["GoogleCompute_"] = [(DefaultGoogleImage, "Hartsy worker, HartsyInference (needs a CUDA 13 driver)")],
        ["GoogleCloudRun_"] = [(DefaultGoogleImage, "Hartsy worker, HartsyInference (needs a CUDA 13 driver)")]
    };

    /// <summary>True for worker images whose backend needs a CUDA 13 driver: HartsyInference's GPU kernels are PTX 9.0.</summary>
    public static bool NeedsCuda13(string image)
    {
        return image?.Contains("hartsyinference", StringComparison.OrdinalIgnoreCase) ?? false;
    }

    /// <summary>Hidden type record for the RunPod Serverless child backend.</summary>
    public static readonly BackendHandler.BackendType RunPodServerless = BuildHidden<RunPodServerlessBackend>("runpod_serverless_hidden", "RunPod Serverless");

    /// <summary>Hidden type record for the RunPod GPU Pods child backend.</summary>
    public static readonly BackendHandler.BackendType RunPodPods = BuildHidden<RunPodPodsBackend>("runpod_pods_hidden", "RunPod GPU Pods");

    /// <summary>Hidden type record for the Vast.ai Serverless child backend.</summary>
    public static readonly BackendHandler.BackendType VastAI = BuildHidden<VastAIBackend>("vastai_serverless_hidden", "Vast.ai Serverless");

    /// <summary>Hidden type record for the Vast.ai Instances child backend.</summary>
    public static readonly BackendHandler.BackendType VastAIInstance = BuildHidden<VastAIInstanceBackend>("vastai_instance_hidden", "Vast.ai Instances");

    /// <summary>Hidden type record for the Google Compute Engine GPU VM child backend.</summary>
    public static readonly BackendHandler.BackendType GoogleCompute = BuildHidden<GoogleComputeBackend>("googlecompute_instance_hidden", "Google Compute Engine");

    /// <summary>Hidden type record for the Google Cloud Run GPU service child backend.</summary>
    public static readonly BackendHandler.BackendType GoogleCloudRun = BuildHidden<GoogleCloudRunBackend>("googlecloudrun_instance_hidden", "Google Cloud Run");

    /// <summary>Type record for the owner-gated swarm backend attached to a started cloud instance (see <see cref="OwnerBoundSwarmBackend"/>).</summary>
    public static readonly BackendHandler.BackendType OwnerBoundSwarm = BuildHidden<OwnerBoundSwarmBackend>("cloudbackends_owner_swarm_hidden", "Cloud Instance Swarm");

    /// <summary>Builds a type record for internal use, mirroring <see cref="BackendHandler.RegisterBackendType"/> without adding it to the public registry.
    /// The settings class is searched on base types too, since a subclass of a core backend (<see cref="OwnerBoundSwarmBackend"/>) inherits its settings class and GetNestedTypes never returns inherited types.</summary>
    static BackendHandler.BackendType BuildHidden<T>(string id, string name) where T : AbstractBackend
    {
        Type settingsType = null;
        for (Type t = typeof(T); t is not null && settingsType is null; t = t.BaseType)
        {
            settingsType = t.GetNestedTypes().FirstOrDefault(n => n.IsSubclassOf(typeof(AutoConfiguration)));
        }
        AutoConfiguration.Internal.AutoConfigData settingsInternal = (Activator.CreateInstance(settingsType) as AutoConfiguration).InternalData.SharedData;
        return new(id, name, $"{name} (internal, managed by Cloud Backends)", settingsType, settingsInternal, typeof(T), NetDescription: null, CanLoadFast: true);
    }
}
