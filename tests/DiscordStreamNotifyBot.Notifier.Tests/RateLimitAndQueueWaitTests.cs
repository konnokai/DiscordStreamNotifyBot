using DiscordStreamNotifyBot;
using DiscordStreamNotifyBot.SharedService;
using System.Net;

namespace DiscordStreamNotifyBot.Notifier.Tests;

public class RateLimitAndQueueWaitTests
{
    [Fact]
    public async Task DiscordRetryPolicy_Discord5xx_RetriesOnceThenSucceeds()
    {
        int onRetryCalls = 0;
        int attempts = 0;
        var policy = DiscordRetryPolicy.Create((_, _) => Interlocked.Increment(ref onRetryCalls));

        await policy.ExecuteAsync(() =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new Discord.Net.HttpException(HttpStatusCode.InternalServerError, null, null, null, null);
            return Task.CompletedTask;
        });

        Assert.Equal(1, onRetryCalls);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void GetQueueWait_ParsesStreamEntryTimestamp()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000).AddSeconds(42);
        var wait = NotificationBusConsumer.GetQueueWait("1700000000000-3", now);
        Assert.Equal(TimeSpan.FromSeconds(42), wait);
    }

    [Fact]
    public void GetQueueWait_FutureTimestamp_ClampsToZero()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        var wait = NotificationBusConsumer.GetQueueWait("1700000060000-0", now);
        Assert.Equal(TimeSpan.Zero, wait);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc-0")]
    [InlineData("-1")]
    [InlineData("999999999999999999-0")]
    [InlineData("253402300800000-0")]
    public void GetQueueWait_MalformedOrOutOfRange_ReturnsNull(string entryId)
        => Assert.Null(NotificationBusConsumer.GetQueueWait(entryId, DateTimeOffset.UtcNow));
}
