using Hartsy.Extensions.CloudBackends.Core;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary>Compute Engine calls for the card: read-only option lists for its dropdowns, and the instance, firewall and operation calls the GPU VM provider needs. Every call is authenticated with a short-lived token from <see cref="GoogleTokenSource"/>.</summary>
public class GoogleComputeApi
{
    /// <summary>Compute Engine REST root for the project; request paths are appended to it.</summary>
    public const string ApiBase = "https://compute.googleapis.com/compute/v1/projects/";

    /// <summary>Label every VM this extension creates carries, so orphans can be found and listed.</summary>
    public const string ManagedLabelKey = "managed-by";

    /// <summary>Value of <see cref="ManagedLabelKey"/> on managed VMs.</summary>
    public const string ManagedLabelValue = "swarmui-cloudbackends";

    /// <summary>Network tag on managed VMs, which the firewall rule targets.</summary>
    public const string NetworkTag = "swarmui-cloudbackends";

    /// <summary>GPU machine types the card offers. The GPU type is the accelerator name Compute Engine reports, and <c>VramGb</c> is the card's memory.</summary>
    public static readonly (string MachineType, string GpuType, int GpuCount, int VramGb)[] GpuMachines =
    [
        ("g2-standard-8", "nvidia-l4", 1, 24),
        ("g4-standard-48", "nvidia-rtx-pro-6000", 1, 96),
        ("a2-highgpu-1g", "nvidia-tesla-a100", 1, 40),
        ("a2-ultragpu-1g", "nvidia-a100-80gb", 1, 80)
    ];

    /// <summary>How often a long-running Compute operation is polled, in milliseconds.</summary>
    const int OperationPollMs = 3000;

    /// <summary>Longest a single Compute operation may run before it is abandoned.</summary>
    static readonly TimeSpan OperationTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Project the credentials belong to.</summary>
    readonly string ProjectId;

    /// <summary>Client that adds the bearer token and maps Google's errors.</summary>
    readonly CloudApiClient Api;

    /// <summary>Client for the Cloud Storage JSON API, used to list the project's buckets.</summary>
    readonly CloudApiClient Storage;

    /// <summary>Creates a client for the service account in a key file, with its own token source.</summary>
    /// <param name="apiKey">The service account JSON key, as the user pasted it.</param>
    public static GoogleComputeApi Create(string apiKey)
    {
        GoogleCredentials credentials = GoogleCredentials.Parse(apiKey);
        return new GoogleComputeApi(credentials, new GoogleTokenSource(credentials, CloudApiClient.Http));
    }

    /// <summary>Creates a client for one service account.</summary>
    /// <param name="credentials">Parsed service account key.</param>
    /// <param name="tokens">Token source for that key.</param>
    public GoogleComputeApi(GoogleCredentials credentials, GoogleTokenSource tokens)
    {
        ProjectId = credentials.ProjectId;
        Api = new CloudApiClient("Google Compute", ApiBase + credentials.ProjectId, "", MapError, tokens.GetAccessTokenAsync);
        Storage = new CloudApiClient("Google Storage", "https://storage.googleapis.com/storage/v1/", "", MapError, tokens.GetAccessTokenAsync);
    }

