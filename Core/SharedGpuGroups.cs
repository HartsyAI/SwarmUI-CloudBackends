using SwarmUI.Backends;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Operator-declared groups of local generation backends on one physical device.</summary>
internal sealed class SharedGpuGroups
{
    readonly Dictionary<int, int[]> groups = new();

    internal SharedGpuGroups(string config)
    {
        foreach (string part in config.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int[] ids = part.Split(',').Select(int.Parse).ToArray();
            foreach (int id in ids)
            {
                if (id < 0 || !groups.TryAdd(id, ids))
                {
                    throw new FormatException("Each local backend ID must be nonnegative and occur in only one GPU group.");
                }
            }
        }
    }

    internal bool Blocked(int id, Func<int, bool> busy)
    {
        return groups.TryGetValue(id, out int[] peers) && peers.Any(peer => peer != id && busy(peer));
    }

    static bool InUse(int id) => Program.Backends.AllBackends.TryGetValue(id, out BackendHandler.BackendData data) && data.CheckIsInUseAtAll;

    [ThreadStatic]
    static int? checking;

    [ThreadStatic]
    static bool heldByPeer;

    bool Accept(T2IParamInput input, BackendHandler.T2IBackendData data)
    {
        if (!Blocked(data.ID, InUse))
        {
            return true;
        }
        if (checking == data.ID)
        {
            heldByPeer = true;
        }
        return false;
    }

    // If the only compatible backend is a sibling on a busy GPU, core must wait.
    // Returning an empty match set instead makes core report an unsupported workflow.
    bool CanSchedule(BackendHandler.T2IBackendRequest request)
    {
        if (request.Filter is null || !groups.Keys.Any(InUse))
        {
            return true;
        }
        bool blocked = false;
        foreach (BackendHandler.T2IBackendData data in request.Handler.EnumerateT2IBackends)
        {
            AbstractT2IBackend backend = data.Backend;
            if (!backend.IsEnabled || backend.ShutDownReserve || backend.Reservations != 0 || backend.MaxUsages <= 0 || backend.Status != BackendStatus.RUNNING)
            {
                continue;
            }
            // The validator runs after Swarm checks model and feature compatibility. Only
            // count a refusal from this group, not a nested probe from a cloud backend.
            checking = data.ID;
            heldByPeer = false;
            try
            {
                if (request.Filter(data))
                {
                    return true;
                }
                blocked |= heldByPeer;
            }
            finally
            {
                checking = null;
            }
        }
        return !blocked;
    }

    internal static void Register()
    {
        string config = Environment.GetEnvironmentVariable("SWARM_CLOUD_GPU_GROUPS");
        if (string.IsNullOrWhiteSpace(config))
        {
            return;
        }
        try
        {
            SharedGpuGroups shared = new(config);
            T2IEngine.AltBackendValidators.Add(shared.Accept);
            BackendHandler.CanTryFindNow.Add(shared.CanSchedule);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            Logs.Error($"[CloudBackends] Invalid SWARM_CLOUD_GPU_GROUPS. Shared GPU scheduling is disabled: {ex.Message}");
        }
    }
}
