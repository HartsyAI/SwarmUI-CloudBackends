using System.Reflection;
using Hartsy.Extensions.CloudBackends.Core;
using Hartsy.Extensions.CloudBackends.Providers.Google;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Hartsy.Extensions.CloudBackends.Tests;

/// <summary>Cloud Run GPU service provider: service body, names, status projection, error mapping and card mapping. Pure logic only; the live start is the Phase 4 GPU test.</summary>
[TestFixture]
public class GoogleCloudRunTests
{
    /// <summary>Resource name of a service, as Cloud Run returns it.</summary>
    const string Name = "projects/test-project/locations/us-central1/services/swarmui-cloudbackends-3";

    [Test]
    public void ServiceBodyRequestsOneGpuWithInstanceBilling()
    {
        GoogleCloudRunBackend.Settings s = new() { GpuType = "nvidia-l4", Cpu = 8, MemoryGi = 32, Image = "kalebbroo/swarmui-worker-base:edge-hartsyinference", SwarmUIPort = 7801 };
        JObject body = GoogleCloudRunProvider.BuildServiceBody(s, "swarmui-cloudbackends-3", "CONFIG", "sa@test-project.iam.gserviceaccount.com");
        JObject template = (JObject)body["template"];
        JObject container = (JObject)template["containers"][0];
        Assert.That(container["resources"]?["limits"]?["nvidia.com/gpu"]?.ToString(), Is.EqualTo("1"));
        Assert.That(container["resources"]?["limits"]?["cpu"]?.ToString(), Is.EqualTo("8"));
        Assert.That(container["resources"]?["limits"]?["memory"]?.ToString(), Is.EqualTo("32Gi"));
        Assert.That(container["ports"]?[0]?["containerPort"]?.ToObject<int>(), Is.EqualTo(7801));
        Assert.That(template["scaling"]?["minInstanceCount"]?.ToObject<int>(), Is.EqualTo(1));
        Assert.That(template["scaling"]?["maxInstanceCount"]?.ToObject<int>(), Is.EqualTo(1));
        Assert.That(template["timeout"]?.ToString(), Is.EqualTo("3600s"));
        Assert.That(template["nodeSelector"]?["accelerator"]?.ToString(), Is.EqualTo("nvidia-l4"));
        Assert.That(template["executionEnvironment"]?.ToString(), Is.EqualTo("EXECUTION_ENVIRONMENT_GEN2"));
        Assert.That(template["annotations"]?["run.googleapis.com/cpu-throttling"]?.ToString(), Is.EqualTo("false"), "instance-based billing");
        Assert.That(template["gpuZonalRedundancyDisabled"]?.ToObject<bool>(), Is.True, "zonal redundancy is off by default");
        Assert.That(body["invokerIamDisabled"]?.ToObject<bool>(), Is.True, "the worker's own token is the only check");
        Assert.That(body["labels"]?[GoogleCloudRunApi.ManagedLabelKey]?.ToString(), Is.EqualTo(GoogleCloudRunApi.ManagedLabelValue));
        Assert.That(template["volumes"], Is.Null, "no bucket means no volume");
        Assert.That(container["env"]?[0]?["value"]?.ToString(), Is.EqualTo("CONFIG"));
    }

    [Test]
    public void ServiceBodyMountsTheModelBucketReadOnly()
    {
        GoogleCloudRunBackend.Settings s = new() { ModelBucket = "models-bucket" };
        JObject body = GoogleCloudRunProvider.BuildServiceBody(s, "svc", "CONFIG", "sa@x");
        JObject template = (JObject)body["template"];
        JObject container = (JObject)template["containers"][0];
        Assert.That(template["volumes"]?[0]?["gcs"]?["bucket"]?.ToString(), Is.EqualTo("models-bucket"));
        Assert.That(template["volumes"]?[0]?["gcs"]?["readOnly"]?.ToObject<bool>(), Is.True);
        Assert.That(container["volumeMounts"]?[0]?["mountPath"]?.ToString(), Is.EqualTo("/models"));
        Assert.That(container["env"]?[1]?["name"]?.ToString(), Is.EqualTo("SWARMUI_MODEL_ROOT"));
        Assert.That(container["env"]?[1]?["value"]?.ToString(), Is.EqualTo("/models"));
    }

