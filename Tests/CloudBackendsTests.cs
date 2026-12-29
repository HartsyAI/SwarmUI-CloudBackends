using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Hartsy.Extensions.CloudBackends.Core;
using Hartsy.Extensions.CloudBackends.Providers.RunPod;
using Hartsy.Extensions.CloudBackends.Providers.VastAI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Tests;

/// <summary>The startup config sent to worker images, which SwarmUI-Worker-Base parses.</summary>
[TestFixture]
public class WorkerConfigTests
{
    /// <summary>Decodes what <see cref="CloudWorkerConfig.Encode"/> sends.</summary>
    static JObject Decode(string sent)
    {
        string base64 = sent.Replace('-', '+').Replace('_', '/');
        return JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='))));
    }

    [Test]
    public void SendsExactlyWhatTheWorkerImageParses()
    {
        // SwarmUI-Worker-Base's test_startup_config_reads_what_the_extension_sends pins the same value.
        string sent = new CloudWorkerConfig("abcdefghijklmnopqrstuvwxyz012345", 7802, "/workspace").Encode();
        Assert.That(sent, Is.EqualTo("eyJ3b3JrZXJfdG9rZW4iOiJhYmNkZWZnaGlqa2xtbm9wcXJzdHV2d3h5ejAxMjM0NSIsInB1YmxpY19wb3J0Ijo3ODAyLCJ2b2x1bWVfcGF0aCI6Ii93b3Jrc3BhY2UifQ"));
    }

    [Test]
    public void LeavesOutBlankFields()
    {
        Assert.That(Decode(new CloudWorkerConfig("", 7801, " ").Encode()).ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo("{\"public_port\":7801}"));
        Assert.That(Decode(new CloudWorkerConfig(null, 7801, null).Encode()).Count, Is.EqualTo(1));
    }

    [Test]
    public void SentValueIsSafeInDockerArgumentsAndMaskedInErrors()
    {
        for (int length = 32; length < 36; length++)
        {
            string sent = new CloudWorkerConfig(new string('a', length), 7801, "/volume with spaces/\"quoted\"").Encode();
            Assert.That(sent, Does.Match("^[A-Za-z0-9_-]+$"));
            Assert.That(CloudApiClient.MaskSecrets($"env SWARMUI_WORKER_CONFIG={sent} is invalid"), Is.EqualTo("env SWARMUI_WORKER_CONFIG=*** is invalid"));
        }
    }
}

/// <summary>When the serverless backend takes a request and leases another worker, and when it lets the request wait.</summary>
[TestFixture]
public class RoutingTests
{
    [Test]
    public void VerifiedInventoryNeedsTheRequestedCheckpoint()
    {
        ConcurrentDictionary<string, List<string>> models = new();
        Assert.That(CloudBackendBase.HasCheckpoint(null, "base"), Is.False);
        models["LoRA"] = ["base.safetensors"];
        Assert.That(CloudBackendBase.HasCheckpoint(models, "base"), Is.False);
        models["Stable-Diffusion"] = ["family/base.safetensors"];
        Assert.That(CloudBackendBase.HasCheckpoint(models, "base"), Is.False);
        Assert.That(CloudBackendBase.HasCheckpoint(models, "family/base"), Is.True);
        Assert.That(CloudBackendBase.HasCheckpoint(models, "family/base.safetensors"), Is.True);
        Assert.That(CloudBackendBase.HasCheckpoint(models, null), Is.False);
    }

    [Test]
    public void FailedAcquisitionsPauseThenRecover()
    {
        CloudBackendBase.AcquisitionHealth health = new();
        health.RecordFailure(1);
        health.RecordFailure(2);
        Assert.That(health.CoolingDown(3), Is.False);
        health.RecordFailure(3);
        Assert.That(health.CoolingDown(60_002), Is.True);
        Assert.That(health.CoolingDown(60_003), Is.False);
        health.RecordFailure(60_004);
        Assert.That(health.CoolingDown(60_005), Is.True);
        health.Reset();
        health.RecordFailure(60_006);
        Assert.That(health.CoolingDown(60_007), Is.False);
    }

    [Test]
    public void AutomaticMatchingRespectsBudgetsWithoutSpendingStarts()
    {
        long now = 0;
        FleetCapacity fleet = new(1, 1, 2, () => now);
        Assert.That(new FleetCapacity(0).CanServeAutomatically(0, 0), Is.False);
        Assert.That(new FleetCapacity(1, 0).CanServeAutomatically(0, 0), Is.False);
        for (int i = 0; i < 10; i++)
        {
            Assert.That(fleet.CanServeAutomatically(0, 0), Is.True);
        }
        using (IDisposable lease = fleet.TryAcquire())
        {
            Assert.That(fleet.CanServeAutomatically(0, 1), Is.True);
            Assert.That(fleet.CanServeAutomatically(1, 0), Is.True);
        }
        Assert.That(fleet.CanServeAutomatically(0, 0), Is.False);
        now = 3_600_000;
        Assert.That(fleet.CanServeAutomatically(0, 0), Is.True);
        fleet.TryAcquire().Dispose();
        now += 3_600_000;
        Assert.That(fleet.CanServeAutomatically(0, 0), Is.False);
        now = 86_400_000;
        Assert.That(fleet.CanServeAutomatically(0, 0), Is.True);
    }

