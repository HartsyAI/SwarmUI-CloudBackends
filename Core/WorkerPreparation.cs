using System.Net.Http;
using System.Net.Http.Headers;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Polls the authenticated worker gateway while the caller holds a normal generation claim.</summary>
internal static class WorkerPreparation
{
    internal static async Task RunAsync(HttpClient client, WorkerSlot slot, ModelPreparation preparation, PreparationFile[] missing,
        Func<CancellationToken, Task<bool>> refreshAndMatch, CancellationToken cancel, int pollMs = 1000)
    {
        if (string.IsNullOrWhiteSpace(slot.Worker.Token) || slot.Removing)
        {
            throw new SwarmReadableErrorException("The worker cannot prepare models for this lease.");
        }
        string url = $"{slot.ConnectUrl.TrimEnd('/')}/worker/prepare-models";
        string body = new JObject { ["id"] = preparation.Id, ["files"] = new JArray(missing.Select(file => file.ToJson())) }.ToString(Newtonsoft.Json.Formatting.None);
        HttpRequestMessage Request(bool stop = false)
        {
            HttpRequestMessage request = stop ? new(HttpMethod.Delete, $"{url}/{preparation.Id}") : new(HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", slot.Worker.Token);
            if (!stop)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }
            return request;
        }

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel, preparation.Cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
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
