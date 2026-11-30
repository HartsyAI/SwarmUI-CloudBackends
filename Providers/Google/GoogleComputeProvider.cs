using Hartsy.Extensions.CloudBackends.Core;
using Hartsy.Extensions.CloudBackends.Providers.VastAI;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary><see cref="ICloudInstanceProvider"/> for Google Compute Engine GPU VMs. Starting resolves a VM (an explicit one, else the one this card remembers, else one found by name, else a new one in the first zone with free capacity), starts it if it is stopped,
/// waits for it to run with an external IP, checks that the worker port accepts connections, then waits for SwarmUI on it. The worker runs from the boot script in <see cref="GoogleStartupScript"/>.
/// Instance IDs are <c>zone/name</c>. Billing runs while a VM is running; releasing deletes it (its boot disk too, but never the model disk) or stops it, per the settings.
/// Prices are not yet read from the Cloud Billing Catalog, so <see cref="CloudInstanceStatus.CostPerHour"/> is 0 and the Max Spend failsafe stays off until that lands.</summary>
/// <param name="apiKey">The service account JSON key, as the user pasted it.</param>
/// <param name="settings">Machine, zone, disk and port settings from the card.</param>
/// <param name="persistedId">Instance ID (<c>zone/name</c>) remembered from a previous run, used as a reattach hint once verified live.</param>
/// <param name="workerToken">Gateway token for the VM's worker, sent in its worker config.</param>
public class GoogleComputeProvider(string apiKey, GoogleComputeBackend.Settings settings, string persistedId = null, string workerToken = null) : ICloudInstanceProvider
{
    /// <summary>Parsed key file. Throws a readable error when the key is not usable.</summary>
    readonly GoogleCredentials Credentials = GoogleCredentials.Parse(apiKey);

    /// <summary>Compute Engine calls for this project, with access tokens refreshed hourly from the key.</summary>
    readonly GoogleComputeApi Api = GoogleComputeApi.Create(apiKey);

    /// <summary>Short-lived cache of the VM's status.</summary>
    readonly CloudStatusCache StatusCache = new();

    /// <summary>How long a running VM's worker port may refuse to accept connections before the wait gives up.</summary>
    public const int PortReachSeconds = 180;

    /// <summary>Instance this provider is bound to, as <c>zone/name</c>. Starts as the card's explicit instance, then is set once a VM is resolved or created.</summary>
    string InstanceKey = settings.InstanceId;

    /// <summary>Firewall rule that opens the worker port to the card's allowed source ranges.</summary>
    string FirewallRuleName => $"swarmui-cloudbackends-{settings.SwarmUIPort}";

    /// <inheritdoc/>
    public string ActiveInstanceId => InstanceKey ?? "";

    /// <inheritdoc/>
    public string ProviderName => "Google Compute Engine";