    [Test]
    public void RollingStartLimitsIncludeWithdrawalsButNotCapacityMisses()
    {
        long now = 0;
        FleetCapacity fleet = new(1, 2, 3, () => now);
        using (IDisposable first = fleet.TryAcquire())
        {
            Assert.That(first, Is.Not.Null);
            Assert.That(fleet.TryAcquire(out bool limited), Is.Null);
            Assert.That(limited, Is.False);
        }
        now = 10;
        fleet.TryAcquire().Dispose();
        Assert.That(fleet.TryAcquire(out bool hourly), Is.Null);
        Assert.That(hourly, Is.True);
        now = 3_600_000;
        fleet.TryAcquire().Dispose();
        now = 86_399_999;
        Assert.That(fleet.TryAcquire(out bool daily), Is.Null);
        Assert.That(daily, Is.True);
        now++;
        fleet.TryAcquire().Dispose();
        Assert.That(fleet.Reserved, Is.Zero);
    }

    [Test]
    public void BurstAcrossOwnersCannotExceedSharedCapacity()
    {
        FleetCapacity fleet = new(4);
        ConcurrentBag<IDisposable> held = new();
        Parallel.For(0, 100, _ =>
        {
            if (fleet.TryAcquire() is IDisposable reservation)
            {
                held.Add(reservation);
            }
        });
        Assert.That(held.Count, Is.EqualTo(4));
        Assert.That(fleet.Reserved, Is.EqualTo(4));
        Assert.That(fleet.TryAcquire(), Is.Null);
        Parallel.ForEach(held, slot =>
        {
            slot.Dispose();
            slot.Dispose();
        });
        Assert.That(fleet.Reserved, Is.Zero);
        using IDisposable next = fleet.TryAcquire();
        Assert.That(next, Is.Not.Null);
    }

    [TestCase(null, int.MaxValue)]
    [TestCase("0", 0)]
    [TestCase("3", 3)]
    [TestCase("-1", 0)]
    [TestCase("invalid", 0)]
    public void ExplicitFleetLimitFailsClosed(string raw, int limit)
    {
        Assert.That(FleetCapacity.ParseLimit(raw), Is.EqualTo(limit));
    }

    [Test]
    public void BusyPeerReservesOnlyItsOwnDevice()
    {
        SharedGpuGroups groups = new("0,12;3,4");
        bool Busy(int id) => id == 12;
        Assert.That(groups.Blocked(0, Busy), Is.True);
        Assert.That(groups.Blocked(12, Busy), Is.False);
        Assert.That(groups.Blocked(3, Busy), Is.False);
        Assert.That(groups.Blocked(-2, Busy), Is.False);
        Assert.That(groups.Blocked(0, _ => false), Is.False);
    }

    [TestCase("0,12;12,4")]
    [TestCase("0,-1")]
    [TestCase("0,invalid")]
    public void RejectsAmbiguousGpuAssignments(string config)
    {
        Assert.Throws<FormatException>(() => new SharedGpuGroups(config));
    }

    [Test]
    public void BudgetRaceAndLocalAvailabilityShareOneRematch()
    {
        CloudBackendBase.Rematch race = new();
        Assert.That(race.TryTake(), Is.True);
        Assert.That(race.TryTake(true, () => true), Is.False);
        Assert.That(race.TryTake(), Is.False);
        CloudBackendBase.Rematch local = new();
        Assert.That(local.TryTake(true, () => true), Is.True);
        Assert.That(local.TryTake(), Is.False);
    }

    [Test]
    public void RematchesOnlyWhenLocalCapacityReturnsAndOnlyOnce()
    {
        CloudBackendBase.Rematch rematch = new();
        Assert.That(rematch.TryTake(false, () => throw new InvalidOperationException()), Is.False);
        Assert.That(rematch.TryTake(true, () => false), Is.False);
        Assert.That(rematch.TryTake(true, () => true), Is.True);
        Assert.That(rematch.TryTake(true, () => throw new InvalidOperationException()), Is.False);
    }

    [Test]
    public void ConcurrentRematchesHaveOneWinner()
    {
        CloudBackendBase.Rematch rematch = new();
        int claims = 0;
        Parallel.For(0, 64, _ =>
        {
            if (rematch.TryTake(true, () => true))
            {
                Interlocked.Increment(ref claims);
            }
        });
        Assert.That(claims, Is.EqualTo(1));
    }

    [Test]
    public void TakesRequestsBeforeAnyWorkerIsUp()
    {
        // No worker running: the request must queue on the cloud backend rather than fail for lack of a candidate.
        Assert.That(CloudBackendBase.ShouldTakeRequest(slots: 0, pendingAcquires: 0, maxWorkers: 1, anyWorkerRunning: false), Is.True);
        Assert.That(CloudBackendBase.ShouldTakeRequest(slots: 0, pendingAcquires: 1, maxWorkers: 1, anyWorkerRunning: false), Is.True);
    }

    [Test]
    public void ScalesOutWhileBelowMaxWorkers()
    {
        Assert.That(CloudBackendBase.ShouldTakeRequest(slots: 1, pendingAcquires: 0, maxWorkers: 2, anyWorkerRunning: true), Is.True);
    }

    [Test]
    public void WaitsOnRunningWorkersAtCapacity()
    {
        Assert.That(CloudBackendBase.ShouldTakeRequest(slots: 1, pendingAcquires: 0, maxWorkers: 1, anyWorkerRunning: true), Is.False);
        Assert.That(CloudBackendBase.ShouldTakeRequest(slots: 1, pendingAcquires: 1, maxWorkers: 2, anyWorkerRunning: true), Is.False);
    }
}

