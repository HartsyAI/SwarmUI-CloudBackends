using FreneticUtilities.FreneticDataSyntax;
using FreneticUtilities.FreneticExtensions;
using Hartsy.Extensions.CloudBackends.Providers.Google;
using Hartsy.Extensions.CloudBackends.Providers.RunPod;
using Hartsy.Extensions.CloudBackends.Providers.VastAI;
using SwarmUI.Accounts;
using SwarmUI.Backends;
using SwarmUI.Core;
using SwarmUI.DataHolders;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>The single user-facing "Cloud Backends" entry. Never generates itself: each user gets hidden (nonreal) children, one
/// per enabled provider section, created on demand on that user's own API key. Shutdown (including a settings edit) tears
/// them all down; users get fresh ones on next use.</summary>
public class CloudBackendsBackend : AbstractT2IBackend
{
    /// <summary>Every setting the card shows. The card's script groups them into one section per provider by prefix, gives them plain labels, and moves the fields in <see cref="AdvancedFields"/> into a collapsed Advanced group.
    /// Each child backend gets its section's values copied in by name (see <see cref="BuildChildSettings"/>). The Vast.ai Instances prefix is VastAIInstance_ because VastAI_ belongs to the Serverless section.</summary>
    public class Settings : AutoConfiguration
    {
        [ConfigComment("Turn RunPod Serverless on or off.")]
        public bool RunPodServerless_Enabled = false;
        [SuggestionPlaceholder(Text = "pick an endpoint, or paste its ID")]
        [ConfigComment("Your RunPod serverless endpoint.\nPick it from the list (filled from your RunPod account once your API key is saved),\nor paste the endpoint ID from RunPod's Serverless page.")]
        public string RunPodServerless_EndpointId = "";
        [ManualSettingsOptions(Vals = ["1", "2", "3", "4", "5", "6", "8", "10"])]
        [ConfigComment("Most workers SwarmUI may run at once.\nWhen every running worker is busy, another one starts, up to this many.\nThe endpoint's own Max Workers must be at least this high.")]
        public int RunPodServerless_MaxWorkers = 1;
        [ManualSettingsOptions(Vals = ["30", "60", "120", "300", "600", "900", "1800"], ManualNames = ["30 seconds", "1 minute", "2 minutes", "5 minutes", "10 minutes", "15 minutes", "30 minutes"])]
        [ConfigComment("How long a worker waits with nothing to do before it shuts down.\nShorter costs less; longer avoids waiting for a new worker between bursts.")]
        public int RunPodServerless_IdleSeconds = 120;
        [ManualSettingsOptions(Vals = ["300", "600", "900", "1200", "1800"], ManualNames = ["5 minutes", "10 minutes", "15 minutes", "20 minutes", "30 minutes"])]
        [ConfigComment("How long to wait for a worker to start before giving up.\nRaise it if a new or large worker image takes long to download.")]
        public int RunPodServerless_StartupTimeoutSec = 900;

