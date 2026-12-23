using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Extensions.Push;
using Shiny.Extensions.Push.Apns;
using Shiny.Extensions.Push.Fcm;
using Shiny.Extensions.Push.Location;

namespace Shiny.Extensions.Push.Tests;


public class LocationQueryTests
{
    static readonly byte[] Key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
    static readonly Uri BaseUri = new("https://api.example.com/location-replies");

    static DeviceRegistration Ios => new() { DeviceToken = "loc-token", Platform = DevicePlatform.iOS };
    static DeviceRegistration Android => new() { DeviceToken = "fcm-token", Platform = DevicePlatform.Android };


    sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => this.Now;
    }


    sealed class CapturingProvider(PushDeliveryStatus status = PushDeliveryStatus.Success) : IPushProvider
    {
        public readonly List<(PushNotification Notification, DeviceRegistration Target)> Sent = [];
        public TaskCompletionSource<PushNotification> SentSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Identifier => "capture";
        public bool CanDeliver(DeviceRegistration registration) => true;

        public Task<PushDeliveryResult> Send(PushNotification notification, DeviceRegistration registration, CancellationToken cancellationToken = default)
        {
            lock (this.Sent)
                this.Sent.Add((notification, registration));

            this.SentSignal.TrySetResult(notification);
            return Task.FromResult(status == PushDeliveryStatus.Success
                ? PushDeliveryResult.Success(registration)
                : PushDeliveryResult.Failed(registration, status, "nope"));
        }
    }


    sealed class RecordingHandler : ILocationReplyHandler
    {
        public static readonly List<LocationReply> Replies = [];

        public Task OnReply(LocationReply reply, CancellationToken cancellationToken = default)
        {
            lock (Replies)
                Replies.Add(reply);
            return Task.CompletedTask;
        }
    }


    static (ILocationQueryService Service, CapturingProvider Provider, ManualTime Time, IServiceProvider Services) Build(PushDeliveryStatus status = PushDeliveryStatus.Success)
    {
        var provider = new CapturingProvider(status);
        var time = new ManualTime();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddPushNotifications(b => b
            .AddLocationQueries(o =>
            {
                o.ReplyBaseUri = BaseUri;
                o.SigningKey = Key;
            })
            .AddLocationReplyHandler<RecordingHandler>()
        );
        services.AddSingleton<IPushProvider>(provider);

        var sp = services.BuildServiceProvider();
        return (sp.GetRequiredService<ILocationQueryService>(), provider, time, sp);
    }


    static (string Q, string Exp, string Sig) Parse(Uri uri)
    {
        var parts = uri.Query.TrimStart('?')
            .Split('&')
            .Select(x => x.Split('=', 2))
            .ToDictionary(x => x[0], x => Uri.UnescapeDataString(x[1]));
        return (parts["q"], parts["exp"], parts["sig"]);
    }


    static LocationReply Reply(string queryId) => new()
    {
        QueryId = queryId,
        Outcome = LocationReplyOutcome.Ok,
        Latitude = 43.65,
        Longitude = -79.38,
        HorizontalAccuracy = 12,
        Timestamp = DateTimeOffset.UtcNow,
        Platform = "ios"
    };


    // ---- signing ----

    [Fact]
    public void Signer_RoundTrips()
    {
        var now = DateTimeOffset.UtcNow;
        var uri = LocationQuerySigner.CreateReplyUri(BaseUri, "abc", now.AddMinutes(1), Key);
        var (q, exp, sig) = Parse(uri);

        Assert.StartsWith("https://api.example.com/location-replies?q=abc&exp=", uri.AbsoluteUri);
        Assert.Equal("abc", q);
        Assert.Equal(LocationReplyStatus.Accepted, LocationQuerySigner.Verify(q, exp, sig, Key, now));
    }


    [Fact]
    public void Signer_MatchesContractFormula()
    {
        // base64url(HMACSHA256(key, utf8(queryId + "." + exp))), no padding
        var mac = HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes("q1.1700000000"));
        var expected = Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expected, LocationQuerySigner.Sign("q1", 1700000000, Key));
    }


    [Fact]
    public void Signer_AppendsToExistingQuery()
    {
        var uri = LocationQuerySigner.CreateReplyUri(new Uri("https://x.test/r?tenant=7"), "abc", DateTimeOffset.UtcNow, Key);
        Assert.StartsWith("https://x.test/r?tenant=7&q=abc&exp=", uri.AbsoluteUri);
    }


    [Fact]
    public void Signer_Expired()
    {
        var now = DateTimeOffset.UtcNow;
        var (q, exp, sig) = Parse(LocationQuerySigner.CreateReplyUri(BaseUri, "abc", now.AddSeconds(-1), Key));
        Assert.Equal(LocationReplyStatus.Expired, LocationQuerySigner.Verify(q, exp, sig, Key, now));
    }


    [Fact]
    public void Signer_TamperedQueryIdOrExpiry_IsInvalid()
    {
        var now = DateTimeOffset.UtcNow;
        var (q, exp, sig) = Parse(LocationQuerySigner.CreateReplyUri(BaseUri, "abc", now.AddMinutes(1), Key));

        Assert.Equal(LocationReplyStatus.InvalidSignature, LocationQuerySigner.Verify("abd", exp, sig, Key, now));
        Assert.Equal(LocationReplyStatus.InvalidSignature, LocationQuerySigner.Verify(q, (long.Parse(exp) + 3600).ToString(), sig, Key, now));
        Assert.Equal(LocationReplyStatus.InvalidSignature, LocationQuerySigner.Verify(q, exp, "A" + sig[1..], Key, now));
        Assert.Equal(LocationReplyStatus.InvalidSignature, LocationQuerySigner.Verify(q, exp, sig, Enumerable.Repeat((byte)9, 32).ToArray(), now));
        Assert.Equal(LocationReplyStatus.InvalidSignature, LocationQuerySigner.Verify(q, exp, "!!!", Key, now));
    }


    [Fact]
    public void Signer_Malformed()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(LocationReplyStatus.Malformed, LocationQuerySigner.Verify(null, "1", "x", Key, now));
        Assert.Equal(LocationReplyStatus.Malformed, LocationQuerySigner.Verify("q", "soon", "x", Key, now));
        Assert.Equal(LocationReplyStatus.Malformed, LocationQuerySigner.Verify("q", "1", null, Key, now));
    }


    [Fact]
    public void Signer_ShortKey_Throws()
        => Assert.Throws<ArgumentException>(() => LocationQuerySigner.Sign("q", 1, new byte[16]));


    // ---- wire payloads ----

    static (IPushProvider Provider, StubHttpHandler Stub, Func<string?> Body) BuildApns()
    {
        string? body = null;
        var stub = new StubHttpHandler(req =>
        {
            body = req.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPushNotifications(b => b.AddApns(o =>
        {
            o.TeamId = "TEAM123456";
            o.KeyId = "KEY1234567";
            o.BundleId = "com.example.app";
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            o.PrivateKey = ec.ExportPkcs8PrivateKeyPem();
        }));
        services.AddHttpClient(ApnsProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
        var sp = services.BuildServiceProvider();
        return (sp.GetServices<IPushProvider>().OfType<ApnsProvider>().Single(), stub, () => body);
    }


    [Fact]
    public async Task Ios_HeadersAndBody()
    {
        var (provider, stub, getBody) = BuildApns();
        var notification = LocationQueryPush.CreateNotification("q-1", new Uri("https://api.example.com/r?q=q-1"), new Dictionary<string, string> { ["requestedBy"] = "mom" });

        await provider.Send(notification, Ios);

        var req = stub.Requests.Single();
        var body = getBody()!;
        Assert.Equal("https://api.push.apple.com/3/device/loc-token", req.RequestUri!.ToString());
        Assert.Equal("location", req.Headers.GetValues("apns-push-type").Single());
        Assert.Equal("com.example.app.location-query", req.Headers.GetValues("apns-topic").Single());
        Assert.Equal("10", req.Headers.GetValues("apns-priority").Single());

        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal(JsonValueKind.Object, root.GetProperty("aps").ValueKind);
        Assert.Empty(root.GetProperty("aps").EnumerateObject());
        Assert.Equal("q-1", root.GetProperty("shinyLocationQueryId").GetString());
        Assert.Equal("https://api.example.com/r?q=q-1", root.GetProperty("shinyLocationQueryReplyUri").GetString());
        Assert.Equal("mom", root.GetProperty("requestedBy").GetString());
    }


    [Fact]
    public void Android_DataOnlyHighPriority()
    {
        var notification = LocationQueryPush.CreateNotification("q-1", new Uri("https://api.example.com/r"), new Dictionary<string, string> { ["requestedBy"] = "mom" });
        var bytes = FcmPayloadBuilder.Build(notification, "fcm-token");
        var message = JsonDocument.Parse(bytes).RootElement.GetProperty("message");

        Assert.Equal("fcm-token", message.GetProperty("token").GetString());
        Assert.False(message.TryGetProperty("notification", out _));
        Assert.Equal("HIGH", message.GetProperty("android").GetProperty("priority").GetString());
        Assert.False(message.GetProperty("android").TryGetProperty("notification", out _));

        var data = message.GetProperty("data");
        Assert.Equal("q-1", data.GetProperty("shinyLocationQueryId").GetString());
        Assert.Equal("https://api.example.com/r", data.GetProperty("shinyLocationQueryReplyUri").GetString());
        Assert.Equal("mom", data.GetProperty("requestedBy").GetString());
    }


    [Fact]
    public void ExtraData_CannotOverrideContractKeys()
    {
        var n = LocationQueryPush.CreateNotification("real", new Uri("https://x.test/r"), new Dictionary<string, string>
        {
            [LocationQueryPush.QueryIdKey] = "forged",
            [LocationQueryPush.ReplyUriKey] = "https://evil.test"
        });
        Assert.Equal("real", n.Data[LocationQueryPush.QueryIdKey]);
        Assert.Equal("https://x.test/r", n.Data[LocationQueryPush.ReplyUriKey]);
    }


    [Fact]
    public async Task SendLocationQuery_RejectsOtherPlatforms()
    {
        var (service, _, _, _) = Build();
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.SendLocationQuery(new DeviceRegistration { DeviceToken = "x", Platform = DevicePlatform.Windows }, "q", BaseUri));
    }


    // ---- reply JSON ----

    [Fact]
    public void Reply_Json_CamelCaseAndOutcomeStrings()
    {
        const string json = """
            {"queryId":"q1","outcome":"timeout","latitude":null,"longitude":null,"horizontalAccuracy":null,"altitude":null,
             "verticalAccuracy":null,"speed":null,"course":null,"timestamp":null,"platform":"android"}
            """;
        var reply = JsonSerializer.Deserialize(json, LocationQueryJsonContext.Default.LocationReply)!;
        Assert.Equal(LocationReplyOutcome.Timeout, reply.Outcome);
        Assert.Equal("android", reply.Platform);

        var ok = JsonSerializer.Serialize(Reply("q2"), LocationQueryJsonContext.Default.LocationReply);
        var root = JsonDocument.Parse(ok).RootElement;
        Assert.Equal("ok", root.GetProperty("outcome").GetString());
        Assert.Equal(43.65, root.GetProperty("latitude").GetDouble());
        Assert.True(root.TryGetProperty("verticalAccuracy", out _));
    }


    // ---- correlation ----

    [Fact]
    public async Task Ask_CompletesWhenReplyArrives()
    {
        var (service, provider, _, _) = Build();
        var ask = service.Ask(Android, TimeSpan.FromSeconds(10));

        var sent = await provider.SentSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var replyUri = new Uri(sent.Data[LocationQueryPush.ReplyUriKey]);
        var (q, exp, sig) = Parse(replyUri);
        Assert.Equal(q, sent.Data[LocationQueryPush.QueryIdKey]);
        Assert.StartsWith(BaseUri.AbsoluteUri, replyUri.AbsoluteUri);

        Assert.Equal(LocationReplyStatus.Accepted, await service.AcceptReply(q, exp, sig, Reply(q)));

        var reply = await ask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(reply);
        Assert.Equal(43.65, reply!.Latitude);
    }


    [Fact]
    public async Task Ask_TimesOut_ReturnsNull()
    {
        var (service, _, _, _) = Build();
        var reply = await service.Ask(Ios, TimeSpan.FromMilliseconds(100));
        Assert.Null(reply);
    }


    [Fact]
    public async Task Ask_SendFailure_Throws()
    {
        var (service, _, _, _) = Build(PushDeliveryStatus.TokenExpired);
        var ex = await Assert.ThrowsAsync<LocationQueryException>(() => service.Ask(Ios, TimeSpan.FromSeconds(5)));
        Assert.Equal(PushDeliveryStatus.TokenExpired, ex.Result.Status);
    }


    [Fact]
    public async Task AcceptReply_DeDuplicates_AndRunsHandlersOnce()
    {
        var (service, _, _, _) = Build();
        var queryId = Guid.NewGuid().ToString("N");
        var (q, exp, sig) = Parse(service.CreateReplyUri(queryId, TimeSpan.FromMinutes(1)));

        Assert.Equal(LocationReplyStatus.Accepted, await service.AcceptReply(q, exp, sig, Reply(q)));
        Assert.Equal(LocationReplyStatus.Duplicate, await service.AcceptReply(q, exp, sig, Reply(q)));

        lock (RecordingHandler.Replies)
            Assert.Single(RecordingHandler.Replies, x => x.QueryId == queryId);
    }


    [Fact]
    public async Task AcceptReply_Expired_And_Tampered_And_Mismatch()
    {
        var (service, _, time, _) = Build();
        var (q, exp, sig) = Parse(service.CreateReplyUri("abc", TimeSpan.FromSeconds(30)));

        Assert.Equal(LocationReplyStatus.InvalidSignature, await service.AcceptReply("abd", exp, sig, Reply("abd")));
        Assert.Equal(LocationReplyStatus.Malformed, await service.AcceptReply(q, exp, sig, Reply("someone-else")));

        time.Now = time.Now.AddMinutes(1);
        Assert.Equal(LocationReplyStatus.Expired, await service.AcceptReply(q, exp, sig, Reply(q)));
    }


    // ---- endpoint ----

    static async Task<int> Post(IServiceProvider services, string queryString, string? body, string contentType = "application/json")
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "POST";
        context.Request.QueryString = new QueryString(queryString);
        context.Request.ContentType = contentType;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body ?? ""));

        await LocationQueryEndpoints.HandleReply(context);
        return context.Response.StatusCode;
    }


    [Fact]
    public async Task Endpoint_StatusCodes()
    {
        var (service, _, time, sp) = Build();
        var queryId = Guid.NewGuid().ToString("N");
        var uri = service.CreateReplyUri(queryId, TimeSpan.FromSeconds(30));
        var json = JsonSerializer.Serialize(Reply(queryId), LocationQueryJsonContext.Default.LocationReply);

        Assert.Equal(415, await Post(sp, uri.Query, json, "text/plain"));
        Assert.Equal(400, await Post(sp, uri.Query, "{nope"));
        Assert.Equal(403, await Post(sp, uri.Query.Replace("q=" + queryId, "q=" + queryId + "x"), json));
        Assert.Equal(204, await Post(sp, uri.Query, json));
        Assert.Equal(204, await Post(sp, uri.Query, json)); // duplicate - still 2xx so the device stops retrying

        var late = service.CreateReplyUri("late", TimeSpan.FromSeconds(1));
        time.Now = time.Now.AddMinutes(1);
        var lateJson = JsonSerializer.Serialize(Reply("late"), LocationQueryJsonContext.Default.LocationReply);
        Assert.Equal(410, await Post(sp, late.Query, lateJson));
    }
}
