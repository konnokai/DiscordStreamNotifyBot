using Discord.Commands;
using DiscordStreamNotifyBot.Command.Attribute;
using DiscordStreamNotifyBot.DataBase;
using DiscordStreamNotifyBot.DataBase.Table;
using DiscordStreamNotifyBot.Interaction;
using System.Text.RegularExpressions;

namespace DiscordStreamNotifyBot.Command.Youtube
{
    public partial class YoutubeStream : TopLevelModule, ICommandService
    {
        private readonly DiscordSocketClient _client;
        private readonly SharedService.Youtube.YoutubeStreamService _service;
        private readonly MainDbService _dbService;
        private readonly SharedService.Cluster.ClusterQueryService _clusterQuery;
        private readonly BotConfig _botConfig;

        public YoutubeStream(DiscordSocketClient client, SharedService.Youtube.YoutubeStreamService service, MainDbService dbService, SharedService.Cluster.ClusterQueryService clusterQuery, BotConfig botConfig)
        {
            _client = client;
            _service = service;
            _dbService = dbService;
            _clusterQuery = clusterQuery;
            _botConfig = botConfig;
        }

        [RequireContext(ContextType.DM)]
        [Command("RightNowRecordStream")]
        [Summary("馬上錄影")]
        [Alias("RNRS")]
        [RequireOwner]
        public async Task RightNowRecordStream(string videoId)
        {
            await Context.Channel.TriggerTypingAsync();

            if (_botConfig.DisableRecording)
            {
                await Context.Channel.SendErrorAsync("錄影功能已由 bot_config.json 的 DisableRecording 停用").ConfigureAwait(false);
                return;
            }

            videoId = await ParseVideoIdOrReplyAsync(videoId);
            if (videoId == null)
                return;

            var nowRecordStreamList = Utility.GetNowRecordStreamList();

            if (nowRecordStreamList.Contains(videoId) &&
                !await PromptUserConfirmAsync(new EmbedBuilder().WithErrorColor().WithDescription("正在錄影，確定要繼續嗎？")))
                return;

            Google.Apis.YouTube.v3.Data.Video video;
            try
            {
                video = await _service.GetVideoAsync(videoId);
            }
            catch (Exception ex)
            {
                await Context.Channel.SendErrorAsync(ex.ToString());
                return;
            }

            if (video == null)
            {
                await Context.Channel.SendConfirmAsync($"{videoId} 不存在").ConfigureAwait(false);
                return;
            }

            var description = $"{Format.Url(video.Snippet.Title, $"https://www.youtube.com/watch?v={videoId}")}\n" +
                    $"{Format.Url(video.Snippet.ChannelTitle, $"https://www.youtube.com/channel/{video.Snippet.ChannelId}")}";

            // 偵測資料的建立與排程移除由 Scraper 負責；此處發送 addVideo 控制訊息讓偵測器補資料
            if (!SharedExtensions.HasStreamVideoByVideoId(videoId))
                await Bot.RedisSub.PublishAsync(new RedisChannel("youtube.control.addVideo", RedisChannel.PatternMode.Literal), videoId);

            try
            {
                if (Bot.Redis != null)
                {
                    if (await Bot.RedisSub.PublishAsync(new RedisChannel("youtube.record", RedisChannel.PatternMode.Literal), videoId) != 0)
                    {
                        Log.Info($"已發送錄影請求：{videoId}");
                        await Context.Channel.SendConfirmAsync("已開始錄影", description).ConfigureAwait(false);
                    }
                    else
                    {
                        Log.Warn($"Redis 訂閱頻道不存在，請啟動錄影工具：{videoId}");
                        await Context.Channel.SendErrorAsync("Redis 訂閱頻道不存在，請啟動錄影工具", description).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error($"RightNowRecordStream-Record: {videoId}\n{ex}");
                await Context.Channel.SendErrorAsync(ex.ToString()).ConfigureAwait(false);
            }
        }

        [RequireContext(ContextType.DM)]
        [Command("AddVideoData")]
        [Summary("新增影片資料並發送通知")]
        [Alias("aod")]
        [RequireOwner]
        public async Task AddVideoDataAsync(string videoId)
        {
            await Context.Channel.TriggerTypingAsync();

            videoId = await ParseVideoIdOrReplyAsync(videoId);
            if (videoId == null)
                return;

            Google.Apis.YouTube.v3.Data.Video video;
            try
            {
                video = await _service.GetVideoAsync(videoId);
            }
            catch (Exception ex)
            {
                await Context.Channel.SendErrorAsync(ex.ToString());
                return;
            }

            if (video == null)
            {
                await Context.Channel.SendConfirmAsync($"{videoId} 不存在").ConfigureAwait(false);
                return;
            }

            if (!SharedExtensions.HasStreamVideoByVideoId(videoId))
            {
                // 新增影片資料由 Scraper 偵測器負責；發送 addVideo 控制訊息
                await Bot.RedisSub.PublishAsync(new RedisChannel("youtube.control.addVideo", RedisChannel.PatternMode.Literal), videoId);
                await Context.Channel.SendConfirmAsync($"已要求偵測器新增資料：{video.Snippet.ChannelTitle} - {video.Snippet.Title}");
            }
            else
            {
                await Context.Channel.SendErrorAsync($"資料已存在於資料庫內，忽略");
            }
        }

        [RequireContext(ContextType.DM)]
        [Command("ForceReSubscribeSpider")]
        [Summary("強制重新註冊爬蟲（all、trigger 或 channelUrl）\n" +
            "all：清空全部爬蟲的最後註冊時間再重新註冊\n" +
            "channelUrl：清空該頻道的最後註冊時間並直接對 Hub 重送，不影響其他頻道\n" +
            "trigger：不動最後註冊時間，立即照到期規則跑一輪續訂（等同提早跑一次排程）")]
        [Alias("frss")]
        [CommandExample("all", "trigger", "998rrr", "UCs5FNYPHeZz5f7N1BDExxfg")]
        [RequireOwner]
        public async Task ForceReSubscribeSpider(string channelUrl)
        {
            await Context.Channel.TriggerTypingAsync();

            // trigger 不經過 GetChannelIdAsync：那邊的特殊關鍵字是其他指令共用的，不在那裡加。
            if (string.Equals(channelUrl?.Trim(), "trigger", StringComparison.OrdinalIgnoreCase))
            {
                if (!await PromptUserConfirmAsync(new EmbedBuilder().WithOkColor().WithDescription("要依到期規則立即跑一輪爬蟲續訂嗎？（不更新最後註冊時間）")))
                    return;

                await Context.Channel.SendConfirmAsync("已觸發爬蟲續訂，只會重送已到期或尚未確認的頻道…");
                await Bot.RedisSub.PublishAsync(
                    new RedisChannel(Shared.RedisChannels.Youtube.ControlSubscribePubSub, RedisChannel.PatternMode.Literal),
                    Shared.RedisChannels.Youtube.ControlSubscribePubSubDuePayload);
                return;
            }

            string channelId = await GetChannelIdOrReplyAsync(channelUrl);
            if (channelId == null)
                return;

            bool all = channelId == "all";
            string targetId = null;

            using (var db = _dbService.GetDbContext())
            {
                if (all)
                {
                    // 取消時必須直接結束，否則下面仍會送出控制訊息，照樣觸發一輪強制重新註冊。
                    if (!await PromptUserConfirmAsync(new EmbedBuilder().WithOkColor().WithDescription("要重新註冊所有爬蟲嗎？")))
                        return;

                    foreach (var item in db.YoutubeChannelSpider)
                    {
                        item.LastSubscribeTime = DateTime.MinValue;
                    }
                }
                else
                {
                    var youtubeChannelSpider = await db.YoutubeChannelSpider.FirstOrDefaultAsync((x) => x.ChannelId == channelId);
                    if (youtubeChannelSpider == null)
                    {
                        await Context.Channel.SendErrorAsync($"資料庫中找不到 {channelId} 的爬蟲");
                        return;
                    }

                    youtubeChannelSpider.LastSubscribeTime = DateTime.MinValue;
                    // YouTube channel ID 分大小寫；DB 比對可能不分大小寫，一律用資料庫的值當 key。
                    targetId = youtubeChannelSpider.ChannelId;
                }

                await db.SaveChangesAsync();
            }

            if (all)
            {
                await Context.Channel.SendConfirmAsync("已更新設定，等待爬蟲重新註冊…");
                // 批次重送留在 Scraper：單輪 gate、暫時失敗停止整輪與 Retry-After 都只在那邊。
                await Bot.RedisSub.PublishAsync(new RedisChannel(Shared.RedisChannels.Youtube.ControlSubscribePubSub, RedisChannel.PatternMode.Literal), "");
                return;
            }

            // 單一頻道直接對 Hub 重送，不走批次控制訊息。先寫 DB 再送：challenge 很快回來時，
            // Backend 寫入的 LastSubscribeTime 才不會被這裡蓋掉。
            var result = await _service.ForceResubscribeAsync(targetId);
            switch (result.Outcome)
            {
                case SharedService.Youtube.YoutubeWebSubRequestOutcome.Accepted:
                    await Context.Channel.SendConfirmAsync($"已送出 {targetId} 的重新註冊要求（HTTP {(int?)result.StatusCode}），等待 challenge 確認");
                    break;
                case SharedService.Youtube.YoutubeWebSubRequestOutcome.TransientFailure:
                    string status = result.StatusCode is { } code ? $"HTTP {(int)code}" : "未送出";
                    string retryHint = result.RetryAfter is { } retryAfter
                        ? $"，<t:{DateTimeOffset.UtcNow.Add(retryAfter).ToUnixTimeSeconds()}:T> 後再試"
                        : "";
                    await Context.Channel.SendErrorAsync($"暫時失敗（{status}）：{result.DiagnosticSummary}{retryHint}。已標記到期，定期續訂會重試；若此頻道先前被 Hub 拒絕，需再執行一次 frss");
                    break;
                case SharedService.Youtube.YoutubeWebSubRequestOutcome.PermanentFailure:
                    await Context.Channel.SendErrorAsync($"重新註冊被 Hub 拒絕（HTTP {(int?)result.StatusCode}）：{result.DiagnosticSummary}");
                    break;
                default:
                    await Context.Channel.SendErrorAsync($"未預期的重新註冊結果：{result.Outcome}");
                    break;
            }
        }

        [RequireContext(ContextType.DM)]
        [Command("CheckWebSubHealth")]
        [Summary("立即檢查全部 YouTube 頻道的 WebSub 訂閱健康狀態（由 Scraper 執行，結果私訊擁有者）")]
        [RequireOwner]
        public async Task CheckWebSubHealth()
        {
            await Context.Channel.TriggerTypingAsync();

            var subscriberCount = await Bot.RedisSub.PublishAsync(
                new RedisChannel(Shared.RedisChannels.Youtube.ControlCheckWebSubHealth, RedisChannel.PatternMode.Literal),
                "manual");
            if (subscriberCount == 0)
            {
                await Context.Channel.SendErrorAsync("Scraper 沒有訂閱控制頻道（可能未啟動或未更新）");
                return;
            }

            await Context.Channel.SendConfirmAsync("已觸發 WebSub 健康檢查，執行期間約需數十分鐘（已有一輪在執行時會略過），完成後會私訊結果");
        }

        [RequireContext(ContextType.DM)]
        [Command("GetNotionGuild")]
        [Summary("取得已設定通知的伺服器")]
        [Alias("gng")]
        [CommandExample("998rrr", "UCs5FNYPHeZz5f7N1BDExxfg")]
        [RequireOwner]
        public async Task GetNotionGuild(string channelUrl)
        {
            await Context.Channel.TriggerTypingAsync();

            string channelId = await GetChannelIdOrReplyAsync(channelUrl);
            if (channelId == null)
                return;

            using var db = _dbService.GetDbContext();

            var youtubeChannelSpider = await db.YoutubeChannelSpider.AsNoTracking().FirstOrDefaultAsync((x) => x.ChannelId == channelId);

            var guildList = new List<string>();
            foreach (var item in db.NoticeYoutubeStreamChannel.AsNoTracking().Where((x) => x.YouTubeChannelId == channelId))
            {
                var guild = _client.GetGuild(item.GuildId);
                if (guild == null)
                {
                    guildList.Add($"{item.GuildId}: (已離開)");
                }
                else
                {
                    guildList.Add($"{item.GuildId}: {guild.Name}");
                }
            }

            await Context.SendPaginatedConfirmAsync(0, (page) =>
            {
                return new EmbedBuilder()
                   .WithOkColor()
                   .WithTitle($"設定 `" + (youtubeChannelSpider != null ? youtubeChannelSpider.ChannelTitle : channelId) + "` 通知的伺服器清單")
                   .WithDescription(string.Join('\n', guildList.Skip(page * 20).Take(20)));
            }, guildList.Count, 20);
        }

        [RequireContext(ContextType.DM)]
        [Command("AddRecordChannel")]
        [Summary("新增直播記錄頻道")]
        [Alias("ARC")]
        [RequireOwner]
        public async Task AddRecordChannel([Summary("頻道網址")] string channelUrl)
        {
            string channelId = await GetChannelIdOrReplyAsync(channelUrl);
            if (channelId == null)
                return;

            using (var db = _dbService.GetDbContext())
            {
                if (await db.RecordYoutubeChannel.AsNoTracking().AnyAsync((x) => x.YoutubeChannelId == channelId))
                {
                    await Context.Channel.SendConfirmAsync($"{channelId} 已存在於直播記錄清單");
                    return;
                }

                string channelTitle = await _service.GetChannelTitle(channelId);

                if (channelTitle == "")
                {
                    await Context.Channel.SendConfirmAsync($"頻道 {channelId} 不存在").ConfigureAwait(false);
                    return;
                }

                await db.RecordYoutubeChannel.AddAsync(new RecordYoutubeChannel() { YoutubeChannelId = channelId });
                await db.SaveChangesAsync();
                await Context.Channel.SendConfirmAsync($"已新增 {channelTitle} 至直播記錄清單").ConfigureAwait(false);
            }
        }

        [RequireContext(ContextType.DM)]
        [Command("RemoveRecordChannel")]
        [Summary("移除直播記錄頻道")]
        [Alias("RRC")]
        [RequireOwner]
        public async Task RemoveRecordChannel([Summary("頻道網址")] string channelUrl)
        {
            string channelId = await GetChannelIdOrReplyAsync(channelUrl);
            if (channelId == null)
                return;

            using (var db = _dbService.GetDbContext())
            {
                if (!await db.RecordYoutubeChannel.AsNoTracking().AnyAsync((x) => x.YoutubeChannelId == channelId))
                {
                    await Context.Channel.SendConfirmAsync($"直播記錄清單中沒有 {channelId}").ConfigureAwait(false);
                    return;
                }

                string channelTitle = await _service.GetChannelTitle(channelId);
                if (string.IsNullOrEmpty(channelTitle)) channelTitle = channelId;

                db.RecordYoutubeChannel.Remove(await db.RecordYoutubeChannel.FirstAsync((x) => x.YoutubeChannelId == channelId));
                await db.SaveChangesAsync();
                await Context.Channel.SendConfirmAsync($"已從直播記錄清單中移除 {channelTitle}").ConfigureAwait(false);
            }
        }

        [RequireContext(ContextType.DM)]
        [Command("ListRecordChannel")]
        [Summary("顯示直播記錄頻道")]
        [Alias("LRC")]
        public async Task ListRecordChannel()
        {
            await Context.Channel.TriggerTypingAsync().ConfigureAwait(false);

            using (var db = _dbService.GetDbContext())
            {
                var nowRecordList = db.RecordYoutubeChannel.AsNoTracking().Select((x) => x.YoutubeChannelId).ToList();

                if (nowRecordList.Count > 0)
                {
                    var list = new List<string>();

                    for (int i = 0; i < nowRecordList.Count; i += 50)
                    {
                        list.AddRange(await _service.GetChannelTitle(nowRecordList.Skip(i).Take(50), true));
                    }

                    list.Sort();
                    await Context.SendPaginatedConfirmAsync(0, page =>
                    {
                        return new EmbedBuilder()
                            .WithOkColor()
                            .WithTitle("直播記錄清單")
                            .WithDescription(string.Join('\n', list.Skip(page * 20).Take(20)))
                            .WithFooter($"{Math.Min(list.Count, (page + 1) * 20)} / {list.Count}個頻道");
                    }, list.Count, 20, false);
                }
                else await Context.Channel.SendConfirmAsync($"直播記錄清單中沒有任何頻道").ConfigureAwait(false);
            }
        }

        [RequireContext(ContextType.DM)]
        [Command("ToggleRecord")]
        [Summary("切換直播記錄")]
        [Alias("TR")]
        [RequireOwner]
        public async Task ToggleRecord()
        {
            // 錄影開關狀態位於 Scraper 偵測器；發送控制訊息切換
            await Bot.RedisSub.PublishAsync(new RedisChannel("youtube.control.toggleRecord", RedisChannel.PatternMode.Literal), "");
            await Context.Channel.SendConfirmAsync("已發送切換直播錄影的要求給偵測器").ConfigureAwait(false);
        }

        [RequireContext(ContextType.DM)]
        [RequireOwner]
        [Command("GetVideoInfo")]
        [Summary("從資料庫取得已刪檔的直播資訊")]
        [CommandExample("GzWDcutkMQw")]
        [Alias("GVI")]
        public async Task GetVideoInfo(string videoId = "")
        {
            videoId = videoId.Trim();

            if (string.IsNullOrWhiteSpace(videoId))
            {
                await ReplyAsync("Video ID 不可為空").ConfigureAwait(false);
                return;
            }

            videoId = _service.GetVideoId(videoId);

            var video = SharedExtensions.GetStreamVideoByVideoId(videoId);
            if (video == null)
            {
                await ReplyAsync($"找不到影片 {videoId}").ConfigureAwait(false);
                return;
            }

            EmbedBuilder embedBuilder = new EmbedBuilder().WithOkColor()
                .WithTitle(video.VideoTitle)
                .WithUrl($"https://www.youtube.com/watch?v={videoId}")
                .WithDescription(Format.Url(video.ChannelTitle, $"https://www.youtube.com/channel/{video.ChannelId}"))
                .AddField("排定開台時間", video.ScheduledStartTime, true);

            await ReplyAsync(embed: embedBuilder.Build()).ConfigureAwait(false);
        }

        [RequireContext(ContextType.DM)]
        [RequireOwner]
        [Command("SetChannelType")]
        [Summary("設定頻道的所屬\n" +
            "0: Hololive\n" +
            "1: 彩虹社\n" +
            "2: 其他")]
        [CommandExample("https://www.youtube.com/channel/UCXRlIK3Cw_TJIQC5kSJJQMg 1")]
        [Alias("SCT")]
        public async Task SetChannelType([Summary("頻道網址")] string channelUrl = "", DataBase.Table.Video.YTChannelType channelType = DataBase.Table.Video.YTChannelType.Other)
        {
            string channelId = await GetChannelIdOrReplyAsync(channelUrl);
            if (channelId == null)
                return;

            if (string.IsNullOrWhiteSpace(channelId))
            {
                await Context.Channel.SendErrorAsync("Channel ID 不可為空").ConfigureAwait(false);
                return;
            }

            var title = await _service.GetChannelTitle(channelId);
            if (string.IsNullOrWhiteSpace(title))
            {
                await Context.Channel.SendErrorAsync($"找不到頻道 {channelId}").ConfigureAwait(false);
                return;
            }

            using (var db = _dbService.GetDbContext())
            {
                var channel = await db.YoutubeChannelOwnedType.FirstOrDefaultAsync((x) => x.ChannelId == channelId);
                if (channel == null)
                {
                    await db.YoutubeChannelOwnedType.AddAsync(new YoutubeChannelOwnedType() { ChannelId = channelId, ChannelTitle = title, ChannelType = channelType });
                }
                else
                {
                    channel.ChannelTitle = title;
                    channel.ChannelType = channelType;
                    db.YoutubeChannelOwnedType.Update(channel);
                }

                await db.SaveChangesAsync();
                await Context.Channel.SendConfirmAsync($"`{title}` 的所屬已改為 `{channelType.GetProductionName()}`");
            }
        }

        [RequireContext(ContextType.DM)]
        [RequireOwner]
        [Command("FixNijisanjiDatabase")]
        [Alias("FixND")]
        public async Task FixNijisanjiDatabase()
        {
            using (var db = _dbService.GetDbContext())
            {
                try
                {
                    var needFixList = db.NijisanjiVideos.Where((x) => x.ChannelId.StartsWith("https"));

                    foreach (var item in needFixList)
                    {
                        item.ChannelId = await _service.GetChannelIdAsync(item.ChannelId);
                        db.NijisanjiVideos.Update(item);
                    }

                    int result = await db.SaveChangesAsync();

                    await Context.Channel.SendConfirmAsync($"已修正 {result} 個影片資料");
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), "FixNijisanjiDatabase");
                }
            }
        }

