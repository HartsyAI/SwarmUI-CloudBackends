using FreneticUtilities.FreneticExtensions;
using Hartsy.Extensions.CloudBackends.Core;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;
using System.Net.Http;

namespace Hartsy.Extensions.CloudBackends.Providers.RunPod;

/// <summary><see cref="ICloudInstanceProvider"/> for RunPod on-demand GPU pods, on REST API v2 (https://api.runpod.io/v2). REST v1 retires 2026-11-15 and GraphQL in early 2027.
/// Starting resolves a pod (an explicit ID, else one found by name, else a new one), starts it if needed, waits for it to be RUNNING with live runtime,
/// then waits for SwarmUI on its proxy URL, https://{podId}-{port}.proxy.runpod.net.
/// Pods bill while running, so there is no keepalive: releasing stops or terminates the pod.</summary>
/// <param name="apiKey">RunPod API key.</param>
/// <param name="settings">How to find or create the pod.</param>
/// <param name="persistedId">Pod ID remembered from a previous run, used as a reattach hint once verified live. A stale one never blocks a fresh create.</param>
/// <param name="workerToken">Gateway token for the pod's SwarmUI worker, sent in its worker config when creating it.</param>
public class RunPodPodsProvider(string apiKey, RunPodPodsBackend.Settings settings, string persistedId = null, string workerToken = null) : ICloudInstanceProvider
{
    /// <summary>Statuses a pod never leaves on its own.</summary>
    static readonly string[] TerminalStatuses = ["ERROR", "TERMINATED"];

    /// <summary>Statuses of a pod that does not run and will not run unless something starts it: a connect gives up on these instead of waiting.</summary>
    static readonly string[] StoppedStatuses = ["EXITED", "PAUSED", "DEAD", "ERROR", "TERMINATED"];

    /// <summary>Pod this provider is bound to. Resolved on first wake.</summary>
    public string ActiveInstanceId { get; private set; } = settings.PodId;

    /// <inheritdoc/>
    public string ProviderName => "RunPod GPU Pods";

    /// <summary>Shared HTTP plumbing, with RunPod's well-known failure statuses mapped to actionable messages.</summary>
    readonly CloudApiClient Api = new("RunPodPods", "https://api.runpod.io/v2", apiKey, (status, detail) => status switch
    {
        401 => new SwarmReadableErrorException("RunPod API key was rejected (401). Check your key in User Settings -> API Keys."),
        402 => new SwarmReadableErrorException("RunPod reports an insufficient account balance (402). Add credit before starting pods."),
        422 => new SwarmReadableErrorException($"RunPod rejected the request as invalid (422): {detail}. This is a bug in the request rather than a capacity problem."),
        429 => new SwarmReadableErrorException("RunPod rate limited this request (429). Wait a moment and retry."),
        _ => null
    });

    /// <summary>Short-lived cache of the pod's status.</summary>
    readonly CloudStatusCache StatusCache = new();