        [ConfigComment("Turn RunPod GPU Pods on or off.")]
        public bool RunPodPods_Enabled = false;
        [SuggestionPlaceholder(Text = "leave blank to create one")]
        [ConfigComment("Which pod to use.\nLeave on '(create one for me)' and Start Pod creates a pod, and finds it again next time.\nOr pick a pod you already made (it must run the Hartsy RunPod worker, see Worker Token).")]
        public string RunPodPods_PodId = "";
        [ConfigComment("Only for a pod you made yourself (shown once you pick one under Pod): the worker token in its worker config.\nThe card makes its own token for pods it creates. Hidden once saved.")]
        [ValueIsSecret]
        public string RunPodPods_WorkerToken = "";
        [ConfigComment("What Stop Pod does.\nOn: deletes a pod the card created. Your models stay on the network volume, and the next Start makes a fresh pod.\nA pod you picked yourself is only ever paused. Off: pauses the pod. RunPod clears its container disk anyway, and a paused pod can come back without a GPU.")]
        public bool RunPodPods_DeleteOnStop = true;
        [SuggestionPlaceholder(Text = "pick an image, or type your own")]
        [ConfigComment("The Docker image the pod runs.\nUse the Hartsy RunPod worker: pick the ComfyUI or HartsyInference version from the list.\nIgnored when a Template is set (under Advanced).")]
        public string RunPodPods_ImageName = CloudBackendTypes.DefaultRunPodImage;
        [SuggestionPlaceholder(Text = "pick a GPU, or leave blank for cheapest available")]
        [ConfigComment("The GPU to rent, with its VRAM, price per hour and stock.\n'(cheapest available)' takes the cheapest GPU that's free when you press Start.\nPick 16 GB of VRAM or more; 24 GB for large models like Flux.")]
        public string RunPodPods_GpuTypeId = "";
        [ManualSettingsOptions(Vals = ["20", "30", "50", "75", "100", "150", "200"], ManualNames = ["20 GB", "30 GB", "50 GB", "75 GB", "100 GB", "150 GB", "200 GB"])]
        [ConfigComment("Size of the pod's own disk. It holds the worker image, so it must be well above the image size:\n30 GB or more for the ComfyUI image, 20 GB for HartsyInference. It's wiped when the pod stops.")]
        public int RunPodPods_ContainerDiskGb = 50;
        [SuggestionPlaceholder(Text = "network volume id")]
        [ConfigComment("The network volume with your models. It survives the pod being deleted.\nThe pod is created in the volume's data center.")]
        public string RunPodPods_NetworkVolumeId = "";
        [ManualSettingsOptions(Vals = ["SECURE", "COMMUNITY"], ManualNames = ["Secure Cloud", "Community Cloud"])]
        [ConfigComment("Which RunPod cloud to rent from. Secure Cloud is more reliable; Community Cloud is cheaper.\nThe GPU list shows the prices for the cloud picked here.")]
        public string RunPodPods_CloudType = "SECURE";
        [SuggestionPlaceholder(Text = "leave blank to let RunPod choose")]
        [ConfigComment("Restrict new pods to one data center.\nOnly used without a network volume, since the volume decides the data center.")]
        public string RunPodPods_DataCenterId = "";
        [ManualSettingsOptions(Vals = ["0", "30", "60", "120", "240", "480", "720", "1440"], ManualNames = ["Off", "30 minutes", "1 hour", "2 hours", "4 hours", "8 hours", "12 hours", "24 hours"])]
        [ConfigComment("Safety stop: stops the pod after it has run this long, in case you forget it.")]
        public int RunPodPods_MaxRuntimeMinutes = 240;
        [ManualSettingsOptions(Vals = ["0", "1", "2", "5", "10", "20", "50", "100"], ManualNames = ["Off", "$1", "$2", "$5", "$10", "$20", "$50", "$100"])]
        [ConfigComment("Safety stop: stops the pod once it has cost about this much (price per hour times time running).")]
        public double RunPodPods_MaxSpendUsd = 10;
        [SuggestionPlaceholder(Text = "RunPod template id")]
        [ConfigComment("Create the pod from one of your RunPod pod templates instead of the image above.\nThe template must run the Hartsy RunPod worker.")]
        public string RunPodPods_TemplateId = "";
        [ManualSettingsOptions(Vals = ["1", "2", "4", "8"])]
        [ConfigComment("GPUs per pod. The Hartsy worker uses one GPU, so more only helps a custom image that uses them all.")]
        public int RunPodPods_GpuCount = 1;
        [ConfigComment("Extra disk, in GB, that survives a paused pod. Only used without a network volume,\nand deleted with the pod. 0 for none.")]
        public int RunPodPods_VolumeGb = 0;
        [ConfigComment("Where the network volume (or the extra disk) is mounted inside the pod.\nThe Hartsy worker finds models at /runpod-volume or /workspace; change it only for a custom image.")]
        public string RunPodPods_VolumeMountPath = "/runpod-volume";
        [ConfigComment("The port SwarmUI listens on inside the pod. The card passes it to the Hartsy worker.\nChange it only for a custom image that listens elsewhere.")]
        public int RunPodPods_SwarmUIPort = 7801;
        [ManualSettingsOptions(Vals = ["300", "600", "900", "1200", "1800"], ManualNames = ["5 minutes", "10 minutes", "15 minutes", "20 minutes", "30 minutes"])]
        [ConfigComment("How long to wait for the pod to boot and SwarmUI on it to answer.\nRaise it if the first start of a large image times out.")]
        public int RunPodPods_StartupTimeoutSec = 900;
        [ConfigComment("Leave the pod running when SwarmUI shuts down or restarts, and reattach it when SwarmUI is back; the safety stops resume then.\nWhile SwarmUI is down the pod keeps billing and nothing can stop it. Saving or deleting this card still stops the pod.")]
        public bool RunPodPods_KeepRunningOnShutdown = false;

        [ConfigComment("Turn Vast.ai Serverless on or off.")]
        public bool VastAI_Enabled = false;
        [SuggestionPlaceholder(Text = "pick an endpoint, or type its name")]
        [ConfigComment("Your Vast.ai serverless endpoint.\nPick it from the list (filled from your Vast.ai account once your API key is saved),\nor type the endpoint's name from Vast's Serverless page.")]
        public string VastAI_EndpointId = "";
        [ManualSettingsOptions(Vals = ["1", "2", "3", "4", "5", "6", "8", "10"])]
        [ConfigComment("Most workers SwarmUI may run at once.\nWhen every running worker is busy, another one starts, up to this many.\nThe endpoint's own Max Workers must be at least this high.")]
        public int VastAI_MaxWorkers = 1;
        [ManualSettingsOptions(Vals = ["60", "120", "300", "600", "900", "1800"], ManualNames = ["1 minute", "2 minutes", "5 minutes", "10 minutes", "15 minutes", "30 minutes"])]
        [ConfigComment("How long a worker waits with nothing to do before SwarmUI lets it go.\nShorter costs less; longer avoids waiting for a new worker between bursts.")]
        public int VastAI_IdleSeconds = 120;
        [ManualSettingsOptions(Vals = ["300", "600", "900", "1200", "1800"], ManualNames = ["5 minutes", "10 minutes", "15 minutes", "20 minutes", "30 minutes"])]
        [ConfigComment("How long to wait for a worker to start before giving up.\nRaise it if a new or large worker image takes long to download.")]
        public int VastAI_StartupTimeoutSec = 900;