/// <summary>The remembered model list: small, previews stripped, rebuilt with what the UI needs.</summary>
[TestFixture]
public class ModelCacheTests
{
    [Test]
    public void StrictInventoryMustMatchTheWorkerRevision()
    {
        const string raw = "{\"Stable-Diffusion\":{}}";
        string saved = CloudBackendBase.VersionInventory(raw, "worker@1");
        Assert.That(CloudBackendBase.InventoryForRevision(saved, "worker@1", true), Is.EqualTo(raw));
        Assert.That(CloudBackendBase.InventoryForRevision(saved, "worker@2", true), Is.Null);
        Assert.That(CloudBackendBase.InventoryForRevision(saved, null, true), Is.Null);
        Assert.That(CloudBackendBase.InventoryForRevision(raw, "worker@1", true), Is.Null);
        Assert.That(CloudBackendBase.InventoryForRevision(raw, null, false), Is.EqualTo(raw));
        Assert.That(CloudBackendBase.InventoryForRevision(saved, null, false), Is.EqualTo(raw));
    }

    [Test]
    public void RestoresFeaturesOnlyForTheVerifiedEndpointRevision()
    {
        string raw = "{revision:'worker@3',features:['text2image','controlnet','controlnet']}";
        JObject endpoint = new() { ["image"] = "worker", ["version"] = 3 };
        Assert.That(CloudBackendBase.ReadFeatures(raw, RunPodServerlessProvider.RevisionOf(endpoint)), Is.EquivalentTo(new[] { "controlnet", "text2image" }));
        endpoint["version"] = 4;
        Assert.That(CloudBackendBase.ReadFeatures(raw, RunPodServerlessProvider.RevisionOf(endpoint)), Is.Empty);
        endpoint.Remove("version");
        Assert.That(CloudBackendBase.ReadFeatures(raw, RunPodServerlessProvider.RevisionOf(endpoint)), Is.Empty);
        Assert.That(CloudBackendBase.ReadFeatures("{revision:'worker@3',features:[null]}", "worker@3"), Is.Empty);
    }

    [Test]
    public void RoundTripKeepsNamesAndSmallFieldsOnly()
    {
        Dictionary<string, Dictionary<string, JObject>> models = new()
        {
            ["Stable-Diffusion"] = new()
            {
                ["sdxl/juggernaut.safetensors"] = new JObject
                {
                    ["name"] = "sdxl/juggernaut.safetensors",
                    ["title"] = "Juggernaut",
                    ["architecture"] = "stable-diffusion-xl-v1-base",
                    ["preview_image"] = "data:image/jpg;base64," + new string('A', 5000),
                    ["description"] = "long text"
                }
            }
        };
        string raw = CloudBackendBase.SerializeModelCache(models);
        Assert.That(raw, Does.Not.Contain("base64"));
        Assert.That(raw, Does.Not.Contain("long text"));
        ConcurrentDictionary<string, Dictionary<string, JObject>> loaded = CloudBackendBase.ParseModelCache(raw);
        JObject model = loaded["Stable-Diffusion"]["sdxl/juggernaut.safetensors"];
        Assert.That(model["title"]?.ToString(), Is.EqualTo("Juggernaut"));
        Assert.That(model["architecture"]?.ToString(), Is.EqualTo("stable-diffusion-xl-v1-base"));
        Assert.That(model["local"]?.Value<bool>(), Is.False);
        Assert.That(model["preview_image"]?.ToString(), Is.EqualTo("imgs/model_placeholder.jpg"));
    }

    [Test]
    public void MissingTitleIsRebuiltFromTheName()
    {
        ConcurrentDictionary<string, Dictionary<string, JObject>> loaded = CloudBackendBase.ParseModelCache("{\"Lora\":{\"style/ink.safetensors\":{}}}");
        Assert.That(loaded["Lora"]["style/ink.safetensors"]["title"]?.ToString(), Is.EqualTo("ink.safetensors"));
    }

    [Test]
    public void ReloadedModelsAreValidForCoresModelList()
    {
        // Core casts loaded/standard_width/standard_height without a fallback; a cached entry lacking one broke the whole model list.
        string raw = CloudBackendBase.SerializeModelCache(new Dictionary<string, Dictionary<string, JObject>> { ["Stable-Diffusion"] = new() { ["zimage/turbo.safetensors"] = new JObject { ["name"] = "zimage/turbo.safetensors", ["architecture"] = "z-image" } } });
        JObject cached = CloudBackendBase.ParseModelCache(raw)["Stable-Diffusion"]["zimage/turbo.safetensors"];
        Assert.That(() => SwarmUI.Text2Image.T2IModel.FromNetObject(cached), Throws.Nothing);
        JObject nulls = CloudBackendBase.WithModelDefaults(new JObject { ["standard_width"] = JValue.CreateNull(), ["loaded"] = JValue.CreateNull() }, "a/b.safetensors");
        Assert.That(() => SwarmUI.Text2Image.T2IModel.FromNetObject(nulls), Throws.Nothing);
        Assert.That(nulls["local"]?.Value<bool>(), Is.False);
    }

    [Test]
    public void DamagedCacheThrowsSoTheCallerCanIgnoreIt()
    {
        Assert.That(() => CloudBackendBase.ParseModelCache("{not json"), Throws.Exception);
    }
}

/// <summary>RunPod lease job output parsing.</summary>
[TestFixture]
public class RunPodLeaseTests
{
    [TestCase("{}", null)]
    [TestCase("{workers:{}}", null)]
    [TestCase("{workers:{max:0}}", "error")]
    [TestCase("{workers:{max:1}}", "warning")]
    [TestCase("{workers:{max:2}}", null)]
    [TestCase("{workers:{max:5}}", null)]
    public void DistinguishesPausedEndpointsFromUnknownAndLimitedCapacity(string json, string level)
    {
        JObject finding = RunPodServerlessProvider.WorkerCapacityFinding(JObject.Parse(json), 2);
        Assert.That((string)finding?["level"], Is.EqualTo(level));
    }