    /// <summary>Lists GPU zones, GPU machine types and GPU quotas for one region, for the card's dropdowns. The accelerator list is required. The region and project quota reads are optional: a failure is logged and the rest still loads.</summary>
    /// <param name="region">Region to report, for example <c>us-central1</c>.</param>
    /// <param name="cancel">Cancels the requests.</param>
    public async Task<JObject> ListOptionsAsync(string region, CancellationToken cancel = default)
    {
        if (!string.IsNullOrEmpty(region) && !IsValidRegion(region))
        {
            throw new SwarmReadableErrorException($"'{region}' is not a Google Cloud region. Use a name such as us-central1.");
        }
        JToken aggregated = await Api.ApiAsync(HttpMethod.Get, "/aggregated/acceleratorTypes", null, cancel);
        JToken regionInfo = string.IsNullOrEmpty(region) ? null : await OptionalAsync(() => Api.ApiAsync(HttpMethod.Get, $"/regions/{region}", null, cancel), "region quotas");
        JToken project = await OptionalAsync(() => Api.ApiAsync(HttpMethod.Get, "", null, cancel), "project quotas");
        JArray accelerators = ParseAccelerators(aggregated as JObject, region);
        JArray instances = [];
        try
        {
            foreach (JObject inst in await ListManagedInstancesAsync(cancel))
            {
                string zone = GoogleComputeProvider.LastSegment(inst["zone"]?.ToString());
                string name = inst["name"]?.ToString() ?? "";
                instances.Add(new JObject { ["id"] = $"{zone}/{name}", ["name"] = name, ["zone"] = zone, ["status"] = inst["status"]?.ToString() });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logs.Warning($"[Google Compute] Could not list your VMs: {ex.Message}");
        }
        return new JObject
        {
            ["project_id"] = ProjectId,
            ["region"] = region,
            ["accelerators"] = accelerators,
            ["machines"] = MachinesFor(accelerators),
            ["quotas"] = ParseGpuQuotas(regionInfo, project),
            ["instances"] = instances,
            ["disks"] = await ListDisksAsync(cancel),
            ["buckets"] = await ListBucketNamesAsync(cancel)
        };
    }

    /// <summary>The zones in a region that offer a given GPU type, sorted by name.</summary>
    /// <param name="region">Region to search.</param>
    /// <param name="gpuType">Accelerator name, for example <c>nvidia-l4</c>.</param>
    /// <param name="cancel">Cancels the request.</param>
    public async Task<List<string>> ZonesWithGpuAsync(string region, string gpuType, CancellationToken cancel = default)
    {
        JToken aggregated = await Api.ApiAsync(HttpMethod.Get, "/aggregated/acceleratorTypes", null, cancel);
        return ParseAccelerators(aggregated as JObject, region)
            .Where(row => row["type"]?.ToString() == gpuType)
            .Select(row => row["zone"].ToString())
            .Distinct()
            .OrderBy(zone => zone, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Reads one instance, or null if it does not exist.</summary>
    /// <param name="zone">Zone the instance is in.</param>
    /// <param name="name">Instance name.</param>
    /// <param name="cancel">Cancels the request.</param>
    public async Task<JObject> GetInstanceAsync(string zone, string name, CancellationToken cancel = default)
    {
        return (await Api.ApiAsync(HttpMethod.Get, $"/zones/{zone}/instances/{name}", null, cancel, allowNotFound: true)) as JObject;
    }

    /// <summary>Creates an instance and waits for the create operation. A zone with no free GPU throws <see cref="ZoneExhaustedException"/>, so the caller can try another zone.</summary>
    /// <param name="zone">Zone to create it in.</param>
    /// <param name="body">Instance resource, as <see cref="GoogleComputeProvider.BuildInstanceBody"/> builds it.</param>
    /// <param name="cancel">Cancels the wait. The create itself is never cancelled mid-flight.</param>
    public async Task InsertInstanceAsync(string zone, JObject body, CancellationToken cancel = default)
    {
        JToken op = await Api.ApiAsync(HttpMethod.Post, $"/zones/{zone}/instances", body, CancellationToken.None);
        await WaitForOperationAsync($"/zones/{zone}", op as JObject, cancel);
    }

    /// <summary>Starts or stops an instance and waits for the operation. A missing instance is ignored.</summary>
    /// <param name="zone">Zone the instance is in.</param>
    /// <param name="name">Instance name.</param>
    /// <param name="action">Either <c>start</c> or <c>stop</c>.</param>
    /// <param name="cancel">Cancels the wait.</param>
    public async Task InstanceActionAsync(string zone, string name, string action, CancellationToken cancel = default)
    {
        JToken op = await Api.ApiAsync(HttpMethod.Post, $"/zones/{zone}/instances/{name}/{action}", null, cancel, allowNotFound: true);
        if (op is not null)
        {
            await WaitForOperationAsync($"/zones/{zone}", op as JObject, cancel);
        }
    }

    /// <summary>Deletes an instance, its boot disk included, and waits for the operation. A missing instance is ignored.</summary>
    /// <param name="zone">Zone the instance is in.</param>
    /// <param name="name">Instance name.</param>
    /// <param name="cancel">Cancels the wait.</param>
    public async Task DeleteInstanceAsync(string zone, string name, CancellationToken cancel = default)
    {
        JToken op = await Api.ApiAsync(HttpMethod.Delete, $"/zones/{zone}/instances/{name}", null, cancel, allowNotFound: true);
        if (op is not null)
        {
            await WaitForOperationAsync($"/zones/{zone}", op as JObject, cancel);
        }
    }

    /// <summary>Lists every instance in the project that carries this extension's managed label, across all zones.</summary>
    /// <param name="cancel">Cancels the request.</param>
    public async Task<List<JObject>> ListManagedInstancesAsync(CancellationToken cancel = default)
    {
        string filter = Uri.EscapeDataString($"labels.{ManagedLabelKey}={ManagedLabelValue}");
        List<JObject> result = [];
        string pageToken = null;
        do
        {
            string query = $"/aggregated/instances?filter={filter}" + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
            JToken resp = await Api.ApiAsync(HttpMethod.Get, query, null, cancel);
            if (resp?["items"] is JObject items)
            {
                foreach (KeyValuePair<string, JToken> scope in items)
                {
                    if (scope.Value?["instances"] is JArray instances)
                    {
                        result.AddRange(instances.OfType<JObject>());
                    }
                }
            }
            pageToken = resp?["nextPageToken"]?.ToString();
        }
        while (!string.IsNullOrEmpty(pageToken));
        return result;
    }

    /// <summary>Makes sure a firewall rule allows TCP on one port from the given source ranges to managed VMs. Creates it when missing; an existing rule is left as it is.</summary>
    /// <param name="ruleName">Rule name, for example <c>swarmui-cloudbackends-7801</c>.</param>
    /// <param name="port">Port to open.</param>
    /// <param name="sourceRanges">Source CIDR ranges, comma separated, for example <c>0.0.0.0/0</c>.</param>
    /// <param name="cancel">Cancels the request.</param>
    public async Task EnsureFirewallAsync(string ruleName, int port, string sourceRanges, CancellationToken cancel = default)
    {
        string[] wanted = sourceRanges.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        JToken existing = await Api.ApiAsync(HttpMethod.Get, $"/global/firewalls/{ruleName}", null, cancel, allowNotFound: true);
        if (existing is not null)
        {
            HashSet<string> current = new((existing["sourceRanges"] as JArray ?? []).Select(r => r.ToString()), StringComparer.Ordinal);
            if (current.SetEquals(wanted))
            {
                return;
            }
            Logs.Info($"[Google Compute] Updating firewall rule '{ruleName}' to sources {string.Join(", ", wanted)}.");
            JToken patchOp = await Api.ApiAsync(HttpMethod.Patch, $"/global/firewalls/{ruleName}", new JObject { ["sourceRanges"] = new JArray(wanted) }, cancel);
            await WaitForOperationAsync("/global", patchOp as JObject, cancel);
            return;
        }
        JObject rule = new()
        {
            ["name"] = ruleName,
            ["network"] = $"projects/{ProjectId}/global/networks/default",
            ["direction"] = "INGRESS",
            ["allowed"] = new JArray(new JObject { ["IPProtocol"] = "tcp", ["ports"] = new JArray(port.ToString()) }),
            ["sourceRanges"] = new JArray(wanted),
            ["targetTags"] = new JArray(NetworkTag)
        };
        JToken op = await Api.ApiAsync(HttpMethod.Post, "/global/firewalls", rule, cancel);
        await WaitForOperationAsync("/global", op as JObject, cancel);
    }

    /// <summary>Makes sure a persistent model disk exists in a zone. Creates it when missing and leaves an existing disk alone. The disk is never deleted by this extension.</summary>
    /// <param name="zone">Zone for the disk.</param>
    /// <param name="name">Disk name.</param>
    /// <param name="sizeGb">Size to create the disk with, in GB.</param>
    /// <param name="cancel">Cancels the wait.</param>
    public async Task EnsureDiskAsync(string zone, string name, int sizeGb, CancellationToken cancel = default)
    {
        JToken existing = await Api.ApiAsync(HttpMethod.Get, $"/zones/{zone}/disks/{name}", null, cancel, allowNotFound: true);
        if (existing is not null)
        {
            return;
        }
        JObject body = new()
        {
            ["name"] = name,
            ["sizeGb"] = sizeGb.ToString(),
            ["type"] = $"zones/{zone}/diskTypes/pd-balanced"
        };
        JToken op = await Api.ApiAsync(HttpMethod.Post, $"/zones/{zone}/disks", body, cancel);
        await WaitForOperationAsync($"/zones/{zone}", op as JObject, cancel);
    }

    /// <summary>The project's disks, for the model disk dropdown. Empty when the list cannot be read, which leaves the field as plain text.</summary>
    /// <param name="cancel">Cancels the request.</param>
    public async Task<JArray> ListDisksAsync(CancellationToken cancel = default)
    {
        JArray disks = [];
        try
        {
            JToken resp = await Api.ApiAsync(HttpMethod.Get, "/aggregated/disks", null, cancel);
            if (resp?["items"] is JObject items)
            {
                foreach (KeyValuePair<string, JToken> scope in items)
                {
                    if (scope.Value?["disks"] is not JArray found)
                    {
                        continue;
                    }
                    string zone = GoogleComputeProvider.LastSegment(scope.Key);
                    foreach (JObject disk in found.OfType<JObject>())
                    {
                        disks.Add(new JObject { ["name"] = disk["name"]?.ToString(), ["zone"] = zone, ["size_gb"] = disk["sizeGb"]?.ToString() });
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logs.Warning($"[Google Compute] Could not list your disks: {ex.Message}");
        }
        return disks;
    }

    /// <summary>Names of the project's Cloud Storage buckets, for the model bucket dropdown. Empty when the service account may not list buckets, which leaves the field as plain text.</summary>
    /// <param name="cancel">Cancels the request.</param>
    public async Task<JArray> ListBucketNamesAsync(CancellationToken cancel = default)
    {
        JArray names = [];
        try
        {
            JToken resp = await Storage.ApiAsync(HttpMethod.Get, $"b?project={Uri.EscapeDataString(ProjectId)}&maxResults=1000", null, cancel);
            if (resp?["items"] is JArray items)
            {
                foreach (JObject bucket in items.OfType<JObject>())
                {
                    names.Add(bucket["name"]?.ToString());
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logs.Warning($"[Google Storage] Could not list your buckets (the service account needs a role that can list buckets): {ex.Message}");
        }
        return names;
    }

    /// <summary>The zone a named disk lives in, or null when no disk of that name exists in the project.</summary>
    /// <param name="name">Disk name.</param>
    /// <param name="cancel">Cancels the request.</param>
    public async Task<string> FindDiskZoneAsync(string name, CancellationToken cancel = default)
    {
        string filter = Uri.EscapeDataString($"name={name}");
        JToken resp = await Api.ApiAsync(HttpMethod.Get, $"/aggregated/disks?filter={filter}", null, cancel);
        List<string> zones = [];
        if (resp?["items"] is JObject items)
        {
            foreach (KeyValuePair<string, JToken> scope in items)
            {
                if (scope.Value?["disks"] is JArray disks && disks.Count > 0)
                {
                    zones.Add(scope.Key.StartsWith("zones/", StringComparison.Ordinal) ? scope.Key["zones/".Length..] : scope.Key);
                }
            }
        }
        if (zones.Count > 1)
        {
            throw new SwarmReadableErrorException($"More than one disk named '{name}' exists ({string.Join(", ", zones)}). Rename or delete one, so the card knows which to use.");
        }
        return zones.Count == 1 ? zones[0] : null;
    }

    /// <summary>The last lines of an instance's serial console, which is where a failed startup script writes its errors, or null if none could be read.</summary>
    /// <param name="zone">Zone the instance is in.</param>
    /// <param name="name">Instance name.</param>
    /// <param name="cancel">Cancels the request.</param>
    public async Task<string> SerialTailAsync(string zone, string name, CancellationToken cancel = default)
    {
        try
        {
            JToken resp = await Api.ApiAsync(HttpMethod.Get, $"/zones/{zone}/instances/{name}/serialPort?port=1", null, cancel, allowNotFound: true);
            string text = resp?["contents"]?.ToString() ?? "";
            string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? null : string.Join("\n", lines.TakeLast(15));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logs.Verbose($"[Google Compute] Could not read serial output for {name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Sends a signed-in request to a worker's own HTTP address, using this client's token-free transport. Used to wait for the worker's SwarmUI to answer.</summary>
    /// <param name="publicUrl">Worker address, for example <c>http://1.2.3.4:7801</c>.</param>
    /// <param name="deadline">When to give up.</param>
    /// <param name="hint">Message suffix that says what to check when the worker never answers.</param>
    /// <param name="workerToken">Gateway token the worker must accept.</param>
    /// <param name="cancel">Cancels the wait.</param>
    public Task WaitForWorkerAsync(string publicUrl, DateTime deadline, string hint, string workerToken, CancellationToken cancel)
    {
        return Api.WaitForSwarmAsync(publicUrl, deadline, hint, workerToken, CloudApiClient.Http, cancel);
    }

    /// <summary>Waits for a Compute operation to reach DONE. Throws if it finished with an error: a zone with no capacity becomes <see cref="ZoneExhaustedException"/>, anything else a readable message.</summary>
    /// <param name="scope">Path of the resource the operation belongs to: <c>/zones/&lt;zone&gt;</c> or <c>/global</c>.</param>
    /// <param name="op">Operation returned by the create, delete or action call, or null when none was returned.</param>
    /// <param name="cancel">Cancels the wait.</param>
    async Task WaitForOperationAsync(string scope, JObject op, CancellationToken cancel)
    {
        if (op is null)
        {
            return;
        }
        string name = op["name"]?.ToString();
        DateTime until = DateTime.UtcNow + OperationTimeout;
        while (true)
        {
            if (op["status"]?.ToString() == "DONE")
            {
                break;
            }
            if (DateTime.UtcNow > until)
            {
                throw new SwarmReadableErrorException($"Google Compute operation '{name}' did not finish within {OperationTimeout.TotalMinutes:0} minutes.");
            }
            await Task.Delay(OperationPollMs, cancel);
            op = await Api.ApiAsync(HttpMethod.Get, $"{scope}/operations/{name}", null, cancel) as JObject ?? op;
        }
        JArray errors = op["error"]?["errors"] as JArray;
        if (errors is null || errors.Count == 0)
        {
            return;
        }
        string code = errors[0]?["code"]?.ToString() ?? "";
        string message = errors[0]?["message"]?.ToString() ?? "unknown error";
        if (code == "ZONE_RESOURCE_POOL_EXHAUSTED" || message.Contains("ZONE_RESOURCE_POOL_EXHAUSTED", StringComparison.Ordinal))
        {
            throw new ZoneExhaustedException(message);
        }
        throw new SwarmReadableErrorException($"Google Compute operation failed ({code}): {message}");
    }

    /// <summary>True for a region name in Google's form, such as <c>us-central1</c> or <c>asia-southeast1</c>. Checked before a region is put into a request path.</summary>
    /// <param name="region">Region name to check.</param>
    internal static bool IsValidRegion(string region)
    {
        return Regex.IsMatch(region ?? "", "^[a-z]+(-[a-z]+)*[0-9]+$");
    }

    /// <summary>Runs one optional read. A failure is logged and returns null, so the rest of the options still load; cancellation still propagates.</summary>
    /// <param name="call">The read to run.</param>
    /// <param name="what">What the read is for, for the log line.</param>
    static async Task<JToken> OptionalAsync(Func<Task<JToken>> call, string what)
    {
        try
        {
            return await call();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logs.Warning($"[Google Compute] Could not read {what}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The curated GPU machine type entry for a machine type name, or null if it is not one of them.</summary>
    /// <param name="machineType">Machine type name, for example <c>g2-standard-8</c>.</param>
    internal static MachineSpec? FindMachine(string machineType)
    {
        foreach ((string name, string gpuType, int gpuCount, int vramGb) in GpuMachines)
        {
            if (name == machineType)
            {
                return new MachineSpec(name, gpuType, gpuCount, vramGb);
            }
        }
        return null;
    }

    /// <summary>One curated GPU machine type: its name, the accelerator it carries, how many GPUs, and the VRAM per GPU.</summary>
    /// <param name="MachineType">Machine type name, for example <c>g2-standard-8</c>.</param>
    /// <param name="GpuType">Accelerator name, for example <c>nvidia-l4</c>.</param>
    /// <param name="GpuCount">GPUs on the machine.</param>
    /// <param name="VramGb">VRAM per GPU, in GB.</param>
    public readonly record struct MachineSpec(string MachineType, string GpuType, int GpuCount, int VramGb);

    /// <summary>Turns the aggregated accelerator list into one row per zone and GPU type, limited to one region's zones.</summary>
    /// <param name="aggregated">Body of <c>aggregated/acceleratorTypes</c>, keyed by <c>zones/&lt;zone&gt;</c>.</param>
    /// <param name="region">Region whose zones to keep.</param>
    internal static JArray ParseAccelerators(JObject aggregated, string region)
    {
        JArray rows = [];
        JObject items = aggregated?["items"] as JObject;
        if (items is null)
        {
            return rows;
        }
        foreach (KeyValuePair<string, JToken> scope in items)
        {
            string zone = scope.Key.StartsWith("zones/", StringComparison.Ordinal) ? scope.Key["zones/".Length..] : scope.Key;
            if ((!string.IsNullOrEmpty(region) && !zone.StartsWith(region + "-", StringComparison.Ordinal)) || scope.Value?["acceleratorTypes"] is not JArray types)
            {
                continue;
            }
            foreach (JToken type in types)
            {
                rows.Add(new JObject
                {
                    ["zone"] = zone,
                    ["type"] = type["name"]?.ToString(),
                    ["description"] = type["description"]?.ToString()
                });
            }
        }
        return rows;
    }

    /// <summary>For each curated GPU machine type, the zones where its GPU is offered, from the accelerator rows.</summary>
    /// <param name="accelerators">Rows from <see cref="ParseAccelerators"/>.</param>
    internal static JArray MachinesFor(JArray accelerators)
    {
        JArray machines = [];
        foreach ((string machineType, string gpuType, int gpuCount, int vramGb) in GpuMachines)
        {
            JArray zones = [];
            foreach (JToken row in accelerators)
            {
                if (row["type"]?.ToString() == gpuType)
                {
                    zones.Add(row["zone"]);
                }
            }
            machines.Add(new JObject
            {
                ["machine_type"] = machineType,
                ["gpu_type"] = gpuType,
                ["gpu_count"] = gpuCount,
                ["vram_gb"] = vramGb,
                ["zones"] = zones
            });
        }
        return machines;
    }

    /// <summary>Keeps the GPU quotas: the region's NVIDIA and preemptible (Spot) limits, plus the project-wide total of all GPUs.</summary>
    /// <param name="regionInfo">Body of <c>regions/&lt;region&gt;</c>, with a <c>quotas</c> array, or null.</param>
    /// <param name="project">Body of the project resource, with a <c>quotas</c> array, or null.</param>
    internal static JArray ParseGpuQuotas(JToken regionInfo, JToken project)
    {
        JArray rows = [];
        AddGpuQuotas(rows, regionInfo?["quotas"] as JArray);
        AddGpuQuotas(rows, project?["quotas"] as JArray);
        return rows;
    }

    /// <summary>Copies the GPU-related entries of one quota list into <paramref name="rows"/>.</summary>
    static void AddGpuQuotas(JArray rows, JArray quotas)
    {
        if (quotas is null)
        {
            return;
        }
        foreach (JToken quota in quotas)
        {
            string metric = quota["metric"]?.ToString() ?? "";
            bool isGpu = metric.StartsWith("NVIDIA_", StringComparison.Ordinal)
                || metric.StartsWith("PREEMPTIBLE_NVIDIA_", StringComparison.Ordinal)
                || metric == "GPUS_ALL_REGIONS";
            if (isGpu)
            {
                rows.Add(new JObject { ["metric"] = metric, ["limit"] = quota["limit"], ["usage"] = quota["usage"] });
            }
        }
    }

    /// <summary>Maps Compute Engine's failures to messages that say what to fix. The raw body is searched for Google's reason codes.</summary>
    /// <param name="status">HTTP status.</param>
    /// <param name="detail">Raw error body from Google.</param>
    internal static Exception MapError(int status, string detail)
    {
        string body = detail ?? "";
        if (body.Contains("SERVICE_DISABLED", StringComparison.Ordinal) || body.Contains("has not been used in project", StringComparison.Ordinal))
        {
            return new SwarmReadableErrorException("Compute Engine API is not enabled for this project. Enable it at console.cloud.google.com/apis/library/compute.googleapis.com, then try again.");
        }
        if (body.Contains("ZONE_RESOURCE_POOL_EXHAUSTED", StringComparison.Ordinal))
        {
            return new ZoneExhaustedException("That zone has no free capacity for this GPU right now.");
        }
        if (body.Contains("QUOTA_EXCEEDED", StringComparison.Ordinal) || (status == 403 && body.Contains("Quota", StringComparison.Ordinal)))
        {
            return new SwarmReadableErrorException("Google Cloud GPU quota is exceeded for this region. Request more under IAM & Admin, Quotas, then try again.");
        }
        if (status == 403 || status == 401)
        {
            return new SwarmReadableErrorException("Google Cloud refused the request (permission denied). Check that the service account has the Compute Instance Admin (v1) role on this project.");
        }
        return new CloudApiException("Google Compute", status, body);
    }
}

/// <summary>A zone had no free capacity for the requested GPU. Raised so the provider can try the next zone.</summary>
public class ZoneExhaustedException(string message) : SwarmReadableErrorException(message);
