using Hartsy.Extensions.CloudBackends.Core;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;
using System.Net.Http;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary>Cloud Run Admin API calls for GPU services: create, read, delete, and list in a region. Each worker is its own service with one instance. Every call uses a short-lived token from <see cref="GoogleTokenSource"/>.</summary>
public class GoogleCloudRunApi
{
    /// <summary>Cloud Run Admin API v2 root. Resource paths are appended to it.</summary>
    public const string ApiRoot = "https://run.googleapis.com/v2/";

    /// <summary>Label every service this extension creates carries, so orphans can be found.</summary>
    public const string ManagedLabelKey = "managed-by";

    /// <summary>Value of <see cref="ManagedLabelKey"/> on managed services.</summary>
    public const string ManagedLabelValue = "swarmui-cloudbackends";

    /// <summary>How often a long-running operation is polled, in milliseconds.</summary>
    const int OperationPollMs = 3000;

    /// <summary>Longest a single operation may run before it is abandoned.</summary>
    static readonly TimeSpan OperationTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Project the credentials belong to.</summary>
    readonly string ProjectId;

    /// <summary>Client that adds the bearer token and maps Cloud Run's errors.</summary>
    readonly CloudApiClient Api;

    /// <summary>Creates a client for one service account.</summary>
    /// <param name="credentials">Parsed service account key.</param>
    /// <param name="tokens">Token source for that key.</param>
    public GoogleCloudRunApi(GoogleCredentials credentials, GoogleTokenSource tokens)
    {
        ProjectId = credentials.ProjectId;
        Api = new CloudApiClient("Google Cloud Run", ApiRoot, "", MapError, tokens.GetAccessTokenAsync);
    }

    /// <summary>Creates a client for the service account in a key file, with its own token source.</summary>
    /// <param name="apiKey">The service account JSON key, as the user pasted it.</param>
    public static GoogleCloudRunApi Create(string apiKey)
    {
        GoogleCredentials credentials = GoogleCredentials.Parse(apiKey);
        return new GoogleCloudRunApi(credentials, new GoogleTokenSource(credentials, CloudApiClient.Http));
    }

    /// <summary>Path of a region's services collection, for example <c>projects/p/locations/us-central1/services</c>.</summary>
    /// <param name="region">Region name.</param>
    string ServicesPath(string region)
    {
        return $"projects/{ProjectId}/locations/{region}/services";
    }

    /// <summary>Reads one service, or null if it does not exist.</summary>
    /// <param name="region">Region the service is in.</param>
    /// <param name="name">Service name.</param>
    /// <param name="cancel">Cancels the request.</param>
    public async Task<JObject> GetServiceAsync(string region, string name, CancellationToken cancel = default)
    {
        return (await Api.ApiAsync(HttpMethod.Get, $"{ServicesPath(region)}/{name}", null, cancel, allowNotFound: true)) as JObject;
    }

    /// <summary>Creates a service and waits for the create operation to finish.</summary>
    /// <param name="region">Region to create it in.</param>
    /// <param name="name">Service name, which becomes part of its URL.</param>
    /// <param name="body">Service resource, as <see cref="GoogleCloudRunProvider.BuildServiceBody"/> builds it.</param>
    /// <param name="cancel">Cancels the wait. The create itself is never cancelled mid-flight.</param>
    public async Task CreateServiceAsync(string region, string name, JObject body, CancellationToken cancel = default)
    {
        JToken op = await Api.ApiAsync(HttpMethod.Post, $"{ServicesPath(region)}?serviceId={Uri.EscapeDataString(name)}", body, CancellationToken.None);
        await WaitForOperationAsync(op as JObject, cancel);
    }

    /// <summary>Deletes a service and waits for the delete to finish. A missing service is ignored.</summary>
    /// <param name="region">Region the service is in.</param>
    /// <param name="name">Service name.</param>
    /// <param name="cancel">Cancels the wait.</param>
    public async Task DeleteServiceAsync(string region, string name, CancellationToken cancel = default)
    {
        JToken op = await Api.ApiAsync(HttpMethod.Delete, $"{ServicesPath(region)}/{name}", null, cancel, allowNotFound: true);
        if (op is not null)
        {
            await WaitForOperationAsync(op as JObject, cancel);
        }
    }

