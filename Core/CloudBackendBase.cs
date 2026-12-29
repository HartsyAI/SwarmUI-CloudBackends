using System.Collections.Concurrent;
using System.Net.Http;
using System.Runtime.CompilerServices;
using FreneticUtilities.FreneticDataSyntax;
using FreneticUtilities.FreneticExtensions;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Backends;
using SwarmUI.Core;
using SwarmUI.Media;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>A serverless cloud GPU backend (RunPod Serverless, Vast.ai Serverless), owned by one user. It never generates itself.
/// Each worker is held by a provider-native lease (<see cref="ICloudProvider"/>) and gets an owner-bound swarm child attached that mirrors the worker's own backends, and core routes generations straight to those.
/// This backend only takes a request when no free mirrored backend can, and then leases another worker, up to <see cref="BaseSettings.MaxWorkers"/>, and hands the request over.
/// Workers are let go when idle, by the worker itself (RunPod) or by the lease lapsing (Vast.ai), so an idle endpoint costs nothing.</summary>
public abstract class CloudBackendBase : AbstractT2IBackend, ICloudBackend
{
    /// <inheritdoc/>
    public string CloudProviderName => Provider?.ProviderName;

    /// <inheritdoc/>
    public string OwnerUserId { get; set; }

    /// <summary>The owning user, resolved fresh from the user DB, or null if the user no longer exists.</summary>
    public User Owner => string.IsNullOrWhiteSpace(OwnerUserId) ? null : Program.Sessions.GetUser(OwnerUserId, makeNew: false);

    /// <summary>The API key the current <see cref="Provider"/> was built with, for rotation detection.</summary>
    protected string ProviderApiKey;

    /// <inheritdoc/>
    public bool IsUsingApiKey(string apiKey) => apiKey == ProviderApiKey;

    /// <summary>The active provider, created in Init (and rebuilt on API key rotation).</summary>
    public ICloudProvider Provider;

    /// <summary>Shared client for this extension's own calls to worker gateways (TLS to Vast goes through the relay).</summary>
    public static readonly HttpClient HttpClient = NetworkBackendUtils.MakeHttpClient();

    /// <summary>Model metadata known for this endpoint, per subtype, or null before it has ever been learned.</summary>
    public ConcurrentDictionary<string, Dictionary<string, JObject>> RemoteModels = null;

    ConcurrentDictionary<string, List<string>> discovered;

    internal void PublishInventory(ConcurrentDictionary<string, List<string>> inventory)
    {
        discovered = inventory;
        // The core matcher runs before IsValidForThisBackend. This service can satisfy three types on demand.
        Models = inventory is null || !ModelPreparation.Enabled(this) ? inventory
            : new(inventory.Where(pair => pair.Key is not ("Stable-Diffusion" or "LoRA" or "VAE")));
    }

    /// <summary>Feature IDs the workers' own backends advertise.</summary>
    public ConcurrentDictionary<string, string> RemoteFeatureCombo = new();

    /// <summary>Leased workers. Read freely from snapshots; modify only under <see cref="SlotLock"/>.</summary>
    public volatile WorkerSlot[] Slots = [];

    internal static readonly bool RequireInventory = Environment.GetEnvironmentVariable("SWARM_CLOUD_REQUIRE_INVENTORY") == "1";

    internal static bool HasCheckpoint(ConcurrentDictionary<string, List<string>> inventory, string model)
    {
        return !string.IsNullOrWhiteSpace(model) && inventory is not null
            && inventory.TryGetValue("Stable-Diffusion", out List<string> names)
            && (names.Contains(model) || names.Contains($"{model}.safetensors"));
    }

    internal bool InventoryAllows(T2IParamInput input)
    {
        if (!RequireInventory)
        {
            return true;
        }
        string model = GetModelFromInput(input);
        return HasCheckpoint(discovered ?? Models, model)
            || (!string.IsNullOrWhiteSpace(model) && ModelPreparation.For(this, input)?.Files.Any(f => f.Matches("Stable-Diffusion", model)) == true);
    }

    // A failed image or exhausted endpoint should not keep accepting automatic leases in a loop.
    internal sealed class AcquisitionHealth
    {
        int failures;
        long retryAt;

        public bool CoolingDown(long now) => now < Interlocked.Read(ref retryAt);

        public void RecordFailure(long now)
        {
            if (Interlocked.Increment(ref failures) >= 3)
            {
                Interlocked.Exchange(ref retryAt, now + 60_000);
            }
        }

        public void Reset()
        {
            Interlocked.Exchange(ref failures, 0);
            Interlocked.Exchange(ref retryAt, 0);
        }
    }

    readonly AcquisitionHealth health = new();

    /// <summary>Guards changes to <see cref="Slots"/> and the pick-and-claim of a mirrored backend.</summary>
    public readonly SemaphoreSlim SlotLock = new(1, 1);

    /// <summary>Leases being acquired right now. Changed only under <see cref="ReserveLock"/>.</summary>
    int PendingAcquires = 0;

    // A batch can start several leases for the same session. Discovery and spare leases
    // have no generation waiting on them and must never light up a session's status.
    internal sealed class GenerationStarts
    {
        readonly ConcurrentDictionary<Task, string> pending = new();

        public void Track(Task lease, string sessionId)
        {
            if (!string.IsNullOrEmpty(sessionId) && !lease.IsCompleted)
            {
                pending.TryAdd(lease, sessionId);
            }
        }

        public void Forget(Task lease) => pending.TryRemove(lease, out _);

        public bool ForSession(string sessionId) => pending.Any(pair => pair.Value == sessionId && !pair.Key.IsCompleted);
    }

    internal readonly GenerationStarts Starts = new();

    /// <summary>Makes the capacity check and the reservation of a new lease one step, so two callers can never both take the last place.</summary>
    readonly object ReserveLock = new();

    /// <summary>Set when shutdown begins. Leases that complete afterwards release themselves instead of attaching.</summary>
    volatile bool ShuttingDown = false;

    /// <summary>Cancelled when shutdown begins, withdrawing leases the provider has not assigned a worker to yet.</summary>
    CancellationTokenSource Lifetime = new();

    /// <summary>Serializes model discovery, so concurrent requests share one worker instead of each leasing their own.</summary>
    readonly SemaphoreSlim DiscoveryLock = new(1, 1);

    /// <summary>True while a maintenance tick is running, so ticks never overlap.</summary>
    int TickRunning = 0;

    /// <summary>Throttles <see cref="OnTick"/>, which core fires about once a second.</summary>
    long NextTick = 0;

    /// <summary>Settings every serverless provider shares, copied in from the card's section; the card's <see cref="CloudBackendsBackend.Settings"/> documents them.</summary>
    public class BaseSettings : AutoConfiguration
    {
        /// <summary>RunPod endpoint ID, or Vast.ai endpoint name.</summary>
        public string EndpointId = "";

        /// <summary>Most workers this backend may run at once.</summary>
        public int MaxWorkers = 1;

        /// <summary>Seconds a worker may sit with no generation before it is released.</summary>
        public int IdleSeconds = 120;

        /// <summary>Seconds to wait for a worker to start and answer.</summary>
        public int StartupTimeoutSec = 900;
    }

    /// <summary>Longest a single lease may last, in seconds. RunPod shortens it to fit the endpoint's execution timeout.</summary>
    public const int MaxLeaseSeconds = 3600;

    /// <summary>How often to poll while waiting for a worker, in milliseconds.</summary>
    public const int PollIntervalMs = 2000;

    /// <summary>Returns the subclass's settings cast to <see cref="BaseSettings"/>.</summary>
    public abstract BaseSettings BaseConfig { get; }

    /// <summary><see cref="BaseSettings.MaxWorkers"/>, within sane bounds and the provider's own limit.</summary>
    public int MaxWorkers => Math.Clamp(Math.Min(BaseConfig.MaxWorkers, Provider?.WorkerLimit() ?? int.MaxValue), 1, 64);