    [Test]
    public void ZonalRedundancyPassesThrough()
    {
        JObject body = GoogleCloudRunProvider.BuildServiceBody(new GoogleCloudRunBackend.Settings { ZonalRedundancy = true }, "svc", "CONFIG", "sa@x");
        Assert.That(body["template"]?["gpuZonalRedundancyDisabled"]?.ToObject<bool>(), Is.False);
    }

    [Test]
    public void ServiceNamesFitCloudRunsLimit()
    {
        string name = GoogleCloudRunProvider.ServiceName(new string('a', 80) + "-b");
        Assert.That(name.Length, Is.LessThanOrEqualTo(GoogleCloudRunProvider.MaxServiceNameLength));
        Assert.That(name, Does.Not.EndWith("-"));
        Assert.That(GoogleCloudRunProvider.ServiceName("swarmui-cloudbackends-3-Kaleb"), Is.EqualTo("swarmui-cloudbackends-3-kaleb"));
    }

    [Test]
    public void LongServiceNamesStayDistinct()
    {
        string prefix = new string('a', 60);
        string one = GoogleCloudRunProvider.ServiceName(prefix + "-user-one");
        string two = GoogleCloudRunProvider.ServiceName(prefix + "-user-two");
        Assert.That(one.Length, Is.LessThanOrEqualTo(GoogleCloudRunProvider.MaxServiceNameLength));
        Assert.That(two.Length, Is.LessThanOrEqualTo(GoogleCloudRunProvider.MaxServiceNameLength));
        Assert.That(one, Is.Not.EqualTo(two));
    }

    [Test]
    public void RunningServiceProjectsItsUrlAndGpu()
    {
        JObject svc = JObject.Parse($$"""
            {
              "name": "{{Name}}",
              "uri": "https://swarmui-cloudbackends-3-abc.a.run.app",
              "createTime": "{{DateTimeOffset.UtcNow.AddSeconds(-300):o}}",
              "template": { "nodeSelector": { "accelerator": "nvidia-l4" } },
              "terminalCondition": { "state": "CONDITION_SUCCEEDED" }
            }
            """);
        CloudInstanceStatus status = GoogleCloudRunProvider.StatusFromService(svc);
        Assert.That(status.Status, Is.EqualTo("running"));
        Assert.That(status.InstanceId, Is.EqualTo("us-central1/swarmui-cloudbackends-3"));
        Assert.That(status.PublicUrl, Is.EqualTo("https://swarmui-cloudbackends-3-abc.a.run.app"));
        Assert.That(status.GpuName, Is.EqualTo("L4"));
        Assert.That(status.UptimeSeconds, Is.GreaterThanOrEqualTo(290));
    }

    [Test]
    public void StartingServiceHasNoUrlYet()
    {
        JObject svc = JObject.Parse($$"""
            {
              "name": "{{Name}}",
              "uri": "https://swarmui-cloudbackends-3-abc.a.run.app",
              "terminalCondition": { "state": "CONDITION_PENDING" }
            }
            """);
        CloudInstanceStatus status = GoogleCloudRunProvider.StatusFromService(svc);
        Assert.That(status.Status, Is.EqualTo("starting"));
        Assert.That(status.PublicUrl, Is.Null, "the URL is only offered once the service is ready");
    }

    [Test]
    public void FailedServiceIsReportedAsFailed()
    {
        JObject svc = JObject.Parse($$"""{ "name": "{{Name}}", "terminalCondition": { "state": "CONDITION_FAILED", "message": "image not found" } }""");
        Assert.That(GoogleCloudRunProvider.StatusFromService(svc).Status, Is.EqualTo("failed"));
    }

