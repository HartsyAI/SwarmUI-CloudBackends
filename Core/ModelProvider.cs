using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Resolves exact model identities and grants a worker temporary access to the selected files.</summary>
internal sealed class ModelProvider
{
    const int MaxBytes = 64 * 1024;
    readonly HttpClient client;
    readonly string address;
    readonly AuthenticationHeaderValue authorization;

    // Reuse the gateway's connection pool. It neither follows redirects nor accepts cookies.
    internal static ModelProvider Configured { get; } = Create(WorkerPreparation.Client,
        Environment.GetEnvironmentVariable("SWARM_CLOUD_MODEL_PROVIDER_URL"),
        Environment.GetEnvironmentVariable("SWARM_CLOUD_MODEL_PROVIDER_TOKEN"));

    ModelProvider(HttpClient client, string address, string token)
    {
        this.client = client;
        this.address = address;
        authorization = new("Bearer", token);
    }

    internal static ModelProvider Create(HttpClient client, string url, string token)
    {
        if (url is null || url.Length > 4096 || !Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || !uri.IsWellFormedOriginalString()
            || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0 || uri.Port == 0 || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.GetLeftPart(UriPartial.Authority).Contains('@')
            || string.IsNullOrEmpty(token) || token.Length > 4096 || token.Any(c => c is < '!' or > '~'))
        {
            return null;
        }
        return new(client, uri.AbsoluteUri.TrimEnd('/'), token);
    }

    static SwarmReadableErrorException InvalidFiles() => new("The model provider could not verify the requested files.");

    static PreparationFile[] ParseManifest(JArray manifest)
    {
        PreparationFile[] files = PreparationFile.Parse(manifest) ?? throw InvalidFiles();
        if (files.GroupBy(f => f.Sha256).Any(group => group.Select(f => f.Size).Distinct().Count() > 1))
        {
            throw InvalidFiles();
        }
        return files;
    }

    /// <summary>Validate the request with the same limits as a complete manifest. Placeholders for missing hints
    /// are used only for local validation and never sent to the provider or the worker.</summary>
    static PreparationFile[] ValidateRequest(JArray files)
    {
        if (files is null || files.Count is < 1 or > 32)
        {
            throw InvalidFiles();
        }
        JArray complete = [];
        foreach (JToken item in files)
        {
            if (item is not JObject file || file.Count > 4 || file["name"]?.Type != JTokenType.String || file["type"]?.Type != JTokenType.String
                || (file["size"] is JToken size && size.Type != JTokenType.Integer) || (file["sha256"] is JToken hash && hash.Type != JTokenType.String)
                || file.Properties().Any(p => p.Name is not ("name" or "type" or "sha256" or "size")))
            {
                throw InvalidFiles();
            }
            string name = (string)file["name"];
            complete.Add(new JObject
            {
                ["type"] = file["type"],
                ["name"] = name.EndsWith(".safetensors", StringComparison.Ordinal) ? name : $"{name}.safetensors",
                ["size"] = file["size"] ?? 1L,
                ["sha256"] = file["sha256"] ?? new string('0', 64)
            });
        }
        return PreparationFile.Parse(complete) ?? throw InvalidFiles();
    }

    internal async Task<PreparationFile[]> ResolveAsync(JArray files, CancellationToken cancel)
    {
        PreparationFile[] expected = ValidateRequest(files);
        // Keep the supplied hints immutable while awaiting the provider's reply.
        files = (JArray)files.DeepClone();
        JObject result = await PostAsync("resolve", new JObject { ["files"] = files }, cancel).ConfigureAwait(false);
        PreparationFile[] resolved = ParseManifest(result["files"] as JArray);
        if (resolved.Length != expected.Length)
        {
            throw InvalidFiles();
        }
        // The provider may reorder the response or identify a checkpoint as a diffusion model.
        for (int i = 0; i < expected.Length; i++)
        {
            PreparationFile offer = expected[i];
            PreparationFile match = resolved.FirstOrDefault(f => f.Subtype == offer.Subtype && f.Name == offer.Name);
            if (match is null || (files[i]["sha256"] is not null && offer.Sha256 != match.Sha256)
                || (files[i]["size"] is not null && offer.Size != match.Size))
            {
                throw InvalidFiles();
            }
            expected[i] = match;
        }
        return expected;
    }

    internal async Task StartAsync(string id, PreparationFile[] files, CancellationToken cancel)
    {
        if (!PreparationFile.Hex(id, 32) || files is null || files.Length is < 1 or > 32 || files.Any(f => f is null))
        {
            throw InvalidFiles();
        }
        JArray manifest = new(files.Select(f => f.ToJson()));
        ParseManifest(manifest);
        JObject result = await PostAsync("start", new JObject { ["id"] = id, ["files"] = manifest }, cancel);
        if (result["accepted"]?.Type != JTokenType.Boolean || !(bool)result["accepted"])
        {
            throw new SwarmReadableErrorException("The model provider declined the transfer.");
        }
    }

    internal async Task ReleaseAsync(string id)
    {
        if (PreparationFile.Hex(id, 32))
        {
            try
            {
                await PostAsync("release", new JObject { ["id"] = id }, CancellationToken.None);
            }
            catch (SwarmReadableErrorException)
            {
                Logs.Debug("[CloudBackends] Model provider release was not confirmed.");
            }
        }
    }

    async Task<JObject> PostAsync(string operation, JObject body, CancellationToken cancel)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(operation == "release" ? 5 : 15));
        try
        {
            cancel.ThrowIfCancellationRequested();
            string json = body.ToString(Formatting.None);
            if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
            {
                throw InvalidFiles();
            }
            using HttpRequestMessage request = new(HttpMethod.Post, $"{address}/{operation}");
            request.Headers.Authorization = authorization;
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (operation == "release")
            {
                return null;
            }
            // Enforce the same limit on chunked responses and responses with a declared content length.
            if (response.Content.Headers.ContentLength > MaxBytes)
            {
                throw InvalidFiles();
            }
            using Stream stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            byte[] bytes = new byte[MaxBytes + 1];
            int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: deadline.Token).ConfigureAwait(false);
            if (count > MaxBytes)
            {
                throw InvalidFiles();
            }
            return JObject.Parse(new UTF8Encoding(false, true).GetString(bytes, 0, count), new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        }
        catch (Exception)
        {
            // Never surface provider URLs, response bodies, credentials or transfer IDs in a Swarm error.
            cancel.ThrowIfCancellationRequested();
            throw new SwarmReadableErrorException($"The model provider did not complete the {operation} request.");
        }
    }
}
