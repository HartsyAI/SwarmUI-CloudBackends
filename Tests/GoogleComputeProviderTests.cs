using System.Reflection;
using Hartsy.Extensions.CloudBackends.Core;
using Hartsy.Extensions.CloudBackends.Providers.Google;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Hartsy.Extensions.CloudBackends.Tests;

/// <summary>Compute Engine VM provider: boot script, instance body, status projection, names and ID handling. Pure logic only; the live start is the Phase 2 GPU test.</summary>
[TestFixture]
public class GoogleComputeProviderTests
{
    /// <summary>Compute Engine URL prefix for zone and machine type fields.</summary>
    const string Base = "https://www.googleapis.com/compute/v1/projects/test-project";

    [Test]
    public void BootScriptIsFixedTextReadingMetadata()
    {
        string script = GoogleStartupScript.Script;
        Assert.That(script, Does.StartWith("#!/bin/bash"));
        Assert.That(script, Does.Contain(GoogleStartupScript.ImageKey));
        Assert.That(script, Does.Contain(GoogleStartupScript.PortKey));
        Assert.That(script, Does.Contain(GoogleStartupScript.ConfigKey));
        Assert.That(script, Does.Contain(GoogleStartupScript.BucketKey));
        Assert.That(script, Does.Contain("docker run"));
        Assert.That(script, Does.Contain("--read-only"));
    }

    [Test]
    public void SafeNameMakesComputeEngineNames()
    {
        Assert.That(GoogleStartupScript.SafeName("swarmui-cloudbackends-3-Kaleb_Name"), Is.EqualTo("swarmui-cloudbackends-3-kaleb-name"));
        Assert.That(GoogleStartupScript.SafeName(""), Is.EqualTo("swarmui-instance"));
        Assert.That(GoogleStartupScript.SafeName("123abc"), Is.EqualTo("swarmui-123abc"));
        string longName = GoogleStartupScript.SafeName(new string('a', 80) + "-b");
        Assert.That(longName.Length, Is.LessThanOrEqualTo(63));
        Assert.That(longName, Does.Not.EndWith("-"));
    }

    [Test]
    public void BucketAndImageNamesAreChecked()
    {
        Assert.That(GoogleStartupScript.IsValidBucket("my-models_1"), Is.True);
        Assert.That(GoogleStartupScript.IsValidBucket("A"), Is.False);
        Assert.That(GoogleStartupScript.IsValidBucket("bad bucket"), Is.False);
        Assert.That(GoogleStartupScript.IsValidImage("kalebbroo/swarmui-worker-base:edge-hartsyinference"), Is.True);
        Assert.That(GoogleStartupScript.IsValidImage("image; rm -rf /"), Is.False);
        Assert.That(GoogleStartupScript.IsValidImage("$(evil)"), Is.False);
    }

    [Test]
    public void InstanceIdsSplitIntoZoneAndName()
    {
        Assert.That(GoogleComputeProvider.TrySplitKey("us-central1-a/vm", out (string Zone, string Name) parts), Is.True);
        Assert.That(parts.Zone, Is.EqualTo("us-central1-a"));
        Assert.That(parts.Name, Is.EqualTo("vm"));
        Assert.That(GoogleComputeProvider.TrySplitKey("vm", out _), Is.False);
        Assert.That(GoogleComputeProvider.TrySplitKey("/vm", out _), Is.False);
        Assert.That(GoogleComputeProvider.TrySplitKey("zone/", out _), Is.False);
        Assert.That(GoogleComputeProvider.TrySplitKey(null, out _), Is.False);
    }

    [Test]
    public void MachineLookupAndGpuNames()
    {
        GoogleComputeApi.MachineSpec? l4 = GoogleComputeApi.FindMachine("g2-standard-8");
        Assert.That(l4?.GpuType, Is.EqualTo("nvidia-l4"));
        Assert.That(l4?.VramGb, Is.EqualTo(24));
        Assert.That(GoogleComputeApi.FindMachine("n1-standard-4"), Is.Null);
        Assert.That(GoogleComputeProvider.DisplayGpu("nvidia-rtx-pro-6000"), Is.EqualTo("RTX PRO 6000"));
        Assert.That(GoogleComputeProvider.DisplayGpu("nvidia-l4"), Is.EqualTo("L4"));
    }

