using DiscordStreamNotifyBot;
using DiscordStreamNotifyBot.SharedService;
using System.Collections.Concurrent;

namespace DiscordStreamNotifyBot.Notifier.Tests;

public class NotificationDeliveryProgressTests
{
    private static NotificationDeliveryProgress CreateProgress(
        Func<string, string, Task> saveAsync = null,
        Dictionary<string, string> completed = null)
        => new(completed ?? new Dictionary<string, string>(),
            saveAsync ?? ((_, _) => Task.CompletedTask));

    [Fact]
    public async Task RunAsync_ConcurrentSameStep_ExecutesActionOnce()
    {
        var progress = CreateProgress();
        int executions = 0;

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => progress.RunAsync("message:1:2", async () =>
        {
            Interlocked.Increment(ref executions);
            await Task.Delay(20);
            return "7";
        })));

        Assert.Equal(1, executions);
        Assert.All(results, r => Assert.Equal("7", r));
    }

    [Fact]
    public async Task RunAsync_ConcurrentDifferentSteps_AllSaved()
    {
        var saved = new ConcurrentBag<string>();
        var progress = CreateProgress((step, _) =>
        {
            saved.Add(step);
            return Task.CompletedTask;
        });

        await Task.WhenAll(Enumerable.Range(0, 32).Select(i => progress.RunAsync($"message:t{i}", async () =>
        {
            await Task.Delay(5);
            return i.ToString();
        })));

        Assert.Equal(32, saved.Count);
        Assert.Equal(32, saved.Distinct().Count());
    }

    [Fact]
    public async Task RunAsync_SaveFailsAfterAction_RetryOnlyResavesCheckpointNotAction()
    {
        int saveAttempts = 0;
        var progress = CreateProgress((_, _) =>
        {
            return Interlocked.Increment(ref saveAttempts) == 1
                ? Task.FromException(new InvalidOperationException("redis down"))
                : Task.CompletedTask;
        });
        int executions = 0;
        Func<Task<string>> action = () =>
        {
            Interlocked.Increment(ref executions);
            return Task.FromResult("9");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => progress.RunAsync("message:t", action));
        string result = await progress.RunAsync("message:t", action);

        Assert.Equal("9", result);
        Assert.Equal(1, executions);
        Assert.Equal(2, saveAttempts);
    }

    [Fact]
    public async Task Fail_Concurrent_ThrowIfFailedAggregatesAll()
    {
        var progress = CreateProgress();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() =>
            progress.Fail(new InvalidOperationException($"e{i}")))));

        var ex = Assert.Throws<AggregateException>(() => progress.ThrowIfFailed());
        Assert.Equal(20, ex.InnerExceptions.Count);
    }

    [Fact]
    public void ThrowIfFailed_NoFailures_DoesNotThrow()
    {
        var progress = CreateProgress();
        progress.ThrowIfFailed();
    }

    [Fact]
    public async Task CompleteAsync_RespectsPreloadedCompleted()
    {
        var progress = CreateProgress(completed: new Dictionary<string, string> { ["done:t1"] = "1" });
        Assert.True(progress.IsComplete("t1"));
        Assert.False(progress.IsComplete("t2"));
        await progress.CompleteAsync("t2");
        Assert.True(progress.IsComplete("t2"));
    }

    [Fact]
    public async Task VariantCache_ConcurrentGet_BuildsEachLocaleOnce()
    {
        int builds = 0;
        var cache = new NotificationVariantCache<string>(locale =>
        {
            Interlocked.Increment(ref builds);
            return "variant-" + locale;
        });

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(i =>
            Task.Run(() => cache.Get(i % 2 == 0 ? "zh-TW" : "en-US"))));

        Assert.Equal(2, builds);
        Assert.All(results, r => Assert.StartsWith("variant-", r));
    }
}
