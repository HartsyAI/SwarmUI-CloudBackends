using System.Net;
using System.Net.Http;
using Hartsy.Extensions.CloudBackends.Core;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Tests;

[TestFixture]
public class ModelProviderTests
{
    const string Url = "https://host.example/api/swarm/model-provider";
    const string Token = "provider-test-token";
    const string Id = "0123456789abcdef0123456789abcdef";
    static readonly PreparationFile Base = new("Diffusion-Models", "family/base.safetensors", new string('a', 64), 4096);
    static readonly PreparationFile Lora = new("LoRA", "ink.safetensors", new string('b', 64), 256);

    static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    static string Resolved(params PreparationFile[] files) => new JObject { ["files"] = new JArray(files.Select(f => f.ToJson())) }.ToString();

    [TestCase(null, Token)]
    [TestCase("", Token)]
    [TestCase("http://host.example/models", Token)]
    [TestCase("https://user:pass@host.example/models", Token)]
    [TestCase("https://host.example/models?key=value", Token)]
    [TestCase("https://host.example/models#part", Token)]
    [TestCase("https://host.example:0/models", Token)]
    [TestCase(Url, null)]
    [TestCase(Url, "")]
    [TestCase(Url, "two words")]
    [TestCase(Url, "one\r\ntwo")]
    public void InvalidConfigurationLeavesProviderDisabled(string url, string token)
    {
        using HttpClient client = new(new StubRegistry((_, _) => throw new InvalidOperationException()));
        Assert.That(ModelProvider.Create(client, url, token), Is.Null);
    }

    [Test]
    public async Task ResolvesTypedNamesInOriginalOrderAndGrantsOnlyTheMissingFile()
    {
        List<JObject> bodies = [];
        List<string> headers = [];
        StubRegistry server = new(async (request, cancel) =>
        {
            headers.Add(request.Headers.Authorization?.ToString());
            bodies.Add(JObject.Parse(await request.Content.ReadAsStringAsync(cancel)));
            return bodies.Count switch
            {
                1 => Reply(Resolved(Lora, Base)),
                2 => Reply("{\"accepted\":true}"),
                _ => new HttpResponseMessage(HttpStatusCode.NoContent)
            };
        });
        using HttpClient client = new(server);
        ModelProvider provider = ModelProvider.Create(client, $"{Url}/", Token);
        JArray request = new(new JObject { ["type"] = "Stable-Diffusion", ["name"] = "family/base" }, Lora.ToJson());
        PreparationFile[] files = await provider.ResolveAsync(request, default);
        Assert.That(files, Is.EqualTo(new[] { Base, Lora }));
        await provider.StartAsync(Id, [files[1]], default);
        await provider.ReleaseAsync(Id);
        Assert.That(server.Requests, Is.EqualTo(new[] { $"POST {Url}/resolve", $"POST {Url}/start", $"POST {Url}/release" }));
        Assert.That(headers, Is.All.EqualTo($"Bearer {Token}"));
        Assert.That(JToken.DeepEquals(bodies[0], new JObject { ["files"] = request }), Is.True);
        Assert.That(JToken.DeepEquals(bodies[1], new JObject { ["id"] = Id, ["files"] = new JArray(Lora.ToJson()) }), Is.True);
        Assert.That(JToken.DeepEquals(bodies[2], new JObject { ["id"] = Id }), Is.True);
    }

    [Test]
    public async Task AllowsTheReverseCheckpointAliasAndIndependentHints()
    {
        PreparationFile checkpoint = Base with { Type = "Stable-Diffusion" };
        using HttpClient client = new(new StubRegistry((_, _) => Task.FromResult(Reply(Resolved(checkpoint, Lora)))));
        JObject hashOnly = Base.ToJson();
        hashOnly.Remove("size");
        JObject sizeOnly = Lora.ToJson();
        sizeOnly.Remove("sha256");
        ModelProvider provider = ModelProvider.Create(client, Url, Token);
        Assert.That(await provider.ResolveAsync(new JArray(hashOnly, sizeOnly), default), Is.EqualTo(new[] { checkpoint, Lora }));
    }

    [Test]
    public void RejectsMissingExtraConflictingOrUnverifiedFiles()
    {
        JArray request = new(Base.ToJson(), Lora.ToJson());
        foreach (string response in new[]
        {
            Resolved(Base),
            Resolved(Base, Lora, Lora with { Name = "extra.safetensors" }),
            Resolved(Base, Base with { Type = "Stable-Diffusion" }),
            Resolved(Base, Lora with { Type = "VAE" }),
            Resolved(Base with { Name = "base.safetensors" }, Lora),
            Resolved(Base, Lora with { Name = "Ink.safetensors" }),
            Resolved(Base, Lora with { Sha256 = new string('d', 64) }),
            Resolved(Base, Lora with { Size = 257 }),
            Resolved(Base, Lora with { Sha256 = "missing" }),
            "{\"files\":[], \"files\":" + request + "}",
            "{\"files\":false}",
            "not JSON"
        })
        {
            using HttpClient client = new(new StubRegistry((_, _) => Task.FromResult(Reply(response))));
            ModelProvider provider = ModelProvider.Create(client, Url, Token);
            Assert.ThrowsAsync<SwarmReadableErrorException>(() => provider.ResolveAsync(request, default));
        }
    }

