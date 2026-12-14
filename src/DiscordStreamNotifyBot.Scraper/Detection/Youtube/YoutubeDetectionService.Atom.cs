using DiscordStreamNotifyBot.Shared;
using DiscordStreamNotifyBot.SharedService.Youtube;
using Bot = DiscordStreamNotifyBot.Shared.BotState;
using YTApiVideo = Google.Apis.YouTube.v3.Data.Video;

namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    /// <summary>
    /// YouTube 偵測服務的 Atom fallback 部分（計畫 §9）：條件式抓取 canonical Atom feed，把未知 video ID
    /// 交給既有 claim／<c>videos.list</c>／<see cref="ProcessDiscoveredVideoAsync"/> 流程，不建立第二套分類或通知邏輯。
    /// 候選頻道有兩個來源：訂閱過期未確認者，以及 WebSub 健康檢查回報送件異常者（見 <see cref="ListAtomChannelIdsAsync"/>）。
    /// </summary>
    public partial class YoutubeDetectionService
    {
        /// <summary>單次 <c>videos.list</c> 批次大小；單輪可處理多個批次。</summary>
        private const int AtomVideoBatchSize = 50;

        /// <summary>
        /// 比續訂週期多給一天：續訂剛送出、challenge 還沒回來的頻道不該立刻被當成失效，否則每次續訂都會觸發一批 Atom 抓取。
        /// </summary>
        private static readonly TimeSpan AtomFallbackAfter = YoutubeWebSubContract.RenewAfter + TimeSpan.FromDays(1);

        private readonly YoutubeWebSubService _webSubService;
        private readonly YoutubeAtomFallback _atomFallback;

        /// <summary>Atom fallback 一輪的實際內容抓取；只在 Scraper leader 內由 <see cref="PeriodicRunner"/> 呼叫且不重入。</summary>
        private Task AtomFallbackAsync() => _atomFallback.RunAsync(GracefulShutdown.Token);

        /// <summary>
        /// Atom fallback 的候選頻道，兩個來源取聯集後去重：WebSub 訂閱超過 <see cref="AtomFallbackAfter"/> 沒被 challenge
        /// 確認過的頻道（`LastSubscribeTime` 過舊或從未成功，後者為 <see cref="DateTime.MinValue"/>），以及健康檢查回報
        /// 送件異常的頻道集合（Hub 端訂閱看似正常、但送件一直失敗，這類頻道只看訂閱時間永遠不會進名單）。
        /// 同一 channel 只抓一次；異常集合讀不到時只用前者，不因 Redis 故障整輪停擺。
        /// </summary>
        private async Task<IReadOnlyList<string>> ListAtomChannelIdsAsync(CancellationToken cancellationToken)
        {
            DateTime staleBefore = DateTime.Now.Subtract(AtomFallbackAfter);
            using var db = _dbService.GetDbContext();
            List<string> channelIds = await db.YoutubeChannelSpider
                .AsNoTracking()
                .Where((x) => x.LastSubscribeTime < staleBefore)
                .Select(static x => x.ChannelId)
                .Distinct()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            try
            {
                var unhealthy = await Bot.RedisDb
                    .SetMembersAsync(RedisChannels.YoutubeWebSub.DeliveryUnhealthyKey)
                    .ConfigureAwait(false);
                channelIds.AddRange(unhealthy.Select(static x => x.ToString()).Where(static x => !string.IsNullOrEmpty(x)));
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), "讀取 WebSub 異常頻道集合失敗，Atom fallback 只用訂閱過期名單");
            }

            return channelIds.Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// 先以既有 claim 過濾，再每 50 筆呼叫 <c>videos.list</c>，逐筆交給 <see cref="ProcessDiscoveredVideoAsync"/>。
        /// 回傳未能完成處理的 video ID（呼叫端保留舊 validator）與實際查詢規模。
        /// <para>
        /// 「其他排程正在處理」不算完成：結果尚未確定時必須保留舊 validator，否則該影片可能永遠被跳過。
        /// </para>
        /// </summary>
        private async Task<YoutubeAtomProcessResult> ProcessAtomVideoIdsAsync(
            IReadOnlyList<string> videoIds, CancellationToken cancellationToken)
        {
            using var claims = _newStreamClaims.CreateBatch();

            var claimed = new List<string>(videoIds.Count);
            var failed = new List<string>();

            foreach (string videoId in videoIds)
            {
                // 節流中的影片這輪不查，但算未完成、保留 validator。期限過後會再處理；
                // 這裡只重抓 feed，不會增加 YouTube Data API 請求。
                if (_pollThrottle.ShouldSkip(videoId))
                {
                    failed.Add(videoId);
                    continue;
                }

                ChatOnlyPollingAction chatOnly = _chatOnlyWindow.GetPollingAction(videoId);
                if (chatOnly == ChatOnlyPollingAction.Wait)
                {
                    // 聊天室窗口還在等最後確認：這輪不查，保留 validator，只更新最後看到時間。
                    _chatOnlyWindow.Touch(videoId);
                    failed.Add(videoId);
                    continue;
                }
                if (chatOnly == ChatOnlyPollingAction.Stop)
                {
                    // 已做過最後確認：不再主動輪詢，也不要永遠列 failed 卡住 validator。
                    _chatOnlyWindow.Touch(videoId);
                    continue;
                }

                switch (ClaimUnknownVideo(videoId, claims))
                {
                    case UnknownVideoClaim.Claimed:
                        claimed.Add(videoId);
                        break;
                    case UnknownVideoClaim.Busy:
                        failed.Add(videoId);
                        break;
                }
            }

            int batches = 0;
            for (int offset = 0; offset < claimed.Count; offset += AtomVideoBatchSize)
            {
                if (cancellationToken.IsCancellationRequested || Bot.IsDisconnect)
                {
                    failed.AddRange(claimed.Skip(offset));
                    break;
                }

                List<string> batch = claimed.GetRange(offset, Math.Min(AtomVideoBatchSize, claimed.Count - offset));
                batches++;
                IEnumerable<YTApiVideo> videos;
                try
                {
                    videos = await GetVideosAsync(batch, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    failed.AddRange(claimed.Skip(offset));
                    break;
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), $"Atom fallback videos.list 失敗（{batch.Count} 筆）");
                    failed.AddRange(batch);
                    continue;
                }

                var processed = new HashSet<string>(StringComparer.Ordinal);
                foreach (YTApiVideo video in videos ?? [])
                {
                    if (cancellationToken.IsCancellationRequested || Bot.IsDisconnect)
                        break;

                    try
                    {
                        // 與 WebSub 共用同一個處置入口（警告頻道與已認可頻道都走 AddOtherDataAsync）；
                        // 回傳 false 不得算完成，否則 validator 會被提前更新、通知也不會再重試。
                        DiscoveredVideoResult result = await ProcessDiscoveredVideoAsync(video.Id, video).ConfigureAwait(false);

                        if (!result.Completed)
                        {
                            Log.Warn($"Atom fallback 影片未完成處理，保留舊 validator：{video.Id}");
                            continue;
                        }

                        claims.Complete(video.Id);
                        processed.Add(video.Id);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex.Demystify(), $"Atom fallback 處理影片失敗：{video.Id}");
                    }
                }

                // API 沒回傳的 ID 不建立假資料；claim 由 batch 釋放，下一輪可重試。
                foreach (string videoId in batch)
                {
                    if (!processed.Contains(videoId))
                        failed.Add(videoId);
                }
            }

            return new YoutubeAtomProcessResult(failed, claimed.Count, batches);
        }
    }
}
