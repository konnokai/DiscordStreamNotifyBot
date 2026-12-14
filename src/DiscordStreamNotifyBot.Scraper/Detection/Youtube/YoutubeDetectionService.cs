using DiscordStreamNotifyBot.DataBase;
using DiscordStreamNotifyBot.Interaction;
using DiscordStreamNotifyBot.Shared;
using DiscordStreamNotifyBot.Shared.Messages;
using DiscordStreamNotifyBot.SharedService.Youtube;
using DiscordStreamNotifyBot.SharedService.Youtube.Json;
using Google.Apis.YouTube.v3;
using System.Collections.Concurrent;
using Bot = DiscordStreamNotifyBot.Shared.BotState;
using TableVideo = DiscordStreamNotifyBot.DataBase.Table.Video;
using YTApiVideo = Google.Apis.YouTube.v3.Data.Video;

namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    /// <summary>
    /// YouTube 偵測服務（Scraper 專用）：排程爬取（Holo/Nijisanji/Other）、錄影程序 Redis 訂閱、
    /// PubSubHubbub 維護、到點提醒（reminder）排程，偵測到事件改 publish <see cref="YoutubeNotification"/> /
    /// <see cref="BannerChangeNotification"/> 至通知匯流排。YouTube API 一律經 Shared <see cref="Shared.YoutubeApiService"/>；
    /// 不碰 Discord gateway（發送、建立活動、換橫幅由 Notifier 消費匯流排後執行）。
    /// </summary>
    public partial class YoutubeDetectionService
    {
        public bool IsRecord { get; set; } = true;
        public ConcurrentBag<NijisanjiLiverJson> NijisanjiLiverContents { get; } = new ConcurrentBag<NijisanjiLiverJson>();
        public ConcurrentDictionary<string, ReminderItem> Reminders { get; } = new ConcurrentDictionary<string, ReminderItem>();

        public YouTubeService YouTubeService => _apiService.YouTubeService;

        private static readonly TimeSpan NewStreamClaimTtl = TimeSpan.FromHours(24);

        /// <summary>
        /// 輪詢節流的期限。排程與 Atom 最多每 15 分鐘跑一次，30 分鐘足以少查幾輪；
        /// 再長會延後沒有 WebSub 的頻道發現開台的時間。
        /// </summary>
        private static readonly TimeSpan PollThrottleTtl = TimeSpan.FromMinutes(30);

        /// <summary>只有聊天室的影片從第一次看到起算 30 分鐘，期滿做最後一次確認。</summary>
        private static readonly TimeSpan ChatOnlyWindowDuration = TimeSpan.FromMinutes(30);

        /// <summary>超過一天沒再出現在排程、Atom 或事件裡才清掉；持續出現的影片不會重開窗口。</summary>
        private static readonly TimeSpan ChatOnlyIdleRetention = TimeSpan.FromHours(24);

        private static readonly TimeSpan[] WebSubRetryDelays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(10)];
        private static ConcurrentDictionary<string, TableVideo> addNewStreamVideo = new();

        private readonly YoutubeVideoClaimCache _newStreamClaims = new(TimeProvider.System, NewStreamClaimTtl);
        private readonly YoutubePollThrottle _pollThrottle = new(TimeProvider.System, PollThrottleTtl);
        private readonly YoutubeChatOnlyWindow _chatOnlyWindow = new(TimeProvider.System, ChatOnlyWindowDuration, ChatOnlyIdleRetention);

        private bool isFirstHolo = true, isFirst2434 = true, isFirstOther = true;

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly HttpClient _nijisanjiApiHttpClient;
        private readonly YoutubeTerminalEventRegistry _terminalEvents = new();
        private readonly MainDbService _dbService;
        private readonly BotConfig _botConfig;
        private readonly Shared.YoutubeApiService _apiService;

        /// <summary>定期續訂與 owner 強制重新註冊共用這把鎖，同一時間只跑一輪，避免兩輪同時對 Hub 送同一批頻道。</summary>
        private readonly SemaphoreSlim _subscribePubSubGate = new(1, 1);

        /// <summary>1 代表已有強制重新註冊在等鎖；最多一輪執行、一輪排隊，重複的要求不再疊加。</summary>
        private int _forceSubscribePending;

        public YoutubeDetectionService(IHttpClientFactory httpClientFactory, BotConfig botConfig, MainDbService dbService,
            Shared.YoutubeApiService apiService, SharedService.Youtube.YoutubeWebSubService webSubService,
            SharedService.Youtube.YoutubeAtomValidatorStore atomValidators, ScraperMetrics metrics)
        {
            _httpClientFactory = httpClientFactory;
            _dbService = dbService;
            _botConfig = botConfig;
            _apiService = apiService;
            _metrics = metrics;
            _webSubService = webSubService;
            _atomFallback = new YoutubeAtomFallback(httpClientFactory, atomValidators, ListAtomChannelIdsAsync, ProcessAtomVideoIdsAsync);

            _nijisanjiApiHttpClient = _httpClientFactory.CreateClient();
            _nijisanjiApiHttpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

            // 錄影程序 Redis 訂閱：偵測到事件改 publish DTO（不直接送 Discord）
            Bot.RedisSub.Subscribe(new RedisChannel("youtube.startstream", RedisChannel.PatternMode.Literal), async (channel, videoData) =>
            {
                try
                {
                    string videoId = "";
                    bool isMemberOnly = false;
                    var tempData = videoData.ToString().Split(':');
                    if (tempData.Length != 2)
                    {
                        Log.Info($"{channel} - {videoData}: 資料欄位數不正確");
                        videoId = videoData.ToString().Substring(0, 11);
                    }
                    else
                    {
                        videoId = tempData[0];
                        isMemberOnly = tempData[1] == "1";
                    }

                    Log.Info($"{channel} - {videoId}");

                    var item = await GetVideoAsync(videoId).ConfigureAwait(false);
                    if (item == null)
                    {
                        await PublishDeleteStreamAsync(videoId);
                        return;
                    }

                    DateTime startTime;
                    if (!string.IsNullOrEmpty(item.LiveStreamingDetails.ActualStartTimeRaw))
                        startTime = DateTime.Parse(item.LiveStreamingDetails.ActualStartTimeRaw);
                    else
                        startTime = DateTime.Parse(item.LiveStreamingDetails.ScheduledStartTimeRaw);

                    await PublishByVideoIdAsync(item.Id, YoutubeNoticeType.Start, actualStart: startTime, isMemberOnly: isMemberOnly, item: item).ConfigureAwait(false);
                    await PublishBannerAsync(item.Snippet.ChannelId, item.Id);
                }
                catch (Exception ex)
                {
                    Log.Error($"Record-StartStream {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.endstream", RedisChannel.PatternMode.Literal), async (channel, videoId) =>
            {
                try
                {
                    Log.Info($"{channel} - {videoId}");

                    if (await GetEndedVideoAsync(videoId).ConfigureAwait(false) is not { } ended)
                        return;

                    await PublishByVideoIdAsync(ended.Item.Id, YoutubeNoticeType.End, actualStart: ended.Start, actualEnd: ended.End, item: ended.Item).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error($"Record-EndStream {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.memberonly", RedisChannel.PatternMode.Literal), async (channel, videoId) =>
            {
                Log.Info($"{channel} - {videoId}");

                try
                {
                    // 與 endstream 不同：只處理資料庫已有的影片，並一律以會限結束通知
                    var streamVideo = SharedExtensions.GetStreamVideoByVideoId(videoId);
                    if (streamVideo == null)
                        return;

                    if (await GetEndedVideoAsync(videoId).ConfigureAwait(false) is not { } ended)
                        return;

                    await PublishYoutubeNotificationAsync(streamVideo, YoutubeNoticeType.End, actualStart: ended.Start, actualEnd: ended.End, isMemberOnly: true).ConfigureAwait(false);
                    await PublishArchiveOwnerNoticeAsync(streamVideo, YoutubeNoticeType.End, actualStart: ended.Start, actualEnd: ended.End, isMemberOnly: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error($"Record-MemberOnly {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.memberonly.late", RedisChannel.PatternMode.Literal), async (channel, videoId) =>
            {
                Log.Info($"{channel} - {videoId}");

                try
                {
                    // 錄影工具隔天才發現轉會限，直播結束通知早就發過，只補擁有者私訊
                    var streamVideo = SharedExtensions.GetStreamVideoByVideoId(videoId);
                    if (streamVideo == null)
                        return;

                    if (await GetEndedVideoAsync(videoId).ConfigureAwait(false) is not { } ended)
                        return;

                    await PublishArchiveOwnerNoticeAsync(streamVideo, YoutubeNoticeType.End, actualStart: ended.Start, actualEnd: ended.End, isMemberOnly: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error($"Record-MemberOnlyLate {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel(RedisChannels.Youtube.YtDlpError, RedisChannel.PatternMode.Literal), async (channel, data) =>
            {
                Log.Info($"{channel} - {data}");

                try
                {
                    // 錯誤行本身含 ':'，只切第一個
                    string payload = data.ToString();
                    int separator = payload.IndexOf(':');
                    string videoId = separator >= 0 ? payload[..separator] : payload;
                    string errorMessage = separator >= 0 ? payload[(separator + 1)..] : "";

                    if (videoId.Length != 11)
                    {
                        Log.Warn($"youtube.ytdlp.error payload 格式不正確，略過：{payload}");
                        return;
                    }

                    TableVideo streamVideo = null;
                    YTApiVideo item = null;

                    try
                    {
                        streamVideo = SharedExtensions.GetStreamVideoByVideoId(videoId);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex.Demystify(), $"Record-YtDlpError-GetStreamVideo: {videoId}");
                    }

                    // 查不到影片也要送，不能讓 yt-dlp 失效的警示消失
                    if (streamVideo == null)
                    {
                        try
                        {
                            item = await GetVideoAsync(videoId).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex.Demystify(), $"Record-YtDlpError-GetVideo: {videoId}");
                        }
                    }

                    // 全域 24 小時一則：yt-dlp 全面失效時不要每場直播都私訊；publish 成功就占用額度
                    await NotificationBus.PublishOnceAsync(
                        Bot.RedisDb,
                        "youtube:ytdlp_error",
                        TimeSpan.FromDays(1),
                        NotifyType.YoutubeYtDlpError,
                        new YoutubeYtDlpErrorNotification
                        {
                            VideoId = videoId,
                            ChannelTitle = streamVideo?.ChannelTitle ?? item?.Snippet?.ChannelTitle,
                            VideoTitle = streamVideo?.VideoTitle ?? item?.Snippet?.Title,
                            ErrorMessage = errorMessage,
                        }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error($"Record-YtDlpError {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.deletestream", RedisChannel.PatternMode.Literal), async (channel, videoId) =>
            {
                Log.Info($"{channel} - {videoId}");

                try
                {
                    // 先捕捉當下的提醒，再按 owner 移除；之後新建的提醒不受影響。
                    Reminders.TryGetValue(videoId, out var owner);
                    await HandleDeletedVideoAsync(videoId, owner);
                }
                catch (Exception ex)
                {
                    Log.Error($"Record-DeleteStream {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.unarchived", RedisChannel.PatternMode.Literal), async (channel, videoId) =>
            {
                Log.Info($"{channel} - {videoId}");

                try
                {
                    var streamVideo = SharedExtensions.GetStreamVideoByVideoId(videoId);
                    if (streamVideo == null)
                        return;

                    await PublishYoutubeNotificationAsync(streamVideo, YoutubeNoticeType.Delete,
                        isUnarchived: true).ConfigureAwait(false);
                    await PublishArchiveOwnerNoticeAsync(streamVideo, YoutubeNoticeType.Delete,
                        isUnarchived: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error($"Record-UnArchived {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.429error", RedisChannel.PatternMode.Literal), async (channel, videoId) =>
            {
                Log.Info($"{channel} - {videoId}");
                IsRecord = false;

                try
                {
                    var streamVideo = SharedExtensions.GetStreamVideoByVideoId(videoId);
                    if (streamVideo != null)
                        await PublishYoutubeNotificationAsync(streamVideo, YoutubeNoticeType.Start).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error($"Record-429Error {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.addstream", RedisChannel.PatternMode.Literal), async (channel, videoId) =>
            {
                try
                {
                    videoId = GetVideoId(videoId);
                    Log.Info($"{channel} - （手動新增） {videoId}");

                    var item = await GetManualAddVideoAsync(videoId, $"{videoId} 已存在，略過", $"找不到影片：{videoId}").ConfigureAwait(false);
                    if (item == null)
                        return;

                    try
                    {
                        await AddOtherDataAsync(item);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex.Demystify(), $"PubSub-AddStream: {item.Id}");
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"PubSub-AddStream {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.pubsub.CreateOrUpdate", RedisChannel.PatternMode.Literal), async (channel, youtubeNotificationJson) =>
            {
                YoutubePubSubNotification youtubePubSubNotification;
                try
                {
                    youtubePubSubNotification = JsonConvert.DeserializeObject<YoutubePubSubNotification>(youtubeNotificationJson.ToString());
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), $"PubSub-CreateOrUpdate-Deserialize: {youtubeNotificationJson}");
                    return;
                }

                if (youtubePubSubNotification == null || string.IsNullOrWhiteSpace(youtubePubSubNotification.VideoId))
                {
                    Log.Warn($"{channel} - 收到沒有 videoId 的 PubSub payload");
                    return;
                }

                try
                {
                    // 期滿後才到的 WebSub 是新事件：保留自己的 1、3、10 重試；期限前就在跑的重試則不得跨過期限。
                    bool lateWebSub = _chatOnlyWindow.IsExpired(youtubePubSubNotification.VideoId);

                    // 剛建立的待機室可能要等到開台才會再送 WebSub，所以失敗時隔幾分鐘自己重查。
                    // 每一輪重新取 claim、等待時不佔著：開台那次的 WebSub 要能馬上處理，手動加入的影片也會在下一輪被判成已知。
                    for (int attempt = 0; ; attempt++)
                    {
                        if (attempt > 0 && !lateWebSub && _chatOnlyWindow.IsExpired(youtubePubSubNotification.VideoId))
                        {
                            Log.Info($"{channel} - 已超過聊天室確認期限，停止重查：{youtubePubSubNotification.VideoId}");
                            break;
                        }

                        try
                        {
                            // 與 Atom fallback 共用同一組 claim 與同一個處置入口，兩邊不會各自查 API 後重複通知（計畫 §5.6、§9.4）。
                            // claim 查詢會讀資料庫，放在這裡才會跟查詢、發布一樣被重試。
                            using (var claims = _newStreamClaims.CreateBatch())
                            {
                                // 已知影片只查一次：暫存優先，其次資料庫。一般已知影片不必再查第二次。
                                TableVideo known = GetKnownVideo(youtubePubSubNotification.VideoId);
                                if (known != null)
                                {
                                    if (attempt == 0)
                                        Log.Info($"{channel} - （已知） {youtubePubSubNotification.ChannelId}：{youtubePubSubNotification.VideoId}");

                                    // 已標記私有的待機室可能重新公開；只有已驗證的 WebSub 會重新確認。
                                    await TryReconfirmPrivateVideoAsync(known).ConfigureAwait(false);
                                    break;
                                }

                                if (!claims.TryClaim(youtubePubSubNotification.VideoId))
                                {
                                    if (attempt == 0)
                                        Log.Info($"{channel} - （處理中） {youtubePubSubNotification.ChannelId}：{youtubePubSubNotification.VideoId}");
                                    break;
                                }

                                DiscoveredVideoResult result = await ProcessDiscoveredVideoAsync(
                                    youtubePubSubNotification.VideoId).ConfigureAwait(false);
                                if (result.Completed)
                                {
                                    claims.Complete(youtubePubSubNotification.VideoId);
                                    if (attempt > 0)
                                        Log.Info($"{channel} - 第 {attempt} 次重查完成：{youtubePubSubNotification.VideoId}");
                                    break;
                                }

                                // 期滿後的新事件只要確認仍是聊天室就停，不再為它重試；其他失敗照原本 1、3、10 重查。
                                if (lateWebSub && result.ChatOnly)
                                {
                                    Log.Info($"{channel} - 期滿後仍是聊天室，停止重查：{youtubePubSubNotification.VideoId}");
                                    break;
                                }
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !GracefulShutdown.Token.IsCancellationRequested)
                        {
                            // API 或 DB 短暫異常也照樣重查，不要讓這部影片直接放棄
                            Log.Error(ex.Demystify(), $"PubSub-CreateOrUpdate: {youtubePubSubNotification.VideoId}（第 {attempt} 次重查）");
                        }

                        if (attempt >= WebSubRetryDelays.Length)
                        {
                            Log.Warn($"{channel} - 重查 {WebSubRetryDelays.Length} 次仍未完成，交給後續 WebSub 或 Atom：{youtubePubSubNotification.VideoId}");
                            break;
                        }

                        await Task.Delay(WebSubRetryDelays[attempt], GracefulShutdown.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (GracefulShutdown.Token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    Log.Error($"PubSub-CreateOrUpdate {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.pubsub.Deleted", RedisChannel.PatternMode.Literal), async (channel, youtubeNotificationJson) =>
            {
                try
                {
                    YoutubePubSubNotification youtubePubSubNotification = JsonConvert.DeserializeObject<YoutubePubSubNotification>(youtubeNotificationJson.ToString());

                    Log.Info($"{channel} - {youtubePubSubNotification.VideoId}");

                    // 先捕捉當下的提醒，再按 owner 移除；之後新建的提醒不受影響。
                    Reminders.TryGetValue(youtubePubSubNotification.VideoId, out var owner);
                    await HandleDeletedVideoAsync(youtubePubSubNotification.VideoId, owner);
                }
                catch (Exception ex)
                {
                    Log.Error($"PubSub-Deleted {ex}");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.pubsub.NeedRegister", RedisChannel.PatternMode.Literal), async (channel, channelId) =>
            {
                // 這個 callback 是 async void（StackExchange.Redis 的 Action overload）：任何例外都會逃到程序層，
                // 因此解析、DB 查詢與送出全部包在例外邊界內。
                try
                {
                    string id = channelId.ToString();

                    using (var db = _dbService.GetDbContext())
                    {
                        if (db.YoutubeChannelSpider.Any((x) => x.ChannelId == id))
                        {
                            // Backend 找不到 HMAC secret 時的補送；LastSubscribeTime 一律等 challenge 成功才由 Backend 更新。
                            var result = await RequestWebSubSubscribeAsync(id, force: false, renewDue: false);
                            LogWebSubResult(id, result, "NeedRegister");
                        }
                        else
                        {
                            Log.Error($"後端要求重新註冊，但資料庫中沒有 ChannelId 為 {id} 的資料。");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), $"PubSub-NeedRegister: {channelId}");
                }
            });

            Log.Info("已建立 Redis 訂閱");

            // 由 Bot 擁有者控制（取代原本的 Notifier 指令）：切換錄影 / 強制重新訂閱 PubSub
            Bot.RedisSub.Subscribe(new RedisChannel("youtube.control.toggleRecord", RedisChannel.PatternMode.Literal), (channel, _) =>
            {
                IsRecord = !IsRecord;
                Log.Info($"[控制] 直播錄影已{(IsRecord ? "開啟" : "關閉")}");
            });

            Bot.RedisSub.Subscribe(new RedisChannel(RedisChannels.Youtube.ControlSubscribePubSub, RedisChannel.PatternMode.Literal), async (channel, message) =>
            {
                if (message == RedisChannels.Youtube.ControlSubscribePubSubDuePayload)
                {
                    Log.Info("[控制] 收到手動觸發續訂要求（依到期規則）");
                    await SubscribePubSubAsync(force: false, source: "手動觸發續訂");
                    return;
                }

                Log.Info("[控制] 收到強制重新註冊 PubSub 要求");
                await SubscribePubSubAsync(force: true, source: "強制重新註冊");
            });

            Bot.RedisSub.Subscribe(new RedisChannel(RedisChannels.Youtube.ControlCheckWebSubHealth, RedisChannel.PatternMode.Literal), async (channel, _) =>
            {
                // 與 youtube.pubsub.NeedRegister 相同：async void callback 整段包在例外邊界內。
                try
                {
                    Log.Info("[控制] 收到手動觸發 WebSub 健康檢查要求");
                    await CheckWebSubHealthAsync("手動觸發").ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), "WebSub 健康檢查手動觸發失敗");
                }
            });

            Bot.RedisSub.Subscribe(new RedisChannel("youtube.control.addVideo", RedisChannel.PatternMode.Literal), async (channel, videoId) =>
            {
                try
                {
                    string id = GetVideoId(videoId);
                    var item = await GetManualAddVideoAsync(id, $"[控制] addVideo: {id} 已存在，略過", $"[控制] addVideo: {id} 不存在").ConfigureAwait(false);
                    if (item == null)
                        return;

                    await AddOtherDataAsync(item);
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), $"[控制] addVideo: {videoId}");
                }
            });

            // 偵測排程（計畫 §12.1）：PeriodicRunner 以背景輪詢執行，支援 await、避免重入，並使用 CancellationToken。
            var token = GracefulShutdown.Token;
            PeriodicRunner.RunAsync("YT-reSchedule", TimeSpan.FromSeconds(5), TimeSpan.FromDays(1), () => { ReScheduleReminder(); return Task.CompletedTask; }, token);
            if (!_botConfig.DisableHoloNijisanji)
            {
                PeriodicRunner.RunAsync("YT-holo", TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5), HoloScheduleAsync, token);
                PeriodicRunner.RunAsync("YT-niji", TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), NijisanjiScheduleAsync, token);
            }
            PeriodicRunner.RunAsync("YT-other", TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(5), OtherScheduleAsync, token);
            PeriodicRunner.RunAsync("YT-checkSchedule", TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15), CheckScheduleTime, token);
            // 聊天室窗口期滿後只確認一次；獨立輪詢，不依賴之後有沒有事件。
            PeriodicRunner.RunAsync("YT-chatOnlyFinal", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), CheckChatOnlyWindowsAsync, token);
            PeriodicRunner.RunAsync("YT-saveDb", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), () =>
            {
                SaveDateBase();
                _newStreamClaims.RemoveExpired();
                _pollThrottle.RemoveExpired();
                _chatOnlyWindow.RemoveIdle();
                return Task.CompletedTask;
            }, token);

#if !RELEASE
            return;
#endif

            PeriodicRunner.RunAsync("YT-subscribePubSub", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30), () => SubscribePubSubAsync(), token);

            // Atom 補償輪詢（計畫 §6.4）：WebSub 仍是主要來源，這裡只補「續訂沒有被確認」的頻道，不另建分類或通知邏輯。
            PeriodicRunner.RunAsync("YT-atom", TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(15), AtomFallbackAsync, token);

            // 會限影片探索（原 Notifier 每 5 分鐘 Timer，搬來 Scraper 單例執行，避免多 shard 重複燒配額）
            if (!_botConfig.DisableYoutubeMember)
                PeriodicRunner.RunAsync("YT-memberVideoCheck", TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5), CheckMemberShipOnlyVideoIdAsync, token);

            // 每日 00:00 定時檢查 YouTube 頻道名稱
            var now = DateTime.Now;
            var dueTime = now.Date.AddDays(1) - now;
            PeriodicRunner.RunAsync("YT-channelTitleCheck", dueTime, TimeSpan.FromDays(1), CheckAndUpdateYoutubeChannelTitlesAsync, token);

            // 每日 06:00 WebSub 健康檢查：時間點避開午夜的頻道名稱檢查，登入後一個半小時內有異常當天就能發現。
            var healthDueTime = now.Date.AddHours(6) > now
                ? now.Date.AddHours(6) - now
                : now.Date.AddHours(6).AddDays(1) - now;
            PeriodicRunner.RunAsync("YT-websubHealth", healthDueTime, TimeSpan.FromDays(1), () => CheckWebSubHealthAsync("每日排程"), token);
        }

        #region 匯流排發布 helper
        /// <summary>
        /// 偵測端：由 <see cref="TableVideo"/> 建立 DTO 並 publish 至通知匯流排。
        /// 回傳 false 代表發布失敗（已記錄），呼叫端可據此保留補償用的狀態（例如 Atom validator）。
        /// </summary>
        internal async Task<bool> PublishYoutubeNotificationAsync(TableVideo streamVideo, YoutubeNoticeType noticeType,
            DateTime? actualStart = null, DateTime? actualEnd = null, bool isMemberOnly = false,
            DateTime? previousScheduledStartTime = null, bool isUnarchived = false)
        {
            var terminalKind = YoutubeTerminalEventRegistry.Classify(noticeType, isMemberOnly, isUnarchived);
            var dto = CreateYoutubeNotification(streamVideo, noticeType, actualStart, actualEnd, isMemberOnly,
                previousScheduledStartTime, isUnarchived);

            try
            {
                if (terminalKind.HasValue)
                {
                    var decision = await _terminalEvents.ExecuteOnceAsync(
                        streamVideo.VideoId,
                        terminalKind.Value,
                        () => NotificationBus.PublishAsync(Bot.RedisDb, NotifyType.Youtube, dto)).ConfigureAwait(false);
                    if (decision.Action == YoutubeTerminalEventAction.IgnoreDuplicate)
                    {
                        Log.Warn($"YouTube 終止事件重複通知，略過：{streamVideo.VideoId} / {terminalKind}，已處理 {decision.ClaimedKind}");
                    }
                    return true;
                }

                await NotificationBus.PublishAsync(Bot.RedisDb, NotifyType.Youtube, dto).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"PublishYoutubeNotificationAsync: {streamVideo.VideoId} / {noticeType}");
                return false;
            }
        }

        /// <summary>
        /// 發布存檔轉移私訊。不經過終止事件去重：同一部影片的一般關台通知可能已先發過，私訊仍要送。
        /// </summary>
        private async Task PublishArchiveOwnerNoticeAsync(TableVideo streamVideo, YoutubeNoticeType noticeType,
            DateTime? actualStart = null, DateTime? actualEnd = null, bool isMemberOnly = false, bool isUnarchived = false)
        {
            try
            {
                var dto = CreateYoutubeNotification(streamVideo, noticeType, actualStart, actualEnd, isMemberOnly,
                    null, isUnarchived);
                await NotificationBus.PublishAsync(Bot.RedisDb, NotifyType.YoutubeArchiveOwner, dto).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"PublishArchiveOwnerNoticeAsync: {streamVideo.VideoId} / {noticeType}");
            }
        }

        private static YoutubeNotification CreateYoutubeNotification(TableVideo streamVideo, YoutubeNoticeType noticeType,
            DateTime? actualStart, DateTime? actualEnd, bool isMemberOnly, DateTime? previousScheduledStartTime, bool isUnarchived)
            => new()
            {
                NoticeType = noticeType,
                VideoId = streamVideo.VideoId,
                ChannelId = streamVideo.ChannelId,
                ChannelTitle = streamVideo.ChannelTitle,
                VideoTitle = streamVideo.VideoTitle,
                ScheduledStartTime = streamVideo.ScheduledStartTime,
                PreviousScheduledStartTime = previousScheduledStartTime,
                ActualStartTime = actualStart,
                ActualEndTime = actualEnd,
                IsMemberOnly = isMemberOnly,
                IsUnarchived = isUnarchived,
                ChannelType = streamVideo.ChannelType,
            };

        /// <summary>偵測端：以 videoId 查找（DB / addNewStreamVideo / API item）後 publish。對應原 SendStreamMessageAsync(string,...) 行為。</summary>
        private async Task PublishByVideoIdAsync(string videoId, YoutubeNoticeType noticeType,
            DateTime? actualStart = null, DateTime? actualEnd = null, bool isMemberOnly = false, YTApiVideo item = null)
        {
            TableVideo streamVideo = SharedExtensions.GetStreamVideoByVideoId(videoId);

            if (streamVideo == null)
            {
                if (addNewStreamVideo.ContainsKey(videoId))
                {
                    streamVideo = addNewStreamVideo[videoId];
                }
                else
                {
                    try
                    {
                        item ??= await GetVideoAsync(videoId).ConfigureAwait(false);
                        if (item == null) return;

                        if (!DateTime.TryParse(item.LiveStreamingDetails?.ActualStartTimeRaw, out var startTime))
                        {
                            if (!DateTime.TryParse(item.LiveStreamingDetails?.ScheduledStartTimeRaw, out startTime))
                                return;
                        }

                        streamVideo = new TableVideo()
                        {
                            ChannelId = item.Snippet.ChannelId,
                            ChannelTitle = item.Snippet.ChannelTitle,
                            VideoId = item.Id,
                            VideoTitle = item.Snippet.Title,
                            ScheduledStartTime = startTime,
                            ChannelType = TableVideo.YTChannelType.Other
                        };

                        // 錄影工具回報的影片可能還沒落庫，分類要跟偵測端一致，警告頻道才不會被放進類型廣播。
                        streamVideo.ChannelType = GetChannelType(streamVideo.ChannelId);

                        if (!addNewStreamVideo.TryAdd(streamVideo.VideoId, streamVideo))
                            return;
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex.Demystify(), $"PublishByVideoIdAsync-GetVideoAsync: {videoId}");
                        return;
                    }
                }
            }

            await PublishYoutubeNotificationAsync(streamVideo, noticeType, actualStart, actualEnd, isMemberOnly).ConfigureAwait(false);
        }

        /// <summary>偵測端：publish 伺服器橫幅變更事件（由 Notifier 消費後呼叫 GetGuild 並更新伺服器橫幅）。</summary>
        private async Task PublishBannerAsync(string channelId, string videoId)
        {
            try
            {
                await NotificationBus.PublishAsync(Bot.RedisDb,
                    NotifyType.Banner,
                    new BannerChangeNotification { ChannelId = channelId, VideoId = videoId }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"PublishBannerChange: {channelId} / {videoId}");
            }
        }

        /// <summary>API 查無影片時，改發布 youtube.deletestream 交給刪除流程處理。</summary>
        private static async Task PublishDeleteStreamAsync(string videoId)
        {
            Log.Warn($"找不到影片，發布刪除事件：{videoId}");
            await Bot.RedisSub.PublishAsync(new RedisChannel("youtube.deletestream", RedisChannel.PatternMode.Literal), videoId);
        }

        /// <summary>
        /// 影片或待機室被刪除的共同處理：清掉還沒落庫的暫存與當下的提醒，避免之後對已刪除的影片發出開台通知。
        /// 已落庫的影片標成私有，重啟後不再排提醒；只釋放已完成的 claim，處理中的不動。
        /// 已驗證的 WebSub 之後可以透過 <see cref="TryReconfirmPrivateVideoAsync"/> 重新確認。
        /// </summary>
        /// <param name="owner">
        /// 外部刪除入口當下捕捉到的提醒；只有這一筆會被移除，不會動到之後新建的提醒。
        /// 已由 <see cref="ApplyReminderActionAsync"/> 取走提醒的路徑傳 null，避免二次移除。
        /// </param>
        private async Task HandleDeletedVideoAsync(string videoId, ReminderItem owner = null)
        {
            TableVideo streamVideo = null;
            if (addNewStreamVideo.TryGetValue(videoId, out var pending)
                && addNewStreamVideo.TryRemove(new KeyValuePair<string, TableVideo>(videoId, pending)))
            {
                streamVideo = pending;
            }

            if (owner != null)
                RemoveReminder(videoId, owner.StreamVideo, owner);

            _newStreamClaims.ReleaseCompleted(videoId);
            _chatOnlyWindow.Remove(videoId);

            if (streamVideo == null)
            {
                streamVideo = SharedExtensions.GetStreamVideoByVideoId(videoId);
                if (streamVideo == null)
                {
                    Log.Info($"刪除事件查無影片，略過：{videoId}");
                    return;
                }

                streamVideo.IsPrivate = true;
                using var db = _dbService.GetDbContext();
                if (!db.UpdateAndSave(streamVideo))
                    Log.Warn($"刪除事件無法標記私有：{streamVideo.VideoId}");
            }

            await PublishYoutubeNotificationAsync(streamVideo, YoutubeNoticeType.Delete).ConfigureAwait(false);
        }

        /// <summary>
        /// 錄影程序 endstream / memberonly 共用：向 API 確認影片已關台並取得開播與關台時間。
        /// 查無影片會發布刪除事件；尚未關台只記錄 log。兩者皆回傳 null。
        /// </summary>
        private async Task<(YTApiVideo Item, DateTime Start, DateTime End)?> GetEndedVideoAsync(string videoId)
        {
            var item = await GetVideoAsync(videoId).ConfigureAwait(false);
            if (item == null)
            {
                await PublishDeleteStreamAsync(videoId);
                return null;
            }

            if (string.IsNullOrEmpty(item.LiveStreamingDetails.ActualEndTimeRaw))
            {
                Log.Warn("還沒關台");
                return null;
            }

            var startTime = DateTime.Parse(item.LiveStreamingDetails.ActualStartTimeRaw);
            var endTime = DateTime.Parse(item.LiveStreamingDetails.ActualEndTimeRaw);
            return (item, startTime, endTime);
        }

        /// <summary>
        /// 手動新增影片（youtube.addstream / youtube.control.addVideo）共用：已知影片或 API 查無時記錄對應 log 並回傳 null。
        /// </summary>
        private async Task<YTApiVideo> GetManualAddVideoAsync(string videoId, string alreadyExistsLog, string notFoundLog)
        {
            if (IsKnownVideo(videoId))
            {
                Log.Warn(alreadyExistsLog);
                return null;
            }

            var item = await GetVideoAsync(videoId).ConfigureAwait(false);
            if (item == null)
                Log.Warn(notFoundLog);

            return item;
        }

        #endregion

        #region API 委派（Shared.YoutubeApiService 單一來源）
        public Task<YTApiVideo> GetVideoAsync(string videoId) => _apiService.GetVideoAsync(videoId);
        private Task<IEnumerable<YTApiVideo>> GetVideosAsync(IEnumerable<string> videoIds, CancellationToken cancellationToken = default)
            => _apiService.GetVideosAsync(videoIds, cancellationToken);
        public string GetVideoId(string videoUrl) => _apiService.GetVideoId(videoUrl);

        /// <summary>對 Google Hub 送出單一頻道的 WebSub subscribe；<paramref name="force"/> 供 owner 強制重新訂閱（可清除 denied）。</summary>
        private Task<YoutubeWebSubRequestResult> RequestWebSubSubscribeAsync(string channelId, bool force, bool renewDue)
            => _webSubService.RequestAsync(channelId, subscribe: true, force: force, renewDue: renewDue);

        private static void LogWebSubResult(string channelId, YoutubeWebSubRequestResult result, string source)
        {
            switch (result.Outcome)
            {
                case YoutubeWebSubRequestOutcome.Accepted:
                    Log.Info($"已送出 YT WebSub 訂閱要求，等待 challenge：{channelId}（{source}）");
                    break;
                case YoutubeWebSubRequestOutcome.Suppressed:
                    Log.Warn($"YT WebSub 訂閱先前已被 Hub 拒絕，未重送：{channelId}（{source}）");
                    break;
                case YoutubeWebSubRequestOutcome.PermanentFailure:
                    Log.Error($"YT WebSub 訂閱被永久拒絕，略過該頻道：{channelId} / HTTP {(int?)result.StatusCode} / {result.DiagnosticSummary}（{source}）");
                    break;
                case YoutubeWebSubRequestOutcome.TransientFailure:
                    // 沒有狀態碼代表根本沒送到 Hub（Retry-After 未到期、鎖被占用、網路錯誤），不要印出空白的 HTTP。
                    string status = result.StatusCode is { } code ? $"HTTP {(int)code}" : "未送出";
                    Log.Warn($"YT WebSub 訂閱暫時失敗：{channelId} / {status} / {result.DiagnosticSummary}（{source}）");
                    break;
            }
        }
        #endregion

        /// <summary>取得未知影片 claim 的結果；呼叫端必須區分「別人正在處理」與「已知」。</summary>
        private enum UnknownVideoClaim
        {
            /// <summary>已取得 claim，可以繼續查詢與處理。</summary>
            Claimed,

            /// <summary>已存在於待寫入集合或資料庫，不需要再處理。</summary>
            AlreadyKnown,

            /// <summary>其他排程持有 claim，結果尚未確定。</summary>
            Busy,
        }

        /// <summary>
        /// 依序使用程序內 claim、待寫入集合與資料庫判斷影片是否需要進一步處理。
        /// <para>
        /// 已完成的 claim 會留在快取直到 TTL 到期，因此「已知」必須先於 claim 判斷，否則剛處理過的影片
        /// 會被下一個排程當成「處理中」，讓 Atom 的 validator 整整一天無法前進（每輪重抓完整 feed）。
        /// </para>
        /// <para>
        /// Atom 與排程爬蟲都經過這裡；WebSub 另外先取得一次已知資料，才能順便判斷私有影片要不要重新確認。
        /// </para>
        /// </summary>
        private UnknownVideoClaim ClaimUnknownVideo(string videoId, YoutubeVideoClaimCache.Batch claims)
        {
            if (IsKnownVideo(videoId))
                return UnknownVideoClaim.AlreadyKnown;

            return claims.TryClaim(videoId) ? UnknownVideoClaim.Claimed : UnknownVideoClaim.Busy;
        }

        /// <summary>影片已在待寫入集合或資料庫中。</summary>
        private static bool IsKnownVideo(string videoId)
            => addNewStreamVideo.ContainsKey(videoId) || SharedExtensions.HasStreamVideoByVideoId(videoId);

        private bool TryClaimUnknownVideo(string videoId, YoutubeVideoClaimCache.Batch claims,
            TableVideo.YTChannelType sourceType = TableVideo.YTChannelType.Other)
        {
            if (_pollThrottle.ShouldSkip(videoId))
                return false;

            if (_chatOnlyWindow.GetPollingAction(videoId) != ChatOnlyPollingAction.None)
            {
                // 影片還在排程裡：只更新最後看到時間與來源分類，不做任何查詢。
                _chatOnlyWindow.Touch(videoId, sourceType);
                return false;
            }

            return ClaimUnknownVideo(videoId, claims) == UnknownVideoClaim.Claimed;
        }

        /// <summary>取得已知影片：暫存優先，其次資料庫；找不到回傳 null。</summary>
        private static TableVideo GetKnownVideo(string videoId)
            => addNewStreamVideo.TryGetValue(videoId, out var pending)
                ? pending
                : SharedExtensions.GetStreamVideoByVideoId(videoId);

        /// <summary>
        /// 已標記私有的影片重新出現在已驗證的 WebSub：重新確認一次，排程還在就恢復提醒，已開台就照開台處理。
        /// 已結束、沒有開台證據或不是直播的影片維持私有，不補發歷史通知。一般已知影片直接跳過。
        /// 警告頻道一樣可以恢復，恢復後的通知仍然只給明確訂閱者。
        /// </summary>
        private async Task TryReconfirmPrivateVideoAsync(TableVideo known)
        {
            if (!known.IsPrivate)
                return;

            // 兩則 WebSub 同時到達時只讓一則確認：先清掉前一輪完成的 claim，再取短期 claim。
            // 處理中的 claim 不動。
            _newStreamClaims.ReleaseCompleted(known.VideoId);
            using var claims = _newStreamClaims.CreateBatch();
            if (!claims.TryClaim(known.VideoId))
                return;

            // 取得 claim 後再看一次狀態，另一則可能已經確認完成或又被標回私有。
            TableVideo current = SharedExtensions.GetStreamVideoByVideoId(known.VideoId);
            if (current is not { IsPrivate: true })
                return;

            YTApiVideo item = await GetVideoAsync(known.VideoId).ConfigureAwait(false);
            if (item?.LiveStreamingDetails == null)
                return;

            var decision = await ClassifyApiVideoAsync(item).ConfigureAwait(false);
            if (decision.Action is not (YoutubeApiVideoAction.Scheduled or YoutubeApiVideoAction.Started))
                return;

            // 已結束的直播不補歷史開台通知。
            if (decision.Action == YoutubeApiVideoAction.Started && !IsStillLive(item))
                return;

            DateTime startTime = decision.EventTime.Value;
            if (decision.Action == YoutubeApiVideoAction.Scheduled && startTime <= DateTime.Now)
                return;

            using var db = _dbService.GetDbContext();
            TableVideo persisted = GetDbVideoByType(db, current);
            if (persisted == null)
                return;

            persisted.IsPrivate = false;
            persisted.ChannelTitle = item.Snippet.ChannelTitle;
            persisted.VideoTitle = item.Snippet.Title;
            persisted.ScheduledStartTime = startTime;
            db.UpdateAndSave(persisted);

            Log.Info($"影片重新公開，恢復排程：{persisted.ChannelType} / {persisted.VideoId} / {startTime:O}");

            if (decision.Action == YoutubeApiVideoAction.Started)
                await HandleStreamStartAsync(persisted, item, db).ConfigureAwait(false);
            else
                StartReminder(persisted, persisted.ChannelType);
        }

        /// <summary>
        /// WebSub 與 Atom 共用的影片處置入口（計畫 §5.6）：警告頻道與已認可頻道都走
        /// <see cref="AddOtherDataAsync"/>，只有存進哪一張表不同，通知分類、隱私與提醒沒有第二套邏輯。
        /// 看不到 API 資料時回傳未完成，不建立假資料，claim 由呼叫端釋放後再重試。
        /// </summary>
        /// <param name="prefetched">呼叫端已取得的 API 資料；Atom 批次查詢後直接沿用，避免重複查詢。</param>
        /// <param name="sourceType">來源本身的類型；聊天室最後確認要沿用第一次看到的 Holo／彩虹社分類。</param>
        private async Task<DiscoveredVideoResult> ProcessDiscoveredVideoAsync(string videoId, YTApiVideo prefetched = null,
            TableVideo.YTChannelType sourceType = TableVideo.YTChannelType.Other)
        {
            try
            {
                // WebSub 每個未知 ID 查一次 videos.list（snippet,contentDetails,liveStreamingDetails），
                // 分類、偽裝貼文與開台提醒都用這一份資料。
                YTApiVideo item = prefetched ?? await GetVideoAsync(videoId).ConfigureAwait(false);
                if (item == null)
                {
                    Log.Warn($"找不到影片，稍後重試：{videoId}");
                    return new DiscoveredVideoResult(false, false);
                }

                // WebSub 與 Atom 是即時事件，不受首次掃描的抑制影響。
                YoutubeApiVideoAction action = YoutubeApiVideoAction.Ignore;
                bool completed = await AddOtherDataAsync(item, notifyOnFirstScan: true, sourceType: sourceType,
                    onClassified: (classified) => action = classified).ConfigureAwait(false);

                // 只有聊天室是「查到了、但還不能處理」：期滿後的新 WebSub 不用為此再重試。
                return new DiscoveredVideoResult(completed, action == YoutubeApiVideoAction.ActiveChatOnly);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"ProcessDiscoveredVideo: {videoId}");
                return new DiscoveredVideoResult(false, false);
            }
        }

        /// <summary>未知影片的處理結果。<c>ChatOnly</c> 代表這次已確認仍是只有聊天室，不是暫時失敗。</summary>
        private readonly record struct DiscoveredVideoResult(bool Completed, bool ChatOnly);

        private bool CanRecord(DataBase.Table.Video streamVideo)
        {
            if (_botConfig.DisableRecording)
                return false;

            using var db = _dbService.GetDbContext();
            return IsRecord && db.RecordYoutubeChannel.AsNoTracking().Any((x) => x.YoutubeChannelId.Trim() == streamVideo.ChannelId.Trim());
        }

        /// <summary>
        /// 定期續訂（計畫 §8.3）：以既有 7 天政策加上「HMAC secret 缺失或 TTL 已接近緩衝」挑出需要續訂的頻道，
        /// 逐一送出 subscribe。暫時性失敗停止本輪（交給下一個週期），永久性失敗只略過該頻道。
        /// </summary>
        /// <param name="source">log 用的來源標籤，區分定期續訂、手動觸發與強制重新註冊。</param>
        internal async Task SubscribePubSubAsync(bool force = false, string source = "定期續訂")
        {
            if (!force)
            {
                // 正在跑的那輪不論是哪一種都會涵蓋到期頻道，這次直接略過。
                if (!await _subscribePubSubGate.WaitAsync(0).ConfigureAwait(false))
                {
                    Log.Info($"YT WebSub 已有一輪註冊在執行，略過本次{source}");
                    return;
                }
            }
            else
            {
                // owner 的強制要求不能丟，要等目前這輪結束再跑；已經有一個在排隊就不再多排。
                if (Interlocked.Exchange(ref _forceSubscribePending, 1) == 1)
                {
                    Log.Warn("YT WebSub 已有強制重新註冊在排隊，忽略本次要求");
                    return;
                }

                await _subscribePubSubGate.WaitAsync().ConfigureAwait(false);

                // 拿到鎖才清除，執行期間再收到的強制要求會排進下一輪，不會被這輪吞掉。
                Volatile.Write(ref _forceSubscribePending, 0);
            }

            try
            {
                await SubscribePubSubCoreAsync(force, source).ConfigureAwait(false);
            }
            finally
            {
                _subscribePubSubGate.Release();
            }
        }

        private async Task SubscribePubSubCoreAsync(bool force, string source)
        {
            try
            {
                // Retry-After 期間每個頻道都會被擋下，整輪直接略過，不讓第一個頻道被算成已處理。
                if (_webSubService.RetryAfterUntilUtc is { } retryUntil)
                {
                    Log.Warn($"YT WebSub Hub 要求稍後再試，略過本輪{source}：等到 {retryUntil.ToLocalTime():HH:mm:ss}"
                        + $"（還有 {Math.Ceiling((retryUntil - DateTimeOffset.UtcNow).TotalSeconds):0} 秒）");
                    return;
                }

                List<ChannelSubscriptionState> channels;
                using (var db = _dbService.GetDbContext())
                {
                    channels = await db.YoutubeChannelSpider
                        .AsNoTracking()
                        .Select((x) => new ChannelSubscriptionState(x.ChannelId, x.LastSubscribeTime))
                        .ToListAsync();
                }

                if (channels.Count == 0)
                    return;

                // 分開計數：檢查過幾個、其中到期要送幾個、Hub 實際受理幾個；
                // 舊的單一計數把「被擋下的那一個」也算進去，看起來像已經送出。
                int checkedCount = 0, dueCount = 0, acceptedCount = 0;
                bool stoppedByTransient = false;
                foreach (var item in channels)
                {
                    if (Bot.IsDisconnect)
                        break;

                    checkedCount++;
                    bool renewDue;
                    try
                    {
                        renewDue = force || await _webSubService.IsRenewalDueAsync(item.ChannelId, item.LastSubscribeTime, DateTime.Now);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex.Demystify(), $"檢查 YT WebSub 訂閱狀態失敗，略過該頻道：{item.ChannelId}");
                        continue;
                    }

                    if (!renewDue)
                        continue;

                    dueCount++;
                    var result = await RequestWebSubSubscribeAsync(item.ChannelId, force, renewDue: true);
                    LogWebSubResult(item.ChannelId, result, source);

                    if (result.Outcome == YoutubeWebSubRequestOutcome.Accepted)
                        acceptedCount++;

                    // 429／5xx／網路錯誤代表 Hub 端有狀況，停止本輪避免無意義的重試。
                    if (result.Outcome == YoutubeWebSubRequestOutcome.TransientFailure)
                    {
                        stoppedByTransient = true;
                        break;
                    }
                }

                string summary = $"檢查 {checkedCount}/{channels.Count} 個頻道，其中到期 {dueCount} 個，Hub 受理 {acceptedCount} 個";
                if (stoppedByTransient)
                {
                    string retryHint = _webSubService.RetryAfterUntilUtc is { } until
                        ? $"，Hub 要求等到 {until.ToLocalTime():HH:mm:ss} 再試"
                        : "，下一輪排程再試";
                    Log.Warn($"YT WebSub {source}遇到暫時失敗，提前停止本輪：{summary}{retryHint}");
                }
                else if (dueCount != 0)
                {
                    Log.Info($"YT WebSub {source}本輪結束：{summary}");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), "SubscribePubSubAsync 發生錯誤");
            }
        }

        /// <summary>續訂篩選所需的最小欄位，避免把整個 entity 拉進記憶體。</summary>
        private sealed record ChannelSubscriptionState(string ChannelId, DateTime LastSubscribeTime);

        /// <summary>每天 00:00 檢查所有 YoutubeChannelSpider 的頻道名稱，若有異動則自動更新。</summary>
        private async Task CheckAndUpdateYoutubeChannelTitlesAsync()
        {
            int updatedCount = 0;
            int totalCount = 0;
            try
            {
                using (var db = _dbService.GetDbContext())
                {
                    var allChannels = db.YoutubeChannelSpider.AsNoTracking().ToList();
                    var channelIdList = allChannels.Select(x => x.ChannelId).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
                    totalCount = channelIdList.Count;
                    var chunkSize = 50;
                    for (int i = 0; i < channelIdList.Count; i += chunkSize)
                    {
                        var chunk = channelIdList.Skip(i).Take(chunkSize).ToList();
                        try
                        {
                            var request = YouTubeService.Channels.List("snippet");
                            request.Id = string.Join(",", chunk);
                            var response = await request.ExecuteAsync();
                            var channelTitleDict = response.Items.ToDictionary(x => x.Id, x => x.Snippet.Title);

                            foreach (var channelId in chunk)
                            {
                                var spider = db.YoutubeChannelSpider.FirstOrDefault(x => x.ChannelId == channelId);
                                if (spider == null) continue;
                                if (channelTitleDict.TryGetValue(channelId, out var newTitle))
                                {
                                    if (spider.ChannelTitle != newTitle)
                                    {
                                        spider.ChannelTitle = newTitle;
                                        db.YoutubeChannelSpider.Update(spider);
                                        updatedCount++;
                                    }
                                }
                                else
                                {
                                    Log.Warn($"YouTube API 查無此頻道或回傳異常：{channelId}");
                                }
                            }
                            db.SaveChanges();
                        }
                        catch (Exception ex)
                        {
                            Log.Warn($"YouTube API 批次查詢失敗：{ex.Message}");
                        }
                    }
                }
                Log.Info($"YouTube 頻道名稱每日檢查：已更新 {updatedCount} / {totalCount} 個頻道");
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"每日 YouTube 頻道名稱檢查任務失敗");
            }
        }

        private async Task GetOrCreateNijisanjiLiverListAsync(string affiliation, bool forceRefresh = false)
        {
            if (!forceRefresh)
            {
                try
                {
                    if (await Bot.RedisDb.KeyExistsAsync($"youtube.nijisanji.liver.{affiliation}"))
                    {
                        var liver = JsonConvert.DeserializeObject<List<NijisanjiLiverJson>>(await Bot.RedisDb.StringGetAsync($"youtube.nijisanji.liver.{affiliation}"));
                        foreach (var item in liver)
                        {
                            NijisanjiLiverContents.Add(item);
                        }
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), $"GetOrCreateNijisanjiLiverListAsync-GetRedisData-{affiliation}");
                }
            }

            try
            {
                var json = await _nijisanjiApiHttpClient.GetStringAsync($"https://www.nijisanji.jp/api/livers?limit=300&orderKey=subscriber_count&order=asc&affiliation={affiliation}&locale=ja&includeAll=true");
                var liver = JsonConvert.DeserializeObject<List<NijisanjiLiverJson>>(json);
                await Bot.RedisDb.StringSetAsync($"youtube.nijisanji.liver.{affiliation}", JsonConvert.SerializeObject(liver), TimeSpan.FromDays(1));
                foreach (var item in liver)
                {
                    NijisanjiLiverContents.Add(item);
                }
                Log.New($"GetOrCreateNijisanjiLiverListAsync: {affiliation} 已更新");
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"GetOrCreateNijisanjiLiverListAsync-GetLiver-{affiliation}");
            }
        }
    }

    public class ReminderItem
    {
        public DataBase.Table.Video StreamVideo { get; set; }
        public Timer Timer { get; set; }
        public DataBase.Table.Video.YTChannelType ChannelType { get; set; }
        public int RetryPending;
    }

    public class YoutubePubSubNotification
    {
        public enum YTNotificationType { CreateOrUpdated, Deleted }

        public YTNotificationType NotificationType { get; set; } = YTNotificationType.CreateOrUpdated;
        public string VideoId { get; set; }
        public string ChannelId { get; set; }
        public string Title { get; set; }
        public string Link { get; set; }
        public DateTime Published { get; set; }
        public DateTime Updated { get; set; }

        public override string ToString()
        {
            switch (NotificationType)
            {
                case YTNotificationType.CreateOrUpdated:
                    return $"({NotificationType} at {Updated}) {ChannelId} - {VideoId} | {Title}";
                case YTNotificationType.Deleted:
                    return $"({NotificationType} at {Published}) {ChannelId} - {VideoId}";
            }
            return "";
        }
    }
}
