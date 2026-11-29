using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Hartsy.Extensions.CloudBackends.Core;
using Newtonsoft.Json.Linq;
using SwarmUI.Core;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Providers.RunPod;

/// <summary>A RunPod API error, with the HTTP status so callers can tell a permanent failure from a transient one.</summary>
public class RunPodApiException(int status, string message) : SwarmReadableErrorException(message)
{
    /// <summary>HTTP status RunPod answered with.</summary>
    public readonly int Status = status;

    /// <summary>True for answers that will not change on retry: bad credentials, or an endpoint or job that no longer exists.</summary>
    public bool IsPermanent => Status is 401 or 403 or 404;
}

/// <summary><see cref="ICloudProvider"/> for RunPod Serverless (queue) endpoints running the Hartsy RunPod worker image (github.com/HartsyAI/RunPod-Worker-SwarmUI, version 2 or later).
/// A lease is one async <c>{"action": "lease"}</c> job on a streaming handler (https://docs.runpod.io/serverless/workers/handler-functions). Its first streamed output carries
/// the worker's proxy URL and a per-lease gateway token, and the job then holds the worker until it has been idle and ends it.
/// A running lease occupies its worker, so a second queued lease is real queue pressure and RunPod's autoscaler adds a worker for it.</summary>
public class RunPodServerlessProvider(string apiKey, string endpointId) : ICloudProvider
{
    /// <summary>Log prefix.</summary>
    const string Tag = "[RunPodServerless]";

