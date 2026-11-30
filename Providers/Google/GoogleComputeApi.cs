using Hartsy.Extensions.CloudBackends.Core;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary>Read-only Compute Engine calls for the card's dropdowns: which zones have which GPUs, the GPU machine types, and the GPU quotas. Every call is authenticated with a short-lived token from <see cref="GoogleTokenSource"/>.</summary>
public class GoogleComputeApi
{
    /// <summary>Compute Engine REST root for the project; request paths are appended to it.</summary>
    public const string ApiBase = "https://compute.googleapis.com/compute/v1/projects/";

    /// <summary>GPU machine types the card offers. The GPU type is the accelerator name Compute Engine reports, and <c>VramGb</c> is the card's memory.</summary>
    public static readonly (string MachineType, string GpuType, int GpuCount, int VramGb)[] GpuMachines =
    [
        ("g2-standard-8", "nvidia-l4", 1, 24),
        ("g4-standard-48", "nvidia-rtx-pro-6000", 1, 96),
        ("a2-highgpu-1g", "nvidia-tesla-a100", 1, 40),
        ("a2-ultragpu-1g", "nvidia-a100-80gb", 1, 80)
    ];

    /// <summary>Project the credentials belong to.</summary>
    readonly string ProjectId;

    /// <summary>Client that adds the bearer token and maps Google's errors.</summary>
    readonly CloudApiClient Api;

    /// <summary>Creates a client for one service account.</summary>
    /// <param name="credentials">Parsed service account key.</param>
    /// <param name="tokens">Token source for that key.</param>
    public GoogleComputeApi(GoogleCredentials credentials, GoogleTokenSource tokens)
    {
        ProjectId = credentials.ProjectId;
        Api = new CloudApiClient("Google Compute", ApiBase + credentials.ProjectId, "", MapError, tokens.GetAccessTokenAsync);
    }

    /// <summary>Lists GPU zones, GPU machine types and GPU quotas for one region, for the card's dropdowns. Lists that fail come back empty instead of failing the whole form.</summary>
    /// <param name="region">Region to report, for example <c>us-central1</c>.</param>
    /// <param name="cancel">Cancels the requests.</param>
    public async Task<JObject> ListOptionsAsync(string region, CancellationToken cancel = default)
    {
        if (!IsValidRegion(region))
        {
            throw new SwarmReadableErrorException($"'{region}' is not a Google Cloud region. Use a name such as us-central1.");
        }
        JToken aggregated = await Api.ApiAsync(HttpMethod.Get, "/aggregated/acceleratorTypes", null, cancel);
        JToken regionInfo = await OptionalAsync(() => Api.ApiAsync(HttpMethod.Get, $"/regions/{region}", null, cancel), "region quotas");
        JToken project = await OptionalAsync(() => Api.ApiAsync(HttpMethod.Get, "", null, cancel), "project quotas");
        JArray accelerators = ParseAccelerators(aggregated as JObject, region);
        return new JObject
        {
            ["project_id"] = ProjectId,
            ["region"] = region,
            ["accelerators"] = accelerators,
            ["machines"] = MachinesFor(accelerators),
            ["quotas"] = ParseGpuQuotas(regionInfo, project)
        };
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
            if (!zone.StartsWith(region + "-", StringComparison.Ordinal) || scope.Value?["acceleratorTypes"] is not JArray types)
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
    /// <param name="regionInfo">Body of <c>regions/&lt;region&gt;</c>, with a <c>quotas</c> array.</param>
    /// <param name="project">Body of the project resource, with a <c>quotas</c> array.</param>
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
            return new SwarmReadableErrorException("That zone has no free capacity for this GPU right now. Try another zone or region.");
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
