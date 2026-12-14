using DiscordStreamNotifyBot.DataBase;
using DiscordStreamNotifyBot.Shared.Messages;
using Google;
using System.Collections.Concurrent;
using Bot = DiscordStreamNotifyBot.Shared.BotState;
using TableVideo = DiscordStreamNotifyBot.DataBase.Table.Video;
using YTApiVideo = Google.Apis.YouTube.v3.Data.Video;

namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    public partial class YoutubeDetectionService
    {
        private static readonly TimeSpan ReminderRetryDelay = TimeSpan.FromMinutes(1);

        private void StartReminder(TableVideo streamVideo, TableVideo.YTChannelType channelType)
        {
            if (YoutubeReminderPolicy.GetReminderDelay(streamVideo.ScheduledStartTime, DateTime.Now) is not { } dueTime)
                return;

            try
            {
                var reminder = new ReminderItem
                {
                    StreamVideo = streamVideo,
                    ChannelType = channelType,
                };
                var remT = new Timer(TimerCallbackWrapper, reminder, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                reminder.Timer = remT;

                if (!Reminders.TryAdd(streamVideo.VideoId, reminder))
                {
                    remT.Dispose();
                    return;
                }

                // dueTime 由 GetReminderDelay 限制在 0 ~ 14 天，不會超出 Timer 範圍
                remT.Change(dueTime, Timeout.InfiniteTimeSpan);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"StartReminder: {streamVideo.VideoTitle} - {streamVideo.ScheduledStartTime}");
                throw;
            }
        }

        /// <summary>Timer 的 state 一律是 <see cref="ReminderItem"/>；<see cref="ReminderTimerActionAsync"/> 內部已攔截例外。</summary>
        private void TimerCallbackWrapper(object state)
        {
            var owner = (ReminderItem)state;
            _ = ReminderTimerActionAsync(owner.StreamVideo, owner);
        }

        /// <summary>
        /// 執行到點提醒；回傳 false 代表通知發布失敗或處理中發生例外，呼叫端可據此保留補償狀態。
        /// </summary>
        /// <param name="prefetched">呼叫端剛查到的影片資料，有值就不再查一次 API。</param>
        private async Task<bool> ReminderTimerActionAsync(TableVideo streamVideo, ReminderItem owner = null,
            YTApiVideo prefetched = null)
        {
            using var db = _dbService.GetDbContext();

            try
            {
                YTApiVideo videoResult;
                bool isDeleted = false;
                if (prefetched != null)
                    videoResult = prefetched;
                else
                    (videoResult, isDeleted) = await TryGetVideoResult(streamVideo);

                if (videoResult == null && !isDeleted)
                {
                    ScheduleReminderRetry(streamVideo, owner);
                    return true;
                }

                string scheduledStartTimeRaw = videoResult?.LiveStreamingDetails?.ScheduledStartTimeRaw;
                DateTime? actualStart = ParseApiTime(videoResult?.LiveStreamingDetails?.ActualStartTimeRaw);
                DateTime? actualEnd = ParseApiTime(videoResult?.LiveStreamingDetails?.ActualEndTimeRaw);
                DateTime? startTime = null;
                if (!string.IsNullOrEmpty(scheduledStartTimeRaw))
                {
                    if (!DateTime.TryParse(scheduledStartTimeRaw, out var parsedStartTime))
                    {
                        Log.Error($"無法解析影片開始時間：{streamVideo.VideoId} / {scheduledStartTimeRaw}");
                        ScheduleReminderRetry(streamVideo, owner);
                        return true;
                    }

                    startTime = parsedStartTime;
                }

                var action = YoutubeReminderPolicy.Decide(new YoutubeReminderFacts(
                    videoResult != null,
                    videoResult?.LiveStreamingDetails != null,
                    startTime,
                    actualStart,
                    actualEnd,
                    streamVideo.ScheduledStartTime,
                    DateTime.Now,
                    IsReminderCallback: true));

                return await ApplyReminderActionAsync(action, streamVideo, videoResult, startTime, owner, db)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"ReminderAction: {streamVideo.VideoId}");
                return false;
            }
        }

        /// <summary>
        /// 到點提醒與批次複查共用的處置：先原子取走自己那筆提醒，再依 <see cref="YoutubeReminderAction"/> 執行。
        /// 提醒被其他流程先取走時直接結束，不重複通知。
        /// </summary>
        private async Task<bool> ApplyReminderActionAsync(YoutubeReminderAction action, TableVideo streamVideo,
            YTApiVideo videoResult, DateTime? scheduledStart, ReminderItem owner, MainDbContext db)
        {
            if (action == YoutubeReminderAction.KeepExisting)
                return true;

            if (!TryClaimReminderAction(streamVideo, owner))
                return true;

            switch (action)
            {
                case YoutubeReminderAction.PublishDelete:
                    Log.Warn($"影片已刪除：{streamVideo.VideoId}");
                    // 共用刪除流程：還沒落庫的暫存、已完成的 claim 與私有標記一起處理。
                    await HandleDeletedVideoAsync(streamVideo.VideoId).ConfigureAwait(false);
                    return true;

                case YoutubeReminderAction.Ended:
                    // 已結束不補開台通知，只把實際時間寫回去，重啟後才不會又排一次未來提醒。
                    SaveStartedVideo(streamVideo, videoResult, db);
                    Log.Info($"直播已結束，略過開台通知：{streamVideo.VideoId}");
                    return true;

                case YoutubeReminderAction.StartStream:
                    // 改期至過去時，先把新的排程時間寫進後續存檔，才不會重啟後又用舊時間排提醒。
                    if (scheduledStart is { } scheduled)
                        streamVideo.ScheduledStartTime = scheduled;
                    return await HandleStreamStartAsync(streamVideo, videoResult, db).ConfigureAwait(false);

                case YoutubeReminderAction.PublishChange:
                    return await HandleStreamTimeChangedAsync(streamVideo, videoResult, db, scheduledStart.Value)
                        .ConfigureAwait(false);

                default:
                    return true;
            }
        }

        private async Task<(YTApiVideo Video, bool IsDeleted)> TryGetVideoResult(TableVideo streamVideo)
        {
            try
            {
                var videoResult = await GetVideoAsync(streamVideo.VideoId);
                if (videoResult == null)
                {
                    Log.Info($"{streamVideo.VideoId} 待機室已刪除");
                    return (null, true);
                }
                return (videoResult, false);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"ReminderTimerAction-CheckVideoExist");
                return (null, false);
            }
        }

        /// <summary>
        /// 把實際開台時間與標題寫回資料庫或暫存。提早開台、或結束後資料庫還留著未來的舊排程時間，
        /// 不覆寫的話重啟後 <see cref="ReScheduleReminder"/> 會再排一次提醒。
        /// </summary>
        private void SaveStartedVideo(TableVideo streamVideo, YTApiVideo videoResult, MainDbContext db)
        {
            streamVideo.VideoTitle = videoResult.Snippet.Title;
            streamVideo.ScheduledStartTime = ParseApiTime(videoResult.LiveStreamingDetails?.ActualStartTimeRaw)
                ?? ParseApiTime(videoResult.LiveStreamingDetails?.ActualEndTimeRaw)
                ?? streamVideo.ScheduledStartTime;

            try
            {
                SaveStreamVideoChange(db, GetDbVideoByType(db, streamVideo), streamVideo, (x) =>
                {
                    x.VideoTitle = streamVideo.VideoTitle;
                    x.ScheduledStartTime = streamVideo.ScheduledStartTime;
                }, "開台時間");
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"({streamVideo.ChannelType}) 開台時間儲存失敗：{streamVideo.VideoId}");
            }
        }

        private async Task<bool> HandleStreamStartAsync(
            TableVideo streamVideo,
            YTApiVideo videoResult,
            MainDbContext db)
        {
            bool isRecord = false;
            SaveStartedVideo(streamVideo, videoResult, db);

#if RELEASE
            try
            {
                if (CanRecord(streamVideo))
                {
                    if (Bot.Redis != null)
                    {
                        if (await Bot.RedisSub.PublishAsync(new RedisChannel("youtube.record", RedisChannel.PatternMode.Literal), streamVideo.VideoId) != 0)
                        {
                            Log.Info($"已發送 YouTube 錄影請求：{streamVideo.VideoId}");
                            isRecord = true;
                        }
                        else
                        {
                            Log.Warn($"Redis Sub 頻道不存在，請開啟錄影工具：{streamVideo.VideoId}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error($"ReminderTimerAction-Record: {streamVideo.VideoId}\n{ex}");
            }
#endif

            await PublishBannerAsync(streamVideo.ChannelId, streamVideo.VideoId);

            if (isRecord)
                return true;

            return await PublishYoutubeNotificationAsync(streamVideo, YoutubeNoticeType.Start).ConfigureAwait(false);
        }

        private async Task<bool> HandleStreamTimeChangedAsync(
            TableVideo streamVideo,
            YTApiVideo videoResult,
            MainDbContext db,
            DateTime startTime)
        {
            var previousScheduledStartTime = streamVideo.ScheduledStartTime;
            Log.Info($"直播時間已變更 {streamVideo.ChannelTitle} - {streamVideo.VideoTitle}：{previousScheduledStartTime:O} -> {startTime:O}");

            streamVideo.ScheduledStartTime = startTime;
            var video = GetDbVideoByType(db, streamVideo);
            try
            {
                SaveStreamVideoChange(db, video, streamVideo, (x) => x.ScheduledStartTime = streamVideo.ScheduledStartTime, "直播時間");
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"({streamVideo.ChannelType}) 直播時間變更儲存失敗：{streamVideo.VideoId}");
            }

            bool published = await PublishYoutubeNotificationAsync(streamVideo, YoutubeNoticeType.ChangeTime,
                previousScheduledStartTime: previousScheduledStartTime).ConfigureAwait(false);

            StartReminder(streamVideo, streamVideo.ChannelType);
            return published;
        }

        /// <summary>
        /// 沒有 owner（排程直接呼叫）時，只有尚無提醒才可執行；有 owner 時必須能原子取走自己那筆提醒，
        /// 過期的 callback 不能搶走較新的替換提醒。
        /// </summary>
        private bool TryClaimReminderAction(TableVideo streamVideo, ReminderItem owner)
            => owner == null
                ? !Reminders.ContainsKey(streamVideo.VideoId)
                : RemoveReminder(streamVideo.VideoId, streamVideo, owner);

        private bool RemoveReminder(
            string videoId,
            TableVideo expectedStreamVideo = null,
            ReminderItem expectedReminder = null)
        {
            if (!TryTakeReminder(Reminders, videoId, expectedStreamVideo, expectedReminder, out var reminder))
                return false;

            reminder.Timer?.Change(Timeout.Infinite, Timeout.Infinite);
            reminder.Timer?.Dispose();
            return true;
        }

        private void ScheduleReminderRetry(TableVideo streamVideo, ReminderItem owner)
        {
            if (Reminders.TryGetValue(streamVideo.VideoId, out var current))
            {
                lock (current)
                {
                    if (!Reminders.TryGetValue(streamVideo.VideoId, out var latest) || !ReferenceEquals(latest, current))
                        return;
                    if (!ReferenceEquals(current.StreamVideo, streamVideo) ||
                        (owner != null && !ReferenceEquals(current, owner)))
                        return;

                    Volatile.Write(ref current.RetryPending, 1);
                    current.Timer.Change(ReminderRetryDelay, Timeout.InfiniteTimeSpan);
                }
                return;
            }

            if (owner != null)
                return;

            var reminder = new ReminderItem
            {
                StreamVideo = streamVideo,
                ChannelType = streamVideo.ChannelType,
                RetryPending = 1,
            };
            var timer = new Timer(TimerCallbackWrapper, reminder, ReminderRetryDelay, Timeout.InfiniteTimeSpan);
            reminder.Timer = timer;
            if (!Reminders.TryAdd(streamVideo.VideoId, reminder))
            {
                timer.Change(Timeout.Infinite, Timeout.Infinite);
                timer.Dispose();
            }
        }

        internal static bool TryTakeReminder(
            ConcurrentDictionary<string, ReminderItem> reminders,
            string videoId,
            TableVideo expectedStreamVideo,
            ReminderItem expectedReminder,
            out ReminderItem reminder)
        {
            reminder = null;
            if (!reminders.TryGetValue(videoId, out var current))
                return false;
            lock (current)
            {
                if (!reminders.TryGetValue(videoId, out var latest) || !ReferenceEquals(latest, current))
                    return false;
                if (expectedStreamVideo != null && !ReferenceEquals(current.StreamVideo, expectedStreamVideo))
                    return false;
                if (expectedReminder != null && !ReferenceEquals(current, expectedReminder))
                    return false;
                if (!reminders.TryRemove(new KeyValuePair<string, ReminderItem>(videoId, current)))
                    return false;
            }

            reminder = current;
            return true;
        }

        /// <summary>
        /// 把影片變更寫回資料庫；還沒寫入資料庫的影片改替換 <see cref="addNewStreamVideo"/> 裡的那筆，兩邊都找不到才記錄錯誤。
        /// </summary>
        /// <param name="persistedVideo">呼叫端以 <see cref="GetDbVideoByType"/> 取得的資料庫資料，可為 null。</param>
        /// <param name="applyChange">要套用到資料庫資料上的變更。</param>
        /// <param name="changeName">log 用的變更名稱，例如「直播標題」。</param>
        private static void SaveStreamVideoChange(MainDbContext db, TableVideo persistedVideo, TableVideo streamVideo,
            Action<TableVideo> applyChange, string changeName)
        {
            if (persistedVideo != null)
            {
                applyChange(persistedVideo);
                db.UpdateAndSave(persistedVideo);
            }
            else if (addNewStreamVideo.ContainsKey(streamVideo.VideoId))
            {
                addNewStreamVideo[streamVideo.VideoId] = streamVideo;
            }
            else
            {
                Log.Error($"({streamVideo.ChannelType}) {changeName}變更儲存失敗，找不到資料：{streamVideo.VideoId}");
            }
        }

        private TableVideo GetDbVideoByType(MainDbContext db, TableVideo streamVideo)
        {
            return streamVideo.ChannelType switch
            {
                TableVideo.YTChannelType.Holo => db.HoloVideos.FirstOrDefault((x) => x.VideoId == streamVideo.VideoId),
                TableVideo.YTChannelType.Nijisanji => db.NijisanjiVideos.FirstOrDefault((x) => x.VideoId == streamVideo.VideoId),
                TableVideo.YTChannelType.Other => db.OtherVideos.FirstOrDefault((x) => x.VideoId == streamVideo.VideoId),
                TableVideo.YTChannelType.NonApproved => db.NonApprovedVideos.FirstOrDefault((x) => x.VideoId == streamVideo.VideoId),
                _ => null
            };
        }

        public async Task<bool> GetCommentThreadsIsDisabledAsync(string videoId)
        {
            // API 例外一律在這裡轉成結果，不需要重試
            var listComment = YouTubeService.CommentThreads.List("id");
            listComment.VideoId = videoId;

            try
            {
                await listComment.ExecuteAsync().ConfigureAwait(false);
                return false;
            }
            catch (GoogleApiException apiEx) when (apiEx.HttpStatusCode == System.Net.HttpStatusCode.Forbidden
                && (apiEx.Error?.Errors?.Any((x) => x.Reason == "commentsDisabled") ?? false))
            {
                // 明確停用留言。
                return true;
            }
            catch (GoogleApiException apiEx) when (apiEx.HttpStatusCode == System.Net.HttpStatusCode.BadRequest)
            {
                // 會員貼文之類的內容，CommentThreads.list 會直接回 400（372dfca 起保留這個判定）。
                // 只有 15 秒影片才會走到這裡，一般影片不受影響。
                return true;
            }
            catch (Exception ex)
            {
                // 逾時、額度或其他 403 都不代表留言停用，寧可當一般影片通知，也不要吃掉 15 秒的正常片。
                Log.Error(ex.Demystify(), $"GetCommentThreadsIsDisabledAsync: {videoId} 查詢失敗，當作留言正常");
                return false;
            }
        }
    }
}
