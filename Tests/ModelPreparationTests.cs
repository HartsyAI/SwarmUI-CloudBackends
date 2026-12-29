using System.Net;
using System.Net.Http;
using Hartsy.Extensions.CloudBackends.Core;
using Hartsy.Extensions.CloudBackends.Providers.RunPod;
using Hartsy.Extensions.CloudBackends.WebAPI;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SwarmUI.Accounts;
using SwarmUI.Backends;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Tests;

[TestFixture]
public class ModelPreparationTests
{
    const string Id = "0123456789abcdef0123456789abcdef";
    static readonly PreparationFile Model = new("Diffusion-Models", "family/base.safetensors", new string('a', 64), 4000);
    static readonly PreparationFile Lora = new("LoRA", "portraits/ink.safetensors", new string('b', 64), 200);

    [TestCase(null, 600)]
    [TestCase("invalid", 600)]
    [TestCase("14", 600)]
    [TestCase("15", 15)]
    [TestCase("840", 840)]
    [TestCase("1200", 1200)]
    [TestCase("1201", 600)]
    public void PreparationTimeoutIsBoundedByTheRegistrationLifetime(string configured, int expected)
    {
        Assert.That(WorkerPreparation.ReadPreparationTimeout(configured), Is.EqualTo(TimeSpan.FromSeconds(expected)));
    }

    [Test]
    public void AcceptsOnlyBoundedFileDescriptors()
    {
        Assert.That(PreparationFile.Hex(Id, 32), Is.True);
        Assert.That(PreparationFile.Hex(Id.ToUpperInvariant(), 32), Is.False);
        Assert.That(PreparationFile.Hex(null, 32), Is.False);
        Assert.That(PreparationFile.Parse(new JArray(Model.ToJson(), Lora.ToJson())), Is.EqualTo(new[] { Model, Lora }));
        Assert.That(PreparationFile.Parse(new JArray()), Is.Null);
        Assert.That(PreparationFile.Parse(new JArray(Model.ToJson(), (Model with { Type = "Stable-Diffusion" }).ToJson())), Is.Null);
        Assert.That(PreparationFile.Parse(new JArray(new JValue("a"))), Is.Null);
        Assert.That(PreparationFile.Parse(new JArray((Model with { Size = 64L << 30 }).ToJson(), Lora.ToJson())), Is.Null);
        Assert.That(PreparationFile.Parse(new JArray(Enumerable.Range(1, 33).Select(i => (Lora with { Name = $"{i}.safetensors" }).ToJson()))), Is.Null);
        JObject extra = Model.ToJson();
        extra["url"] = "https://example.invalid/";
        Assert.That(PreparationFile.Parse(new JArray(extra)), Is.Null);
    }

    [TestCase("name", "a/../b.safetensors")]
    [TestCase("name", ".hidden/file.safetensors")]
    [TestCase("name", "/root/base.safetensors")]
    [TestCase("name", "c:\\file.safetensors")]
    [TestCase("name", "https://example.invalid/base.safetensors")]
    [TestCase("name", "name.ckpt")]
    [TestCase("name", "name//x.safetensors")]
    [TestCase("name", "a/ b.safetensors")]
    [TestCase("size", "4000")]
    [TestCase("type", "Other")]
    [TestCase("sha256", "abcd")]
    public void RejectsInvalidFiles(string key, string value)
    {
        JObject item = Model.ToJson();
        item[key] = value;
        Assert.That(PreparationFile.Parse(new JArray(item)), Is.Null);
    }

    [Test]
    public void SessionReuseCannotCancelOrOverwriteTheNextRequest()
    {
        string session = Guid.NewGuid().ToString("N");
        string next = Guid.NewGuid().ToString("N");
        Assert.That(ModelPreparation.Register(session, Id, [Model]), Is.True);
        ModelPreparation first = ModelPreparation.Current(session);
        Assert.That(ModelPreparation.Current("other"), Is.Null);
        Assert.That(ModelPreparation.Register(session, Id, [Model]), Is.True);
        Assert.That(ModelPreparation.Register(session, Id, [Lora]), Is.False);
        Assert.That(ModelPreparation.Register(session, next, [Model]), Is.False);
        Assert.That((string)first.Status()["state"], Is.EqualTo("registered"));
        ModelPreparation.End(session, Id);
        Assert.That(first.Cancel.IsCancellationRequested, Is.True);
        Assert.That(ModelPreparation.Register(session, next, [Lora]), Is.True);
        ModelPreparation.End(session, Id);
        Assert.That(ModelPreparation.Current(session).Id, Is.EqualTo(next));
        ModelPreparation.End(session, next);
        Assert.That(ModelPreparation.Current(session), Is.Null);
    }