        [ConfigComment("Turn Vast.ai Instances on or off.")]
        public bool VastAIInstance_Enabled = false;
        [SuggestionPlaceholder(Text = "leave blank to create one")]
        [ConfigComment("Which instance to use.\nLeave on '(create one for me)' and Start Instance rents one, and finds it again next time.\nOr pick an instance you already made (it must run the Hartsy Vast.ai worker, see Worker Token).")]
        public string VastAIInstance_InstanceId = "";
        [ConfigComment("Only for an instance you made yourself (shown once you pick one under Instance): the worker token in its worker config.\nThe card makes its own token for instances it creates. Hidden once saved.")]
        [ValueIsSecret]
        public string VastAIInstance_WorkerToken = "";
        [ConfigComment("What Stop Instance does.\nOn: destroys an instance the card created, so nothing bills. Keep models on a network volume.\nAn instance you picked yourself is only ever paused. Off: pauses it. Its disk keeps billing, and it can only resume once that machine's GPU is free again.")]
        public bool VastAIInstance_DeleteOnStop = true;
        [SuggestionPlaceholder(Text = "pick an image, or type your own")]
        [ConfigComment("The Docker image the instance runs.\nUse the Hartsy Vast.ai worker: pick the ComfyUI or HartsyInference version from the list.\nIgnored when a Template is set (under Advanced).")]
        public string VastAIInstance_Image = CloudBackendTypes.DefaultVastImage;
        [SuggestionPlaceholder(Text = "pick a GPU, or leave blank for cheapest available")]
        [ConfigComment("The GPU to rent, with its VRAM and lowest current price.\nStart rents the cheapest machine with that GPU at that moment.\n'(cheapest available)' takes the cheapest single GPU with at least 16 GB of VRAM.")]
        public string VastAIInstance_GpuName = "";
        [ManualSettingsOptions(Vals = ["20", "30", "50", "75", "100", "150", "200"], ManualNames = ["20 GB", "30 GB", "50 GB", "75 GB", "100 GB", "150 GB", "200 GB"])]
        [ConfigComment("Size of the instance's own disk. It holds the worker image, so it must be well above the image size:\n30 GB or more for the ComfyUI image, 20 GB for HartsyInference. It's lost when the instance is destroyed.")]
        public int VastAIInstance_DiskGb = 30;
        [SuggestionPlaceholder(Text = "network volume id")]
        [ConfigComment("The network volume with your models. It survives the instance being destroyed.\nCreate it on Vast.ai first; it then shows in this list.")]
        public string VastAIInstance_NetworkVolumeId = "";
        [ManualSettingsOptions(Vals = ["0", "30", "60", "120", "240", "480", "720", "1440"], ManualNames = ["Off", "30 minutes", "1 hour", "2 hours", "4 hours", "8 hours", "12 hours", "24 hours"])]
        [ConfigComment("Safety stop: stops the instance after it has run this long, in case you forget it.")]
        public int VastAIInstance_MaxRuntimeMinutes = 240;
        [ManualSettingsOptions(Vals = ["0", "1", "2", "5", "10", "20", "50", "100"], ManualNames = ["Off", "$1", "$2", "$5", "$10", "$20", "$50", "$100"])]
        [ConfigComment("Safety stop: stops the instance once it has cost about this much (price per hour times time running).")]
        public double VastAIInstance_MaxSpendUsd = 10;
        [SuggestionPlaceholder(Text = "Vast.ai template hash")]
        [ConfigComment("Create the instance from one of your Vast.ai templates instead of the image above.\nThe template must run the Hartsy Vast.ai worker.")]
        public string VastAIInstance_TemplateHashId = "";
        [ConfigComment("Where the network volume is mounted inside the instance.\nThe Hartsy worker looks in /workspace; change it only for a custom image.")]
        public string VastAIInstance_VolumeMountPath = "/workspace";
        [ConfigComment("The port SwarmUI listens on inside the instance. The card opens it and passes it to the Hartsy worker.\nChange it only for a custom image that listens elsewhere.")]
        public int VastAIInstance_SwarmUIPort = 7801;
        [ManualSettingsOptions(Vals = ["300", "600", "900", "1200", "1800"], ManualNames = ["5 minutes", "10 minutes", "15 minutes", "20 minutes", "30 minutes"])]
        [ConfigComment("How long to wait for the instance to boot and SwarmUI on it to answer.\nRaise it if the first start of a large image times out.")]
        public int VastAIInstance_StartupTimeoutSec = 900;

