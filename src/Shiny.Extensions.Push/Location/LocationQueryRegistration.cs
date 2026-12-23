using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Shiny.Extensions.Push.Location;


public static class LocationQueryRegistration
{
    /// <summary>
    /// Adds <see cref="ILocationQueryService"/> - location query pushes to Shiny.Locations.Push devices plus reply
    /// correlation. Needs the APNs and/or FCM provider registered (any overload). Map the reply endpoint with
    /// <c>MapLocationQueryReplies</c> from Shiny.Extensions.Push.AspNetCore.
    /// </summary>
    public static IPushBuilder AddLocationQueries(this IPushBuilder builder, Action<LocationQueryOptions> configure)
    {
        builder.Services
            .AddOptions<LocationQueryOptions>()
            .Configure(configure)
            // manual validation (no reflection) keeps this AOT/trim-safe
            .Validate(
                o => o.ReplyBaseUri is { IsAbsoluteUri: true }
                    && o.SigningKey is { Length: >= LocationQuerySigner.MinimumKeyLength }
                    && o.ReplyGrace >= TimeSpan.Zero,
                $"Location queries need an absolute ReplyBaseUri and a SigningKey of at least {LocationQuerySigner.MinimumKeyLength} bytes."
            )
            .ValidateOnStart();

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<ILocationQueryService, LocationQueryService>();
        return builder;
    }


    /// <summary>Adds a handler that receives every accepted location reply. Additive; registered scoped.</summary>
    public static IPushBuilder AddLocationReplyHandler<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(this IPushBuilder builder)
        where T : class, ILocationReplyHandler
    {
        builder.Services.AddScoped<ILocationReplyHandler, T>();
        return builder;
    }
}
