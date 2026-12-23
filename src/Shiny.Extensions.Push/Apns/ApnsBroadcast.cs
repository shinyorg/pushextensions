using System.Net;

namespace Shiny.Extensions.Push.Apns;


/// <summary>
/// APNs <b>broadcast channels</b> for Live Activities (iOS 18+): one push to a channel updates every Live Activity
/// subscribed to it (an app starts the activity with <c>pushType: .channel(channelId)</c> - Shiny's
/// <c>LiveActivityRequest.ChannelId</c>). Uses the same .p8 / ES256 credentials as <c>AddApns</c>.
/// </summary>
/// <remarks>
/// Channel management talks to Apple's separate management host
/// (<c>api-manage-broadcast[.sandbox].push.apple.com</c>, ports 2196 / 2195); broadcasts go to
/// <c>/4/broadcasts/apps/{bundleId}</c> on the regular APNs host. Channels are environment-specific: a sandbox
/// channel can't be used in production. The app id selects the credentials exactly like
/// <see cref="DeviceRegistration.AppId"/> does (null = the keyless registration). Broadcast must be enabled for the
/// app id in the Apple Developer portal.
/// </remarks>
public interface IApnsBroadcastService
{
    /// <summary>Creates a channel and returns its base64 channel id (store it - it's what devices subscribe to).</summary>
    /// <exception cref="ApnsChannelException">APNs rejected the request.</exception>
    Task<string> CreateChannel(
        ApnsChannelStoragePolicy storagePolicy = ApnsChannelStoragePolicy.NoMessageStored,
        PushEnvironment environment = PushEnvironment.Production,
        string? appId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Reads a channel's configuration, or null when APNs reports it doesn't exist.</summary>
    /// <exception cref="ApnsChannelException">APNs rejected the request for any reason other than not found.</exception>
    Task<ApnsChannelInfo?> GetChannel(
        string channelId,
        PushEnvironment environment = PushEnvironment.Production,
        string? appId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Lists every channel id for the app's bundle id.</summary>
    /// <exception cref="ApnsChannelException">APNs rejected the request.</exception>
    Task<IReadOnlyList<string>> ListChannels(
        PushEnvironment environment = PushEnvironment.Production,
        string? appId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes a channel (irreversible). Returns false when APNs reports it doesn't exist.</summary>
    /// <exception cref="ApnsChannelException">APNs rejected the request for any reason other than not found.</exception>
    Task<bool> DeleteChannel(
        string channelId,
        PushEnvironment environment = PushEnvironment.Production,
        string? appId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Publishes a Live Activity update (or end) to a channel. Like the per-device sends, this never throws for an
    /// APNs rejection - inspect <see cref="ApnsBroadcastResult.Status"/>.
    /// </summary>
    Task<ApnsBroadcastResult> Broadcast(
        string channelId,
        LiveActivityBroadcast broadcast,
        PushEnvironment environment = PushEnvironment.Production,
        string? appId = null,
        CancellationToken cancellationToken = default
    );
}


/// <summary>What APNs keeps for a device that is offline when a broadcast is published. Fixed at creation.</summary>
public enum ApnsChannelStoragePolicy
{
    /// <summary>Nothing is stored; broadcasts must use an expiration of 0 (the default).</summary>
    NoMessageStored = 0,

    /// <summary>The most recent broadcast is stored until its expiration.</summary>
    MostRecentMessageStored = 1
}


/// <summary>The Live Activity event a broadcast carries. Channels can't start activities (that's push-to-start).</summary>
public enum LiveActivityBroadcastEvent
{
    /// <summary>Replace the activity's content state.</summary>
    Update,

    /// <summary>End the activity, optionally with a final content state and a dismissal date.</summary>
    End
}


/// <summary>A channel's configuration as APNs reports it.</summary>
/// <param name="ChannelId">The base64 channel id.</param>
/// <param name="StoragePolicy">The storage policy chosen at creation.</param>
/// <param name="PushType">The push type, <c>LiveActivity</c> today.</param>
public record ApnsChannelInfo(string ChannelId, ApnsChannelStoragePolicy StoragePolicy, string PushType);


/// <summary>
/// The body of a Live Activity broadcast - the <c>aps</c> dictionary Apple documents for Live Activity pushes.
/// </summary>
public record LiveActivityBroadcast
{
    /// <summary><c>aps.event</c>.</summary>
    public LiveActivityBroadcastEvent Event { get; init; } = LiveActivityBroadcastEvent.Update;

    /// <summary>
    /// <c>aps.content-state</c> as raw JSON. It must decode into the app's <c>ActivityAttributes.ContentState</c> - for
    /// Shiny.Mobile.LiveActivities that is <c>LiveActivityContentSchema.ToJson(content)</c>. Required for
    /// <see cref="LiveActivityBroadcastEvent.Update"/>.
    /// </summary>
    public string? ContentState { get; init; }

    /// <summary><c>aps.timestamp</c>; the device ignores an update older than the one it shows. Defaults to now.</summary>
    public DateTimeOffset? Timestamp { get; init; }

    /// <summary><c>aps.stale-date</c>.</summary>
    public DateTimeOffset? StaleDate { get; init; }

    /// <summary><c>aps.dismissal-date</c> (end events).</summary>
    public DateTimeOffset? DismissalDate { get; init; }

    /// <summary><c>aps.relevance-score</c>.</summary>
    public double? RelevanceScore { get; init; }

    /// <summary>Alert title - set to make the update alerting.</summary>
    public string? AlertTitle { get; init; }

    /// <summary>Alert body.</summary>
    public string? AlertBody { get; init; }

    /// <summary>Alert sound (e.g. "default").</summary>
    public string? AlertSound { get; init; }

    /// <summary><c>apns-priority</c>: High = 10 (counts against the update budget), Normal = 5.</summary>
    public PushPriority Priority { get; init; } = PushPriority.High;

    /// <summary>
    /// <c>apns-expiration</c>. Null sends 0 (deliver once, don't store) - required for a
    /// <see cref="ApnsChannelStoragePolicy.NoMessageStored"/> channel, which rejects a nonzero expiration.
    /// </summary>
    public DateTimeOffset? Expiration { get; init; }
}


/// <summary>The outcome of one broadcast.</summary>
public record ApnsBroadcastResult
{
    /// <summary>Success, RateLimited or Error (channels have no tokens to prune).</summary>
    public required PushDeliveryStatus Status { get; init; }

    /// <summary>The APNs <c>reason</c> on failure (e.g. <c>BadChannelId</c>, <c>ExpiredProviderToken</c>).</summary>
    public string? Reason { get; init; }

    /// <summary>The HTTP status APNs returned.</summary>
    public HttpStatusCode HttpStatus { get; init; }

    /// <summary>The <c>apns-request-id</c> response header.</summary>
    public string? RequestId { get; init; }

    /// <summary>The <c>apns-unique-id</c> response header (quote it when raising an issue with Apple).</summary>
    public string? UniqueId { get; init; }

    /// <summary>Whether APNs accepted the broadcast.</summary>
    public bool IsSuccess => this.Status == PushDeliveryStatus.Success;
}


/// <summary>A channel management request that APNs rejected.</summary>
public sealed class ApnsChannelException(HttpStatusCode status, string? reason)
    : Exception($"APNs channel management request failed: {(int)status} {reason ?? status.ToString()}")
{
    /// <summary>The HTTP status APNs returned.</summary>
    public HttpStatusCode StatusCode { get; } = status;

    /// <summary>The APNs <c>reason</c>, when the body carried one.</summary>
    public string? Reason { get; } = reason;
}
