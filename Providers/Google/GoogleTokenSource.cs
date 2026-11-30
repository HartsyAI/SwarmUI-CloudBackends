using System.Net.Http;
using Hartsy.Extensions.CloudBackends.Core;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary>Trades a service account key for short-lived Google access tokens: signs a JWT with the key, posts it to the token endpoint, and caches the result until shortly before it expires.</summary>
public class GoogleTokenSource
{
    /// <summary>One shared token source per key, so every provider and request for a key reuses its cached token.</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, GoogleTokenSource> Shared = new();

    /// <summary>OAuth scope for Compute Engine, Cloud Run and Cloud Billing calls.</summary>
    public const string Scope = "https://www.googleapis.com/auth/cloud-platform";

    /// <summary>Lifetime requested for each token, in seconds. Google allows up to one hour.</summary>
    public const int TokenLifetimeSeconds = 3600;

    /// <summary>A cached token is refreshed this long before it expires.</summary>
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    /// <summary>Key file this source signs with.</summary>
    readonly GoogleCredentials Credentials;

    /// <summary>Client used to post the token request.</summary>
    readonly HttpClient Http;

    /// <summary>Serializes refreshes so concurrent calls share one token request.</summary>
    readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Cached access token, or null before the first refresh.</summary>
    string CachedToken;

    /// <summary>When <see cref="CachedToken"/> stops being valid.</summary>
    DateTimeOffset CachedExpiry;

    /// <summary>Creates a token source for one key file.</summary>
    /// <param name="credentials">Parsed service account key.</param>
    /// <param name="http">HTTP client for the token request.</param>
    public GoogleTokenSource(GoogleCredentials credentials, HttpClient http)
    {
        Credentials = credentials;
        Http = http;
    }

    /// <summary>Returns a valid access token, refreshing it first when needed. Throws a readable error if the key is rejected or Google cannot be reached.</summary>
    /// <param name="cancel">Cancels the wait or the token request.</param>
    public async Task<string> GetAccessTokenAsync(CancellationToken cancel = default)
    {
        await Gate.WaitAsync(cancel);
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (CachedToken is not null && !NeedsRefresh(CachedExpiry, now))
            {
                return CachedToken;
            }
            (string token, int expiresIn) = await RequestTokenAsync(now, cancel);
            CachedToken = token;
            CachedExpiry = now.AddSeconds(expiresIn);
            return token;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>True when a token that expires at <paramref name="expiresAt"/> should be replaced at <paramref name="now"/>.</summary>
    /// <param name="expiresAt">When the cached token expires.</param>
    /// <param name="now">The current time.</param>
    internal static bool NeedsRefresh(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        return now >= expiresAt - RefreshMargin;
    }

    /// <summary>Builds the signed JWT assertion that asks Google for an access token. Pure apart from reading the key, so tests can check its claims and signature.</summary>
    /// <param name="credentials">Key to sign with.</param>
    /// <param name="issuedAt">Time the assertion is issued at.</param>
    internal static string BuildAssertion(GoogleCredentials credentials, DateTimeOffset issuedAt)
    {
        long iat = issuedAt.ToUnixTimeSeconds();
        JObject header = new() { ["alg"] = "RS256", ["typ"] = "JWT" };
        JObject claims = new()
        {
            ["iss"] = credentials.ClientEmail,
            ["scope"] = Scope,
            ["aud"] = credentials.TokenUri,
            ["iat"] = iat,
            ["exp"] = iat + TokenLifetimeSeconds
        };
        string signingInput = $"{Base64Url(Encoding.UTF8.GetBytes(header.ToString(Newtonsoft.Json.Formatting.None)))}.{Base64Url(Encoding.UTF8.GetBytes(claims.ToString(Newtonsoft.Json.Formatting.None)))}";
        byte[] signature;
        using (RSA rsa = RSA.Create())
        {
            try
            {
                rsa.ImportFromPem(credentials.PrivateKeyPem);
            }
            catch (CryptographicException)
            {
                throw new SwarmReadableErrorException("Google Cloud key's private_key is not a valid RSA key. Download a new JSON key for the service account and paste the whole file.");
            }
            signature = rsa.SignData(Encoding.UTF8.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        return $"{signingInput}.{Base64Url(signature)}";
    }

    /// <summary>Posts a signed assertion to the token endpoint. Returns the access token and its lifetime in seconds.</summary>
    /// <param name="now">Time the assertion is issued at.</param>
    /// <param name="cancel">Cancels the request.</param>
    async Task<(string Token, int ExpiresIn)> RequestTokenAsync(DateTimeOffset now, CancellationToken cancel)
    {
        string assertion = BuildAssertion(Credentials, now);
        using FormUrlEncodedContent form = new(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
            ["assertion"] = assertion
        });
        using HttpRequestMessage request = new(HttpMethod.Post, Credentials.TokenUri) { Content = form };
        using HttpResponseMessage response = await Http.SendAsync(request, cancel);
        string text = await response.Content.ReadAsStringAsync(cancel);
        JObject body = ParseBody(text);
        if (!response.IsSuccessStatusCode)
        {
            throw TokenError(body?["error"]?.ToString(), body?["error_description"]?.ToString(), (int)response.StatusCode);
        }
        string token = body?["access_token"]?.ToString();
        if (string.IsNullOrEmpty(token))
        {
            throw new SwarmReadableErrorException("Google did not return an access token. Try again, and check that the service account is not disabled.");
        }
        int expiresIn = body["expires_in"]?.ToObject<int>() ?? TokenLifetimeSeconds;
        return (token, expiresIn);
    }

    /// <summary>Maps a failed token request to a readable error that says what to fix.</summary>
    /// <param name="error">OAuth error code, such as <c>invalid_grant</c>.</param>
    /// <param name="description">OAuth error description, if Google gave one.</param>
    /// <param name="status">HTTP status of the failed request.</param>
    internal static SwarmReadableErrorException TokenError(string error, string description, int status)
    {
        return error switch
        {
            "invalid_grant" => new SwarmReadableErrorException("Google rejected the service account key (invalid_grant). Either the key was deleted or disabled, or this PC's clock is wrong. Create a new key and paste it again."),
            "invalid_client" or "unauthorized_client" => new SwarmReadableErrorException("Google refused the service account (" + error + "). Check that the key belongs to an active service account."),
            _ => new SwarmReadableErrorException($"Google token request failed ({status}{(string.IsNullOrEmpty(error) ? "" : ", " + error)}){(string.IsNullOrEmpty(description) ? "" : ": " + description)}.")
        };
    }

    /// <summary>Parses a token response body, or returns null when it is not JSON.</summary>
    static JObject ParseBody(string text)
    {
        try
        {
            return JObject.Parse(text);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Base64url encoding without padding, as JWTs use.</summary>
    static string Base64Url(byte[] data)
    {
        return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>The shared token source for a key file. The key is hashed for the cache, so the key text is not kept as a dictionary key.</summary>
    /// <param name="apiKey">The service account JSON key, as the user pasted it.</param>
    public static GoogleTokenSource For(string apiKey)
    {
        string id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(apiKey ?? "")));
        return Shared.GetOrAdd(id, _ => new GoogleTokenSource(GoogleCredentials.Parse(apiKey), CloudApiClient.Http));
    }
}
