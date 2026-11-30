using Hartsy.Extensions.CloudBackends.Providers.Google;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Tests;

/// <summary>Parsing of Compute Engine's option lists and error mapping, against recorded response shapes.</summary>
[TestFixture]
public class GoogleComputeApiTests
{
    /// <summary>A trimmed <c>aggregated/acceleratorTypes</c> body with zones in two regions.</summary>
    static JObject AggregatedFixture()
    {
        return JObject.Parse("""
            {
              "items": {
                "zones/us-central1-a": { "acceleratorTypes": [
                  { "name": "nvidia-l4", "description": "NVIDIA L4" },
                  { "name": "nvidia-tesla-t4", "description": "NVIDIA T4" } ] },
                "zones/us-central1-b": { "acceleratorTypes": [ { "name": "nvidia-l4", "description": "NVIDIA L4" } ] },
                "zones/europe-west4-a": { "acceleratorTypes": [ { "name": "nvidia-rtx-pro-6000", "description": "RTX PRO 6000" } ] },
                "zones/us-east4-c": { "warning": { "code": "NO_RESULTS_ON_PAGE" } }
              }
            }
            """);
    }

    [Test]
    public void AcceleratorsKeepOnlyTheRegionsZones()
    {
        JArray rows = GoogleComputeApi.ParseAccelerators(AggregatedFixture(), "us-central1");
        Assert.That(rows, Has.Count.EqualTo(3));
        Assert.That(rows.All(r => r["zone"].ToString().StartsWith("us-central1-", StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public void AcceleratorsIgnoreZonesWithoutGpuListing()
    {
        JArray rows = GoogleComputeApi.ParseAccelerators(JObject.Parse("""{"items":{"zones/us-east4-c":{"warning":{}}}}"""), "us-east4");
        Assert.That(rows, Is.Empty);
    }

    [Test]
    public void AcceleratorsEmptyWhenBodyMissing()
    {
        Assert.That(GoogleComputeApi.ParseAccelerators(null, "us-central1"), Is.Empty);
    }

    [Test]
    public void MachinesListTheZonesWhereTheirGpuIsOffered()
    {
        JArray rows = GoogleComputeApi.ParseAccelerators(AggregatedFixture(), "us-central1");
        JArray machines = GoogleComputeApi.MachinesFor(rows);
        JObject l4 = (JObject)machines.First(m => m["machine_type"].ToString() == "g2-standard-8");
        Assert.That(l4["gpu_type"].ToString(), Is.EqualTo("nvidia-l4"));
        Assert.That(l4["vram_gb"].ToObject<int>(), Is.EqualTo(24));
        Assert.That(((JArray)l4["zones"]).Select(z => z.ToString()), Is.EquivalentTo(new[] { "us-central1-a", "us-central1-b" }));
        JObject rtx = (JObject)machines.First(m => m["machine_type"].ToString() == "g4-standard-48");
        Assert.That(((JArray)rtx["zones"]), Is.Empty);
    }

    [Test]
    public void QuotasKeepGpuMetricsOnly()
    {
        JObject region = JObject.Parse("""
            { "quotas": [
              { "metric": "CPUS", "limit": 24, "usage": 0 },
              { "metric": "NVIDIA_L4_GPUS", "limit": 1, "usage": 0 },
              { "metric": "PREEMPTIBLE_NVIDIA_L4_GPUS", "limit": 0, "usage": 0 } ] }
            """);
        JObject project = JObject.Parse("""{ "quotas": [ { "metric": "GPUS_ALL_REGIONS", "limit": 1, "usage": 0 }, { "metric": "SNAPSHOTS", "limit": 5, "usage": 0 } ] }""");
        JArray rows = GoogleComputeApi.ParseGpuQuotas(region, project);
        Assert.That(rows.Select(r => r["metric"].ToString()), Is.EquivalentTo(new[] { "NVIDIA_L4_GPUS", "PREEMPTIBLE_NVIDIA_L4_GPUS", "GPUS_ALL_REGIONS" }));
    }

    [Test]
    public void RegionMustBeGoogleRegionShape()
    {
        Assert.That(GoogleComputeApi.IsValidRegion("us-central1"), Is.True);
        Assert.That(GoogleComputeApi.IsValidRegion("asia-southeast1"), Is.True);
        Assert.That(GoogleComputeApi.IsValidRegion("x/../instances"), Is.False);
        Assert.That(GoogleComputeApi.IsValidRegion("us-central1/../../x"), Is.False);
        Assert.That(GoogleComputeApi.IsValidRegion(""), Is.False);
        Assert.That(GoogleComputeApi.IsValidRegion(null), Is.False);
    }

    [Test]
    public void ServiceDisabledGivesEnableLink()
    {
        Exception ex = GoogleComputeApi.MapError(403, """{"error":{"status":"PERMISSION_DENIED","message":"Compute Engine API has not been used in project 1 before","reason":"SERVICE_DISABLED"}}""");
        Assert.That(ex, Is.TypeOf<SwarmReadableErrorException>());
        Assert.That(ex.Message, Does.Contain("console.cloud.google.com/apis/library/compute.googleapis.com"));
    }

    [Test]
    public void ZonePoolExhaustedIsReadable()
    {
        Exception ex = GoogleComputeApi.MapError(400, "ZONE_RESOURCE_POOL_EXHAUSTED");
        Assert.That(ex.Message, Does.Contain("no free capacity"));
    }

    [Test]
    public void QuotaExceededNamesQuotaPage()
    {
        Exception ex = GoogleComputeApi.MapError(403, "QUOTA_EXCEEDED: Quota 'NVIDIA_L4_GPUS' exceeded");
        Assert.That(ex.Message, Does.Contain("IAM & Admin, Quotas"));
    }

    [Test]
    public void PermissionDeniedNamesTheRole()
    {
        Exception ex = GoogleComputeApi.MapError(403, "PERMISSION_DENIED");
        Assert.That(ex.Message, Does.Contain("Compute Instance Admin"));
    }
}
