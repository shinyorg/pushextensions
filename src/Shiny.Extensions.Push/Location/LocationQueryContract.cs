using System.Text.Json.Serialization;

namespace Shiny.Extensions.Push.Location;


/// <summary>
/// The wire contract between a server and Shiny.Locations.Push on the device: the keys a location query push
/// carries, and how to build that push.
/// </summary>
/// <remarks>
/// iOS: <c>apns-push-type: location</c>, <c>apns-topic: {bundleId}.location-query</c>, <c>apns-priority: 10</c>, body
/// <c>{"aps":{}, "shinyLocationQueryId": "…", "shinyLocationQueryReplyUri": "…", …extra}</c>, sent to the token from
/// <c>CLLocationManager.startMonitoringLocationPushes</c> (not the regular push token).
/// Android: an FCM HTTP v1 data-only message, <c>android.priority</c> HIGH, data
/// <c>{ shinyLocationQueryId, shinyLocationQueryReplyUri, …extra }</c>, sent to the normal FCM token.
/// </remarks>
public static class LocationQueryPush
{
    /// <summary>The query id key - its presence is what marks a push as a location query.</summary>
    public const string QueryIdKey = "shinyLocationQueryId";

    /// <summary>The key carrying the (signed) URL the device POSTs its reply to.</summary>
    public const string ReplyUriKey = "shinyLocationQueryReplyUri";

    /// <summary>The APNs push type for a location query.</summary>
    public const string ApnsPushType = "location";


    /// <summary>
    /// Builds the location query notification. Send it to an iOS location push token or an Android FCM token - the
    /// APNs and FCM providers turn it into the payloads above.
    /// </summary>
    /// <param name="queryId">Correlates the reply with this query.</param>
    /// <param name="replyUri">Where the device POSTs its <see cref="LocationReply"/>.</param>
    /// <param name="extraData">Extra string values for the device (top-level keys on iOS, data entries on Android).</param>
    public static PushNotification CreateNotification(string queryId, Uri replyUri, IReadOnlyDictionary<string, string>? extraData = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        ArgumentNullException.ThrowIfNull(replyUri);
        if (!replyUri.IsAbsoluteUri)
            throw new ArgumentException("The reply URI must be absolute - the device posts to it directly", nameof(replyUri));

        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        if (extraData is not null)
        {
            foreach (var pair in extraData.Where(x => x.Key is not QueryIdKey and not ReplyUriKey))
                data[pair.Key] = pair.Value;
        }
        data[QueryIdKey] = queryId;
        data[ReplyUriKey] = replyUri.AbsoluteUri;

        return new PushNotification
        {
            Priority = PushPriority.High,
            Data = data,
            Apple = new ApplePushOptions { PushTypeOverride = ApnsPushType }
        };
    }
}


/// <summary>What happened on the device when it answered a location query.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LocationReplyOutcome>))]
public enum LocationReplyOutcome
{
    /// <summary>A location was obtained.</summary>
    [JsonStringEnumMemberName("ok")]
    Ok,

    /// <summary>The user hasn't granted (background) location access, or the app vetoed the query.</summary>
    [JsonStringEnumMemberName("denied")]
    Denied,

    /// <summary>No fix arrived in time.</summary>
    [JsonStringEnumMemberName("timeout")]
    Timeout,

    /// <summary>Location services are off or unavailable.</summary>
    [JsonStringEnumMemberName("unavailable")]
    Unavailable
}


/// <summary>
/// The body a device POSTs to the reply URI (camelCase JSON). Coordinates are null unless <see cref="Outcome"/> is
/// <see cref="LocationReplyOutcome.Ok"/>.
/// </summary>
public record LocationReply
{
    /// <summary>The query this answers.</summary>
    public required string QueryId { get; init; }

    /// <summary>The outcome.</summary>
    public required LocationReplyOutcome Outcome { get; init; }

    /// <summary>Latitude in degrees.</summary>
    public double? Latitude { get; init; }

    /// <summary>Longitude in degrees.</summary>
    public double? Longitude { get; init; }

    /// <summary>Horizontal accuracy in meters.</summary>
    public double? HorizontalAccuracy { get; init; }

    /// <summary>Altitude in meters.</summary>
    public double? Altitude { get; init; }

    /// <summary>Vertical accuracy in meters.</summary>
    public double? VerticalAccuracy { get; init; }

    /// <summary>Speed in meters per second.</summary>
    public double? Speed { get; init; }

    /// <summary>Course (heading of travel) in degrees.</summary>
    public double? Course { get; init; }

    /// <summary>When the fix was taken (UTC).</summary>
    public DateTimeOffset? Timestamp { get; init; }

    /// <summary><c>ios</c>, <c>android</c>, <c>windows</c>, <c>macos</c> or <c>maccatalyst</c>.</summary>
    public string? Platform { get; init; }
}


/// <summary>Source-generated (AOT-safe) JSON for <see cref="LocationReply"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never
)]
[JsonSerializable(typeof(LocationReply))]
public partial class LocationQueryJsonContext : JsonSerializerContext;