    static JObject Lease(int protocol = 2) => new()
    {
        ["success"] = true,
        ["public_url"] = "https://abc-7801.proxy.runpod.net/",
        ["token"] = "t0ken",
        ["worker_id"] = "abc",
        ["protocol"] = protocol
    };

    [Test]
    public void ReadsTheFirstStreamedOutput()
    {
        JObject stream = new() { ["status"] = "IN_PROGRESS", ["stream"] = new JArray(new JObject { ["output"] = Lease() }) };
        Assert.That(RunPodServerlessProvider.FirstOutput(stream)?["token"]?.ToString(), Is.EqualTo("t0ken"));
        Assert.That(RunPodServerlessProvider.FirstOutput(new JObject { ["status"] = "IN_QUEUE", ["stream"] = new JArray() }), Is.Null);
        Assert.That(RunPodServerlessProvider.FirstOutput(new JObject { ["status"] = "IN_QUEUE" }), Is.Null);
    }

    [Test]
    public void ParsesAValidLease()
    {
        CloudWorkerInfo worker = RunPodServerlessProvider.ToWorker("job1", Lease());
        Assert.That(worker.PublicUrl, Is.EqualTo("https://abc-7801.proxy.runpod.net"));
        Assert.That(worker.Token, Is.EqualTo("t0ken"));
        Assert.That(worker.LeaseId, Is.EqualTo("job1"));
    }

    /// <summary>The version 1 worker's exact answer to the lease action (rp_handler.py on RunPod-Worker-SwarmUI 1.x).</summary>
    static JObject Version1Refusal() => new()
    {
        ["success"] = false,
        ["error"] = "Unknown action: lease",
        ["available_actions"] = new JArray("wakeup", "ready", "health", "keepalive", "shutdown")
    };

    [Test]
    public void RecognizesTheVersion1WorkerAnsweringALease()
    {
        Assert.That(RunPodServerlessProvider.IsVersion1Refusal(Version1Refusal()), Is.True);
        // Aggregated plain-job output is one object; aggregated streaming output an array of chunks.
        Assert.That(RunPodServerlessProvider.IsVersion1Refusal(RunPodServerlessProvider.EndedOutput(new JObject { ["status"] = "COMPLETED", ["output"] = Version1Refusal() })), Is.True);
        Assert.That(RunPodServerlessProvider.IsVersion1Refusal(RunPodServerlessProvider.EndedOutput(new JObject { ["status"] = "COMPLETED", ["output"] = new JArray(Version1Refusal()) })), Is.True);
        // A version 2 refusal, or an unknown action from some other image, is not the version 1 worker.
        Assert.That(RunPodServerlessProvider.IsVersion1Refusal(new JObject { ["success"] = false, ["error"] = "busy", ["error_id"] = "lease_busy" }), Is.False);
        Assert.That(RunPodServerlessProvider.IsVersion1Refusal(new JObject { ["success"] = false, ["error"] = "Unknown action: lease", ["available_actions"] = new JArray("run") }), Is.False);
        Assert.That(RunPodServerlessProvider.IsVersion1Refusal(Lease()), Is.False);
        Assert.That(RunPodServerlessProvider.IsVersion1Refusal(null), Is.False);
        // RunPod fails such a job and may keep only the error text (seen live on a version 1 endpoint).
        Assert.That(RunPodServerlessProvider.IsVersion1JobError("Unknown action: lease"), Is.True);
        Assert.That(RunPodServerlessProvider.IsVersion1JobError("{'success': False, 'error': 'Unknown action: lease', 'available_actions': ['wakeup']}"), Is.True);
        Assert.That(RunPodServerlessProvider.IsVersion1JobError("Unknown action 'lease'. This worker supports 'lease' and 'health'."), Is.False);
        // A version 2 worker refusing a version 1 wakeup: RunPod keeps only the text.
        Assert.That(RunPodServerlessProvider.IsVersion2WakeupRefusal("Unknown action 'wakeup'. This worker supports 'lease' and 'health'."), Is.True);
        Assert.That(RunPodServerlessProvider.IsVersion2WakeupRefusal("Unknown action: lease"), Is.False);
        Assert.That(RunPodServerlessProvider.IsVersion2WakeupRefusal(null), Is.False);
        Assert.That(RunPodServerlessProvider.IsVersion1JobError(null), Is.False);
    }

    [Test]
    public void ReadsTemplatePortsInEitherShape()
    {
        Assert.That(RunPodServerlessProvider.TemplatePorts(new JArray("7801/http", "22/tcp")), Is.EqualTo(new[] { "7801/http", "22/tcp" }));
        Assert.That(RunPodServerlessProvider.TemplatePorts(new JValue("7801/http, 22/tcp")), Is.EqualTo(new[] { "7801/http", "22/tcp" }));
        Assert.That(RunPodServerlessProvider.TemplatePorts(new JValue("")), Is.Empty);
        Assert.That(RunPodServerlessProvider.TemplatePorts(null), Is.Empty);
    }