    /// <inheritdoc/>
    public async Task ValidateAsync(CancellationToken cancel = default)
    {
        await Api.ListManagedInstancesAsync(cancel);
        if (!string.IsNullOrWhiteSpace(settings.InstanceId))
        {
            (string zone, string name) = SplitKey(settings.InstanceId);
            if (await Api.GetInstanceAsync(zone, name, cancel) is null)
            {
                throw new SwarmReadableErrorException($"Google Compute instance '{settings.InstanceId}' was not found in this project. Check the InstanceId setting, in zone/name form.");
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>Before a VM is resolved, reports the one a Start would resume, or null if there is none. Cached briefly unless <paramref name="forceRefresh"/> is set.</remarks>
    public async Task<CloudInstanceStatus> GetStatusAsync(bool forceRefresh = false, CancellationToken cancel = default)
    {
        string key = string.IsNullOrWhiteSpace(InstanceKey) ? persistedId : InstanceKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }
        return await StatusCache.GetAsync(forceRefresh, async () =>
        {
            (string zone, string name) = SplitKey(key);
            return StatusFromInstance(await Api.GetInstanceAsync(zone, name, cancel), settings.SwarmUIPort);
        }, cancel);
    }

    /// <inheritdoc/>
    public async Task<CloudInstanceInfo> StartInstanceAsync(int maxWaitSeconds, CancellationToken cancel = default)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(maxWaitSeconds);
        await Api.EnsureFirewallAsync(FirewallRuleName, settings.SwarmUIPort, settings.AllowedSourceRanges, cancel);
        (string zone, string name) = await ResolveAsync(cancel);
        JObject inst = await Api.GetInstanceAsync(zone, name, cancel)
            ?? throw new SwarmReadableErrorException($"Google Compute instance '{zone}/{name}' disappeared while starting.");
        if (IsStopped(inst["status"]?.ToString()))
        {
            Logs.Info($"[Google Compute] Starting stopped instance '{zone}/{name}'.");
            await Api.InstanceActionAsync(zone, name, "start", cancel);
        }
        CloudInstanceStatus live = await WaitForRunningAsync(zone, name, maxWaitSeconds, deadline, cancel);
        return await ConnectWorkerAsync(zone, name, live, deadline, cancel);
    }

    /// <inheritdoc/>
    /// <remarks>Waits for the worker on the VM this provider is bound to, without starting anything. A stopped VM is refused, since reconnecting must never start billing.</remarks>
    public async Task<CloudInstanceInfo> ConnectInstanceAsync(int maxWaitSeconds, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(InstanceKey))
        {
            return null;
        }
        (string zone, string name) = SplitKey(InstanceKey);
        JObject inst = await Api.GetInstanceAsync(zone, name, cancel)
            ?? throw new SwarmReadableErrorException($"Google Compute instance '{zone}/{name}' no longer exists.");
        if (IsStopped(inst["status"]?.ToString()))
        {
            throw new SwarmReadableErrorException($"Google Compute instance '{zone}/{name}' is stopped. Press Start Instance to run it again.");
        }
        DateTime deadline = DateTime.UtcNow.AddSeconds(maxWaitSeconds);
        CloudInstanceStatus live = await WaitForRunningAsync(zone, name, maxWaitSeconds, deadline, cancel);
        return await ConnectWorkerAsync(zone, name, live, deadline, cancel);
    }

    /// <inheritdoc/>
    /// <remarks>Binds to a VM an earlier run kept under Keep Running On Shutdown, whatever its state, and returns its status. Null when the VM is gone.</remarks>
    public async Task<CloudInstanceStatus> AdoptInstanceAsync(string instanceId, CancellationToken cancel = default)
    {
        if (!TrySplitKey(instanceId?.Trim(), out (string Zone, string Name) parts))
        {
            return null;
        }
        JObject inst = await Api.GetInstanceAsync(parts.Zone, parts.Name, cancel);
        if (!CanReuse(inst))
        {
            return null;
        }
        InstanceKey = $"{parts.Zone}/{parts.Name}";
        Logs.Info($"[Google Compute] Reattached instance '{InstanceKey}' ({inst["status"]}), kept from an earlier SwarmUI run.");
        return StatusFromInstance(inst, settings.SwarmUIPort);
    }

