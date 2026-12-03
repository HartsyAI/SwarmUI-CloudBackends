using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>What a registry said about an image tag.</summary>
public enum ImageTagStatus
{
    /// <summary>The tag exists in a public Docker Hub repository.</summary>
    Exists,

    /// <summary>A public Docker Hub repository answered that the tag does not exist.</summary>
    Missing,

    /// <summary>Not known: a private image, another registry, an image given by digest, Docker Hub unreachable or slow. Never a reason to stop anything.</summary>
    NotChecked
}

/// <summary>Asks Docker Hub whether a public image tag exists, so a typo or a tag that was never released is reported before a worker is requested for it.
/// Only a definite answer from a public repository counts: Docker Hub answers 401 for a private repository and for one that does not exist, and both are "not checked".</summary>
public static class ImageRegistry
{
    /// <summary>Longest the whole check may take. A registry that is slow is treated as unreachable.</summary>
    public static TimeSpan Timeout = TimeSpan.FromSeconds(8);

    /// <summary>How long a tag that exists is remembered, so validating or starting repeatedly asks once.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    /// <summary>How long a missing tag is remembered. Short, because someone who has just fixed or pushed the tag retries at once.</summary>
    public static readonly TimeSpan MissingCacheFor = TimeSpan.FromSeconds(30);

    /// <summary>Remembered answers by image, with when they were learned. Only definite answers are kept.</summary>
    static readonly ConcurrentDictionary<string, (ImageTagStatus Status, DateTime At)> Cache = new();

    /// <summary>Forgets every remembered answer.</summary>
    public static void ClearCache()
    {
        Cache.Clear();
    }

    /// <summary>Splits an image reference into its Docker Hub repository and tag. False for anything that cannot be a public Docker Hub tag: another registry, a digest, or an empty or malformed reference.</summary>
    /// <param name="image">The reference, such as <c>kalebbroo/swarmui-worker-runpod:2.0.0-comfyui</c>. A missing tag means <c>latest</c>.</param>
    /// <param name="repository">The repository path, such as <c>kalebbroo/swarmui-worker-runpod</c>; a bare name gets <c>library/</c>.</param>
    /// <param name="tag">The tag.</param>
    public static bool TryParse(string image, out string repository, out string tag)
    {
        repository = null;
        tag = null;
        string reference = image?.Trim() ?? "";
        if (reference.Length == 0 || reference.Contains('@') || reference.Any(char.IsWhiteSpace))
        {
            return false;
        }
        foreach (string host in new[] { "docker.io/", "index.docker.io/", "registry-1.docker.io/" })
        {
            if (reference.StartsWith(host, StringComparison.OrdinalIgnoreCase))
            {
                reference = reference[host.Length..];
                break;
            }
        }
        int slash = reference.IndexOf('/');
        if (slash >= 0)
        {
            string first = reference[..slash];
            if (first.Contains('.') || first.Contains(':') || first.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        int colon = reference.LastIndexOf(':');
        string name = colon > reference.LastIndexOf('/') ? reference[..colon] : reference;
        tag = colon > reference.LastIndexOf('/') ? reference[(colon + 1)..] : "latest";
        if (name.Length == 0 || tag.Length == 0 || name.StartsWith('/') || name.EndsWith('/') || name.Contains("//"))
        {
            return false;
        }
        repository = name.Contains('/') ? name.ToLowerInvariant() : $"library/{name.ToLowerInvariant()}";
        return true;
    }

    /// <summary>Whether the image's tag exists on Docker Hub. Any failure is <see cref="ImageTagStatus.NotChecked"/>; the only exception is the caller cancelling, which is passed on.</summary>
    /// <param name="http">The client to use.</param>
    /// <param name="image">The image reference.</param>
    /// <param name="cancel">Cancels the check, which then throws <see cref="OperationCanceledException"/>. The check's own time limit is not a cancellation: it reports not checked.</param>
    public static async Task<ImageTagStatus> CheckAsync(HttpClient http, string image, CancellationToken cancel)
    {
        if (!TryParse(image, out string repository, out string tag))
        {
            return ImageTagStatus.NotChecked;
        }
        string key = $"{repository}:{tag}";
        if (Cache.TryGetValue(key, out (ImageTagStatus Status, DateTime At) known) && DateTime.UtcNow - known.At < (known.Status == ImageTagStatus.Missing ? MissingCacheFor : CacheFor))
        {
            return known.Status;
        }
        ImageTagStatus status;
        try
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(Timeout);
            status = await AskAsync(http, repository, tag, limit.Token);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancel.IsCancellationRequested))
        {
            // The check's own time limit ran out, the registry was unreachable, or its answer was unreadable: all unknown, none a reason to stop.
            return ImageTagStatus.NotChecked;
        }
        if (status != ImageTagStatus.NotChecked)
        {
            Cache[key] = (status, DateTime.UtcNow);
        }
        return status;
    }

