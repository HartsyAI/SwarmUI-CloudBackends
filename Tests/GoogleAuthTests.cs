using System.Security.Cryptography;
using System.Text;
using Hartsy.Extensions.CloudBackends.Providers.Google;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Tests;

/// <summary>Google service account key parsing, JWT signing, token refresh timing and error mapping. Uses a throwaway RSA key, never a real one.</summary>
[TestFixture]
public class GoogleAuthTests
{
    /// <summary>Builds a service account key JSON around a fresh RSA key, with optional field overrides applied by the caller.</summary>
    static string KeyJson(string pem, string tokenUri = null, string type = "service_account")
    {
        JObject key = new()
        {
            ["type"] = type,
            ["project_id"] = "test-project",
            ["client_email"] = "swarmui@test-project.iam.gserviceaccount.com",
            ["private_key"] = pem
        };
        if (tokenUri is not null)
        {
            key["token_uri"] = tokenUri;
        }
        return key.ToString();
    }

    /// <summary>A fresh 2048-bit RSA key as PKCS#8 PEM.</summary>
    static string NewPem(out RSA rsa)
    {
        rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    [Test]
    public void ParsesServiceAccountKey()
    {
        string pem = NewPem(out RSA rsa);
        using (rsa)
        {
            GoogleCredentials creds = GoogleCredentials.Parse(KeyJson(pem, "https://oauth2.googleapis.com/token"));
            Assert.That(creds.ProjectId, Is.EqualTo("test-project"));
            Assert.That(creds.ClientEmail, Is.EqualTo("swarmui@test-project.iam.gserviceaccount.com"));
            Assert.That(creds.PrivateKeyPem, Is.EqualTo(pem));
            Assert.That(creds.TokenUri, Is.EqualTo("https://oauth2.googleapis.com/token"));
        }
    }

    [Test]
    public void DefaultsTokenUriWhenKeyOmitsIt()
    {
        string pem = NewPem(out RSA rsa);
        using (rsa)
        {
            GoogleCredentials creds = GoogleCredentials.Parse(KeyJson(pem));
            Assert.That(creds.TokenUri, Is.EqualTo(GoogleCredentials.DefaultTokenUri));
        }
    }

    [Test]
    public void RejectsTokenUriOtherThanGoogles()
    {
        string pem = NewPem(out RSA rsa);
        using (rsa)
        {
            SwarmReadableErrorException ex = Assert.Throws<SwarmReadableErrorException>(() => GoogleCredentials.Parse(KeyJson(pem, "https://example.test/token")));
            Assert.That(ex.Message, Does.Contain("token_uri"));
        }
    }

    [Test]
    public void OneKeyGivesOneSharedTokenSource()
    {
        string pem = NewPem(out RSA rsa);
        using (rsa)
        {
            string json = KeyJson(pem);
            Assert.That(GoogleTokenSource.For(json), Is.SameAs(GoogleTokenSource.For(json)));
        }
    }

    [Test]
    public void RejectsEmptyKey()
    {
        SwarmReadableErrorException ex = Assert.Throws<SwarmReadableErrorException>(() => GoogleCredentials.Parse("   "));
        Assert.That(ex.Message, Does.Contain("empty"));
    }

    [Test]
    public void RejectsNonJsonKey()
    {
        SwarmReadableErrorException ex = Assert.Throws<SwarmReadableErrorException>(() => GoogleCredentials.Parse("not json at all"));
        Assert.That(ex.Message, Does.Contain("not valid JSON"));
    }

    [Test]
    public void RejectsWrongKeyType()
    {
        string pem = NewPem(out RSA rsa);
        using (rsa)
        {
            SwarmReadableErrorException ex = Assert.Throws<SwarmReadableErrorException>(() => GoogleCredentials.Parse(KeyJson(pem, type: "authorized_user")));
            Assert.That(ex.Message, Does.Contain("service_account"));
        }
    }

    [Test]
    public void RejectsKeyMissingPrivateKey()
    {
        JObject key = new()
        {
            ["type"] = "service_account",
            ["project_id"] = "test-project",
            ["client_email"] = "swarmui@test-project.iam.gserviceaccount.com"
        };
        SwarmReadableErrorException ex = Assert.Throws<SwarmReadableErrorException>(() => GoogleCredentials.Parse(key.ToString()));
        Assert.That(ex.Message, Does.Contain("private_key"));
    }

    [Test]
    public void AssertionHasExpectedClaimsAndVerifies()
    {
        string pem = NewPem(out RSA rsa);
        using (rsa)
        {
            GoogleCredentials creds = GoogleCredentials.Parse(KeyJson(pem, "https://oauth2.googleapis.com/token"));
            DateTimeOffset issued = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
            string jwt = GoogleTokenSource.BuildAssertion(creds, issued);
            string[] parts = jwt.Split('.');
            Assert.That(parts, Has.Length.EqualTo(3));

            JObject header = JObject.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[0])));
            JObject claims = JObject.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[1])));
            Assert.That(header["alg"]?.ToString(), Is.EqualTo("RS256"));
            Assert.That(claims["iss"]?.ToString(), Is.EqualTo(creds.ClientEmail));
            Assert.That(claims["scope"]?.ToString(), Is.EqualTo(GoogleTokenSource.Scope));
            Assert.That(claims["aud"]?.ToString(), Is.EqualTo("https://oauth2.googleapis.com/token"));
            long iat = claims["iat"].ToObject<long>();
            long exp = claims["exp"].ToObject<long>();
            Assert.That(iat, Is.EqualTo(issued.ToUnixTimeSeconds()));
            Assert.That(exp - iat, Is.EqualTo(GoogleTokenSource.TokenLifetimeSeconds));

            byte[] signingInput = Encoding.UTF8.GetBytes(parts[0] + "." + parts[1]);
            Assert.That(rsa.VerifyData(signingInput, FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Is.True);
        }
    }

    [Test]
    public void AssertionRejectsBrokenPrivateKey()
    {
        GoogleCredentials creds = GoogleCredentials.Parse(KeyJson("-----BEGIN PRIVATE KEY-----\nbm90IGEga2V5\n-----END PRIVATE KEY-----"));
        SwarmReadableErrorException ex = Assert.Throws<SwarmReadableErrorException>(() => GoogleTokenSource.BuildAssertion(creds, DateTimeOffset.UtcNow));
        Assert.That(ex.Message, Does.Contain("not a valid RSA key"));
    }

    [Test]
    public void RefreshesOnlyWithinMarginOfExpiry()
    {
        DateTimeOffset expiry = new(2026, 11, 29, 13, 0, 0, TimeSpan.Zero);
        Assert.That(GoogleTokenSource.NeedsRefresh(expiry, expiry.AddMinutes(-30)), Is.False);
        Assert.That(GoogleTokenSource.NeedsRefresh(expiry, expiry.AddMinutes(-6)), Is.False);
        Assert.That(GoogleTokenSource.NeedsRefresh(expiry, expiry.AddMinutes(-5)), Is.True);
        Assert.That(GoogleTokenSource.NeedsRefresh(expiry, expiry.AddMinutes(1)), Is.True);
    }

    [Test]
    public void MapsInvalidGrantToActionableError()
    {
        SwarmReadableErrorException ex = GoogleTokenSource.TokenError("invalid_grant", null, 400);
        Assert.That(ex.Message, Does.Contain("invalid_grant"));
        Assert.That(ex.Message, Does.Contain("Create a new key"));
    }

    [Test]
    public void MapsUnknownTokenErrorWithDetail()
    {
        SwarmReadableErrorException ex = GoogleTokenSource.TokenError("server_error", "backend down", 503);
        Assert.That(ex.Message, Does.Contain("503"));
        Assert.That(ex.Message, Does.Contain("backend down"));
    }

    /// <summary>Decodes unpadded base64url, as JWT segments are encoded.</summary>
    static byte[] FromBase64Url(string text)
    {
        string padded = text.Replace('-', '+').Replace('_', '/');
        int rem = padded.Length % 4;
        if (rem == 2)
        {
            padded += "==";
        }
        else if (rem == 3)
        {
            padded += "=";
        }
        return Convert.FromBase64String(padded);
    }
}