    [Test]
    public void OnlyTheNextGenerationCanClaimARegistrationEvenIfCleanupIsLost()
    {
        ModelPreparation preparation = new(Id, [Model], afterRequest: 41);
        Assert.That(preparation.Accepts(40), Is.False);
        Assert.That(preparation.Accepts(41), Is.False);
        Assert.That(preparation.Accepts(44), Is.True);
        Assert.That(preparation.Accepts(44), Is.True);
        Assert.That(preparation.Accepts(45), Is.False);
    }

    [Test]
    public void ColdReservationSurvivesPollingAndThenIdentifiesWhatEachWorkerNeeds()
    {
        ModelPreparation preparation = new(Id, [Model, Lora]);
        preparation.Request();
        Assert.That((string)preparation.Status()["state"], Is.EqualTo("requested"));
        Assert.That(preparation.Status()["missing"], Is.Null);
        preparation.Request([Lora]);
        preparation.Begin();
        Assert.That((string)preparation.Status()["missing"][0], Is.EqualTo(Lora.Sha256));
        preparation.Request([Model, Lora]);
        preparation.Begin();
        preparation.Finish(true);
        Assert.That((string)preparation.Status()["state"], Is.EqualTo("preparing"));
        Assert.That(preparation.Status()["missing"].Values<string>(), Is.EquivalentTo(new[] { Lora.Sha256, Model.Sha256 }));
        preparation.Finish(false);
        Assert.That((string)preparation.Status()["state"], Is.EqualTo("failed"));
    }

    [Test]
    public void OnlyExactAuthorizedMissingFilesQualifyForPreparation()
    {
        (string, string)[] request = [("Stable-Diffusion", "family/base"), ("LoRA", "portraits/ink.safetensors")];
        ConcurrentDictionary<string, List<string>> discovered = new();
        discovered["Stable-Diffusion"] = ["family/base.safetensors"];
        discovered["LoRA"] = ["ink.safetensors"];
        Assert.That(ModelPreparation.Covers(request, discovered, null, false, out _), Is.False);
        Assert.That(ModelPreparation.Covers(request, discovered, [Model], true, out _), Is.False);
        Assert.That(ModelPreparation.Covers(request, discovered, [Lora], true, out PreparationFile[] missing), Is.True);
        Assert.That(missing, Is.EqualTo(new[] { Lora }));
        Assert.That(ModelPreparation.Covers(request, null, [Lora], true, out _), Is.False);
        Assert.That(ModelPreparation.Covers(request, null, [Lora], false, out _), Is.True);
        Assert.That(ModelPreparation.Covers(request, null, [Model, Lora], true, out missing), Is.True);
        Assert.That(missing, Is.EquivalentTo(new[] { Model, Lora }));
        Assert.That(ModelPreparation.Covers([("VAE", "family/base")], null, [Model], true, out _), Is.False);
    }

    [Test]
    public void PlannedFilesOnlyExistOnThePrivateMatcherView()
    {
        OwnerBoundSwarmBackend mirror = new() { Models = new(), BackendData = new BackendHandler.T2IBackendData { ID = 42 } };
        mirror.Models["LoRA"] = ["base.safetensors"];
        BackendHandler.T2IBackendData view = mirror.WithPreparedModels([Model, Lora]);
        Assert.That(view.ID, Is.EqualTo(42));
        Assert.That(view.Backend.Models["Stable-Diffusion"], Does.Contain(Model.Name));
        Assert.That(view.Backend.Models["LoRA"], Does.Contain(Lora.Name));
        Assert.That(mirror.Models.ContainsKey("Stable-Diffusion"), Is.False);
        Assert.That(mirror.Models["LoRA"], Is.EqualTo(new[] { "base.safetensors" }));
    }

