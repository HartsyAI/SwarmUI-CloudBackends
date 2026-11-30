using Hartsy.Extensions.CloudBackends.Core;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary><see cref="ICloudInstanceProvider"/> for Google Cloud Run GPU services. Each worker is its own service with exactly one instance, so starting creates the service and stopping deletes it. Models come from a Cloud Storage bucket, so nothing is lost when the service goes.
/// Cloud Run serves HTTPS on its own address, so no TLS pinning is needed. Instance IDs are <c>region/name</c>. Google bills the GPU and the CPU and memory while the service's instance runs; prices are not yet read, so <see cref="CloudInstanceStatus.CostPerHour"/> is 0.
/// Untested until the Phase 4 live run. Three behaviours are unconfirmed against the live API and are listed in the setup guide: the invoker-IAM setting, the startup-probe length, and the bucket mount options.</summary>
/// <param name="apiKey">The service account JSON key, as the user pasted it.</param>
/// <param name="settings">Region, GPU, CPU, memory and image settings from the card.</param>
/// <param name="persistedId">Instance ID (<c>region/name</c>) remembered from a previous run.</param>
/// <param name="workerToken">Gateway token for the service's worker, sent in its worker config.</param>
public class GoogleCloudRunProvider(string apiKey, GoogleCloudRunBackend.Settings settings, string persistedId = null, string workerToken = null) : ICloudInstanceProvider
{
    /// <summary>Parsed key file. Throws a readable error when the key is not usable.</summary>
    readonly GoogleCredentials Credentials = GoogleCredentials.Parse(apiKey);

    /// <summary>Cloud Run calls for this project, with access tokens refreshed hourly from the key.</summary>
    readonly GoogleCloudRunApi Api = GoogleCloudRunApi.Create(apiKey);

    /// <summary>Short-lived cache of the service's status.</summary>
    readonly CloudStatusCache StatusCache = new();

    /// <summary>Longest a service name may be; Cloud Run's limit is 49 characters.</summary>
    public const int MaxServiceNameLength = 49;

    /// <summary>Instance this provider is bound to, as <c>region/name</c>. Empty until a service is created or adopted.</summary>
    string InstanceKey = "";

    /// <inheritdoc/>
    public string ActiveInstanceId => InstanceKey ?? "";

    /// <inheritdoc/>
    public string ProviderName => "Google Cloud Run";

    /// <inheritdoc/>
    public async Task ValidateAsync(CancellationToken cancel = default)
    {
        await Api.ListManagedServicesAsync(settings.Region, cancel);
    }

    /// <inheritdoc/>
    /// <remarks>Before a service is bound, reports the one a Start would resume, or null if there is none. Cached briefly unless <paramref name="forceRefresh"/> is set.</remarks>
    public async Task<CloudInstanceStatus> GetStatusAsync(bool forceRefresh = false, CancellationToken cancel = default)
    {
        string key = string.IsNullOrWhiteSpace(InstanceKey) ? persistedId : InstanceKey;
        if (string.IsNullOrWhiteSpace(key) || !TrySplitKey(key, out (string Region, string Name) parts))
        {
            return null;
        }
        return await StatusCache.GetAsync(forceRefresh, async () => StatusFromService(await Api.GetServiceAsync(parts.Region, parts.Name, cancel)), cancel);
    }