    /// <inheritdoc/>
    public string ProviderName => "RunPod Serverless";

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    /// <inheritdoc/>
    /// <remarks>Submits a lease job and polls its stream for the worker. If cancelled while still queued the job is withdrawn; once IN_PROGRESS a worker is assigned and billing, so it is kept.</remarks>
    public async Task<CloudWorkerInfo> AcquireWorkerAsync(LeaseRequest request, CancellationToken cancel)
    {
        JObject input = new()
        {
            ["action"] = "lease",
            ["idle_seconds"] = request.IdleSeconds,
            ["startup_grace_seconds"] = request.StartupGraceSeconds,
            ["max_lease_seconds"] = await LeaseSecondsAsync(cancel)
        };
        string jobId = await SubmitJobAsync(input, CancellationToken.None);
        Logs.Info($"{Tag} Lease job {jobId} submitted for endpoint {endpointId}.");
        DateTime deadline = DateTime.UtcNow.AddSeconds(request.StartupTimeoutSec);
        string lastStatus = null;
        bool withdrawn = false;
        using CancellationTokenSource waitCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel, Program.GlobalProgramCancel);
        try
        {
            while (true)
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new SwarmReadableErrorException($"No RunPod worker picked up the lease within {request.StartupTimeoutSec}s. Check the endpoint's max workers, GPU availability, and worker logs.");
                }
                JObject stream;
                try
                {
                    stream = await GetJsonAsync($"https://api.runpod.ai/v2/{endpointId}/stream/{jobId}", cancel.IsCancellationRequested ? CancellationToken.None : cancel);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested && !Program.GlobalProgramCancel.IsCancellationRequested)
                {
                    continue;
                }
                string status = stream["status"]?.ToString() ?? "UNKNOWN";
                if (status != lastStatus)
                {
                    Logs.Debug($"{Tag} Lease job {jobId}: {status}");
                    lastStatus = status;
                }
                JObject first = FirstOutput(stream);
                if (first is not null)
                {
                    return ToWorker(jobId, first);
                }
                if (status is "COMPLETED" or "FAILED" or "CANCELLED" or "TIMED_OUT")
                {
                    JObject ended = await GetJsonAsync($"https://api.runpod.ai/v2/{endpointId}/status/{jobId}", CancellationToken.None);
                    throw DescribeEndedJob(jobId, status, ended);
                }
                if (cancel.IsCancellationRequested && status is "IN_QUEUE")
                {
                    if (await CancelJobAsync(jobId))
                    {
                        withdrawn = true;
                        Logs.Debug($"{Tag} Lease job {jobId} withdrawn while still queued.");
                        cancel.ThrowIfCancellationRequested();
                    }
                }
                try
                {
                    await Task.Delay(ICloudProvider.PollIntervalMs, cancel.IsCancellationRequested ? Program.GlobalProgramCancel : waitCancel.Token);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested && !Program.GlobalProgramCancel.IsCancellationRequested)
                {
                }
            }
        }
        catch (Exception) when (!withdrawn)
        {
            await CancelJobConfirmedAsync(jobId);
            throw;
        }
    }

    /// <summary>The first streamed output, or null if none has arrived yet.</summary>
    internal static JObject FirstOutput(JObject stream)
    {
        if (stream["stream"] is JArray chunks && chunks.Count > 0)
        {
            return chunks[0]["output"] as JObject;
        }
        return null;
    }

    /// <summary>Validates a lease's first output and turns it into worker info.</summary>
    internal static CloudWorkerInfo ToWorker(string jobId, JObject output)
    {
        if (output["success"]?.Value<bool>() is not true)
        {
            string error = (output["error"] ?? output).ToString();
            throw new SwarmReadableErrorException(IsUnknownAction(error) ? ImageTooOldMessage : $"RunPod worker refused the lease: {error}");
        }
        int protocol = output["protocol"]?.Value<int>() ?? 0;
        string publicUrl = output["public_url"]?.ToString();
        string token = output["token"]?.ToString();
        if (protocol < ICloudProvider.RequiredProtocol || string.IsNullOrWhiteSpace(publicUrl) || string.IsNullOrWhiteSpace(token))
        {
            throw new SwarmReadableErrorException(ImageTooOldMessage);
        }
        Logs.Info($"{Tag} Lease {jobId} holds worker {output["worker_id"]}.");
        return new CloudWorkerInfo
        {
            PublicUrl = publicUrl.TrimEnd('/'),
            Token = token,
            WorkerId = output["worker_id"]?.ToString(),
            LeaseId = jobId
        };
    }

    /// <summary>A finished job's output object. Aggregated streaming jobs report an array of chunks; plain jobs one object.</summary>
    static JObject EndedOutput(JObject job)
    {
        JToken output = job["output"];
        return output as JObject ?? (output as JArray)?.FirstOrDefault() as JObject;
    }

    /// <summary>True for the error of a worker that does not know the lease action, as images before version 2 do not.</summary>
    static bool IsUnknownAction(string error)
    {
        return error.Contains("Unknown action", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Told to the user when an endpoint runs an image that cannot lease workers.</summary>
    const string ImageTooOldMessage = "The RunPod worker image is too old for this version of Cloud Backends. Point the endpoint at kalebbroo/swarmui-worker-runpod 2.0.0 or later.";

    /// <summary>Builds a readable error for a lease job that ended before streaming a worker. RunPod reports the reason as the job's error, or leaves it in the job's output.</summary>
    internal static Exception DescribeEndedJob(string jobId, string status, JObject job)
    {
        string error = job["error"]?.ToString();
        if (string.IsNullOrWhiteSpace(error))
        {
            error = EndedOutput(job)?["error"]?.ToString() ?? "";
        }
        if (IsUnknownAction(error))
        {
            Logs.Debug($"{Tag} Lease job {jobId} ended {status}: {error}");
            return new SwarmReadableErrorException(ImageTooOldMessage);
        }
        return new SwarmReadableErrorException($"RunPod lease job {jobId} ended ({status}) before a worker was ready{(error.Length == 0 ? "." : $": {error}")}");
    }

    /// <inheritdoc/>
    /// <remarks>A revoked key, or a deleted endpoint or job, will never answer again, so the lease is dropped and its slot stops counting toward Max Workers.
    /// Any other failure is transient and counts as still active.</remarks>
    public async Task<bool> IsLeaseActiveAsync(CloudWorkerInfo worker, CancellationToken cancel)
    {
        try
        {
            JObject job = await GetJsonAsync($"https://api.runpod.ai/v2/{endpointId}/status/{worker.LeaseId}", cancel);
            return job["status"]?.ToString() is "IN_PROGRESS" or "IN_QUEUE";
        }
        catch (RunPodApiException ex) when (ex.IsPermanent)
        {
            Logs.Warning($"{Tag} Lease {worker.LeaseId} can no longer be checked ({ex.Status}: {ex.Message}); treating it as ended.");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logs.Debug($"{Tag} Lease status check failed for {worker.LeaseId}: {ex.Message}");
            return true;
        }
    }

    /// <inheritdoc/>
    /// <remarks>The worker ends its own lease when idle, so there is nothing to renew.</remarks>
    public Task RenewLeaseAsync(CloudWorkerInfo worker, CancellationToken cancel) => Task.CompletedTask;

    /// <inheritdoc/>
    /// <remarks>Cancelling a running RunPod job stops the worker running it, which is exactly what releasing means here.</remarks>
    public Task ReleaseLeaseAsync(CloudWorkerInfo worker)
    {
        return CancelJobAsync(worker.LeaseId);
    }

    /// <summary>Longest a single lease may last, in seconds, shortened to fit the endpoint's execution timeout.</summary>
    public const int MaxLeaseSeconds = 3600;

    /// <summary>Seconds a lease stops short of the endpoint's execution timeout, so RunPod never kills a lease job mid-generation.</summary>
    public const int LeaseTimeoutMargin = 300;

    /// <summary>The endpoint's execution timeout in seconds (0 if it has none), or -1 until read.</summary>
    int ExecutionTimeoutSec = -1;

    /// <summary>When <see cref="ExecutionTimeoutSec"/> was read; it is re-read after a while in case the endpoint was edited.</summary>
    DateTime ExecutionTimeoutReadAt;

    /// <summary>How long a new lease may last: <see cref="MaxLeaseSeconds"/>, shortened to fit the endpoint's execution timeout. If the timeout cannot be read the full length is used, and validation reports a timeout that is too short.</summary>
    async Task<int> LeaseSecondsAsync(CancellationToken cancel)
    {
        if (ExecutionTimeoutSec < 0 || DateTime.UtcNow - ExecutionTimeoutReadAt > TimeSpan.FromMinutes(10))
        {
            try
            {
                JObject endpoint = await GetJsonAsync($"https://api.runpod.io/v2/serverless/{endpointId}", cancel);
                ExecutionTimeoutSec = (int)(((long?)endpoint["timeout"] ?? 0) / 1000);
                ExecutionTimeoutReadAt = DateTime.UtcNow;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logs.Debug($"{Tag} Could not read endpoint {endpointId}'s execution timeout: {ex.Message}");
            }
        }
        return LeaseSecondsFor(ExecutionTimeoutSec);
    }

    /// <summary>A lease length that ends <see cref="LeaseTimeoutMargin"/> before an execution timeout of <paramref name="timeoutSec"/> (0 = none), at most <see cref="MaxLeaseSeconds"/> and at least 60 seconds.</summary>
    internal static int LeaseSecondsFor(int timeoutSec)
    {
        return timeoutSec <= 0 ? MaxLeaseSeconds : Math.Clamp(timeoutSec - LeaseTimeoutMargin, 60, MaxLeaseSeconds);
    }

    /// <inheritdoc/>
    /// <remarks>Load-balancing endpoints are left out, since they have no job queue to run leases on.</remarks>
    public async Task<JArray> ListEndpointsAsync(CancellationToken cancel)
    {
        JObject list = await GetJsonAsync("https://api.runpod.io/v2/serverless", cancel);
        JArray endpoints = [];
        foreach (JObject endpoint in (list["endpoints"] as JArray ?? []).OfType<JObject>())
        {
            if (string.Equals(endpoint["type"]?.ToString(), "LOAD_BALANCER", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            endpoints.Add(new JObject
            {
                ["id"] = endpoint["id"]?.ToString(),
                ["name"] = endpoint["name"]?.ToString(),
                ["image"] = endpoint["image"]?.ToString(),
                ["max_workers"] = (int?)(endpoint["workers"] as JObject)?["max"]
            });
        }
        return endpoints;
    }

    /// <inheritdoc/>
    public async Task ValidateAsync(CancellationToken cancel = default)
    {
        JObject health = await GetJsonAsync($"https://api.runpod.ai/v2/{endpointId}/health", cancel);
        Logs.Debug($"{Tag} Endpoint {endpointId} health: workers={health["workers"]?.ToString(Newtonsoft.Json.Formatting.None)}, jobs={health["jobs"]?.ToString(Newtonsoft.Json.Formatting.None)}");
    }

    /// <inheritdoc/>
    public async Task<JArray> CheckEndpointAsync(LeaseRequest request, int maxWorkers, CancellationToken cancel)
    {
        JArray findings = [];
        JObject endpoint = await GetJsonAsync($"https://api.runpod.io/v2/serverless/{endpointId}", cancel);
        int workersMax = endpoint["workers"]?["max"]?.Value<int>() ?? 0;
        long executionTimeoutMs = endpoint["timeout"]?.Value<long>() ?? 0;
        string image = endpoint["image"]?.ToString() ?? "";
        List<string> ports = TemplatePorts(endpoint["ports"]);
        Logs.Debug($"{Tag} Endpoint {endpointId}: image '{image}', ports [{string.Join(", ", ports)}].");
        if (image.Length > 0 && !ports.Any(p => p.Equals($"{WorkerPort}/http", StringComparison.OrdinalIgnoreCase)))
        {
            findings.Add(ICloudProvider.Finding("error", $"The endpoint does not expose port {WorkerPort} as HTTP, so RunPod's proxy cannot reach the worker's SwarmUI and workers never become usable. Edit the endpoint and add {WorkerPort} under Container configuration, Expose HTTP ports."));
        }
        int timeoutSec = (int)(executionTimeoutMs / 1000);
        if (timeoutSec > 0 && timeoutSec - LeaseTimeoutMargin < 600)
        {
            findings.Add(ICloudProvider.Finding(timeoutSec - LeaseTimeoutMargin < 60 ? "error" : "warning", $"The endpoint's execution timeout is only {timeoutSec}s, so each worker lease lasts at most {LeaseSecondsFor(timeoutSec)}s. Raise it on the endpoint to {MaxLeaseSeconds + LeaseTimeoutMargin}s."));
        }
        if (workersMax > 0 && workersMax < maxWorkers)
        {
            findings.Add(ICloudProvider.Finding("warning", $"Max Workers is {maxWorkers}, but the endpoint allows only {workersMax}. Scaling will stop at {workersMax}."));
        }
        if (CloudBackendTypes.NeedsCuda13(image) && AllowsCudaBelow(endpoint["gpu"]?["allowedCudaVersions"], endpoint["gpu"]?["minCudaVersion"]?.ToString(), 13.0))
        {
            findings.Add(ICloudProvider.Finding("error", "The endpoint runs the HartsyInference image but allows hosts older than CUDA 13.0. Its GPU kernels need a CUDA 13 driver, so workers on older hosts cannot start their backend. Edit the endpoint and set the minimum CUDA version to 13.0."));
        }
        if (image.Length > 0 && !image.Contains("swarmui-worker-runpod", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(ICloudProvider.Finding("warning", $"The endpoint runs '{image}', not the Hartsy RunPod worker (kalebbroo/swarmui-worker-runpod). Other images will not answer lease requests."));
        }
        if (image.EndsWith(":latest", StringComparison.OrdinalIgnoreCase) || (image.Length > 0 && !image.Contains(':')))
        {
            findings.Add(ICloudProvider.Finding("warning", $"The endpoint's image '{image}' is not pinned to a version. Pin a release tag so workers do not change underneath you."));
        }
        return findings;
    }

    /// <summary>True if an endpoint can place workers on a CUDA version below <paramref name="minimum"/>: its minimum is lower or unset, and its allowed list (none listed means any) includes a lower one.</summary>
    internal static bool AllowsCudaBelow(JToken allowed, string minCudaVersion, double minimum)
    {
        if (ParseCuda(minCudaVersion) >= minimum)
        {
            return false;
        }
        List<double> versions = [.. TemplatePorts(allowed).Select(ParseCuda)];
        return versions.Count == 0 || versions.Any(v => v < minimum);
    }

    /// <summary>A "major.minor" CUDA version as a number, or 0 if missing or unreadable.</summary>
    static double ParseCuda(string version)
    {
        return double.TryParse(version, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : 0;
    }

    /// <summary>The worker's gateway port, which the endpoint must expose as HTTP for RunPod's proxy to reach it.</summary>
    public const int WorkerPort = 7801;

    /// <summary>A list field of the endpoint (exposed ports such as "7801/http", or CUDA versions), whether sent as a list or one comma-separated string.</summary>
    internal static List<string> TemplatePorts(JToken ports)
    {
        IEnumerable<string> raw = ports is JArray list ? list.Select(p => p.ToString()) : (ports?.ToString() ?? "").Split(',');
        return [.. raw.Select(p => p.Trim()).Where(p => p.Length > 0)];
    }

    /// <summary>Submits an async job and returns its ID.</summary>
    async Task<string> SubmitJobAsync(JObject input, CancellationToken cancel)
    {
        JObject payload = new() { ["input"] = input };
        using HttpResponseMessage response = await HttpRetry.SendAsync(CloudApiClient.Http, () => Request(HttpMethod.Post, $"https://api.runpod.ai/v2/{endpointId}/run", payload), Tag, cancel);
        JObject result = await ReadJsonAsync(response, "/run", cancel);
        return result["id"]?.ToString() ?? throw new SwarmReadableErrorException("RunPod did not return a job ID for the lease request.");
    }

    /// <summary>GETs a RunPod API URL as JSON, with readable errors.</summary>
    async Task<JObject> GetJsonAsync(string url, CancellationToken cancel)
    {
        using HttpResponseMessage response = await HttpRetry.SendAsync(CloudApiClient.Http, () => Request(HttpMethod.Get, url, null), Tag, cancel);
        return await ReadJsonAsync(response, new Uri(url).AbsolutePath, cancel);
    }

    /// <summary>Cancels a job, retrying a few times until RunPod accepts, and gives up after one attempt when shutting down so releasing never throws.
    /// Returns false if it never did: the job may then still hold (or later get) a worker, which the lease ends itself after its startup grace.</summary>
    async Task<bool> CancelJobConfirmedAsync(string jobId)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0)
            {
                if (Program.GlobalProgramCancel.IsCancellationRequested)
                {
                    break;
                }
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1 << attempt), Program.GlobalProgramCancel);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            if (await CancelJobAsync(jobId))
            {
                return true;
            }
        }
        Logs.Warning($"{Tag} Could not confirm cancelling RunPod job {jobId}; if it holds a worker, that worker stops on its own when its job runs out.");
        return false;
    }

    /// <summary>Cancels a job. Best-effort: never throws. Returns true only if RunPod accepted the cancel.</summary>
    async Task<bool> CancelJobAsync(string jobId)
    {
        try
        {
            using HttpResponseMessage response = await HttpRetry.SendAsync(CloudApiClient.Http, () => Request(HttpMethod.Post, $"https://api.runpod.ai/v2/{endpointId}/cancel/{jobId}", null), Tag, CancellationToken.None);
            Logs.Debug($"{Tag} Cancel of job {jobId} answered {(int)response.StatusCode}.");
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Logs.Verbose($"{Tag} Cancel failed for {jobId}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Builds an authenticated request.</summary>
    HttpRequestMessage Request(HttpMethod method, string url, JObject body)
    {
        HttpRequestMessage request = new(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
        }
        return request;
    }

    /// <summary>Reads a JSON response, turning RunPod's error statuses into readable messages.</summary>
    async Task<JObject> ReadJsonAsync(HttpResponseMessage response, string what, CancellationToken cancel)
    {
        string text = await response.Content.ReadAsStringAsync(cancel);
        int status = (int)response.StatusCode;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new RunPodApiException(status, "RunPod rejected the API key (401/403). Check your key in User Settings, API Keys.");
        }
        if (response.StatusCode is HttpStatusCode.NotFound)
        {
            throw new RunPodApiException(status, $"RunPod endpoint '{endpointId}' (or the job asked about) was not found. Check the Endpoint ID setting.");
        }
        if (response.StatusCode is HttpStatusCode.TooManyRequests)
        {
            throw new RunPodApiException(status, "RunPod is rate limiting this account. Wait a minute and try again.");
        }
        if (response.StatusCode is HttpStatusCode.Conflict && text.Contains("ENDPOINT_PAUSED"))
        {
            throw new RunPodApiException(status, $"RunPod endpoint '{endpointId}' is paused (its Max Workers is 0). Edit the endpoint on RunPod's Serverless page and set Max Workers to at least this card's Max Workers.");
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new RunPodApiException(status, $"RunPod API {what} failed ({status}): {text[..Math.Min(text.Length, 300)]}");
        }
        try
        {
            return JObject.Parse(text);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            throw new SwarmReadableErrorException($"RunPod API {what} returned something that is not JSON.");
        }
    }
}