    /// <summary>The message for an image whose tag a public Docker Hub repository says does not exist.</summary>
    /// <param name="image">The image reference.</param>
    /// <param name="provider">The provider that would start a worker from it, such as RunPod.</param>
    public static string MissingMessage(string image, string provider)
    {
        return $"The image '{image}' was not found on Docker Hub, so {provider} cannot start a worker from it. Check the tag for a typo. Released worker images are listed under kalebbroo/swarmui-worker-runpod and kalebbroo/swarmui-worker-vast on Docker Hub.";
    }

    /// <summary>Stops with a readable error when the image's tag is known not to exist. Anything not known (a private image, another registry, Docker Hub unreachable) lets the start go on.</summary>
    /// <param name="http">The client to use.</param>
    /// <param name="image">The image reference.</param>
    /// <param name="provider">The provider that would start a worker from it.</param>
    /// <param name="cancel">Cancels the check.</param>
    public static async Task ThrowIfMissingAsync(HttpClient http, string image, string provider, CancellationToken cancel)
    {
        if (await CheckAsync(http, image, cancel) == ImageTagStatus.Missing)
        {
            throw new SwarmUI.Utils.SwarmReadableErrorException(MissingMessage(image, provider));
        }
    }

    /// <summary>Gets an anonymous pull token for the repository, then asks for the tag's manifest. 200 means the tag exists, 404 means a public repository has no such tag, anything else is not known.</summary>
    static async Task<ImageTagStatus> AskAsync(HttpClient http, string repository, string tag, CancellationToken cancel)
    {
        using HttpRequestMessage tokenRequest = new(HttpMethod.Get, $"https://auth.docker.io/token?service=registry.docker.io&scope=repository:{repository}:pull");
        using HttpResponseMessage tokenResponse = await http.SendAsync(tokenRequest, cancel);
        if (!tokenResponse.IsSuccessStatusCode)
        {
            return ImageTagStatus.NotChecked;
        }
        string token = JObject.Parse(await tokenResponse.Content.ReadAsStringAsync(cancel))["token"]?.ToString();
        if (string.IsNullOrWhiteSpace(token))
        {
            return ImageTagStatus.NotChecked;
        }
        using HttpRequestMessage manifestRequest = new(HttpMethod.Head, $"https://registry-1.docker.io/v2/{repository}/manifests/{Uri.EscapeDataString(tag)}");
        manifestRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        foreach (string type in new[] { "application/vnd.oci.image.index.v1+json", "application/vnd.docker.distribution.manifest.list.v2+json", "application/vnd.oci.image.manifest.v1+json", "application/vnd.docker.distribution.manifest.v2+json" })
        {
            manifestRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(type));
        }
        using HttpResponseMessage manifestResponse = await http.SendAsync(manifestRequest, cancel);
        return manifestResponse.StatusCode switch
        {
            HttpStatusCode.OK => ImageTagStatus.Exists,
            HttpStatusCode.NotFound => ImageTagStatus.Missing,
            _ => ImageTagStatus.NotChecked
        };
    }
}
