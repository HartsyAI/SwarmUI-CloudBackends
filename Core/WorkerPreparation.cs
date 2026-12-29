using System.Net.Http;
using System.Net.Http.Headers;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Polls the authenticated worker gateway while the caller holds a normal generation claim.</summary>
internal static class WorkerPreparation
{
    static readonly TimeSpan PreparationTimeout = ReadPreparationTimeout(Environment.GetEnvironmentVariable("SWARMUI_PREPARE_TIMEOUT"));

    // The worker reads this setting independently. The session and caller can still cancel earlier.
    internal static TimeSpan ReadPreparationTimeout(string raw) => int.TryParse(raw, out int seconds) && seconds is >= 15 and <= 1200
        ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromMinutes(10);

    // A redirect must never forward the batch ID to another origin.
    internal static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10), AllowAutoRedirect = false, UseCookies = false
    });

    internal static bool Supported(WorkerSlot slot) => !slot.Removing && !string.IsNullOrWhiteSpace(slot.Worker.Token)
        && Uri.TryCreate(slot.ConnectUrl, UriKind.Absolute, out Uri uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    internal static async Task RunAsync(HttpClient client, WorkerSlot slot, ModelPreparation preparation, PreparationFile[] files, PreparationFile[] missing,
        Func<CancellationToken, Task<bool>> refreshAndMatch, CancellationToken cancel, int pollMs = 1000)
    {
        if (!Supported(slot))
        {
            throw new SwarmReadableErrorException("The worker cannot prepare models for this lease.");
        }
        string gateway = $"{slot.ConnectUrl.TrimEnd('/')}/worker";
        string body = new JObject { ["id"] = preparation.Id, ["files"] = new JArray(files.Select(file => file.ToJson())) }.ToString(Newtonsoft.Json.Formatting.None);
        HttpRequestMessage Request(bool stop = false)
        {
            // The batch ID can authorize a short-lived file transfer. Keep it out of URLs and access logs.
            HttpRequestMessage request = new(HttpMethod.Post, stop ? $"{gateway}/cancel-model-preparation" : $"{gateway}/prepare-models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", slot.Worker.Token);
            string payload = stop ? new JObject { ["id"] = preparation.Id }.ToString(Newtonsoft.Json.Formatting.None) : body;
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            return request;
        }

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel, preparation.Cancel);
        timeout.CancelAfter(PreparationTimeout);
        slot.HasTemporaryModels = true;
        preparation.Request(missing);
        preparation.Begin();
        bool success = false;
        try
        {
            while (!slot.Removing)
            {
                timeout.Token.ThrowIfCancellationRequested();
                using HttpResponseMessage response = await HttpRetry.SendAsync(client, () => Request(), "[CloudBackends] Model preparation", timeout.Token);
                response.EnsureSuccessStatusCode();
                JObject result = JObject.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                if ((string)result["state"] == "ready")
                {
                    if (!await refreshAndMatch(timeout.Token) || slot.Removing)
                    {
                        throw new SwarmReadableErrorException("The worker still cannot run this request after preparing the models.");
                    }
                    timeout.Token.ThrowIfCancellationRequested();
                    success = true;
                    return;
                }
                if ((string)result["state"] != "pending")
                {
                    break;
                }
                // A file can disappear after Swarm indexed it. Only accept misses from this request's approved descriptor set.
                if (result["missing"] is JArray observed && observed.Count > 0)
                {
                    HashSet<string> digests = [.. observed.Where(value => value.Type == JTokenType.String).Values<string>()];
                    preparation.Request([.. files.Where(file => digests.Contains(file.Sha256))]);
                }
                await Task.Delay(pollMs, timeout.Token);
            }
            throw new SwarmReadableErrorException("The worker could not prepare the requested models.");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested && !preparation.Cancel.IsCancellationRequested)
        {
            throw new SwarmReadableErrorException("The worker did not finish preparing the models in time.");
        }
        catch (Exception ex) when (ex is HttpRequestException or Newtonsoft.Json.JsonException)
        {
            throw new SwarmReadableErrorException("The worker did not accept the model preparation request.");
        }
        finally
        {
            preparation.Finish(success);
            if (!success)
            {
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(5));
                using HttpRequestMessage stop = Request(true);
                try
                {
                    using HttpResponseMessage stopped = await client.SendAsync(stop, cleanup.Token);
                    stopped.EnsureSuccessStatusCode();
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    Logs.Debug("[CloudBackends] Worker model preparation cancellation was not confirmed.");
                }
            }
        }
    }
}