        [ConfigComment("Turns Google Compute Engine GPU VMs on or off for this card.\nOff hides this section's Start and Stop buttons. Turning it off, or saving the card, stops any VM this card is running: the VM is deleted if Delete On Stop is on.")]
        public bool GoogleCompute_Enabled = false;
        [SuggestionPlaceholder(Text = "(create one for me)")]
        [ConfigComment("Which VM this card uses.\n'(create one for me)' creates a VM the first time you press Start, then reuses it.\nThe list shows the VMs in your project that this extension made. To use a VM you made yourself, it must run the Hartsy worker, and you need its Worker Token.")]
        public string GoogleCompute_InstanceId = "";
        [ConfigComment("The worker's access token. Only needed when you pick a VM you made yourself. The card makes its own token for VMs it creates.\nHidden unless a VM is picked.")]
        [ValueIsSecret]
        public string GoogleCompute_WorkerToken = "";
        [ConfigComment("What Stop Instance does with a VM this card created.\nOn: deletes the VM and its boot disk, so nothing keeps billing. Models in a bucket or model disk are kept.\nOff: stops the VM. Its boot disk keeps a small storage charge, and Start resumes it.\nA VM you picked yourself is only ever stopped.")]
        public bool GoogleCompute_DeleteOnStop = true;
        [SuggestionPlaceholder(Text = "pick an image, or type your own")]
        [ConfigComment("The Docker image the VM runs as its worker. The default is the Hartsy worker, HartsyInference.\nApplies when a VM is created. An existing VM keeps the image it was made with.")]
        public string GoogleCompute_Image = CloudBackendTypes.DefaultGoogleImage;
        [SuggestionPlaceholder(Text = "pick a region")]
        [ConfigComment("Region where new VMs are created. Only regions that have the chosen machine's GPU are listed.\nAn existing VM stays in the region it was created in.")]
        public string GoogleCompute_Region = "us-central1";
        [SuggestionPlaceholder(Text = "any zone with the GPU")]
        [ConfigComment("Zone where new VMs are created.\n'(any zone with the GPU)' tries each zone in the region until one has free capacity. Picking a zone pins new VMs to it.\nAn existing VM and the model disk stay in their own zone.")]
        public string GoogleCompute_Zone = "";
        [SuggestionPlaceholder(Text = "pick a machine")]
        [ConfigComment("The GPU machine new VMs are created with.\ng2-standard-8: one NVIDIA L4 (24 GB). g4-standard-48: one RTX PRO 6000 (96 GB). a2-highgpu-1g: one A100 (40 GB). a2-ultragpu-1g: one A100 (80 GB).\nAn existing VM keeps the machine type it was made with.")]
        public string GoogleCompute_MachineType = "g2-standard-8";
        [ConfigComment("Runs new VMs as Spot VMs: much cheaper, but Google can stop them at any time to reclaim capacity.\nA reclaimed VM shows as stopped, and Start Instance resumes it. Off gives a standard VM, which is not reclaimed.")]
        public bool GoogleCompute_Spot = false;
        [ManualSettingsOptions(Vals = ["50", "100", "200", "500"], ManualNames = ["50 GB", "100 GB", "200 GB", "500 GB"])]
        [ConfigComment("Size of the boot disk, which holds the operating system and the worker image.\nIt is deleted with the VM. Pick more only if the image does not fit.")]
        public int GoogleCompute_BootDiskGb = 100;
        [SuggestionPlaceholder(Text = "bucket name, or leave blank")]
        [ConfigComment("Optional Cloud Storage bucket with your models, mounted read-only at /mnt/models on the VM. Pick one from your project; '(none)' uses the models inside the worker image.\nIf the list is empty, the service account cannot list buckets. Type the bucket name instead, and give the account a role that can list buckets (see the setup guide).")]
        public string GoogleCompute_ModelBucket = "";
        [SuggestionPlaceholder(Text = "leave blank for none")]
        [ConfigComment("Persistent disk that holds the models. Pick an existing disk to attach it, or 'swarmui-models' to have the card create one on the first Start.\nThe card never deletes this disk. A disk pins new VMs to its zone, so an existing VM stays where it is. '(no model disk)' is the default.")]
        public string GoogleCompute_ModelDiskName = "";
        [ConfigComment("Which source addresses may reach the worker port, as CIDR ranges. 0.0.0.0/0 means anyone.\nThe worker token travels over plain HTTP for now, so narrow this to your own address, such as 203.0.113.7/32, when you can.\nApplied on every Start, so a change takes effect on the next Start.")]
        public string GoogleCompute_AllowedSourceRanges = "0.0.0.0/0";
        [ManualSettingsOptions(Vals = ["0", "30", "60", "120", "240", "480", "720", "1440"], ManualNames = ["Off", "30 minutes", "1 hour", "2 hours", "4 hours", "8 hours", "12 hours", "24 hours"])]
        [ConfigComment("Safety stop: after the VM has been running this long, the failsafe runs Stop Instance, so it deletes the VM if Delete On Stop is on.\nOff disables it.")]
        public int GoogleCompute_MaxRuntimeMinutes = 240;
        [ConfigComment("The disk image new VMs boot from. The default is Google's Deep Learning VM image with the NVIDIA 580 driver, which the worker needs.\nChange it only to another image with a driver 580 or newer. Applies when a VM is created.")]
        public string GoogleCompute_BootImage = "projects/deeplearning-platform-release/global/images/family/common-cu129-ubuntu-2404-nvidia-580";
        [ConfigComment("The port the worker listens on inside the VM. The firewall opens this port.\nChange it only for a custom image that listens elsewhere.")]
        public int GoogleCompute_SwarmUIPort = 7801;
        [ManualSettingsOptions(Vals = ["300", "600", "900", "1200", "1800"], ManualNames = ["5 minutes", "10 minutes", "15 minutes", "20 minutes", "30 minutes"])]
        [ConfigComment("How long Start waits for the VM to boot and the worker to answer. The first boot pulls the image, so leave several minutes.")]
        public int GoogleCompute_StartupTimeoutSec = 900;
        [ConfigComment("When SwarmUI shuts down: On leaves the VM running, so it keeps billing, and reattaches it on the next start.\nOff stops the VM on shutdown (or deletes it, if Delete On Stop is on).")]
        public bool GoogleCompute_KeepRunningOnShutdown = false;
        [ManualSettingsOptions(Vals = ["200", "500", "1000"], ManualNames = ["200 GB", "500 GB", "1 TB"])]
        [ConfigComment("Size used when the model disk is created. It does not resize a disk that already exists; resize that in the Google Cloud console.")]
        public int GoogleCompute_ModelDiskGb = 200;
        [ManualSettingsOptions(Vals = ["0", "1", "2", "5", "10", "20", "50", "100"], ManualNames = ["Off", "$1", "$2", "$5", "$10", "$20", "$50", "$100"])]
        [ConfigComment("Safety stop by cost. Not active yet: Google prices are not read, so this does nothing. Leave it Off.")]
        public double GoogleCompute_MaxSpendUsd = 0;

