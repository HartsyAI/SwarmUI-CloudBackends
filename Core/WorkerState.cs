using Newtonsoft.Json.Linq;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Reads the state a Hartsy worker reports in its lease reply (the <c>models</c> object, the same from every provider's worker) and says in plain words what a user should know about it.</summary>
public static class WorkerState
{
    /// <summary>Describes a worker's models state when something is off, or null when it is fine or the worker reported none.
    /// The states are <c>ready</c>, <c>empty</c> (the model folder holds no model files), <c>no_model_root</c> (no volume found and none baked in) and <c>failed</c> (the configured volume could not be used).</summary>
    /// <param name="models">The <c>models</c> object from the lease reply, or null.</param>
    public static string DescribeModels(JToken models)
    {
        if (models is not JObject state)
        {
            return null;
        }
        string status = state["status"]?.ToString() ?? "";
        string root = state["root"]?.ToString() ?? "";
        string detail = state["detail"]?.ToString() ?? "";
        int hidden = state["hidden_baked_files"] is JValue { Type: JTokenType.Integer } count ? count.Value<int>() : 0;
        switch (status)
        {
            case "empty":
                return $"The worker's model folder{(root.Length > 0 ? $" ({root})" : "")} holds no model files, so there is nothing to generate with. Put your models on the network volume, under a Models folder.";
            case "no_model_root":
                return "The worker found no volume with models and its image has none baked in. Attach your network volume to the endpoint, or use an image with a model baked in.";
            case "failed":
                return $"The worker could not use the volume it was given{(detail.Length > 0 ? $": {detail}" : "")}. It is using the models in its image instead.";
            case "ready" when hidden > 0:
                return $"The worker is using the models on your volume, so the {hidden} model file(s) baked into its image are hidden.";
            default:
                return null;
        }
    }
}
