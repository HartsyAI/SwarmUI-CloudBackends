using System.IO;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>One image's explicit consent, separate from service registrations and the worker inventory.</summary>
internal sealed class NativeDownloads(bool enabled)
{
    static readonly ConditionalWeakTable<T2IParamInput, NativeDownloads> Choices = new();
    internal static T2IRegisteredParam<bool> Toggle;
    readonly bool optedIn = enabled;
    bool attempted, unresolved, routed;

    internal static void Register()
    {
        if (ModelProvider.Configured is null || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SWARM_CLOUD_MODEL_PREPARATION_USER")))
        {
            return;
        }
        Toggle = T2IParamTypes.Register<bool>(new("Download Missing Models",
            "Let RunPod Serverless fetch missing checkpoints, LoRAs and VAEs from the configured model provider. Downloads can take several minutes and use paid GPU time.",
            "false", IgnoreIf: "false", Group: T2IParamTypes.GroupSwarmInternal, OrderPriority: -8, IsAdvanced: true,
            Permission: CloudBackends.PermUseRunPodServerless, DoNotSave: true, HideFromMetadata: true, Nonreusable: true, DoNotPreview: true));
        T2IParamInput.LateSpecialParameterHandlers.Insert(0, Capture);
    }

    // Capture before prompt tags run, including a negative decision on a redirected input.
    internal static void Capture(T2IParamInput input)
    {
        Choices.GetValue(input, key => new(key.Get(Toggle, false)));
        input.Remove(Toggle);
    }

    internal static bool Unresolved(T2IParamInput input) => Choices.TryGetValue(input, out NativeDownloads choice) && choice.unresolved;

    internal static void Bind(T2IParamInput input, CloudBackendsBackend[] parents, ModelProvider provider)
    {
        if (Toggle is null)
        {
            return;
        }
        input.Remove(Toggle);
        if (!Choices.TryGetValue(input, out NativeDownloads choice) || !choice.optedIn || choice.attempted
            || !ModelPreparation.Allowed(input.SourceSession) || ModelPreparation.HasPlan(input))
        {
            return;
        }
        string target = input.Get(T2IParamTypes.BackendType, "Any");
        CloudBackendsBackend.ProviderDef def = CloudBackendsBackend.ProviderByPrefix("RunPodServerless_");
        bool card = target.Equals("cloud_backends", StringComparison.OrdinalIgnoreCase);
        bool specific = input.TryGet(T2IParamTypes.ExactBackendID, out string id);
        if ((!card && !target.Equals("Any", StringComparison.OrdinalIgnoreCase) && target != def.Type().ID)
            || !parents.Any(p => p.IsProviderEnabled(def) && (!specific || id == p.BackendData.ID.ToString()
                || p.GetChildFor(input.SourceSession.User.UserID, def)?.BackendData.ID.ToString() == id)))
        {
            return;
        }
        if (card)
        {
            // The public card is a placeholder. Only its RunPod child can prepare models.
            input.Set(T2IParamTypes.BackendType, def.Type().ID);
            choice.routed = true;
        }
        input.RefusalReasons = [.. input.RefusalReasons];
        choice.Resolve(input, provider);
    }

    internal static void RestoreRoute(T2IParamInput input)
    {
        if (Choices.TryGetValue(input, out NativeDownloads choice) && choice.routed)
        {
            input.Set(T2IParamTypes.BackendType, "cloud_backends");
        }
    }

    // PreGenerate is synchronous. Resolve once here, never in the scheduler's repeated matcher calls.
    void Resolve(T2IParamInput input, ModelProvider provider)
    {
        attempted = true;
        unresolved = true;
        try
        {
            JArray selection = Selection(input);
            if (selection.Count != 0)
            {
                PreparationFile[] verified = provider.ResolveAsync(selection, input.InterruptToken).GetAwaiter().GetResult();
                ModelPreparation.BindNative(input, verified, provider);
                unresolved = !ModelPreparation.HasPlan(input);
            }
        }
        catch (Exception ex) when (ex is SwarmReadableErrorException or IOException or UnauthorizedAccessException)
        {
            // A provider outage must leave local and already equipped backends usable.
            Logs.Debug("[CloudBackends] The model provider could not verify the selection.");
        }
    }

    internal static JArray Selection(T2IParamInput input)
    {
        JArray result = [];
        HashSet<(string, string)> seen = [];
        foreach ((string type, string selected) in ModelPreparation.Required(input))
        {
            if (string.Equals(selected, "(none)", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string name = selected.EndsWith(".safetensors", StringComparison.Ordinal) ? selected : $"{selected}.safetensors";
            if (!seen.Add((type, name)))
            {
                continue;
            }
            if (!input.SourceSession.User.IsAllowedModel(name) || seen.Count > 32)
            {
                return [];
            }
            JObject file = new() { ["type"] = type, ["name"] = name };
            if (Program.T2IModelSets.TryGetValue(type, out T2IModelHandler handler) && handler.Models.TryGetValue(name, out T2IModel model))
            {
                if (model.OtherPaths.Count > 0)
                {
                    return [];
                }
                if (!string.IsNullOrEmpty(model.RawFilePath))
                {
                    file["size"] = new FileInfo(model.RawFilePath).Length;
                }
                // Swarm's 0x-prefixed tensor hash excludes the header. Only compare whole-file digests.
                string hash = model.Metadata?.Hash?.ToLowerInvariant();
                if (PreparationFile.Hex(hash, 64))
                {
                    file["sha256"] = hash;
                }
            }
            result.Add(file);
        }
        return result;
    }
}