    [Test]
    public void SpotInstanceBodyStopsOnReclaimAndHasNoBucket()
    {
        GoogleComputeBackend.Settings s = new() { Spot = true, MachineType = "g2-standard-8", Image = "kalebbroo/swarmui-worker-base:edge-hartsyinference", SwarmUIPort = 7801, BootDiskGb = 100 };
        JObject body = GoogleComputeProvider.BuildInstanceBody(s, "us-central1-a", "vm-one", "CONFIG", "sa@test-project.iam.gserviceaccount.com");
        Assert.That(body["machineType"]?.ToString(), Is.EqualTo("zones/us-central1-a/machineTypes/g2-standard-8"));
        Assert.That(body["scheduling"]?["provisioningModel"]?.ToString(), Is.EqualTo("SPOT"));
        Assert.That(body["scheduling"]?["instanceTerminationAction"]?.ToString(), Is.EqualTo("STOP"));
        Assert.That(body["scheduling"]?["automaticRestart"]?.ToObject<bool>(), Is.False);
        Assert.That(body["scheduling"]?["onHostMaintenance"]?.ToString(), Is.EqualTo("TERMINATE"));
        Assert.That(body["labels"]?[GoogleComputeApi.ManagedLabelKey]?.ToString(), Is.EqualTo(GoogleComputeApi.ManagedLabelValue));
        Assert.That(body["tags"]?["items"]?.ToString(), Does.Contain(GoogleComputeApi.NetworkTag));
        Assert.That(body["serviceAccounts"], Is.Null, "no bucket means the VM keeps its default service account");
        Assert.That(body.ContainsKey("guestAccelerators"), Is.False, "G2 machines carry their GPU, so no accelerator is set");
        Assert.That(MetadataValue(body, GoogleStartupScript.ConfigKey), Is.EqualTo("CONFIG"));
        Assert.That(MetadataValue(body, GoogleStartupScript.ImageKey), Is.EqualTo(s.Image));
        Assert.That(MetadataValue(body, GoogleStartupScript.PortKey), Is.EqualTo("7801"));
        Assert.That(MetadataValue(body, GoogleStartupScript.BucketKey), Is.Null);
    }

    [Test]
    public void BucketBodyGivesTheKeyServiceAccountCloudPlatform()
    {
        GoogleComputeBackend.Settings s = new() { ModelBucket = "models-bucket", Spot = false };
        JObject body = GoogleComputeProvider.BuildInstanceBody(s, "us-central1-a", "vm-one", "CONFIG", "sa@test-project.iam.gserviceaccount.com");
        Assert.That(body["scheduling"]?["automaticRestart"]?.ToObject<bool>(), Is.True);
        Assert.That(body["serviceAccounts"]?[0]?["email"]?.ToString(), Is.EqualTo("sa@test-project.iam.gserviceaccount.com"));
        Assert.That(body["serviceAccounts"]?[0]?["scopes"]?[0]?.ToString(), Is.EqualTo("https://www.googleapis.com/auth/cloud-platform"));
        Assert.That(MetadataValue(body, GoogleStartupScript.BucketKey), Is.EqualTo("models-bucket"));
    }

    [Test]
    public void RunningVmProjectsItsAddressAndGpu()
    {
        string started = DateTimeOffset.UtcNow.AddSeconds(-600).ToString("o");
        JObject inst = JObject.Parse($$"""
            {
              "name": "vm1",
              "zone": "{{Base}}/zones/us-central1-a",
              "status": "RUNNING",
              "machineType": "{{Base}}/zones/us-central1-a/machineTypes/g2-standard-8",
              "lastStartTimestamp": "{{started}}",
              "networkInterfaces": [ { "accessConfigs": [ { "natIP": "34.1.2.3" } ] } ]
            }
            """);
        CloudInstanceStatus status = GoogleComputeProvider.StatusFromInstance(inst, 7801);
        Assert.That(status.InstanceId, Is.EqualTo("us-central1-a/vm1"));
        Assert.That(status.Status, Is.EqualTo("running"));
        Assert.That(status.PublicUrl, Is.EqualTo("http://34.1.2.3:7801"));
        Assert.That(status.GpuName, Is.EqualTo("L4"));
        Assert.That(status.GpuCount, Is.EqualTo(1));
        Assert.That(status.UptimeSeconds, Is.GreaterThanOrEqualTo(590));
        Assert.That(status.CostPerHour, Is.EqualTo(0), "prices are not read yet");
    }

    [Test]
    public void StoppedVmHasNoAddress()
    {
        JObject inst = JObject.Parse($$"""
            {
              "name": "vm1",
              "zone": "{{Base}}/zones/us-central1-a",
              "status": "TERMINATED",
              "machineType": "{{Base}}/zones/us-central1-a/machineTypes/g2-standard-8",
              "networkInterfaces": [ { "accessConfigs": [ { "natIP": "34.1.2.3" } ] } ]
            }
            """);
        CloudInstanceStatus status = GoogleComputeProvider.StatusFromInstance(inst, 7801);
        Assert.That(status.Status, Is.EqualTo("terminated"));
        Assert.That(status.PublicUrl, Is.Null);
        Assert.That(status.UptimeSeconds, Is.EqualTo(0));
    }

    [Test]
    public void ExistingVmsAreReusedWhateverTheirState()
    {
        Assert.That(GoogleComputeProvider.CanReuse(null), Is.False);
        Assert.That(GoogleComputeProvider.CanReuse(JObject.Parse("""{"status":"TERMINATED"}""")), Is.True, "a stopped VM is started, not recreated");
        Assert.That(GoogleComputeProvider.CanReuse(JObject.Parse("""{"status":"RUNNING"}""")), Is.True);
    }