    [Test, NonParallelizable]
    public async Task RegisteredBatchCanUseAFullEndpointWithoutOfferingMissingFilesToOtherSessions()
    {
        const string owner = "model-preparation-test";
        if (T2IParamTypes.Model is null)
        {
            T2IParamTypes.RegisterDefaults();
        }
        // Avoid opening Swarm's on-disk session database in this unit test.
        User user = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new() { ID = owner };
        user.CalculatedRole = new("test");
        user.CalculatedRole.Data.PermissionFlags.Add("*");
        Session session = new() { User = user, ID = Guid.NewGuid().ToString("N") };
        JObject response = await CloudBackendsWebAPI.CloudPrepareModels(session, Id, new JObject { ["files"] = new JArray(Model.ToJson(), Lora.ToJson()) });
        if (!ModelPreparation.Enabled(owner))
        {
            Assert.That((string)response["error_id"], Is.EqualTo("preparation_disabled"));
            Assert.That(ModelPreparation.Current(session.ID), Is.Null);
            return;
        }
        Assert.That((bool)response["accepted"], Is.True);
        RunPodServerlessBackend root = new() { OwnerUserId = owner, SettingsRaw = new RunPodServerlessBackend.Settings(), Handler = new() };
        BackendHandler prior = SwarmUI.Core.Program.Backends;
        try
        {
            SwarmUI.Core.Program.Backends = root.Handler;
            Session other = new() { User = user, ID = Guid.NewGuid().ToString("N") };
            JObject status = await CloudBackendsWebAPI.CloudGetStatus(session, preparation_only: true);
            Assert.That((string)status["model_preparation"]["id"], Is.EqualTo(Id));
            Assert.That(status["backends"], Is.Null);
            Assert.That((bool)status["session_worker_starting"], Is.False);
            Assert.That((await CloudBackendsWebAPI.CloudGetStatus(other))["model_preparation"], Is.Null);
            Assert.That((await CloudBackendsWebAPI.CloudGetStatus(other, preparation_only: true))["model_preparation"], Is.Null);
        }
        finally
        {
            SwarmUI.Core.Program.Backends = prior;
        }
        root.BackendData = new() { Backend = root, ID = 1 };
        root.PublishInventory(new() { ["Stable-Diffusion"] = [], ["LoRA"] = [] });
        OwnerBoundSwarmBackend control = new() { BackendData = new() { ID = 2, Parent = root.BackendData } };
        control.BackendData.Backend = control;
        OwnerBoundSwarmBackend mirror = new()
        {
            Parent = control, IsReal = false, LinkedRemoteBackendType = "test", Status = BackendStatus.RUNNING,
            Models = new() { ["Stable-Diffusion"] = [Model.Name], ["LoRA"] = [] }
        };
        mirror.BackendData = new() { ID = 3, Parent = control.BackendData, Backend = mirror };
        control.ControlledNonrealBackends[3] = mirror.BackendData;
        WorkerSlot slot = Slot();
        slot.Child = control.BackendData;
        root.Slots = [slot];
        T2IParamInput input = new(session);
        input.Set(T2IParamTypes.Model, new T2IModel(null, "", "", "family/base"));
        input.Set(T2IParamTypes.Loras, new List<string> { "portraits/ink" });
        ModelPreparation.Bind(input);
        T2IParamInput sibling = input.Clone();
        ModelPreparation.Bind(sibling);
        T2IParamInput next = new(session);
        ModelPreparation.Bind(next);
        Assert.That(ModelPreparation.For(root, sibling), Is.SameAs(ModelPreparation.Current(session.ID)));
        Assert.That(ModelPreparation.For(root, next), Is.Null);
        Assert.That(T2IEngine.BackendMatcherFor(input)(mirror.BackendData), Is.False);
        Assert.That(T2IEngine.BackendMatcherFor(input)(root.BackendData), Is.True);
        Assert.That(T2IEngine.BackendMatcherFor(input.Clone())(root.BackendData), Is.False);
        mirror.Models["LoRA"] = [Lora.Name];
        // A name match cannot prove that this worker has the version registered for this batch.
        Assert.That(T2IEngine.BackendMatcherFor(input)(mirror.BackendData), Is.False);
        Assert.That(T2IEngine.BackendMatcherFor(input)(root.BackendData), Is.True);
        ModelPreparation preparation = ModelPreparation.Current(session.ID);
        Slot().Confirm(preparation, [Model, Lora]);
        Assert.That(T2IEngine.BackendMatcherFor(input)(mirror.BackendData), Is.False);
        slot.Confirm(preparation, [Model, Lora with { Sha256 = new string('c', 64) }]);
        Assert.That(T2IEngine.BackendMatcherFor(input)(mirror.BackendData), Is.False);
        slot.Confirm(preparation, [Model, Lora]);
        Assert.That(T2IEngine.BackendMatcherFor(input)(mirror.BackendData), Is.True);
        Assert.That(T2IEngine.BackendMatcherFor(input)(root.BackendData), Is.False);
        root.PublishInventory(new() { ["Stable-Diffusion"] = [Model.Name], ["LoRA"] = [Lora.Name] });
        OwnerBoundSwarmBackend second = new()
        {
            Parent = control, IsReal = false, LinkedRemoteBackendType = "test", Status = BackendStatus.RUNNING, Models = mirror.Models
        };
        second.BackendData = new() { ID = 4, Parent = control.BackendData, Backend = second };
        control.ControlledNonrealBackends[4] = second.BackendData;
        T2IParamInput unregistered = input.Clone();
        Assert.That(T2IEngine.BackendMatcherFor(unregistered)(second.BackendData), Is.True);
        Assert.That(slot.TryReservePreparation(next), Is.True);
        Assert.That(T2IEngine.BackendMatcherFor(unregistered)(second.BackendData), Is.False);
        Assert.That(T2IEngine.BackendMatcherFor(unregistered)(root.BackendData), Is.True);
        Assert.That(T2IEngine.BackendMatcherFor(input)(mirror.BackendData), Is.False);
        Assert.That(slot.Verified(preparation, input), Is.False);
        slot.Confirm(new ModelPreparation(Guid.NewGuid().ToString("N"), [Model, Lora]), [Model, Lora]);
        slot.ReleasePreparation();
        Assert.That(T2IEngine.BackendMatcherFor(unregistered)(second.BackendData), Is.True);
        Assert.That(T2IEngine.BackendMatcherFor(input)(mirror.BackendData), Is.False);
        await CloudBackendsWebAPI.CloudEndModelPreparation(session, Id);
        Assert.That(T2IEngine.BackendMatcherFor(input)(mirror.BackendData), Is.False);
        Assert.That(T2IEngine.BackendMatcherFor(input)(root.BackendData), Is.False);
    }

