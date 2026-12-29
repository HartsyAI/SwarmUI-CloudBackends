using System.Runtime.CompilerServices;
using Hartsy.Extensions.CloudBackends.Providers.RunPod;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Backends;
using SwarmUI.Text2Image;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>One verified file expected in a worker's cache. Swarm lists diffusion models and checkpoints together.</summary>
internal sealed record PreparationFile(string Type, string Name, string Sha256, long Size)
{
    internal string Subtype => Type == "Diffusion-Models" ? "Stable-Diffusion" : Type;

    internal bool Matches(string type, string name) => Subtype == type && (Name == name || Name == $"{name}.safetensors");

    internal JObject ToJson() => new() { ["type"] = Type, ["name"] = Name, ["sha256"] = Sha256, ["size"] = Size };

    internal static bool Hex(string value, int length) => value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static PreparationFile[] Parse(JArray items)
    {
        if (items is null || items.Count is < 1 or > 32)
        {
            return null;
        }
        long remaining = 64L << 30;
        HashSet<(string, string)> destinations = [];
        List<PreparationFile> files = [];
        foreach (JToken item in items)
        {
            if (item is not JObject obj || obj.Count != 4 || obj["type"]?.Type != JTokenType.String || obj["name"]?.Type != JTokenType.String
                || obj["sha256"]?.Type != JTokenType.String || obj["size"]?.Type != JTokenType.Integer || !long.TryParse(obj["size"].ToString(), out long size)
                || size <= 0 || size > remaining)
            {
                return null;
            }
            PreparationFile file = new((string)obj["type"], (string)obj["name"], (string)obj["sha256"], size);
            if (file.Type is not ("Stable-Diffusion" or "Diffusion-Models" or "LoRA" or "VAE") || !Hex(file.Sha256, 64)
                || Encoding.UTF8.GetByteCount(file.Name) > 1024 || file.Name.Any(c => char.IsControl(c) || c is '\\' or ':')
                || !file.Name.EndsWith(".safetensors", StringComparison.Ordinal) || file.Name.Count(c => c == '/') >= 20
                || file.Name.Split('/').Any(s => Encoding.UTF8.GetByteCount(s) is 0 or > 255 || s.StartsWith('.') || s.Trim() != s)
                || !destinations.Add((file.Subtype, file.Name)))
            {
                return null;
            }
            files.Add(file);
            remaining -= size;
        }
        return [.. files];
    }
}

/// <summary>A service can register one batch per session. Bind the input once, so an old request never inherits a newer registration.</summary>
internal sealed class ModelPreparation(string id, PreparationFile[] files, long afterRequest = 0)
{
    static readonly string ServiceUser = Environment.GetEnvironmentVariable("SWARM_CLOUD_MODEL_PREPARATION_USER")?.Trim();
    static readonly ConcurrentDictionary<string, ModelPreparation> Sessions = new();
    static readonly ConditionalWeakTable<T2IParamInput, ModelPreparation> Inputs = new();

    internal readonly string Id = id;
    internal readonly PreparationFile[] Files = files;
    readonly CancellationTokenSource lifetime = new();
    internal CancellationToken Cancel => lifetime.Token;
    readonly object sync = new();
    readonly HashSet<string> requested = [];
    readonly ConditionalWeakTable<SwarmSwarmBackend, PreparationFile[]> verified = new();
    bool haveListing;
    long boundRequest;
    int pending;
    string state = "registered";

    internal static bool Enabled(string owner) => !string.IsNullOrWhiteSpace(ServiceUser) && ServiceUser == owner;
    internal static bool Enabled(CloudBackendBase backend) => backend is RunPodServerlessBackend && Enabled(backend.OwnerUserId);
    internal static bool Allowed(Session session) => Enabled(session?.User?.UserID)
        && session.User.HasPermission(CloudBackends.PermCloudStatus) && session.User.HasPermission(CloudBackends.PermUseRunPodServerless);

    internal static ModelPreparation Current(string session) => session is null ? null : Sessions.GetValueOrDefault(session);

    internal static bool Register(string session, string id, PreparationFile[] files, long afterRequest = 0)
    {
        ModelPreparation entry = new(id, files, afterRequest);
        if (!Sessions.TryAdd(session, entry))
        {
            ModelPreparation existing = Current(session);
            return existing?.Id == id && existing.Files.SequenceEqual(files);
        }
        entry.lifetime.Token.Register(() => Sessions.TryRemove(new KeyValuePair<string, ModelPreparation>(session, entry)));
        entry.lifetime.CancelAfter(TimeSpan.FromMinutes(20));
        return true;
    }