        [ConfigComment("Turns Google Cloud Run GPU services on or off for this card.\nOff hides this section's Start and Stop buttons. Turning it off, or saving the card, deletes a service this card is running.")]
        public bool GoogleCloudRun_Enabled = false;
        [SuggestionPlaceholder(Text = "pick an image, or type your own")]
        [ConfigComment("The Docker image the service runs as its worker. The default is the Hartsy worker, HartsyInference.\nApplies when a service is created.")]
        public string GoogleCloudRun_Image = CloudBackendTypes.DefaultGoogleImage;
        [SuggestionPlaceholder(Text = "pick a region")]
        [ConfigComment("Region where the service runs. Cloud Run GPUs are offered only in the regions listed.\nA change applies the next time the service is created, which is the next Start after a Stop.")]
        public string GoogleCloudRun_Region = "us-central1";
        [SuggestionPlaceholder(Text = "pick a GPU")]
        [ConfigComment("The GPU the service runs on.\nNVIDIA L4 (24 GB) is the cheaper choice. RTX PRO 6000 (96 GB) needs at least 20 vCPU and 80 GB of memory.\nApplies the next time the service is created, which is the next Start after a Stop.")]
        public string GoogleCloudRun_GpuType = "nvidia-l4";
        [ManualSettingsOptions(Vals = ["4", "8", "20", "44"], ManualNames = ["4 vCPU", "8 vCPU", "20 vCPU", "44 vCPU"])]
        [ConfigComment("vCPUs for the service. The minimum is 4 for an L4 and 20 for an RTX PRO 6000.\nMore costs more, and helps only if the worker is limited by CPU.")]
        public int GoogleCloudRun_Cpu = 8;
        [ManualSettingsOptions(Vals = ["16", "32", "80", "176"], ManualNames = ["16 GB", "32 GB", "80 GB", "176 GB"])]
        [ConfigComment("Memory for the service. The minimum is 16 GB for an L4 and 80 GB for an RTX PRO 6000.")]
        public int GoogleCloudRun_MemoryGi = 32;
        [SuggestionPlaceholder(Text = "bucket name, or leave blank")]
        [ConfigComment("Optional Cloud Storage bucket with your models, mounted read-only at /models. Its root must hold the contents of the Models folder. Pick one from your project; '(none)' uses the models inside the worker image.\nIf the list is empty, the service account cannot list buckets. Type the bucket name instead, and give the account a role that can list buckets (see the setup guide).")]
        public string GoogleCloudRun_ModelBucket = "";
        [ConfigComment("Off (the default) is cheaper, and its quota is granted more easily, but the GPU may be unavailable if its zone fails.\nOn keeps the GPU available across a zone failure, at a higher cost.")]
        public bool GoogleCloudRun_ZonalRedundancy = false;
        [ConfigComment("The port the worker listens on inside the service.\nChange it only for a custom image that listens elsewhere.")]
        public int GoogleCloudRun_SwarmUIPort = 7801;
        [ConfigComment("When SwarmUI shuts down: On leaves the service running, so it keeps billing, and reattaches it on the next start.\nOff deletes the service on shutdown.")]
        public bool GoogleCloudRun_KeepRunningOnShutdown = false;
        [ManualSettingsOptions(Vals = ["0", "30", "60", "120", "240", "480", "720", "1440"], ManualNames = ["Off", "30 minutes", "1 hour", "2 hours", "4 hours", "8 hours", "12 hours", "24 hours"])]
        [ConfigComment("Safety stop: after the service has been running this long, the failsafe runs Stop Service, which deletes the service.\nOff disables it.")]
        public int GoogleCloudRun_MaxRuntimeMinutes = 240;
        [ManualSettingsOptions(Vals = ["0", "1", "2", "5", "10", "20", "50", "100"], ManualNames = ["Off", "$1", "$2", "$5", "$10", "$20", "$50", "$100"])]
        [ConfigComment("Safety stop by cost. Not active yet: Google prices are not read, so this does nothing. Leave it Off.")]
        public double GoogleCloudRun_MaxSpendUsd = 0;
        [ManualSettingsOptions(Vals = ["300", "600", "900", "1200", "1800"], ManualNames = ["5 minutes", "10 minutes", "15 minutes", "20 minutes", "30 minutes"])]
        [ConfigComment("How long Start waits for the service to start and the worker to answer. The first start pulls the image, so leave several minutes.")]
        public int GoogleCloudRun_StartupTimeoutSec = 900;
    }

    /// <summary>Settings the card folds into each section's collapsed Advanced group.</summary>
    public static readonly HashSet<string> AdvancedFields =
    [
        "RunPodServerless_StartupTimeoutSec",
        "RunPodPods_TemplateId", "RunPodPods_GpuCount", "RunPodPods_VolumeGb", "RunPodPods_VolumeMountPath", "RunPodPods_SwarmUIPort", "RunPodPods_StartupTimeoutSec", "RunPodPods_KeepRunningOnShutdown",
        "VastAI_StartupTimeoutSec",
        "VastAIInstance_TemplateHashId", "VastAIInstance_VolumeMountPath", "VastAIInstance_SwarmUIPort", "VastAIInstance_StartupTimeoutSec",
        "GoogleCompute_BootImage", "GoogleCompute_SwarmUIPort", "GoogleCompute_StartupTimeoutSec", "GoogleCompute_KeepRunningOnShutdown", "GoogleCompute_ModelDiskGb", "GoogleCompute_MaxSpendUsd",
        "GoogleCloudRun_SwarmUIPort", "GoogleCloudRun_StartupTimeoutSec", "GoogleCloudRun_KeepRunningOnShutdown", "GoogleCloudRun_MaxSpendUsd"
    ];