    sealed class Gateway(params string[] states) : HttpMessageHandler
    {
        internal readonly List<JObject> Posts = [];
        internal readonly TaskCompletionSource Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal JArray ReportedMissing;
        internal int Cancellations;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.That(request.Headers.Authorization?.ToString(), Is.EqualTo("Bearer worker-lease"));
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(request.RequestUri.ToString(), Does.Not.Contain(Id));
            JObject body = JObject.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            if (request.RequestUri.AbsolutePath == "/worker/cancel-model-preparation")
            {
                Assert.That(JToken.DeepEquals(body, new JObject { ["id"] = Id }), Is.True);
                Cancellations++;
                return new(HttpStatusCode.OK);
            }
            Assert.That(request.RequestUri.AbsolutePath, Is.EqualTo("/worker/prepare-models"));
            Posts.Add(body);
            Pending.TrySetResult();
            JObject response = new() { ["state"] = states[Posts.Count - 1] };
            if (ReportedMissing is not null)
            {
                response["missing"] = ReportedMissing;
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(response.ToString()) };
        }
    }

    static WorkerSlot Slot() => new() { ConnectUrl = "https://worker.invalid/", Worker = new() { Token = "worker-lease" } };

    [Test]
    public async Task PreparationReservesEveryMirrorAndReleasesLateDispatches()
    {
        WorkerSlot slot = Slot();
        T2IParamInput owner = new(null);
        T2IParamInput other = new(null);
        Assert.That(slot.TryReservePreparation(owner), Is.True);
        Assert.That(slot.TryReservePreparation(other), Is.False);
        Assert.That(slot.ReservedForAnother(owner), Is.False);
        Assert.That(slot.ReservedForAnother(other), Is.True);
        Task waiting = slot.WhenReady(default);
        Assert.That(waiting.IsCompleted, Is.False);
        slot.ReleasePreparation();
        await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(slot.ReservedForAnother(other), Is.False);
    }

    [Test]
    public void RequiresAnAuthenticatedEncryptedLeaseBeforeSendingTheBatchId()
    {
        WorkerSlot slot = Slot();
        Assert.That(WorkerPreparation.Supported(slot), Is.True);
        slot.ConnectUrl = "http://worker.invalid";
        Assert.That(WorkerPreparation.Supported(slot), Is.False);
        slot = Slot();
        slot.Worker.Token = null;
        Assert.That(WorkerPreparation.Supported(slot), Is.False);
        slot = Slot();
        slot.Removing = true;
        Assert.That(WorkerPreparation.Supported(slot), Is.False);
    }

    [Test]
    public async Task PollsOneWorkerWithTheSameFilesUntilTheActualListingMatches()
    {
        Gateway gateway = new("pending", "ready");
        using HttpClient client = new(gateway);
        WorkerSlot slot = Slot();
        ModelPreparation preparation = new(Id, [Model, Lora]);
        int refreshed = 0;
        await WorkerPreparation.RunAsync(client, slot, preparation, [Model, Lora], [Lora], _ => Task.FromResult(++refreshed == 1), default, 1);
        Assert.That(gateway.Posts, Has.Count.EqualTo(2));
        Assert.That(JToken.DeepEquals(gateway.Posts[0], gateway.Posts[1]), Is.True);
        Assert.That(JToken.DeepEquals(gateway.Posts[0]["files"], new JArray(Model.ToJson(), Lora.ToJson())), Is.True);
        Assert.That(preparation.Status()["missing"].Values<string>(), Is.EqualTo(new[] { Lora.Sha256 }));
        Assert.That((string)gateway.Posts[0]["id"], Is.EqualTo(Id));
        Assert.That(gateway.Cancellations, Is.Zero);
        Assert.That(refreshed, Is.EqualTo(1));
        Assert.That(slot.HasTemporaryModels, Is.True);
        Assert.That((string)preparation.Status()["state"], Is.EqualTo("ready"));
    }

    [TestCase("failed")]
    [TestCase("ready")]
    public void AFailureOrStillMissingFileCannotResumeGeneration(string state)
    {
        Gateway gateway = new(state);
        using HttpClient client = new(gateway);
        ModelPreparation preparation = new(Id, [Model]);
        Assert.ThrowsAsync<SwarmReadableErrorException>(() => WorkerPreparation.RunAsync(client, Slot(), preparation, [Model], [], _ => Task.FromResult(false), default, 1));
        Assert.That(preparation.Status()["missing"].Values<string>(), Is.Empty);
        Assert.That(JToken.DeepEquals(gateway.Posts[0]["files"], new JArray(Model.ToJson())), Is.True);
        Assert.That(gateway.Cancellations, Is.EqualTo(1));
        Assert.That((string)preparation.Status()["state"], Is.EqualTo("failed"));
    }

    [Test]
    public async Task AStalePositiveListingCanOnlyAddMissingDigestsFromTheSelectedFiles()
    {
        PreparationFile unused = new("VAE", "unused.safetensors", new string('d', 64), 100);
        Gateway gateway = new("pending", "ready") { ReportedMissing = new JArray(Model.Sha256, unused.Sha256, new string('f', 64)) };
        using HttpClient client = new(gateway);
        ModelPreparation preparation = new(Id, [Model, Lora, unused]);
        await WorkerPreparation.RunAsync(client, Slot(), preparation, [Model, Lora], [Lora], _ => Task.FromResult(true), default, 1);
        Assert.That(preparation.Status()["missing"].Values<string>(), Is.EquivalentTo(new[] { Lora.Sha256, Model.Sha256 }));
    }

    [Test]
    public async Task EndingTheBatchCancelsTheActiveWaitOnTheSameLease()
    {
        string session = Guid.NewGuid().ToString("N");
        ModelPreparation.Register(session, Id, [Model]);
        Gateway gateway = new("pending");
        using HttpClient client = new(gateway);
        Task running = WorkerPreparation.RunAsync(client, Slot(), ModelPreparation.Current(session), [Model], [Model], _ => Task.FromResult(true), default, 60000);
        await gateway.Pending.Task.WaitAsync(TimeSpan.FromSeconds(2));
        ModelPreparation.End(session, Id);
        Assert.CatchAsync<OperationCanceledException>(async () => await running.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.That(gateway.Cancellations, Is.EqualTo(1));
        Assert.That(gateway.Posts, Has.Count.EqualTo(1));
    }
}
