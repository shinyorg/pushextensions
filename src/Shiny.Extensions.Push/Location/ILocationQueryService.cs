namespace Shiny.Extensions.Push.Location;


/// <summary>
/// "Where is this device right now?" - sends a location query push to a device running Shiny.Locations.Push and
/// correlates the device's reply. Register with <c>AddLocationQueries</c>; map the reply endpoint with
/// <c>MapLocationQueryReplies</c> (Shiny.Extensions.Push.AspNetCore).
/// </summary>
/// <remarks>
/// Correlation is in memory: the reply must reach the same server instance that called <see cref="Ask"/>. Behind a
/// load balancer use sticky routing, or call <see cref="SendLocationQuery"/> yourself and handle replies with an
/// <see cref="ILocationReplyHandler"/> backed by shared storage. Location queries bypass the push manager's
/// repository, interceptors and metrics - they go straight to the APNs / FCM provider that claims the target.
/// </remarks>
public interface ILocationQueryService
{
    /// <summary>
    /// Sends one location query. Never throws for a transport rejection - inspect the result (a dead token comes
    /// back as <see cref="PushDeliveryStatus.TokenExpired"/> / <see cref="PushDeliveryStatus.InvalidToken"/>, but is
    /// not pruned from any repository).
    /// </summary>
    /// <param name="target">
    /// iOS: <see cref="DeviceRegistration.DeviceToken"/> is the <b>location push token</b>
    /// (<c>startMonitoringLocationPushes</c>), not the regular push token. Android: the normal FCM token.
    /// <see cref="DeviceRegistration.AppId"/> and <see cref="DeviceRegistration.Environment"/> select credentials as usual.
    /// </param>
    /// <param name="queryId">The correlation id the device echoes back.</param>
    /// <param name="replyUri">Where the device POSTs - normally from <see cref="CreateReplyUri"/>.</param>
    /// <param name="extraData">Extra string values passed to the device.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <exception cref="NotSupportedException">The target isn't an iOS or Android registration.</exception>
    Task<PushDeliveryResult> SendLocationQuery(
        DeviceRegistration target,
        string queryId,
        Uri replyUri,
        IReadOnlyDictionary<string, string>? extraData = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Builds a signed reply URL for <paramref name="queryId"/> under the configured base URI.</summary>
    Uri CreateReplyUri(string queryId, TimeSpan lifetime);

    /// <summary>
    /// Sends a query and waits for the reply. Returns null when no valid reply arrives within
    /// <paramref name="timeout"/>; a reply with a non-<see cref="LocationReplyOutcome.Ok"/> outcome is still returned.
    /// </summary>
    /// <exception cref="LocationQueryException">The push itself was rejected.</exception>
    Task<LocationReply?> Ask(
        DeviceRegistration target,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? extraData = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Accepts a reply posted to a signed reply URL: verifies <c>q</c>/<c>exp</c>/<c>sig</c>, checks the body's
    /// <see cref="LocationReply.QueryId"/> matches, de-duplicates on the query id, completes a waiting
    /// <see cref="Ask"/> and runs the <see cref="ILocationReplyHandler"/>s. The reply endpoint calls this.
    /// </summary>
    Task<LocationReplyStatus> AcceptReply(
        string? queryId,
        string? exp,
        string? signature,
        LocationReply reply,
        CancellationToken cancellationToken = default
    );
}


/// <summary>Receives every accepted location reply (including ones that arrive after <c>Ask</c> gave up).</summary>
/// <remarks>Registered scoped with <c>AddLocationReplyHandler&lt;T&gt;</c>. An exception is logged and swallowed.</remarks>
public interface ILocationReplyHandler
{
    /// <summary>Called once per query id.</summary>
    Task OnReply(LocationReply reply, CancellationToken cancellationToken = default);
}


/// <summary>How a posted reply was judged.</summary>
public enum LocationReplyStatus
{
    /// <summary>Valid, first time seen. Answer 2xx.</summary>
    Accepted,

    /// <summary>Valid, but this query id was already accepted. Answer 2xx so the device stops retrying.</summary>
    Duplicate,

    /// <summary>The signature doesn't match the query id and expiry (tampered or forged).</summary>
    InvalidSignature,

    /// <summary>The signature is valid but the reply URL has expired.</summary>
    Expired,

    /// <summary>Missing/unparseable values, or the body's query id differs from the URL's.</summary>
    Malformed
}


/// <summary>A location query push that the transport rejected.</summary>
public sealed class LocationQueryException(PushDeliveryResult result)
    : Exception($"The location query push was not delivered: {result.Status} {result.Reason}", result.Error)
{
    /// <summary>The transport's result.</summary>
    public PushDeliveryResult Result { get; } = result;
}


/// <summary>Configuration for <see cref="ILocationQueryService"/>.</summary>
public class LocationQueryOptions
{
    /// <summary>
    /// The public, absolute URL of the reply endpoint (where <c>MapLocationQueryReplies</c> is mapped), e.g.
    /// <c>https://api.example.com/location-replies</c>. Devices POST here directly.
    /// </summary>
    public Uri? ReplyBaseUri { get; set; }

    /// <summary>
    /// The HMAC-SHA256 key that signs reply URLs, at least 32 bytes (e.g.
    /// <c>Convert.FromBase64String(config["LocationQueries:Key"])</c>). Keep it secret; share it between server
    /// instances that accept replies.
    /// </summary>
    public byte[]? SigningKey { get; set; }

    /// <summary>
    /// How much longer than the <c>Ask</c> timeout a reply URL stays valid, so a reply in flight at the timeout is
    /// still accepted (and reaches the <see cref="ILocationReplyHandler"/>s). Default 30 seconds.
    /// </summary>
    public TimeSpan ReplyGrace { get; set; } = TimeSpan.FromSeconds(30);
}