    /// <summary>This backend's settings.</summary>
    Settings Config => (Settings)SettingsRaw;

    /// <summary>One provider section of the parent settings: its field prefix, display label, which API key it bills, whether it rents whole instances, its hidden backend type, and its setup guide in docs/setup.</summary>
    public record ProviderDef(string Prefix, string Label, string KeyType, bool IsInstance, BackendHandler.BackendType Type, string Guide);

    /// <summary>Name prefix of every machine this extension creates, used to recognise its orphans.</summary>
    public const string ManagedNamePrefix = "swarmui-cloudbackends";

    /// <summary>Where the setup guides are published, for the links on the card.</summary>
    public const string GuideBaseUrl = "https://github.com/HartsyAI/SwarmUI-CloudBackends/blob/main/docs/setup/";

    /// <summary>Every provider section this backend can manage, in settings-declaration order.</summary>
    public static readonly ProviderDef[] Providers =
    [
        new("RunPodServerless_", "RunPod Serverless", "runpod_api", IsInstance: false, CloudBackendTypes.RunPodServerless, "runpod-serverless.md"),
        new("RunPodPods_", "RunPod GPU Pods", "runpod_api", IsInstance: true, CloudBackendTypes.RunPodPods, "runpod-pods.md"),
        new("VastAI_", "Vast.ai Serverless", "vastai_api", IsInstance: false, CloudBackendTypes.VastAI, "vastai-serverless.md"),
        new("VastAIInstance_", "Vast.ai Instances", "vastai_api", IsInstance: true, CloudBackendTypes.VastAIInstance, "vastai-instances.md"),
        new("GoogleCompute_", "Google Compute Engine", "gcloud_api", IsInstance: true, CloudBackendTypes.GoogleCompute, "google-compute.md"),
        new("GoogleCloudRun_", "Google Cloud Run", "gcloud_api", IsInstance: true, CloudBackendTypes.GoogleCloudRun, "google-cloudrun.md")
    ];

    /// <summary>Looks up a provider definition by its settings prefix (e.g. "RunPodPods_").</summary>
    public static ProviderDef ProviderByPrefix(string prefix) => Providers.First(d => d.Prefix == prefix);

    /// <summary>True if the given provider section is enabled in this backend's settings.</summary>
    public bool IsProviderEnabled(ProviderDef def) => def.Prefix switch
    {
        "RunPodServerless_" => Config.RunPodServerless_Enabled,
        "RunPodPods_" => Config.RunPodPods_Enabled,
        "VastAI_" => Config.VastAI_Enabled,
        "VastAIInstance_" => Config.VastAIInstance_Enabled,
        "GoogleCompute_" => Config.GoogleCompute_Enabled,
        "GoogleCloudRun_" => Config.GoogleCloudRun_Enabled,
        _ => false
    };

    /// <summary>Child backend IDs per "{userId}/{prefix}", so each user gets exactly one child per enabled provider.</summary>
    readonly ConcurrentDictionary<string, int> ChildMap = new();

    /// <summary>Per-(user, provider) spawn locks, so concurrent first requests cannot double-spawn a child.</summary>
    readonly ConcurrentDictionary<string, SemaphoreSlim> SpawnLocks = new();

    /// <summary>When each errored child was first seen errored, so a transient failure is retried after a while.</summary>
    readonly ConcurrentDictionary<string, DateTime> ErroredSince = new();

    /// <summary>How long an errored child is kept before the next use respawns it.</summary>
    static readonly TimeSpan ErroredRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>Control backend only - never loads models or generates directly.</summary>
    public override IEnumerable<string> SupportedFeatures => [];

    /// <summary>Copies a card's <c>{prefix}X</c> settings values into a child settings object's matching <c>X</c> fields, via FDS save/load, trimming text,
    /// so a provider's fields are never hand-copied. The <c>{prefix}Enabled</c> toggle is skipped, since it belongs to the card, not the child.</summary>
    internal static AutoConfiguration BuildChildSettings(AutoConfiguration card, ProviderDef def)
    {
        FDSSection all = card.Save(true);
        FDSSection stripped = new();
        foreach (string key in all.GetRootKeys().Where(k => k.StartsWith(def.Prefix) && k != $"{def.Prefix}Enabled"))
        {
            object value = all.GetObject(key);
            stripped.Set(key[def.Prefix.Length..], value is string text ? text.Trim() : value);
        }
        AutoConfiguration child = Activator.CreateInstance(def.Type.SettingsClass) as AutoConfiguration;
        child.Load(stripped);
        return child;
    }

    /// <inheritdoc/>
    /// <remarks>Children are per-user and spawn on demand on their owner's key, so a settings re-Init only drops the old set. That stops every user's running instance children, since core restarts the whole backend tree on an edit.</remarks>
    public override async Task Init()
    {
        CanLoadModels = false;
        MaxUsages = 1;
        await TearDownChildren();
        int enabledCount = Providers.Count(IsProviderEnabled);
        Status = BackendStatus.RUNNING;
        AddLoadStatus(enabledCount is 0
            ? "No provider enabled - nothing available. Expand a provider section, enable it, and Save."
            : $"{enabledCount} provider(s) enabled. Per-user backends are created on demand for each user with an API key set.");
        WarmUsersWithKeys();
        ReattachKeptInstances();
    }

