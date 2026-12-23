using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shiny.Extensions.Push.Apns;


/// <summary>
/// <see cref="IApnsBroadcastService"/> over Apple's channel management and broadcast endpoints. JSON is written with
/// <see cref="Utf8JsonWriter"/> and read with <see cref="JsonDocument"/> (no reflection).
/// </summary>
sealed class ApnsBroadcastService(
    IHttpClientFactory httpClientFactory,
    ApnsCredentialResolver credentials,
    ILogger<ApnsBroadcastService> logger
) : IApnsBroadcastService
{
    internal const string ManageProductionHost = "https://api-manage-broadcast.push.apple.com:2196";
    internal const string ManageSandboxHost = "https://api-manage-broadcast.sandbox.push.apple.com:2195";
    internal const string ProductionHost = "https://api.push.apple.com";
    internal const string SandboxHost = "https://api.sandbox.push.apple.com";


    public async Task<string> CreateChannel(ApnsChannelStoragePolicy storagePolicy, PushEnvironment environment, string? appId, CancellationToken cancellationToken)
    {
        var body = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("message-storage-policy", (int)storagePolicy);
            w.WriteString("push-type", "LiveActivity");
            w.WriteEndObject();
        });

        using var response = await this.Manage(HttpMethod.Post, "channels", null, body, environment, appId, cancellationToken).ConfigureAwait(false);
        await EnsureSuccess(response, cancellationToken).ConfigureAwait(false);

        return Header(response, "apns-channel-id")
            ?? throw new ApnsChannelException(response.StatusCode, "APNs did not return an apns-channel-id header");
    }


    public async Task<ApnsChannelInfo?> GetChannel(string channelId, PushEnvironment environment, string? appId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);

        using var response = await this.Manage(HttpMethod.Get, "channels", channelId, null, environment, appId, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        await EnsureSuccess(response, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var policy = root.TryGetProperty("message-storage-policy", out var p) && p.ValueKind == JsonValueKind.Number
            ? (ApnsChannelStoragePolicy)p.GetInt32()
            : ApnsChannelStoragePolicy.NoMessageStored;

        var pushType = root.TryGetProperty("push-type", out var t) ? t.GetString() ?? "LiveActivity" : "LiveActivity";
        return new ApnsChannelInfo(channelId, policy, pushType);
    }


    public async Task<IReadOnlyList<string>> ListChannels(PushEnvironment environment, string? appId, CancellationToken cancellationToken)
    {
        using var response = await this.Manage(HttpMethod.Get, "all-channels", null, null, environment, appId, cancellationToken).ConfigureAwait(false);
        await EnsureSuccess(response, cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (String.IsNullOrWhiteSpace(json))
            return [];

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("channels", out var channels) || channels.ValueKind != JsonValueKind.Array)
            return [];

        return channels
            .EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()!)
            .ToList();
    }


    public async Task<bool> DeleteChannel(string channelId, PushEnvironment environment, string? appId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);

        using var response = await this.Manage(HttpMethod.Delete, "channels", channelId, null, environment, appId, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;

        await EnsureSuccess(response, cancellationToken).ConfigureAwait(false);
        return true;
    }


    public async Task<ApnsBroadcastResult> Broadcast(string channelId, LiveActivityBroadcast broadcast, PushEnvironment environment, string? appId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        ArgumentNullException.ThrowIfNull(broadcast);
        if (broadcast.Event == LiveActivityBroadcastEvent.Update && broadcast.ContentState is null)
            throw new ArgumentException("A Live Activity update broadcast needs ContentState", nameof(broadcast));

        var creds = await credentials.Resolve(appId, cancellationToken).ConfigureAwait(false);
        var env = creds.Options.ForceEnvironment ?? environment;
        var host = env == PushEnvironment.Sandbox ? SandboxHost : ProductionHost;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{host}/4/broadcasts/apps/{creds.Options.BundleId}")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(BuildPayload(broadcast))
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("authorization", $"bearer {creds.Jwt}");
        request.Headers.TryAddWithoutValidation("apns-channel-id", channelId);
        request.Headers.TryAddWithoutValidation("apns-push-type", "liveactivity");
        request.Headers.TryAddWithoutValidation("apns-priority", broadcast.Priority == PushPriority.High ? "10" : "5");
        request.Headers.TryAddWithoutValidation("apns-expiration", (broadcast.Expiration?.ToUnixTimeSeconds() ?? 0).ToString());

        using var response = await httpClientFactory
            .CreateClient(ApnsProvider.HttpClientName)
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        var requestId = Header(response, "apns-request-id");
        if (response.IsSuccessStatusCode)
        {
            return new ApnsBroadcastResult
            {
                Status = PushDeliveryStatus.Success,
                HttpStatus = response.StatusCode,
                RequestId = requestId,
                UniqueId = Header(response, "apns-unique-id")
            };
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var reason = ApnsSender.ParseReason(body);
        var status = PushDeliveryStatus.Error;

        if (IsProviderTokenRejection(reason))
        {
            creds.Invalidate();
            logger.LogWarning("APNs rejected provider token ({Reason}) on broadcast; invalidated cache", reason);
        }
        else if (response.StatusCode == HttpStatusCode.TooManyRequests || reason == "TooManyRequests")
        {
            status = PushDeliveryStatus.RateLimited;
        }

        return new ApnsBroadcastResult
        {
            Status = status,
            Reason = reason ?? response.StatusCode.ToString(),
            HttpStatus = response.StatusCode,
            RequestId = requestId
        };
    }


    async Task<HttpResponseMessage> Manage(
        HttpMethod method,
        string resource,
        string? channelId,
        byte[]? body,
        PushEnvironment environment,
        string? appId,
        CancellationToken cancellationToken
    )
    {
        var creds = await credentials.Resolve(appId, cancellationToken).ConfigureAwait(false);
        var env = creds.Options.ForceEnvironment ?? environment;
        var host = env == PushEnvironment.Sandbox ? ManageSandboxHost : ManageProductionHost;

        using var request = new HttpRequestMessage(method, $"{host}/1/apps/{creds.Options.BundleId}/{resource}")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        request.Headers.TryAddWithoutValidation("authorization", $"bearer {creds.Jwt}");
        if (channelId is not null)
            request.Headers.TryAddWithoutValidation("apns-channel-id", channelId);

        var response = await httpClientFactory
            .CreateClient(ApnsProvider.HttpClientName)
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        // the reason is read again by EnsureSuccess - only peek here to drop a rejected JWT
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (IsProviderTokenRejection(ApnsSender.ParseReason(text)))
                creds.Invalidate();
        }
        return response;
    }


    static async Task EnsureSuccess(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        throw new ApnsChannelException(response.StatusCode, ApnsSender.ParseReason(body));
    }


    static bool IsProviderTokenRejection(string? reason)
        => reason is "ExpiredProviderToken" or "InvalidProviderToken" or "MissingProviderToken";


    static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;


    static byte[] WriteJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var w = new Utf8JsonWriter(buffer))
            write(w);

        return buffer.WrittenSpan.ToArray();
    }


    internal static byte[] BuildPayload(LiveActivityBroadcast b) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WritePropertyName("aps");
        w.WriteStartObject();

        w.WriteNumber("timestamp", (b.Timestamp ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds());
        w.WriteString("event", b.Event == LiveActivityBroadcastEvent.End ? "end" : "update");

        if (b.ContentState is { } state)
        {
            w.WritePropertyName("content-state");
            // validated by the writer - a malformed ContentState throws here rather than reaching APNs
            w.WriteRawValue(state);
        }

        if (b.StaleDate is { } stale)
            w.WriteNumber("stale-date", stale.ToUnixTimeSeconds());

        if (b.DismissalDate is { } dismissal)
            w.WriteNumber("dismissal-date", dismissal.ToUnixTimeSeconds());

        if (b.RelevanceScore is { } score)
            w.WriteNumber("relevance-score", score);

        if (b.AlertTitle is not null || b.AlertBody is not null)
        {
            w.WritePropertyName("alert");
            w.WriteStartObject();
            if (b.AlertTitle is not null) w.WriteString("title", b.AlertTitle);
            if (b.AlertBody is not null) w.WriteString("body", b.AlertBody);
            if (b.AlertSound is not null) w.WriteString("sound", b.AlertSound);
            w.WriteEndObject();
        }

        w.WriteEndObject(); // aps
        w.WriteEndObject();
    });
}
