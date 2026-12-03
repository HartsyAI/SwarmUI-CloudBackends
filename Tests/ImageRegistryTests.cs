using System.Net;
using System.Net.Http;
using Hartsy.Extensions.CloudBackends.Core;
using Hartsy.Extensions.CloudBackends.Providers.RunPod;
using Hartsy.Extensions.CloudBackends.Providers.VastAI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Tests;

/// <summary>A registry stand-in: answers each request from a function and records the URLs it was asked for.</summary>
/// <param name="respond">Builds the answer for a request. May throw to act as an unreachable registry.</param>
class StubRegistry(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    /// <summary>Every URL asked for, in order.</summary>
    public readonly List<string> Requests = [];

    /// <inheritdoc/>
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add($"{request.Method} {request.RequestUri}");
        return respond(request, cancellationToken);
    }

    /// <summary>A public repository: the token is granted, and the manifest answer is the given status.</summary>
    public static StubRegistry Public(HttpStatusCode manifestStatus)
    {
        return new((request, _) => Task.FromResult(request.RequestUri.Host == "auth.docker.io"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"token\":\"abc\"}") }
            : new HttpResponseMessage(manifestStatus)));
    }
}

/// <summary>Whether a worker image's tag exists on Docker Hub, and what is reported when that cannot be known.</summary>
[TestFixture]
public class ImageRegistryTests
{
    /// <summary>The timeout restored after a test that shortens it.</summary>
    TimeSpan savedTimeout;

    [SetUp]
    public void SetUp()
    {
        ImageRegistry.ClearCache();
        savedTimeout = ImageRegistry.Timeout;
    }

    [TearDown]
    public void TearDown()
    {
        ImageRegistry.Timeout = savedTimeout;
        ImageRegistry.ClearCache();
    }

