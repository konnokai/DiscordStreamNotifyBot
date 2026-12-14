using DiscordStreamNotifyBot.Shared;
using DiscordStreamNotifyBot.Shared.Messages;
using DiscordStreamNotifyBot.SharedService.Youtube;

namespace DiscordStreamNotifyBot
{
    /// <summary>
    /// 通知匯流排消費端（階段 3-4）。Notifier 的通知一律來自 <c>bot:notify</c> Redis Stream：
    /// 消費本 shard 的 consumer group <c>shard-{id}</c>，依 <c>type</c> 反序列化 DTO 交給對應服務發送
    /// （偵測與發布由 Scraper 負責）。
    /// <para>
    /// StackExchange.Redis 不支援 blocking read → 短輪詢（§4.3）。at-least-once：發送成功才 XACK；
    /// 例外則不 ack，留在 PEL 由 XAUTOCLAIM 補救；以短期去重鍵吸收「送出成功但 ack 失敗」的重複。
    /// </para>
    /// <para>
    /// Member（會限身分組）不走匯流排：會限檢查經 shard 守衛天然按 shard 分區，role 操作為 REST 不綁 gateway。
    /// </para>
    /// </summary>
    public sealed class NotificationBusConsumer
    {
        private readonly YoutubeStreamService _youtubeStreamService;
        private readonly SharedService.Twitch.TwitchService _twitchService;
        private readonly SharedService.Twitcasting.TwitcastingService _twitcastingService;
        private readonly SharedService.Chzzk.ChzzkService _chzzkService;
        private readonly SharedService.YoutubeMember.YoutubeMemberService _youtubeMemberService;
        private readonly NotifierMetrics _metrics;
        private readonly NotificationBusConsumerOptions _options;

        internal NotificationBusConsumer(YoutubeStreamService youtubeStreamService,
            SharedService.Twitch.TwitchService twitchService,
            SharedService.Twitcasting.TwitcastingService twitcastingService,
            SharedService.Chzzk.ChzzkService chzzkService,
            SharedService.YoutubeMember.YoutubeMemberService youtubeMemberService,
            NotifierMetrics metrics)
        {
            _youtubeStreamService = youtubeStreamService;
            _twitchService = twitchService;
            _twitcastingService = twitcastingService;
            _chzzkService = chzzkService;
            _youtubeMemberService = youtubeMemberService;
            _metrics = metrics;
            _options = NotificationBusConsumerOptions.Default;
        }

        /// <summary>建立本 shard 的 consumer group 並於背景啟動消費迴圈（吃 GracefulShutdown.Token）。</summary>
        public async Task StartAsync(int shardId)
        {
            await NotificationBus.EnsureConsumerGroupAsync(BotState.RedisDb, shardId);
            _ = Task.Run(() => ConsumeLoopAsync(BotState.RedisDb, shardId, GracefulShutdown.Token));
            Log.Info($"[NotificationBus] 已開始消費 {NotificationBus.StreamKey}（group {NotificationBus.GroupName(shardId)}）");
        }

