using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Extensions.Push.Location;

namespace Shiny.Extensions.Push;


public static class LocationQueryEndpoints
{
    /// <summary>
    /// Maps <c>POST {pattern}</c> - where Shiny.Locations.Push devices reply to location queries. Set
    /// <see cref="LocationQueryOptions.ReplyBaseUri"/> to this endpoint's public URL. The signed <c>q</c>/<c>exp</c>/<c>sig</c>
    /// query string is the authentication, so the endpoint allows anonymous requests (devices hold no credentials).
    /// Answers 204 for an accepted or duplicate reply, 400 malformed, 403 bad signature, 410 expired, 415 not JSON.
    /// </summary>
    /// <remarks>AOT-safe: a hand-written <see cref="RequestDelegate"/> and source-generated JSON, no parameter binding.</remarks>
    public static IEndpointConventionBuilder MapLocationQueryReplies(this IEndpointRouteBuilder endpoints, string pattern = "/location-replies")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        RequestDelegate handler = HandleReply;
        return endpoints
            .MapPost(pattern, handler)
            .AllowAnonymous()
            .WithDisplayName("Shiny location query replies");
    }


    internal static async Task HandleReply(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        LocationReply? reply;
        try
        {
            reply = await JsonSerializer
                .DeserializeAsync(context.Request.Body, LocationQueryJsonContext.Default.LocationReply, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            reply = null;
        }

        if (reply is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var query = context.Request.Query;
        var service = context.RequestServices.GetRequiredService<ILocationQueryService>();
        var status = await service
            .AcceptReply(query["q"], query["exp"], query["sig"], reply, context.RequestAborted)
            .ConfigureAwait(false);

        context.Response.StatusCode = status switch
        {
            LocationReplyStatus.Accepted or LocationReplyStatus.Duplicate => StatusCodes.Status204NoContent,
            LocationReplyStatus.InvalidSignature => StatusCodes.Status403Forbidden,
            LocationReplyStatus.Expired => StatusCodes.Status410Gone,
            _ => StatusCodes.Status400BadRequest
        };
    }
}
