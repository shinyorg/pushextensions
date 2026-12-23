using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shiny.Extensions.Push.Infrastructure;

namespace Shiny.Extensions.Push.Apns;


/// <summary>
/// Resolves one app's <see cref="ApnsOptions"/> and a provider JWT outside the per-device send path (broadcast
/// channels, location queries). A keyed registration (<c>AddApns("key", …)</c>) wins - it reuses that app's
/// <see cref="ApnsJwtProvider"/>; otherwise the configuration-driven path (<c>AddApns()</c> +
/// <c>UsePushConfiguration</c>) is used with its own JWT reuse map on Apple's token lifetime.
/// </summary>
sealed class ApnsCredentialResolver(IServiceProvider services, IServiceScopeFactory scopeFactory)
{
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(50);
    static readonly TimeSpan Skew = TimeSpan.FromMinutes(10);

    readonly CredentialTokenCache jwtCache = new();


    public async ValueTask<ApnsCredentials> Resolve(string? appId, CancellationToken cancellationToken)
    {
        var key = appId ?? string.Empty;

        var keyed = services.GetKeyedService<ApnsJwtProvider>(key);
        if (keyed is not null)
        {
            var keyedOptions = services.GetRequiredService<IOptionsMonitor<ApnsOptions>>().Get(key);
            return new ApnsCredentials(keyedOptions, keyed.GetToken(), keyed.Invalidate);
        }

        var isService = services.GetService<IServiceProviderIsService>();
        if (isService?.IsService(typeof(IPushConfigurationProvider)) != true)
            throw new InvalidOperationException($"No APNs configuration for app '{key}' - register AddApns(\"{key}\", …) or AddApns() with UsePushConfiguration<T>()");

        var config = await ScopedConfiguration.Resolve(scopeFactory, key, cancellationToken).ConfigureAwait(false);
        if (config?.Apns is not { } options)
            throw new InvalidOperationException($"App '{key}' is not configured for APNs");

        var jwt = await jwtCache
            .Get(key, Skew, _ => new((ApnsJwt.Generate(options), (int)Lifetime.Add(Skew).TotalSeconds)), cancellationToken)
            .ConfigureAwait(false);

        return new ApnsCredentials(options, jwt, () => jwtCache.Invalidate(key));
    }
}


readonly record struct ApnsCredentials(ApnsOptions Options, string Jwt, Action Invalidate);