    /// <inheritdoc/>
    public async Task<CloudInstanceInfo> StartInstanceAsync(int maxWaitSeconds, CancellationToken cancel = default)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(maxWaitSeconds);
        string region = settings.Region;
        string name = ServiceName(settings.InstanceName);
        if (await Api.GetServiceAsync(region, name, cancel) is null)
        {
            Logs.Info($"[Google Cloud Run] Creating service '{name}' ({settings.GpuType}, {settings.Cpu} vCPU, {settings.MemoryGi} GB) in {region}...");
            string workerConfig = new CloudWorkerConfig(workerToken, settings.SwarmUIPort, null).Encode();
            await Api.CreateServiceAsync(region, name, BuildServiceBody(settings, name, workerConfig, Credentials.ClientEmail), cancel);
        }
        InstanceKey = $"{region}/{name}";
        return await ConnectReadyAsync(region, name, maxWaitSeconds, deadline, cancel);
    }

    /// <inheritdoc/>
    /// <remarks>Waits for the worker of the service this provider is bound to, without creating anything. A missing service is an error, since reconnecting must never create billing silently.</remarks>
    public async Task<CloudInstanceInfo> ConnectInstanceAsync(int maxWaitSeconds, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(InstanceKey))
        {
            return null;
        }
        (string region, string name) = SplitKey(InstanceKey);
        DateTime deadline = DateTime.UtcNow.AddSeconds(maxWaitSeconds);
        return await ConnectReadyAsync(region, name, maxWaitSeconds, deadline, cancel);
    }

    /// <inheritdoc/>
    /// <remarks>Binds to a service an earlier run kept under Keep Running On Shutdown, whatever its state, and returns its status. Null when the service is gone.</remarks>
    public async Task<CloudInstanceStatus> AdoptInstanceAsync(string instanceId, CancellationToken cancel = default)
    {
        if (!TrySplitKey(instanceId?.Trim(), out (string Region, string Name) parts))
        {
            return null;
        }
        JObject svc = await Api.GetServiceAsync(parts.Region, parts.Name, cancel);
        if (svc is null)
        {
            return null;
        }
        InstanceKey = $"{parts.Region}/{parts.Name}";
        Logs.Info($"[Google Cloud Run] Reattached service '{InstanceKey}', kept from an earlier SwarmUI run.");
        return StatusFromService(svc);
    }

    /// <inheritdoc/>
    /// <remarks>Deletes the service. Cloud Run has no stopped state, and the models stay in the bucket, so nothing is lost.</remarks>
    public async Task ReleaseInstanceAsync(CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(InstanceKey))
        {
            return;
        }
        (string region, string name) = SplitKey(InstanceKey);
        Logs.Info($"[Google Cloud Run] Deleting service '{region}/{name}'...");
        await Api.DeleteServiceAsync(region, name, cancel);
        InstanceKey = "";
    }

    /// <inheritdoc/>
    public async Task<List<JObject>> ListManagedRunningAsync(ICollection<string> knownIds, CancellationToken cancel = default)
    {
        List<JObject> result = [];
        foreach (string region in RegionsToScan(settings.Region))
        {
            foreach (JObject svc in await Api.ListManagedServicesAsync(region, cancel))
            {
                CloudInstanceStatus status = StatusFromService(svc);
                if (status?.Status == "running")
                {
                    result.Add(new JObject { ["id"] = status.InstanceId, ["name"] = LastSegment(svc["name"]?.ToString()), ["status"] = "running", ["cost_per_hr"] = 0 });
                }
            }
        }
        return result;
    }

    /// <summary>Regions to search for this extension's services: the card's region, plus every region that offers Cloud Run GPUs, since the card's region can change between runs.</summary>
    /// <param name="cardRegion">The card's current region.</param>
    internal static List<string> RegionsToScan(string cardRegion)
    {
        List<string> regions = [cardRegion];
        foreach (string region in GpuRegions)
        {
            if (!regions.Contains(region, StringComparer.Ordinal))
            {
                regions.Add(region);
            }
        }
        return regions;
    }

    /// <summary>Regions that offer Cloud Run GPUs, as Google's documentation lists them. Used only to find orphans, so a region that stops being listed here is missed, not mis-billed.</summary>
    public static readonly string[] GpuRegions = ["us-central1", "us-east4", "europe-west1", "europe-west4", "asia-southeast1", "asia-south1"];

    /// <summary>True when a worker is up and answering at its address: the service is running and has a URL.</summary>
    /// <param name="live">Status projected from the service, or null when it does not exist.</param>
    internal static bool IsReady(CloudInstanceStatus live)
    {
        return live?.Status == "running" && live.PublicUrl is not null;
    }

    /// <inheritdoc/>
    public async Task StopByIdAsync(string instanceId, CancellationToken cancel = default)
    {
        (string region, string name) = SplitKey(instanceId);
        Logs.Info($"[Google Cloud Run] Deleting service '{region}/{name}'...");
        await Api.DeleteServiceAsync(region, name, cancel);
    }

    /// <summary>Waits for a service to report ready, then for the worker's SwarmUI at its address.</summary>
    async Task<CloudInstanceInfo> ConnectReadyAsync(string region, string name, int maxWaitSeconds, DateTime deadline, CancellationToken cancel)
    {
        CloudInstanceStatus live = null;
        string lastDetail = null;
        while (DateTime.UtcNow < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            JObject svc = await Api.GetServiceAsync(region, name, cancel);
            if (svc is null)
            {
                throw new SwarmReadableErrorException($"Cloud Run service '{region}/{name}' no longer exists.");
            }
            live = StatusFromService(svc);
            lastDetail = svc["terminalCondition"]?["message"]?.ToString() ?? live?.Status;
            if (live?.Status == "failed")
            {
                throw new SwarmReadableErrorException($"Cloud Run service '{region}/{name}' failed to start: {lastDetail}");
            }
            if (IsReady(live))
            {
                break;
            }
            await Task.Delay(ICloudInstanceProvider.PollIntervalMs, cancel);
        }
        if (live?.Status != "running" || live.PublicUrl is null)
        {
            throw new SwarmReadableErrorException($"Cloud Run service '{region}/{name}' was not ready within {maxWaitSeconds}s (last: {lastDetail ?? "unknown"}).");
        }
        await Api.WaitForWorkerAsync(live.PublicUrl, deadline, $"Check that the worker image starts and listens on port {settings.SwarmUIPort}, and that the service can pull the image and read the model bucket (see its logs in the Cloud Run console).", workerToken, cancel);
        Logs.Info($"[Google Cloud Run] SwarmUI is up on service '{region}/{name}' at {live.PublicUrl}");
        return new CloudInstanceInfo
        {
            PublicUrl = live.PublicUrl,
            InstanceId = $"{region}/{name}",
            Description = $"{settings.Cpu} vCPU, {GoogleComputeProvider.DisplayGpu(settings.GpuType)} on Cloud Run"
        };
    }

    /// <summary>The service name for an instance: the card's name, made safe for Cloud Run, and at most 49 characters.</summary>
    /// <param name="raw">Name to make safe.</param>
    internal static string ServiceName(string raw)
    {
        // Sanitize without SafeName's 63-character cap, so the hash covers the whole name.
        string full = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace((raw ?? "").ToLowerInvariant(), "[^a-z0-9-]", "-"), "-+", "-").Trim('-');
        if (full.Length == 0)
        {
            full = "swarmui-instance";
        }
        if (!char.IsLetter(full[0]))
        {
            full = "swarmui-" + full;
        }
        if (full.Length <= MaxServiceNameLength)
        {
            return full;
        }
        // Too long: keep a readable prefix plus a short hash of the full name, so two long names that share a prefix still differ.
        string name = full;
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)))[..8].ToLowerInvariant();
        return name[..(MaxServiceNameLength - 9)].TrimEnd('-') + "-" + hash;
    }

    /// <summary>The Service resource for one GPU worker: a single instance with one GPU and the card's CPU and memory, the worker container, the models bucket when set, and the labels that let orphans be found.
    /// Instance-based billing (CPU not throttled between requests) and invoker IAM off, so the worker's own gateway token is the only check. The GPU zonal-redundancy setting is passed through.</summary>
    /// <param name="s">The card's settings for this service.</param>
    /// <param name="name">Service name, already safe for Cloud Run.</param>
    /// <param name="workerConfig">Encoded worker config, sent as <c>SWARMUI_WORKER_CONFIG</c>.</param>
    /// <param name="serviceAccountEmail">Email of the key's service account, used at runtime to read the bucket.</param>
    internal static JObject BuildServiceBody(GoogleCloudRunBackend.Settings s, string name, string workerConfig, string serviceAccountEmail)
    {
        bool bucket = !string.IsNullOrWhiteSpace(s.ModelBucket);
        JArray env = new(new JObject { ["name"] = "SWARMUI_WORKER_CONFIG", ["value"] = workerConfig });
        if (bucket)
        {
            env.Add(new JObject { ["name"] = "SWARMUI_MODEL_ROOT", ["value"] = "/models" });
        }
        JObject container = new()
        {
            ["image"] = s.Image,
            ["ports"] = new JArray(new JObject { ["containerPort"] = s.SwarmUIPort }),
            ["env"] = env,
            ["resources"] = new JObject
            {
                ["limits"] = new JObject { ["cpu"] = s.Cpu.ToString(), ["memory"] = $"{s.MemoryGi}Gi", ["nvidia.com/gpu"] = "1" }
            },
            ["startupProbe"] = new JObject
            {
                ["tcpSocket"] = new JObject { ["port"] = s.SwarmUIPort },
                ["periodSeconds"] = 10,
                ["timeoutSeconds"] = 10,
                ["failureThreshold"] = 24
            }
        };
        JObject template = new()
        {
            ["containers"] = new JArray(container),
            ["scaling"] = new JObject { ["minInstanceCount"] = 1, ["maxInstanceCount"] = 1 },
            ["timeout"] = "3600s",
            ["nodeSelector"] = new JObject { ["accelerator"] = s.GpuType },
            ["gpuZonalRedundancyDisabled"] = !s.ZonalRedundancy,
            ["executionEnvironment"] = "EXECUTION_ENVIRONMENT_GEN2",
            ["serviceAccount"] = serviceAccountEmail,
            ["annotations"] = new JObject { ["run.googleapis.com/cpu-throttling"] = "false" }
        };
        if (bucket)
        {
            container["volumeMounts"] = new JArray(new JObject { ["name"] = "models", ["mountPath"] = "/models" });
            template["volumes"] = new JArray(new JObject
            {
                ["name"] = "models",
                ["gcs"] = new JObject { ["bucket"] = s.ModelBucket, ["readOnly"] = true }
            });
        }
        return new JObject
        {
            ["labels"] = new JObject { [GoogleCloudRunApi.ManagedLabelKey] = GoogleCloudRunApi.ManagedLabelValue },
            ["ingress"] = "INGRESS_TRAFFIC_ALL",
            ["invokerIamDisabled"] = true,
            ["template"] = template
        };
    }

    /// <summary>Projects a Cloud Run service into the provider-neutral status. A service is running once its terminal condition succeeds, and only then has a URL.</summary>
    /// <param name="svc">Service resource, or null when it does not exist.</param>
    internal static CloudInstanceStatus StatusFromService(JObject svc)
    {
        if (svc is null)
        {
            return null;
        }
        string region = RegionOf(svc["name"]?.ToString());
        string name = LastSegment(svc["name"]?.ToString());
        string condition = svc["terminalCondition"]?["state"]?.ToString() ?? "";
        bool ready = condition == "CONDITION_SUCCEEDED";
        string status = ready ? "running" : condition == "CONDITION_FAILED" ? "failed" : "starting";
        string uri = svc["uri"]?.ToString();
        int uptime = 0;
        if (ready && DateTimeOffset.TryParse(svc["createTime"]?.ToString(), out DateTimeOffset created))
        {
            uptime = (int)Math.Max(0, (DateTimeOffset.UtcNow - created).TotalSeconds);
        }
        string accelerator = svc["template"]?["nodeSelector"]?["accelerator"]?.ToString();
        return new CloudInstanceStatus
        {
            InstanceId = $"{region}/{name}",
            Status = status,
            GpuName = GoogleComputeProvider.DisplayGpu(accelerator),
            GpuCount = 1,
            CostPerHour = 0,
            UptimeSeconds = uptime,
            PublicUrl = (ready && !string.IsNullOrWhiteSpace(uri)) ? uri : null
        };
    }

    /// <summary>The region out of a service resource name such as <c>projects/p/locations/us-central1/services/x</c>.</summary>
    /// <param name="resourceName">Full resource name, or null.</param>
    internal static string RegionOf(string resourceName)
    {
        string[] parts = (resourceName ?? "").Split('/');
        int at = Array.IndexOf(parts, "locations");
        return at >= 0 && at + 1 < parts.Length ? parts[at + 1] : "";
    }

    /// <summary>The last segment of a resource name, such as the service name.</summary>
    /// <param name="resourceName">Resource name, or null.</param>
    internal static string LastSegment(string resourceName)
    {
        return GoogleComputeProvider.LastSegment(resourceName);
    }

    /// <summary>Splits a <c>region/name</c> instance ID. Throws a readable error for anything else.</summary>
    /// <param name="key">Instance ID.</param>
    internal static (string Region, string Name) SplitKey(string key)
    {
        if (!TrySplitKey(key, out (string Region, string Name) parts))
        {
            throw new SwarmReadableErrorException($"Cloud Run instance id '{key}' must look like region/name, such as us-central1/swarmui-worker.");
        }
        return parts;
    }

    /// <summary>Splits a <c>region/name</c> instance ID, returning false when it has another shape.</summary>
    /// <param name="key">Instance ID.</param>
    /// <param name="parts">Region and name, when the ID has the right shape.</param>
    internal static bool TrySplitKey(string key, out (string Region, string Name) parts)
    {
        return GoogleComputeProvider.TrySplitKey(key, out parts);
    }
}