    [Test]
    public void InvalidOffersAndGrantsNeverReachProvider()
    {
        StubRegistry server = new((_, _) => throw new InvalidOperationException());
        using HttpClient client = new(server);
        ModelProvider provider = ModelProvider.Create(client, Url, Token);
        JObject extra = Base.ToJson();
        extra["url"] = "https://example.invalid";
        foreach (JArray request in new[]
        {
            new JArray(), new JArray(extra), new JArray(Base.ToJson(), Base.ToJson()),
            new JArray((Base with { Name = "../base.safetensors" }).ToJson()),
            new JArray((Base with { Sha256 = "invalid" }).ToJson()),
            new JArray((Base with { Size = 0 }).ToJson())
        })
        {
            Assert.ThrowsAsync<SwarmReadableErrorException>(() => provider.ResolveAsync(request, default));
        }
        Assert.ThrowsAsync<SwarmReadableErrorException>(() => provider.StartAsync("bad-id", [Lora], default));
        Assert.ThrowsAsync<SwarmReadableErrorException>(() => provider.StartAsync(Id, [], default));
        Assert.ThrowsAsync<SwarmReadableErrorException>(() => provider.StartAsync(Id, [Base, Lora with { Sha256 = Base.Sha256 }], default));
        Assert.That(server.Requests, Is.Empty);
    }

    [Test]
    public void ProviderCannotAssignDifferentLengthsToOneDigest()
    {
        JObject lora = Lora.ToJson();
        lora.Remove("sha256");
        string response = Resolved(Base, Lora with { Sha256 = Base.Sha256 });
        using HttpClient client = new(new StubRegistry((_, _) => Task.FromResult(Reply(response))));
        ModelProvider provider = ModelProvider.Create(client, Url, Token);
        Assert.ThrowsAsync<SwarmReadableErrorException>(() => provider.ResolveAsync(new JArray(Base.ToJson(), lora), default));
    }

    [Test]
    public void HttpFailureDoesNotAcceptAClaimOrExposeTheResponse()
    {
        StubRegistry server = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("https://other.example/") },
            Content = new StringContent($"{{\"accepted\":true,\"detail\":\"{Token}\"}}")
        }));
        using HttpClient client = new(server);
        SwarmReadableErrorException error = Assert.ThrowsAsync<SwarmReadableErrorException>(() => ModelProvider.Create(client, Url, Token).StartAsync(Id, [Base], default));
        Assert.That(error.ToString(), Does.Not.Contain(Token));
        Assert.That(server.Requests, Has.Count.EqualTo(1));
    }

    [TestCase("{}")]
    [TestCase("{\"accepted\":false}")]
    [TestCase("{\"accepted\":\"true\"}")]
    [TestCase("{\"accepted\":true,\"accepted\":true}")]
    public void RequiresExplicitApproval(string body)
    {
        using HttpClient client = new(new StubRegistry((_, _) => Task.FromResult(Reply(body))));
        Assert.ThrowsAsync<SwarmReadableErrorException>(() => ModelProvider.Create(client, Url, Token).StartAsync(Id, [Lora], default));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void BoundsResponsesWithOrWithoutContentLength(bool declared)
    {
        HttpResponseMessage response = Reply(Resolved(Base) + new string(' ', 65536));
        if (!declared)
        {
            response.Content.Headers.ContentLength = null;
        }
        using HttpClient client = new(new StubRegistry((_, _) => Task.FromResult(response)));
        Assert.ThrowsAsync<SwarmReadableErrorException>(() => ModelProvider.Create(client, Url, Token).ResolveAsync(new JArray(Base.ToJson()), default));
    }

    [Test]
    public async Task NeverIncludesProviderDetailsInErrorsAndReleaseIsBestEffort()
    {
        StubRegistry server = new((_, _) => throw new HttpRequestException($"{Url} {Token} {Id}"));
        using HttpClient client = new(server);
        ModelProvider provider = ModelProvider.Create(client, Url, Token);
        SwarmReadableErrorException error = Assert.ThrowsAsync<SwarmReadableErrorException>(() => provider.StartAsync(Id, [Base], default));
        Assert.That(error.ToString(), Does.Not.Contain(Token).And.Not.Contain(Id).And.Not.Contain(Url));
        await provider.ReleaseAsync(Id);
        Assert.That(server.Requests, Has.Count.EqualTo(2));
    }

    [Test]
    public void CallerCancellationSurvivesTheProviderBoundary()
    {
        using CancellationTokenSource cancelled = new();
        using HttpClient client = new(new StubRegistry((_, token) =>
        {
            cancelled.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        }));
        ModelProvider provider = ModelProvider.Create(client, Url, Token);
        Assert.CatchAsync<OperationCanceledException>(() => provider.ResolveAsync(new JArray(Base.ToJson()), cancelled.Token));
    }
}
