using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using Hartsy.Extensions.CloudBackends.Core;
using Hartsy.Extensions.CloudBackends.Providers.RunPod;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SwarmUI.Accounts;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Tests;

[TestFixture, NonParallelizable]
public class NativeDownloadsTests
{
    const string Owner = "model-preparation-test";
    readonly CloudBackendsBackend card = new() { SettingsRaw = new CloudBackendsBackend.Settings { RunPodServerless_Enabled = true } };
    readonly RunPodServerlessBackend backend = new() { OwnerUserId = Owner, SettingsRaw = new RunPodServerlessBackend.Settings(), Handler = new() };
    readonly PreparationFile checkpoint = new("Stable-Diffusion", "family/base.safetensors", new string('a', 64), 200);
    readonly PreparationFile lora = new("LoRA", "ink.safetensors", new string('b', 64), 100);
    readonly List<string> operations = [];
    ModelProvider provider;
    HttpClient client;

    [OneTimeSetUp]
    public void Setup()
    {
        if (T2IParamTypes.Model is null)
        {
            T2IParamTypes.RegisterDefaults();
        }
        CloudBackendTypes.Init();
        NativeDownloads.Register();
        card.BackendData = new() { ID = 23, Backend = card };
        backend.PublishInventory(new() { ["Stable-Diffusion"] = [], ["LoRA"] = [] });
        client = new(new StubRegistry((req, _) =>
        {
            string operation = req.RequestUri.Segments.Last();
            operations.Add(operation);
            JObject body = operation == "resolve"
                ? new() { ["files"] = new JArray(checkpoint.ToJson(), lora.ToJson()) }
                : new() { ["accepted"] = false };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToString()) });
        }));
        provider = ModelProvider.Create(client, "https://models.example/v1", "test-only");
    }

    [OneTimeTearDown]
    public void Cleanup()
    {
        client.Dispose();
        T2IParamInput.LateSpecialParameterHandlers.Remove(NativeDownloads.Capture);
    }

    static T2IParamInput Input(string owner = Owner)
    {
        User user = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        user.Data = new() { ID = owner };
        user.CalculatedRole = new("test");
        user.CalculatedRole.Data.PermissionFlags.Add("*");
        T2IParamInput input = new(new Session { ID = Guid.NewGuid().ToString("N"), User = user });
        input.Set(T2IParamTypes.Model, new T2IModel(null, "", "", "family/base"));
        input.Set(T2IParamTypes.Loras, new List<string> { "ink", "ink.safetensors" });
        return input;
    }

    [Test]
    public void SelectionUsesTypedNamesAndDeduplicatesWeights()
    {
        JArray files = NativeDownloads.Selection(Input());
        Assert.That(files.Count, Is.EqualTo(2));
        Assert.That((string)files[0]["name"], Is.EqualTo(checkpoint.Name));
        Assert.That((string)files[1]["type"], Is.EqualTo("LoRA"));
        Assert.That((string)files[1]["name"], Is.EqualTo(lora.Name));
    }

    [Test]
    public void OnlyExplicitConsentCanBindAnImageAndTheServiceKeepsPriority()
    {
        if (ModelProvider.Configured is null || !ModelPreparation.Enabled(Owner))
        {
            Assert.That(NativeDownloads.Toggle, Is.Null);
            return;
        }
        operations.Clear();
        T2IRegisteredParam<bool> toggle = NativeDownloads.Toggle;
        Assert.That(toggle.Type.ID, Is.EqualTo("downloadmissingmodels"));
        T2IParamInput off = Input();
        NativeDownloads.Capture(off);
        off.Set(toggle, true); // Simulate a prompt tag.
        NativeDownloads.Bind(off, [card], provider);
        Assert.That(off.Contains(toggle), Is.False);
        Assert.That(ModelPreparation.HasPlan(off), Is.False);

        T2IParamInput other = Input("another-user");
        other.Set(toggle, true);
        NativeDownloads.Capture(other);
        NativeDownloads.Bind(other, [card], provider);
        Assert.That(ModelPreparation.HasPlan(other), Is.False);

        T2IParamInput registered = Input();
        string id = Guid.NewGuid().ToString("N");
        ModelPreparation.Register(registered.SourceSession.ID, id, [checkpoint]);
        registered.Set(toggle, true);
        NativeDownloads.Capture(registered);
        ModelPreparation.Bind(registered);
        NativeDownloads.Bind(registered, [card], provider);
        Assert.That(ModelPreparation.For(backend, registered)?.Id, Is.EqualTo(id));
        ModelPreparation.End(registered.SourceSession.ID, id);
        Assert.That(operations, Is.Empty);

        T2IParamInput on = Input();
        on.Set(toggle, true);
        on.Set(T2IParamTypes.BackendType, "cloud_backends");
        on.Set(T2IParamTypes.ExactBackendID, "23");
        NativeDownloads.Capture(on);
        NativeDownloads.Bind(on, [card], provider);
        NativeDownloads.Bind(on, [card], provider);
        Assert.That(on.Get(T2IParamTypes.BackendType), Is.EqualTo(CloudBackendTypes.RunPodServerless.ID));
        Assert.That(on.Contains(toggle), Is.False);
        Assert.That(ModelPreparation.For(backend, on)?.Files, Is.EqualTo(new[] { checkpoint, lora }));
        Assert.That(ModelPreparation.Current(on.SourceSession.ID), Is.Null);
        Assert.That(ModelPreparation.For(backend, on.Clone()), Is.Null);
        Assert.That(backend.InventoryAllows(on), Is.True);
        Assert.That(operations, Is.EqualTo(new[] { "resolve" }));
        Assert.ThrowsAsync<SwarmReadableErrorException>(() => backend.Generate(on));
        Assert.That(operations, Is.EqualTo(new[] { "resolve", "start", "release" }));
        Assert.That(backend.Slots, Is.Empty);
        NativeDownloads.RestoreRoute(on);
        Assert.That(on.Get(T2IParamTypes.BackendType), Is.EqualTo("cloud_backends"));
    }
}
