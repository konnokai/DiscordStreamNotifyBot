using DiscordStreamNotifyBot.Shared;
using DiscordStreamNotifyBot.Shared.Messages;
using DiscordStreamNotifyBot.SharedService.Youtube;
using System.Globalization;
using Bot = DiscordStreamNotifyBot.Shared.BotState;

namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    /// <summary>
    /// YouTube WebSub 訂閱健康檢查（計畫第 6.2 節）：每天由 Scraper leader 逐頻道查詢 Hub 的
    /// subscription-details，除匯總私訊擁有者外，也把送件異常的頻道寫入 Redis 集合供 Atom fallback 補抓。
    /// 查詢網址含 HMAC secret：只准出現在複查連結與異常集合的維護流程裡，log 一律只寫頻道 ID、代碼與例外類型。
    /// </summary>
    public partial class YoutubeDetectionService
    {
        /// <summary>逐頻道查詢的間隔；約 944 個頻道一輪約 32 分鐘，避免短時間打爆 Hub。</summary>
        private static readonly TimeSpan WebSubHealthCheckDelay = TimeSpan.FromSeconds(2);

        /// <summary>異常頻道集合的 TTL：排程每天一輪，26 小時保證下一輪開始前不會先過期。</summary>
        private static readonly TimeSpan DeliveryUnhealthyTtl = TimeSpan.FromHours(26);

        /// <summary>單一頻道查詢逾時；逾時算抓取失敗，與程序關閉的取消分開處理。</summary>
        private static readonly TimeSpan WebSubHealthRequestTimeout = TimeSpan.FromSeconds(15);

        /// <summary>連續這麼多個頻道抓取失敗代表 Hub 或網路整體異常，本輪先停，不逐個空等逾時。</summary>
        private const int MaxConsecutiveFetchFailures = 10;

        private readonly SemaphoreSlim _webSubHealthGate = new(1, 1);
        private readonly ScraperMetrics _metrics;

        /// <summary>
        /// 跑一輪健康檢查；已有另一輪在跑時直接略過這次（排程與手動觸發撞在一起以先到者為準）。
        /// </summary>
        /// <param name="source">log 與總結用的來源標籤，區分每日排程與手動觸發。</param>
        internal async Task CheckWebSubHealthAsync(string source)
        {
            if (!await _webSubHealthGate.WaitAsync(0).ConfigureAwait(false))
            {
                Log.Warn($"YT WebSub 健康檢查已有一輪在執行，略過本次{source}");
                return;
            }

            try
            {
                await CheckWebSubHealthCoreAsync(source).ConfigureAwait(false);
            }
            finally
            {
                _webSubHealthGate.Release();
            }
        }

        private async Task CheckWebSubHealthCoreAsync(string source)
        {
            var stopwatch = Stopwatch.StartNew();
            DateTime checkedAtUtc = DateTime.UtcNow;
            CancellationToken token = GracefulShutdown.Token;
            bool isManual = string.Equals(source, "手動觸發", StringComparison.Ordinal);
            bool isCompleted = true;
            string stopReason = null;

            List<HealthChannel> channels;
            try
            {
                using var db = _dbService.GetDbContext();
                channels = await db.YoutubeChannelSpider
                    .AsNoTracking()
                    .Select(static x => new HealthChannel(x.ChannelId, x.ChannelTitle))
                    .ToListAsync(token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 檢查本身壞掉也要出聲：本輪照常走完結尾（指標、通知、總結 log），不再靜默返回。
                Log.Error(ex.Demystify(), $"YT WebSub 健康檢查[{source}]讀取頻道失敗");
                channels = new List<HealthChannel>();
                isCompleted = false;
                stopReason = "讀取頻道失敗";
            }

            var entries = new List<YoutubeWebSubHealthEntry>();
            var countsByCode = new Dictionary<YoutubeWebSubHealthCode, int>();
            var unhealthyAtomIds = new HashSet<string>(StringComparer.Ordinal);

            // 本輪狀態不明的頻道（抓取失敗＋解析失敗）：完整跑完時若原本就在異常集合裡要保留，
            // 否則只是暫時查不到就被踢出 Atom 名單，下一輪又要重新發現。
            var unknownChannelIds = new HashSet<string>(StringComparer.Ordinal);
            int checkedCount = 0, parseFailedCount = 0, fetchFailedCount = 0, consecutiveFetchFailures = 0;
            bool isFirst = true;

            void AddEntry(YoutubeWebSubHealthEntry entry, YoutubeWebSubHealthCode code)
            {
                entries.Add(entry);
                countsByCode[code] = countsByCode.TryGetValue(code, out int count) ? count + 1 : 1;

                // 只有會讓通知到不了的代碼才需要 Atom 補抓；ExpiringSoon 靠續訂排程處理，不必每 15 分鐘抓 feed。
                if (code is YoutubeWebSubHealthCode.DeliveryFailing
                    or YoutubeWebSubHealthCode.NotVerified
                    or YoutubeWebSubHealthCode.HubError
                    or YoutubeWebSubHealthCode.MissingSecret)
                {
                    unhealthyAtomIds.Add(entry.ChannelId);
                }
            }

            foreach ((string channelId, string channelTitle) in channels)
            {
                if (Bot.IsDisconnect || token.IsCancellationRequested)
                {
                    isCompleted = false;
                    stopReason = "程序關閉";
                    break;
                }

                if (!isFirst)
                {
                    try
                    {
                        await Task.Delay(WebSubHealthCheckDelay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        isCompleted = false;
                        stopReason = "程序關閉";
                        break;
                    }
                }
                isFirst = false;

                // checkedCount 只算拿到確定結果的頻道：抓取失敗、429 停輪與取消時不計。
                CancellationTokenSource timeoutCts = null;
                try
                {
                    string secret = await _webSubService.GetSecretAsync(channelId).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(secret))
                    {
                        checkedCount++;
                        consecutiveFetchFailures = 0;
                        AddEntry(
                            CreateHealthEntry(channelId, channelTitle, YoutubeWebSubHealthCode.MissingSecret, "Redis 無 HMAC secret", null, null),
                            YoutubeWebSubHealthCode.MissingSecret);
                        continue;
                    }

                    string callbackUrl = YoutubeWebSubContract.CallbackUrl(
                        _botConfig.ApiServerDomain, channelId, YoutubeWebSubContract.DeriveCallbackToken(secret));
                    string topic = YoutubeWebSubContract.CanonicalTopic(channelId);
                    string checkUrl = YoutubeWebSubContract.SubscriptionDetailsUrl(callbackUrl, topic, secret);

                    timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeoutCts.CancelAfter(WebSubHealthRequestTimeout);

                    using var httpClient = _httpClientFactory.CreateClient();
                    using HttpResponseMessage response = await httpClient.GetAsync(checkUrl, timeoutCts.Token).ConfigureAwait(false);
                    int statusCode = (int)response.StatusCode;

                    if (statusCode == 200)
                    {
                        string html = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                        checkedCount++;
                        consecutiveFetchFailures = 0;
                        if (!YoutubeWebSubHealth.TryParse(html, out YoutubeWebSubSubscriptionDetails details))
                        {
                            parseFailedCount++;
                            unknownChannelIds.Add(channelId);
                        }
                        else if (YoutubeWebSubHealth.Evaluate(details, DateTime.UtcNow) is { } issue)
                        {
                            AddEntry(
                                CreateHealthEntry(channelId, channelTitle, issue.Code, issue.Reason, details, checkUrl),
                                issue.Code);
                        }
                    }
                    else if (statusCode is 400 or 404)
                    {
                        checkedCount++;
                        consecutiveFetchFailures = 0;
                        AddEntry(
                            CreateHealthEntry(channelId, channelTitle, YoutubeWebSubHealthCode.HubError, $"Hub 查詢失敗：HTTP {statusCode}", null, checkUrl),
                            YoutubeWebSubHealthCode.HubError);
                    }
                    else if (statusCode is 429 or 503)
                    {
                        // Hub 明確要求稍後再試：繼續打只會被拒絕，本輪先停，已查到的結果照常處理。
                        Log.Warn($"YT WebSub 健康檢查遇到 Hub HTTP {statusCode}，停止本輪：{channelId}");
                        isCompleted = false;
                        stopReason = $"Hub 回 HTTP {statusCode}";
                        break;
                    }
                    else
                    {
                        fetchFailedCount++;
                        unknownChannelIds.Add(channelId);
                        consecutiveFetchFailures++;
                        Log.Warn($"YT WebSub 健康檢查查詢失敗（HTTP {statusCode}）：{channelId}");
                        if (consecutiveFetchFailures >= MaxConsecutiveFetchFailures)
                        {
                            isCompleted = false;
                            stopReason = $"連續 {consecutiveFetchFailures} 次抓取失敗";
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    isCompleted = false;
                    stopReason = "程序關閉";
                    break;
                }
                catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true })
                {
                    // 逾時只記頻道 ID：例外訊息可能帶含 secret 的 request URI。
                    fetchFailedCount++;
                    unknownChannelIds.Add(channelId);
                    consecutiveFetchFailures++;
                    Log.Warn($"YT WebSub 健康檢查查詢逾時（{WebSubHealthRequestTimeout.TotalSeconds:0} 秒）：{channelId}");
                    if (consecutiveFetchFailures >= MaxConsecutiveFetchFailures)
                    {
                        isCompleted = false;
                        stopReason = $"連續 {consecutiveFetchFailures} 次抓取失敗";
                        break;
                    }
                }
                catch (Exception ex)
                {
                    // 例外訊息可能帶含 secret 的 request URI，只記例外類型。
                    fetchFailedCount++;
                    unknownChannelIds.Add(channelId);
                    consecutiveFetchFailures++;
                    Log.Warn($"YT WebSub 健康檢查查詢例外：{channelId} / {ex.GetType().Name}");
                    if (consecutiveFetchFailures >= MaxConsecutiveFetchFailures)
                    {
                        isCompleted = false;
                        stopReason = $"連續 {consecutiveFetchFailures} 次抓取失敗";
                        break;
                    }
                }
                finally
                {
                    timeoutCts?.Dispose();
                }
            }

            stopwatch.Stop();

            await UpdateDeliveryUnhealthySetAsync(unhealthyAtomIds, unknownChannelIds, isCompleted).ConfigureAwait(false);
            _metrics.SetYoutubeWebSubHealthCounts(countsByCode, parseFailedCount, fetchFailedCount, isCompleted, checkedAtUtc);

            // 檢查本身壞掉（大量抓取／解析失敗、提前停止）或手動觸發時都要出聲；
            // 每日排程全部正常的一輪不發布，避免天天收到正常通知淹沒真正的異常。
            if (entries.Count > 0 || parseFailedCount > 0 || fetchFailedCount > 0 || !isCompleted || isManual)
            {
                var dto = new YoutubeWebSubHealthNotification
                {
                    CheckedAtUtc = checkedAtUtc,
                    Source = source,
                    TotalChecked = checkedCount,
                    ParseFailedCount = parseFailedCount,
                    FetchFailedCount = fetchFailedCount,
                    IsCompleted = isCompleted,
                    StopReason = stopReason,
                    Entries = entries,
                };

                try
                {
                    await NotificationBus.PublishAsync(Bot.RedisDb, NotifyType.YoutubeWebSubHealth, dto).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warn($"YT WebSub 健康檢查結果發布失敗：{ex.GetType().Name}");
                }
            }

            Log.Info($"YT WebSub 健康檢查[{source}]結束：檢查 {checkedCount}/{channels.Count}，異常 {entries.Count}，"
                + $"解析失敗 {parseFailedCount}，抓取失敗 {fetchFailedCount}，完整={isCompleted}"
                + (stopReason != null ? $"，停止原因：{stopReason}" : "")
                + $"，耗時 {stopwatch.Elapsed.TotalMinutes:0.0} 分鐘");
        }

        /// <summary>
        /// 維護 Atom 補抓用的異常集合。完整跑完才覆寫（DEL + SADD），提前停止時只追加：
        /// 若先 DEL，未檢查到的舊異常頻道會掉出 Atom 名單，要等下一輪完整檢查才回得來。
        /// 完整跑完時，本輪狀態不明（抓取／解析失敗）的頻道若原本就在集合裡要保留，
        /// 否則只是暫時查不到就被踢出名單；保留下來的頻道與新異常在同一個 transaction 寫回。
        /// </summary>
        private static async Task UpdateDeliveryUnhealthySetAsync(
            HashSet<string> unhealthyAtomIds, HashSet<string> unknownChannelIds, bool isCompleted)
        {
            try
            {
                var db = Bot.RedisDb;
                RedisKey key = RedisChannels.YoutubeWebSub.DeliveryUnhealthyKey;

                var writeIds = new HashSet<string>(unhealthyAtomIds, StringComparer.Ordinal);
                if (isCompleted && unknownChannelIds.Count > 0)
                {
                    try
                    {
                        var existing = await db.SetMembersAsync(key).ConfigureAwait(false);
                        foreach (RedisValue member in existing)
                        {
                            string id = member.ToString();
                            if (unknownChannelIds.Contains(id))
                                writeIds.Add(id);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex.Demystify(), "YT WebSub 健康檢查讀取舊異常頻道集合失敗，本輪清除狀態不明的保留名單");
                    }
                }

                var transaction = db.CreateTransaction();
                if (isCompleted)
                    _ = transaction.KeyDeleteAsync(key);
                if (writeIds.Count > 0)
                    _ = transaction.SetAddAsync(key, writeIds.Select(static id => (RedisValue)id).ToArray());
                if (!isCompleted || writeIds.Count > 0)
                    _ = transaction.KeyExpireAsync(key, DeliveryUnhealthyTtl);
                await transaction.ExecuteAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), "YT WebSub 健康檢查更新異常頻道集合失敗");
            }
        }

        private static YoutubeWebSubHealthEntry CreateHealthEntry(
            string channelId, string channelTitle, YoutubeWebSubHealthCode code, string reason,
            YoutubeWebSubSubscriptionDetails details, string checkUrl)
            => new()
            {
                ChannelId = channelId,
                ChannelTitle = channelTitle,
                Code = code.ToString(),
                Reason = reason,
                State = details?.State,
                LastDeliveryError = FormatDeliveryError(details),
                ContentDeliveredUtc = details?.ContentDeliveredUtc,
                CheckUrl = checkUrl,
            };

        private static string FormatDeliveryError(YoutubeWebSubSubscriptionDetails details)
        {
            if (details?.LastDeliveryErrorUtc is not { } utc)
                return details?.LastDeliveryErrorReason;

            string reason = string.IsNullOrWhiteSpace(details.LastDeliveryErrorReason) ? "未知原因" : details.LastDeliveryErrorReason;
            return $"{utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC ({reason})";
        }

        /// <summary>健康檢查所需的最小欄位，避免把整個 entity 拉進記憶體。</summary>
        private sealed record HealthChannel(string ChannelId, string ChannelTitle);
    }
}