    [Test]
    public void FlagsCudaHostsTooOldForHartsyInference()
    {
        Assert.That(RunPodServerlessProvider.AllowsCudaBelow(new JArray("12.8", "12.9", "13.0"), null, 13.0), Is.True);
        Assert.That(RunPodServerlessProvider.AllowsCudaBelow(new JArray("13.0", "13.1"), null, 13.0), Is.False);
        // No list means any version, including old ones, unless the endpoint sets a high enough minimum.
        Assert.That(RunPodServerlessProvider.AllowsCudaBelow(new JArray(), null, 13.0), Is.True);
        Assert.That(RunPodServerlessProvider.AllowsCudaBelow(null, "", 13.0), Is.True);
        Assert.That(RunPodServerlessProvider.AllowsCudaBelow(new JArray(), "13.0", 13.0), Is.False);
        Assert.That(RunPodServerlessProvider.AllowsCudaBelow(new JArray(), "12.8", 13.0), Is.True);
    }

    [Test]
    public void KeepsAVersion1WorkerAliveLikeCloudBackends1()
    {
        DateTime now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // 120s windows: top up only once less than 60s is left.
        Assert.That(RunPodServerlessProvider.KeepaliveDue(now.AddSeconds(61), 120, now), Is.False);
        Assert.That(RunPodServerlessProvider.KeepaliveDue(now.AddSeconds(59), 120, now), Is.True);
        Assert.That(RunPodServerlessProvider.KeepaliveDue(now.AddSeconds(-5), 120, now), Is.True);
        // Queued keepalives run back to back, so a top-up adds a window after the queued ones; a lapsed one starts now.
        Assert.That(RunPodServerlessProvider.ExtendKeepalive(now.AddSeconds(50), 120, now), Is.EqualTo(now.AddSeconds(170)));
        Assert.That(RunPodServerlessProvider.ExtendKeepalive(now.AddSeconds(-5), 120, now), Is.EqualTo(now.AddSeconds(120)));
    }

    [Test]
    public void RefusesOldWorkerImagesAndRefusals()
    {
        Assert.That(() => RunPodServerlessProvider.ToWorker("job1", Lease(protocol: 1)), Throws.TypeOf<SwarmReadableErrorException>().With.Message.Contains("too old"));
        JObject refused = new() { ["success"] = false, ["error"] = "busy", ["error_id"] = "lease_busy" };
        Assert.That(() => RunPodServerlessProvider.ToWorker("job1", refused), Throws.TypeOf<SwarmReadableErrorException>().With.Message.Contains("busy"));
    }
}

/// <summary>RunPod pod GPU selection.</summary>
[TestFixture]
public class RunPodPodTests
{
    static JObject Gpu(string id, double price, string availability, params string[] dataCenters) => new()
    {
        ["id"] = id,
        ["availability"] = availability,
        ["price"] = new JObject { ["secure"] = price },
        ["dataCenters"] = new JArray(dataCenters.Select(d => new JObject { ["id"] = d }))
    };

    [Test]
    public void OnlyTriesGpusAvailableWhereTheVolumeIs()
    {
        // The real catalog at the time this was found: the five cheapest GPUs were all outside EU-RO-1.
        JArray catalog = [Gpu("NVIDIA RTX A4000", 0.25, "LOW", "EUR-IS-1"), Gpu("NVIDIA RTX A5000", 0.27, "LOW", "CA-MTL-1"), Gpu("NVIDIA RTX A6000", 0.53, "LOW"),
            Gpu("NVIDIA RTX PRO 4000 Blackwell", 0.57, "LOW", "EU-RO-1"), Gpu("NVIDIA GeForce RTX 4090", 0.74, "MEDIUM", "EU-RO-1", "EUR-IS-1"), Gpu("NVIDIA H100", 2.89, "NONE", "EU-RO-1")];
        Assert.That(RunPodPodsProvider.OrderGpuCandidates(catalog, "SECURE", "EU-RO-1"), Is.EqualTo(new[] { "NVIDIA RTX PRO 4000 Blackwell", "NVIDIA GeForce RTX 4090" }));
        Assert.That(RunPodPodsProvider.OrderGpuCandidates(catalog, "SECURE", ""), Is.EqualTo(new[] { "NVIDIA RTX A4000", "NVIDIA RTX A5000", "NVIDIA RTX A6000", "NVIDIA RTX PRO 4000 Blackwell", "NVIDIA GeForce RTX 4090" }));
        Assert.That(RunPodPodsProvider.OrderGpuCandidates(catalog, "SECURE", "US-KS-2"), Is.Empty);
    }
}

/// <summary>Keep Running On Shutdown: what a shutdown releases, and how a kept pod is recognised and timed after a restart.</summary>
[TestFixture]
public class KeepRunningTests
{
    [Test]
    public void OnlyASwarmExitWithTheSettingOnKeepsTheInstance()
    {
        Assert.That(CloudInstanceBackendBase.ReleasesOnShutdown(keepRunning: false, swarmExiting: true), Is.True);
        Assert.That(CloudInstanceBackendBase.ReleasesOnShutdown(keepRunning: false, swarmExiting: false), Is.True);
        // Saving, disabling or deleting the card shuts the backend down without SwarmUI exiting: still released.
        Assert.That(CloudInstanceBackendBase.ReleasesOnShutdown(keepRunning: true, swarmExiting: false), Is.True);
        Assert.That(CloudInstanceBackendBase.ReleasesOnShutdown(keepRunning: true, swarmExiting: true), Is.False);
    }

    [Test]
    public void StartRecordBelongsToItsOwnInstanceOnly()
    {
        DateTime started = new(2026, 10, 22, 19, 30, 5, DateTimeKind.Utc);
        string record = CloudInstanceBackendBase.FormatStartRecord("abc123", started);
        Assert.That(CloudInstanceBackendBase.ParseStartRecord(record, "abc123"), Is.EqualTo(started));
        Assert.That(CloudInstanceBackendBase.ParseStartRecord(record, "other"), Is.Null);
        Assert.That(CloudInstanceBackendBase.ParseStartRecord(record, ""), Is.Null);
        Assert.That(CloudInstanceBackendBase.ParseStartRecord("", "abc123"), Is.Null);
        Assert.That(CloudInstanceBackendBase.ParseStartRecord(null, "abc123"), Is.Null);
        Assert.That(CloudInstanceBackendBase.ParseStartRecord("abc123 not-a-time", "abc123"), Is.Null);
    }

