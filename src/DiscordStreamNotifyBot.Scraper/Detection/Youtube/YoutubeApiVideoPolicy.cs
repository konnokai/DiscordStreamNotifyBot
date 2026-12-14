namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    internal static class YoutubeApiVideoPolicy
    {
        internal static YoutubeApiVideoDecision Classify(YoutubeApiVideoFacts facts)
        {
            if (!facts.HasLiveStreamingDetails)
            {
                // 已經標成 upcoming／live 卻還沒帶 liveStreamingDetails：資料還沒到齊。
                // 這時當一般影片寫入已知，之後真正的排程與開台都會被當成「已知」而漏掉。
                if (facts.LiveBroadcastContent is "upcoming" or "live")
                    return new YoutubeApiVideoDecision(YoutubeApiVideoAction.Ignore, null);

                return facts.IsFifteenSecondUpload && facts.CommentsDisabled
                    ? new YoutubeApiVideoDecision(YoutubeApiVideoAction.IgnoreFakePost, null)
                    : new YoutubeApiVideoDecision(YoutubeApiVideoAction.NewVideo, facts.PublishedAt);
            }

            if (facts.ActualStartTime.HasValue)
                return new YoutubeApiVideoDecision(YoutubeApiVideoAction.Started, facts.ActualStartTime);
            if (facts.ScheduledStartTime.HasValue)
                return new YoutubeApiVideoDecision(YoutubeApiVideoAction.Scheduled, facts.ScheduledStartTime);
            if (facts.HasActiveLiveChat)
                return new YoutubeApiVideoDecision(YoutubeApiVideoAction.ActiveChatOnly, facts.PublishedAt);

            return new YoutubeApiVideoDecision(YoutubeApiVideoAction.Ignore, null);
        }
    }

    internal readonly record struct YoutubeApiVideoFacts(
        bool HasLiveStreamingDetails,
        DateTime PublishedAt,
        DateTime? ActualStartTime,
        DateTime? ScheduledStartTime,
        bool HasActiveLiveChat,
        bool IsFifteenSecondUpload,
        bool CommentsDisabled,
        /// <summary><c>snippet.liveBroadcastContent</c>：分辨還沒帶時間欄位的待機室。</summary>
        string LiveBroadcastContent);

    internal readonly record struct YoutubeApiVideoDecision(
        YoutubeApiVideoAction Action,
        DateTime? EventTime);

    internal enum YoutubeApiVideoAction
    {
        Ignore,
        IgnoreFakePost,
        NewVideo,
        Started,
        Scheduled,
        ActiveChatOnly,
    }
}