    /// <inheritdoc/>
    public async Task ReleaseInstanceAsync(CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(InstanceKey))
        {
            return;
        }
        (string zone, string name) = SplitKey(InstanceKey);
        if (settings.DeleteOnStop && string.IsNullOrWhiteSpace(settings.InstanceId))
        {
            Logs.Info($"[Google Compute] Deleting instance '{zone}/{name}' (its model disk is kept)...");
            await Api.DeleteInstanceAsync(zone, name, cancel);
            InstanceKey = "";
        }
        else
        {
            Logs.Info($"[Google Compute] Stopping instance '{zone}/{name}'...");
            await Api.InstanceActionAsync(zone, name, "stop", cancel);
        }
    }

    /// <inheritdoc/>
    public async Task<List<JObject>> ListManagedRunningAsync(ICollection<string> knownIds, CancellationToken cancel = default)
    {
        List<JObject> result = [];
        foreach (JObject inst in await Api.ListManagedInstancesAsync(cancel))
        {
            string key = $"{LastSegment(inst["zone"]?.ToString())}/{inst["name"]}";
            if (inst["status"]?.ToString() == "RUNNING")
            {
                result.Add(new JObject { ["id"] = key, ["name"] = inst["name"]?.ToString(), ["status"] = "running", ["cost_per_hr"] = 0 });
            }
        }
        return result;
    }

    /// <inheritdoc/>
    public async Task StopByIdAsync(string instanceId, CancellationToken cancel = default)
    {
        (string zone, string name) = SplitKey(instanceId);
        Logs.Info($"[Google Compute] Stopping instance '{zone}/{name}'...");
        await Api.InstanceActionAsync(zone, name, "stop", cancel);
    }

    /// <summary>Waits until the VM has an external IP and reports RUNNING. Throws with the VM's serial output when it does not get there in time.</summary>
    async Task<CloudInstanceStatus> WaitForRunningAsync(string zone, string name, int maxWaitSeconds, DateTime deadline, CancellationToken cancel)
    {
        CloudInstanceStatus live = null;
        string lastState = null;
        while (DateTime.UtcNow < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                live = StatusFromInstance(await Api.GetInstanceAsync(zone, name, cancel), settings.SwarmUIPort);
                string stateText = live?.Status ?? "unknown";
                if (stateText != lastState)
                {
                    Logs.Info($"[Google Compute] Instance '{zone}/{name}' is {stateText}.");
                    lastState = stateText;
                }
                if (live?.Status == "terminated")
                {
                    throw new SwarmReadableErrorException($"Google Compute instance '{zone}/{name}' stopped while starting. A Spot VM is reclaimed by Google when capacity is needed; press Start Instance to run it again, or turn Spot off.");
                }
                if (live?.PublicUrl is not null && live.Status == "running")
                {
                    break;
                }
            }
            catch (SwarmReadableErrorException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logs.Verbose($"[Google Compute] Instance poll error: {ex.Message}");
            }
            await Task.Delay(ICloudInstanceProvider.PollIntervalMs, cancel);
        }
        if (live?.PublicUrl is null || live.Status != "running")
        {
            string serial = await Api.SerialTailAsync(zone, name, cancel);
            throw new SwarmReadableErrorException($"Google Compute instance '{zone}/{name}' did not start within {maxWaitSeconds}s (last: {lastState ?? "unknown"})."
                + (serial is null ? "" : $" Last serial output:\n{serial}"));
        }
        return live;
    }

    /// <summary>Waits for the worker port and then for SwarmUI on a running VM, and returns where it answers.</summary>
    async Task<CloudInstanceInfo> ConnectWorkerAsync(string zone, string name, CloudInstanceStatus live, DateTime deadline, CancellationToken cancel)
    {
        string url = live.PublicUrl;
        DateTime portUntil = Min(deadline, DateTime.UtcNow.AddSeconds(PortReachSeconds));
        if (!await VastAIInstanceProvider.WaitForPortAsync(url, portUntil, cancel, "Google Compute"))
        {
            throw new SwarmReadableErrorException($"Google Compute instance '{zone}/{name}' is running at {url}, but nothing accepted a connection on port {settings.SwarmUIPort}. Check that the firewall rule '{FirewallRuleName}' allows your IP ({settings.AllowedSourceRanges}). The VM keeps billing until it is stopped; Stop Instance or the Max Runtime failsafe ends that.");
        }
        await Api.WaitForWorkerAsync(url, deadline, $"Check that the worker container is running on '{zone}/{name}' (its serial output shows the boot script's progress), and that port {settings.SwarmUIPort} is open.", workerToken, cancel);
        Logs.Info($"[Google Compute] SwarmUI is up on instance '{zone}/{name}' at {url}");
        return new CloudInstanceInfo
        {
            PublicUrl = url,
            InstanceId = $"{zone}/{name}",
            Description = live.GpuCount > 0 && !string.IsNullOrWhiteSpace(live.GpuName) ? $"{live.GpuCount}x {live.GpuName}" : "Google Compute instance"
        };
    }

    /// <summary>Finds or creates the VM this start should use, and remembers its ID.</summary>
    async Task<(string Zone, string Name)> ResolveAsync(CancellationToken cancel)
    {
        if (!string.IsNullOrWhiteSpace(settings.InstanceId))
        {
            (string zone, string name) = SplitKey(settings.InstanceId);
            if (await Api.GetInstanceAsync(zone, name, cancel) is null)
            {
                throw new SwarmReadableErrorException($"Google Compute instance '{zone}/{name}' was not found. Check the InstanceId setting.");
            }
            InstanceKey = $"{zone}/{name}";
            return (zone, name);
        }
        if (!string.IsNullOrWhiteSpace(persistedId) && TrySplitKey(persistedId, out (string Zone, string Name) remembered))
        {
            JObject inst = await Api.GetInstanceAsync(remembered.Zone, remembered.Name, cancel);
            if (CanReuse(inst))
            {
                InstanceKey = persistedId;
                return remembered;
            }
        }
        string wanted = GoogleStartupScript.SafeName(settings.InstanceName);
        foreach (JObject inst in await Api.ListManagedInstancesAsync(cancel))
        {
            if (inst["name"]?.ToString() == wanted && CanReuse(inst))
            {
                string zone = LastSegment(inst["zone"]?.ToString());
                InstanceKey = $"{zone}/{wanted}";
                return (zone, wanted);
            }
        }
        return await CreateAsync(wanted, cancel);
    }

    /// <summary>Creates a VM. Without a model disk, zones are tried in order until one has free capacity. With a model disk, the VM goes in the disk's zone, which is fixed once the disk exists, so there is no fallback.</summary>
    async Task<(string Zone, string Name)> CreateAsync(string name, CancellationToken cancel)
    {
        GoogleComputeApi.MachineSpec? machine = GoogleComputeApi.FindMachine(settings.MachineType);
        if (machine is null)
        {
            throw new SwarmReadableErrorException($"Machine type '{settings.MachineType}' is not one of the GPU machines the card offers ({string.Join(", ", GoogleComputeApi.GpuMachines.Select(m => m.MachineType))}).");
        }
        string diskName = settings.ModelDiskName?.Trim() ?? "";
        bool useDisk = diskName.Length > 0;
        List<string> zones;
        if (useDisk)
        {
            string diskZone = await Api.FindDiskZoneAsync(diskName, cancel);
            if (diskZone is not null)
            {
                string conflict = DiskZoneConflict(diskName, diskZone, settings.Zone, settings.Region);
                if (conflict is not null)
                {
                    throw new SwarmReadableErrorException(conflict);
                }
                zones = [diskZone];
            }
            else
            {
                zones = (await CandidateZonesAsync(machine.Value, cancel)).Take(1).ToList();
            }
        }
        else
        {
            zones = await CandidateZonesAsync(machine.Value, cancel);
        }
        if (zones.Count == 0)
        {
            throw new SwarmReadableErrorException($"No zone in {settings.Region} offers {machine.Value.GpuType}. Pick another region, or another machine type.");
        }
        if (useDisk)
        {
            await Api.EnsureDiskAsync(zones[0], diskName, settings.ModelDiskGb, cancel);
        }
        string workerConfig = new CloudWorkerConfig(workerToken, settings.SwarmUIPort, null).Encode();
        foreach (string zone in zones)
        {
            Logs.Info($"[Google Compute] Creating '{name}' ({settings.MachineType}) in {zone}...");
            try
            {
                await Api.InsertInstanceAsync(zone, BuildInstanceBody(settings, zone, name, workerConfig, Credentials.ClientEmail), cancel);
                InstanceKey = $"{zone}/{name}";
                return (zone, name);
            }
            catch (ZoneExhaustedException)
            {
                Logs.Warning($"[Google Compute] {zone} has no free {machine.Value.GpuType} right now; trying the next zone.");
            }
        }
        if (useDisk)
        {
            throw new SwarmReadableErrorException($"The model disk '{diskName}' keeps new VMs in {zones[0]}, which has no free {machine.Value.GpuType} right now. Try again later, or use a different model disk (or none). The card never deletes this disk.");
        }
        throw new SwarmReadableErrorException($"No zone had free {machine.Value.GpuType} capacity: {string.Join(", ", zones)}. Try again later, pick another region, or another machine type.");
    }

    /// <summary>Why an existing model disk cannot be used with the card's Zone and Region, or null when it can. A disk attaches only to a VM in its own zone, so a Zone or Region that disagrees with the disk is refused rather than silently overridden.</summary>
    /// <param name="diskName">Model disk name, for the message.</param>
    /// <param name="diskZone">Zone the disk is in.</param>
    /// <param name="zone">The card's Zone, or blank for any.</param>
    /// <param name="region">The card's Region.</param>
    internal static string DiskZoneConflict(string diskName, string diskZone, string zone, string region)
    {
        if (!string.IsNullOrWhiteSpace(zone) && zone != diskZone)
        {
            return $"The model disk '{diskName}' is in {diskZone}, and a disk can only attach to a VM in its own zone. Set Zone to {diskZone}, or leave it blank.";
        }
        if (!string.IsNullOrWhiteSpace(region) && !diskZone.StartsWith(region + "-", StringComparison.Ordinal))
        {
            return $"The model disk '{diskName}' is in {diskZone}, which is not in Region '{region}'. Set Region to match the disk, or use a new disk name.";
        }
        return null;
    }

    /// <summary>The zones a VM may be created in: the card's zone, or every zone in the region that offers the machine's GPU.</summary>
    async Task<List<string>> CandidateZonesAsync(GoogleComputeApi.MachineSpec machine, CancellationToken cancel)
    {
        if (!string.IsNullOrWhiteSpace(settings.Zone))
        {
            return new List<string> { settings.Zone };
        }
        return await Api.ZonesWithGpuAsync(settings.Region, machine.GpuType, cancel);
    }

    /// <summary>The instance resource body for a new GPU VM: the machine and its GPU, a boot disk from the Deep Learning VM image, an external IP, the boot script and its metadata, and the labels that let orphans be found.
    /// The model disk, when set, attaches as a second disk that is never deleted with the VM. Spot VMs are stopped (not deleted) when Google reclaims them, so they can be started again.</summary>
    /// <param name="s">The card's settings for this VM.</param>
    /// <param name="zone">Zone to create the VM in.</param>
    /// <param name="name">Instance name, already safe for Compute Engine.</param>
    /// <param name="workerConfig">Encoded worker config for the boot script.</param>
    /// <param name="serviceAccountEmail">Email of the key's service account, given to the VM when models come from a bucket.</param>
    internal static JObject BuildInstanceBody(GoogleComputeBackend.Settings s, string zone, string name, string workerConfig, string serviceAccountEmail)
    {
        JObject scheduling = s.Spot
            ? new JObject { ["provisioningModel"] = "SPOT", ["instanceTerminationAction"] = "STOP", ["onHostMaintenance"] = "TERMINATE", ["automaticRestart"] = false }
            : new JObject { ["onHostMaintenance"] = "TERMINATE", ["automaticRestart"] = true };
        JArray metadata = new(
            new JObject { ["key"] = GoogleStartupScript.ScriptKey, ["value"] = GoogleStartupScript.Script },
            new JObject { ["key"] = GoogleStartupScript.ImageKey, ["value"] = s.Image },
            new JObject { ["key"] = GoogleStartupScript.PortKey, ["value"] = s.SwarmUIPort.ToString() },
            new JObject { ["key"] = GoogleStartupScript.ConfigKey, ["value"] = workerConfig });
        JArray disks = new(new JObject
        {
            ["boot"] = true,
            ["autoDelete"] = true,
            ["initializeParams"] = new JObject
            {
                ["sourceImage"] = s.BootImage,
                ["diskSizeGb"] = s.BootDiskGb.ToString(),
                ["diskType"] = $"zones/{zone}/diskTypes/pd-balanced"
            }
        });
        if (!string.IsNullOrWhiteSpace(s.ModelBucket))
        {
            metadata.Add(new JObject { ["key"] = GoogleStartupScript.BucketKey, ["value"] = s.ModelBucket });
        }
        if (!string.IsNullOrWhiteSpace(s.ModelDiskName))
        {
            disks.Add(new JObject
            {
                ["source"] = $"zones/{zone}/disks/{s.ModelDiskName.Trim()}",
                ["deviceName"] = GoogleStartupScript.ModelDeviceName,
                ["boot"] = false,
                ["autoDelete"] = false,
                ["mode"] = "READ_WRITE"
            });
            metadata.Add(new JObject { ["key"] = GoogleStartupScript.ModelDiskKey, ["value"] = GoogleStartupScript.ModelDeviceName });
        }
        JObject body = new()
        {
            ["name"] = name,
            ["machineType"] = $"zones/{zone}/machineTypes/{s.MachineType}",
            ["scheduling"] = scheduling,
            ["disks"] = disks,
            ["networkInterfaces"] = new JArray(new JObject
            {
                ["accessConfigs"] = new JArray(new JObject { ["name"] = "External NAT", ["type"] = "ONE_TO_ONE_NAT" })
            }),
            ["tags"] = new JObject { ["items"] = new JArray(GoogleComputeApi.NetworkTag) },
            ["labels"] = new JObject { [GoogleComputeApi.ManagedLabelKey] = GoogleComputeApi.ManagedLabelValue },
            ["metadata"] = new JObject { ["items"] = metadata }
        };
        if (!string.IsNullOrWhiteSpace(s.ModelBucket))
        {
            body["serviceAccounts"] = new JArray(new JObject
            {
                ["email"] = serviceAccountEmail,
                ["scopes"] = new JArray("https://www.googleapis.com/auth/cloud-platform")
            });
        }
        return body;
    }

    /// <summary>Projects one instance resource into the provider-neutral status. A stopped VM has no URL. The GPU comes from the machine type, and <see cref="CloudInstanceStatus.CostPerHour"/> stays 0 until prices are read.</summary>
    /// <param name="inst">Instance resource from Compute Engine, or null when it does not exist.</param>
    /// <param name="swarmUIPort">Worker port, used to build the URL.</param>
    internal static CloudInstanceStatus StatusFromInstance(JObject inst, int swarmUIPort)
    {
        if (inst is null)
        {
            return null;
        }
        string zone = LastSegment(inst["zone"]?.ToString());
        string name = inst["name"]?.ToString();
        string state = inst["status"]?.ToString()?.ToLowerInvariant() ?? "unknown";
        string machineType = LastSegment(inst["machineType"]?.ToString());
        GoogleComputeApi.MachineSpec? machine = GoogleComputeApi.FindMachine(machineType);
        string ip = (inst["networkInterfaces"] as JArray)?.FirstOrDefault()?["accessConfigs"]?.FirstOrDefault()?["natIP"]?.ToString();
        int uptime = 0;
        if (state == "running" && DateTimeOffset.TryParse(inst["lastStartTimestamp"]?.ToString(), out DateTimeOffset started))
        {
            uptime = (int)Math.Max(0, (DateTimeOffset.UtcNow - started).TotalSeconds);
        }
        return new CloudInstanceStatus
        {
            InstanceId = $"{zone}/{name}",
            Status = state,
            GpuName = machine is null ? machineType : DisplayGpu(machine.Value.GpuType),
            GpuCount = machine?.GpuCount ?? 0,
            CostPerHour = 0,
            UptimeSeconds = uptime,
            PublicUrl = (state == "running" && !string.IsNullOrWhiteSpace(ip)) ? $"http://{ip}:{swarmUIPort}" : null
        };
    }

    /// <summary>True for a VM that is stopped (Compute Engine reports a stopped VM as TERMINATED, and a suspended one as SUSPENDED).</summary>
    /// <param name="state">Instance status as Compute Engine reports it, such as <c>TERMINATED</c>.</param>
    internal static bool IsStopped(string state)
    {
        return state is "TERMINATED" or "STOPPED" or "SUSPENDED";
    }

    /// <summary>True when an existing VM should be reused rather than replaced. Any state counts: a stopped VM is started, not recreated, because a second VM with the same name cannot be created.</summary>
    /// <param name="inst">Instance resource, or null when it does not exist.</param>
    internal static bool CanReuse(JObject inst)
    {
        return inst is not null;
    }

    /// <summary>A readable name for a Compute accelerator type, such as <c>L4</c> for <c>nvidia-l4</c>.</summary>
    /// <param name="gpuType">Accelerator name.</param>
    internal static string DisplayGpu(string gpuType)
    {
        return (gpuType ?? "").Replace("nvidia-", "").Replace("-", " ").ToUpperInvariant();
    }

    /// <summary>The last segment of a resource URL or path, such as the zone name from <c>.../zones/us-central1-a</c>.</summary>
    /// <param name="url">URL or path, or null.</param>
    internal static string LastSegment(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return "";
        }
        return url[(url.LastIndexOf('/') + 1)..];
    }

    /// <summary>Splits an instance ID of the form <c>zone/name</c>. Throws a readable error for anything else.</summary>
    /// <param name="key">Instance ID.</param>
    internal static (string Zone, string Name) SplitKey(string key)
    {
        if (!TrySplitKey(key, out (string Zone, string Name) parts))
        {
            throw new SwarmReadableErrorException($"Google Compute instance id '{key}' must look like zone/name, such as us-central1-a/swarmui-worker.");
        }
        return parts;
    }

    /// <summary>Splits an instance ID of the form <c>zone/name</c>, returning false when it has another shape.</summary>
    /// <param name="key">Instance ID.</param>
    /// <param name="parts">Zone and name, when the ID has the right shape.</param>
    internal static bool TrySplitKey(string key, out (string Zone, string Name) parts)
    {
        int slash = (key ?? "").IndexOf('/');
        if (slash <= 0 || slash == key.Length - 1)
        {
            parts = default;
            return false;
        }
        parts = (key[..slash], key[(slash + 1)..]);
        return true;
    }

    /// <summary>The earlier of two times.</summary>
    static DateTime Min(DateTime a, DateTime b)
    {
        return a < b ? a : b;
    }
}
