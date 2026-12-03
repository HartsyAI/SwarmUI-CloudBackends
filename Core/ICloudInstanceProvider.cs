using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Where a started cloud instance can be reached, and what to call it.</summary>
public class CloudInstanceInfo
{
    /// <summary>Publicly reachable base URL of the SwarmUI running on the instance.</summary>
    public string PublicUrl;

    /// <summary>Provider-side identifier, for example a RunPod pod ID.</summary>
    public string InstanceId;

    /// <summary>Human-readable description of the hardware, used in the backend title.</summary>
    public string Description;
}

/// <summary>A cloud provider that rents a whole instance (a pod, a VM) that stays up until stopped, unlike a serverless worker woken per request.
/// It only drives the provider's API to get SwarmUI reachable at a URL and to shut it down again; sessions, models and generation are handled by core's <c>SwarmSwarmBackend</c>, which the backend attaches to that URL.</summary>
public interface ICloudInstanceProvider
{
    /// <summary>How often to poll the provider while an instance starts, in milliseconds.</summary>
    const int PollIntervalMs = 5000;

    /// <summary>Human-readable provider name shown in logs and titles.</summary>
    string ProviderName { get; }

    /// <summary>Provider-side ID of the instance this provider is bound to, or empty until one is resolved.
    /// Set as soon as one is created or found, even if the start later fails, so the backend can remember it for reattachment (a created instance bills whether or not the start finished).</summary>
    string ActiveInstanceId { get; }

    /// <summary>Cheap check that credentials and configuration are usable, called before anything is started.
    /// Throw <see cref="SwarmUI.Utils.SwarmReadableErrorException"/> with an actionable message on failure.</summary>
    Task ValidateAsync(CancellationToken cancel = default);

    /// <summary>Starts (or creates, or resumes) the instance and returns once its SwarmUI is reachable.
    /// May block for minutes on a cold start.</summary>
    Task<CloudInstanceInfo> StartInstanceAsync(int maxWaitSeconds, CancellationToken cancel = default);

    /// <summary>Releases the instance, stopping or destroying it according to the provider's configuration.</summary>
    Task ReleaseInstanceAsync(CancellationToken cancel = default);

    /// <summary>Live status of the instance, or before one is resolved, of the remembered instance a Start would resume; null if there is neither. Cached briefly unless <paramref name="forceRefresh"/> is set, so UI polls do not hammer the provider's rate-limited API.</summary>
    Task<CloudInstanceStatus> GetStatusAsync(bool forceRefresh = false, CancellationToken cancel = default);

    /// <summary>Running instances on the account that this extension created (by name, or by an ID it remembers), as <c>{id, name, status, cost_per_hr}</c>.</summary>
    Task<List<JObject>> ListManagedRunningAsync(ICollection<string> knownIds, CancellationToken cancel = default);

    /// <summary>Stops any instance on the account by ID (orphan cleanup). Keeps its disk.</summary>
    Task StopByIdAsync(string instanceId, CancellationToken cancel = default);

    /// <summary>Binds the provider to an instance an earlier SwarmUI run kept (running, still starting, or stopped since) and returns its status; null
    /// when it is gone. A provider that cannot do this returns null, so its instances are never kept through a restart.</summary>
    Task<CloudInstanceStatus> AdoptInstanceAsync(string instanceId, CancellationToken cancel = default) => Task.FromResult<CloudInstanceStatus>(null);

    /// <summary>Waits for the SwarmUI on the instance the provider is already bound to and returns where it answers, like
    /// <see cref="StartInstanceAsync"/> but never creating, starting or resuming anything. Null when the provider cannot; throws if it does not answer in time.</summary>
    Task<CloudInstanceInfo> ConnectInstanceAsync(int maxWaitSeconds, CancellationToken cancel = default) => Task.FromResult<CloudInstanceInfo>(null);
}
