namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    internal static class YoutubeReminderPolicy
    {
        private static readonly TimeSpan MaxReminderAdvance = TimeSpan.FromDays(14);
        private static readonly TimeSpan ReminderAdvance = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan StartTimeGrace = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan MinTimerDelay = TimeSpan.FromSeconds(1);

        /// <summary>提醒 Timer 的延遲；超過 14 天回傳 null 不排程，已到提醒時間回傳 0 立即執行。</summary>
        internal static TimeSpan? GetReminderDelay(DateTime scheduledStart, DateTime now)
        {
            if (scheduledStart > now + MaxReminderAdvance)
                return null;

            TimeSpan delay = scheduledStart - ReminderAdvance - now;
            if (delay <= TimeSpan.Zero)
                return TimeSpan.Zero;

            return delay < MinTimerDelay ? MinTimerDelay : delay;
        }

        internal static bool IsDue(DateTime scheduledStart, DateTime now)
            => scheduledStart - StartTimeGrace < now;

        /// <summary>
        /// 到點提醒與批次複查共用的判斷。先看實際開台／關台時間，再看排程時間有沒有變：
        /// 已結束不補通知；已開台直接走開台；沒有排程時間就保留原提醒，不提前發開台通知。
        /// </summary>
        internal static YoutubeReminderAction Decide(YoutubeReminderFacts facts)
        {
            if (!facts.ApiVideoFound)
                return YoutubeReminderAction.PublishDelete;

            // 已結束的直播不補開台通知，只把時間寫回去，避免重啟後又排一次未來提醒。
            if (facts.ActualEndTime.HasValue)
                return YoutubeReminderAction.Ended;

            if (facts.ActualStartTime.HasValue)
                return YoutubeReminderAction.StartStream;

            // 到點 timer 遇到有 liveStreamingDetails、API 卻沒給時間欄位：用已知排程當到點判斷。
            // 一般影片沒有 liveStreamingDetails，發布時間不能被當成開台；批次複查也不走這條。
            DateTime? scheduled = facts.ScheduledStartTime;
            if (scheduled is null && facts.HasLiveStreamingDetails && facts.IsReminderCallback)
                scheduled = facts.PreviousScheduledStartTime;

            if (scheduled is not { } start)
                return YoutubeReminderAction.KeepExisting;

            // 到點 timer 容忍 API 時間提早兩分鐘；批次只在預定前一分鐘才接手，避免搶先發開台通知。
            bool isDue = facts.IsReminderCallback
                ? IsDue(start, facts.Now)
                : start - ReminderAdvance <= facts.Now;

            if (start == facts.PreviousScheduledStartTime)
                return isDue ? YoutubeReminderAction.StartStream : YoutubeReminderAction.KeepExisting;

            // 改到過去或已經到點：不發時間變更，跟到點提醒走同一條開台流程。
            return isDue ? YoutubeReminderAction.StartStream : YoutubeReminderAction.PublishChange;
        }
    }

    internal readonly record struct YoutubeReminderFacts(
        bool ApiVideoFound,
        /// <summary>API 有回傳 liveStreamingDetails：到點時才允許用已知排程當 fallback。</summary>
        bool HasLiveStreamingDetails,
        DateTime? ScheduledStartTime,
        DateTime? ActualStartTime,
        DateTime? ActualEndTime,
        DateTime PreviousScheduledStartTime,
        DateTime Now,
        /// <summary>true = 到點 timer；false = 批次複查。兩者的「到點」門檻不同。</summary>
        bool IsReminderCallback);

    internal enum YoutubeReminderAction
    {
        /// <summary>沒有開台證據、排程也沒變：保留原提醒。</summary>
        KeepExisting,
        /// <summary>API 查無影片：發布刪除通知並清掉這場直播的狀態。</summary>
        PublishDelete,
        /// <summary>已開台（含提早開台）：走錄影委派或開台通知。</summary>
        StartStream,
        /// <summary>已結束：把實際時間寫回去後移除提醒，不補發開台通知。</summary>
        Ended,
        /// <summary>改期且新時間還沒到：發布時間變更通知並重排提醒（超過 14 天由 ReScheduleReminder 日後補排）。</summary>
        PublishChange,
    }
}