    [TestCase("kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", "kalebbroo/swarmui-worker-runpod", "2.0.0-comfyui")]
    [TestCase("kalebbroo/swarmui-worker-runpod", "kalebbroo/swarmui-worker-runpod", "latest")]
    [TestCase("docker.io/kalebbroo/swarmui-worker-vast:1.0.0-comfyui", "kalebbroo/swarmui-worker-vast", "1.0.0-comfyui")]
    [TestCase("ubuntu:24.04", "library/ubuntu", "24.04")]
    [TestCase(" Kalebbroo/Swarmui-Worker-Runpod:Edge-comfyui ", "kalebbroo/swarmui-worker-runpod", "Edge-comfyui")]
    public void ParsesDockerHubReferences(string image, string repository, string tag)
    {
        Assert.That(ImageRegistry.TryParse(image, out string parsedRepository, out string parsedTag), Is.True);
        Assert.That(parsedRepository, Is.EqualTo(repository));
        Assert.That(parsedTag, Is.EqualTo(tag));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    [TestCase("ghcr.io/hartsy/worker:1.0.0")]
    [TestCase("registry.example.com:5000/worker:1.0.0")]
    [TestCase("localhost/worker:1")]
    [TestCase("kalebbroo/swarmui-worker-runpod@sha256:0123456789abcdef")]
    [TestCase("kalebbroo/swarmui worker:1")]
    [TestCase("kalebbroo/swarmui-worker-runpod:")]
    [TestCase("/swarmui-worker-runpod:1")]
    public void LeavesWhatIsNotAPublicDockerHubTagUnchecked(string image)
    {
        Assert.That(ImageRegistry.TryParse(image, out _, out _), Is.False);
    }

    [Test]
    public async Task ATagThatExistsIsFound()
    {
        StubRegistry registry = StubRegistry.Public(HttpStatusCode.OK);
        Assert.That(await ImageRegistry.CheckAsync(new HttpClient(registry), "kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", default), Is.EqualTo(ImageTagStatus.Exists));
        Assert.That(registry.Requests[0], Does.Contain("scope=repository:kalebbroo/swarmui-worker-runpod:pull"));
        Assert.That(registry.Requests[1], Is.EqualTo("HEAD https://registry-1.docker.io/v2/kalebbroo/swarmui-worker-runpod/manifests/2.0.0-comfyui"));
    }

    [Test]
    public async Task ATagThatIsMissingFromAPublicRepositoryIsReportedMissing()
    {
        Assert.That(await ImageRegistry.CheckAsync(new HttpClient(StubRegistry.Public(HttpStatusCode.NotFound)), "kalebbroo/swarmui-worker-runpod:9.9.9-comfyui", default), Is.EqualTo(ImageTagStatus.Missing));
    }

    [Test]
    public async Task APrivateOrUnknownRepositoryIsNotChecked()
    {
        // Docker Hub answers 401 for a private repository and for one that does not exist.
        Assert.That(await ImageRegistry.CheckAsync(new HttpClient(StubRegistry.Public(HttpStatusCode.Unauthorized)), "someone/private-image:1", default), Is.EqualTo(ImageTagStatus.NotChecked));
        Assert.That(await ImageRegistry.CheckAsync(new HttpClient(StubRegistry.Public(HttpStatusCode.Forbidden)), "someone/private-image:2", default), Is.EqualTo(ImageTagStatus.NotChecked));
        Assert.That(await ImageRegistry.CheckAsync(new HttpClient(StubRegistry.Public(HttpStatusCode.TooManyRequests)), "someone/private-image:3", default), Is.EqualTo(ImageTagStatus.NotChecked));
    }

    [Test]
    public async Task AnotherRegistryOrADigestIsNeverAskedAbout()
    {
        StubRegistry registry = StubRegistry.Public(HttpStatusCode.NotFound);
        HttpClient http = new(registry);
        Assert.That(await ImageRegistry.CheckAsync(http, "ghcr.io/hartsy/worker:1.0.0", default), Is.EqualTo(ImageTagStatus.NotChecked));
        Assert.That(await ImageRegistry.CheckAsync(http, "kalebbroo/swarmui-worker-runpod@sha256:abc", default), Is.EqualTo(ImageTagStatus.NotChecked));
        Assert.That(registry.Requests, Is.Empty);
    }

    [Test]
    public async Task ADockerHubOutageIsNotChecked()
    {
        StubRegistry unreachable = new((_, _) => throw new HttpRequestException("connection refused"));
        Assert.That(await ImageRegistry.CheckAsync(new HttpClient(unreachable), "kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", default), Is.EqualTo(ImageTagStatus.NotChecked));
        StubRegistry tokenDown = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        Assert.That(await ImageRegistry.CheckAsync(new HttpClient(tokenDown), "kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", default), Is.EqualTo(ImageTagStatus.NotChecked));
        StubRegistry garbage = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>not json</html>") }));
        Assert.That(await ImageRegistry.CheckAsync(new HttpClient(garbage), "kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", default), Is.EqualTo(ImageTagStatus.NotChecked));
    }

    [Test]
    public async Task ASlowRegistryIsNotCheckedAfterTheTimeLimit()
    {
        ImageRegistry.Timeout = TimeSpan.FromMilliseconds(150);
        StubRegistry slow = new(async (_, cancel) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancel);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        DateTime start = DateTime.UtcNow;
        Assert.That(await ImageRegistry.CheckAsync(new HttpClient(slow), "kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", default), Is.EqualTo(ImageTagStatus.NotChecked));
        Assert.That(DateTime.UtcNow - start, Is.LessThan(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public void ACallerWhoCancelsStillSeesTheCancellation()
    {
        StubRegistry slow = new(async (_, cancel) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancel);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using CancellationTokenSource cancel = new(TimeSpan.FromMilliseconds(100));
        Assert.That(async () => await ImageRegistry.CheckAsync(new HttpClient(slow), "kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", cancel.Token), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task AnAnswerIsRemembered()
    {
        StubRegistry registry = StubRegistry.Public(HttpStatusCode.NotFound);
        HttpClient http = new(registry);
        Assert.That(await ImageRegistry.CheckAsync(http, "kalebbroo/swarmui-worker-runpod:9.9.9", default), Is.EqualTo(ImageTagStatus.Missing));
        Assert.That(await ImageRegistry.CheckAsync(http, "kalebbroo/swarmui-worker-runpod:9.9.9", default), Is.EqualTo(ImageTagStatus.Missing));
        Assert.That(registry.Requests, Has.Count.EqualTo(2), "one token request and one manifest request, for two checks");
    }

    [Test]
    public async Task AnAnswerThatCouldNotBeReadIsAskedAgainNextTime()
    {
        int attempts = 0;
        StubRegistry flaky = new((_, _) =>
        {
            attempts++;
            throw new HttpRequestException("connection reset");
        });
        HttpClient http = new(flaky);
        await ImageRegistry.CheckAsync(http, "kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", default);
        await ImageRegistry.CheckAsync(http, "kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", default);
        Assert.That(attempts, Is.EqualTo(2));
    }

    [Test]
    public async Task StartingStopsOnlyOnADefiniteMissingTag()
    {
        Assert.That(async () => await ImageRegistry.ThrowIfMissingAsync(new HttpClient(StubRegistry.Public(HttpStatusCode.NotFound)), "kalebbroo/swarmui-worker-runpod:9.9.9", "RunPod", default),
            Throws.TypeOf<SwarmReadableErrorException>().With.Message.Contains("kalebbroo/swarmui-worker-runpod:9.9.9").And.Message.Contains("not found on Docker Hub"));
        await ImageRegistry.ThrowIfMissingAsync(new HttpClient(StubRegistry.Public(HttpStatusCode.OK)), "kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", "RunPod", default);
        await ImageRegistry.ThrowIfMissingAsync(new HttpClient(StubRegistry.Public(HttpStatusCode.Unauthorized)), "someone/private:1", "RunPod", default);
        await ImageRegistry.ThrowIfMissingAsync(new HttpClient(new StubRegistry((_, _) => throw new HttpRequestException("down"))), "kalebbroo/swarmui-worker-runpod:2.0.1-comfyui", "RunPod", default);
    }

    [TestCase("kalebbroo/swarmui-worker-runpod:2.0.0-comfyui", false)]
    [TestCase("kalebbroo/swarmui-worker-runpod:2.0-comfyui", false)]
    [TestCase("kalebbroo/swarmui-worker-runpod:latest", true)]
    [TestCase("kalebbroo/swarmui-worker-runpod", true)]
    [TestCase("kalebbroo/swarmui-worker-runpod:edge-comfyui", true)]
    [TestCase("kalebbroo/swarmui-worker-runpod:EDGE-hartsyinference", true)]
    [TestCase("kalebbroo/swarmui-worker-runpod:pr-14-comfyui", true)]
    [TestCase("kalebbroo/swarmui-worker-runpod:rc-2.0.0-comfyui", true)]
    [TestCase("registry.example.com:5000/worker", true)]
    [TestCase("registry.example.com:5000/worker:1.0.0", false)]
    [TestCase("kalebbroo/swarmui-worker-runpod@sha256:0123", false)]
    [TestCase("", false)]
    public void KnowsWhichTagsMoveUnderYou(string image, bool unpinned)
    {
        Assert.That(CloudBackendTypes.IsUnpinned(image), Is.EqualTo(unpinned));
    }
}

/// <summary>What a worker reports about its models, in plain words.</summary>
[TestFixture]
public class WorkerStateTests
{
    [Test]
    public void SaysNothingWhenTheModelsAreFine()
    {
        Assert.That(WorkerState.DescribeModels(JObject.Parse("{\"status\":\"ready\",\"root\":\"/runpod-volume/Models\",\"files\":9,\"hidden_baked_files\":0,\"detail\":\"\"}")), Is.Null);
        Assert.That(WorkerState.DescribeModels(null), Is.Null);
        Assert.That(WorkerState.DescribeModels(new JValue("ready")), Is.Null);
        Assert.That(WorkerState.DescribeModels(new JObject()), Is.Null);
    }

    [Test]
    public void AnOddHiddenFileCountNeverFailsALease()
    {
        Assert.That(WorkerState.DescribeModels(JObject.Parse("{\"status\":\"ready\",\"hidden_baked_files\":null}")), Is.Null);
        Assert.That(WorkerState.DescribeModels(JObject.Parse("{\"status\":\"ready\",\"hidden_baked_files\":\"many\"}")), Is.Null);
    }

    [Test]
    public void ExplainsAnEmptyModelFolder()
    {
        string notice = WorkerState.DescribeModels(JObject.Parse("{\"status\":\"empty\",\"root\":\"/runpod-volume/Models\",\"files\":0}"));
        Assert.That(notice, Does.Contain("/runpod-volume/Models").And.Contain("no model files"));
    }

    [Test]
    public void ExplainsAMissingVolume()
    {
        Assert.That(WorkerState.DescribeModels(JObject.Parse("{\"status\":\"no_model_root\"}")), Does.Contain("no volume").And.Contain("Attach your network volume"));
    }

    [Test]
    public void ExplainsAVolumeTheWorkerCouldNotUse()
    {
        string notice = WorkerState.DescribeModels(JObject.Parse("{\"status\":\"failed\",\"detail\":\"No Models folder under /mnt/vol\"}"));
        Assert.That(notice, Does.Contain("No Models folder under /mnt/vol").And.Contain("models in its image"));
    }

    [Test]
    public void SaysWhenBakedModelsAreHiddenByAVolume()
    {
        string notice = WorkerState.DescribeModels(JObject.Parse("{\"status\":\"ready\",\"files\":4,\"hidden_baked_files\":3}"));
        Assert.That(notice, Does.Contain("3 model file(s)").And.Contain("hidden"));
    }

    [Test]
    public void BothProvidersCarryTheNoticeOntoTheWorker()
    {
        JObject models = JObject.Parse("{\"status\":\"empty\",\"root\":\"/runpod-volume/Models\"}");
        CloudWorkerInfo runpod = RunPodServerlessProvider.ToWorker("job1", new JObject
        {
            ["success"] = true, ["public_url"] = "https://abc-7801.proxy.runpod.net", ["token"] = "tok", ["worker_id"] = "abc", ["protocol"] = 2, ["models"] = models
        });
        Assert.That(runpod.ModelNotice, Does.Contain("no model files"));
        CloudWorkerInfo vast = new();
        VastAIProvider.ApplyLease(vast, new JObject
        {
            ["success"] = true, ["public_url"] = "https://1.2.3.4:40001", ["token"] = "tok", ["worker_id"] = "42", ["protocol"] = 2, ["models"] = models
        });
        Assert.That(vast.ModelNotice, Does.Contain("no model files"));
        // A worker from before this field existed reports none, which is not an error.
        CloudWorkerInfo older = RunPodServerlessProvider.ToWorker("job2", new JObject
        {
            ["success"] = true, ["public_url"] = "https://abc-7801.proxy.runpod.net", ["token"] = "tok", ["worker_id"] = "abc", ["protocol"] = 2
        });
        Assert.That(older.ModelNotice, Is.Null);
    }
}
