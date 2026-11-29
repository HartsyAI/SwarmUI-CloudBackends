using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>What a lease asks the provider for. Mirrors the backend's settings at the time of the request.</summary>
public class LeaseRequest
{
    /// <summary>Seconds a leased worker may sit with no generation before it is released.</summary>
    public int IdleSeconds;

    /// <summary>Seconds a new lease may wait for its first generation.</summary>
    public int StartupGraceSeconds;

    /// <summary>Longest to wait for a worker to be assigned and answer, in seconds.</summary>
    public int StartupTimeoutSec;
}

/// <summary>A serverless cloud GPU provider as seen by <see cref="CloudBackendBase"/>, built per backend with the owner's API key and the endpoint.
/// Every worker is held by one lease, a provider-native handle (a RunPod job, a Vast.ai session) that keeps the worker assigned while in use and lets it go when idle, which is what lets the provider's autoscaler see real demand and add workers.</summary>
public interface ICloudProvider : IDisposable
{
    /// <summary>The lease protocol this extension speaks. Workers older than this are refused.</summary>
    const int RequiredProtocol = 2;

    /// <summary>How often to poll while waiting for a worker, in milliseconds.</summary>
    const int PollIntervalMs = 2000;

    /// <summary>Human-readable provider name shown in logs and status responses.</summary>
    string ProviderName { get; }

    /// <summary>Leases a worker and returns once its gateway address and token are known. Cancelling <paramref name="cancel"/> before a worker is assigned withdraws the request so nothing is billed;
    /// once one is assigned it is returned anyway, since it is already being paid for.</summary>
    Task<CloudWorkerInfo> AcquireWorkerAsync(LeaseRequest request, CancellationToken cancel);

    /// <summary>True while the lease still holds its worker.</summary>
    Task<bool> IsLeaseActiveAsync(CloudWorkerInfo worker, CancellationToken cancel);

    /// <summary>Called while the worker is in use. A provider whose worker releases itself on idle (RunPod) does nothing; one whose lease has a client-side lifetime (Vast.ai) extends it only when close to running out.</summary>
    Task RenewLeaseAsync(CloudWorkerInfo worker, CancellationToken cancel);

    /// <summary>Ends the lease now. Best-effort; never throws.</summary>
    Task ReleaseLeaseAsync(CloudWorkerInfo worker);

    /// <summary>Cheap validation of credentials and endpoint, called at backend init. Throws readable errors.</summary>
    Task ValidateAsync(CancellationToken cancel = default);

    /// <summary>Checks the endpoint's provider-side configuration against this backend's settings and returns findings,
    /// each <c>{ "level": "error"|"warning", "message": ... }</c>. Empty means nothing to report.</summary>
    Task<JArray> CheckEndpointAsync(LeaseRequest request, int maxWorkers, CancellationToken cancel);

    /// <summary>The account's serverless endpoints, for the card's endpoint dropdown: each <c>{ "id", "name", "image", "max_workers" }</c>,
    /// where <c>id</c> is the value the EndpointId setting takes. Needs only the API key, not an endpoint.</summary>
    Task<JArray> ListEndpointsAsync(CancellationToken cancel);

    /// <summary>The URL this extension should use to reach a leased worker's gateway. Usually <see cref="CloudWorkerInfo.PublicUrl"/>;
    /// Vast.ai returns a loopback relay that verifies Vast's own certificate authority.</summary>
    string GetConnectUrl(CloudWorkerInfo worker) => worker.PublicUrl;

    /// <summary>Builds one validation finding.</summary>
    static JObject Finding(string level, string message)
    {
        return new JObject { ["level"] = level, ["message"] = message };
    }
}
