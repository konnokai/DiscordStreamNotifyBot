using DiscordStreamNotifyBot;
using System.Collections.Concurrent;

namespace DiscordStreamNotifyBot.Notifier.Tests;

public class ParallelChannelDeliveryTests
{
    private sealed record WorkItem(int Id, ulong ChannelId);

    [Fact]
    public async Task RunAsync_DifferentChannels_RunsInParallelUpToLimit()
    {
        var items = Enumerable.Range(0, 30).Select(i => new WorkItem(i, (ulong)i)).ToList();
        int current = 0;
        int maxObserved = 0;
        var sync = new object();

        await ParallelChannelDelivery.RunAsync(items, x => x.ChannelId, async _ =>
        {
            int now = Interlocked.Increment(ref current);
            lock (sync)
                maxObserved = Math.Max(maxObserved, now);
            await Task.Delay(60);
            Interlocked.Decrement(ref current);
        });

        Assert.True(maxObserved <= ParallelChannelDelivery.DefaultMaxParallelChannels,
            $"同時並行數 {maxObserved} 超過上限 {ParallelChannelDelivery.DefaultMaxParallelChannels}");
        Assert.True(maxObserved > 1, $"應有並行，實際最大同時數 {maxObserved}");
    }

    [Fact]
    public async Task RunAsync_SameChannel_RunsSequentiallyInInputOrder()
    {
        var items = Enumerable.Range(0, 8).Select(i => new WorkItem(i, 42UL)).ToList();
        var started = new ConcurrentQueue<int>();
        int current = 0;
        int maxObserved = 0;

        await ParallelChannelDelivery.RunAsync(items, x => x.ChannelId, async item =>
        {
            int now = Interlocked.Increment(ref current);
            Interlocked.Exchange(ref maxObserved, Math.Max(maxObserved, now));
            started.Enqueue(item.Id);
            await Task.Delay(15);
            Interlocked.Decrement(ref current);
        });

        Assert.Equal(1, maxObserved);
        Assert.Equal(items.Select(x => x.Id), started);
    }

    [Fact]
    public async Task RunAsync_MixedChannels_SameChannelStaysSequentialOthersComplete()
    {
        var items = new List<WorkItem>();
        for (int i = 0; i < 5; i++)
        {
            items.Add(new WorkItem(i * 2, 1UL));
            items.Add(new WorkItem(i * 2 + 1, 2UL));
        }
        var channel1Order = new ConcurrentQueue<int>();
        var completed = new ConcurrentBag<int>();

        await ParallelChannelDelivery.RunAsync(items, x => x.ChannelId, async item =>
        {
            await Task.Delay(10);
            completed.Add(item.Id);
            if (item.ChannelId == 1UL)
                channel1Order.Enqueue(item.Id);
        });

        Assert.Equal(10, completed.Count);
        Assert.Equal(new[] { 0, 2, 4, 6, 8 }, channel1Order);
    }

    [Fact]
    public async Task RunAsync_OneGroupThrows_OtherGroupsStillComplete()
    {
        var items = new List<WorkItem>
        {
            new(0, 1UL),
            new(1, 2UL),
            new(2, 2UL),
            new(3, 3UL),
        };
        var completed = new ConcurrentBag<int>();

        // 僅一組失敗時原樣拋出該例外，不包 AggregateException。
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ParallelChannelDelivery.RunAsync(items, x => x.ChannelId, async item =>
        {
            await Task.Delay(5);
            if (item.ChannelId == 1UL)
                throw new InvalidOperationException("boom");
            completed.Add(item.Id);
        }));

        Assert.Contains("boom", ex.ToString());
        Assert.Equal(new[] { 1, 2, 3 }, completed.OrderBy(x => x));
    }

    [Fact]
    public async Task RunAsync_MultipleGroupsThrow_AggregateContainsAllExceptions()
    {
        var items = new List<WorkItem>
        {
            new(0, 1UL),
            new(1, 2UL),
            new(2, 3UL),
        };
        var completed = new ConcurrentBag<int>();

        var ex = await Assert.ThrowsAsync<AggregateException>(() => ParallelChannelDelivery.RunAsync(items, x => x.ChannelId, async item =>
        {
            await Task.Delay(5);
            if (item.Id == 2)
            {
                completed.Add(item.Id);
                return;
            }
            throw new InvalidOperationException($"boom-{item.Id}");
        }));

        Assert.Equal(2, ex.InnerExceptions.Count);
        Assert.Contains(ex.InnerExceptions, e => e.Message.Contains("boom-0"));
        Assert.Contains(ex.InnerExceptions, e => e.Message.Contains("boom-1"));
        Assert.Equal(new[] { 2 }, completed.OrderBy(x => x));
    }

    [Fact]
    public async Task RunAsync_OnlyCancellation_PropagatesCancellation()
    {
        var items = new List<WorkItem> { new(0, 1UL) };

        // 取消時 allGroups.Exception 為 null，await 原樣拋出取消，不得變成 NullReferenceException。
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ParallelChannelDelivery.RunAsync(items, x => x.ChannelId, _ => throw new TaskCanceledException("cancelled")));
    }

    [Fact]
    public async Task RunAsync_InvalidMaxParallelism_Throws()
    {
        var items = new List<WorkItem> { new(0, 1UL) };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            ParallelChannelDelivery.RunAsync(items, x => x.ChannelId, _ => Task.CompletedTask, 0));
    }
}
