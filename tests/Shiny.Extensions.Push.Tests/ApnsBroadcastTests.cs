using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Extensions.Push;
using Shiny.Extensions.Push.Apns;

namespace Shiny.Extensions.Push.Tests;


public class ApnsBroadcastTests
{
    static (IApnsBroadcastService Service, StubHttpHandler Stub) Build(Func<HttpRequestMessage, HttpResponseMessage> responder, string? key = null)
    {
        var stub = new StubHttpHandler(responder);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPushNotifications(b =>
        {
            void Configure(ApnsOptions o)
            {
                o.TeamId = "TEAM123456";
                o.KeyId = "KEY1234567";
                o.BundleId = key is null ? "com.example.app" : "com.example.other";
                using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                o.PrivateKey = ec.ExportPkcs8PrivateKeyPem();
            }

            if (key is null)
                b.AddApns(Configure);
            else
                b.AddApns(key, Configure);
        });
        services.AddHttpClient(ApnsProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);

        var sp = services.BuildServiceProvider();
        return (sp.GetRequiredService<IApnsBroadcastService>(), stub);
    }


    static string? Header(HttpRequestMessage r, string name)
        => r.Headers.TryGetValues(name, out var v) ? v.Single() : null;


    [Fact]
    public async Task CreateChannel_PostsToManagementHost_ReturnsChannelId()
    {
        string? body = null;
        var (service, stub) = Build(req =>
        {
            body = req.Content!.ReadAsStringAsync().Result;
            var r = new HttpResponseMessage(HttpStatusCode.Created);
            r.Headers.TryAddWithoutValidation("apns-channel-id", "dHN0LXNyY2gtY2hubA==");
            return r;
        });

        var id = await service.CreateChannel(ApnsChannelStoragePolicy.MostRecentMessageStored);

        Assert.Equal("dHN0LXNyY2gtY2hubA==", id);
        var req = stub.Requests.Single();
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://api-manage-broadcast.push.apple.com:2196/1/apps/com.example.app/channels", req.RequestUri!.ToString());
        Assert.StartsWith("bearer ", Header(req, "authorization"));

        var json = JsonDocument.Parse(body!).RootElement;
        Assert.Equal(1, json.GetProperty("message-storage-policy").GetInt32());
        Assert.Equal("LiveActivity", json.GetProperty("push-type").GetString());
    }


    [Fact]
    public async Task Sandbox_UsesSandboxManagementHost()
    {
        var (service, stub) = Build(_ => StubHttpHandler.Json(HttpStatusCode.OK, """{"channels":[]}"""));
        await service.ListChannels(PushEnvironment.Sandbox);
        Assert.Equal("https://api-manage-broadcast.sandbox.push.apple.com:2195/1/apps/com.example.app/all-channels", stub.Requests.Single().RequestUri!.ToString());
    }


    [Fact]
    public async Task ListChannels_ParsesChannelsArray()
    {
        var (service, _) = Build(_ => StubHttpHandler.Json(HttpStatusCode.OK, """{"channels":["a==","b=="]}"""));
        var list = await service.ListChannels();
        Assert.Equal(["a==", "b=="], list);
    }


    [Fact]
    public async Task GetChannel_SendsChannelHeader_ParsesPolicy()
    {
        var (service, stub) = Build(_ => StubHttpHandler.Json(HttpStatusCode.OK, """{"message-storage-policy":1,"push-type":"LiveActivity"}"""));
        var info = await service.GetChannel("abc==");

        Assert.NotNull(info);
        Assert.Equal(ApnsChannelStoragePolicy.MostRecentMessageStored, info!.StoragePolicy);
        Assert.Equal("LiveActivity", info.PushType);

        var req = stub.Requests.Single();
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("abc==", Header(req, "apns-channel-id"));
        Assert.EndsWith("/1/apps/com.example.app/channels", req.RequestUri!.ToString());
    }


    [Fact]
    public async Task GetChannel_NotFound_ReturnsNull()
    {
        var (service, _) = Build(_ => StubHttpHandler.Json(HttpStatusCode.NotFound, """{"reason":"ChannelNotRegistered"}"""));
        Assert.Null(await service.GetChannel("abc=="));
    }