    [Test]
    public void ReattachedInstanceKeepsCountingFromItsFirstStart()
    {
        DateTime now = new(2026, 10, 22, 20, 0, 0, DateTimeKind.Utc);
        DateTime recorded = now.AddMinutes(-50);
        Assert.That(CloudInstanceBackendBase.RestoredStartTime(recorded, uptimeSeconds: 60, now), Is.EqualTo(recorded));
        // A record from the future (clock skew) is not trusted; the provider's uptime is next, then now.
        Assert.That(CloudInstanceBackendBase.RestoredStartTime(now.AddMinutes(5), uptimeSeconds: 600, now), Is.EqualTo(now.AddMinutes(-10)));
        Assert.That(CloudInstanceBackendBase.RestoredStartTime(null, uptimeSeconds: 0, now), Is.EqualTo(now));
    }

    [Test]
    public void KeptPodsStayHeldUntilReleased()
    {
        Assert.That(RunPodPodsProvider.IsAdoptable(new JObject { ["status"] = "RUNNING" }), Is.True);
        // SwarmUI can exit while a start still waits for the pod: a pod on its way to running stays this card's to stop.
        Assert.That(RunPodPodsProvider.IsAdoptable(new JObject { ["status"] = "CREATED" }), Is.True);
        // Stopped while SwarmUI was down: still held, so Stop or a failsafe terminates it rather than leaving it behind.
        Assert.That(RunPodPodsProvider.IsAdoptable(new JObject { ["status"] = "EXITED" }), Is.True);
        Assert.That(RunPodPodsProvider.IsAdoptable(new JObject { ["status"] = "terminated" }), Is.False);
        Assert.That(RunPodPodsProvider.IsAdoptable(null), Is.False);
    }

    [Test]
    public void OffByDefaultAndReachesThePodSection()
    {
        Assert.That(new CloudBackendsBackend.Settings().RunPodPods_KeepRunningOnShutdown, Is.False);
        Assert.That(new RunPodPodsBackend.Settings().KeepRunningOnShutdown, Is.False);
        // The card copies each RunPodPods_X into the pod backend's X by name, so every card field needs a field of that name there.
        string[] missing = [.. typeof(CloudBackendsBackend.Settings).GetFields().Select(f => f.Name)
            .Where(n => n.StartsWith("RunPodPods_") && n != "RunPodPods_Enabled")
            .Where(n => typeof(RunPodPodsBackend.Settings).GetField(n["RunPodPods_".Length..]) is null)];
        Assert.That(missing, Is.Empty);
    }
}

/// <summary>Vast.ai session renewal and lease parsing.</summary>
[TestFixture]
public class VastSessionTests
{
    [Test]
    public void RenewsOnlyOnceLessThanHalfALifetimeRemains()
    {
        // Lifetime 120s: renew only with 75s (60 + 15 margin) or less left.
        Assert.That(VastAIProvider.NeedsRenewal(expiration: 1000 + 120, lifetime: 120, now: 1000), Is.False);
        Assert.That(VastAIProvider.NeedsRenewal(expiration: 1000 + 76, lifetime: 120, now: 1000), Is.False);
        Assert.That(VastAIProvider.NeedsRenewal(expiration: 1000 + 75, lifetime: 120, now: 1000), Is.True);
        Assert.That(VastAIProvider.NeedsRenewal(expiration: 1000 - 5, lifetime: 120, now: 1000), Is.True);
    }

    [Test]
    public void OnlyDefinitiveSessionAnswersEndALease()
    {
        foreach (int status in new[] { 400, 401, 403, 404, 410 })
        {
            Assert.That(new VastApiException(status, "x").EndsSession, Is.True, $"status {status}");
        }
        foreach (int status in new[] { 429, 500, 502, 503 })
        {
            Assert.That(new VastApiException(status, "x").EndsSession, Is.False, $"status {status}");
        }
    }

    [Test]
    public void OneUnreachableCheckDoesNotEndALease()
    {
        Assert.That(VastAIProvider.IsUnreachableForGood(1), Is.False);
        Assert.That(VastAIProvider.IsUnreachableForGood(VastAIProvider.UnreachableChecksBeforeEnd - 1), Is.False);
        Assert.That(VastAIProvider.IsUnreachableForGood(VastAIProvider.UnreachableChecksBeforeEnd), Is.True);
    }

    [Test]
    public void ParsesALeaseAndRefusesOldImages()
    {
        CloudWorkerInfo worker = new();
        VastAIProvider.ApplyLease(worker, new JObject { ["success"] = true, ["public_url"] = "https://1.2.3.4:40001", ["token"] = "tok", ["worker_id"] = "42", ["protocol"] = 2 });
        Assert.That(worker.PublicUrl, Is.EqualTo("https://1.2.3.4:40001"));
        Assert.That(worker.WorkerId, Is.EqualTo("42"));
        Assert.That(() => VastAIProvider.ApplyLease(new CloudWorkerInfo(), new JObject { ["success"] = true, ["public_url"] = "x", ["token"] = "y" }),
            Throws.TypeOf<SwarmReadableErrorException>().With.Message.Contains("too old"));
    }
}

