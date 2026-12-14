using Discord.Interactions;
using DiscordStreamNotifyBot.DataBase;
using DiscordStreamNotifyBot.DataBase.Table;
using DiscordStreamNotifyBot.Interaction;
using DiscordStreamNotifyBot.Localization;
using DiscordStreamNotifyBot.Shared;
using DiscordStreamNotifyBot.Shared.Messages;
using DiscordStreamNotifyBot.SharedService.AdminSettings;
using DiscordStreamNotifyBot.SharedService.Cluster;
using DiscordStreamNotifyBot.SharedService.Member;
using Google.Apis.YouTube.v3;
using HtmlAgilityPack;
using Newtonsoft.Json.Linq;
using Polly;
using System.Globalization;
using System.Text;
using TableVideo = DiscordStreamNotifyBot.DataBase.Table.Video;
using YTApiVideo = Google.Apis.YouTube.v3.Data.Video;

namespace DiscordStreamNotifyBot.SharedService.Youtube
{
    /// <summary>
    /// YouTube 指令支援 + 通知發送（Notifier 專用）：指令所需的 YouTube API 一律委派 Shared
    /// <see cref="Shared.YoutubeApiService"/>；消費匯流排 <see cref="YoutubeNotification"/> / <see cref="BannerChangeNotification"/>
    /// 後重建 embed，只發送給本 shard 持有的伺服器（含建立活動、更換伺服器橫幅）。
    /// 偵測（排程爬取 / Redis 訂閱 / PubSub 維護 / reminder 排程）由 Scraper 負責。
    /// </summary>
    public partial class YoutubeStreamService : IInteractionService
    {
        public enum NoticeType
        {
            [ChoiceDisplay("New waiting room")]
            NewStream,
            [ChoiceDisplay("New upload")]
            NewVideo,
            [ChoiceDisplay("Stream or premiere started")]
            Start,
            [ChoiceDisplay("Stream or premiere ended")]
            End,
            [ChoiceDisplay("Schedule changed")]
            ChangeTime,
            [ChoiceDisplay("Deleted or made private")]
            Delete
        }

        public enum NowStreamingHost
        {
            [ChoiceDisplay("Holo")]
            Holo,
            //[ChoiceDisplay("彩虹社")]
            //Niji
        }

        /// <summary>YouTube API 用戶端，委派至 Shared 的 <see cref="Shared.YoutubeApiService"/>（單一來源）。</summary>
        public YouTubeService YouTubeService => _apiService.YouTubeService;

        private static readonly HttpClient SharedHttpClient = new HttpClient();

        private readonly DiscordSocketClient _client;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly MainDbService _dbService;
        private readonly BotConfig _botConfig;
        private readonly Shared.YoutubeApiService _apiService;
        private readonly NoticeCache<NoticeYoutubeStreamChannel> _noticeCache;
        private readonly BotLocalizer _localizer;
        private readonly GuildLocaleService _guildLocaleService;
        private readonly CommandDisplayResolver _commandDisplayResolver;
        private readonly EmojiService _emojiService;
        private readonly NotifierMetrics _metrics;
        private readonly MemberOperationCoordinator _operationCoordinator;
        private readonly ClusterQueryService _clusterQuery;
        private readonly SharedService.Youtube.YoutubeWebSubService _webSubService;
        private readonly SharedService.Youtube.YoutubeAtomValidatorStore _atomValidators;

        public YoutubeStreamService(DiscordSocketClient client, IHttpClientFactory httpClientFactory,
            BotConfig botConfig, EmojiService emojiService, MainDbService dbService,
            Shared.YoutubeApiService apiService, BotLocalizer localizer,
            GuildLocaleService guildLocaleService, CommandDisplayResolver commandDisplayResolver,
            NotifierMetrics metrics, MemberOperationCoordinator operationCoordinator,
            ClusterQueryService clusterQuery, SharedService.Youtube.YoutubeWebSubService webSubService,
            SharedService.Youtube.YoutubeAtomValidatorStore atomValidators)
        {
            _client = client;
            _httpClientFactory = httpClientFactory;
            _dbService = dbService;
            _botConfig = botConfig;
            _apiService = apiService;
            _localizer = localizer;
            _guildLocaleService = guildLocaleService;
            _commandDisplayResolver = commandDisplayResolver;
            _emojiService = emojiService;
            _metrics = metrics;
            _operationCoordinator = operationCoordinator;
            _clusterQuery = clusterQuery;
            _webSubService = webSubService;
            _atomValidators = atomValidators;
            _noticeCache = new NoticeCache<NoticeYoutubeStreamChannel>(dbService, db => db.NoticeYoutubeStreamChannel.AsNoTracking().ToList());
        }

        #region 指令支援（委派 Shared YoutubeApiService）
        public Task<string> GetChannelIdAsync(string channelUrl) => _apiService.GetChannelIdAsync(channelUrl);

        public string GetVideoId(string videoUrl) => _apiService.GetVideoId(videoUrl);

        public Task<string> GetChannelTitle(string channelId, CancellationToken cancellationToken = default)
            => _apiService.GetChannelTitle(channelId, cancellationToken);

        public Task<List<string>> GetChannelTitle(IEnumerable<string> channelId, bool formatUrl) => _apiService.GetChannelTitle(channelId, formatUrl);

        public Task<YTApiVideo> GetVideoAsync(string videoId) => _apiService.GetVideoAsync(videoId);

