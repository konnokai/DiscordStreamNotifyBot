using Discord.Net.Rest;
using DiscordStreamNotifyBot;
using System.Net;

namespace DiscordStreamNotifyBot.Notifier.Tests;

public class ObservingRestClientTests
{
    private sealed class FakeRestClient : IRestClient
    {
        public readonly Queue<Func<Task<RestResponse>>> Responses = new();
        public string LastMethod;
        public string LastEndpoint;
        public string LastJson;
        public IReadOnlyDictionary<string, object> LastMultipart;
        public CancellationToken LastCancelToken;
        public bool LastHeaderOnly;
        public string LastReason;
        public IEnumerable<KeyValuePair<string, IEnumerable<string>>> LastRequestHeaders;
        public int SendCallCount;
        public readonly List<(string, string)> SetHeaderCalls = [];
        public readonly List<CancellationToken> SetCancelTokenCalls = [];
        public bool Disposed;

        public void SetHeader(string key, string value) => SetHeaderCalls.Add((key, value));

        public void SetCancelToken(CancellationToken cancelToken) => SetCancelTokenCalls.Add(cancelToken);

        public void Dispose() => Disposed = true;

        public Task<RestResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken,
            bool headerOnly = false, string reason = null,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders = null)
        {
            SendCallCount++;
            LastMethod = method;
            LastEndpoint = endpoint;
            LastJson = null;
            LastMultipart = null;
            LastCancelToken = cancelToken;
            LastHeaderOnly = headerOnly;
            LastReason = reason;
            LastRequestHeaders = requestHeaders;
            return Next();
        }

        public Task<RestResponse> SendAsync(string method, string endpoint, string json, CancellationToken cancelToken,
            bool headerOnly = false, string reason = null,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders = null)
        {
            SendCallCount++;
            LastMethod = method;
            LastEndpoint = endpoint;
            LastJson = json;
            LastMultipart = null;
            LastCancelToken = cancelToken;
            LastHeaderOnly = headerOnly;
            LastReason = reason;
            LastRequestHeaders = requestHeaders;
            return Next();
        }

        public Task<RestResponse> SendAsync(string method, string endpoint,
            IReadOnlyDictionary<string, object> multipartParams, CancellationToken cancelToken,
            bool headerOnly = false, string reason = null,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders = null)
        {
            SendCallCount++;
            LastMethod = method;
            LastEndpoint = endpoint;
            LastJson = null;
            LastMultipart = multipartParams;
            LastCancelToken = cancelToken;
            LastHeaderOnly = headerOnly;
            LastReason = reason;
            LastRequestHeaders = requestHeaders;
            return Next();
        }