        internal async Task ConsumeLoopAsync(IDatabase db, int shardId, CancellationToken ct)
        {
            int pollsSinceAutoClaim = 0;
            RedisValue autoClaimStartId = "0-0";

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var entries = await NotificationBus.ReadNewAsync(db, shardId, _options.BatchSize);

                    // 匯流排事件維持循序處理與 ack 順序；並行只發生在單一 YouTube 事件內跨頻道發送。
                    foreach (var entry in entries)
                        await ProcessEntryAsync(db, shardId, entry);

                    if (++pollsSinceAutoClaim >= _options.AutoClaimEveryPolls)
                    {
                        pollsSinceAutoClaim = 0;
                        var claimPage = await NotificationBus.AutoClaimPageAsync(
                            db,
                            shardId,
                            _options.AutoClaimMinIdle,
                            autoClaimStartId,
                            _options.BatchSize);
                        autoClaimStartId = claimPage.NextStartId;
                        foreach (var deletedId in claimPage.DeletedIds)
                            await db.KeyDeleteAsync(NotificationDeliveryProgress.Key(shardId, deletedId));
                        foreach (var entry in claimPage.ClaimedEntries)
                            await ProcessEntryAsync(db, shardId, entry);
                    }

                    if (entries.Length == 0)
                    {
                        await Task.Delay(_options.PollInterval, ct);
                        continue;
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), "[NotificationBus] 消費迴圈例外，稍後重試");
                    try { await Task.Delay(_options.PollInterval, ct); } catch (OperationCanceledException) { break; }
                }
            }

            Log.Info("[NotificationBus] 消費迴圈已停止");
        }

        internal async Task ProcessEntryAsync(IDatabase db, int shardId, StreamEntry entry)
        {
            string metricType = null;
            try
            {
                if (!NotificationBus.TryGetPayload(entry, out var type, out var payload))
                {
                    // 格式錯誤訊息：缺少欄位，直接 ACK 丟棄，避免卡住佇列。
                    Log.Warn($"[NotificationBus] 格式錯誤訊息（缺 type/payload），已丟棄：{entry.Id}");
                    await AckAsync(db, shardId, entry.Id);
                    _metrics?.RecordNotificationBusMessage(null, NotificationBusMetricResult.InvalidPayload);
                    return;
                }

                // entry ID 前段是建立時間（毫秒），由此量本 shard 等待處理的時間；重投仍以原始 ID 起算。
                // 監控量測失敗不得阻斷事件處理，量測結果有問題就略過本次觀察。
                try
                {
                    if (GetQueueWait(entry.Id.ToString(), DateTimeOffset.UtcNow) is { } queueWait)
                        _metrics?.ObserveNotificationBusQueueWait(type, queueWait);
                }
                catch (Exception)
                {
                }

                metricType = type;

                var dedupKey = NotificationDedupPolicy.TryGetKey(shardId, type, payload);

                // 送出成功但 ack 失敗 → XAUTOCLAIM 重投時，去重鍵已存在 → 直接 ack 略過（避免重複發送）
                if (dedupKey != null && await db.KeyExistsAsync(dedupKey))
                {
                    await AckAsync(db, shardId, entry.Id);
                    _metrics?.RecordNotificationBusMessage(type, NotificationBusMetricResult.Deduplicated);
                    return;
                }

                string progressKey = NotificationDeliveryProgress.Key(shardId, entry.Id);
                var completed = (await db.HashGetAllAsync(progressKey))
                    .ToDictionary(x => (string)x.Name, x => (string)x.Value, StringComparer.Ordinal);
                var progress = new NotificationDeliveryProgress(completed,
                    (step, value) => db.HashSetAsync(progressKey, step, value));
                bool dispatched = await DispatchAsync(type, payload, progress);
                progress.ThrowIfFailed();
                if (!dispatched)
                {
                    await AckAsync(db, shardId, entry.Id);
                    _metrics?.RecordNotificationBusMessage(type, NotificationBusMetricResult.InvalidPayload);
                    return;
                }

                if (dedupKey != null)
                    await db.StringSetAsync(dedupKey, "1", _options.DedupTtl);

                await AckAsync(db, shardId, entry.Id);
                _metrics?.RecordNotificationBusMessage(type, NotificationBusMetricResult.Dispatched);
            }
            catch (Exception ex)
            {
                _metrics?.RecordNotificationBusMessage(metricType, NotificationBusMetricResult.DispatchFailed);
                // 不 ack：留在 PEL，交由 XAUTOCLAIM 於逾時後補救重投
                Log.Error(ex.Demystify(), $"[NotificationBus] 處理訊息失敗（不 ack，留待 XAUTOCLAIM）: {entry.Id}");
            }
        }

        /// <summary>Redis Stream entry ID 格式為「建立時間毫秒-序號」；無法解析或超出 DateTimeOffset 範圍回 null（略過觀察），未來時間戳夾至 0。</summary>
        internal static TimeSpan? GetQueueWait(string entryId, DateTimeOffset now)
        {
            if (string.IsNullOrEmpty(entryId))
                return null;
            int separatorIndex = entryId.IndexOf('-');
            string timestampPart = separatorIndex >= 0 ? entryId[..separatorIndex] : entryId;
            if (!long.TryParse(timestampPart, out long createdAtMilliseconds))
                return null;
            DateTimeOffset createdAt;
            try
            {
                createdAt = DateTimeOffset.FromUnixTimeMilliseconds(createdAtMilliseconds);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
            var wait = now - createdAt;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        /// <summary>ACK 與 checkpoint 清除必須原子完成，避免 ACK 失敗卻先丟失成功目標的記錄。</summary>
        private static Task AckAsync(IDatabase db, int shardId, RedisValue entryId)
            => db.ScriptEvaluateAsync("""
                local acknowledged = redis.call('XACK', KEYS[1], ARGV[1], ARGV[2])
                redis.call('DEL', KEYS[2])
                return acknowledged
                """,
                [NotificationBus.StreamKey, NotificationDeliveryProgress.Key(shardId, entryId)],
                [NotificationBus.GroupName(shardId), entryId]);

        private async Task<bool> DispatchAsync(string type, string json, NotificationDeliveryProgress progress)
        {
            switch (type)
            {
                case NotifyType.Youtube:
                    var youtubeDto = JsonConvert.DeserializeObject<YoutubeNotification>(json);
                    if (youtubeDto == null) return false;
                    await _youtubeStreamService.DispatchFromBusAsync(youtubeDto, progress);
                    return true;

                case NotifyType.YoutubeArchiveOwner:
                    var archiveDto = JsonConvert.DeserializeObject<YoutubeNotification>(json);
                    if (archiveDto == null) return false;
                    await _youtubeStreamService.DispatchArchiveOwnerNoticeFromBusAsync(archiveDto);
                    return true;

                case NotifyType.Twitch:
                    var twitchDto = JsonConvert.DeserializeObject<TwitchNotification>(json);
                    if (twitchDto == null) return false;
                    await _twitchService.DispatchFromBusAsync(twitchDto, progress);
                    return true;

                case NotifyType.Twitcasting:
                    var twitcastingDto = JsonConvert.DeserializeObject<TwitcastingNotification>(json);
                    if (twitcastingDto == null) return false;
                    await _twitcastingService.DispatchFromBusAsync(twitcastingDto, progress);
                    return true;

                case NotifyType.TwitcastingSpiderRemoved:
                    var twitcastingSpiderRemovedDto = JsonConvert.DeserializeObject<TwitcastingSpiderRemovedNotification>(json);
                    if (twitcastingSpiderRemovedDto == null) return false;
                    await _twitcastingService.DispatchSpiderRemovedFromBusAsync(twitcastingSpiderRemovedDto);
                    return true;

                case NotifyType.Chzzk:
                    var chzzkDto = JsonConvert.DeserializeObject<ChzzkNotification>(json);
                    if (chzzkDto == null) return false;
                    await _chzzkService.DispatchFromBusAsync(chzzkDto, progress);
                    return true;

                case NotifyType.Banner:
                    var bannerDto = JsonConvert.DeserializeObject<BannerChangeNotification>(json);
                    if (bannerDto == null) return false;
                    await _youtubeStreamService.DispatchBannerFromBusAsync(bannerDto);
                    return true;

                case NotifyType.YoutubeMemberVideoLog:
                    var memberVideoLogDto = JsonConvert.DeserializeObject<YoutubeMemberVideoLogNotification>(json);
                    if (memberVideoLogDto == null) return false;
                    await _youtubeMemberService.DispatchMemberVideoLogFromBusAsync(memberVideoLogDto);
                    return true;

                case NotifyType.YoutubeYtDlpError:
                    var ytDlpErrorDto = JsonConvert.DeserializeObject<YoutubeYtDlpErrorNotification>(json);
                    if (ytDlpErrorDto == null) return false;
                    await _youtubeStreamService.DispatchYtDlpErrorFromBusAsync(ytDlpErrorDto);
                    return true;

                case NotifyType.YoutubeWebSubHealth:
                    var webSubHealthDto = JsonConvert.DeserializeObject<YoutubeWebSubHealthNotification>(json);
                    if (webSubHealthDto == null) return false;
                    await _youtubeStreamService.DispatchWebSubHealthFromBusAsync(webSubHealthDto);
                    return true;

                default:
                    Log.Warn($"[NotificationBus] 尚未處理的通知類型：{type}，暫時 ACK 後略過。");
                    return false;
            }
        }
    }

    internal sealed record NotificationBusConsumerOptions(
        TimeSpan PollInterval,
        TimeSpan AutoClaimMinIdle,
        TimeSpan DedupTtl,
        int AutoClaimEveryPolls,
        int BatchSize)
    {
        internal static NotificationBusConsumerOptions Default { get; } = new(
            TimeSpan.FromSeconds(1.5),
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(30),
            200,
            20);
    }
}