    internal static void End(string session, string id)
    {
        ModelPreparation entry = Current(session);
        if (entry?.Id == id)
        {
            entry.lifetime.Cancel();
        }
    }

    // Swarm assigns the ID before it clones the input for each image. Older queued batches and
    // a second generation after a lost cleanup request must never borrow this authorization.
    internal bool Accepts(long request)
    {
        if (request <= afterRequest || Cancel.IsCancellationRequested)
        {
            return false;
        }
        long previous = Interlocked.CompareExchange(ref boundRequest, request, 0);
        return previous == 0 || previous == request;
    }

    internal static void Bind(T2IParamInput input)
    {
        if (Allowed(input.SourceSession) && Current(input.SourceSession.ID) is ModelPreparation entry && entry.Accepts(input.UserRequestId))
        {
            Inputs.GetValue(input, _ => entry);
        }
    }

    internal static ModelPreparation For(CloudBackendBase backend, T2IParamInput input) =>
        Enabled(backend) && Inputs.TryGetValue(input, out ModelPreparation entry) && Allowed(input.SourceSession) ? entry : null;

    internal PreparationFile[] Selected(T2IParamInput input)
    {
        (string Type, string Name)[] selected = [.. Required(input)];
        return [.. Files.Where(f => selected.Any(m => f.Matches(m.Type, m.Name)))];
    }

    // Inventory is name-only. A successful gateway verification is scoped to this batch and this one worker lease.
    internal void Confirm(SwarmSwarmBackend worker, PreparationFile[] files) => verified.AddOrUpdate(worker, files);

    internal bool Verified(SwarmSwarmBackend worker, T2IParamInput input)
    {
        verified.TryGetValue(worker, out PreparationFile[] confirmed);
        return Selected(input).All(file => confirmed?.Contains(file) == true);
    }

    internal JObject Status()
    {
        lock (sync)
        {
            JObject result = new() { ["id"] = Id, ["state"] = state };
            if (haveListing)
            {
                result["missing"] = new JArray(requested);
            }
            return result;
        }
    }

    // A reservation may complete between two polls. Keep the request visible until the caller explicitly ends the batch.
    internal void Request(PreparationFile[] missing = null)
    {
        lock (sync)
        {
            if (state == "failed")
            {
                return;
            }
            if (missing is not null)
            {
                haveListing = true;
                requested.UnionWith(missing.Select(f => f.Sha256));
            }
            state = pending == 0 ? "requested" : "preparing";
        }
    }

    internal void Begin()
    {
        lock (sync)
        {
            pending++;
            if (state != "failed")
            {
                state = "preparing";
            }
        }
    }

    internal void Finish(bool success)
    {
        lock (sync)
        {
            pending--;
            if (!success)
            {
                state = "failed";
            }
            else if (pending == 0 && state != "failed")
            {
                state = "ready";
            }
        }
    }

    internal static IEnumerable<(string Type, string Name)> Required(T2IParamInput input)
    {
        if (input.TryGet(T2IParamTypes.Model, out T2IModel model))
        {
            yield return ("Stable-Diffusion", model.Name);
        }
        if (input.TryGet(T2IParamTypes.RefinerModel, out T2IModel refiner))
        {
            yield return ("Stable-Diffusion", refiner.Name);
        }
        if (input.TryGet(T2IParamTypes.VAE, out T2IModel vae))
        {
            yield return ("VAE", vae.Name);
        }
        if (input.TryGet(T2IParamTypes.Loras, out List<string> loras))
        {
            foreach (string lora in loras)
            {
                yield return ("LoRA", lora);
            }
        }
    }

    // Core tests Models before IsValidForThisBackend. Defer only these three types on the opted-in parent,
    // and check them here against real inventory plus the files authorized for this input alone.
    internal static bool Covers(IEnumerable<(string Type, string Name)> required, ConcurrentDictionary<string, List<string>> inventory,
        PreparationFile[] offered, bool requireAll, out PreparationFile[] missing)
    {
        HashSet<PreparationFile> needed = [];
        missing = [];
        foreach ((string type, string name) in required)
        {
            if (string.Equals(name, "(none)", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            List<string> names = inventory?.GetValueOrDefault(type);
            if (names is not null && (names.Contains(name) || names.Contains($"{name}.safetensors")))
            {
                continue;
            }
            PreparationFile file = offered?.FirstOrDefault(f => f.Matches(type, name));
            if (file is not null)
            {
                needed.Add(file);
            }
            else if (names is not null || requireAll)
            {
                return false;
            }
        }
        missing = [.. needed];
        return true;
    }
}
