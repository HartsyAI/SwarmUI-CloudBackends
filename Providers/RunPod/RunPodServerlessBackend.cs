using Hartsy.Extensions.CloudBackends.Core;
using SwarmUI.Accounts;

namespace Hartsy.Extensions.CloudBackends.Providers.RunPod;

/// <summary>Backend for RunPod Serverless endpoints. Generation and lifecycle live in <see cref="CloudBackendBase"/>; this only supplies the provider, API key lookup and permission check.</summary>
public class RunPodServerlessBackend : CloudBackendBase
{
    /// <summary>Settings for this backend, which adds none to <see cref="CloudBackendBase.BaseSettings"/>.</summary>
    public class Settings : BaseSettings
    {
    }

    /// <inheritdoc/>
    public override BaseSettings BaseConfig => (Settings)SettingsRaw;

    /// <inheritdoc/>
    protected override ICloudProvider CreateProvider(string apiKey)
    {
        return new RunPodServerlessProvider(apiKey, BaseConfig.EndpointId);
    }

    /// <inheritdoc/>
    protected override string GetApiKey(User user)
    {
        return CloudAccess.RequireApiKey(user, "runpod_api", "RunPod");
    }

    /// <inheritdoc/>
    public override void CheckPermission(Session session)
    {
        CloudAccess.RequirePermission(session, CloudBackends.PermUseRunPodServerless, "RunPod Serverless");
    }
}