    /// <summary>Creates, in the background, the instance backends of users whose instance an earlier run left running under Keep Running On Shutdown (every instance section that has it on),
    /// so status, Stop and the safety stops cover it again without anyone pressing Start. Creating one only reattaches; it never starts anything.</summary>
    void ReattachKeptInstances()
    {
        foreach (ProviderDef def in Providers.Where(d => d.IsInstance && IsProviderEnabled(d) && IsKeepRunning(d)))
        {
            string backendClass = BackendClassName(def);
            foreach (string userId in UsersWithKey(def.KeyType))
            {
                User user = Program.Sessions.GetUser(userId, makeNew: false);
                if (CloudInstanceBackendBase.HasHeldInstance(user, backendClass, BackendData.ID))
                {
                    Logs.Info($"[CloudBackends] Reattaching the {def.Label} instance that user '{userId}' kept running through the last shutdown.");
                    _ = Utilities.RunCheckedTask(() => EnsureChildForUser(user, def), "cloud backends reattach");
                }
            }
        }
    }

    /// <summary>True when an instance section has Keep Running On Shutdown on.</summary>
    /// <param name="def">The instance section.</param>
    bool IsKeepRunning(ProviderDef def) => def.Prefix switch
    {
        "RunPodPods_" => Config.RunPodPods_KeepRunningOnShutdown,
        "GoogleCompute_" => Config.GoogleCompute_KeepRunningOnShutdown,
        "GoogleCloudRun_" => Config.GoogleCloudRun_KeepRunningOnShutdown,
        _ => false
    };

    /// <summary>The C# class name of an instance section's backend. Held-instance records are keyed by it, as the backend's own type name.</summary>
    /// <param name="def">The instance section.</param>
    internal static string BackendClassName(ProviderDef def) => def.Prefix switch
    {
        "RunPodPods_" => nameof(RunPodPodsBackend),
        "GoogleCompute_" => nameof(GoogleComputeBackend),
        "GoogleCloudRun_" => nameof(GoogleCloudRunBackend),
        _ => ""
    };

    /// <summary>Creates, in the background, the serverless backends of every user who already has that provider's API key, which
    /// loads their saved cloud model lists. Core checks a model name before any backend sees a request, so without this a
    /// cloud-only model is refused after a restart until something else wakes the user's backend. Leases nothing, and
    /// instance sections are left alone because starting one bills.</summary>
    void WarmUsersWithKeys()
    {
        foreach (ProviderDef def in Providers.Where(d => !d.IsInstance && IsProviderEnabled(d)))
        {
            foreach (string userId in UsersWithKey(def.KeyType))
            {
                User user = Program.Sessions.GetUser(userId, makeNew: false);
                if (user is not null)
                {
                    _ = Utilities.RunCheckedTask(() => EnsureChildForUser(user, def), "cloud backends startup provisioning");
                }
            }
        }
    }

    /// <summary>IDs of users who have saved an API key of the given type, which core stores as generic data '{user}///${keyType}///key'.</summary>
    static List<string> UsersWithKey(string keyType)
    {
        string suffix = $"///${keyType}///key";
        lock (Program.Sessions.DBLock)
        {
            return [.. Program.Sessions.GenericData.FindAll().Select(g => g.ID).Where(id => id.EndsWith(suffix)).Select(id => id.Before("///")).Distinct()];
        }
    }

    /// <summary>Returns the given user's existing child for a provider, in any status, or null.</summary>
    public AbstractT2IBackend GetChildFor(string userId, ProviderDef def)
    {
        if (ChildMap.TryGetValue($"{userId}/{def.Prefix}", out int id) && Program.Backends.AllBackends.TryGetValue(id, out BackendHandler.BackendData data))
        {
            return data.AbstractBackend as AbstractT2IBackend;
        }
        return null;
    }

