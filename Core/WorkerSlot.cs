using SwarmUI.Backends;
using SwarmUI.Text2Image;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>One leased serverless worker and the swarm child attached to it.</summary>
public class WorkerSlot
{
    /// <summary>The lease and how to reach the worker.</summary>
    public CloudWorkerInfo Worker;

    /// <summary>The provider that created the lease, always used to renew, check and release it, even after the backend rebuilds its own provider (for example on an API key change), since the lease belongs to this one's account.</summary>
    public ICloudProvider Provider;

    /// <summary>Held from before lease submission through provider release.</summary>
    internal IDisposable Capacity;

    /// <summary>The address this extension (and the child) connects to: the worker's URL, or a local TLS relay to it.</summary>
    public string ConnectUrl;

    /// <summary>The attached owner-bound swarm child, which mirrors the worker's own backends.</summary>
    public BackendHandler.BackendData Child;

    /// <summary>When the lease was acquired.</summary>
    public DateTime StartedUtc = DateTime.UtcNow;

    /// <summary>Earliest time (Environment.TickCount64) to ask the provider again whether the lease is still held.</summary>
    public long NextLeaseCheckTick;

    /// <summary>Earliest time (Environment.TickCount64) to consider renewing the lease again.</summary>
    public long NextRenewTick;

    /// <summary>Set once the slot is being removed, so no new work is handed to it.</summary>
    public volatile bool Removing;

    /// <summary>Prepared files live for one lease. Never save this worker's listing as an endpoint inventory.</summary>
    internal volatile bool HasTemporaryModels;

    sealed record Confirmation(object Batch, PreparationFile[] Files);
    sealed record Reservation(T2IParamInput Owner, TaskCompletionSource Finished);
    volatile Confirmation confirmed;
    Reservation reservation;

    // One filesystem is shared by all of this worker's mirrors. Close admission before the final busy check.
    internal bool TryReservePreparation(T2IParamInput input)
    {
        Reservation next = new(input, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Interlocked.CompareExchange(ref reservation, next, null) is not null)
        {
            return false;
        }
        if (Removing || InUse)
        {
            ReleasePreparation();
            return false;
        }
        confirmed = null;
        return true;
    }

    internal void ReleasePreparation() => Interlocked.Exchange(ref reservation, null)?.Finished.TrySetResult();

    internal bool ReservedForAnother(T2IParamInput input) => Volatile.Read(ref reservation) is Reservation active && !ReferenceEquals(active.Owner, input);

    internal Task WhenReady(CancellationToken cancel) => Volatile.Read(ref reservation)?.Finished.Task.WaitAsync(cancel) ?? Task.CompletedTask;

    internal void Confirm(ModelPreparation batch, PreparationFile[] files) => confirmed = new(batch.Batch, files);

    internal bool Verified(ModelPreparation batch, T2IParamInput input)
    {
        Confirmation current = confirmed;
        return batch.Selected(input).All(file => current?.Batch == batch.Batch && current.Files.Contains(file));
    }

    /// <summary>The worker's own generating backends, as mirrored by the child. Empty until the mirror arrives.</summary>
    public IEnumerable<BackendHandler.T2IBackendData> Grandchildren
        => Child?.AbstractBackend is SwarmSwarmBackend swarm ? swarm.ControlledNonrealBackends.Values : [];

    /// <summary>The mirrored backends that are up and able to generate.</summary>
    public IEnumerable<BackendHandler.T2IBackendData> RunningGrandchildren
        => Removing ? [] : Grandchildren.Where(d => d.Backend.Status == BackendStatus.RUNNING);

    /// <summary>True while any of this worker's backends is generating or has work queued.</summary>
    public bool InUse => Grandchildren.Any(d => d.CheckIsInUseAtAll);
}