/// <summary>Vast.ai instance host reachability.</summary>
[TestFixture]
public class VastPortProbeTests
{
    [Test]
    public async Task ListeningPortIsReachable()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Assert.That(await VastAIInstanceProvider.WaitForPortAsync($"https://127.0.0.1:{port}", DateTime.UtcNow, CancellationToken.None), Is.True);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task RefusedPortStillProvesTheHostForwards()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Assert.That(await VastAIInstanceProvider.WaitForPortAsync($"http://127.0.0.1:{port}", DateTime.UtcNow, CancellationToken.None), Is.True);
    }
}

/// <summary>Vast.ai certificate pinning.</summary>
[TestFixture]
public class VastTlsTests
{
    [Test]
    public void EmbeddedRootMatchesItsPinnedFingerprint()
    {
        Assert.That(VastTls.Root.Subject, Does.Contain("Vast.ai Jupyter CA"));
    }

    [Test]
    public void RejectsCertificatesNotIssuedByVast()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=1.2.3.4", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Assert.That(VastTls.Validate(null, selfSigned, null, SslPolicyErrors.RemoteCertificateChainErrors), Is.False);
    }

    [Test]
    public void RejectsHostnameMismatchEvenIfOtherwiseTrusted()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=1.2.3.4", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Assert.That(VastTls.Validate(null, cert, null, SslPolicyErrors.RemoteCertificateNameMismatch), Is.False);
    }

    [Test]
    public void RelayRefusesPlainHttpWorkers()
    {
        Assert.That(() => new VastTlsRelay("http://1.2.3.4:40001"), Throws.TypeOf<SwarmReadableErrorException>());
    }
}

/// <summary>Provider API backoff.</summary>
[TestFixture]
public class HttpRetryTests
{
    [Test]
    public void RetriesOnlyTransientStatuses()
    {
        Assert.That(HttpRetry.IsTransient(HttpStatusCode.TooManyRequests), Is.True);
        Assert.That(HttpRetry.IsTransient(HttpStatusCode.ServiceUnavailable), Is.True);
        Assert.That(HttpRetry.IsTransient(HttpStatusCode.InternalServerError), Is.True);
        Assert.That(HttpRetry.IsTransient(HttpStatusCode.Unauthorized), Is.False);
        Assert.That(HttpRetry.IsTransient(HttpStatusCode.NotFound), Is.False);
    }

    [Test]
    public void HonorsRetryAfterUpToTheCap()
    {
        Assert.That(HttpRetry.DelayFor(1, TimeSpan.FromSeconds(7)), Is.EqualTo(TimeSpan.FromSeconds(7)));
        Assert.That(HttpRetry.DelayFor(1, TimeSpan.FromMinutes(10)), Is.EqualTo(HttpRetry.MaxDelay));
    }

    [Test]
    public void BacksOffExponentiallyWithBoundedJitter()
    {
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            double expected = Math.Pow(2, attempt - 1);
            double actual = HttpRetry.DelayFor(attempt, null).TotalSeconds;
            Assert.That(actual, Is.GreaterThanOrEqualTo(expected).And.LessThanOrEqualTo(expected * 1.5));
        }
    }

    [Test]
    public void ReadsRetryAfterInBothForms()
    {
        using HttpResponseMessage delta = new(HttpStatusCode.TooManyRequests);
        delta.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
        Assert.That(HttpRetry.RetryAfter(delta), Is.EqualTo(TimeSpan.FromSeconds(12)));
        using HttpResponseMessage none = new(HttpStatusCode.TooManyRequests);
        Assert.That(HttpRetry.RetryAfter(none), Is.Null);
    }
}

/// <summary>Which RunPod failures end a lease check, and which keep the worker.</summary>
[TestFixture]
public class RunPodErrorTests
{
    [Test]
    public void OnlyCredentialAndMissingResourceErrorsArePermanent()
    {
        Assert.That(new RunPodApiException(401, "x").IsPermanent, Is.True);
        Assert.That(new RunPodApiException(403, "x").IsPermanent, Is.True);
        Assert.That(new RunPodApiException(404, "x").IsPermanent, Is.True);
        Assert.That(new RunPodApiException(429, "x").IsPermanent, Is.False);
        Assert.That(new RunPodApiException(500, "x").IsPermanent, Is.False);
        Assert.That(new RunPodApiException(503, "x").IsPermanent, Is.False);
    }
}