    /// <summary>What a new lease asks for, from the current settings. The startup grace follows the startup timeout, since the worker must wait long enough for this side to attach and for its own backend to load.</summary>
    public LeaseRequest MakeLeaseRequest()
    {
        return new LeaseRequest
        {
            IdleSeconds = Math.Clamp(BaseConfig.IdleSeconds, 5, 3600),
            StartupGraceSeconds = Math.Clamp(BaseConfig.StartupTimeoutSec, 60, 3600),
            MaxLeaseSeconds = MaxLeaseSeconds,
            StartupTimeoutSec = Math.Max(30, BaseConfig.StartupTimeoutSec),
            PollIntervalMs = PollIntervalMs
        };
    }

    /// <summary>Creates a provider on the owner's API key.</summary>
    protected abstract ICloudProvider CreateProvider(string apiKey);

    /// <summary>The provider API key of <paramref name="user"/>. Throws a readable error if missing.</summary>
    protected abstract string GetApiKey(User user);

    /// <summary>Throw <see cref="SwarmReadableErrorException"/> if the session user lacks permission.</summary>
    public abstract void CheckPermission(Session session);

    /// <summary>Throws if this backend's settings are not usable. Runs before the provider is built.</summary>
    protected virtual void CheckRequiredConfig()
    {
        if (string.IsNullOrWhiteSpace(BaseConfig.EndpointId))
        {
            throw new SwarmReadableErrorException("Endpoint ID is not configured. Set it in the backend settings.");
        }
    }

    /// <inheritdoc/>
    /// <remarks>Accepts a request only when this backend is the right one to take it: it belongs to the requester, no free local (or already-rented) backend could serve it,
    /// no free mirrored backend of a leased worker could serve it, and there is room to lease another worker. Everything else is declined silently, since core then routes to the better candidate itself.
    /// Declining is also what keeps cost down, because accepting starts a lease. A request explicitly targeting this type can only be routed here, never to the workers' mirrored backends, so it is always taken.
    /// At capacity with workers up it waits on their backends; before any worker is up it is accepted so it queues here rather than failing for lack of a candidate.</remarks>
    public override bool IsValidForThisBackend(T2IParamInput input)
    {
        string requester = input.SourceSession?.User?.UserID;
        if (requester is not null && requester != OwnerUserId)
        {
            input.RefusalReasons.Add($"{CloudProviderName ?? "Cloud"} backend #{BackendData?.ID} belongs to another user. Your own is created automatically once your API key is set in User Settings.");
            return false;
        }
        if (ModelPreparation.Enabled(this) && NativeDownloads.Unresolved(input)
            && !ModelPreparation.Covers(ModelPreparation.Required(input), discovered, null, true, out _))
        {
            input.RefusalReasons.Add("The model provider could not verify this exact selection. Choose a version available from the provider or on the endpoint.");
            return false;
        }
        if (!InventoryAllows(input))
        {
            input.RefusalReasons.Add("Cloud checkpoint availability is unverified. Discover models on this endpoint first.");
            return false;
        }
        ModelPreparation preparation = ModelPreparation.For(this, input);
        if (ModelPreparation.Enabled(this) && (preparation?.Cancel.IsCancellationRequested == true ||
            !ModelPreparation.Covers(ModelPreparation.Required(input), discovered, preparation?.Files, false, out _)))
        {
            input.RefusalReasons.Add("A requested model is unavailable on this endpoint.");
            return false;
        }
        if (!IsAnyBackendType(input))
        {
            return true;
        }
        if (LocalBackendCanServe(input))
        {
            return false;
        }
        WorkerSlot[] slots = Slots;
        int pending = Volatile.Read(ref PendingAcquires);
        if (!input.TryGet(T2IParamTypes.ExactBackendID, out string _) && !FleetCapacity.Shared.CanServeAutomatically(slots.Length, pending))
        {
            input.RefusalReasons.Add("The serverless worker start limit has been reached.");
            return false;
        }
        if (slots.Any(s => s.RunningGrandchildren.Any(d => !d.CheckIsInUse && CanServe(d, input))))
        {
            return false;
        }
        if (CanWaitForPreparation(slots, input, preparation))
        {
            // The parent can wait for a worker-wide reservation even when the endpoint cannot start another worker.
            return true;
        }
        return !health.CoolingDown(Environment.TickCount64) && ShouldTakeRequest(slots.Length, pending, MaxWorkers, slots.Any(s => s.RunningGrandchildren.Any()));
    }

    /// <summary>Whether to take a request no free worker backend can serve. At capacity with workers up it waits on their backends instead of starting another lease; before any worker is up it is taken anyway, so it queues here and the lease underway serves it.</summary>
    internal static bool ShouldTakeRequest(int slots, int pendingAcquires, int maxWorkers, bool anyWorkerRunning)
    {
        return !(anyWorkerRunning && slots + pendingAcquires >= maxWorkers);
    }