    /// <inheritdoc/>
    /// <remarks>Before a pod is resolved, reports the remembered pod that the next Start would resume, such as one stopped before the card was edited, or null if there is none. Cached briefly unless <paramref name="forceRefresh"/> is set.</remarks>
    public async Task<CloudInstanceStatus> GetStatusAsync(bool forceRefresh = false, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(ActiveInstanceId) && string.IsNullOrWhiteSpace(persistedId))
        {
            return null;
        }
        return await StatusCache.GetAsync(forceRefresh, async () => StatusFromPod(string.IsNullOrWhiteSpace(ActiveInstanceId) ? await RememberedPodAsync(false, cancel) : await GetPodAsync(ActiveInstanceId, cancel)), cancel);
    }

    /// <summary>Projects RunPod's <c>GET /pods/{id}</c> response (https://docs.runpod.io/api-reference-v2/pods/get-a-pod) into the provider-neutral status.
    /// RunPod sends "gpu" and "runtime" as JSON null before provisioning, and a null JValue still throws on <c>?[...]</c>, so they are cast instead.</summary>
    CloudInstanceStatus StatusFromPod(JObject pod)
    {
        if (pod is null)
        {
            return null;
        }
        string podId = pod["id"]?.ToString() ?? ActiveInstanceId;
        return new CloudInstanceStatus
        {
            InstanceId = podId,
            Status = pod["status"]?.ToString() ?? "UNKNOWN",
            GpuName = (pod["gpu"] as JObject)?["id"]?.ToString(),
            GpuCount = (pod["gpu"] as JObject)?["count"]?.Value<int>() ?? 0,
            CostPerHour = pod["cost"]?.Value<double>() ?? 0,
            UptimeSeconds = (pod["runtime"] as JObject)?["uptime"]?.Value<int>() ?? 0,
            AllowedActions = [.. (pod["actions"] as JArray ?? []).Select(a => a.ToString())],
            PublicUrl = ProxyUrl(podId)
        };
    }

    /// <summary>The address RunPod's proxy serves a pod's SwarmUI at.</summary>
    string ProxyUrl(string podId)
    {
        return $"https://{podId}-{settings.SwarmUIPort}.proxy.runpod.net";
    }

    /// <inheritdoc/>
    public async Task ValidateAsync(CancellationToken cancel = default)
    {
        await Api.ApiAsync(HttpMethod.Get, "/pods", null, cancel);
        if (!string.IsNullOrWhiteSpace(ActiveInstanceId) && await GetPodAsync(ActiveInstanceId, cancel) is null)
        {
            throw new SwarmReadableErrorException($"RunPod pod '{ActiveInstanceId}' was not found on this account. Check the PodId backend setting.");
        }
    }

    /// <inheritdoc/>
    public Task<CloudInstanceInfo> StartInstanceAsync(int maxWaitSeconds, CancellationToken cancel = default)
    {
        return StartOrConnectAsync(maxWaitSeconds, mayStart: true, cancel);
    }

    /// <inheritdoc/>
    public async Task<CloudInstanceInfo> ConnectInstanceAsync(int maxWaitSeconds, CancellationToken cancel = default)
    {
        return string.IsNullOrWhiteSpace(ActiveInstanceId) ? null : await StartOrConnectAsync(maxWaitSeconds, mayStart: false, cancel);
    }

    /// <summary>Resolves (or creates) the pod, starts it if <paramref name="mayStart"/>, then waits for its SwarmUI. Without <paramref name="mayStart"/> it only waits.
    /// A live runtime is the readiness gate for the pod itself (it is null until RUNNING), but the proxy answers 502 while the container boots, so SwarmUI is waited on too.</summary>
    async Task<CloudInstanceInfo> StartOrConnectAsync(int maxWaitSeconds, bool mayStart, CancellationToken cancel)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(maxWaitSeconds);
        string podId = await ResolvePodAsync(cancel);
        JObject pod = await GetPodAsync(podId, cancel) ?? throw new SwarmReadableErrorException($"RunPod pod '{podId}' no longer exists.");
        string status = pod["status"]?.ToString() ?? "";
        Logs.Info($"[RunPodPods] Pod '{podId}' status={status}");
        if (status.Equals("TERMINATED", StringComparison.OrdinalIgnoreCase))
        {
            throw new SwarmReadableErrorException($"RunPod pod '{podId}' has been terminated and cannot be resumed. Clear 'PodId' to let Cloud Backends create a new one.");
        }
        if (!mayStart && StoppedStatuses.Contains(status, StringComparer.OrdinalIgnoreCase))
        {
            throw new SwarmReadableErrorException($"RunPod pod '{podId}' is {status}. Press Start to resume it, or Stop to release it.");
        }
        if (!status.Equals("RUNNING", StringComparison.OrdinalIgnoreCase))
        {
            if (mayStart && PodAllows(pod, "start"))
            {
                Logs.Info($"[RunPodPods] Starting pod '{podId}'...");
                await Api.ApiAsync(HttpMethod.Post, $"/pods/{podId}/action", new JObject { ["action"] = "start" }, cancel);
            }
            else if (status.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
            {
                throw new SwarmReadableErrorException($"RunPod pod '{podId}' is in an unrecoverable ERROR state. Terminate it and create a new one.");
            }
        }
        while (DateTime.UtcNow < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                pod = await GetPodAsync(podId, cancel);
                status = pod?["status"]?.ToString() ?? "";
                if (TerminalStatuses.Contains(status, StringComparer.OrdinalIgnoreCase))
                {
                    throw new SwarmReadableErrorException($"RunPod pod '{podId}' entered state {status} while starting. Check the pod's logs in the RunPod console.");
                }
                if (status.Equals("RUNNING", StringComparison.OrdinalIgnoreCase)
                    && pod["runtime"] is JObject runtime && (runtime["uptime"]?.Value<int>() ?? 0) > 0)
                {
                    if (IsRunningWithoutGpu(pod))
                    {
                        throw new SwarmReadableErrorException($"RunPod pod '{podId}' started without a GPU: its machine's GPU went to someone else while it was stopped. Delete it in the RunPod console. For a pod the card created, the next Start then creates a fresh one (Delete On Stop avoids this).");
                    }
                    Logs.Info($"[RunPodPods] Pod '{podId}' is running (uptime {runtime["uptime"]}s).");
                    break;
                }
                Logs.Verbose($"[RunPodPods] Pod '{podId}' status={status}, waiting for it to run...");
            }
            catch (SwarmReadableErrorException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logs.Verbose($"[RunPodPods] Pod poll error: {ex.Message}");
            }
            await Task.Delay(ICloudInstanceProvider.PollIntervalMs, cancel);
        }
        if (DateTime.UtcNow >= deadline)
        {
            throw new SwarmReadableErrorException($"RunPod pod '{podId}' did not reach a running state within {maxWaitSeconds}s.");
        }
        string publicUrl = ProxyUrl(podId);
        await Api.WaitForSwarmAsync(publicUrl, deadline, $"Check that the pod runs the Hartsy RunPod worker image and that port {settings.SwarmUIPort} is exposed as http.", workerToken, CloudApiClient.Http, cancel);
        string gpu = (pod?["gpu"] as JObject)?["id"]?.ToString();
        int gpuCount = (pod?["gpu"] as JObject)?["count"]?.Value<int>() ?? settings.GpuCount;
        Logs.Info($"[RunPodPods] SwarmUI is up on pod '{podId}' at {publicUrl}");
        return new CloudInstanceInfo
        {
            PublicUrl = publicUrl,
            InstanceId = podId,
            Description = string.IsNullOrWhiteSpace(gpu) ? "RunPod pod" : $"{gpuCount}x {gpu}"
        };
    }

    /// <summary>True if RunPod reports the pod with a GPU count of zero, as happens when a stopped pod resumes after its GPU was rented out.</summary>
    internal static bool IsRunningWithoutGpu(JObject pod)
    {
        return pod["gpu"] is JObject gpu && gpu["count"] is JValue count && count.Type == JTokenType.Integer && count.Value<int>() == 0;
    }

    /// <summary>True if the pod's published action list permits the given action.</summary>
    static bool PodAllows(JObject pod, string action)
    {
        return pod["actions"] is JArray actions && actions.Any(a => string.Equals(a.ToString(), action, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Releases the pod, stopping or terminating it per the settings.</summary>
    public async Task ReleaseInstanceAsync(CancellationToken cancel = default)
    {
        if (settings.DeleteOnStop && string.IsNullOrWhiteSpace(settings.PodId))
        {
            await TerminatePodAsync(cancel);
        }
        else
        {
            await StopPodAsync(cancel);
        }
    }

    /// <inheritdoc/>
    public async Task<CloudInstanceStatus> AdoptInstanceAsync(string instanceId, CancellationToken cancel = default)
    {
        JObject pod = string.IsNullOrWhiteSpace(instanceId) ? null : await GetPodAsync(instanceId.Trim(), cancel);
        if (!IsAdoptable(pod))
        {
            return null;
        }
        ActiveInstanceId = instanceId.Trim();
        Logs.Info($"[RunPodPods] Reattached pod '{ActiveInstanceId}' ({pod["status"]}), kept from an earlier SwarmUI run.");
        return StatusFromPod(pod);
    }

    /// <summary>True for a pod that still exists, whatever its state: running, still starting (SwarmUI can exit mid-start), or stopped since (from the
    /// RunPod console, or by the pod itself). The card holds it until Stop or a failsafe releases it, so a stopped pod is still terminated.</summary>
    internal static bool IsAdoptable(JObject pod)
    {
        return pod is not null && !string.Equals(pod["status"]?.ToString(), "TERMINATED", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True if an existing pod runs the configured image (or no image is configured, or it cannot be told). A pod left from
    /// before the image was changed is not reused: it is left as it is, since removing it is the owner's call. <paramref name="warn"/> logs why a pod is skipped.</summary>
    bool RunsConfiguredImage(JObject pod, bool warn = true)
    {
        string podImage = pod["image"]?.ToString();
        if (string.IsNullOrWhiteSpace(settings.ImageName) || !string.IsNullOrWhiteSpace(settings.TemplateId) || string.IsNullOrWhiteSpace(podImage)
            || string.Equals(podImage.Trim(), settings.ImageName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!warn)
        {
            return false;
        }
        Logs.Warning($"[RunPodPods] Not reusing pod '{pod["id"]}': it runs '{podImage}', not the configured '{settings.ImageName}'. It is left as it is; terminate it in the RunPod console if it is no longer needed.");
        return false;
    }

    /// <summary>Finds the pod to use: an explicit ID, else a remembered one, else a previously created pod by name, else creates one.
    /// A remembered ID is only a hint, verified before use. Existing pods are reused so every restart does not leave another billing pod behind.</summary>
    async Task<string> ResolvePodAsync(CancellationToken cancel)
    {
        if (!string.IsNullOrWhiteSpace(ActiveInstanceId))
        {
            return ActiveInstanceId;
        }
        if (!string.IsNullOrWhiteSpace(persistedId))
        {
            if (await RememberedPodAsync(true, cancel) is not null)
            {
                ActiveInstanceId = persistedId;
                Logs.Info($"[RunPodPods] Reattaching remembered pod '{ActiveInstanceId}'.");
                return ActiveInstanceId;
            }
            Logs.Debug($"[RunPodPods] Remembered pod '{persistedId}' is gone or terminal, ignoring it.");
        }
        foreach (JObject p in await ListPodsAsync(cancel))
        {
            if (string.Equals(p["name"]?.ToString(), settings.PodName, StringComparison.OrdinalIgnoreCase)
                && !TerminalStatuses.Contains(p["status"]?.ToString() ?? "", StringComparer.OrdinalIgnoreCase) && RunsConfiguredImage(p))
            {
                ActiveInstanceId = p["id"]?.ToString();
                Logs.Info($"[RunPodPods] Reusing existing pod '{ActiveInstanceId}' named '{settings.PodName}'.");
                return ActiveInstanceId;
            }
        }
        ActiveInstanceId = await CreatePodAsync(cancel);
        return ActiveInstanceId;
    }

    /// <summary>The remembered pod, if it still exists, is not terminal and runs the configured image, so a Start would resume it; else null.</summary>
    async Task<JObject> RememberedPodAsync(bool warn, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(persistedId))
        {
            return null;
        }
        JObject pod = await GetPodAsync(persistedId, cancel);
        if (pod is null || TerminalStatuses.Contains(pod["status"]?.ToString() ?? "", StringComparer.OrdinalIgnoreCase) || !RunsConfiguredImage(pod, warn))
        {
            return null;
        }
        return pod;
    }

    /// <summary>Creates a pod. v2 places one GPU type per call with no server-side fallback, so this orders candidates from the catalog and tries them until one is accepted.
    /// A network volume pins the data center. A 400 or 403 moves to the next candidate (it can mean no capacity or a bad request), and the last reason is reported if all fail.
    /// The request is never cancelled once sent, since a pod RunPod creates bills and losing its ID would leave it running.</summary>
    public async Task<string> CreatePodAsync(CancellationToken cancel = default)
    {
        string dataCenterId = settings.DataCenterId;
        if (!string.IsNullOrWhiteSpace(settings.NetworkVolumeId))
        {
            string volumeDc = await LookupVolumeDataCenterAsync(settings.NetworkVolumeId, cancel);
            if (!string.IsNullOrWhiteSpace(volumeDc))
            {
                if (!string.IsNullOrWhiteSpace(dataCenterId) && !dataCenterId.Equals(volumeDc, StringComparison.OrdinalIgnoreCase))
                {
                    Logs.Warning($"[RunPodPods] Overriding data center '{dataCenterId}' with '{volumeDc}', where network volume '{settings.NetworkVolumeId}' lives.");
                }
                dataCenterId = volumeDc;
            }
        }
        List<string> candidates = await GpuCandidatesAsync(dataCenterId, cancel);
        string lastDetail = null;
        foreach (string gpuId in candidates)
        {
            JObject body = BuildCreateBody(gpuId, dataCenterId);
            Logs.Info($"[RunPodPods] Creating pod '{settings.PodName}' on '{gpuId}'{(string.IsNullOrWhiteSpace(dataCenterId) ? "" : $" in {dataCenterId}")}...");
            try
            {
                cancel.ThrowIfCancellationRequested();
                JObject created = await Api.ApiAsync(HttpMethod.Post, "/pods", body, CancellationToken.None) as JObject;
                string id = created?["id"]?.ToString();
                if (string.IsNullOrWhiteSpace(id))
                {
                    throw new SwarmReadableErrorException($"RunPod accepted the pod creation but returned no ID. Response: {created}");
                }
                Logs.Info($"[RunPodPods] Created pod '{id}' on '{gpuId}'. It bills until stopped or terminated.");
                return id;
            }
            catch (CloudApiException ex) when (ex.Status == 400 || ex.Status == 403)
            {
                lastDetail = ex.Detail;
                Logs.Debug($"[RunPodPods] '{gpuId}' unavailable or rejected ({ex.Status}): {ex.Detail}");
            }
        }
        throw new SwarmReadableErrorException($"Could not create a RunPod pod on any candidate GPU ({string.Join(", ", candidates)}). Last reason: {(lastDetail ?? "unknown").TrimEnd('.')}. If this repeats for every GPU it usually means the request itself is wrong rather than capacity being short.");
    }

    /// <summary>Builds the create body. Only known v2 fields are sent, since the API rejects unknown ones.
    /// A CUDA 13 image sets <c>minCudaVersion</c> on the gpu object (a top-level field is rejected) so the pod cannot land on a host whose driver cannot load the backend's kernels.
    /// The worker config tells the worker its token, where the volume (and so the models) is mounted, and the port its gateway listens on. It is the pod's only env entry.</summary>
    JObject BuildCreateBody(string gpuTypeId, string dataCenterId)
    {
        JObject body = new()
        {
            ["name"] = settings.PodName,
            ["cloud"] = string.IsNullOrWhiteSpace(settings.CloudType) ? "SECURE" : settings.CloudType.ToUpperFast(),
            ["disk"] = Math.Max(1, settings.ContainerDiskGb),
            ["ports"] = new JArray($"{settings.SwarmUIPort}/http", "22/tcp"),
            ["gpu"] = new JObject { ["id"] = gpuTypeId, ["count"] = Math.Max(1, settings.GpuCount) }
        };
        if (!string.IsNullOrWhiteSpace(settings.TemplateId))
        {
            body["templateId"] = settings.TemplateId;
        }
        else
        {
            body["image"] = settings.ImageName;
            if (CloudBackendTypes.NeedsCuda13(settings.ImageName))
            {
                ((JObject)body["gpu"])["minCudaVersion"] = "13.0";
            }
        }
        if (!string.IsNullOrWhiteSpace(dataCenterId))
        {
            body["dataCenterIds"] = new JArray(dataCenterId);
        }
        if (!string.IsNullOrWhiteSpace(settings.NetworkVolumeId))
        {
            body["mounts"] = new JObject
            {
                ["network"] = new JArray(new JObject { ["volumeId"] = settings.NetworkVolumeId, ["path"] = settings.VolumeMountPath })
            };
        }
        else if (settings.VolumeGb > 0)
        {
            body["mounts"] = new JObject
            {
                ["persistent"] = new JObject { ["size"] = Math.Max(10, settings.VolumeGb), ["path"] = settings.VolumeMountPath }
            };
        }
        CloudWorkerConfig workerConfig = new(workerToken, settings.SwarmUIPort, settings.VolumeMountPath);
        body["env"] = new JObject { [CloudWorkerConfig.TransportKey] = workerConfig.Encode() };
        return body;
    }

    /// <summary>GPU types to attempt, in order. An explicit choice is used alone; otherwise the catalog is asked
    /// for types that are actually available for pods (in <paramref name="dataCenterId"/>, when the pod is pinned to one), cheapest first.</summary>
    public async Task<List<string>> GpuCandidatesAsync(string dataCenterId, CancellationToken cancel = default)
    {
        if (!string.IsNullOrWhiteSpace(settings.GpuTypeId))
        {
            return [settings.GpuTypeId];
        }
        string cloud = string.IsNullOrWhiteSpace(settings.CloudType) ? "SECURE" : settings.CloudType.ToUpperFast();
        List<string> ordered = OrderGpuCandidates(await ListGpusAsync(cloud, cancel), cloud, dataCenterId);
        if (ordered.Count == 0)
        {
            string where = string.IsNullOrWhiteSpace(dataCenterId) ? "" : $" in {dataCenterId} (where the network volume is)";
            throw new SwarmReadableErrorException($"RunPod reports no GPU types available for pods on the {cloud} cloud{where} right now. Try again later, set 'GpuTypeId' explicitly, or try the other cloud type.");
        }
        Logs.Info($"[RunPodPods] No GPU type set; trying available types{(string.IsNullOrWhiteSpace(dataCenterId) ? "" : $" in {dataCenterId}")} cheapest first: {string.Join(", ", ordered)}");
        return ordered;
    }

    /// <summary>The five cheapest GPU types in a catalog listing that are available, and when <paramref name="dataCenterId"/> is set,
    /// available in that data center. A pinned pod (a network volume pins it) can only be placed there, so GPUs elsewhere would only be refused.</summary>
    internal static List<string> OrderGpuCandidates(IEnumerable<JObject> gpus, string cloud, string dataCenterId)
    {
        List<(string Id, double Price)> usable = [];
        foreach (JObject gpu in gpus.Where(g => !IsUnavailable(g)))
        {
            if (!string.IsNullOrWhiteSpace(dataCenterId) && !(gpu["dataCenters"] as JArray ?? []).Any(d => string.Equals(d["id"]?.ToString(), dataCenterId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            string id = gpu["id"]?.ToString();
            double price = gpu["price"]?[cloud.ToLowerFast()]?.Value<double>() ?? double.MaxValue;
            if (!string.IsNullOrWhiteSpace(id))
            {
                usable.Add((id, price));
            }
        }
        return [.. usable.OrderBy(g => g.Price).Select(g => g.Id).Take(5)];
    }

    /// <summary>Gathers what the settings form offers as choices: available GPU types with hourly price (cheapest first), pods, network volumes, pod-capable templates and data centers.
    /// A section that fails comes back empty, so one unavailable catalog does not blank the form.</summary>
    public async Task<JObject> ListAccountOptionsAsync(string cloud, CancellationToken cancel = default)
    {
        string priceKey = cloud.ToLowerFast();
        return new JObject
        {
            ["cloud"] = cloud,
            ["gpus"] = await Api.ListOrEmptyAsync("GPU types", async () => (await ListGpusAsync(cloud, cancel)).Where(g => !IsUnavailable(g)).Select(g => new JObject
            {
                ["id"] = g["id"]?.ToString(),
                ["name"] = g["name"]?.ToString(),
                ["memory_gb"] = g["memory"]?.Value<int>(),
                ["price_per_hr"] = g["price"]?[priceKey]?.Value<double>(),
                ["max_count"] = g["maxCount"]?[priceKey]?.Value<int>(),
                ["availability"] = g["availability"]?.ToString() ?? "UNKNOWN",
                ["data_centers"] = new JArray((g["dataCenters"] as JArray ?? []).Select(d => d["id"]?.ToString()).Where(d => d is not null))
            }).OrderBy(g => g["price_per_hr"]?.Value<double?>() ?? double.MaxValue)),
            ["network_volumes"] = await Api.ListOrEmptyAsync("network volumes", async () => (await ListVolumesAsync(cancel)).Select(v => new JObject
            {
                ["id"] = v["id"]?.ToString(),
                ["name"] = v["name"]?.ToString(),
                ["size_gb"] = v["size"]?.Value<int>(),
                ["data_center"] = v["dataCenter"]?.ToString()
            })),
            ["templates"] = await Api.ListOrEmptyAsync("templates", async () => (await ListAsync("/templates", "templates", cancel)).Where(t => (bool?)t["serverless"] is not true).Select(t => new JObject
            {
                ["id"] = t["id"]?.ToString(),
                ["name"] = t["name"]?.ToString(),
                ["image"] = t["image"]?.ToString()
            })),
            ["data_centers"] = await Api.ListOrEmptyAsync("data centers", async () => (await ListAsync("/catalog/datacenters", "dataCenters", cancel)).Select(d => new JObject { ["id"] = d["id"]?.ToString(), ["name"] = d["name"]?.ToString() })),
            ["pods"] = await Api.ListOrEmptyAsync("pods", async () => (await ListPodsAsync(cancel)).Select(p => new JObject
            {
                ["id"] = p["id"]?.ToString(),
                ["name"] = p["name"]?.ToString(),
                ["status"] = p["status"]?.ToString(),
                ["gpu"] = (p["gpu"] as JObject)?["id"]?.ToString(),
                ["cost_per_hr"] = p["cost"]?.Value<double>()
            }))
        };
    }

    /// <summary>The catalog's GPU types with their price and availability for pods on a cloud. On the secure cloud, where and whether each type is in stock comes from the
    /// data center catalog instead, since the GPU catalog's own availability and data center lists disagree with what RunPod will actually place (https://docs.runpod.io/api-reference-v2/catalog).
    /// If the data center catalog cannot be read, the GPU catalog's own figures are used.</summary>
    async Task<IEnumerable<JObject>> ListGpusAsync(string cloud, CancellationToken cancel)
    {
        IEnumerable<JObject> gpus = await ListAsync($"/catalog/gpus?include=AVAILABILITY&product=POD&cloud={cloud}", "gpus", cancel);
        if (cloud != "SECURE")
        {
            return gpus;
        }
        try
        {
            return ApplyDataCenterStock(gpus, await ListAsync("/catalog/datacenters?include=GPU_AVAILABILITY", "dataCenters", cancel));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logs.Verbose($"[RunPodPods] Could not read per-data-center GPU stock, using the GPU catalog's: {ex.Message}");
            return gpus;
        }
    }

    /// <summary>Availability ranks, worst first, for picking a GPU type's best availability across data centers.</summary>
    static readonly string[] AvailabilityRanks = ["NONE", "LOW", "MEDIUM", "HIGH"];

    /// <summary>Rewrites each GPU type's <c>dataCenters</c> to the data centers whose <c>gpuAvailability</c> lists it in stock, and its <c>availability</c> to the best of those (NONE when none).</summary>
    internal static List<JObject> ApplyDataCenterStock(IEnumerable<JObject> gpus, IEnumerable<JObject> dataCenters)
    {
        Dictionary<string, List<(string DataCenter, string Availability)>> stock = new(StringComparer.OrdinalIgnoreCase);
        foreach (JObject dc in dataCenters)
        {
            string dcId = dc["id"]?.ToString();
            foreach (JObject entry in (dc["gpuAvailability"] as JArray ?? []).OfType<JObject>())
            {
                string gpuId = entry["id"]?.ToString();
                string availability = entry["availability"]?.ToString()?.ToUpperFast() ?? "NONE";
                if (string.IsNullOrWhiteSpace(dcId) || string.IsNullOrWhiteSpace(gpuId) || availability == "NONE")
                {
                    continue;
                }
                if (!stock.TryGetValue(gpuId, out List<(string DataCenter, string Availability)> list))
                {
                    list = [];
                    stock[gpuId] = list;
                }
                list.Add((dcId, availability));
            }
        }
        List<JObject> result = [];
        foreach (JObject gpu in gpus)
        {
            JObject copy = (JObject)gpu.DeepClone();
            List<(string DataCenter, string Availability)> inStock = stock.GetValueOrDefault(copy["id"]?.ToString() ?? "") ?? [];
            copy["dataCenters"] = new JArray(inStock.Select(s => new JObject { ["id"] = s.DataCenter }));
            copy["availability"] = inStock.Count == 0 ? "NONE" : inStock.Select(s => s.Availability).MaxBy(a => Array.IndexOf(AvailabilityRanks, a));
            result.Add(copy);
        }
        return result;
    }

    /// <summary>True if the catalog says none of this GPU type can be rented.</summary>
    static bool IsUnavailable(JObject gpu)
    {
        return string.Equals(gpu["availability"]?.ToString(), "NONE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The account's network volumes.</summary>
    Task<IEnumerable<JObject>> ListVolumesAsync(CancellationToken cancel)
    {
        return ListAsync("/network-volumes", "networkVolumes", cancel);
    }

    /// <summary>Finds the data center a network volume lives in, so the pod can be placed alongside it.</summary>
    async Task<string> LookupVolumeDataCenterAsync(string volumeId, CancellationToken cancel)
    {
        try
        {
            JObject volume = (await ListVolumesAsync(cancel)).FirstOrDefault(v => string.Equals(v["id"]?.ToString(), volumeId, StringComparison.OrdinalIgnoreCase));
            if (volume is not null)
            {
                return volume["dataCenter"]?.ToString();
            }
            Logs.Warning($"[RunPodPods] Network volume '{volumeId}' was not found on this account.");
        }
        catch (Exception ex)
        {
            Logs.Verbose($"[RunPodPods] Could not look up network volume data center: {ex.Message}");
        }
        return null;
    }

    /// <summary>Gets a pod by ID, or null if it does not exist.</summary>
    public async Task<JObject> GetPodAsync(string podId, CancellationToken cancel = default)
    {
        return await Api.ApiAsync(HttpMethod.Get, $"/pods/{podId}", null, cancel, allowNotFound: true) as JObject;
    }

    /// <summary>Lists all pods on the account.</summary>
    public Task<IEnumerable<JObject>> ListPodsAsync(CancellationToken cancel = default)
    {
        return ListAsync("/pods", "pods", cancel);
    }

    /// <summary>Gets the objects RunPod lists at <paramref name="path"/> under <paramref name="key"/>.</summary>
    async Task<IEnumerable<JObject>> ListAsync(string path, string key, CancellationToken cancel)
    {
        JToken response = await Api.ApiAsync(HttpMethod.Get, path, null, cancel);
        return (response?[key] as JArray ?? []).OfType<JObject>();
    }

    /// <summary>Stops the pod, releasing compute but keeping its disk so it can be started again.</summary>
    public async Task StopPodAsync(CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(ActiveInstanceId))
        {
            return;
        }
        try
        {
            await StopByIdAsync(ActiveInstanceId, cancel);
        }
        catch (CloudApiException ex) when (ex.Status == 409)
        {
            Logs.Verbose($"[RunPodPods] Pod '{ActiveInstanceId}' cannot be stopped from its current state: {ex.Detail}");
        }
    }

    /// <summary>Permanently destroys the pod and its container disk, then unbinds from it so the next Start creates a fresh one. A network volume is only detached.</summary>
    public async Task TerminatePodAsync(CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(ActiveInstanceId))
        {
            return;
        }
        Logs.Info($"[RunPodPods] Terminating pod '{ActiveInstanceId}'...");
        await Api.ApiAsync(HttpMethod.Delete, $"/pods/{ActiveInstanceId}", null, cancel, allowNotFound: true);
        ActiveInstanceId = "";
    }

    /// <inheritdoc/>
    public async Task<List<JObject>> ListManagedRunningAsync(ICollection<string> knownIds, CancellationToken cancel = default)
    {
        List<JObject> result = [];
        foreach (JObject pod in await ListPodsAsync(cancel))
        {
            string name = pod["name"]?.ToString() ?? "";
            string status = pod["status"]?.ToString() ?? "";
            if ((name.StartsWith(CloudBackendsBackend.ManagedNamePrefix, StringComparison.OrdinalIgnoreCase) || knownIds.Contains(pod["id"]?.ToString() ?? "")) && status.Equals("RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new JObject { ["id"] = pod["id"], ["name"] = name, ["status"] = status, ["cost_per_hr"] = pod["cost"] });
            }
        }
        return result;
    }

    /// <inheritdoc/>
    public async Task StopByIdAsync(string podId, CancellationToken cancel = default)
    {
        Logs.Info($"[RunPodPods] Stopping pod '{podId}'...");
        await Api.ApiAsync(HttpMethod.Post, $"/pods/{podId}/action", new JObject { ["action"] = "stop" }, cancel, allowNotFound: true);
    }
}