    [Test]
    public void StoppedStatesAreRecognised()
    {
        Assert.That(GoogleComputeProvider.IsStopped("TERMINATED"), Is.True);
        Assert.That(GoogleComputeProvider.IsStopped("STOPPED"), Is.True);
        Assert.That(GoogleComputeProvider.IsStopped("SUSPENDED"), Is.True);
        Assert.That(GoogleComputeProvider.IsStopped("RUNNING"), Is.False);
        Assert.That(GoogleComputeProvider.IsStopped(null), Is.False);
    }

    [Test]
    public void ModelDiskAttachesWithoutBeingDeletedWithTheVm()
    {
        GoogleComputeBackend.Settings s = new() { ModelDiskName = "swarmui-models-disk", ModelDiskGb = 200 };
        JObject body = GoogleComputeProvider.BuildInstanceBody(s, "us-central1-a", "vm-one", "CONFIG", "sa@test-project.iam.gserviceaccount.com");
        JObject disk = (JObject)body["disks"].First(d => d["deviceName"]?.ToString() == GoogleStartupScript.ModelDeviceName);
        Assert.That(disk["source"]?.ToString(), Is.EqualTo("zones/us-central1-a/disks/swarmui-models-disk"));
        Assert.That(disk["autoDelete"]?.ToObject<bool>(), Is.False);
        Assert.That(disk["boot"]?.ToObject<bool>(), Is.False);
        Assert.That(MetadataValue(body, GoogleStartupScript.ModelDiskKey), Is.EqualTo(GoogleStartupScript.ModelDeviceName));
        Assert.That(body["disks"].Count(), Is.EqualTo(2), "boot disk plus model disk");
    }

    [Test]
    public void ExistingDiskMustMatchZoneAndRegion()
    {
        Assert.That(GoogleComputeProvider.DiskZoneConflict("d", "us-central1-a", "", "us-central1"), Is.Null, "blank zone follows the disk");
        Assert.That(GoogleComputeProvider.DiskZoneConflict("d", "us-central1-a", "us-central1-a", "us-central1"), Is.Null);
        Assert.That(GoogleComputeProvider.DiskZoneConflict("d", "us-central1-a", "us-central1-b", "us-central1"), Does.Contain("own zone"));
        Assert.That(GoogleComputeProvider.DiskZoneConflict("d", "us-central1-a", "", "europe-west4"), Does.Contain("not in Region"));
    }

    [Test]
    public void NoModelDiskMeansOnlyTheBootDisk()
    {
        JObject body = GoogleComputeProvider.BuildInstanceBody(new GoogleComputeBackend.Settings(), "us-central1-a", "vm-one", "CONFIG", "sa@x");
        Assert.That(body["disks"].Count(), Is.EqualTo(1));
        Assert.That(MetadataValue(body, GoogleStartupScript.ModelDiskKey), Is.Null);
    }

    [Test]
    public void BootScriptMountsAndSeedsTheModelDisk()
    {
        string script = GoogleStartupScript.Script;
        Assert.That(script, Does.Contain(GoogleStartupScript.ModelDiskKey));
        Assert.That(script, Does.Contain("/dev/disk/by-id/google-"));
        Assert.That(script, Does.Contain("mkfs.ext4"));
        Assert.That(script, Does.Contain(".seeded"));
        Assert.That(script, Does.Contain("chown 10001:10001"));
    }

    [Test]
    public void KeepRunningMapsEachInstanceSectionToItsBackendClass()
    {
        Assert.That(CloudBackendsBackend.BackendClassName(CloudBackendsBackend.ProviderByPrefix("GoogleCompute_")), Is.EqualTo(nameof(GoogleComputeBackend)));
        Assert.That(CloudBackendsBackend.BackendClassName(CloudBackendsBackend.ProviderByPrefix("RunPodPods_")), Is.EqualTo("RunPodPodsBackend"));
    }

    [Test]
    public void MissingVmIsNullStatus()
    {
        Assert.That(GoogleComputeProvider.StatusFromInstance(null, 7801), Is.Null);
    }

    [Test]
    public void EveryGoogleCardFieldHasAChildField()
    {
        foreach (FieldInfo field in typeof(CloudBackendsBackend.Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!field.Name.StartsWith("GoogleCompute_", StringComparison.Ordinal) || field.Name == "GoogleCompute_Enabled")
            {
                continue;
            }
            string childName = field.Name["GoogleCompute_".Length..];
            Assert.That(typeof(GoogleComputeBackend.Settings).GetField(childName), Is.Not.Null, $"child settings lack {childName}");
        }
    }

    /// <summary>The value of one instance metadata item, or null if the body has no such key.</summary>
    static string MetadataValue(JObject body, string key)
    {
        foreach (JToken item in body["metadata"]?["items"] ?? new JArray())
        {
            if (item["key"]?.ToString() == key)
            {
                return item["value"]?.ToString();
            }
        }
        return null;
    }
}