        [RequireContext(ContextType.DM)]
        [RequireOwner]
        [Command("FixYoutubeChannelNameToId")]
        [Alias("FixYTCNTI")]
        public async Task FixYoutubeChannelNameToId()
        {
            await Context.Channel.TriggerTypingAsync();

            using (var db = _dbService.GetDbContext())
            {
                try
                {
                    var list = await db.YoutubeChannelNameToId.ToListAsync();

                    foreach (var item in list)
                    {
                        item.ChannelName = item.ChannelName.ToLower();
                    }

                    int result = await db.SaveChangesAsync();

                    await Context.Channel.SendConfirmAsync($"已修正 {result} 個頻道名稱");
                }
                catch (Exception ex)
                {
                    Log.Error(ex.Demystify(), "FixYoutubeChannelNameToId");
                    await Context.Channel.SendErrorAsync(ex.Message);
                }
            }
        }

        /// <summary>
        /// 解析頻道網址；格式錯誤或空白時直接回覆錯誤訊息並回傳 null（GetChannelIdAsync 成功時不會回傳 null）。
        /// </summary>
        private async Task<string> GetChannelIdOrReplyAsync(string channelUrl)
        {
            try
            {
                return await _service.GetChannelIdAsync(channelUrl).ConfigureAwait(false);
            }
            catch (FormatException fex)
            {
                await Context.Channel.SendErrorAsync(fex.Message);
                return null;
            }
            catch (ArgumentNullException)
            {
                await Context.Channel.SendErrorAsync("網址不可空白");
                return null;
            }
        }

        /// <summary>
        /// 非 11 字元時視為網址並擷取 Video ID；擷取失敗時直接回覆錯誤訊息並回傳 null。
        /// </summary>
        private async Task<string> ParseVideoIdOrReplyAsync(string videoId)
        {
            if (videoId.Length == 11)
                return videoId;

            var match = Regex.Match(videoId, @"(?<=youtu\.be\/|youtube\.com\/(?:watch\?.*v=|live\/))(?'VideoId'[\w-]{11})");
            if (match.Success)
                return match.Groups["VideoId"].Value;

            await Context.Channel.SendConfirmAsync("網址格式驗證失敗，請確認網址是否正確").ConfigureAwait(false);
            return null;
        }
    }
}
