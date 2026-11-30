using Hartsy.Extensions.CloudBackends.Core;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;
using System.Net.Http;
using System.Net.Sockets;

namespace Hartsy.Extensions.CloudBackends.Providers.VastAI;

/// <summary><see cref="ICloudInstanceProvider"/> for Vast.ai rented instances, on the console REST API (https://console.vast.ai), checked against the official `vastai` Python SDK.
/// Vast has no proxy domain: a port is reached at {public_ipaddr}:{mapped_external_port}, which is assigned randomly after creation, and a port is exposed by a Docker -p flag key in the create <c>env</c> ("-p {port}:{port}": "1") rather than a ports field.
/// Starting resolves an instance (an explicit ID, else one found by label, else a new one on the cheapest matching offer), issues a start, waits for it to run with an IP and mapped port,
/// checks that the host actually forwards the port (else destroys a just-created instance and rents another machine), then waits for SwarmUI itself.
/// Instances bill while running, so there is no keepalive: releasing stops or destroys the instance.</summary>
/// <param name="apiKey">Vast.ai API key.</param>
/// <param name="settings">How to find or create the instance.</param>
/// <param name="persistedId">Instance ID remembered from a previous run, used as a reattach hint once verified live. A stale one never blocks a fresh create.</param>
/// <param name="workerToken">Gateway token for the instance's SwarmUI worker, sent in its worker config when creating it.</param>
public class VastAIInstanceProvider(string apiKey, VastAIInstanceBackend.Settings settings, string persistedId = null, string workerToken = null) : ICloudInstanceProvider
{
    /// <summary>Instance this provider is bound to. Resolved on first wake.</summary>
    public string ActiveInstanceId { get; private set; } = settings.InstanceId;

    /// <inheritdoc/>
    public string ProviderName => "Vast.ai Instances";

    /// <summary>Shared HTTP plumbing, with Vast's well-known failure statuses mapped to actionable messages.</summary>
    readonly CloudApiClient Api = new("VastAI Instances", "https://console.vast.ai", apiKey, (status, detail) => status switch
    {
        401 => new SwarmReadableErrorException("Vast.ai API key was rejected (401). Check your key in User Settings -> API Keys."),
        _ => null
    });

    /// <summary>Short-lived cache of the instance's status.</summary>
    readonly CloudStatusCache StatusCache = new();

    /// <summary>Fewest direct ports an offer's host may have.</summary>
    public const int MinDirectPorts = 64;

    /// <summary>How long a running instance's port may refuse to accept connections before its host is judged unreachable.</summary>
    public const int PortReachSeconds = 180;

    /// <summary>Hosts tried per start: a created instance on an unreachable host is destroyed and another machine rented.</summary>
    public const int MaxHostAttempts = 3;

    /// <summary>Instance created by the current start attempt, if any. Only those may be destroyed and replaced.</summary>
    string CreatedInstanceId;

    /// <summary>Machines whose hosts never forwarded the port, skipped when picking an offer.</summary>
    readonly HashSet<string> SkippedMachines = [];

