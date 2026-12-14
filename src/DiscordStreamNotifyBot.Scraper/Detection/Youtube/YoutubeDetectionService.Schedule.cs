using DiscordStreamNotifyBot.Interaction;
using DiscordStreamNotifyBot.Shared;
using DiscordStreamNotifyBot.Shared.Messages;
using DiscordStreamNotifyBot.SharedService.Youtube.Json;
using HtmlAgilityPack;
using Newtonsoft.Json.Linq;
using Polly;
using System.Net;
using System.Text.RegularExpressions;
using Bot = DiscordStreamNotifyBot.Shared.BotState;
using Video = Google.Apis.YouTube.v3.Data.Video;

namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    public partial class YoutubeDetectionService
    {
        private void ReScheduleReminder()
        {
            using (var db = _dbService.GetDbContext())
            {
                // 兩大箱停用時不再為既有 Holo／彩虹社影片建立到點提醒。
                if (!_botConfig.DisableHoloNijisanji)
                {
                    foreach (var streamVideo in db.HoloVideos.AsNoTracking().Where((x) => x.ScheduledStartTime > DateTime.Now && !x.IsPrivate))
                    {
                        StartReminder(streamVideo, DataBase.Table.Video.YTChannelType.Holo);
                    }

                    foreach (var streamVideo in db.NijisanjiVideos.AsNoTracking().Where((x) => x.ScheduledStartTime > DateTime.Now && !x.IsPrivate))
                    {
                        StartReminder(streamVideo, DataBase.Table.Video.YTChannelType.Nijisanji);
                    }
                }

                foreach (var streamVideo in db.OtherVideos.AsNoTracking().Where((x) => x.ScheduledStartTime > DateTime.Now && !x.IsPrivate))
                {
                    StartReminder(streamVideo, DataBase.Table.Video.YTChannelType.Other);
                }

                // 警告頻道也要恢復到點提醒；這裡只挑未來的時間，一般影片的發布時間都在過去，不會被排成開台提醒。
                foreach (var streamVideo in db.NonApprovedVideos.AsNoTracking().Where((x) => x.ScheduledStartTime > DateTime.Now && !x.IsPrivate))
                {
                    StartReminder(streamVideo, DataBase.Table.Video.YTChannelType.NonApproved);
                }
            }
        }

        private async Task HoloScheduleAsync()
        {
            if (Bot.IsHoloChannelSpider || Bot.IsDisconnect) return;
            using var claims = _newStreamClaims.CreateBatch();
            Bot.IsHoloChannelSpider = true;

            try
            {
                HtmlWeb htmlWeb = new HtmlWeb();
                HtmlDocument htmlDocument = await Policy.Handle<HttpRequestException>()
                    .Or<WebException>((ex) => ex.Message.Contains("unavailable"))
                    .Or<TaskCanceledException>((ex) => ex.Message.Contains("HttpClient.Timeout"))
                    .WaitAndRetryAsync(3, (retryAttempt) =>
                    {
                        var timeSpan = TimeSpan.FromSeconds(Math.Pow(2, retryAttempt));
                        Log.Warn($"HoloSchedule GET 失敗，將於 {timeSpan.TotalSeconds} 秒後重試（第 {retryAttempt} 次重試）");
                        return timeSpan;
                    })
                    .ExecuteAsync(async () =>
                    {
                        return await htmlWeb.LoadFromWebAsync("https://schedule.hololive.tv/simple");
                    });

                if (htmlDocument == null)
                {
                    Log.Warn("HoloSchedule htmlDocument 為空，放棄本次排程");
                    Bot.IsHoloChannelSpider = false;
                    return;
                }

                var aList = htmlDocument.DocumentNode.Descendants().Where((x) => x.Name == "a");
                List<string> idList = new List<string>();
                foreach (var item in aList)
                {
                    string url = item.Attributes["href"].Value;
                    if (url.StartsWith("https://www.youtube.com/watch"))
                    {
                        string videoId = url.Split("?v=")[1].Trim();
                        if (TryClaimUnknownVideo(videoId, claims, DataBase.Table.Video.YTChannelType.Holo))
                            idList.Add(videoId);
                    }
                }

                if (idList.Count > 0)
                {
                    Log.New($"Holo Id: {string.Join(", ", idList)}");

                    for (int i = 0; i < idList.Count; i += 50)
                    {
                        // 長度一起取回，Holo 排程也用同一份資料做偽裝貼文判定，不再額外查一次。
                        var video = YouTubeService.Videos.List("snippet,contentDetails,liveStreamingDetails");
                        video.Id = string.Join(",", idList.Skip(i).Take(50));
                        var videoResult = await video.ExecuteAsync().ConfigureAwait(false);
                        foreach (var item in videoResult.Items)
                        {
                            // 與 WebSub、Atom、OtherSchedule 共用同一個入口，Holo 排程不再有另一套分類與通知流程。
                            // 回傳 false 不完成 claim，下一輪或 WebSub 會重查。
                            if (!await AddOtherDataAsync(item, sourceType: DataBase.Table.Video.YTChannelType.Holo,
                                    isFirstScan: isFirstHolo).ConfigureAwait(false))
                            {
                                Log.Warn($"Holo 影片未完成處理，保留重試：{item.Id}");
                                continue;
                            }

                            claims.Complete(item.Id);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!ex.Message.Contains("EOF or 0 bytes"))
                    Log.Error($"HoloStream: {ex}");
            }
            finally
            {
                Bot.IsHoloChannelSpider = false; isFirstHolo = false;
            }
        }

        private async Task NijisanjiScheduleAsync()
        {
            if (Bot.IsNijisanjiChannelSpider || Bot.IsDisconnect)
            {
                Log.Warn("彩虹社影片清單整理已取消");
                return;
            }

            using var claims = _newStreamClaims.CreateBatch();
            try
            {
                Bot.IsNijisanjiChannelSpider = true;

                var nijisanjiStreamList = new List<NijisanjiStreamJson>();

                for (int i = -1; i <= 1; i++)
                {
                    try
                    {
                        string result = await _nijisanjiApiHttpClient.GetStringAsync($"https://www.nijisanji.jp/api/streams?day_offset={i}");
                        if (result.Contains("ERROR</h1>"))
                            continue;

                        var nijisanjiStreamJson = JsonConvert.DeserializeObject<List<NijisanjiStreamJson>>(result);
                        nijisanjiStreamList.AddRange(nijisanjiStreamJson);
                    }
                    catch (Exception ex)
                    {
                        if (!ex.Message.Contains("EOF or 0 bytes") && !ex.Message.Contains("504") && !ex.Message.Contains("500"))
                            Log.Error(ex.Demystify(), $"NijisanjiScheduleAsync-GetData: {i}");
                        continue;
                    }
                }

                if (!nijisanjiStreamList.Any())
                {
                    Log.Warn("NijisanjiScheduleAsync: 直播清單無資料");
                    Bot.IsNijisanjiChannelSpider = false;
                    return;
                }

                // 先收集本次要查的 (item, videoId)，再批次查 YouTube API（一次 50 筆省 quota，§12.4）
                var pendingItems = new List<(NijisanjiStreamJson item, string videoId)>();
                foreach (var item in nijisanjiStreamList)
                {
                    if (item.Platform != "youtube")
                        continue;

                    string videoId = item.Url.Split("?v=")[1].Trim();
                    // 彩虹社排程有自己的 StartAt，是有效排程；輪詢節流與聊天室窗口都不該擋掉它。
                    if (ClaimUnknownVideo(videoId, claims) != UnknownVideoClaim.Claimed)
                        continue;
                    // 外部排程已確認是直播，舊的聊天室窗口不用再留。
                    _chatOnlyWindow.Remove(videoId);
                    pendingItems.Add((item, videoId));
                }

                var videoDict = new Dictionary<string, Video>();
                for (int i = 0; i < pendingItems.Count; i += 50)
                {
                    var idChunk = pendingItems.Skip(i).Take(50).Select((x) => x.videoId);
                    try
                    {
                        foreach (var v in await GetVideosAsync(idChunk) ?? [])
                        {
                            if (!string.IsNullOrEmpty(v?.Id)) videoDict[v.Id] = v;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex.Demystify(), "NijisanjiScheduleAsync-GetVideos");
                    }
                }

                foreach (var (item, videoId) in pendingItems)
                {
                    if (!videoDict.TryGetValue(videoId, out var video) || video == null)
                    {
                        Log.Warn($"NijisanjiScheduleAsync: 取得直播資料失敗 {videoId}");
                        continue;
                    }

                    Log.Info($"Nijisanji Id: {videoId}");
                    // 明確未認可的爬蟲優先，彩虹社排程也一樣，不讓它進 NijisanjiVideos。
                    DataBase.Table.Video streamVideo = BuildStreamVideo(video, item.StartAt.Value,
                        GetChannelType(video.Snippet.ChannelId, DataBase.Table.Video.YTChannelType.Nijisanji));

                    if (item.Status == "on_air") // 已開台
                    {
                        Log.New($"（已開台） | {streamVideo.ScheduledStartTime} | {streamVideo.ChannelTitle} - {streamVideo.VideoTitle} ({streamVideo.VideoId})");

                        if (addNewStreamVideo.TryAdd(streamVideo.VideoId, streamVideo))
                            StartReminder(streamVideo, streamVideo.ChannelType);
                    }
                    else if (!item.EndAt.HasValue) // 沒有關台時間但又沒開台就當是新的直播
                    {
                        try
                        {
                            Log.New($"（新直播） | {streamVideo.ScheduledStartTime} | {streamVideo.ChannelTitle} - {streamVideo.VideoTitle} ({streamVideo.VideoId})");

                            if (addNewStreamVideo.TryAdd(streamVideo.VideoId, streamVideo))
                            {
                                // 會遇到尚未開台但已過開始時間的情況，所以還是先判定開始時間大於現在時間後再傳送新直播通知
                                if (!isFirst2434 && item.StartAt > DateTime.Now)
                                    await PublishYoutubeNotificationAsync(streamVideo, YoutubeNoticeType.NewStream).ConfigureAwait(false);

                                StartReminder(streamVideo, streamVideo.ChannelType);
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex.Demystify(), $"NijisanjiScheduleAsync-New Stream: {streamVideo.VideoId}");
                        }
                    }
                    else
                    {
                        Log.New($"（已下播的新直播） | {streamVideo.ScheduledStartTime} | {streamVideo.ChannelTitle} - {streamVideo.VideoTitle} ({streamVideo.VideoId})");
                        addNewStreamVideo.TryAdd(streamVideo.VideoId, streamVideo);
                    }
                    claims.Complete(videoId);
                }
            }
            catch (Exception ex)
            {
                Log.Error($"NijisanjiScheduleAsync: {ex}");
            }
            finally
            {
                Bot.IsNijisanjiChannelSpider = false; isFirst2434 = false;
            }
        }

        private async Task OtherScheduleAsync()
        {
            if (Bot.IsOtherChannelSpider || Bot.IsDisconnect) return;
            using var claims = _newStreamClaims.CreateBatch();

#if RELEASE
            try
            {
                if (Bot.RedisDb.KeyExists("youtube.otherStart"))
                {
                    var time = await Bot.RedisDb.KeyTimeToLiveAsync("youtube.otherStart");
                    Log.Warn($"已跑過突襲開台檢測爬蟲，剩餘 {time:mm\\:ss}");
                    isFirstOther = false;
                    return;
                }
            }
            catch
            {
                Log.Error("檢查 Redis 突襲開台鍵失敗");
            }
#endif

            await Bot.RedisDb.StringSetAsync("youtube.otherStart", "0", TimeSpan.FromMinutes(4));
            Bot.IsOtherChannelSpider = true;
            try
            {
                Dictionary<string, List<string>> otherVideoDic = new Dictionary<string, List<string>>();
                var addVideoIdList = new List<string>();

                using (var db = _dbService.GetDbContext())
                {
                    var channelList = db.YoutubeChannelSpider.Where((x) => db.RecordYoutubeChannel.Any((x2) => x.ChannelId == x2.YoutubeChannelId)).ToList();
                    using var httpClient = _httpClientFactory.CreateClient();
                    httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/109.0.0.0 Safari/537.36");
                    httpClient.DefaultRequestHeaders.Add("AcceptLanguage", "zh-TW");

                    Log.Info($"突襲開台檢測開始：{channelList.Count()} 個頻道");
                    foreach (var item in channelList)
                    {
                        if (Bot.IsDisconnect) break;

                        try
                        {
                            if (item.ChannelTitle == null)
                            {
                                var ytChannel = YouTubeService.Channels.List("snippet");
                                ytChannel.Id = item.ChannelId;
                                item.ChannelTitle = (await ytChannel.ExecuteAsync().ConfigureAwait(false)).Items[0].Snippet.Title;
                                db.YoutubeChannelSpider.Update(item);
                                db.SaveChanges();
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex.Demystify(), $"OtherUpdateChannelTitle {item}");
                        }

                        string videoId = "";

                        foreach (var type in new string[] { "videos", "streams" })
                        {
                            try
                            {
                                using var responseMessage = await Policy.Handle<HttpRequestException>()
                                    .Or<WebException>((ex) => ex.Message.Contains("unavailable"))
                                    .Or<TaskCanceledException>((ex) => ex.Message.Contains("HttpClient.Timeout"))
                                    .WaitAndRetryAsync(3, (retryAttempt) =>
                                    {
                                        var timeSpan = TimeSpan.FromSeconds(Math.Pow(2, retryAttempt));
                                        Log.Warn($"OtherSchedule {item.ChannelId} - {type}: GET 失敗，將於 {timeSpan.TotalSeconds} 秒後重試（第 {retryAttempt} 次重試）");
                                        return timeSpan;
                                    })
                                    .ExecuteAsync(async () =>
                                    {
                                        var message = await httpClient.GetAsync($"https://www.youtube.com/channel/{item.ChannelId}/{type}");
                                        if (!message.IsSuccessStatusCode)
                                        {
                                            Log.Warn($"OtherSchedule {item.ChannelId} - {type}: HTTP {(int)message.StatusCode} {message.StatusCode}");
                                            try
                                            {
                                                message.EnsureSuccessStatusCode();
                                            }
                                            catch
                                            {
                                                message.Dispose();
                                                throw;
                                            }
                                        }

                                        return message;
                                    });

                                var responseStatus = $"HTTP {(int)responseMessage.StatusCode} {responseMessage.StatusCode}";
                                var response = await responseMessage.Content.ReadAsStringAsync().ConfigureAwait(false);

                                if (string.IsNullOrEmpty(response))
                                {
                                    Log.Warn($"OtherSchedule {item.ChannelId} - {type}: {responseStatus}，回應為空，放棄本次排程");
                                    continue;
                                }

                                var initialData = ExtractYtInitialData(response);
                                if (initialData == null)
                                {
                                    Log.Warn($"OtherSchedule {item.ChannelId} - {type}: {responseStatus}，ytInitialData regex 未命中，回應長度 {response.Length}");
                                    continue;
                                }

                                var jObject = JObject.Parse(initialData);
                                var alerts = jObject["alerts"];

                                if (alerts != null)
                                {
                                    foreach (var alert in alerts)
                                    {
                                        var alertRenderer = alert["alertRenderer"];
                                        if (alertRenderer["type"].ToString() == "ERROR")
                                        {
                                            if (alertRenderer["text"]["simpleText"].ToString().Contains("未知的錯誤"))
                                            {
                                                Log.Warn($"{item.ChannelTitle} ({item.ChannelId}) 頻道錯誤：{alertRenderer["text"]["simpleText"]}，可能是暫時性的錯誤，跳過");
                                                continue;
                                            }

                                            // 偵測端無 Discord owner，僅記錄（原 owner 私訊改由維運監看 log）
                                            Log.Warn($"{item.ChannelTitle} ({item.ChannelId}) 頻道錯誤：{alertRenderer["text"]["simpleText"]}");
                                        }
                                    }

                                    break;
                                }

                                List<JToken> videoList =
                                [
                                    .. jObject.Descendants().Where((x) => x.ToString().StartsWith("\"gridVideoRenderer")),
                                    .. jObject.Descendants().Where((x) => x.ToString().StartsWith("\"videoRenderer")),
                                    .. jObject.SelectTokens("$..richItemRenderer..watchEndpoint"),
                                ];

                                if (!otherVideoDic.ContainsKey(item.ChannelId))
                                {
                                    otherVideoDic.Add(item.ChannelId, new List<string>());
                                }

                                foreach (var item2 in videoList)
                                {
                                    try
                                    {
                                        if (item2 is JObject videoRenderer)
                                        {
                                            videoId = videoRenderer.Value<string>("videoId");
                                        }
                                        else
                                        {
                                            var itemJson = item2.ToString();
                                            var objectStart = itemJson.IndexOf("{");
                                            if (objectStart < 0) continue;
                                            videoId = JObject.Parse(itemJson.Substring(objectStart)).Value<string>("videoId");
                                        }

                                        if (string.IsNullOrEmpty(videoId)) continue;

                                        if (!otherVideoDic[item.ChannelId].Contains(videoId))
                                        {
                                            otherVideoDic[item.ChannelId].Add(videoId);
                                            if (TryClaimUnknownVideo(videoId, claims))
                                                addVideoIdList.Add(videoId);
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        Log.Error(ex.Demystify(), $"OtherSchedule {item.ChannelId} - {type}: GetVideoId");
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                try { otherVideoDic[item.ChannelId].Remove(videoId); }
                                catch (Exception) { }
                                Log.Error(ex.Demystify(), $"OtherSchedule {item.ChannelId} - {type}: GetVideoList");
                            }
                        }
                    }

                    for (int i = 0; i < addVideoIdList.Count; i += 50)
                    {
                        if (Bot.IsDisconnect) break;

                        IEnumerable<Video> videos;
                        try
                        {
                            videos = await GetVideosAsync(addVideoIdList.Skip(i).Take(50));
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"OtherSchedule-GetVideosAsync: {ex}");
                            return;
                        }

                        foreach (var item in videos ?? [])
                        {
                            try
                            {
                                if (await AddOtherDataAsync(item, isFirstScan: isFirstOther))
                                    claims.Complete(item.Id);
                                else
                                    Log.Warn($"影片未完成處理，保留重試：{item.Id}");
                            }
                            catch (Exception ex)
                            {
                                Log.Error(ex.Demystify(), $"OtherAddSchedule {item.Id}");
                            }
                        }
                    }
                }
            }
            finally
            {
                Bot.IsOtherChannelSpider = false; isFirstOther = false;
            }
        }

        private async Task CheckScheduleTime()
        {
            using var db = _dbService.GetDbContext();
            try
            {
                foreach (var item in Reminders.Where((x) =>
                    x.Value.StreamVideo.ScheduledStartTime < DateTime.Now &&
                    Volatile.Read(ref x.Value.RetryPending) == 0))
                {
                    RemoveReminder(item.Key, item.Value.StreamVideo);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"CheckScheduleTime-TryRemove");
            }

            int changeVideoNum = 0;
            var reminderSnapshot = Reminders.ToArray();
            for (int i = 0; i < reminderSnapshot.Length; i += 50)
            {
                try
                {
                    var remindersList = reminderSnapshot.Skip(i).Take(50).ToArray();

                    var video = YouTubeService.Videos.List("snippet,liveStreamingDetails");
                    video.Id = string.Join(",", remindersList.Select((x) => x.Key));
                    var videoResult = await video.ExecuteAsync(); // 若直播已刪除，該直播 ID 不會出現在回應中，但 API 仍會回傳 200 狀態。
                    var videosById = videoResult.Items.ToDictionary((x) => x.Id);

                    foreach (var reminder in remindersList)
                    {
                        try
                        {
                            videosById.TryGetValue(reminder.Key, out var item);
                            string scheduledStartTimeRaw = item?.LiveStreamingDetails?.ScheduledStartTimeRaw;
                            DateTime? startTime = null;
                            if (!string.IsNullOrEmpty(scheduledStartTimeRaw))
                            {
                                if (!DateTime.TryParse(scheduledStartTimeRaw, out var parsedStartTime))
                                {
                                    Log.Error($"CheckScheduleTime-Parse: {reminder.Key} / {scheduledStartTimeRaw}");
                                    continue;
                                }

                                startTime = parsedStartTime;
                            }

                            var action = YoutubeReminderPolicy.Decide(new YoutubeReminderFacts(
                                item != null,
                                item?.LiveStreamingDetails != null,
                                startTime,
                                ParseApiTime(item?.LiveStreamingDetails?.ActualStartTimeRaw),
                                ParseApiTime(item?.LiveStreamingDetails?.ActualEndTimeRaw),
                                reminder.Value.StreamVideo.ScheduledStartTime,
                                DateTime.Now,
                                IsReminderCallback: false));

                            if (action == YoutubeReminderAction.PublishChange)
                                changeVideoNum++;

                            // 與到點提醒共用同一個處置流程；批次已取得的資料直接沿用，不再查 API。
                            await ApplyReminderActionAsync(action, reminder.Value.StreamVideo, item, startTime,
                                reminder.Value, db).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"CheckScheduleTime-VideoResult-Items: {reminder.Key}");
                            Log.Error($"{ex}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"CheckScheduleTime: {ex}");
                }
            }

            if (changeVideoNum > 0)
            {
                Log.Info($"CheckScheduleTime-Done: {changeVideoNum} / {Reminders.Count}");
            }
        }

        /// <summary>
        /// 既有影片分類與通知入口；警告頻道與已認可頻道、Holo／彩虹社／其他排程與 WebSub 都走這裡。
        /// 回傳 false 代表還沒處理完成（資料不完整、已過排程卻沒開台、發布失敗），
        /// 呼叫端不得完成 claim，之後的 WebSub 或下一輪排程才能重新處理。
        /// </summary>
        /// <param name="notifyOnFirstScan">WebSub 與 Atom 是即時事件，第一次掃描也要通知。</param>
        /// <param name="isFirstScan">這個來源是不是程序啟動後的第一次掃描；是的話先不發新影片與新直播通知。</param>
        /// <param name="sourceType">來源本身的類型：Holo／彩虹社排程帶入自己的分類，其他來源用 <c>Other</c>。</param>
        /// <param name="onClassified">分類完成後回報給呼叫端；WebSub 用來分辨「仍是聊天室」與暫時失敗。</param>
        internal async Task<bool> AddOtherDataAsync(Video item, bool notifyOnFirstScan = false, bool isFirstScan = false,
            DataBase.Table.Video.YTChannelType sourceType = DataBase.Table.Video.YTChannelType.Other,
            Action<YoutubeApiVideoAction> onClassified = null)
        {
            var decision = await ClassifyApiVideoAsync(item);
            onClassified?.Invoke(decision.Action);
            // 已正常分類或確定不是直播：不用再管聊天室窗口。Ignore 代表資料還沒到齊，留給期滿最後確認。
            // 移除時取回第一次看到的來源，WebSub 喚醒即使還沒有資料庫歷史也能保留 Holo／彩虹社分類。
            if (decision.Action is not (YoutubeApiVideoAction.ActiveChatOnly or YoutubeApiVideoAction.Ignore)
                && _chatOnlyWindow.TryRemove(item.Id, out ChatOnlyWindowItem savedChatOnly))
            {
                sourceType = YoutubeChatOnlyWindow.PreferSavedSource(sourceType, savedChatOnly.SourceType);
            }

            if (decision.Action == YoutubeApiVideoAction.IgnoreFakePost)
            {
                Log.Error($"（新偽裝貼文） | {item.Snippet.ChannelTitle} ({item.Id})");
                return true;
            }

            if (decision.Action == YoutubeApiVideoAction.NewVideo)
            {
                var streamVideo = BuildStreamVideo(item, decision.EventTime.Value, sourceType);

                streamVideo.ChannelType = GetChannelType(streamVideo.ChannelId, sourceType);
                Log.New($"（新影片） | {streamVideo.ScheduledStartTime} | {streamVideo.ChannelTitle} - {streamVideo.VideoTitle} ({streamVideo.VideoId})");

                if (addNewStreamVideo.TryAdd(streamVideo.VideoId, streamVideo) && (notifyOnFirstScan || !isFirstScan) && streamVideo.ScheduledStartTime > DateTime.Now.AddDays(-2))
                {
                    if (!await PublishYoutubeNotificationAsync(streamVideo, YoutubeNoticeType.NewVideo).ConfigureAwait(false))
                    {
                        addNewStreamVideo.TryRemove(streamVideo.VideoId, out _);
                        return false;
                    }
                }
            }
            else if (decision.Action == YoutubeApiVideoAction.Started)
            {
                var streamVideo = BuildStreamVideo(item, decision.EventTime.Value, sourceType);

                streamVideo.ChannelType = GetChannelType(streamVideo.ChannelId, sourceType);
                Log.New($"（已開台） | {streamVideo.ScheduledStartTime} | {streamVideo.ChannelTitle} - {streamVideo.VideoTitle} ({streamVideo.VideoId}) | {item.Snippet.LiveBroadcastContent} / 關台 {item.LiveStreamingDetails?.ActualEndTimeRaw ?? "無"}");

                if (addNewStreamVideo.TryAdd(streamVideo.VideoId, streamVideo) && IsStillLive(item))
                {
                    // 已經有這部影片的資料，直接沿用，不再查一次 API。
                    if (!await ReminderTimerActionAsync(streamVideo, prefetched: item).ConfigureAwait(false))
                    {
                        addNewStreamVideo.TryRemove(streamVideo.VideoId, out _);
                        return false;
                    }
                }
            }
            else if (decision.Action == YoutubeApiVideoAction.Scheduled)
            {
                var startTime = decision.EventTime.Value;
                var streamVideo = BuildStreamVideo(item, startTime, sourceType);

                streamVideo.ChannelType = GetChannelType(streamVideo.ChannelId, sourceType);
                Log.New($"（新直播） | {streamVideo.ScheduledStartTime} | {streamVideo.ChannelTitle} - {streamVideo.VideoTitle} ({streamVideo.VideoId})");

                if (startTime > DateTime.Now && startTime < DateTime.Now.AddDays(14))
                {
                    if (addNewStreamVideo.TryAdd(streamVideo.VideoId, streamVideo))
                    {
                        if ((notifyOnFirstScan || !isFirstScan)
                            && !await PublishYoutubeNotificationAsync(streamVideo, YoutubeNoticeType.NewStream).ConfigureAwait(false))
                        {
                            addNewStreamVideo.TryRemove(streamVideo.VideoId, out _);
                            return false;
                        }

                        StartReminder(streamVideo, streamVideo.ChannelType);
                    }
                }
                else if (startTime > DateTime.Now.AddMinutes(-10) || item.Snippet.LiveBroadcastContent == "live")
                {
                    if (addNewStreamVideo.TryAdd(streamVideo.VideoId, streamVideo))
                        StartReminder(streamVideo, streamVideo.ChannelType);
                }
                else
                {
                    // 排程時間已過超過 10 分鐘卻還是 upcoming，多半是廢棄的待機室。
                    // 不能寫入已知或完成 claim，否則之後真正開台時的 WebSub 會被擋掉；也不要發舊的開台通知。
                    // 輪詢先節流，開台時的 WebSub 不受影響。
                    Log.Warn($"排程時間已過仍未開台，保留給後續 WebSub：{streamVideo.ChannelTitle} - {streamVideo.VideoTitle} ({streamVideo.VideoId})");
                    _pollThrottle.Mark(streamVideo.VideoId);
                    return false;
                }
            }
            else if (decision.Action == YoutubeApiVideoAction.ActiveChatOnly)
            {
                var streamVideo = BuildStreamVideo(item, decision.EventTime.Value, sourceType);

                Log.New($"（僅偵測到直播聊天室的影片） {streamVideo.ChannelTitle} - {streamVideo.VideoTitle} ({streamVideo.VideoId})");
                // 只有聊天室、還沒有開台時間：寫入已知會擋掉後續 WebSub。
                // 從第一次看到起算 30 分鐘，期滿由背景確認一次；後續事件不會延長或重開。
                _chatOnlyWindow.Observe(streamVideo.VideoId, sourceType);
                if (_chatOnlyWindow.IsExpired(streamVideo.VideoId))
                {
                    // 後到的 WebSub 期滿仍會即時查一次；這次仍是聊天室就等於做過最後確認。
                    _chatOnlyWindow.MarkFinalCheckDone(streamVideo.VideoId);
                }
                return false;
            }
            else if (decision.Action == YoutubeApiVideoAction.Ignore)
            {
                // 剛建立的待機室或首播可能還沒有排程時間。當成完成的話 claim 會留 24 小時，之後的 WebSub 全被略過。
                Log.Warn($"影片還沒有開始時間，不算完成：{item.Snippet.ChannelTitle} - {item.Snippet.Title} ({item.Id})");
                return false;
            }

            return true;
        }

        // 開台後幾秒內 API 可能已有 actualStartTime，liveBroadcastContent 卻還不是 live，所以改看有沒有關台時間。
        private static bool IsStillLive(Video item)
            => string.IsNullOrEmpty(item.LiveStreamingDetails?.ActualEndTimeRaw);

        /// <summary>
        /// 決定影片存哪一張表：先看爬蟲認可，只有需要時才補查擁有類型與歷史兩大箱。
        /// 錄影清單不算在內，錄影與認可不一樣。
        /// </summary>
        /// <param name="sourceType">Holo／彩虹社排程帶入自己的分類，其他來源用 <c>Other</c>。</param>
        private DataBase.Table.Video.YTChannelType GetChannelType(string channelId,
            DataBase.Table.Video.YTChannelType sourceType = DataBase.Table.Video.YTChannelType.Other)
        {
            using var db = _dbService.GetDbContext();

            bool? crawlerTrusted = db.YoutubeChannelSpider.AsNoTracking()
                .Where((x) => x.ChannelId == channelId)
                .Select((x) => (bool?)x.IsTrustedChannel)
                .FirstOrDefault();

            // 明確未認可，或來源本身就是兩大箱排程：不必再查擁有類型與歷史資料。
            if (crawlerTrusted == false || sourceType != DataBase.Table.Video.YTChannelType.Other)
                return YoutubeChannelTypePolicy.Resolve(crawlerTrusted, sourceType, null, null);

            DataBase.Table.Video.YTChannelType? ownedType = db.YoutubeChannelOwnedType.AsNoTracking()
                .Where((x) => x.ChannelId == channelId)
                .Select((x) => (DataBase.Table.Video.YTChannelType?)x.ChannelType)
                .FirstOrDefault();

            DataBase.Table.Video.YTChannelType? historicalType = null;
            if (ownedType is null)
            {
                if (db.HoloVideos.AsNoTracking().Any((x) => x.ChannelId == channelId))
                    historicalType = DataBase.Table.Video.YTChannelType.Holo;
                else if (db.NijisanjiVideos.AsNoTracking().Any((x) => x.ChannelId == channelId))
                    historicalType = DataBase.Table.Video.YTChannelType.Nijisanji;
            }

            return YoutubeChannelTypePolicy.Resolve(crawlerTrusted, sourceType, ownedType, historicalType);
        }

        private async Task<YoutubeApiVideoDecision> ClassifyApiVideoAsync(Video item)
        {
            bool isFifteenSecondUpload = false;
            bool commentsDisabled = false;
            // 長度跟 snippet 一起取回，不用再查一次；只有 15 秒短片才花一次留言查詢。
            if (item.LiveStreamingDetails == null && item.ContentDetails?.Duration == "PT15S")
            {
                isFifteenSecondUpload = true;
                commentsDisabled = await GetCommentThreadsIsDisabledAsync(item.Id);
            }

            return YoutubeApiVideoPolicy.Classify(new YoutubeApiVideoFacts(
                item.LiveStreamingDetails != null,
                DateTime.Parse(item.Snippet.PublishedAtRaw),
                ParseApiTime(item.LiveStreamingDetails?.ActualStartTimeRaw),
                ParseApiTime(item.LiveStreamingDetails?.ScheduledStartTimeRaw),
                !string.IsNullOrEmpty(item.LiveStreamingDetails?.ActiveLiveChatId),
                isFifteenSecondUpload,
                commentsDisabled,
                item.Snippet.LiveBroadcastContent));
        }

        private static DateTime? ParseApiTime(string value)
            => string.IsNullOrEmpty(value) ? null : DateTime.Parse(value);

        public static void SaveDateBase()
        {
            int saveNum = 0;

            try
            {
                using var db = Bot.DbService.GetDbContext();

                if (!Bot.IsHoloChannelSpider)
                    saveNum += SaveVideosByType(db, db.HoloVideos, DataBase.Table.Video.YTChannelType.Holo, "Holo");

                if (!Bot.IsNijisanjiChannelSpider)
                    saveNum += SaveVideosByType(db, db.NijisanjiVideos, DataBase.Table.Video.YTChannelType.Nijisanji, "2434");

                if (!Bot.IsOtherChannelSpider)
                    saveNum += SaveVideosByType(db, db.OtherVideos, DataBase.Table.Video.YTChannelType.Other, "Other");

                saveNum += SaveVideosByType(db, db.NonApprovedVideos, DataBase.Table.Video.YTChannelType.NonApproved, "NonApproved");
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"SaveDateBase");
            }

            if (saveNum != 0)
                Log.Info($"資料庫已儲存完畢：{saveNum} 筆");
        }

        /// <summary>由 YouTube API 影片資料建立 <see cref="DataBase.Table.Video"/>，收斂各排程重複的物件初始化。</summary>
        private static DataBase.Table.Video BuildStreamVideo(Video item, DateTime scheduledStartTime, DataBase.Table.Video.YTChannelType channelType)
            => new()
            {
                ChannelId = item.Snippet.ChannelId,
                ChannelTitle = item.Snippet.ChannelTitle,
                VideoId = item.Id,
                VideoTitle = item.Snippet.Title,
                ScheduledStartTime = scheduledStartTime,
                ChannelType = channelType
            };

        /// <summary>
        /// 將 <see cref="addNewStreamVideo"/> 中指定 <paramref name="channelType"/> 的影片寫入資料庫，
        /// 確定存檔成功才移除暫存；寫入失敗時留著下一輪重試。
        /// </summary>
        private static int SaveVideosByType<T>(DataBase.MainDbContext db, DbSet<T> dbSet,
            DataBase.Table.Video.YTChannelType channelType, string logName) where T : DataBase.Table.Video, new()
        {
            var items = addNewStreamVideo.Where((x) => x.Value.ChannelType == channelType).ToArray();
            if (items.Length == 0)
                return 0;

            var pending = new List<KeyValuePair<string, DataBase.Table.Video>>();
            foreach (var item in items)
            {
                if (dbSet.AsNoTracking().Any((x) => x.VideoId == item.Key))
                {
                    addNewStreamVideo.TryRemove(item);
                    continue;
                }

                dbSet.Add(new T
                {
                    ChannelId = item.Value.ChannelId,
                    ChannelTitle = item.Value.ChannelTitle,
                    VideoId = item.Value.VideoId,
                    VideoTitle = item.Value.VideoTitle,
                    ScheduledStartTime = item.Value.ScheduledStartTime,
                    ChannelType = item.Value.ChannelType,
                    IsPrivate = item.Value.IsPrivate
                });
                pending.Add(item);
            }

            int saved = 0;
            if (pending.Count > 0)
            {
                try
                {
                    saved = db.SaveChanges();
                }
                catch (Exception ex)
                {
                    // 沒寫進去就不能移除暫存；清掉追蹤中的 entity，免得下一個類型跟著存檔失敗。
                    db.ChangeTracker.Clear();
                    Log.Error(ex.Demystify(), $"Save{logName}Video: {string.Join(", ", pending.Select((x) => x.Key))}");
                    return saved;
                }

                // 只移除這次寫入的那幾筆，避免蓋掉同一部影片較新的暫存資料。
                foreach (var item in pending)
                    addNewStreamVideo.TryRemove(item);
            }

            Log.Info($"{logName} 資料庫已儲存：{saved} 筆");
            return saved;
        }

        /// <summary>從頻道頁 HTML 取出 ytInitialData 的 JSON 字串；三種格式都找不到時回傳 null。</summary>
        internal static string ExtractYtInitialData(string html)
        {
            if (string.IsNullOrEmpty(html))
                return null;

            // 同一頁 YouTube 會隨機回不同版本（2026-09 實測 30 次有 1 次是 <script id="yt-initial-data"> 的 JSON 版），
            // 只認一種格式就會偶發「regex 未命中」。
            foreach (var regex in new[] { NewYtInitialDataRegex(), JsonScriptYtInitialDataRegex(), OldYtInitialDataRegex() })
            {
                var match = regex.Match(html);
                if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
                    return match.Groups[1].Value;
            }

            return null;
        }

        [GeneratedRegex("window\\[\"ytInitialData\"\\] = (.*);")]
        private static partial Regex OldYtInitialDataRegex();

        [GeneratedRegex(">var ytInitialData = (.*?);</script>")]
        private static partial Regex NewYtInitialDataRegex();

        [GeneratedRegex("<script[^>]*\\bid=\"yt-initial-data\"[^>]*>(.*?)</script>")]
        private static partial Regex JsonScriptYtInitialDataRegex();
    }
}