/// <summary>Retry rules for provider API calls.</summary>
[TestFixture]
public class HttpRetryRuleTests
{
    /// <summary>Answers with the queued statuses in order, counting the calls.</summary>
    class Scripted(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpStatusCode status = statuses[Math.Min(Calls, statuses.Length - 1)];
            Calls++;
            HttpResponseMessage response = new(status);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(10));
            return Task.FromResult(response);
        }
    }

    [Test]
    public void LostRunPodSubmissionIsNotReplayed()
    {
        Scripted failing = new(HttpStatusCode.BadGateway, HttpStatusCode.OK);
        using HttpClient client = new(failing);
        using RunPodServerlessProvider provider = new("test-key", "test-endpoint");
        RunPodApiException error = Assert.ThrowsAsync<RunPodApiException>(async () => await provider.SubmitJobAsync(new JObject { ["action"] = "lease" }, default, client));
        Assert.That(error.Status, Is.EqualTo(502));
        Assert.That(failing.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task CreatingRequestsRetryOnlyRateLimits()
    {
        Scripted limited = new(HttpStatusCode.TooManyRequests, HttpStatusCode.OK);
        using (HttpResponseMessage r = await HttpRetry.SendAsync(new HttpClient(limited), () => new HttpRequestMessage(HttpMethod.Put, "http://x/asks/1"), "[t]", default, idempotent: false))
        {
            Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        Assert.That(limited.Calls, Is.EqualTo(2));
        // A 5xx on a create may already have rented something: it must not be repeated.
        Scripted failing = new(HttpStatusCode.BadGateway, HttpStatusCode.OK);
        using (HttpResponseMessage r = await HttpRetry.SendAsync(new HttpClient(failing), () => new HttpRequestMessage(HttpMethod.Put, "http://x/asks/1"), "[t]", default, idempotent: false))
        {
            Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadGateway));
        }
        Assert.That(failing.Calls, Is.EqualTo(1));
    }

    [Test]
    public void MasksTokenShapedTextInProviderErrors()
    {
        string token = new('a', 48);
        Assert.That(CloudApiClient.MaskSecrets($"config worker_token={token} is invalid"), Is.EqualTo("config worker_token=*** is invalid"));
        Assert.That(CloudApiClient.MaskSecrets("short values stay"), Is.EqualTo("short values stay"));
        Assert.That(CloudApiClient.MaskSecrets(null), Is.Null);
        JObject problem = new() { ["errors"] = new JArray($"value {token} rejected", new JObject { ["path"] = "env", ["message"] = "bad" }) };
        Assert.That(CloudApiClient.ValidationErrors(problem), Is.EqualTo("value *** rejected; env: bad"));
    }
}

[TestFixture]
public class SettingsDerivationTests
{
    [Test]
    public void LeaseEndsBeforeTheEndpointTimeout()
    {
        Assert.That(RunPodServerlessProvider.LeaseSecondsFor(0, 3600), Is.EqualTo(3600));
        Assert.That(RunPodServerlessProvider.LeaseSecondsFor(7200, 3600), Is.EqualTo(3600));
        Assert.That(RunPodServerlessProvider.LeaseSecondsFor(1800, 3600), Is.EqualTo(1500));
        Assert.That(RunPodServerlessProvider.LeaseSecondsFor(200, 3600), Is.EqualTo(60));
    }

    [Test]
    public void GroupsVastOffersByGpuWithLowestPrice()
    {
        JArray offers =
        [
            new JObject { ["gpu_name"] = "RTX 3090", ["gpu_ram"] = 24576.0, ["dph_total"] = 0.20 },
            new JObject { ["gpu_name"] = "RTX 4090", ["gpu_ram"] = 24564.0, ["dph_total"] = 0.31 },
            new JObject { ["gpu_name"] = "RTX 3090", ["gpu_ram"] = 24576.0, ["dph_total"] = 0.25 },
            new JObject { ["gpu_name"] = null, ["dph_total"] = 0.01 }
        ];
        JArray gpus = VastAIInstanceProvider.GroupOffersByGpu(offers);
        Assert.That(gpus.Count, Is.EqualTo(2));
        Assert.That(gpus[0]["name"]?.ToString(), Is.EqualTo("RTX 3090"));
        Assert.That((double)gpus[0]["min_price"], Is.EqualTo(0.20));
        Assert.That((int)gpus[0]["offers"], Is.EqualTo(2));
        Assert.That((double)gpus[0]["gpu_ram"], Is.EqualTo(25));
    }

    [Test]
    public void DetectsAPodResumedWithoutAGpu()
    {
        Assert.That(RunPodPodsProvider.IsRunningWithoutGpu(new JObject { ["gpu"] = new JObject { ["id"] = "NVIDIA RTX A5000", ["count"] = 0 } }), Is.True);
        Assert.That(RunPodPodsProvider.IsRunningWithoutGpu(new JObject { ["gpu"] = new JObject { ["id"] = "NVIDIA RTX A5000", ["count"] = 1 } }), Is.False);
        Assert.That(RunPodPodsProvider.IsRunningWithoutGpu(new JObject { ["gpu"] = null }), Is.False);
        Assert.That(RunPodPodsProvider.IsRunningWithoutGpu(new JObject()), Is.False);
    }

    [Test]
    public void ChildMachineNamesStartBlankSoTheCardSetsThem()
    {
        // The card gives each user's child a unique name; a non-blank default would let users share one machine.
        Assert.That(new RunPodPodsBackend.Settings().PodName, Is.Empty);
        Assert.That(new VastAIInstanceBackend.Settings().Label, Is.Empty);
    }

    [Test]
    public void AdvancedFieldsAreRealSettings()
    {
        HashSet<string> fields = [.. typeof(CloudBackendsBackend.Settings).GetFields().Select(f => f.Name)];
        Assert.That(CloudBackendsBackend.AdvancedFields.Where(f => !fields.Contains(f)), Is.Empty);
    }
}

[TestFixture]
public class GenerationStartsTests
{
    [Test]
    public void OnlyTheSessionWaitingOnAnUnfinishedLeaseSeesStartup()
    {
        CloudBackendBase.GenerationStarts starts = new();
        TaskCompletionSource first = new();
        TaskCompletionSource second = new();
        starts.Track(first.Task, "a");
        starts.Track(second.Task, "a");
        Assert.That(starts.ForSession("a"), Is.True);
        Assert.That(starts.ForSession("b"), Is.False);
        first.SetResult();
        Assert.That(starts.ForSession("a"), Is.True);
        // An existing worker took the request while its spare lease was pending.
        starts.Forget(second.Task);
        Assert.That(starts.ForSession("a"), Is.False);
        starts.Track(second.Task, "b");
        second.SetCanceled();
        Assert.That(starts.ForSession("b"), Is.False);
    }
}