    /// <inheritdoc/>
    /// <remarks>Before an instance is resolved, reports the remembered instance that the next Start would resume, such as one stopped before the card was edited, or null if there is none. Cached briefly unless <paramref name="forceRefresh"/> is set.</remarks>
    public async Task<CloudInstanceStatus> GetStatusAsync(bool forceRefresh = false, CancellationToken cancel = default)
    {
        string id = string.IsNullOrWhiteSpace(ActiveInstanceId) ? persistedId : ActiveInstanceId;
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }
        return await StatusCache.GetAsync(forceRefresh, async () => StatusFromInstance(await GetInstanceAsync(id, cancel)), cancel);
    }

    /// <summary>Projects Vast's <c>GET /instances/{id}/</c> response into the provider-neutral status. The status word is display-only, since Vast documents no enum,
    /// so readiness is gated on connectivity instead: an IP and mapped port, then SwarmUI answering. The port map is Docker-inspect shaped, <c>ports["7801/tcp"] = [{ "HostPort": "..." }]</c>.</summary>
    CloudInstanceStatus StatusFromInstance(JObject inst)
    {
        if (inst is null)
        {
            return null;
        }
        string ip = inst["public_ipaddr"]?.ToString();
        int? mappedPort = null;
        if (inst["ports"] is JObject ports && ports[$"{settings.SwarmUIPort}/tcp"] is JArray bindings && bindings.Count > 0)
        {
            string hostPort = bindings[0]?["HostPort"]?.ToString();
            if (int.TryParse(hostPort, out int parsed))
            {
                mappedPort = parsed;
            }
        }
        return new CloudInstanceStatus
        {
            InstanceId = inst["id"]?.ToString(),
            Status = inst["actual_status"]?.ToString() ?? "unknown",
            GpuName = inst["gpu_name"]?.ToString(),
            GpuCount = ((int?)inst["num_gpus"]) ?? 0,
            CostPerHour = ((double?)inst["dph_total"]) ?? 0,
            UptimeSeconds = (int)((((double?)inst["uptime_mins"]) ?? 0) * 60),
            PublicUrl = (!string.IsNullOrWhiteSpace(ip) && mappedPort is not null) ? $"https://{ip}:{mappedPort}" : null
        };
    }

    /// <inheritdoc/>
    public async Task ValidateAsync(CancellationToken cancel = default)
    {
        await Api.ApiAsync(HttpMethod.Get, "/api/v0/users/current/", null, cancel);
        if (!string.IsNullOrWhiteSpace(ActiveInstanceId) && await GetInstanceAsync(ActiveInstanceId, cancel) is null)
        {
            throw new SwarmReadableErrorException($"Vast.ai instance '{ActiveInstanceId}' was not found on this account. Check the InstanceId backend setting.");
        }
    }

    /// <inheritdoc/>
    /// <remarks>Tries up to <see cref="MaxHostAttempts"/> hosts: a created instance whose host never forwards the port is destroyed and another machine rented.</remarks>
    public async Task<CloudInstanceInfo> StartInstanceAsync(int maxWaitSeconds, CancellationToken cancel = default)
    {
        for (int attempt = 1; ; attempt++)
        {
            CreatedInstanceId = null;
            CloudInstanceInfo started = await StartOnceAsync(maxWaitSeconds, attempt < MaxHostAttempts, cancel);
            if (started is not null)
            {
                return started;
            }
        }
    }

    /// <summary>Starts (creating if needed) and waits for the instance. Returns null if it rented an unreachable host and destroyed it, so the caller can try another.
    /// The start is always issued, tolerating a 400 or 409 for an instance already running, since Vast publishes no list of allowed actions. A restarted instance reads "exited" until its host acts on the start, so that is fatal only after 90s.
    /// The address is assigned while the image is still pulling, so it waits for "running". Some hosts map the port but never forward it; a port that never accepts a connection means the host, not the worker.
    /// The mapped port answers before the container is listening, so SwarmUI itself is waited on last.</summary>
    async Task<CloudInstanceInfo> StartOnceAsync(int maxWaitSeconds, bool mayRedraw, CancellationToken cancel)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(maxWaitSeconds);
        string instanceId = await ResolveInstanceAsync(cancel);
        JObject inst = await GetInstanceAsync(instanceId, cancel) ?? throw new SwarmReadableErrorException($"Vast.ai instance '{instanceId}' no longer exists.");
        Logs.Info($"[VastAI Instances] Instance '{instanceId}' status={inst["actual_status"]}");
        try
        {
            await Api.ApiAsync(HttpMethod.Put, $"/api/v0/instances/{instanceId}/", new JObject { ["state"] = "running" }, cancel);
        }
        catch (CloudApiException ex) when (ex.Status is 400 or 409)
        {
            Logs.Verbose($"[VastAI Instances] Start on '{instanceId}' returned {ex.Status} (likely already running): {ex.Detail}");
        }
        CloudInstanceStatus liveStatus = null;
        string lastState = null;
        DateTime stoppedIsFatalAfter = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                JObject polled = await GetInstanceAsync(instanceId, cancel);
                liveStatus = StatusFromInstance(polled);
                string message = polled?["status_msg"]?.ToString()?.Trim();
                string state = $"{liveStatus?.Status}{(string.IsNullOrWhiteSpace(message) ? "" : $": {message}")}";
                if (state != lastState)
                {
                    Logs.Info($"[VastAI Instances] Instance '{instanceId}' {state}");
                    lastState = state;
                }
                if (liveStatus?.Status is "exited" or "offline" && DateTime.UtcNow > stoppedIsFatalAfter)
                {
                    throw new SwarmReadableErrorException($"Vast.ai instance '{instanceId}' stopped while starting ({state}). Check the instance's logs in the Vast.ai console.");
                }
                if (liveStatus?.PublicUrl is not null && liveStatus.Status == "running")
                {
                    Logs.Info($"[VastAI Instances] Instance '{instanceId}' is running at {liveStatus.PublicUrl}.");
                    break;
                }
            }
            catch (SwarmReadableErrorException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logs.Verbose($"[VastAI Instances] Instance poll error: {ex.Message}");
            }
            await Task.Delay(ICloudInstanceProvider.PollIntervalMs, cancel);
        }
        if (liveStatus?.PublicUrl is null || liveStatus.Status != "running")
        {
            throw new SwarmReadableErrorException($"Vast.ai instance '{instanceId}' was not running with public networking (an IP and a mapped port {settings.SwarmUIPort}) within {maxWaitSeconds}s{(lastState is null ? "" : $" (last: {lastState})")}.");
        }
        if (!await WaitForPortAsync(liveStatus.PublicUrl, Min(deadline, DateTime.UtcNow.AddSeconds(PortReachSeconds)), cancel))
        {
            string machineId = (await GetInstanceAsync(instanceId, cancel))?["machine_id"]?.ToString();
            if (!mayRedraw || CreatedInstanceId != instanceId)
            {
                throw new SwarmReadableErrorException($"Vast.ai instance '{instanceId}' is running, but its port {liveStatus.PublicUrl} never accepted a connection, so that host's network does not reach it. Destroy the instance and start again to rent a different machine.");
            }
            Logs.Warning($"[VastAI Instances] Instance '{instanceId}' (machine {machineId}) never accepted a connection on {liveStatus.PublicUrl}; destroying it and renting a different machine.");
            if (!string.IsNullOrWhiteSpace(machineId))
            {
                SkippedMachines.Add(machineId);
            }
            await DestroyInstanceAsync(cancel);
            return null;
        }
        await Api.WaitForSwarmAsync(liveStatus.PublicUrl, deadline, $"Check that SwarmUI is installed and listening on port {settings.SwarmUIPort}, and that '-p {settings.SwarmUIPort}:{settings.SwarmUIPort}' actually applied (some Vast templates strip extra docker options).", workerToken, VastTls.Http, cancel);
        Logs.Info($"[VastAI Instances] SwarmUI is up on instance '{instanceId}' at {liveStatus.PublicUrl}");
        return new CloudInstanceInfo
        {
            PublicUrl = liveStatus.PublicUrl,
            InstanceId = instanceId,
            Description = string.IsNullOrWhiteSpace(liveStatus.GpuName) ? "Vast.ai instance" : $"{Math.Max(1, liveStatus.GpuCount)}x {liveStatus.GpuName}"
        };
    }

    /// <summary>Releases the instance, stopping or destroying it per the settings.</summary>
    public async Task ReleaseInstanceAsync(CancellationToken cancel = default)
    {
        if (settings.DeleteOnStop && string.IsNullOrWhiteSpace(settings.InstanceId))
        {
            await DestroyInstanceAsync(cancel);
        }
        else
        {
            await StopInstanceRawAsync(cancel);
        }
    }

    /// <summary>Finds the instance to use: an explicit ID, else a remembered one, else a previously created one by label, else creates one.
    /// A remembered ID is only a hint, verified before use. Existing instances are reused so every restart does not leave another billing instance behind.</summary>
    async Task<string> ResolveInstanceAsync(CancellationToken cancel)
    {
        if (!string.IsNullOrWhiteSpace(ActiveInstanceId))
        {
            return ActiveInstanceId;
        }
        if (!string.IsNullOrWhiteSpace(persistedId))
        {
            if (await GetInstanceAsync(persistedId, cancel) is not null)
            {
                ActiveInstanceId = persistedId;
                Logs.Info($"[VastAI Instances] Reattaching remembered instance '{ActiveInstanceId}'.");
                return ActiveInstanceId;
            }
            Logs.Debug($"[VastAI Instances] Remembered instance '{persistedId}' is gone, ignoring it.");
        }
        foreach (JObject row in await ListInstancesAsync(cancel))
        {
            if (string.Equals(row["label"]?.ToString(), settings.Label, StringComparison.OrdinalIgnoreCase))
            {
                ActiveInstanceId = row["id"]?.ToString();
                Logs.Info($"[VastAI Instances] Reusing existing instance '{ActiveInstanceId}' labeled '{settings.Label}'.");
                return ActiveInstanceId;
            }
        }
        ActiveInstanceId = await CreateInstanceAsync(cancel);
        CreatedInstanceId = ActiveInstanceId;
        return ActiveInstanceId;
    }

    /// <summary>Creates an instance on the cheapest matching offer, picked at create time since a specific offer is one machine's slot and goes stale within minutes.
    /// Its env holds the worker config and the docker <c>-p</c> option that opens the port, since Vast's create has no ports field.
    /// Without a template it sends <c>runtype: args</c> so the image's own entrypoint runs; Vast's default, "ssh", replaces it with an SSH server and the worker never starts.
    /// The request is never cancelled once sent, since an instance Vast rents bills and losing its ID would leave it running.</summary>
    public async Task<string> CreateInstanceAsync(CancellationToken cancel = default)
    {
        string gpuName = settings.GpuName;
        JArray offers = await SearchOffersAsync(gpuName, gpuName.Length > 0 ? 0 : DefaultMinGpuRamMb, cancel);
        string offerId = offers.FirstOrDefault(o => !SkippedMachines.Contains(o["machine_id"]?.ToString() ?? ""))?["id"]?.ToString()
            ?? throw new SwarmReadableErrorException(gpuName.Length > 0
                ? $"No Vast.ai machine with a {gpuName} is available to rent right now. Pick another GPU, or '(cheapest available)'."
                : "No Vast.ai machine matched the default search (one GPU with at least 16 GB of VRAM). Pick a GPU from the list, or try again later.");
        CloudWorkerConfig workerConfig = new(workerToken, settings.SwarmUIPort, settings.VolumeMountPath);
        JObject env = new()
        {
            [CloudWorkerConfig.TransportKey] = workerConfig.Encode(),
            [$"-p {settings.SwarmUIPort}:{settings.SwarmUIPort}"] = "1"
        };
        JObject body = new()
        {
            ["client_id"] = "me",
            ["label"] = settings.Label,
            ["disk"] = Math.Max(1, settings.DiskGb),
            ["env"] = env
        };
        if (!string.IsNullOrWhiteSpace(settings.TemplateHashId))
        {
            body["template_hash_id"] = settings.TemplateHashId;
        }
        else
        {
            body["image"] = settings.Image;
            body["runtype"] = "args";
        }
        if (!string.IsNullOrWhiteSpace(settings.NetworkVolumeId))
        {
            body["volume_info"] = new JObject
            {
                ["create_new"] = false,
                ["volume_id"] = settings.NetworkVolumeId,
                ["mount_path"] = string.IsNullOrWhiteSpace(settings.VolumeMountPath) ? "/workspace" : settings.VolumeMountPath
            };
        }
        Logs.Info($"[VastAI Instances] Creating instance '{settings.Label}' from offer '{offerId}'...");
        cancel.ThrowIfCancellationRequested();
        JObject created = await Api.ApiAsync(HttpMethod.Put, $"/api/v0/asks/{offerId}/", body, CancellationToken.None) as JObject;
        if (created?["success"]?.Value<bool>() is not true)
        {
            throw new SwarmReadableErrorException($"Vast.ai rejected the instance creation: {created}");
        }
        string id = created["new_contract"]?.ToString();
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new SwarmReadableErrorException($"Vast.ai accepted the instance creation but returned no ID. Response: {created}");
        }
        Logs.Info($"[VastAI Instances] Created instance '{id}' from offer '{offerId}'. It bills until stopped or destroyed.");
        return id;
    }

    /// <summary>Least VRAM, in MB as Vast reports it, for '(cheapest available)': enough for a 16 GB card, which most models need.</summary>
    public const double DefaultMinGpuRamMb = 15000;

    /// <summary>Searches on-demand single-GPU offers (the worker uses one), cheapest first, among rentable, verified, non-external listings, narrowed by <paramref name="gpuName"/> and <paramref name="minGpuRamMb"/> when given.
    /// Hosts need <see cref="MinDirectPorts"/> direct ports, as Vast's own instance QA requires, since fewer usually means a proxy or VPN that never forwards the mapped port, and a CUDA 13 driver for images that need it.
    /// Ordering and the GPU name are applied client-side: Vast's /bundles/ validation rejects the CLI's own order shape, and a filter it ignored must never rent the wrong GPU.</summary>
    public async Task<JArray> SearchOffersAsync(string gpuName = null, double minGpuRamMb = 0, CancellationToken cancel = default)
    {
        JObject query = new()
        {
            ["num_gpus"] = new JObject { ["eq"] = 1 },
            ["limit"] = 500,
            ["verified"] = new JObject { ["eq"] = true },
            ["external"] = new JObject { ["eq"] = false },
            ["rentable"] = new JObject { ["eq"] = true },
            ["rented"] = new JObject { ["eq"] = false },
            ["type"] = "on-demand",
            ["allocated_storage"] = Math.Max(1, settings.DiskGb),
            ["direct_port_count"] = new JObject { ["gte"] = MinDirectPorts }
        };
        if (string.IsNullOrWhiteSpace(settings.TemplateHashId) && CloudBackendTypes.NeedsCuda13(settings.Image))
        {
            query["cuda_max_good"] = new JObject { ["gte"] = 13.0 };
        }
        if (!string.IsNullOrWhiteSpace(gpuName))
        {
            query["gpu_name"] = new JObject { ["eq"] = gpuName };
        }
        if (minGpuRamMb > 0)
        {
            query["gpu_ram"] = new JObject { ["gte"] = minGpuRamMb };
        }
        JObject resp = await Api.ApiAsync(HttpMethod.Post, "/api/v0/bundles/", query, cancel) as JObject;
        JArray offers = resp?["offers"] as JArray ?? [];
        return [.. offers.Where(o => string.IsNullOrWhiteSpace(gpuName) || string.Equals(o["gpu_name"]?.ToString(), gpuName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(o => ((double?)o["dph_total"]) ?? double.MaxValue)];
    }

    /// <summary>Gathers what the settings form offers as choices: GPU models on offer with their lowest price, the account's instances, templates and network volumes.
    /// A part that fails comes back empty, so one unavailable list does not blank the form. Some API keys may not list volumes, which only leaves that dropdown empty.</summary>
    public async Task<JObject> ListAccountOptionsAsync(CancellationToken cancel = default)
    {
        return new JObject
        {
            ["gpus"] = await Api.ListOrEmptyAsync("offers", async () => GroupOffersByGpu(await SearchOffersAsync(cancel: cancel))),
            ["network_volumes"] = await Api.ListOrEmptyAsync("network volumes", () => ListVolumesAsync(cancel)),
            ["instances"] = await Api.ListOrEmptyAsync("instances", async () => (await ListInstancesAsync(cancel)).Select(i => new JObject
            {
                ["id"] = i["id"]?.ToString(),
                ["label"] = i["label"]?.ToString(),
                ["status"] = (i["actual_status"] ?? i["cur_state"])?.ToString(),
                ["gpu"] = i["gpu_name"]?.ToString(),
                ["num_gpus"] = (int?)i["num_gpus"]
            })),
            ["templates"] = await Api.ListOrEmptyAsync("templates", () => ListOwnTemplatesAsync(cancel))
        };
    }

    /// <summary>The account's network volumes, or none if this API key may not list them.</summary>
    async Task<IEnumerable<JObject>> ListVolumesAsync(CancellationToken cancel)
    {
        try
        {
            JToken resp = await Api.ApiAsync(HttpMethod.Get, "/api/v0/volumes?owner=me&type=network_volume", null, cancel);
            return (resp?["volumes"] as JArray ?? []).OfType<JObject>().Select(v => new JObject { ["id"] = v["id"]?.ToString(), ["name"] = v["name"]?.ToString(), ["size_gb"] = (int?)v["size"] });
        }
        catch (CloudApiException ex) when (ex.Status is 401 or 403)
        {
            Logs.Debug($"[VastAI Instances] This API key cannot list network volumes ({ex.Status}); the volume list stays empty.");
            return [];
        }
    }

    /// <summary>One entry per GPU model in <paramref name="offers"/>: its name, VRAM in GB (Vast reports MB), lowest price per hour and how many machines offer it.</summary>
    internal static List<JObject> GroupOffersByGpu(JArray offers)
    {
        List<JObject> gpus = [];
        foreach (IGrouping<string, JToken> group in offers.Where(o => !string.IsNullOrWhiteSpace(o["gpu_name"]?.ToString())).GroupBy(o => o["gpu_name"].ToString()))
        {
            gpus.Add(new JObject
            {
                ["name"] = group.Key,
                ["gpu_ram"] = Math.Round((group.Max(o => (double?)o["gpu_ram"]) ?? 0) / 1000),
                ["min_price"] = group.Min(o => (double?)o["dph_total"]),
                ["offers"] = group.Count()
            });
        }
        return gpus;
    }

    /// <summary>The account's own templates. Vast's template search also returns public ones, so the result is filtered to this user.</summary>
    async Task<IEnumerable<JObject>> ListOwnTemplatesAsync(CancellationToken cancel)
    {
        string userId = (await Api.ApiAsync(HttpMethod.Get, "/api/v0/users/current/", null, cancel))?["id"]?.ToString();
        if (!long.TryParse(userId, out long userNumber))
        {
            return [];
        }
        string filters = Uri.EscapeDataString(new JObject { ["creator_id"] = new JObject { ["eq"] = userNumber } }.ToString(Newtonsoft.Json.Formatting.None));
        JToken resp = await Api.ApiAsync(HttpMethod.Get, $"/api/v0/template/?select_filters={filters}", null, cancel);
        List<JObject> templates = [];
        foreach (JObject tpl in (resp?["templates"] as JArray ?? []).OfType<JObject>())
        {
            if (!string.Equals(tpl["creator_id"]?.ToString(), userId, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(tpl["hash_id"]?.ToString()))
            {
                continue;
            }
            string image = tpl["image"]?.ToString();
            string tag = tpl["tag"]?.ToString();
            templates.Add(new JObject
            {
                ["id"] = tpl["hash_id"].ToString(),
                ["name"] = tpl["name"]?.ToString(),
                ["image"] = string.IsNullOrWhiteSpace(tag) || (image?.Contains(':') ?? false) ? image : $"{image}:{tag}"
            });
        }
        return templates;
    }

    /// <summary>Lists the account's instances, one page, which is plenty for finding one by label. The v1 endpoint takes its filters as JSON-encoded query parameters, not a body.</summary>
    public async Task<IEnumerable<JObject>> ListInstancesAsync(CancellationToken cancel = default)
    {
        string selectFilters = Uri.EscapeDataString(new JObject().ToString(Newtonsoft.Json.Formatting.None));
        string orderBy = Uri.EscapeDataString(new JArray(new JObject { ["col"] = "id", ["dir"] = "asc" }).ToString(Newtonsoft.Json.Formatting.None));
        JToken resp = await Api.ApiAsync(HttpMethod.Get, $"/api/v1/instances/?select_filters={selectFilters}&order_by={orderBy}&limit=50", null, cancel);
        return (resp?["instances"] as JArray ?? []).OfType<JObject>();
    }

    /// <summary>Waits until the address accepts a TCP connection, or refuses one (which still proves packets reach the container). False if it only timed out until <paramref name="until"/>.</summary>
    internal static async Task<bool> WaitForPortAsync(string publicUrl, DateTime until, CancellationToken cancel, string logTag = "VastAI Instances")
    {
        Uri uri = new(publicUrl);
        while (true)
        {
            using (CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            using (TcpClient client = new())
            {
                attempt.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await client.ConnectAsync(uri.Host, uri.Port, attempt.Token);
                    return true;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
                {
                    return true;
                }
                catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
                {
                    Logs.Verbose($"[{logTag}] {uri.Host}:{uri.Port} not reachable yet: {ex.Message}");
                }
            }
            if (DateTime.UtcNow >= until)
            {
                return false;
            }
            await Task.Delay(5000, cancel);
        }
    }

    /// <summary>The earlier of two times.</summary>
    static DateTime Min(DateTime a, DateTime b)
    {
        return a < b ? a : b;
    }

    /// <summary>Gets an instance by ID, or null if it does not exist.</summary>
    public async Task<JObject> GetInstanceAsync(string id, CancellationToken cancel = default)
    {
        JToken resp = await Api.ApiAsync(HttpMethod.Get, $"/api/v0/instances/{id}/?owner=me", null, cancel, allowNotFound: true);
        return resp?["instances"] as JObject;
    }

    /// <summary>Stops the instance, releasing compute but keeping its disk so it can be started again. A 400 or 409 means it is already stopped; anything else propagates, so a failed stop is reported as possibly still billing.</summary>
    public async Task StopInstanceRawAsync(CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(ActiveInstanceId))
        {
            return;
        }
        try
        {
            await StopByIdAsync(ActiveInstanceId, cancel);
        }
        catch (CloudApiException ex) when (ex.Status is 400 or 409)
        {
            Logs.Verbose($"[VastAI Instances] Instance '{ActiveInstanceId}' stop returned {ex.Status}: {ex.Detail}");
        }
    }

    /// <summary>Permanently destroys the instance and its container disk, then unbinds from it so the next Start creates a fresh one. A network volume is only detached.</summary>
    public async Task DestroyInstanceAsync(CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(ActiveInstanceId))
        {
            return;
        }
        Logs.Info($"[VastAI Instances] Destroying instance '{ActiveInstanceId}'...");
        await Api.ApiAsync(HttpMethod.Delete, $"/api/v0/instances/{ActiveInstanceId}/", null, cancel, allowNotFound: true);
        ActiveInstanceId = "";
    }

    /// <inheritdoc/>
    public async Task<List<JObject>> ListManagedRunningAsync(ICollection<string> knownIds, CancellationToken cancel = default)
    {
        List<JObject> result = [];
        foreach (JObject instance in await ListInstancesAsync(cancel))
        {
            string label = instance["label"]?.ToString() ?? "";
            string status = instance["actual_status"]?.ToString() ?? "";
            if ((label.StartsWith(CloudBackendsBackend.ManagedNamePrefix, StringComparison.OrdinalIgnoreCase) || knownIds.Contains(instance["id"]?.ToString() ?? "")) && status == "running")
            {
                result.Add(new JObject { ["id"] = instance["id"]?.ToString(), ["name"] = label, ["status"] = status, ["cost_per_hr"] = instance["dph_total"] });
            }
        }
        return result;
    }

    /// <inheritdoc/>
    public async Task StopByIdAsync(string instanceId, CancellationToken cancel = default)
    {
        Logs.Info($"[VastAI Instances] Stopping instance '{instanceId}'...");
        await Api.ApiAsync(HttpMethod.Put, $"/api/v0/instances/{instanceId}/", new JObject { ["state"] = "stopped" }, cancel, allowNotFound: true);
    }
}