    /// <summary>True unless the request explicitly targets a backend type.</summary>
    static bool IsAnyBackendType(T2IParamInput input)
    {
        string type = input.Get(T2IParamTypes.BackendType, "Any") ?? "Any";
        return type.Equals("Any", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True if a free backend outside any serverless subtree (a local GPU, or an instance the user already rents) can serve this request. Core may pick any valid backend to load a model on, including this one,
    /// so without this a request could lease a billed worker while a local GPU sits idle. Only a backend known to have the model counts, since one that cannot say might fail to load it.
    /// Refusal reasons are restored afterwards, so asking other backends never leaves theirs on a request they were never offered.</summary>
    bool LocalBackendCanServe(T2IParamInput input)
    {
        string model = GetModelFromInput(input);
        HashSet<string> reasons = [.. input.RefusalReasons];
        try
        {
            foreach (BackendHandler.T2IBackendData data in Handler.EnumerateT2IBackends)
            {
                AbstractT2IBackend backend = data.Backend;
                if (backend is CloudBackendBase or CloudBackendsBackend || !backend.IsEnabled || backend.ShutDownReserve || backend.Reservations != 0 || backend.Status != BackendStatus.RUNNING || backend.MaxUsages <= 0 || data.CheckIsInUse)
                {
                    continue;
                }
                if (backend is OwnerBoundSwarmBackend bound && (bound.FindCloudRoot() is CloudBackendBase || bound.IsSpecialControlled && bound.Parent is null))
                {
                    continue;
                }
                if (model is not null && !HasCheckpoint(backend.Models, model))
                {
                    continue;
                }
                if (T2IEngine.BackendMatcherFor(input)(data))
                {
                    return true;
                }
            }
            return false;
        }
        finally
        {
            input.RefusalReasons.Clear();
            input.RefusalReasons.UnionWith(reasons);
        }
    }

    /// <summary>Whether a backend would accept this request, asked the way core would. A mirrored backend pins its remote backend by ID, so a request it would refuse fails outright instead of being re-routed.</summary>
    static bool CanServe(BackendHandler.T2IBackendData data, T2IParamInput input)
    {
        // For automatic routing include the same component and model checks as a direct warm dispatch.
        // Explicit provider targets cannot match the different type or ID of a mirrored worker.
        if (IsAnyBackendType(input) && !input.TryGet(T2IParamTypes.ExactBackendID, out string _))
        {
            HashSet<string> reasons = [.. input.RefusalReasons];
            try
            {
                return T2IEngine.BackendMatcherFor(input)(data);
            }
            finally
            {
                input.RefusalReasons.Clear();
                input.RefusalReasons.UnionWith(reasons);
            }
        }
        HashSet<string> features = [.. data.Backend.SupportedFeatures];
        if (input.RequiredFlags.Any(f => !features.Contains(f) && !T2IEngine.DisregardedFeatureFlags.Contains(f)))
        {
            return false;
        }
        return data.Backend.IsValidForThisBackend(input);
    }

    static bool CanWaitForPreparation(WorkerSlot[] slots, T2IParamInput input, ModelPreparation preparation)
    {
        if (preparation is not null)
        {
            return slots.Any(s => s.RunningGrandchildren.Any(d => CanPrepare(s, d, input, preparation, out _)));
        }
        return slots.Any(s => s.ReservedForAnother(input) && s.RunningGrandchildren.Any(d =>
            d.Backend is OwnerBoundSwarmBackend worker && CanServe(worker.WithPreparedModels([]), input)));
    }

    static bool CanPrepare(WorkerSlot slot, BackendHandler.T2IBackendData data, T2IParamInput input, ModelPreparation preparation, out PreparationFile[] missing)
    {
        missing = [];
        return WorkerPreparation.Supported(slot) && data.Backend is OwnerBoundSwarmBackend worker
            && ModelPreparation.Covers(ModelPreparation.Required(input), worker.Models, preparation.Files, true, out missing)
            && preparation.Selected(input).Length > 0 && CanServe(worker.WithPreparedModels(missing), input);
    }

    /// <inheritdoc/>
    /// <remarks>Every cloud backend runs on its owner's own key, with no fallback to anyone else's. Nothing is leased here: a backend that exists because its owner generated something never spends on its own.
    /// MaxUsages is generous, since a request holds a usage here for its whole handed-off generation and leasing is limited by MaxWorkers instead. OnTick is unsubscribed first, since a re-enable can Init without a Shutdown.</remarks>
    public override async Task Init()
    {
        AddLoadStatus($"Starting {GetType().Name} backend...");
        try
        {
            CheckRequiredConfig();
            User owner = Owner ?? throw new SwarmReadableErrorException($"Cloud backend has no valid owner user ('{OwnerUserId}').");
            ProviderApiKey = GetApiKey(owner);
        }
        catch (Exception ex)
        {
            AddLoadStatus($"ERROR: {ex.Message}");
            Status = BackendStatus.ERRORED;
            return;
        }
        Provider = CreateProvider(ProviderApiKey);
        try
        {
            AddLoadStatus($"Validating {Provider.ProviderName} credentials and endpoint...");
            using CancellationTokenSource cancel = Utilities.TimedCancel(TimeSpan.FromSeconds(30));
            await Provider.ValidateAsync(cancel.Token);
        }
        catch (Exception ex)
        {
            AddLoadStatus($"ERROR: {Provider.ProviderName} validation failed: {ex.Message}");
            Status = BackendStatus.ERRORED;
            return;
        }
        ShuttingDown = false;
        health.Reset();
        Lifetime.Dispose();
        Lifetime = new CancellationTokenSource();
        LoadModelCache();
        LoadFeatureCache();
        MaxUsages = Math.Max(4, MaxWorkers * 4);
        CanLoadModels = true;
        Status = BackendStatus.RUNNING;
        Program.TickEvent -= OnTick;
        Program.TickEvent += OnTick;
        AddLoadStatus($"{Provider.ProviderName} backend ready (endpoint: {BaseConfig.EndpointId}, up to {MaxWorkers} worker(s)).");
    }

    /// <inheritdoc/>
    /// <remarks>Withdraws leases still queued and gives ones already assigned a worker a moment to release themselves (<see cref="AcquireSlotAsync"/> does that on seeing the shutdown) while the provider still exists.
    /// A lease still starting releases through the provider, so it is only disposed once none are left.</remarks>
    public override async Task Shutdown()
    {
        ShuttingDown = true;
        Program.TickEvent -= OnTick;
        Logs.Info($"[{Provider?.ProviderName ?? GetType().Name}] Backend {BackendData?.ID} shutting down, releasing {Slots.Length} worker(s)...");
        Lifetime.Cancel();
        for (int i = 0; i < 120 && PendingAcquires > 0; i++)
        {
            await Task.Delay(500);
        }
        foreach (WorkerSlot slot in Slots)
        {
            await RemoveSlotAsync(slot, "backend shutting down");
        }
        if (PendingAcquires == 0)
        {
            Provider?.Dispose();
        }
        Provider = null;
        Status = BackendStatus.DISABLED;
    }

    /// <inheritdoc/>
    public override IEnumerable<string> SupportedFeatures => RemoteFeatureCombo.IsEmpty ? ["text2image"] : RemoteFeatureCombo.Keys;

    /// <summary>Rebuilds the provider if the owner's API key changed, and releases every lease taken under the old key.
    /// The swap happens under <see cref="SlotLock"/>; the slow releases run after it, so claims are never stalled.</summary>
    async Task RefreshProviderIfKeyChangedAsync()
    {
        User owner = Owner ?? throw new SwarmReadableErrorException($"Cloud backend's owner user ('{OwnerUserId}') no longer exists.");
        string currentKey = GetApiKey(owner);
        WorkerSlot[] old;
        ICloudProvider oldProvider;
        await SlotLock.WaitAsync(Program.GlobalProgramCancel);
        try
        {
            if (currentKey == ProviderApiKey)
            {
                return;
            }
            Logs.Info($"[{Provider?.ProviderName}] API key changed for user '{OwnerUserId}'; releasing workers and rebuilding the provider for backend #{BackendData?.ID}.");
            old = Slots;
            Slots = [];
            oldProvider = Provider;
            Provider = CreateProvider(currentKey);
            ProviderApiKey = currentKey;
        }
        finally
        {
            SlotLock.Release();
        }
        foreach (WorkerSlot slot in old)
        {
            await DetachAndReleaseAsync(slot, "API key changed");
        }
        oldProvider?.Dispose();
    }

    /// <summary>Reserves room for one more lease if <see cref="MaxWorkers"/> allows it. Every call that returns true must be
    /// followed by exactly one <see cref="AcquireSlotAsync"/>, which releases the reservation when it finishes.</summary>
    internal bool TryReserveLease(out IDisposable capacity, Rematch automaticRematch = null)
    {
        capacity = null;
        lock (ReserveLock)
        {
            if (ShuttingDown || Slots.Length + PendingAcquires >= MaxWorkers)
            {
                return false;
            }
            if (FleetCapacity.Shared.Limit == 0)
            {
                throw new SwarmReadableErrorException("New serverless workers are disabled by SWARM_CLOUD_MAX_WORKERS.");
            }
            if (health.CoolingDown(Environment.TickCount64))
            {
                if (Slots.Length > 0 || PendingAcquires > 0)
                {
                    return false;
                }
                throw new SwarmReadableErrorException($"{CloudProviderName} worker startup failed repeatedly. New leases are paused for up to one minute.");
            }
            capacity = FleetCapacity.Shared.TryAcquire(out bool rateLimited);
            if (rateLimited && Slots.Length == 0 && PendingAcquires == 0)
            {
                // Another request may have spent the final start since matching. Let Swarm queue
                // on compatible local backends. Never redirect discovery or an explicit target.
                if (automaticRematch?.TryTake() == true)
                {
                    throw new AbstractBackend.PleaseRedirectException();
                }
                throw new SwarmReadableErrorException("The serverless worker start limit has been reached. Try again later.");
            }
            if (capacity is null)
            {
                return false;
            }
            PendingAcquires++;
            return true;
        }
    }

    /// <summary>Leases one worker (after <see cref="TryReserveLease"/>), waits for its SwarmUI backends, attaches the child, and adds the slot.
    /// If <paramref name="cancel"/> fires, or shutdown begins, before the provider assigns a worker, the lease is withdrawn; after that the worker is kept as a slot, since it is already paid for, unless the backend is shutting down, in which case it is released.
    /// The slot is added under <see cref="SlotLock"/>, the same lock Shutdown and a key change release under, so a worker is either added before they release every slot or never added. A lease from a provider since replaced
    /// (the owner changed their API key mid-start) belongs to the old key's account and is released through the provider it came from. Shutdown leaves the provider to the last lease still starting, which disposes it.</summary>
    async Task<WorkerSlot> AcquireSlotAsync(CancellationToken cancel, IDisposable capacity)
    {
        CloudWorkerInfo worker = null;
        ICloudProvider provider = null;
        try
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, Lifetime.Token);
            await RefreshProviderIfKeyChangedAsync();
            provider = Provider ?? throw new SwarmReadableErrorException("This cloud backend is shutting down.");
            worker = await provider.AcquireWorkerAsync(MakeLeaseRequest(), linked.Token);
            if (!string.IsNullOrEmpty(worker.ModelNotice))
            {
                Logs.Warning($"[{provider.ProviderName}] Worker {worker.WorkerId}: {worker.ModelNotice}");
            }
            WorkerSlot slot = new() { Worker = worker, Provider = provider, ConnectUrl = await provider.GetConnectUrlAsync(worker) };
            await WaitForWorkerBackendsLoadedAsync(slot, provider);
            slot.Child = CloudChildBackend.Attach(this, slot.ConnectUrl, $"[{provider.ProviderName} worker {worker.WorkerId}] Cloud Serverless", BaseConfig.StartupTimeoutSec, worker.Token is null ? null : $"Bearer {worker.Token}");
            slot.NextLeaseCheckTick = Environment.TickCount64 + 15_000;
            bool added = false;
            await SlotLock.WaitAsync(CancellationToken.None);
            try
            {
                if (!ShuttingDown && ReferenceEquals(Provider, provider))
                {
                    slot.Capacity = capacity;
                    Slots = [.. Slots, slot];
                    capacity = null;
                    added = true;
                }
            }
            finally
            {
                SlotLock.Release();
            }
            if (!added)
            {
                await CloudChildBackend.DetachAsync(Handler, slot.Child, provider.ProviderName);
                throw new SwarmReadableErrorException("This cloud backend shut down, or its API key changed, while a worker was starting; the worker was released.");
            }
            health.Reset();
            Logs.Info($"[{provider.ProviderName}] Worker {worker.WorkerId} leased and attached as backend #{slot.Child.ID} ({Slots.Length} worker(s) now).");
            return slot;
        }
        catch (Exception ex)
        {
            if (!ShuttingDown && !cancel.IsCancellationRequested && ex is not WorkerLimitReachedException && ReferenceEquals(provider, Provider))
            {
                health.RecordFailure(Environment.TickCount64);
            }
            if (worker is not null && capacity is not null)
            {
                await provider.ReleaseLeaseAsync(worker);
            }
            throw;
        }
        finally
        {
            capacity?.Dispose();
            int remaining;
            lock (ReserveLock)
            {
                remaining = --PendingAcquires;
            }
            if (remaining == 0 && ShuttingDown && Provider is null)
            {
                provider?.Dispose();
            }
        }
    }

