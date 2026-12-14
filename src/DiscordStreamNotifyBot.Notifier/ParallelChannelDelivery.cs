namespace DiscordStreamNotifyBot
{
    /// <summary>
    /// 同一事件內跨 Discord 頻道並行發送：不同頻道分組可同時進行（上限 <paramref name="maxParallelChannels"/> 組），
    /// 同頻道分組內的目標維持原本順序循序執行，避免同一頻道收到訊息的先後次序被打亂。
    /// 分組順序保留輸入的首次出現順序；某一組拋例外不會取消其他組。await Task.WhenAll 只會拋出其中一個例外，
    /// 故完成後檢查聚合結果：僅一組失敗時原樣拋出該例外，多組失敗時以 AggregateException 保留全部例外供上層記錄。
    /// 上層依既有 checkpoint 與重播機制只補送未完成目標。
    /// </summary>
    internal static class ParallelChannelDelivery
    {
        /// <summary>每個 shard、每個 YouTube 事件最多同時發送的不同頻道數。</summary>
        internal const int DefaultMaxParallelChannels = 10;

        internal static async Task RunAsync<T>(IReadOnlyList<T> items, Func<T, ulong> channelKeySelector,
            Func<T, Task> runAsync, int maxParallelChannels = DefaultMaxParallelChannels)
        {
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(channelKeySelector);
            ArgumentNullException.ThrowIfNull(runAsync);
            if (maxParallelChannels < 1)
                throw new ArgumentOutOfRangeException(nameof(maxParallelChannels), maxParallelChannels, "並行數至少為 1。");

            var groups = new Dictionary<ulong, List<T>>();
            var groupOrder = new List<ulong>();
            foreach (var item in items)
            {
                ulong channelKey = channelKeySelector(item);
                if (!groups.TryGetValue(channelKey, out var group))
                {
                    group = new List<T>();
                    groups.Add(channelKey, group);
                    groupOrder.Add(channelKey);
                }
                group.Add(item);
            }

            using var gate = new SemaphoreSlim(maxParallelChannels, maxParallelChannels);
            var allGroups = Task.WhenAll(groupOrder.Select(async channelKey =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    foreach (var item in groups[channelKey])
                        await runAsync(item).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }));
            try
            {
                await allGroups.ConfigureAwait(false);
            }
            catch (Exception) when (allGroups.Exception?.InnerExceptions.Count > 1)
            {
                // 多組同時失敗時才拋出聚合例外保留全部失敗；單一例外與取消（Exception 為 null）由 await 原樣傳遞。
                throw allGroups.Exception;
            }
        }
    }
}