        private Task<RestResponse> Next()
            => Responses.Count > 0
                ? Responses.Dequeue()()
                : Task.FromResult(new RestResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream()));
    }

    private static RestResponse Response(HttpStatusCode statusCode, Dictionary<string, string> headers = null, Stream stream = null)
        => new(statusCode, headers ?? new Dictionary<string, string>(), stream ?? new MemoryStream());

    [Fact]
    public async Task SendAsync_JsonOverload_ForwardsEverythingAndReturnsSameResponse()
    {
        var stream = new MemoryStream();
        var headers = new Dictionary<string, string> { ["Retry-After"] = "7" };
        var inner = new FakeRestClient();
        inner.Responses.Enqueue(() => Task.FromResult(Response(HttpStatusCode.TooManyRequests, headers, stream)));
        var observed = new List<DiscordRateLimitObservation>();
        var client = new ObservingRestClient(inner, observed.Add);
        using var cts = new CancellationTokenSource();
        var requestHeaders = new List<KeyValuePair<string, IEnumerable<string>>>
        {
            new("X-Test", new[] { "v" })
        };

        var response = await client.SendAsync("POST", "channels/123/messages", "{\"a\":1}", cts.Token,
            headerOnly: true, reason: "audit", requestHeaders: requestHeaders);

        Assert.Same(stream, response.Stream);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Same(headers, response.Headers);
        Assert.Equal(0, stream.Position);
        Assert.Equal("POST", inner.LastMethod);
        Assert.Equal("channels/123/messages", inner.LastEndpoint);
        Assert.Equal("{\"a\":1}", inner.LastJson);
        Assert.Equal(cts.Token, inner.LastCancelToken);
        Assert.True(inner.LastHeaderOnly);
        Assert.Equal("audit", inner.LastReason);
        Assert.Same(requestHeaders, inner.LastRequestHeaders);

        var observation = Assert.Single(observed);
        Assert.Equal(DiscordRateLimitKind.Http429, observation.Kind);
        Assert.Equal("message", observation.Category);
        Assert.Equal(7.0, observation.RetryAfterSeconds);
    }

    [Fact]
    public async Task SendAsync_NoBodyOverload_ForwardsAndObserves503AsNone()
    {
        var inner = new FakeRestClient();
        inner.Responses.Enqueue(() => Task.FromResult(Response(
            HttpStatusCode.ServiceUnavailable,
            new Dictionary<string, string> { ["Retry-After"] = "7", ["X-RateLimit-Remaining"] = "0" })));
        var observed = new List<DiscordRateLimitObservation>();
        var client = new ObservingRestClient(inner, observed.Add);
        using var cts = new CancellationTokenSource();

        var response = await client.SendAsync("GET", "channels/1/messages", cts.Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(DiscordRateLimitKind.None, Assert.Single(observed).Kind);
    }

    [Fact]
    public async Task SendAsync_429WithoutRetryAfter_ObservedAs429WithoutSeconds()
    {
        var inner = new FakeRestClient();
        inner.Responses.Enqueue(() => Task.FromResult(Response(HttpStatusCode.TooManyRequests)));
        var observed = new List<DiscordRateLimitObservation>();
        var client = new ObservingRestClient(inner, observed.Add);

        await client.SendAsync("GET", "guilds/2/scheduled-events", CancellationToken.None);

        var observation = Assert.Single(observed);
        Assert.Equal(DiscordRateLimitKind.Http429, observation.Kind);
        Assert.Equal("scheduled_event", observation.Category);
        Assert.Null(observation.RetryAfterSeconds);
    }

    [Fact]
    public async Task SendAsync_MultipartOverload_ForwardsSameParams()
    {
        var inner = new FakeRestClient();
        inner.Responses.Enqueue(() => Task.FromResult(Response(
            HttpStatusCode.OK,
            new Dictionary<string, string> { ["X-RateLimit-Remaining"] = "0" })));
        var observed = new List<DiscordRateLimitObservation>();
        var client = new ObservingRestClient(inner, observed.Add);
        var multipart = new Dictionary<string, object> { ["file"] = new MemoryStream() };

        var response = await client.SendAsync("POST", "channels/9/messages", multipart, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Same(multipart, inner.LastMultipart);
        Assert.Equal(DiscordRateLimitKind.BucketExhausted, Assert.Single(observed).Kind);
    }

    [Fact]
    public void SetHeaderSetCancelTokenDispose_ForwardToInner()
    {
        var inner = new FakeRestClient();
        var client = new ObservingRestClient(inner, _ => { });
        using var cts = new CancellationTokenSource();

        client.SetHeader("Authorization", "Bot x");
        client.SetCancelToken(cts.Token);
        client.Dispose();

        Assert.Equal(("Authorization", "Bot x"), Assert.Single(inner.SetHeaderCalls));
        Assert.Equal(cts.Token, Assert.Single(inner.SetCancelTokenCalls));
        Assert.True(inner.Disposed);
    }

    [Fact]
    public async Task SendAsync_ObserverThrows_ResponseStillReturned()
    {
        var stream = new MemoryStream();
        var inner = new FakeRestClient();
        inner.Responses.Enqueue(() => Task.FromResult(Response(HttpStatusCode.TooManyRequests, stream: stream)));
        var client = new ObservingRestClient(inner, _ => throw new InvalidOperationException("observer boom"));

        var response = await client.SendAsync("GET", "channels/1/messages", CancellationToken.None);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Same(stream, response.Stream);
    }

    [Fact]
    public async Task SendAsync_InnerThrows_PropagatesWithoutObservation()
    {
        var inner = new FakeRestClient();
        inner.Responses.Enqueue(() => Task.FromException<RestResponse>(new HttpRequestException("down")));
        var observed = new List<DiscordRateLimitObservation>();
        var client = new ObservingRestClient(inner, observed.Add);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.SendAsync("GET", "channels/1/messages", CancellationToken.None));
        Assert.Empty(observed);
    }

    [Fact]
    public void LogThrottle_FirstPerScopeCategoryImmediateThenWindowBlocks()
    {
        var now = DateTimeOffset.UtcNow;
        var throttle = new DiscordRateLimitLogThrottle(() => now, TimeSpan.FromMinutes(1));

        Assert.True(throttle.TryAcquire("route", "message"));
        Assert.False(throttle.TryAcquire("route", "message"));
        Assert.True(throttle.TryAcquire("global", "message"));
        Assert.True(throttle.TryAcquire("route", "crosspost"));

        now = now.AddSeconds(59);
        Assert.False(throttle.TryAcquire("route", "message"));

        now = now.AddSeconds(1);
        Assert.True(throttle.TryAcquire("route", "message"));
    }
}