    // Swarm resubmits the same input on redirect. Limit each request to one rematch even
    // if a competing request wins the newly free local slot before the scheduler runs.
    static readonly ConditionalWeakTable<T2IParamInput, Rematch> Rematches = new();

    internal sealed class Rematch
    {
        int used;

        internal bool TryTake() => Interlocked.CompareExchange(ref used, 1, 0) == 0;

        internal bool TryTake(bool automatic, Func<bool> available)
        {
            return automatic && Volatile.Read(ref used) == 0 && available() && TryTake();
        }
    }

    /// <summary>Finds a mirrored backend to hand this request to, leasing another worker if every current one is busy and there is room. While a new worker is starting, a current worker that frees up first takes the request instead.
    /// Interrupting the generation withdraws a lease still waiting for a worker; a spare lease still starting when this ends is left to finish in the background, withdrawn or kept as a slot if a worker was already assigned.
    /// An idle worker that refuses the request will keep refusing it, so after 30s the reason is reported instead of waiting out the timeout. If the provider holds all the workers it can, the request waits for one of them.</summary>
    async Task<T2IBackendAccess> ClaimGeneratorAsync(T2IParamInput input, bool canRedirect = false)
    {
        LeaseRequest request = MakeLeaseRequest();
        DateTime deadline = DateTime.UtcNow.AddSeconds(request.StartupTimeoutSec + 60);
        ModelPreparation preparation = ModelPreparation.For(this, input);
        using CancellationTokenSource withdraw = CancellationTokenSource.CreateLinkedTokenSource(input.InterruptToken, Program.GlobalProgramCancel, preparation?.Cancel ?? default);
        Task<WorkerSlot> acquiring = null;
        WorkerSlot attaching = null;
        DateTime? refusedSince = null;
        bool automatic = canRedirect && IsAnyBackendType(input) && !input.TryGet(T2IParamTypes.ExactBackendID, out string _);
        Rematch rematch = Rematches.GetValue(input, _ => new Rematch());
        bool LocalAvailable() => LocalBackendCanServe(input);
        bool providerStarted = false;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                withdraw.Token.ThrowIfCancellationRequested();
                if (rematch.TryTake(automatic, LocalAvailable))
                {
                    throw new AbstractBackend.PleaseRedirectException();
                }
                // Only a selected serverless backend may authorize transfers. Get acknowledgement before renting.
                if (!providerStarted && preparation?.Provider is ModelProvider provider)
                {
                    providerStarted = true;
                    await provider.StartAsync(preparation.Id, preparation.Selected(input), withdraw.Token);
                }
                T2IBackendAccess access = await TryClaimAsync(input, preparation, withdraw.Token);
                if (access is not null)
                {
                    if (withdraw.IsCancellationRequested)
                    {
                        access.Dispose();
                        withdraw.Token.ThrowIfCancellationRequested();
                    }
                    return access;
                }
                string refusal = RefusalReason(input, preparation);
                refusedSince = refusal is null ? null : refusedSince ?? DateTime.UtcNow;
                if (refusedSince is DateTime since && (DateTime.UtcNow - since).TotalSeconds > 30)
                {
                    throw new SwarmReadableErrorException($"{CloudProviderName ?? "Cloud"} workers cannot run this request: {refusal}");
                }
                // A returned lease can take several ticks to mirror its backends. It still
                // covers this caller's demand until another request actually claims it.
                if (attaching is not null && (attaching.InUse || attaching.Removing || !Slots.Contains(attaching)))
                {
                    attaching = null;
                }
                if (acquiring is null && attaching is null && refusal is null && TryReserveLease(out IDisposable capacity, automatic ? rematch : null))
                {
                    preparation?.Request();
                    acquiring = AcquireSlotAsync(withdraw.Token, capacity);
                    Starts.Track(acquiring, input.SourceSession?.ID);
                }
                else if (acquiring is not null && acquiring.IsCompleted)
                {
                    try
                    {
                        Starts.Forget(acquiring);
                        attaching = await acquiring;
                    }
                    catch (WorkerLimitReachedException ex)
                    {
                        Logs.Debug($"[{CloudProviderName}] {ex.Message}");
                    }
                    acquiring = null;
                }
                else if (ShuttingDown)
                {
                    throw new SwarmReadableErrorException($"{CloudProviderName ?? "Cloud"} could not get a worker for this request.");
                }
                await Task.Delay(Math.Min(250, request.PollIntervalMs), withdraw.Token);
            }
            throw new SwarmReadableErrorException($"{CloudProviderName ?? "Cloud"} had no worker able to take this request within {request.StartupTimeoutSec}s.");
        }
        catch (OperationCanceledException) when (preparation?.Cancel.IsCancellationRequested == true)
        {
            throw new SwarmReadableErrorException("Model preparation was cancelled or expired.");
        }
        finally
        {
            if (acquiring is not null)
            {
                Starts.Forget(acquiring);
            }
            if (acquiring is not null && !acquiring.IsCompleted)
            {
                withdraw.Cancel();
                _ = acquiring.ContinueWith(t => Logs.Debug($"[{CloudProviderName}] Spare lease ended: {t.Exception?.InnerException?.Message ?? "kept as a worker"}"), TaskScheduler.Default);
            }
            if (providerStarted)
            {
                await preparation.Provider.ReleaseAsync(preparation.Id);
            }
        }
    }

    /// <summary>Why the attached workers refuse a request, when at least one of their backends is running and idle and none will take
    /// it; null when some could, or when every backend is simply busy or starting (worth waiting for).</summary>
    string RefusalReason(T2IParamInput input, ModelPreparation preparation)
    {
        BackendHandler.T2IBackendData[] idle = [.. Slots.SelectMany(s => s.RunningGrandchildren).Where(d => !d.CheckIsInUse)];
        if (idle.Length == 0 || idle.Any(d => CanServe(d, input)) || CanWaitForPreparation(Slots, input, preparation))
        {
            return null;
        }
        HashSet<string> missing = [.. idle.SelectMany(d => input.RequiredFlags.Where(f => !d.Backend.SupportedFeatures.Contains(f) && !T2IEngine.DisregardedFeatureFlags.Contains(f)))];
        string reason = missing.Count > 0
            ? $"their backends do not support {string.Join(", ", missing.Order())}. The worker image may be too old for this model or feature."
            : "their backends do not accept this model or its parameters. Check the model exists on the endpoint, or press Discover models.";
        Logs.Debug($"[{CloudProviderName}] Idle worker backends refuse request: {reason}");
        return reason;
    }

    /// <summary>Only claim free worker slots. Waiting here keeps the request eligible for local reassignment.</summary>
    async Task<T2IBackendAccess> TryClaimAsync(T2IParamInput input, ModelPreparation preparation, CancellationToken cancel)
    {
        WorkerSlot selected = null;
        PreparationFile[] missing = null;
        T2IBackendAccess claim = null;
        await SlotLock.WaitAsync(cancel);
        try
        {
            List<BackendHandler.T2IBackendData> candidates = [.. Slots.SelectMany(s => s.RunningGrandchildren).Where(d => CanServe(d, input))];
            BackendHandler.T2IBackendData pick = candidates.Where(d => !d.CheckIsInUse).OrderBy(d => d.Usages).FirstOrDefault();
            if (pick is not null || preparation is null)
            {
                return pick is null ? null : new T2IBackendAccess(pick);
            }
            foreach (WorkerSlot slot in Slots)
            {
                // Another generation may still be reading files on this worker, even if a second GPU is free.
                if (slot.InUse)
                {
                    continue;
                }
                pick = slot.RunningGrandchildren.FirstOrDefault(d => !d.CheckIsInUse && CanPrepare(slot, d, input, preparation, out missing));
                if (pick is not null && slot.TryReservePreparation(input))
                {
                    selected = slot;
                    claim = new T2IBackendAccess(pick);
                    break;
                }
            }
        }
        finally
        {
            SlotLock.Release();
        }
        if (claim is null)
        {
            return null;
        }
        try
        {
            PreparationFile[] files = preparation.Selected(input);
            async Task<bool> RefreshAndMatch(CancellationToken token)
            {
                SwarmSwarmBackend control = (SwarmSwarmBackend)selected.Child.AbstractBackend;
                await control.ReviseRemoteDataList(true).WaitAsync(token);
                selected.Confirm(preparation, files);
                return selected.RunningGrandchildren.Contains(claim.Data) && CanServe(claim.Data, input);
            }
            await WorkerPreparation.RunAsync(WorkerPreparation.Client, selected, preparation, files, missing, RefreshAndMatch, cancel);
            return claim;
        }
        catch
        {
            claim.Dispose();
            throw;
        }
        finally
        {
            selected.ReleasePreparation();
        }
    }

    /// <summary>Removes a slot: keeps its model list, detaches its child, and ends its lease.</summary>
    public async Task RemoveSlotAsync(WorkerSlot slot, string reason)
    {
        await SlotLock.WaitAsync(CancellationToken.None);
        try
        {
            if (!Slots.Contains(slot))
            {
                return;
            }
            Slots = [.. Slots.Where(s => s != slot)];
        }
        finally
        {
            SlotLock.Release();
        }
        await DetachAndReleaseAsync(slot, reason);
    }

    /// <summary>Detaches and releases a slot already taken out of <see cref="Slots"/>. Its model lists are copied before detaching (they go with the child) but saved after releasing,
    /// since saving triggers a model refresh that would reach this worker, whose token is already revoked once its lease ended, and must never stop the release.</summary>
    async Task DetachAndReleaseAsync(WorkerSlot slot, string reason)
    {
        slot.Removing = true;
        List<KeyValuePair<string, Dictionary<string, JObject>>> models;
        try
        {
            models = ModelListsOf(slot);
        }
        finally
        {
            try
            {
                await CloudChildBackend.DetachAsync(Handler, slot.Child, slot.Provider.ProviderName);
            }
            finally
            {
                try
                {
                    await slot.Provider.ReleaseLeaseAsync(slot.Worker);
                }
                finally
                {
                    slot.Capacity?.Dispose();
                }
            }
        }
        Logs.Info($"[{slot.Provider.ProviderName}] Released worker {slot.Worker.WorkerId} ({reason}); {Slots.Length} worker(s) left.");
        if (models is not null)
        {
            CommitModels(models);
        }
    }

    /// <summary>Finds a slot by the worker ID the provider reported, or by its lease ID (always set, unlike the worker ID).</summary>
    public WorkerSlot FindSlot(string id)
    {
        return Slots.FirstOrDefault(s => s.Worker.WorkerId == id || s.Worker.LeaseId == id);
    }

    /// <summary>Every few seconds: renews leases in use (only Vast.ai needs it) and drops slots whose lease has ended, so the
    /// backend list never keeps a subtree pointed at a worker that is gone.</summary>
    void OnTick()
    {
        if (Environment.TickCount64 < NextTick || Slots.Length == 0)
        {
            return;
        }
        NextTick = Environment.TickCount64 + 5000;
        if (Interlocked.Exchange(ref TickRunning, 1) == 1)
        {
            return;
        }
        Utilities.RunCheckedTask(async () =>
        {
            try
            {
                await MaintainSlotsAsync();
            }
            finally
            {
                Interlocked.Exchange(ref TickRunning, 0);
            }
        }, $"{CloudProviderName} worker maintenance");
    }

    /// <summary>The work behind <see cref="OnTick"/>. One worker's unexpected failure is logged and does not stop the others being checked.</summary>
    async Task MaintainSlotsAsync()
    {
        ICloudProvider provider = Provider;
        if (provider is null)
        {
            return;
        }
        long now = Environment.TickCount64;
        foreach (WorkerSlot slot in Slots)
        {
            if (slot.InUse && now >= slot.NextRenewTick)
            {
                slot.NextRenewTick = now + 15_000;
                await RenewQuietlyAsync(slot);
            }
            if (now < slot.NextLeaseCheckTick)
            {
                continue;
            }
            slot.NextLeaseCheckTick = now + 15_000;
            try
            {
                using CancellationTokenSource cancel = Utilities.TimedCancel(TimeSpan.FromSeconds(30));
                if (!await slot.Provider.IsLeaseActiveAsync(slot.Worker, cancel.Token))
                {
                    await RemoveSlotAsync(slot, "lease ended");
                }
            }
            catch (Exception ex)
            {
                Logs.Warning($"[{slot.Provider.ProviderName}] Checking worker {slot.Worker.WorkerId} failed: {ex.Message}");
            }
        }
    }

    /// <summary>Renews a lease, logging rather than throwing on failure (the lease check will notice a real loss).</summary>
    static async Task RenewQuietlyAsync(WorkerSlot slot)
    {
        try
        {
            using CancellationTokenSource cancel = Utilities.TimedCancel(TimeSpan.FromSeconds(30));
            await slot.Provider.RenewLeaseAsync(slot.Worker, cancel.Token);
        }
        catch (Exception ex)
        {
            Logs.Debug($"[{slot.Provider.ProviderName}] Renewing worker {slot.Worker.WorkerId} failed: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    /// <remarks>Renews the lease of the one worker starting the generation, right away rather than on the next tick. Renewing others here would keep idle workers alive (and billing) on another worker's traffic. Never leases anything.</remarks>
    public async Task OnChildGenerationStartingAsync(SwarmSwarmBackend control)
    {
        WorkerSlot slot = Slots.FirstOrDefault(s => ReferenceEquals(s.Child?.AbstractBackend, control));
        if (slot is null)
        {
            return;
        }
        await RenewQuietlyAsync(slot);
    }

    /// <summary>POSTs to a leased worker's SwarmUI API through its gateway, with the lease token and a SwarmUI session.</summary>
    /// <param name="slot">The leased worker.</param>
    /// <param name="apiPath">SwarmUI API route name, e.g. "ListBackends".</param>
    /// <param name="body">Request body; <c>session_id</c> is added.</param>
    /// <param name="timeoutSeconds">Whole-call timeout.</param>
    /// <param name="retriedSession">Internal: true on the one retry after the worker dropped our SwarmUI session.</param>
    public async Task<JObject> CallWorkerAPI(WorkerSlot slot, string apiPath, JObject body, int timeoutSeconds = 120, bool retriedSession = false)
    {
        CloudWorkerInfo worker = slot.Worker;
        if (worker.SessionId is null && apiPath != "GetNewSession")
        {
            JObject session = await CallWorkerAPI(slot, "GetNewSession", [], timeoutSeconds);
            worker.SessionId = session["session_id"]?.ToString();
        }
        body = (JObject)body.DeepClone();
        if (apiPath != "GetNewSession")
        {
            body["session_id"] = worker.SessionId;
        }
        string url = $"{slot.ConnectUrl}/API/{apiPath}";
        using CancellationTokenSource cancel = Utilities.TimedCancel(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        JObject result = await HttpClient.PostJson(url, body, worker.Token is null ? null : req => req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", worker.Token), cancel.Token);
        if (result.TryGetValue("error_id", out JToken errorId))
        {
            if (errorId.ToString() == "invalid_session_id" && !retriedSession)
            {
                worker.SessionId = null;
                return await CallWorkerAPI(slot, apiPath, body, timeoutSeconds, true);
            }
            if (errorId.ToString() == "worker_starting")
            {
                throw new WorkerNotReadyException();
            }
            if (errorId.ToString() == "worker_unauthorized")
            {
                throw new SwarmReadableErrorException($"{CloudProviderName} worker {worker.WorkerId} refused its lease token; the lease has ended.");
            }
        }
        if (result.TryGetValue("error", out JToken error))
        {
            throw new SwarmReadableErrorException($"{CloudProviderName} worker gave error: {error}");
        }
        return result;
    }

    /// <summary>The worker's gateway is up but its SwarmUI is still starting; worth retrying.</summary>
    public class WorkerNotReadyException : Exception
    {
    }

    /// <summary>The worker's own latest error log lines, so a failed start can say why. Null if they cannot be read.</summary>
    async Task<string> RecentWorkerErrorsAsync(WorkerSlot slot)
    {
        try
        {
            JObject logs = await CallWorkerAPI(slot, "ListRecentLogMessages", new JObject { ["types"] = new JArray("Error"), ["last_sequence_ids"] = new JObject() }, 20);
            string[] lines = [.. (logs["data"]?["Error"] as JArray ?? []).TakeLast(2).Select(m => m["message"]?.ToString()).Where(m => !string.IsNullOrWhiteSpace(m))];
            if (lines.Length == 0)
            {
                return null;
            }
            string joined = string.Join(" | ", lines);
            return joined.Length > 600 ? joined[..600] + "..." : joined;
        }
        catch (Exception ex)
        {
            Logs.Debug($"[{CloudProviderName}] Could not read worker {slot.Worker.WorkerId}'s logs: {ex.Message}");
            return null;
        }
    }

    /// <summary>Waits until the worker's SwarmUI has at least one backend running and none loading. A failure is reported promptly rather than after the full timeout when the worker has no backend at all (a broken image),
    /// when every backend failed to start for over a minute, or when its gateway never answers for 3 minutes: it answers as soon as it runs, even while SwarmUI starts, so minutes of silence mean the address is unreachable.
    /// A freshly assigned worker's proxy often answers nothing for a few seconds. Stops waiting if the backend shut down or the provider was replaced by an API key change (for Vast.ai that also closed its TLS relay); the caller releases the lease.</summary>
    async Task WaitForWorkerBackendsLoadedAsync(WorkerSlot slot, ICloudProvider provider)
    {
        LeaseRequest request = MakeLeaseRequest();
        DateTime start = DateTime.UtcNow;
        bool everSawBackend = false;
        bool everAnswered = false;
        string lastError = null;
        string lastState = null;
        DateTime? allFailedSince = null;
        while ((DateTime.UtcNow - start).TotalSeconds < request.StartupTimeoutSec)
        {
            if (ShuttingDown || !ReferenceEquals(Provider, provider))
            {
                throw new SwarmReadableErrorException("This cloud backend shut down, or its API key changed, while a worker was starting; the worker was released.");
            }
            try
            {
                JObject data = await CallWorkerAPI(slot, "ListBackends", new JObject { ["nonreal"] = true, ["full_data"] = true }, 30);
                everAnswered = true;
                JObject[] backends = [.. data.Properties().Select(p => p.Value).OfType<JObject>()];
                everSawBackend |= backends.Length > 0;
                string state = string.Join(", ", backends.Select(b => $"{b["type"]}={b["status"]}"));
                if (state != lastState)
                {
                    Logs.Debug($"[{CloudProviderName}] Worker {slot.Worker.WorkerId} backends: {(state.Length == 0 ? "none yet" : state)}");
                    lastState = state;
                }
                bool anyRunning = backends.Any(b => b["status"]?.ToString() == "running");
                bool anyLoading = backends.Any(b => b["status"]?.ToString() == "loading");
                if (anyRunning && !anyLoading)
                {
                    UpdateFeaturesFromWorker(data, provider.FeatureRevision);
                    return;
                }
                bool allFailed = backends.Length > 0 && backends.All(b => b["status"]?.ToString() is "errored" or "disabled");
                allFailedSince = allFailed ? allFailedSince ?? DateTime.UtcNow : null;
                if (allFailedSince is DateTime since && (DateTime.UtcNow - since).TotalSeconds > 60)
                {
                    string cause = await RecentWorkerErrorsAsync(slot);
                    throw new SwarmReadableErrorException($"{CloudProviderName} worker {slot.Worker.WorkerId} could not start its generation backend ({state}).{(cause is null ? " Check the worker's logs in the provider console." : $" The worker reported: {cause}")}");
                }
                if (!everSawBackend && (DateTime.UtcNow - start).TotalSeconds > 90)
                {
                    throw new SwarmReadableErrorException($"{CloudProviderName} worker {slot.Worker.WorkerId} is running SwarmUI with no backend configured, so it cannot generate. Check the worker image.");
                }
            }
            catch (SwarmReadableErrorException)
            {
                throw;
            }
            catch (WorkerNotReadyException)
            {
                if (!everAnswered)
                {
                    Logs.Debug($"[{CloudProviderName}] Worker {slot.Worker.WorkerId} is reachable; its SwarmUI is still starting.");
                }
                everAnswered = true;
            }
            catch (Exception ex)
            {
                if (ex.Message != lastError)
                {
                    Logs.Debug($"[{CloudProviderName}] Worker {slot.Worker.WorkerId} not answering yet: {ex.Message}");
                }
                lastError = ex.Message;
                if (!everAnswered && (DateTime.UtcNow - start).TotalSeconds > 180)
                {
                    throw new SwarmReadableErrorException($"{CloudProviderName} worker {slot.Worker.WorkerId} was assigned but never answered at {slot.ConnectUrl} (last error: {lastError}). On RunPod, the endpoint must expose port 7801 as HTTP; Validate checks this.");
                }
            }
            await RenewQuietlyAsync(slot);
            await Task.Delay(request.PollIntervalMs, Program.GlobalProgramCancel);
        }
        throw new SwarmReadableErrorException($"{CloudProviderName} worker {slot.Worker.WorkerId} did not bring up a usable backend within {request.StartupTimeoutSec}s{(lastError is null ? "." : $" (last error: {lastError}).")}");
    }

    /// <summary>Replaces <see cref="RemoteFeatureCombo"/> with what a worker's ListBackends response advertises. Every worker of an endpoint runs the same image, so the newest report wins and a dropped feature stops being advertised
    /// instead of routing requests no worker can serve. The set is kept while no worker runs, so a sleeping endpoint still advertises what its workers last did.</summary>
    void UpdateFeaturesFromWorker(JObject backendData, string revision)
    {
        HashSet<string> features = ["text2image"];
        foreach (JToken backend in backendData.Values())
        {
            if (backend["status"]?.ToString() is "running" && backend["features"] is JArray arr)
            {
                features.UnionWith(arr.Select(f => f.ToString()));
            }
        }
        RemoteFeatureCombo = new(features.ToDictionary(f => f));
        if (revision is null)
        {
            return;
        }
        try
        {
            JObject entry = new() { ["revision"] = revision, ["features"] = new JArray(features.Order()) };
            Owner?.SaveGenericData("cloudbackends", FeatureCacheKey, entry.ToString(Newtonsoft.Json.Formatting.None));
        }
        catch (Exception ex)
        {
            Logs.Debug($"[{CloudProviderName}] Failed to save worker features: {ex.Message}");
        }
    }

    string FeatureCacheKey => $"features_{ModelCacheKey}";

    internal static string[] ReadFeatures(string raw, string revision)
    {
        if (revision is null || string.IsNullOrEmpty(raw))
        {
            return [];
        }
        JObject obj = JObject.Parse(raw);
        if ((string)obj["revision"] != revision || obj["features"] is not JArray features || features.Any(f => f.Type != JTokenType.String))
        {
            return [];
        }
        return [.. features.Values<string>().Distinct()];
    }

    void LoadFeatureCache()
    {
        RemoteFeatureCombo = new();
        try
        {
            string[] features = ReadFeatures(Owner?.GetGenericData("cloudbackends", FeatureCacheKey), Provider.FeatureRevision);
            RemoteFeatureCombo = new(features.ToDictionary(f => f));
        }
        catch (Exception ex)
        {
            Logs.Debug($"[{CloudProviderName}] Ignoring unreadable worker features: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    /// <remarks>Never leases anything: the worker's own backend loads the model as part of the generation it is handed, so waking a billed worker just to "load" would be wasted money.</remarks>
    public override Task<bool> LoadModel(T2IModel model, T2IParamInput input)
    {
        CurrentModelName = model?.Name;
        return Task.FromResult(true);
    }

    /// <summary>A copy of a slot's mirrored model lists, or null if it has none. Kept on this backend after the worker goes, so a sleeping endpoint still offers its models and core can refuse models it does not have.</summary>
    List<KeyValuePair<string, Dictionary<string, JObject>>> ModelListsOf(WorkerSlot slot)
    {
        if (slot.HasTemporaryModels || slot.Child?.AbstractBackend is not SwarmSwarmBackend swarm || swarm.RemoteModels is null || !swarm.RemoteModels.Any(kv => kv.Value.Count > 0))
        {
            return null;
        }
        return [.. swarm.RemoteModels.Select(kv => new KeyValuePair<string, Dictionary<string, JObject>>(kv.Key, kv.Value.ToDictionary(m => m.Key, m => (JObject)m.Value.DeepClone())))];
    }

    /// <summary>Stores a model listing in <see cref="RemoteModels"/> and <see cref="AbstractT2IBackend.Models"/>, and persists it.
    /// Each reported subtype's list is complete, so it replaces the old one and models removed from the endpoint drop out.
    /// The refresh event reaches every backend, including workers that just went away; the list itself is already saved, so a failure there only logs.</summary>
    void CommitModels(IEnumerable<KeyValuePair<string, Dictionary<string, JObject>>> listing)
    {
        RemoteModels ??= new();
        ConcurrentDictionary<string, List<string>> inventory = discovered ?? new();
        foreach (KeyValuePair<string, Dictionary<string, JObject>> kv in listing)
        {
            Dictionary<string, JObject> models = kv.Value.ToDictionary(m => m.Key, m => WithModelDefaults(m.Value, m.Key));
            RemoteModels[kv.Key] = models;
            inventory[kv.Key] = [.. models.Keys];
        }
        PublishInventory(inventory);
        SaveModelCache();
        try
        {
            Program.ModelRefreshEvent?.Invoke();
        }
        catch (Exception ex)
        {
            Logs.Debug($"[{CloudProviderName}] Model refresh after updating the model list failed: {ex.Message}");
        }
    }

    /// <summary>Marks a cloud model as remote and fills every field core's <see cref="T2IModel.FromNetObject"/> reads without a fallback (loaded, standard_width, standard_height), since one missing field breaks the model list for the whole server.</summary>
    internal static JObject WithModelDefaults(JObject meta, string name)
    {
        meta["name"] ??= name;
        meta["title"] ??= name.AfterLast('/');
        meta["description"] ??= "";
        meta["local"] = false;
        meta["preview_image"] ??= "imgs/model_placeholder.jpg";
        meta["is_supported_model_format"] ??= true;
        if (meta["loaded"]?.Type != JTokenType.Boolean)
        {
            meta["loaded"] = false;
        }
        foreach (string dimension in new[] { "standard_width", "standard_height" })
        {
            if (meta[dimension]?.Type != JTokenType.Integer)
            {
                meta[dimension] = 0;
            }
        }
        return meta;
    }

    /// <summary>Per-user storage key for this endpoint's model list.</summary>
    string ModelCacheKey => $"models_{HandlerTypeData?.ID}_{BaseConfig.EndpointId}".ToLowerFast();

    /// <summary>Metadata fields worth keeping across restarts. Everything else (previews especially) is rebuilt or dropped.</summary>
    static readonly string[] CachedFields = ["name", "title", "architecture", "class", "standard_width", "standard_height"];

    /// <summary>Saves the model list for this user and endpoint.</summary>
    void SaveModelCache()
    {
        User owner = Owner;
        if (owner is null || RemoteModels is null)
        {
            return;
        }
        string raw = SerializeModelCache(RemoteModels);
        owner.SaveGenericData("cloudbackends", ModelCacheKey, RequireInventory ? VersionInventory(raw, Provider?.FeatureRevision) : raw);
    }

    internal static string VersionInventory(string raw, string revision)
    {
        JObject entry = new() { ["revision"] = revision, ["inventory"] = JObject.Parse(raw) };
        return entry.ToString(Newtonsoft.Json.Formatting.None);
    }

    internal static string InventoryForRevision(string raw, string revision, bool strict)
    {
        JObject entry = JObject.Parse(raw);
        if (entry["revision"]?.Type != JTokenType.String && entry["revision"]?.Type != JTokenType.Null)
        {
            return strict ? null : raw;
        }
        if (strict && (string.IsNullOrWhiteSpace(revision) || (string)entry["revision"] != revision))
        {
            return null;
        }
        return (entry["inventory"] as JObject)?.ToString(Newtonsoft.Json.Formatting.None);
    }

    /// <summary>A compact form of a model list: names plus a few small fields, never previews.</summary>
    internal static string SerializeModelCache(IEnumerable<KeyValuePair<string, Dictionary<string, JObject>>> models)
    {
        JObject data = [];
        foreach (KeyValuePair<string, Dictionary<string, JObject>> kv in models)
        {
            JObject subtype = [];
            foreach (KeyValuePair<string, JObject> model in kv.Value)
            {
                JObject slim = [];
                foreach (string field in CachedFields.Where(f => model.Value[f] is not null))
                {
                    slim[field] = model.Value[field];
                }
                subtype[model.Key] = slim;
            }
            data[kv.Key] = subtype;
        }
        return data.ToString(Newtonsoft.Json.Formatting.None);
    }

    /// <summary>Rebuilds a model list saved by <see cref="SerializeModelCache"/>, with the placeholder fields the UI expects.</summary>
    internal static ConcurrentDictionary<string, Dictionary<string, JObject>> ParseModelCache(string raw)
    {
        ConcurrentDictionary<string, Dictionary<string, JObject>> loaded = new();
        foreach (JProperty subtype in JObject.Parse(raw).Properties())
        {
            Dictionary<string, JObject> models = [];
            foreach (JProperty model in ((JObject)subtype.Value).Properties())
            {
                models[model.Name] = WithModelDefaults((JObject)model.Value, model.Name);
            }
            loaded[subtype.Name] = models;
        }
        return loaded;
    }

    /// <summary>Loads the saved model list, if any. A damaged entry is ignored and the list stays unknown.</summary>
    void LoadModelCache()
    {
        if (RequireInventory)
        {
            RemoteModels = null;
            PublishInventory(null);
        }
        string raw = Owner?.GetGenericData("cloudbackends", ModelCacheKey);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }
        try
        {
            string listing = InventoryForRevision(raw, Provider.FeatureRevision, RequireInventory);
            if (listing is null)
            {
                return;
            }
            ConcurrentDictionary<string, Dictionary<string, JObject>> loaded = ParseModelCache(listing);
            RemoteModels = loaded;
            PublishInventory(new(loaded.ToDictionary(kv => kv.Key, kv => kv.Value.Keys.ToList())));
            Logs.Debug($"[{GetType().Name}] Loaded {loaded.Values.Sum(v => v.Count)} remembered model(s) for endpoint '{BaseConfig.EndpointId}'.");
        }
        catch (Exception ex)
        {
            Logs.Verbose($"[{GetType().Name}] Ignoring a damaged saved model list: {ex.Message}");
        }
    }

    /// <summary>Forgets the saved model list (the CloudClearModelCache route).</summary>
    public void ClearModelCache()
    {
        Owner?.DeleteGenericData("cloudbackends", ModelCacheKey);
        Owner?.DeleteGenericData("cloudbackends", FeatureCacheKey);
        RemoteFeatureCombo = new();
        RemoteModels = null;
        PublishInventory(null);
        try
        {
            Program.ModelRefreshEvent?.Invoke();
        }
        catch (Exception ex)
        {
            Logs.Debug($"[{CloudProviderName}] Model refresh after clearing the model list failed: {ex.Message}");
        }
    }

    /// <summary>Discovers the endpoint's models (the CloudRefreshModels route) on a leased worker if there is one, or leases one, which bills; the worker then goes idle and is released as usual.
    /// Model types only a local extension adds (audio, LLM, ...) are skipped, since the worker has none of those.</summary>
    public async Task RefreshModelsFromWorkerAsync()
    {
        WorkerSlot slot = await GetDiscoverySlotAsync();
        // Discovery may reuse a live worker after the owner cleared the endpoint cache.
        if (RemoteFeatureCombo.IsEmpty)
        {
            await WaitForWorkerBackendsLoadedAsync(slot, slot.Provider);
        }
        ConcurrentDictionary<string, Dictionary<string, JObject>> listing = new();
        foreach (string subtype in Program.T2IModelSets.Keys)
        {
            JObject response;
            try
            {
                response = await CallWorkerAPI(slot, "ListModels", new JObject
                {
                    ["path"] = "",
                    ["depth"] = 999,
                    ["subtype"] = subtype,
                    ["allowRemote"] = false,
                    ["dataImages"] = false
                });
            }
            catch (SwarmReadableErrorException ex) when (ex.Message.Contains("Invalid sub-type"))
            {
                Logs.Debug($"[{CloudProviderName}] Worker {slot.Worker.WorkerId} has no '{subtype}' model type; skipping it.");
                continue;
            }
            Dictionary<string, JObject> models = [];
            foreach (JToken file in response["files"] as JArray ?? [])
            {
                JObject meta = file is JObject obj ? (JObject)obj.DeepClone() : new JObject { ["name"] = file.ToString() };
                string name = meta["name"]?.ToString();
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }
                models[name] = WithModelDefaults(meta, name);
            }
            listing[subtype] = models;
        }
        if (listing.Values.Sum(m => m.Count) == 0)
        {
            throw new SwarmReadableErrorException($"{CloudProviderName} worker {slot.Worker.WorkerId} has no models. Check that its models are where the worker image looks for them.");
        }
        if (slot.HasTemporaryModels)
        {
            throw new SwarmReadableErrorException("This worker has lease-local models. Discover again after its lease ends.");
        }
        CommitModels(listing);
        Logs.Info($"[{CloudProviderName}] Discovered {listing.Values.Sum(m => m.Count)} model(s) on endpoint '{BaseConfig.EndpointId}'.");
    }

    /// <summary>A worker to read the model list from: a running one if any, else a new lease if <see cref="MaxWorkers"/> allows, else the one already starting (used when it is up). Discoveries run one at a time, so concurrent ones share a worker.</summary>
    async Task<WorkerSlot> GetDiscoverySlotAsync()
    {
        await DiscoveryLock.WaitAsync(Program.GlobalProgramCancel);
        try
        {
            LeaseRequest request = MakeLeaseRequest();
            DateTime deadline = DateTime.UtcNow.AddSeconds(request.StartupTimeoutSec + 60);
            while (DateTime.UtcNow < deadline)
            {
                WorkerSlot existing = Slots.FirstOrDefault();
                if (existing is not null)
                {
                    return existing;
                }
                if (TryReserveLease(out IDisposable capacity))
                {
                    return await AcquireSlotAsync(CancellationToken.None, capacity);
                }
                if (ShuttingDown)
                {
                    throw new SwarmReadableErrorException("This cloud backend is shutting down.");
                }
                await Task.Delay(request.PollIntervalMs, Program.GlobalProgramCancel);
            }
            throw new SwarmReadableErrorException($"{CloudProviderName} had no worker for model discovery within {request.StartupTimeoutSec}s.");
        }
        finally
        {
            DiscoveryLock.Release();
        }
    }

    /// <inheritdoc/>
    public JObject GetStatusNet()
    {
        return new JObject
        {
            ["id"] = BackendData?.ID,
            ["title"] = Title,
            ["provider"] = CloudProviderName ?? "Unknown",
            ["kind"] = "serverless",
            ["status"] = Status.ToString(),
            ["endpoint"] = BaseConfig.EndpointId,
            ["model_count"] = discovered?.Values.Sum(l => l.Count) ?? 0,
            ["workers"] = Slots.Length,
            ["workers_starting"] = PendingAcquires,
            ["inventory_required"] = RequireInventory,
            ["startup_cooldown"] = health.CoolingDown(Environment.TickCount64),
            ["max_workers"] = MaxWorkers
        };
    }

    /// <summary>Per-worker detail for the CloudListWorkers route. Never includes tokens.</summary>
    public JArray DescribeWorkers()
    {
        JArray workers = [];
        foreach (WorkerSlot slot in Slots)
        {
            workers.Add(new JObject
            {
                ["worker_id"] = slot.Worker.WorkerId,
                ["lease_id"] = slot.Worker.LeaseId,
                ["public_url"] = slot.Worker.PublicUrl,
                ["age_seconds"] = (int)(DateTime.UtcNow - slot.StartedUtc).TotalSeconds,
                ["in_use"] = slot.InUse,
                ["models_notice"] = slot.Worker.ModelNotice,
                ["child_backend_id"] = slot.Child?.ID,
                ["backends"] = new JArray(slot.Grandchildren.Select(d => new JObject
                {
                    ["id"] = d.ID,
                    ["status"] = d.Backend.Status.ToString().ToLowerFast(),
                    ["usages"] = d.Usages,
                    ["max_usages"] = d.Backend.MaxUsages
                }))
            });
        }
        return workers;
    }

    /// <summary>Checks the endpoint's provider-side configuration (the CloudValidateBackend route).</summary>
    public async Task<JArray> CheckConfigurationAsync(CancellationToken cancel)
    {
        ICloudProvider provider = Provider ?? throw new SwarmReadableErrorException($"This backend is not running ({Status}).");
        JArray findings = await provider.CheckEndpointAsync(MakeLeaseRequest(), MaxWorkers, cancel);
        if (BaseConfig.IdleSeconds < 30)
        {
            findings.Add(new JObject { ["level"] = "warning", ["message"] = $"Idle Seconds is {BaseConfig.IdleSeconds}; workers will often shut down between generations and cold-start again." });
        }
        return findings;
    }

    /// <inheritdoc/>
    /// <remarks>Only reached when no leased worker's backend could take the request (see <see cref="IsValidForThisBackend"/>). Hands it to a worker backend, leasing a worker first if needed.
    /// The worker backend is claimed properly, so a second request arriving mid-generation sees it busy rather than double-booking it.</remarks>
    public override async Task<Image[]> Generate(T2IParamInput user_input)
    {
        if (user_input.SourceSession is not null)
        {
            CheckPermission(user_input.SourceSession);
        }
        using T2IBackendAccess access = await ClaimGeneratorAsync(user_input);
        NativeDownloads.RestoreRoute(user_input);
        return await access.Backend.Generate(user_input);
    }

    /// <inheritdoc cref="Generate"/>
    public override async Task GenerateLive(T2IParamInput user_input, string batchId, Action<object> takeOutput)
    {
        if (user_input.SourceSession is not null)
        {
            CheckPermission(user_input.SourceSession);
        }
        using T2IBackendAccess access = await ClaimGeneratorAsync(user_input, canRedirect: true);
        NativeDownloads.RestoreRoute(user_input);
        await access.Backend.GenerateLive(user_input, batchId, takeOutput);
    }

    /// <summary>The main model a request names, or null.</summary>
    static string GetModelFromInput(T2IParamInput input)
    {
        if (input is null)
        {
            return null;
        }
        object model = input.Get(T2IParamTypes.Model);
        return model is T2IModel typed ? typed.Name : model as string;
    }
}
