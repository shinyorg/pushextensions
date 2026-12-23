using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Shiny.Extensions.Push.Location;


/// <summary>The in-memory <see cref="ILocationQueryService"/>.</summary>
sealed class LocationQueryService(
    IEnumerable<IPushProvider> providers,
    IServiceScopeFactory scopeFactory,
    IOptions<LocationQueryOptions> options,
    TimeProvider timeProvider,
    ILogger<LocationQueryService> logger
) : ILocationQueryService
{
    readonly LocationQueryOptions options = options.Value;
    readonly List<IPushProvider> providers = providers.ToList();
    readonly ConcurrentDictionary<string, TaskCompletionSource<LocationReply>> pending = new(StringComparer.Ordinal);

    // query id -> reply URL expiry (unix seconds); an accepted id is remembered until its URL can no longer verify
    readonly ConcurrentDictionary<string, long> accepted = new(StringComparer.Ordinal);


    public async Task<PushDeliveryResult> SendLocationQuery(
        DeviceRegistration target,
        string queryId,
        Uri replyUri,
        IReadOnlyDictionary<string, string>? extraData = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Platform is not (DevicePlatform.iOS or DevicePlatform.Android))
            throw new NotSupportedException($"Location queries are sent to iOS (location push token) or Android (FCM) registrations, not {target.Platform}");

        var notification = LocationQueryPush.CreateNotification(queryId, replyUri, extraData);
        var provider = providers.FirstOrDefault(x => x.CanDeliver(target));
        if (provider is null)
            return PushDeliveryResult.Failed(target, PushDeliveryStatus.NoProvider, $"no provider for {target.Platform}");

        try
        {
            return await provider.Send(notification, target, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Location query {QueryId} send failed", queryId);
            return PushDeliveryResult.Failed(target, PushDeliveryStatus.Error, ex.Message, ex);
        }
    }


    public Uri CreateReplyUri(string queryId, TimeSpan lifetime)
    {
        var (baseUri, key) = this.Config();
        return LocationQuerySigner.CreateReplyUri(baseUri, queryId, timeProvider.GetUtcNow().Add(lifetime), key);
    }


    public async Task<LocationReply?> Ask(
        DeviceRegistration target,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? extraData = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        var queryId = Guid.NewGuid().ToString("N");
        var replyUri = this.CreateReplyUri(queryId, timeout + this.options.ReplyGrace);
        var tcs = new TaskCompletionSource<LocationReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.pending[queryId] = tcs;

        try
        {
            var result = await this.SendLocationQuery(target, queryId, replyUri, extraData, cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess)
                throw new LocationQueryException(result);

            return await tcs.Task.WaitAsync(timeout, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogDebug("Location query {QueryId} timed out after {Timeout}", queryId, timeout);
            return null;
        }
        finally
        {
            this.pending.TryRemove(queryId, out _);
        }
    }


    public async Task<LocationReplyStatus> AcceptReply(
        string? queryId,
        string? exp,
        string? signature,
        LocationReply reply,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(reply);

        var (_, key) = this.Config();
        var now = timeProvider.GetUtcNow();
        var status = LocationQuerySigner.Verify(queryId, exp, signature, key, now);
        if (status != LocationReplyStatus.Accepted)
        {
            logger.LogWarning("Location reply for {QueryId} rejected: {Status}", queryId, status);
            return status;
        }

        if (!String.Equals(queryId, reply.QueryId, StringComparison.Ordinal))
        {
            logger.LogWarning("Location reply body query id {BodyId} doesn't match the signed {QueryId}", reply.QueryId, queryId);
            return LocationReplyStatus.Malformed;
        }

        this.ForgetExpired(now.ToUnixTimeSeconds());
        if (!this.accepted.TryAdd(queryId!, Int64.Parse(exp!)))
            return LocationReplyStatus.Duplicate;

        if (this.pending.TryGetValue(queryId!, out var tcs))
            tcs.TrySetResult(reply);

        await this.RunHandlers(reply, cancellationToken).ConfigureAwait(false);
        return LocationReplyStatus.Accepted;
    }


    async Task RunHandlers(LocationReply reply, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var handlers = scope.ServiceProvider.GetServices<ILocationReplyHandler>();

        foreach (var handler in handlers)
        {
            try
            {
                await handler.OnReply(reply, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Location reply handler {Handler} failed for {QueryId}", handler.GetType().Name, reply.QueryId);
            }
        }
    }


    void ForgetExpired(long nowSeconds)
    {
        var expired = this.accepted.Where(x => x.Value < nowSeconds).Select(x => x.Key).ToList();
        foreach (var id in expired)
            this.accepted.TryRemove(id, out _);
    }


    (Uri BaseUri, byte[] Key) Config()
    {
        if (this.options.ReplyBaseUri is not { } baseUri || this.options.SigningKey is not { } key)
            throw new InvalidOperationException("LocationQueryOptions.ReplyBaseUri and SigningKey must be set");

        return (baseUri, key);
    }
}