    [Test]
    public void ReadinessNeedsRunningAndAUrl()
    {
        Assert.That(GoogleCloudRunProvider.IsReady(null), Is.False);
        Assert.That(GoogleCloudRunProvider.IsReady(new CloudInstanceStatus { Status = "starting" }), Is.False);
        Assert.That(GoogleCloudRunProvider.IsReady(new CloudInstanceStatus { Status = "running", PublicUrl = null }), Is.False);
        Assert.That(GoogleCloudRunProvider.IsReady(new CloudInstanceStatus { Status = "running", PublicUrl = "https://x.a.run.app" }), Is.True);
    }

    [Test]
    public void OrphanSearchCoversTheCardRegionAndGpuRegions()
    {
        List<string> regions = GoogleCloudRunProvider.RegionsToScan("asia-northeast1");
        Assert.That(regions[0], Is.EqualTo("asia-northeast1"));
        Assert.That(regions, Does.Contain("us-central1"));
        Assert.That(regions.Distinct().Count(), Is.EqualTo(regions.Count), "no region is searched twice");
    }

    [Test]
    public void MissingServiceIsNullStatus()
    {
        Assert.That(GoogleCloudRunProvider.StatusFromService(null), Is.Null);
    }

    [Test]
    public void RegionAndKeysParseFromResourceNames()
    {
        Assert.That(GoogleCloudRunProvider.RegionOf(Name), Is.EqualTo("us-central1"));
        Assert.That(GoogleCloudRunProvider.LastSegment(Name), Is.EqualTo("swarmui-cloudbackends-3"));
        Assert.That(GoogleCloudRunProvider.TrySplitKey("us-central1/svc", out (string Region, string Name) parts), Is.True);
        Assert.That(parts.Region, Is.EqualTo("us-central1"));
        Assert.That(GoogleCloudRunProvider.TrySplitKey("svc", out _), Is.False);
    }

    [Test]
    public void GpuMinimumsMatchCloudRun()
    {
        (string GpuType, int MinCpu, int MinMemoryGi) l4 = Array.Find(GoogleCloudRunBackend.GpuTypes, g => g.GpuType == "nvidia-l4");
        (string GpuType, int MinCpu, int MinMemoryGi) rtx = Array.Find(GoogleCloudRunBackend.GpuTypes, g => g.GpuType == "nvidia-rtx-pro-6000");
        Assert.That(l4.MinCpu, Is.EqualTo(4));
        Assert.That(l4.MinMemoryGi, Is.EqualTo(16));
        Assert.That(rtx.MinCpu, Is.EqualTo(20));
        Assert.That(rtx.MinMemoryGi, Is.EqualTo(80));
    }

    [Test]
    public void ServiceDisabledGivesEnableLink()
    {
        Exception ex = GoogleCloudRunApi.MapError(403, "Cloud Run API has not been used in project 1 before, reason SERVICE_DISABLED");
        Assert.That(ex.Message, Does.Contain("run.googleapis.com"));
    }

    [Test]
    public void ExistingNameIsReadable()
    {
        Exception ex = GoogleCloudRunApi.MapError(409, "already exists");
        Assert.That(ex.Message, Does.Contain("already exists"));
    }

    [Test]
    public void EveryCloudRunCardFieldHasAChildField()
    {
        foreach (FieldInfo field in typeof(CloudBackendsBackend.Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!field.Name.StartsWith("GoogleCloudRun_", StringComparison.Ordinal) || field.Name == "GoogleCloudRun_Enabled")
            {
                continue;
            }
            string childName = field.Name["GoogleCloudRun_".Length..];
            Assert.That(typeof(GoogleCloudRunBackend.Settings).GetField(childName), Is.Not.Null, $"child settings lack {childName}");
        }
    }

    [Test]
    public void CloudRunKeepRunningMapsToItsBackendClass()
    {
        Assert.That(CloudBackendsBackend.BackendClassName(CloudBackendsBackend.ProviderByPrefix("GoogleCloudRun_")), Is.EqualTo(nameof(GoogleCloudRunBackend)));
    }
}