    /// <summary>Ensures the user has a child backend for the provider, spawning one on their own API key if needed; cheap when it already exists.
    /// An errored child is respawned only after the user's key changes or a few minutes pass, so a bad key cannot become a retry loop.
    /// Returns null without side effects when the section is disabled or the user has no key, unless <paramref name="throwWhenUnavailable"/> turns those into readable errors for explicit user actions.
    /// A spawned child never bills as a side effect: a serverless one does not auto-refresh models (that wakes a worker) and an instance one does not auto-start, since the explicit routes cover both.
    /// Each child is named uniquely to this backend and user, so find-by-name reattaches only their own machine; the local user keeps the original name so a machine made before per-user names is still found.
    /// Core never assigns the parent of a nonreal backend, so it is set here for the routes to find a user's child. If this backend shut down meanwhile, the new child is removed since nothing would manage it.</summary>
    public async Task<AbstractT2IBackend> EnsureChildForUser(User user, ProviderDef def, bool throwWhenUnavailable = false)
    {
        if (!IsProviderEnabled(def))
        {
            if (throwWhenUnavailable)
            {
                throw new SwarmReadableErrorException($"The {def.Label} section of Cloud Backends #{BackendData.ID} is not enabled.");
            }
            return null;
        }
        string key = $"{user.UserID}/{def.Prefix}";
        string apiKey = CloudAccess.ApiKey(user, def.KeyType);
        AbstractT2IBackend existing = GetChildFor(user.UserID, def);
        if (existing is not null && !ShouldRespawn(existing, key, apiKey))
        {
            return existing;
        }
        if (string.IsNullOrEmpty(apiKey))
        {
            if (throwWhenUnavailable)
            {
                throw new SwarmReadableErrorException($"No {def.Label} API key on file for user '{user.UserID}'. Set it in User Settings, API Keys - it is never borrowed from another user.");
            }
            return null;
        }
        SemaphoreSlim spawnLock = SpawnLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await spawnLock.WaitAsync(Program.GlobalProgramCancel);
        try
        {
            existing = GetChildFor(user.UserID, def);
            if (existing is not null)
            {
                if (!ShouldRespawn(existing, key, apiKey))
                {
                    return existing;
                }
                Logs.Info($"[CloudBackends] Respawning errored {def.Label} child for user '{user.UserID}'.");
                ErroredSince.TryRemove(key, out _);
                await RemoveChild(existing.BackendData.ID, key);
            }
            AutoConfiguration settings = BuildChildSettings(SettingsRaw, def);
            string uniqueName = user.UserID == SessionHandler.LocalUserID ? $"{ManagedNamePrefix}-{BackendData.ID}" : $"{ManagedNamePrefix}-{BackendData.ID}-{user.UserID}";
            if (settings is RunPodPodsBackend.Settings pods)
            {
                pods.PodName = uniqueName;
            }
            if (settings is VastAIInstanceBackend.Settings vast)
            {
                vast.Label = uniqueName;
            }
            if (settings is GoogleComputeBackend.Settings google)
            {
                google.InstanceName = uniqueName;
            }
            if (settings is GoogleCloudRunBackend.Settings run)
            {
                run.InstanceName = uniqueName;
            }
            Logs.Info($"[CloudBackends] Spawning {def.Label} child of backend #{BackendData.ID} for user '{user.UserID}'.");
            BackendHandler.BackendData data = Handler.AddNewNonrealBackend(def.Type, BackendData, settings, newData =>
            {
                newData.AbstractBackend.Title = $"[Cloud Backends #{BackendData.ID}] {def.Label} ({user.UserID})";
                (newData.AbstractBackend as ICloudBackend).OwnerUserId = user.UserID;
                newData.AbstractParent = BackendData;
            });
            ChildMap[key] = data.ID;
            if (Status is BackendStatus.DISABLED or BackendStatus.ERRORED)
            {
                await RemoveChild(data.ID, key);
                return null;
            }
            return data.AbstractBackend as AbstractT2IBackend;
        }
        finally
        {
            spawnLock.Release();
        }
    }

    /// <summary>Waits for a just-spawned child to finish Init. The bound is short on purpose: this only gates child Init (credential validation, capped at 30s); a cold instance boot happens later in explicit start calls, never here.</summary>
    public static async Task WaitForChildReady(AbstractT2IBackend child, int timeoutSec = 60)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (DateTime.UtcNow < deadline)
        {
            switch (child.Status)
            {
                case BackendStatus.RUNNING:
                case BackendStatus.IDLE:
                    return;
                case BackendStatus.ERRORED:
                case BackendStatus.DISABLED:
                    string lastStatus = child.LoadStatusReport?.LastOrDefault()?.Message;
                    throw new SwarmReadableErrorException($"Cloud backend failed to start.{(string.IsNullOrWhiteSpace(lastStatus) ? "" : $" {lastStatus}")}");
            }
            await Task.Delay(250, Program.GlobalProgramCancel);
        }
        throw new SwarmReadableErrorException($"Cloud backend did not finish starting within {timeoutSec}s.");
    }

    /// <summary>Deletes one child and forgets it. Must be called under the child's spawn lock.</summary>
    async Task RemoveChild(int id, string mapKey)
    {
        ChildMap.TryRemove(mapKey, out _);
        try
        {
            await Handler.DeleteById(id);
        }
        catch (Exception ex)
        {
            Logs.Debug($"[CloudBackends] Removing child backend #{id} failed: {ex.Message}");
        }
    }

    /// <summary>Deletes every child.</summary>
    async Task TearDownChildren()
    {
        foreach (KeyValuePair<string, int> pair in ChildMap)
        {
            await RemoveChild(pair.Value, pair.Key);
        }
        ErroredSince.Clear();
    }

    /// <summary>True if an existing child should be replaced: it errored, and either the owner's key changed since, or it has stayed errored a while.</summary>
    bool ShouldRespawn(AbstractT2IBackend existing, string key, string apiKey)
    {
        if (existing.Status != BackendStatus.ERRORED || string.IsNullOrEmpty(apiKey))
        {
            ErroredSince.TryRemove(key, out _);
            return false;
        }
        if (existing is ICloudBackend cloud && !cloud.IsUsingApiKey(apiKey))
        {
            return true;
        }
        DateTime since = ErroredSince.GetOrAdd(key, _ => DateTime.UtcNow);
        return DateTime.UtcNow - since > ErroredRetryAfter;
    }

    /// <inheritdoc/>
    /// <remarks>Status is set first, so a child still being created sees it and removes itself.</remarks>
    public override async Task Shutdown()
    {
        Status = BackendStatus.DISABLED;
        await TearDownChildren();
    }

    /// <inheritdoc/>
    public override bool IsValidForThisBackend(T2IParamInput input)
    {
        input.RefusalReasons.Add("Cloud Backends is a control backend; its enabled provider(s) generate, not this entry directly.");
        return false;
    }

    /// <inheritdoc/>
    public override Task<Image[]> Generate(T2IParamInput user_input) =>
        throw new NotImplementedException("Cloud Backends is a control backend; it does not generate directly.");

    /// <inheritdoc/>
    public override Task<bool> LoadModel(T2IModel model, T2IParamInput input) =>
        throw new NotImplementedException("Cloud Backends is a control backend; it does not load models directly.");
}
