using DiscordStreamNotifyBot;
using System.Net;

namespace DiscordStreamNotifyBot.Notifier.Tests;

public class DiscordRateLimitObservationTests
{
    private static Dictionary<string, string> Headers(params (string Key, string Value)[] headers)
        => headers.ToDictionary(h => h.Key, h => h.Value);

    [Fact]
    public void Classify_Status429WithRetryAfter_IsHttp429WithSeconds()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.TooManyRequests,
            Headers(("Retry-After", "7"), ("X-RateLimit-Remaining", "0")),
            "channels/123456789/messages");

        Assert.Equal(DiscordRateLimitKind.Http429, observation.Kind);
        Assert.Equal("route", observation.Scope);
        Assert.Equal("message", observation.Category);
        Assert.Equal(7.0, observation.RetryAfterSeconds);
    }

    [Fact]
    public void Classify_Status429Global_ScopeIsGlobal()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.TooManyRequests,
            Headers(("X-RateLimit-Global", "true"), ("Retry-After", "65")),
            "channels/1/messages");

        Assert.Equal(DiscordRateLimitKind.Http429, observation.Kind);
        Assert.Equal("global", observation.Scope);
        Assert.Equal(65.0, observation.RetryAfterSeconds);
    }

    [Fact]
    public void Classify_Status429WithoutRetryAfter_StillHttp429WithoutSeconds()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.TooManyRequests,
            Headers(("X-RateLimit-Remaining", "0")),
            "channels/1/messages");

        Assert.Equal(DiscordRateLimitKind.Http429, observation.Kind);
        Assert.Null(observation.RetryAfterSeconds);
    }

    [Fact]
    public void Classify_Status429WithInvalidRetryAfter_StillHttp429WithoutSeconds()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.TooManyRequests,
            Headers(("Retry-After", "soon")),
            "channels/1/messages");

        Assert.Equal(DiscordRateLimitKind.Http429, observation.Kind);
        Assert.Null(observation.RetryAfterSeconds);
    }

    [Fact]
    public void Classify_Status429WithDecimalRetryAfter_RecordsDecimalSeconds()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.TooManyRequests,
            Headers(("Retry-After", "1.5")),
            "channels/1/messages");

        Assert.Equal(1.5, observation.RetryAfterSeconds);
    }

    [Fact]
    public void Classify_Status503WithRetryAfter_IsNotHttp429()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.ServiceUnavailable,
            Headers(("Retry-After", "7"), ("X-RateLimit-Remaining", "0")),
            "channels/1/messages");

        Assert.Equal(DiscordRateLimitKind.None, observation.Kind);
        Assert.Null(observation.RetryAfterSeconds);
    }

    [Fact]
    public void Classify_SuccessWithRemainingZero_IsBucketExhausted()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.OK,
            Headers(("X-RateLimit-Remaining", "0")),
            "channels/1/messages");

        Assert.Equal(DiscordRateLimitKind.BucketExhausted, observation.Kind);
    }

    [Fact]
    public void Classify_ErrorWithRemainingZero_IsNotBucketExhausted()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.InternalServerError,
            Headers(("X-RateLimit-Remaining", "0")),
            "channels/1/messages");

        Assert.Equal(DiscordRateLimitKind.None, observation.Kind);
    }

    [Fact]
    public void Classify_SuccessWithRemaining_IsNone()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.OK,
            Headers(("X-RateLimit-Remaining", "3")),
            "channels/1/messages");

        Assert.Equal(DiscordRateLimitKind.None, observation.Kind);
    }

    [Fact]
    public void Classify_NullHeaders_Status429StillCounted()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.TooManyRequests, null, "channels/1/messages");

        Assert.Equal(DiscordRateLimitKind.Http429, observation.Kind);
        Assert.Equal("route", observation.Scope);
        Assert.Null(observation.RetryAfterSeconds);
    }

    [Theory]
    [InlineData("channels/999/messages/888/crosspost", "crosspost")]
    [InlineData("guilds/999/scheduled-events", "scheduled_event")]
    [InlineData("guilds/999/scheduled-events/888", "scheduled_event")]
    [InlineData("channels/999/messages", "message")]
    [InlineData("users/@me/channels/999/messages", "message")]
    [InlineData("guilds/999/channels", "other")]
    [InlineData(null, "other")]
    [InlineData("", "other")]
    public void CategorizeEndpoint_KnownRoutes(string endpoint, string expected)
        => Assert.Equal(expected, DiscordRateLimitObservation.CategorizeEndpoint(endpoint));

    [Fact]
    public void Classify_EndpointWithIds_NeverLeaksIntoObservation()
    {
        var observation = DiscordRateLimitObservation.Classify(
            HttpStatusCode.TooManyRequests,
            Headers(("Retry-After", "2"), ("X-RateLimit-Bucket", "abc123bucket")),
            "channels/123456789012345678/messages");

        var rendered = $"{observation.Scope}/{observation.Category}";
        Assert.DoesNotContain("123456789012345678", rendered);
        Assert.DoesNotContain("abc123bucket", rendered);
        Assert.Contains(observation.Category, DiscordRateLimitObservation.Categories);
        Assert.Contains(observation.Scope, DiscordRateLimitObservation.Scopes);
    }
}