    [Fact]
    public async Task DeleteChannel_SendsDelete()
    {
        var (service, stub) = Build(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        Assert.True(await service.DeleteChannel("abc=="));

        var req = stub.Requests.Single();
        Assert.Equal(HttpMethod.Delete, req.Method);
        Assert.Equal("abc==", Header(req, "apns-channel-id"));
    }


    [Fact]
    public async Task Management_Failure_ThrowsWithReason()
    {
        var (service, _) = Build(_ => StubHttpHandler.Json(HttpStatusCode.BadRequest, """{"reason":"BadMessageStoragePolicy"}"""));
        var ex = await Assert.ThrowsAsync<ApnsChannelException>(() => service.CreateChannel());
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal("BadMessageStoragePolicy", ex.Reason);
    }


    [Fact]
    public async Task Broadcast_HeadersPathAndPayload()
    {
        string? body = null;
        var (service, stub) = Build(req =>
        {
            body = req.Content!.ReadAsStringAsync().Result;
            var r = new HttpResponseMessage(HttpStatusCode.OK);
            r.Headers.TryAddWithoutValidation("apns-request-id", "req-1");
            r.Headers.TryAddWithoutValidation("apns-unique-id", "uniq-1");
            return r;
        });

        var ts = DateTimeOffset.FromUnixTimeSeconds(1685952000);
        var result = await service.Broadcast("chan==", new LiveActivityBroadcast
        {
            ContentState = """{"title":"2-1","data":{}}""",
            Timestamp = ts,
            StaleDate = ts.AddMinutes(10),
            AlertTitle = "Goal!",
            AlertBody = "Home scores"
        });

        Assert.True(result.IsSuccess);
        Assert.Equal("req-1", result.RequestId);
        Assert.Equal("uniq-1", result.UniqueId);

        var req = stub.Requests.Single();
        Assert.Equal("https://api.push.apple.com/4/broadcasts/apps/com.example.app", req.RequestUri!.ToString());
        Assert.Equal("chan==", Header(req, "apns-channel-id"));
        Assert.Equal("liveactivity", Header(req, "apns-push-type"));
        Assert.Equal("10", Header(req, "apns-priority"));
        Assert.Equal("0", Header(req, "apns-expiration"));
        Assert.Null(Header(req, "apns-topic"));

        var aps = JsonDocument.Parse(body!).RootElement.GetProperty("aps");
        Assert.Equal(1685952000, aps.GetProperty("timestamp").GetInt64());
        Assert.Equal("update", aps.GetProperty("event").GetString());
        Assert.Equal("2-1", aps.GetProperty("content-state").GetProperty("title").GetString());
        Assert.Equal(1685952600, aps.GetProperty("stale-date").GetInt64());
        Assert.Equal("Goal!", aps.GetProperty("alert").GetProperty("title").GetString());
    }


    [Fact]
    public async Task Broadcast_End_NormalPriority_Expiration()
    {
        var (service, stub) = Build(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var expires = DateTimeOffset.FromUnixTimeSeconds(1700000000);

        await service.Broadcast("chan==", new LiveActivityBroadcast
        {
            Event = LiveActivityBroadcastEvent.End,
            DismissalDate = expires,
            Priority = PushPriority.Normal,
            Expiration = expires
        }, PushEnvironment.Sandbox);

        var req = stub.Requests.Single();
        Assert.StartsWith("https://api.sandbox.push.apple.com/4/broadcasts/apps/", req.RequestUri!.ToString());
        Assert.Equal("5", Header(req, "apns-priority"));
        Assert.Equal("1700000000", Header(req, "apns-expiration"));
    }


    [Fact]
    public async Task Broadcast_UpdateWithoutContentState_Throws()
    {
        var (service, _) = Build(_ => new HttpResponseMessage(HttpStatusCode.OK));
        await Assert.ThrowsAsync<ArgumentException>(() => service.Broadcast("chan==", new LiveActivityBroadcast()));
    }


    [Fact]
    public void Payload_MalformedContentState_Throws()
        => Assert.ThrowsAny<JsonException>(() => ApnsBroadcastService.BuildPayload(new LiveActivityBroadcast { ContentState = "{not json" }));


    [Fact]
    public async Task Broadcast_Failure_MapsStatus()
    {
        var (service, _) = Build(_ => StubHttpHandler.Json(HttpStatusCode.TooManyRequests, """{"reason":"TooManyRequests"}"""));
        var result = await service.Broadcast("chan==", new LiveActivityBroadcast { ContentState = "{}" });
        Assert.Equal(PushDeliveryStatus.RateLimited, result.Status);
        Assert.Equal("TooManyRequests", result.Reason);
    }


    [Fact]
    public async Task KeyedApp_UsesThatAppsBundleId()
    {
        var (service, stub) = Build(_ => StubHttpHandler.Json(HttpStatusCode.OK, """{"channels":[]}"""), key: "other");
        await service.ListChannels(appId: "other");
        Assert.Contains("/1/apps/com.example.other/", stub.Requests.Single().RequestUri!.ToString());
    }


    [Fact]
    public async Task UnknownApp_Throws()
    {
        var (service, _) = Build(_ => new HttpResponseMessage(HttpStatusCode.OK));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ListChannels(appId: "nope"));
    }
}