    /// <summary>Lists every service in a region that carries this extension's managed label. The API has no label filter, so the page list is filtered here.</summary>
    /// <param name="region">Region to list.</param>
    /// <param name="cancel">Cancels the request.</param>
    public async Task<List<JObject>> ListManagedServicesAsync(string region, CancellationToken cancel = default)
    {
        List<JObject> result = [];
        string pageToken = null;
        do
        {
            string query = ServicesPath(region) + (pageToken is null ? "" : $"?pageToken={Uri.EscapeDataString(pageToken)}");
            JToken resp = await Api.ApiAsync(HttpMethod.Get, query, null, cancel);
            if (resp?["services"] is JArray services)
            {
                foreach (JObject svc in services.OfType<JObject>())
                {
                    if (svc["labels"]?[ManagedLabelKey]?.ToString() == ManagedLabelValue)
                    {
                        result.Add(svc);
                    }
                }
            }
            pageToken = resp?["nextPageToken"]?.ToString();
        }
        while (!string.IsNullOrEmpty(pageToken));
        return result;
    }

    /// <summary>Waits for a worker's SwarmUI to answer at its service address.</summary>
    /// <param name="publicUrl">Service URL, for example <c>https://swarmui-x-abc.a.run.app</c>.</param>
    /// <param name="deadline">When to give up.</param>
    /// <param name="hint">Message suffix that says what to check when the worker never answers.</param>
    /// <param name="workerToken">Gateway token the worker must accept.</param>
    /// <param name="cancel">Cancels the wait.</param>
    public Task WaitForWorkerAsync(string publicUrl, DateTime deadline, string hint, string workerToken, CancellationToken cancel)
    {
        return Api.WaitForSwarmAsync(publicUrl, deadline, hint, workerToken, CloudApiClient.Http, cancel);
    }

    /// <summary>Waits for a long-running operation to report done. Throws a readable error if it finished with one.</summary>
    /// <param name="op">Operation returned by the create or delete call, or null when none was returned.</param>
    /// <param name="cancel">Cancels the wait.</param>
    async Task WaitForOperationAsync(JObject op, CancellationToken cancel)
    {
        if (op is null || op["done"]?.ToObject<bool>() == true)
        {
            ThrowIfOperationFailed(op);
            return;
        }
        string name = op["name"]?.ToString();
        DateTime until = DateTime.UtcNow + OperationTimeout;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(OperationPollMs, cancel);
            op = await Api.ApiAsync(HttpMethod.Get, name, null, cancel) as JObject ?? op;
            if (op["done"]?.ToObject<bool>() == true)
            {
                ThrowIfOperationFailed(op);
                return;
            }
        }
        throw new SwarmReadableErrorException($"Cloud Run operation '{name}' did not finish within {OperationTimeout.TotalMinutes:0} minutes.");
    }

    /// <summary>Throws a readable error when a finished operation carries one.</summary>
    /// <param name="op">Finished operation, or null.</param>
    static void ThrowIfOperationFailed(JObject op)
    {
        JToken error = op?["error"];
        if (error is null)
        {
            return;
        }
        int code = error["code"]?.ToObject<int>() ?? 0;
        string message = error["message"]?.ToString() ?? "unknown error";
        throw MapError(code, message);
    }

    /// <summary>Maps Cloud Run's failures to messages that say what to fix.</summary>
    /// <param name="status">HTTP status, or the operation error code.</param>
    /// <param name="detail">Raw error body or message from Google.</param>
    internal static Exception MapError(int status, string detail)
    {
        string body = detail ?? "";
        if (body.Contains("SERVICE_DISABLED", StringComparison.Ordinal) || body.Contains("has not been used in project", StringComparison.Ordinal))
        {
            return new SwarmReadableErrorException("Cloud Run API is not enabled for this project. Enable it at console.cloud.google.com/apis/library/run.googleapis.com, then try again.");
        }
        if (status == 409 || body.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return new SwarmReadableErrorException("A Cloud Run service with that name already exists in this region, and this card did not create it. Rename the card's instance, or delete the old service.");
        }
        if (body.Contains("QUOTA", StringComparison.Ordinal) || body.Contains("quota", StringComparison.Ordinal))
        {
            return new SwarmReadableErrorException("Cloud Run GPU quota is exceeded for this region. Request more under IAM & Admin, Quotas (Cloud Run GPU quota), then try again.");
        }
        if (status == 403 || status == 401)
        {
            return new SwarmReadableErrorException("Cloud Run refused the request (permission denied). Check that the service account has the Cloud Run Admin role and Service Account User on itself.");
        }
        return new CloudApiException("Google Cloud Run", status, body);
    }
}
