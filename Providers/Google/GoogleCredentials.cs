using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Providers.Google;

/// <summary>The fields of a Google service account JSON key that the extension uses.</summary>
public class GoogleCredentials
{
    /// <summary>Google Cloud project the service account belongs to.</summary>
    public string ProjectId;

    /// <summary>Email of the service account, the token's issuer.</summary>
    public string ClientEmail;

    /// <summary>PEM private key (PKCS#8) that signs the token request.</summary>
    public string PrivateKeyPem;

    /// <summary>Endpoint that exchanges the signed request for an access token.</summary>
    public string TokenUri;

    /// <summary>Default token endpoint, used when a key file omits <c>token_uri</c>.</summary>
    public const string DefaultTokenUri = "https://oauth2.googleapis.com/token";

    /// <summary>Parses a service account JSON key. Throws a readable error when the text is empty, not JSON, not a service account key, or missing a required field.</summary>
    /// <param name="json">The whole key file contents, as pasted into User Settings.</param>
    public static GoogleCredentials Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new SwarmReadableErrorException("Google Cloud key is empty. Paste the whole service account JSON key into User Settings, API Keys, Google Cloud.");
        }
        JObject root;
        try
        {
            root = JObject.Parse(json);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            throw new SwarmReadableErrorException("Google Cloud key is not valid JSON. Paste the whole service account JSON key file, starting with '{' and ending with '}'.");
        }
        if (root["type"]?.ToString() != "service_account")
        {
            throw new SwarmReadableErrorException("Google Cloud key is not a service account key (its \"type\" must be \"service_account\"). Create one in Google Cloud, IAM & Admin, Service Accounts, Keys.");
        }
        string tokenUri = root["token_uri"]?.ToString();
        if (string.IsNullOrWhiteSpace(tokenUri))
        {
            tokenUri = DefaultTokenUri;
        }
        if (tokenUri != DefaultTokenUri)
        {
            throw new SwarmReadableErrorException("Google Cloud key's token_uri is not Google's token endpoint. Download a new JSON key for the service account and paste the whole file.");
        }
        GoogleCredentials credentials = new()
        {
            ProjectId = RequiredField(root, "project_id"),
            ClientEmail = RequiredField(root, "client_email"),
            PrivateKeyPem = RequiredField(root, "private_key"),
            TokenUri = tokenUri
        };
        return credentials;
    }

    /// <summary>Reads one required string field, or throws a readable error naming it.</summary>
    static string RequiredField(JObject root, string name)
    {
        string value = root[name]?.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new SwarmReadableErrorException($"Google Cloud key is missing \"{name}\". Download a new JSON key for the service account and paste the whole file.");
        }
        return value;
    }
}