        /// <summary>
        /// WebSub subscribe／unsubscribe；unsubscribe 代表爬蟲已被移除，順手清掉 Atom validator，
        /// 避免同一頻道之後重新加入時被舊 ETag 誤導成 304。
        /// <para>
        /// 一律不回傳例外：取消訂閱失敗或清理失敗都只記錄，不阻止使用者移除本地 crawler（best-effort 語意）。
        /// </para>
        /// </summary>
        public async Task<SharedService.Youtube.YoutubeWebSubRequestResult> PostSubscribeRequestAsync(string channelId, bool subscribe = true)
        {
            try
            {
                var result = await _webSubService.RequestAsync(channelId, subscribe).ConfigureAwait(false);
                if (!subscribe)
                {
                    try
                    {
                        await _atomValidators.RemoveAsync(channelId).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"移除 YouTube 爬蟲後清除 Atom validator 失敗: {channelId} / {ex.GetType().Name}");
                    }
                }

                return result;
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"YouTube WebSub 要求失敗: {channelId} / subscribe={subscribe}");
                return SharedService.Youtube.YoutubeWebSubRequestResult.Transient(null, null, ex.GetType().Name);
            }
        }

        /// <summary>
        /// owner 對單一頻道強制重新訂閱：可清除 denied 狀態，送出前確保 pending 為未確認狀態
        /// （已確認或 denied 的換新，未確認的沿用）。不經過 Scraper 的批次控制訊息，其他頻道不受影響。
        /// <para>
        /// renewDue 必須為 true：既有 pending 已確認時才會 Replace；若沿用舊 pending，Backend 收到 challenge
        /// 會走已確認分支而不更新 LastSubscribeTime，呼叫端先寫入的到期標記就無法被修正。
        /// </para>
        /// <para>不回傳例外：失敗只記錄並回傳對應結果，由呼叫端決定如何回報。</para>
        /// </summary>
        public async Task<SharedService.Youtube.YoutubeWebSubRequestResult> ForceResubscribeAsync(string channelId)
        {
            try
            {
                return await _webSubService.RequestAsync(channelId, subscribe: true, force: true, renewDue: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"YouTube WebSub 強制重新訂閱失敗: {channelId}");
                return SharedService.Youtube.YoutubeWebSubRequestResult.Transient(null, null, ex.GetType().Name);
            }
        }

        public void InvalidateNoticeCache() => _noticeCache.Invalidate();

        public async Task<AdminSettingsMutationResult> AddCrawlerAsync(
            SocketGuild guild,
            ulong actorUserId,
            string source,
            CancellationToken cancellationToken,
            bool addForBotOwner = false,
            CrawlerAddSource addSource = CrawlerAddSource.Command)
        {
            string sourceId = "";
            try
            {
                sourceId = await GetChannelIdAsync(source);
                using var db = _dbService.GetDbContext();
                bool managed = await db.HoloVideos.AsNoTracking().AnyAsync(x => x.ChannelId == sourceId, cancellationToken) ||
                    await db.NijisanjiVideos.AsNoTracking().AnyAsync(x => x.ChannelId == sourceId, cancellationToken);
                if (managed && !await db.YoutubeChannelOwnedType.AsNoTracking()
                    .AnyAsync(x => x.ChannelId == sourceId, cancellationToken))
                    return AdminSettingsMutationResult.Rejected("crawler.source-ineligible");

                int limit = await GetYoutubeCrawlerLimitAsync(db, guild.Id, cancellationToken);
                // Bot owner 不論以自己或伺服器名義新增，都不受該 guild 爬蟲數量上限限制；官方伺服器亦同。
                bool limitApplies = actorUserId != Bot.ApplicatonOwner.Id && !Utility.OfficialGuildContains(guild.Id);
                var existing = await db.YoutubeChannelSpider.SingleOrDefaultAsync(
                    x => x.ChannelId == sourceId, cancellationToken);
                if (existing != null)
                {
                    if (existing.GuildId == guild.Id || addForBotOwner && existing.GuildId == 0)
                        return AdminSettingsMutationResult.Rejected("crawler.already-exists");
                    if (existing.GuildId == 0 || addForBotOwner)
                        return AdminSettingsMutationResult.Rejected("crawler.source-owned");
                    var guilds = await _clusterQuery.GetGuildNameMapAsync();
                    if (guilds.ContainsKey(existing.GuildId))
                        return AdminSettingsMutationResult.Rejected("crawler.source-owned");
                    if (limitApplies &&
                        await db.YoutubeChannelSpider.AsNoTracking().CountAsync(x => x.GuildId == guild.Id, cancellationToken) >= limit)
                        return LimitReached(limit);
                    existing.GuildId = guild.Id;
                    await db.SaveChangesAsync(cancellationToken);
                    return Added(sourceId, existing.ChannelTitle);
                }

                if (limitApplies &&
                    await db.YoutubeChannelSpider.AsNoTracking().CountAsync(x => x.GuildId == guild.Id, cancellationToken) >= limit)
                    return LimitReached(limit);
                string sourceName = await GetChannelTitle(sourceId);
                if (string.IsNullOrWhiteSpace(sourceName))
                    return AdminSettingsMutationResult.Rejected("crawler.source-not-found");
                db.YoutubeChannelSpider.Add(new DataBase.Table.YoutubeChannelSpider
                {
                    GuildId = addForBotOwner ? 0 : guild.Id,
                    ChannelId = sourceId,
                    ChannelTitle = sourceName
                });
                await db.SaveChangesAsync(cancellationToken);
                await CrawlerOwnerNotifier.NotifyAddedAsync(
                    CrawlerPlatform.Youtube, guild, actorUserId, sourceId, sourceName,
                    sourceId, addForBotOwner, addSource: addSource);
                Log.Info($"已新增 YouTube 頻道爬蟲 | Guild: {guild.Id} | Actor: {actorUserId} | Source: {sourceId}");
                return Added(sourceId, sourceName);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is FormatException or ArgumentException or UriFormatException)
            {
                return AdminSettingsMutationResult.Rejected("crawler.source-not-found");
            }
            catch (DbUpdateException)
            {
                using var db = _dbService.GetDbContext();
                var existing = await db.YoutubeChannelSpider.AsNoTracking().SingleOrDefaultAsync(
                    x => x.ChannelId == sourceId, cancellationToken);
                return existing?.GuildId == guild.Id
                    ? AdminSettingsMutationResult.Rejected("crawler.already-exists")
                    : AdminSettingsMutationResult.Rejected("crawler.source-owned");
            }
        }

        public async Task<AdminSettingsMutationResult> RemoveCrawlerAsync(
            ulong guildId,
            string sourceId,
            CancellationToken cancellationToken,
            bool botOwner = false)
        {
            using var db = _dbService.GetDbContext();
            var crawler = await db.YoutubeChannelSpider.SingleOrDefaultAsync(
                x => x.ChannelId == sourceId, cancellationToken);
            if (crawler == null)
                return AdminSettingsMutationResult.Rejected("crawler.not-configured");
            if (!CrawlerPolicy.CanRemove(crawler.GuildId, guildId, botOwner))
                return AdminSettingsMutationResult.Rejected("crawler.not-owned");
            db.YoutubeChannelSpider.Remove(crawler);
            await db.SaveChangesAsync(cancellationToken);
            // PostSubscribeRequestAsync 為 best-effort，失敗只記錄不丟例外。
            await PostSubscribeRequestAsync(crawler.ChannelId, false);
            Log.Info($"已移除 YouTube 頻道爬蟲 | Guild: {guildId} | Source: {sourceId}");
            return AdminSettingsMutationResult.Applied("crawler.removed", new JObject { ["sourceId"] = sourceId });
        }

        internal static async Task<int> GetYoutubeCrawlerLimitAsync(
            MainDbContext db,
            ulong guildId,
            CancellationToken cancellationToken)
            => CrawlerPolicy.ResolveLimit(await db.GuildConfig.AsNoTracking()
                .Where(x => x.GuildId == guildId && x.MaxYouTubeSpiderCount > 0)
                .Select(x => (uint?)x.MaxYouTubeSpiderCount)
                .SingleOrDefaultAsync(cancellationToken), 3);

        private static AdminSettingsMutationResult Added(string sourceId, string sourceName)
            => AdminSettingsMutationResult.Applied("crawler.added", new JObject
            {
                ["sourceId"] = sourceId,
                ["sourceName"] = sourceName
            });

        private static AdminSettingsMutationResult LimitReached(int limit)
            => AdminSettingsMutationResult.Rejected("crawler.limit-reached", new JObject { ["limit"] = limit });

        public async Task<AdminSettingsMutationResult> UpsertNotificationAsync(
            SocketGuild guild,
            string source,
            ulong streamChannelId,
            ulong videoChannelId,
            bool createEvent,
            AdminSettingsYoutubeMessages messages,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(source))
                return AdminSettingsMutationResult.Rejected("settings.invalid-source");

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string sourceId = await GetChannelIdAsync(source);
                if (sourceId == "all")
                    return AdminSettingsMutationResult.Rejected("settings.invalid-source");

                string sourceName = sourceId switch
                {
                    "holo" => "Hololive",
                    "2434" => "Nijisanji",
                    "other" => "Other",
                    _ => await GetChannelTitle(sourceId)
                };
                if (string.IsNullOrEmpty(sourceName))
                    return AdminSettingsMutationResult.Rejected("settings.source-not-found");

                var rejected = AdminSettingsChannelValidator.Validate(_client, guild, streamChannelId, createEvent)
                    ?? AdminSettingsChannelValidator.Validate(_client, guild, videoChannelId);
                if (rejected != null)
                    return rejected;

                await using var guildLock = await _operationCoordinator.LockGuildAsync(guild.Id, cancellationToken);
                using var db = _dbService.GetDbContext();
                var notice = await db.NoticeYoutubeStreamChannel.FirstOrDefaultAsync(
                    x => x.GuildId == guild.Id && x.YouTubeChannelId == sourceId,
                    cancellationToken);
                if (notice == null)
                {
                    notice = new NoticeYoutubeStreamChannel { GuildId = guild.Id, YouTubeChannelId = sourceId };
                    db.NoticeYoutubeStreamChannel.Add(notice);
                }

                notice.DiscordNoticeStreamChannelId = streamChannelId;
                notice.DiscordNoticeVideoChannelId = videoChannelId;
                notice.IsCreateEventForNewStream = createEvent;
                notice.NewStreamMessage = messages.NewStream;
                notice.NewVideoMessage = messages.NewVideo;
                notice.StratMessage = messages.Start;
                notice.EndMessage = messages.End;
                notice.ChangeTimeMessage = messages.ChangeTime;
                notice.DeleteMessage = messages.Delete;
                await db.SaveChangesAsync(cancellationToken);
                _noticeCache.Invalidate();

                return AdminSettingsMutationResult.Applied(arguments: new JObject
                {
                    ["sourceId"] = sourceId,
                    ["sourceName"] = sourceName
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or UriFormatException)
            {
                return AdminSettingsMutationResult.Rejected("settings.invalid-source");
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), "網頁管理設定 YouTube 通知更新失敗");
                return AdminSettingsMutationResult.Rejected("settings.operation-failed");
            }
        }

        public async Task<AdminSettingsMutationResult> RemoveNotificationAsync(
            ulong guildId,
            string source,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(source))
                return AdminSettingsMutationResult.Rejected("settings.invalid-source");

            try
            {
                string sourceId = await GetChannelIdAsync(source);
                if (sourceId == "all")
                    return AdminSettingsMutationResult.Rejected("settings.invalid-source");

                await using var guildLock = await _operationCoordinator.LockGuildAsync(guildId, cancellationToken);
                using var db = _dbService.GetDbContext();
                await db.NoticeYoutubeStreamChannel
                    .Where(x => x.GuildId == guildId && x.YouTubeChannelId == sourceId)
                    .ExecuteDeleteAsync(cancellationToken);
                _noticeCache.Invalidate();
                return AdminSettingsMutationResult.Applied("settings.removed", new JObject { ["sourceId"] = sourceId });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or UriFormatException)
            {
                return AdminSettingsMutationResult.Rejected("settings.invalid-source");
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), "網頁管理設定 YouTube 通知移除失敗");
                return AdminSettingsMutationResult.Rejected("settings.operation-failed");
            }
        }

        public async Task<AdminSettingsMutationResult> RemoveAllNotificationsAsync(
            ulong guildId,
            CancellationToken cancellationToken)
        {
            await using var guildLock = await _operationCoordinator.LockGuildAsync(guildId, cancellationToken);
            using var db = _dbService.GetDbContext();
            await db.NoticeYoutubeStreamChannel.Where(x => x.GuildId == guildId).ExecuteDeleteAsync(cancellationToken);
            _noticeCache.Invalidate();
            return AdminSettingsMutationResult.Applied("settings.removed");
        }
        #endregion

        public async Task<Embed> GetNowStreamingChannel(NowStreamingHost host, string locale)
        {
            try
            {
                List<string> idList = new List<string>();
                switch (host)
                {
                    case NowStreamingHost.Holo:
                        {
                            HtmlWeb htmlWeb = new HtmlWeb();
                            HtmlDocument htmlDocument = htmlWeb.Load("https://schedule.hololive.tv/lives/all");
                            idList.AddRange(htmlDocument.DocumentNode.Descendants()
                                .Where((x) => x.Name == "a" &&
                                    x.Attributes["href"].Value.StartsWith("https://www.youtube.com/watch") &&
                                    x.Attributes["style"].Value.Contains("border: 3px"))
                                .Select((x) => x.Attributes["href"].Value.Split("?v=")[1]));
                        }
                        break;
                }

                var video = YouTubeService.Videos.List("snippet");
                video.Id = string.Join(",", idList);
                var videoResult = await video.ExecuteAsync().ConfigureAwait(false);

                EmbedBuilder embedBuilder = new EmbedBuilder().WithOkColor()
                    .WithTitle(_localizer.Get("Youtube.NowStreaming.Title", locale))
                    .WithThumbnailUrl("https://schedule.hololive.tv/dist/images/logo.png")
                    .WithCurrentTimestamp()
                    .WithDescription(string.Join("\n", videoResult.Items.Select((x) => $"{x.Snippet.ChannelTitle} - {Format.Url(x.Snippet.Title, $"https://www.youtube.com/watch?v={x.Id}")}")));

                return embedBuilder.Build();
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"GetNowStreamingChannel: {host}");
                return null;
            }
        }

        #region 通知匯流排消費端（重建 embed → 發送）
        /// <summary>通知匯流排消費端入口：將 scraper 發來的 DTO 還原為 embed 後送出。</summary>
        internal async Task DispatchFromBusAsync(YoutubeNotification dto, NotificationDeliveryProgress progress)
        {
            var streamVideo = new TableVideo
            {
                VideoId = dto.VideoId,
                ChannelId = dto.ChannelId,
                ChannelTitle = dto.ChannelTitle,
                VideoTitle = dto.VideoTitle,
                ScheduledStartTime = dto.ScheduledStartTime,
                ChannelType = dto.ChannelType,
            };

            NoticeType? noticeType = MapNoticeType(dto.NoticeType);
            if (!noticeType.HasValue)
            {
                Log.Warn($"忽略未知 YouTube 通知類型: {(int)dto.NoticeType} / {dto.VideoId}");
                return;
            }

            await SendStreamMessageAsync(streamVideo, dto, noticeType.Value, progress).ConfigureAwait(false);
        }

        /// <summary>存檔轉移私訊：所有 DM 都走 shard 0，所以只由 shard 0 發送一次，其他 shard 直接略過。</summary>
        internal async Task DispatchArchiveOwnerNoticeFromBusAsync(YoutubeNotification dto)
        {
            if (Bot.ShardId != 0)
                return;

            if (!Bot.IsConnect || Bot.ApplicatonOwner == null)
                throw new InvalidOperationException("Discord 尚未就緒，保留存檔轉移私訊等待重試。");

            var video = new TableVideo
            {
                VideoId = dto.VideoId,
                ChannelId = dto.ChannelId,
                ChannelTitle = dto.ChannelTitle,
                VideoTitle = dto.VideoTitle,
                ScheduledStartTime = dto.ScheduledStartTime,
                ChannelType = dto.ChannelType,
            };

            // 擁有者訊息屬於營運訊息，固定用繁體中文
            const string locale = SupportedLocale.TraditionalChinese;
            string text;
            Embed embed;
            if (dto.IsMemberOnly)
            {
                text = "已關台並變更為會限影片";
                embed = EmbedBuilderFactory.CreateStreamEndedAsMemberOnly(video,
                    dto.ActualStartTime ?? dto.ScheduledStartTime,
                    dto.ActualEndTime ?? DateTime.UtcNow, _localizer, locale).Build();
            }
            else
            {
                text = "已關台並變更為私人存檔";
                embed = EmbedBuilderFactory.CreateStreamUnarchived(video, _localizer, locale).Build();
            }

            Log.New($"發送存檔轉移私訊: {dto.ChannelTitle} - {dto.VideoTitle} ({dto.VideoId})");

            try
            {
                await Bot.ApplicatonOwner.SendMessageAsync(text, embed: embed).ConfigureAwait(false);
            }
            catch (Discord.Net.HttpException ex) when (ex.DiscordCode == DiscordErrorCode.CannotSendMessageToUser)
            {
                // 擁有者關閉私訊時重試也送不到，記錄後放行，避免事件一直卡在佇列
                Log.Warn($"存檔轉移私訊無法送達 Bot 擁有者: {dto.VideoId}");
            }
        }

        /// <summary>
        /// yt-dlp 沒有可用格式：只在 shard 0 私訊 Bot 擁有者。
        /// Discord 還沒 ready 時丟例外讓匯流排重試；擁有者關閉私訊則記 log 後放行。
        /// </summary>
        internal async Task DispatchYtDlpErrorFromBusAsync(YoutubeYtDlpErrorNotification dto)
        {
            if (Bot.ShardId != 0)
                return;

            if (!Bot.IsConnect || Bot.ApplicatonOwner == null)
                throw new InvalidOperationException("Discord 尚未就緒，保留 yt-dlp 格式錯誤私訊等待重試。");

            string channelTitle = Format.Sanitize(dto.ChannelTitle ?? "未知頻道");
            string videoTitle = Format.Sanitize(dto.VideoTitle ?? dto.VideoId);
            string errorMessage = string.IsNullOrEmpty(dto.ErrorMessage)
                ? "未提供"
                : dto.ErrorMessage.Length > 1000 ? dto.ErrorMessage[..1000] : dto.ErrorMessage;

            Log.New($"發送 yt-dlp 格式錯誤私訊: {dto.VideoId}");

            try
            {
                await Bot.ApplicatonOwner.SendMessageAsync(embed: new EmbedBuilder()
                    .WithErrorColor()
                    .WithTitle("yt-dlp 找不到可錄影的格式")
                    .AddField("頻道", channelTitle, false)
                    .AddField("影片", Format.Url(videoTitle, $"https://www.youtube.com/watch?v={dto.VideoId}"), false)
                    .AddField("錯誤", errorMessage, false)
                    .AddField("處理", "請確認 dotnet_with_yt-dlp image 是否需要更新。24 小時內同類錯誤不再重複私訊。", false)
                    .Build()).ConfigureAwait(false);
            }
            catch (Discord.Net.HttpException ex) when (ex.DiscordCode == DiscordErrorCode.CannotSendMessageToUser)
            {
                Log.Warn($"yt-dlp 格式錯誤私訊無法送達 Bot 擁有者: {dto.VideoId}");
            }
        }

        /// <summary>
        /// WebSub 健康檢查結果：只在 shard 0 私訊 Bot 擁有者，營運訊息固定繁體中文、不走 localization。
        /// 複查連結與附件含 HMAC secret，這是 Hub 規定的，只能出現在這則私訊裡，不得寫入 log。
        /// Discord 還沒 ready 時丟例外讓匯流排重試；擁有者關閉私訊則記 Warn 後放行。
        /// </summary>
        internal async Task DispatchWebSubHealthFromBusAsync(YoutubeWebSubHealthNotification dto)
        {
            if (Bot.ShardId != 0)
                return;

            if (!Bot.IsConnect || Bot.ApplicatonOwner == null)
                throw new InvalidOperationException("Discord 尚未就緒，保留 WebSub 健康檢查私訊等待重試。");

            var entries = dto.Entries ?? new List<YoutubeWebSubHealthEntry>();
            bool isAllHealthy = entries.Count == 0 && dto.ParseFailedCount == 0 && dto.FetchFailedCount == 0 && dto.IsCompleted;

            string description = TruncateToLength(
                $"檢查時間：{FormatHealthCheckTime(dto.CheckedAtUtc)} UTC\n"
                + (string.IsNullOrWhiteSpace(dto.Source) ? "" : $"來源：{dto.Source}\n")
                + $"檢查數：{dto.TotalChecked}\n異常頻道：{entries.Count}\n解析失敗：{dto.ParseFailedCount}"
                + (dto.FetchFailedCount > 0 ? $"\n抓取失敗：{dto.FetchFailedCount}" : "")
                + (dto.IsCompleted ? "" : $"\n本輪提前停止：{(string.IsNullOrWhiteSpace(dto.StopReason) ? "未完整跑完" : dto.StopReason)}"),
                4096);
            string title = isAllHealthy
                ? "YouTube WebSub 健康檢查：全部正常"
                : TruncateToLength($"YouTube WebSub 健康檢查：{entries.Count} 個頻道異常", 256);

            var embedBuilder = new EmbedBuilder();
            if (isAllHealthy)
                embedBuilder.WithOkColor();
            else
                embedBuilder.WithErrorColor();
            embedBuilder.WithTitle(title).WithDescription(description);

            // Discord 整個 embed 上限 6000；逐欄位扣額度並截短，確保異常再多也不會被 Discord 整則拒絕。
            // 任何欄位被截短、被丟掉或因空間不夠拿掉複查連結時，改附完整 .md 檔，私訊裡不留殘缺網址。
            bool needsAttachment = entries.Count > 10;
            int budget = 6000 - title.Length - description.Length;
            foreach (var entry in entries.Take(10))
            {
                string channelTitle = Format.Sanitize(string.IsNullOrWhiteSpace(entry.ChannelTitle) ? entry.ChannelId : entry.ChannelTitle);
                string rawFieldName = $"{channelTitle} ({entry.ChannelId})";
                if (rawFieldName.Length > 256)
                    needsAttachment = true;
                string fieldName = TruncateToLength(rawFieldName, 256);

                string contentDelivered = entry.ContentDeliveredUtc is { } delivered
                    ? $"{FormatHealthCheckTime(delivered)} UTC"
                    : "無";

                // Hub 回傳的 State 與錯誤原因含在 Reason／LastDeliveryError 裡，顯示前一律 Sanitize，避免跳脫格式或注入提及。
                string head =
                    $"{Format.Sanitize(entry.Reason ?? "")}\n"
                    + $"最後送件錯誤：{(string.IsNullOrEmpty(entry.LastDeliveryError) ? "無" : Format.Sanitize(entry.LastDeliveryError))}\n"
                    + $"最後成功送達：{contentDelivered}";
                string urlLine = string.IsNullOrEmpty(entry.CheckUrl)
                    ? "複查連結：無（Redis 無 HMAC secret）"
                    : $"[複查]({entry.CheckUrl})";

                int allowedValueLength = Math.Min(1024, budget - fieldName.Length);
                if (allowedValueLength <= 0)
                {
                    needsAttachment = true;
                    break;
                }

                string fieldValue;
                if (head.Length + 1 + urlLine.Length <= allowedValueLength)
                {
                    fieldValue = head + "\n" + urlLine;
                }
                else
                {
                    // 空間不夠時整行拿掉複查連結，不要把網址截到一半；完整內容在附件裡。
                    needsAttachment = true;
                    fieldValue = TruncateToLength(head, allowedValueLength);
                }

                embedBuilder.AddField(fieldName, fieldValue, false);
                budget -= fieldName.Length + fieldValue.Length;
            }

            var embed = embedBuilder.Build();

            Log.New($"發送 WebSub 健康檢查私訊：異常 {entries.Count} 個（解析失敗 {dto.ParseFailedCount}）");

            try
            {
                if (needsAttachment)
                {
                    string markdown = BuildWebSubHealthMarkdown(dto, entries);
                    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(markdown));
                    string fileName = $"websub-health-{dto.CheckedAtUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.md";
                    await Bot.ApplicatonOwner.SendFileAsync(stream, fileName, embed: embed).ConfigureAwait(false);
                }
                else
                {
                    await Bot.ApplicatonOwner.SendMessageAsync(embed: embed).ConfigureAwait(false);
                }
            }
            catch (Discord.Net.HttpException ex) when (ex.DiscordCode == DiscordErrorCode.CannotSendMessageToUser)
            {
                Log.Warn($"WebSub 健康檢查私訊無法送達 Bot 擁有者（異常 {entries.Count} 個）");
            }
        }

        /// <summary>embed 欄位放不下或被截短時的完整清單附件；內容只准出現在 owner 私訊。</summary>
        private static string BuildWebSubHealthMarkdown(YoutubeWebSubHealthNotification dto, List<YoutubeWebSubHealthEntry> entries)
        {
            var builder = new StringBuilder();
            builder.AppendLine($"# YouTube WebSub 健康檢查 {FormatHealthCheckTime(dto.CheckedAtUtc)} UTC");
            builder.AppendLine($"檢查數：{dto.TotalChecked}，異常：{entries.Count}，解析失敗：{dto.ParseFailedCount}，抓取失敗：{dto.FetchFailedCount}，完整：{dto.IsCompleted}"
                + (string.IsNullOrWhiteSpace(dto.Source) ? "" : $"，來源：{dto.Source}")
                + (string.IsNullOrWhiteSpace(dto.StopReason) ? "" : $"，停止原因：{dto.StopReason}"));
            builder.AppendLine();

            foreach (var entry in entries)
            {
                string channelTitle = Format.Sanitize(string.IsNullOrWhiteSpace(entry.ChannelTitle) ? entry.ChannelId : entry.ChannelTitle);
                string contentDelivered = entry.ContentDeliveredUtc is { } delivered
                    ? $"{FormatHealthCheckTime(delivered)} UTC"
                    : "無";
                builder.AppendLine(
                    $"- {entry.ChannelId} | {channelTitle} | {entry.Code} | {Format.Sanitize(entry.Reason ?? "")}"
                    + $" | 最後送件錯誤：{(string.IsNullOrEmpty(entry.LastDeliveryError) ? "無" : Format.Sanitize(entry.LastDeliveryError))}"
                    + $" | 最後成功送達：{contentDelivered}"
                    + $" | [YouTube](https://www.youtube.com/channel/{entry.ChannelId})"
                    + (string.IsNullOrEmpty(entry.CheckUrl) ? " | 無複查連結" : $" | [複查]({entry.CheckUrl})"));
            }

            return builder.ToString();
        }

        private static string FormatHealthCheckTime(DateTime value)
            => value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        private static string TruncateToLength(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
                return value ?? "";
            return maxLength <= 0 ? "" : value[..maxLength];
        }

        private YoutubeNotificationVariant BuildVariantForBus(YoutubeNotification dto, TableVideo video, string locale)
        {
            Embed embed;
            switch (dto.NoticeType)
            {
                case YoutubeNoticeType.NewStream:
                    embed = EmbedBuilderFactory.CreateNewStream(video, dto.ScheduledStartTime, _localizer, locale).Build();
                    break;
                case YoutubeNoticeType.NewVideo:
                    embed = EmbedBuilderFactory.CreateNewVideo(video, _localizer, locale).Build();
                    break;
                case YoutubeNoticeType.Start:
                    embed = EmbedBuilderFactory.CreateStreamStarted(video, _localizer, locale).Build();
                    break;
                case YoutubeNoticeType.End:
                    embed = (dto.IsMemberOnly
                        ? EmbedBuilderFactory.CreateStreamEndedAsMemberOnly(video,
                            dto.ActualStartTime ?? dto.ScheduledStartTime,
                            dto.ActualEndTime ?? DateTime.UtcNow, _localizer, locale)
                        : EmbedBuilderFactory.CreateStreamEnded(video,
                            dto.ActualStartTime ?? dto.ScheduledStartTime,
                            dto.ActualEndTime ?? DateTime.UtcNow, _localizer, locale)).Build();
                    break;
                case YoutubeNoticeType.ChangeTime:
                    embed = EmbedBuilderFactory.CreateStreamTimeChangedReminder(video,
                        dto.PreviousScheduledStartTime ?? dto.ScheduledStartTime, _localizer, locale).Build();
                    break;
                case YoutubeNoticeType.Delete:
                    embed = (dto.IsUnarchived
                        ? EmbedBuilderFactory.CreateStreamUnarchived(video, _localizer, locale)
                        : EmbedBuilderFactory.CreateStreamDeleted(video, _localizer, locale)).Build();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(dto.NoticeType));
            }

            MessageComponent component = dto.NoticeType == YoutubeNoticeType.Start
                ? BuildMessageComponent(locale)
                : null;
            string togglePath = _commandDisplayResolver.GetCommandPath(locale, "youtube", "toggle-create-event");
            Embed manageEventsWarning = new EmbedBuilder()
                .WithErrorColor()
                .WithDescription(_localizer.Format("Youtube.Events.ManageEventsMissing", locale, togglePath))
                .Build();
            return new YoutubeNotificationVariant(embed, component, manageEventsWarning);
        }

        private MessageComponent BuildMessageComponent(string locale)
        {
            if (_botConfig.DisableNotificationsAds)
                return null;

            return _emojiService.BuildNotificationAdsComponent(_localizer, locale);
        }

        private static NoticeType? MapNoticeType(YoutubeNoticeType busNoticeType)
            => busNoticeType switch
            {
                YoutubeNoticeType.NewStream => NoticeType.NewStream,
                YoutubeNoticeType.NewVideo => NoticeType.NewVideo,
                YoutubeNoticeType.Start => NoticeType.Start,
                YoutubeNoticeType.End => NoticeType.End,
                YoutubeNoticeType.ChangeTime => NoticeType.ChangeTime,
                YoutubeNoticeType.Delete => NoticeType.Delete,
                _ => null,
            };

        private async Task SendStreamMessageAsync(TableVideo streamVideo, YoutubeNotification dto, NoticeType noticeType,
            NotificationDeliveryProgress progress)
        {
            if (!Bot.IsConnect)
                throw new InvalidOperationException("Discord 尚未就緒，保留通知等待重試。");

            NotificationMetricEvent metricEvent = NotifierMetrics.ToMetricEvent(dto.NoticeType);

            string type;
            switch (streamVideo.ChannelType)
            {
                case TableVideo.YTChannelType.Holo:
                    type = "holo";
                    break;
                case TableVideo.YTChannelType.Nijisanji:
                    type = "2434";
                    break;
                default:
                    type = "other";
                    break;
            }

            // 通知設定改讀記憶體快取（§12.3），降廣播 fan-out 下的 MySQL 壓力；快取為唯讀快照
            var allNotice = _noticeCache.Get();
            List<NoticeYoutubeStreamChannel> noticeYoutubeStreamChannels = new List<NoticeYoutubeStreamChannel>();
            // 已指定此頻道的通知設定不需依頻道類型篩選。
            noticeYoutubeStreamChannels.AddRange(allNotice.Where((x) => x.YouTubeChannelId == streamVideo.ChannelId));

            // 明確未認可的爬蟲優先於 DTO 的類型：舊訊息帶著 Holo／彩虹社也一樣，所以每個通知都查一次，不能跳過。
            // 警告頻道（含爬蟲設定被刪除）只通知明確訂閱該頻道的人，見 YoutubeNoticePolicy。
            bool? crawlerTrusted;
            using (var db = _dbService.GetDbContext())
            {
                crawlerTrusted = db.YoutubeChannelSpider.AsNoTracking()
                    .Where(x => x.ChannelId == streamVideo.ChannelId)
                    .Select(x => (bool?)x.IsTrustedChannel).FirstOrDefault();
            }

            if (YoutubeNoticePolicy.AddsTypeNotice(streamVideo.ChannelType, crawlerTrusted))
            {
                noticeYoutubeStreamChannels.AddRange(allNotice.Where((x) => x.YouTubeChannelId == type));
            }

            Log.New($"發送 YouTube 通知 ({noticeYoutubeStreamChannels.Count(x => Bot.IsServerOnThisShard(x.GuildId))} / {noticeType}): {streamVideo.ChannelTitle} - {streamVideo.VideoTitle}");

#if DEBUG || DEBUG_DONTREGISTERCOMMAND
            return;
#endif

            var variants = new NotificationVariantCache<YoutubeNotificationVariant>(
                locale => BuildVariantForBus(dto, streamVideo, locale));
            var coverBytes = new Lazy<Task<byte[]>>(
                () => DownloadYoutubeCoverAsync(streamVideo.VideoId),
                LazyThreadSafetyMode.ExecutionAndPublication);
            var guildsById = noticeYoutubeStreamChannels
                .Select(item => item.GuildId)
                .Distinct()
                .Select(guildId => _client.GetGuild(guildId))
                .Where(guild => guild != null)
                .ToDictionary(guild => guild.Id);
            Dictionary<ulong, string> localesByGuildId = await _guildLocaleService.GetManyAsync(guildsById.Values);
            var delivery = new NotificationDelivery(_metrics, metricEvent, progress);
            string source = $"YouTube 通知 ({streamVideo.VideoId})";

            // 同一事件跨不同頻道最多 10 組並行、同一頻道循序；匯流排 consumer 仍循序 ack（見 ParallelChannelDelivery）。
            await ParallelChannelDelivery.RunAsync(
                noticeYoutubeStreamChannels,
                item => noticeType == NoticeType.NewVideo ? item.DiscordNoticeVideoChannelId : item.DiscordNoticeStreamChannelId,
                async item =>
                {
                    // 只有新影片會發到影片通知頻道，首播類的影片歸類在直播類型
                    // 原則上 DiscordNoticeVideoChannelId 預設會跟 DiscordNoticeStreamChannelId 一樣，不該為空
                    ulong noticeChannelId = noticeType == NoticeType.NewVideo ? item.DiscordNoticeVideoChannelId : item.DiscordNoticeStreamChannelId;
                    string target = $"{item.Id}:{noticeChannelId}";
                    await delivery.RunAsync(target, source,
                        httpEx =>
                        {
                            // 真正送不出去的是這次實際使用的目的地頻道（新影片用影片頻道，其餘用直播頻道）。
                            Log.Warn($"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} / {noticeChannelId} 永久失敗（權限或目標不存在）：{httpEx.DiscordCode}");

                            // 伺服器已不存在時清除整個伺服器的設定（與下方 MissingGuild 相同的跨 shard 防護）；
                            // 其餘永久失敗清除所有指向這個送不到的目的地頻道的設定。
                            // 並行發送不可共用 DbContext，每個目標清理時各自建立短生命週期 context。
                            using var db = _dbService.GetDbContext();
                            if (NotificationTargetFailure.IsUnknownGuild(httpEx))
                            {
                                if (Bot.ShouldDeleteMissingGuild(item.GuildId))
                                {
                                    // 並行清理交疊目標時以單一 DELETE 執行，避免 RemoveRange 追蹤實體後 SaveChanges 的並發衝突。
                                    db.NoticeYoutubeStreamChannel.Where((x) => x.GuildId == item.GuildId).ExecuteDelete();
                                    _noticeCache.Invalidate();
                                }
                            }
                            else
                            {
                                db.NoticeYoutubeStreamChannel.Where(
                                    (x) => x.DiscordNoticeVideoChannelId == noticeChannelId || x.DiscordNoticeStreamChannelId == noticeChannelId).ExecuteDelete();
                                _noticeCache.Invalidate();
                            }
                        },
                        // 印出這次實際發送的目的地頻道（新影片用影片頻道，其餘用直播頻道）
                        (failure, httpEx) => failure switch
                        {
                            NotificationFailureLog.Discord5xx => $"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} / {noticeChannelId} Discord 5xx 錯誤：{httpEx.HttpCode}",
                            NotificationFailureLog.DiscordUnknownError => $"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} / {noticeChannelId} Discord 未知錯誤",
                            NotificationFailureLog.Timeout => $"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} / {noticeChannelId} Discord 逾時",
                            _ => $"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} / {noticeChannelId} 未知錯誤",
                        },
                        async attempt =>
                        {
                            if (!guildsById.TryGetValue(item.GuildId, out SocketGuild guild))
                            {
                                // 多 Shard 環境：非本 Shard 持有的伺服器，或尚未 Ready，皆靜默略過，避免互刪設定
                                if (!Bot.ShouldDeleteMissingGuild(item.GuildId))
                                    return;

                                Log.Warn($"YouTube 通知 ({streamVideo.VideoId}) | 找不到伺服器 {item.GuildId}");
                                attempt.Result = NotificationDeliveryResult.MissingGuild;
                                using var db = _dbService.GetDbContext();
                                db.NoticeYoutubeStreamChannel.Where((x) => x.GuildId == item.GuildId).ExecuteDelete();
                                _noticeCache.Invalidate();
                                return;
                            }

                            YoutubeNotificationVariant variant = variants.Get(localesByGuildId[guild.Id]);

                            var channel = guild.GetTextChannel(noticeChannelId);
                            if (channel == null)
                            {
                                attempt.Result = NotificationDeliveryResult.MissingChannel;
                                return;
                            }

                            // 如果是新直播的話就建立活動，或更改活動開始時間
                            try
                            {
                                if (item.IsCreateEventForNewStream)
                                {
                                    await progress.RunAsync($"event:{target}", async () =>
                                    {
                                        if (!guild.GetUser(_client.CurrentUser.Id).GuildPermissions.ManageEvents)
                                        {
                                            Log.Warn($"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} 無權限可建立活動，關閉此功能");
                                            // item 來自唯讀快取，不可 Attach/Update；以 ExecuteUpdate 依 PK 直接更新，避免跨 context 追蹤衝突
                                            using (var db = _dbService.GetDbContext())
                                            {
                                                db.NoticeYoutubeStreamChannel.Where((x) => x.Id == item.Id)
                                                    .ExecuteUpdate((s) => s.SetProperty((p) => p.IsCreateEventForNewStream, false));
                                            }
                                            _noticeCache.Invalidate();

                                            try
                                            {
                                                await DiscordRetryPolicy.Create((retryAttempt, timeSpan) =>
                                                        Log.Warn($"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} / {channel.Id} 無權限提示發送失敗，將於 {timeSpan.TotalSeconds} 秒後重試 (第 {retryAttempt} 次重試)"))
                                                    .ExecuteAsync(async () =>
                                                    {
                                                        await channel.SendMessageAsync(embed: variant.ManageEventsWarning);
                                                    });
                                            }
                                            catch (Exception) { }
                                        }
                                        else
                                        {
                                            if (noticeType == NoticeType.NewStream)
                                            {
                                                Log.Info($"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} 嘗試建立活動");
                                                DateTime startTime = streamVideo.ScheduledStartTime;

                                                // 若預定開台時間在現在之後，就從現在時間往後推一分鐘
                                                // The start time for an event cannot be in the past (Parameter 'startTime')
                                                if (startTime <= DateTime.Now)
                                                {
                                                    startTime = DateTime.Now.AddMinutes(1);
                                                }

                                                startTime = startTime.ToUniversalTime();

                                                await DiscordRetryPolicy.Create((retryAttempt, timeSpan) =>
                                                        Log.Warn($"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} 建立活動失敗，將於 {timeSpan.TotalSeconds} 秒後重試 (第 {retryAttempt} 次重試)"))
                                                    .ExecuteAsync(async () =>
                                                    {
                                                        byte[] bytes = await coverBytes.Value;
                                                        if (bytes == null)
                                                        {
                                                            await guild.CreateEventAsync(streamVideo.VideoTitle,
                                                                startTime, GuildScheduledEventType.External,
                                                                description: Format.Url(streamVideo.ChannelTitle, $"https://youtube.com/channel/{streamVideo.ChannelId}"),
                                                                endTime: startTime.AddHours(1),
                                                                location: $"https://youtube.com/watch?v={streamVideo.VideoId}");
                                                        }
                                                        else
                                                        {
                                                            using var coverStream = new MemoryStream(bytes, writable: false);
                                                            await guild.CreateEventAsync(streamVideo.VideoTitle,
                                                                startTime, GuildScheduledEventType.External,
                                                                description: Format.Url(streamVideo.ChannelTitle, $"https://youtube.com/channel/{streamVideo.ChannelId}"),
                                                                endTime: startTime.AddHours(1),
                                                                location: $"https://youtube.com/watch?v={streamVideo.VideoId}",
                                                                coverImage: new Image(coverStream));
                                                        }
                                                    });
                                            }
                                            else if (noticeType == NoticeType.ChangeTime)
                                            {
                                                Log.Info($"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} 嘗試更改活動開始時間");
                                                await DiscordRetryPolicy.Create((retryAttempt, timeSpan) =>
                                                        Log.Warn($"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} 更改活動時間失敗，將於 {timeSpan.TotalSeconds} 秒後重試 (第 {retryAttempt} 次重試)"))
                                                    .ExecuteAsync(async () =>
                                                    {
                                                        var @event = (await guild.GetEventsAsync()).FirstOrDefault((x) => x.Creator.Id == _client.CurrentUser.Id && x.Location.EndsWith(streamVideo.VideoId));

                                                        if (@event == null)
                                                        {
                                                            Log.Warn($"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} 更改活動時間失敗，找不到對應的活動");
                                                        }
                                                        else
                                                        {
                                                            await @event.ModifyAsync((act) =>
                                                            {
                                                                act.Name = streamVideo.VideoTitle;
                                                                act.StartTime = (DateTimeOffset)streamVideo.ScheduledStartTime.ToUniversalTime();
                                                                act.EndTime = (DateTimeOffset)streamVideo.ScheduledStartTime.ToUniversalTime().AddHours(1);
                                                            });
                                                        }
                                                    });
                                            }
                                        }
                                        return "1";
                                    });
                                }
                            }
                            catch (Exception ex) when (NotificationTargetFailure.IsPermanent(ex))
                            {
                                // 活動權限不足或目標已不存在：關閉此設定的建立活動並繼續發送通知，不讓事件無限重試。
                                Log.Error(ex.Demystify(), $"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} 建立活動被拒，關閉此設定的建立活動");
                                using (var db = _dbService.GetDbContext())
                                {
                                    db.NoticeYoutubeStreamChannel.Where((x) => x.Id == item.Id)
                                        .ExecuteUpdate((s) => s.SetProperty((p) => p.IsCreateEventForNewStream, false));
                                }
                                _noticeCache.Invalidate();
                            }
                            catch (Exception ex)
                            {
                                attempt.RetryRequired = true;
                                progress.Fail(ex);
                                Log.Error(ex.Demystify(), $"YouTube 通知 ({streamVideo.VideoId}) | {item.GuildId} 建立活動失敗");
                            }

                            string sendMessage = "";
                            switch (noticeType)
                            {
                                case NoticeType.NewStream:
                                    sendMessage = item.NewStreamMessage;
                                    break;
                                case NoticeType.NewVideo:
                                    sendMessage = item.NewVideoMessage;
                                    break;
                                case NoticeType.Start:
                                    sendMessage = item.StratMessage;
                                    break;
                                case NoticeType.End:
                                    sendMessage = item.EndMessage;
                                    break;
                                case NoticeType.ChangeTime:
                                    sendMessage = item.ChangeTimeMessage;
                                    break;
                                case NoticeType.Delete:
                                    sendMessage = item.DeleteMessage;
                                    break;
                            }

                            if (sendMessage == "-")
                            {
                                attempt.Result = NotificationDeliveryResult.Disabled;
                                return;
                            }

                            await delivery.SendMessageAsync(attempt, target, guild, channel, sendMessage,
                                variant.Embed, variant.Component, $"{source} | ");
                        });
                });
        }

        private static async Task<byte[]> DownloadYoutubeCoverAsync(string videoId)
        {
            string url = $"https://i.ytimg.com/vi/{videoId}/maxresdefault.jpg";
            Log.Info($"YouTube 通知 ({videoId}) | 嘗試下載封面: {url}");
            try
            {
                // HttpClient 失敗時拋的是 HttpRequestException / TaskCanceledException（逾時），不是 Discord 的例外，
                // 因此不能沿用 DiscordRetryPolicy。只重試連線錯誤、5xx 與逾時；404 等用戶端錯誤代表沒有封面，直接放棄。
                // 每次嘗試限時 10 秒：封面下載在逐伺服器發送迴圈內，卡住會拖住整個 shard 的通知；關機時不再重試。
                return await Polly.Policy
                    .Handle<HttpRequestException>((httpEx) => httpEx.StatusCode == null || (int)httpEx.StatusCode >= 500)
                    .Or<TaskCanceledException>((_) => !GracefulShutdown.Token.IsCancellationRequested)
                    .Or<TimeoutException>()
                    .WaitAndRetryAsync(3, (retryAttempt) =>
                    {
                        var timeSpan = TimeSpan.FromSeconds(Math.Pow(2, retryAttempt));
                        Log.Warn($"YouTube 通知 ({videoId}) | 封面下載失敗，將於 {timeSpan.TotalSeconds} 秒後重試 (第 {retryAttempt} 次重試)");
                        return timeSpan;
                    })
                    .ExecuteAsync(async () =>
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(GracefulShutdown.Token);
                        cts.CancelAfter(TimeSpan.FromSeconds(10));
                        return await SharedHttpClient.GetByteArrayAsync(url, cts.Token);
                    });
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"YouTube 通知 ({videoId}) | 封面下載失敗，可能是找不到圖檔");
                return null;
            }
        }
        #endregion

        #region 伺服器橫幅變更（消費端套用，需 GetGuild）
        /// <summary>通知匯流排消費端入口：伺服器橫幅變更事件。</summary>
        public async Task DispatchBannerFromBusAsync(BannerChangeNotification dto)
        {
            string channelId = dto.ChannelId;
            string videoId = dto.VideoId;
#if DEBUG || DEBUG_DONTREGISTERCOMMAND
            return;
#endif
            List<DataBase.Table.BannerChange> list;

            using (var db = _dbService.GetDbContext())
            {
                list = db.BannerChange.AsNoTracking()
                    .Where(x => x.ChannelId == channelId)
                    .ToList();
            }

            if (list.Count == 0) return;

            var bannerBytes = new Lazy<Task<BannerDownloadResult>>(async () =>
            {
                try
                {
                    byte[] bytes = await _httpClientFactory.CreateClient("")
                        .GetByteArrayAsync($"https://i.ytimg.com/vi/{videoId}/maxresdefault.jpg");
                    return new BannerDownloadResult(true, bytes.Length < 2048 ? null : bytes);
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), $"DownloadGuildBanner: {channelId} / {videoId}");
                    return new BannerDownloadResult(false, null);
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication);

            foreach (var item in list)
            {
                try
                {
                    var guild = _client.GetGuild(item.GuildId);
                    if (guild == null)
                    {
                        // 多 Shard 環境：非本 Shard 持有的伺服器，或尚未 Ready，皆靜默略過，避免互刪設定
                        if (!Bot.ShouldDeleteMissingGuild(item.GuildId))
                            continue;

                        Log.Warn($"Guild not found: {item.GuildId} / {channelId} / {videoId}");
                        using (var db = _dbService.GetDbContext())
                        {
                            db.BannerChange.Remove(item);
                            await db.SaveChangesAsync();
                        }
                        continue;
                    }

                    if (guild.PremiumTier < PremiumTier.Tier2) continue;

                    if (videoId != item.LastChangeStreamId)
                    {
                        BannerDownloadResult download = await bannerBytes.Value;
                        if (!download.IsSuccess)
                            continue;

                        try
                        {
                            if (download.Bytes != null)
                            {
                                using var memStream = new MemoryStream(download.Bytes, writable: false);
                                await guild.ModifyAsync(func => func.Banner = new Image(memStream));
                            }

                            item.LastChangeStreamId = videoId;

                            using (var db = _dbService.GetDbContext())
                            {
                                db.BannerChange.Update(item);
                                await db.SaveChangesAsync();
                            }

                            Log.Info("ChangeGuildBanner" + (download.Bytes == null ? "(Without Change)" : "") + $": {item.GuildId} / {videoId}");
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex.Demystify(), $"ChangeGuildBanner - {item.GuildId}: {channelId} / {videoId}");
                            continue;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), $"ChangeGuildBanner - {item.GuildId}");
                    continue;
                }
            }
        }
        #endregion

        private sealed record YoutubeNotificationVariant(
            Embed Embed,
            MessageComponent Component,
            Embed ManageEventsWarning);

        private sealed record BannerDownloadResult(bool IsSuccess, byte[] Bytes);
    }
}
