using SwarmUI.Accounts;
using SwarmUI.Utils;

namespace Hartsy.Extensions.CloudBackends.Core;

/// <summary>Reads a user's provider API keys and checks their cloud permissions.</summary>
public static class CloudAccess
{
    /// <summary>The API key of this type the user saved, or null or empty if none.</summary>
    public static string ApiKey(User user, string keyType)
    {
        return user.GetGenericData(keyType, "key")?.Trim();
    }

    /// <summary>The API key of this type the user saved. Throws a readable error if there is none.</summary>
    public static string RequireApiKey(User user, string keyType, string providerName)
    {
        string key = ApiKey(user, keyType);
        if (string.IsNullOrEmpty(key))
        {
            throw new SwarmReadableErrorException($"{providerName} API key not configured for user '{user.UserID}'. Set it in User Settings, API Keys, {providerName}.");
        }
        return key;
    }

    /// <summary>Throws a readable error if the session's user lacks the permission for this kind of backend.</summary>
    public static void RequirePermission(Session session, PermInfo permission, string backendKind)
    {
        if (session?.User is not null && !session.User.HasPermission(permission))
        {
            throw new SwarmReadableErrorException($"You do not have permission to use {backendKind} backends.");
        }
    }
}
