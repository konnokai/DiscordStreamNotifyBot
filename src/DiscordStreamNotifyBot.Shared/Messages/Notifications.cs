namespace DiscordStreamNotifyBot.Shared.Messages
{
    /// <summary>
    /// Redis Streams 通知匯流排（<c>bot:notify</c>）的訊息 <c>type</c> 欄位值（計畫 §4.1）。
    /// <para>
    /// 註：會限身分組的<b>逐使用者驗證</b>（member role 檢查）<b>不走匯流排</b> —— 經 shard 守衛後天然按 shard 分區
    /// （各 shard 只檢查自己持有伺服器的成員，OAuth quota 自動分攤），role 操作為 REST 不綁 gateway。
    /// 但「會限影片探索」由 Scraper 偵測，並透過 <see cref="YoutubeMemberVideoLogNotification"/>
    /// 將結果寫入對應的紀錄頻道（<see cref="YoutubeMemberVideoLog"/>）。
    /// </para>
    /// </summary>
    public static class NotifyType
    {
        public const string Youtube = "youtube";
        public const string Twitch = "twitch";
        public const string Twitcasting = "twitcasting";
        public const string Chzzk = "chzzk";
        public const string Banner = "banner";
        public const string YoutubeMemberVideoLog = "youtube_member_video_log";

        /// <summary>
        /// TwitCasting 爬蟲自動移除私訊：payload 為 <see cref="TwitcastingSpiderRemovedNotification"/>。
        /// Scraper 在 Webhook 註冊回 404 後刪除爬蟲，Notifier 只在 shard 0 私訊 Bot 擁有者。
        /// </summary>
        public const string TwitcastingSpiderRemoved = "twitcasting_spider_removed";

        /// <summary>
        /// 存檔轉移私訊：payload 沿用 <see cref="YoutubeNotification"/>（會限為 End + IsMemberOnly，私人存檔為 Delete + IsUnarchived）。
        /// 跟一般 YouTube 通知分開，因為伺服器的關台通知可能已先發過，私訊仍要送。
        /// </summary>
        public const string YoutubeArchiveOwner = "youtube_archive_owner";

        /// <summary>
        /// yt-dlp 格式失效私訊：payload 為 <see cref="YoutubeYtDlpErrorNotification"/>。
        /// Scraper 收到錄影工具的 <c>youtube.ytdlp.error</c> 後轉發，Notifier 只在 shard 0 私訊 Bot 擁有者。
        /// </summary>
        public const string YoutubeYtDlpError = "youtube_ytdlp_error";

        /// <summary>
        /// YouTube WebSub 訂閱健康檢查結果：payload 為 <see cref="YoutubeWebSubHealthNotification"/>。
        /// Scraper 每日檢查 Hub 訂閱狀態後發布，Notifier 只在 shard 0 私訊 Bot 擁有者。
        /// payload 的複查連結含 HMAC secret，只能出現在 owner 私訊，不得寫入 log。
        /// </summary>
        public const string YoutubeWebSubHealth = "youtube_websub_health";
    }

    /// <summary>
    /// YouTube 通知事件的「通知類型」線路列舉。與 UI 用的 <c>YoutubeStreamService.NoticeType</c>
    /// （帶 Discord <c>[ChoiceDisplay]</c>）分離，僅作跨層傳遞契約，成員順序須對應。
    /// </summary>
    public enum YoutubeNoticeType
    {
        NewStream,
        NewVideo,
        Start,
        End,
        ChangeTime,
        Delete
    }

    /// <summary>
    /// 跨層 YouTube 通知事件（scraper 偵測 → notifier 重建 embed 發送，計畫 §4.1）。
    /// 以結構化資料傳遞，不序列化 Embed 物件。
    /// </summary>
    public class YoutubeNotification
    {
        public YoutubeNoticeType NoticeType { get; set; }
        public string VideoId { get; set; }
        public string ChannelId { get; set; }
        public string ChannelTitle { get; set; }
        public string VideoTitle { get; set; }
        public DateTime ScheduledStartTime { get; set; }
        public DateTime? PreviousScheduledStartTime { get; set; }
        public DateTime? ActualStartTime { get; set; }
        public DateTime? ActualEndTime { get; set; }
        public bool IsMemberOnly { get; set; }
        public bool IsUnarchived { get; set; }
        public DataBase.Table.Video.YTChannelType ChannelType { get; set; }
    }

    /// <summary>
    /// Twitch 通知事件的「通知類型」線路列舉。與 UI 用的 <c>TwitchService.NoticeType</c>
    /// （帶 Discord <c>[ChoiceDisplay]</c>）分離，僅作跨層傳遞契約，成員順序須對應。
    /// </summary>
    public enum TwitchNoticeType
    {
        StartStream,
        EndStream,
        ChangeStreamData
    }

    /// <summary>
    /// 跨層 Twitch 通知事件。Profile/Offline 圖片不入 DTO，由消費端自 DB（TwitchSpider）查詢。
    /// </summary>
    public class TwitchNotification
    {
        public TwitchNoticeType NoticeType { get; set; }
        public string UserId { get; set; }

        /// <summary>
        /// Twitch 直播場次 id（全域唯一）。StartStream/EndStream 帶入，供消費端以「場次」為單位去重
        /// （避免同一實況主 5 分鐘內的新場次被舊場次的去重鍵誤擋）。ChangeStreamData 不帶＝該類型不去重。
        /// </summary>
        public string StreamId { get; set; }

        public string UserLogin { get; set; }
        public string UserName { get; set; }

        /// <summary>直播標題（StartStream 必有；EndStream 可為 null＝Redis/VOD 皆無資料）。</summary>
        public string StreamTitle { get; set; }

        /// <summary>分類（StartStream 用）。</summary>
        public string GameName { get; set; }

        /// <summary>預覽圖（StartStream 用）。</summary>
        public string ThumbnailUrl { get; set; }

        /// <summary>開台時間 UTC（StartStream 必有；EndStream 可為 null＝無法計算直播時長）。</summary>
        public DateTime? StreamStartAt { get; set; }

        /// <summary>關台時間（EndStream 用，已扣除去抖動時間）。</summary>
        public DateTime? StreamEndAt { get; set; }

        /// <summary>是否已發送錄影請求（StartStream 用；錄影副作用在偵測端完成）。</summary>
        public bool IsRecord { get; set; }

        /// <summary>語言中立的最多觀看 Clip 清單（EndStream 用）。</summary>
        public List<TwitchClipInfo> Clips { get; set; }

        /// <summary>語言中立的直播資料更新清單（ChangeStreamData 用，去抖動後合併）。</summary>
        public List<TwitchChannelUpdateInfo> Updates { get; set; }
    }

    public class TwitchClipInfo
    {
        public string Title { get; set; }
        public string Url { get; set; }
        public string CreatorName { get; set; }
        public int ViewCount { get; set; }
    }

    public class TwitchChannelUpdateInfo
    {
        public long ElapsedSeconds { get; set; }
        public string OldTitle { get; set; }
        public string NewTitle { get; set; }
        public string OldCategory { get; set; }
        public string NewCategory { get; set; }
    }

    /// <summary>
    /// CHZZK 通知事件的「通知類型」線路列舉。與 UI 用的 <c>ChzzkService.NoticeType</c>
    /// （帶 Discord <c>[ChoiceDisplay]</c>）分離，僅作跨層傳遞契約，成員順序須對應。
    /// </summary>
    public enum ChzzkNoticeType
    {
        StartStream,
        EndStream
    }

    /// <summary>
    /// 跨層 CHZZK 通知事件（計畫 §7）。原始時間字串（KST，不帶 offset）供識別與診斷，
    /// 另帶偵測端轉換後的 UTC 時間供消費端直接顯示；無法解析的欄位為 null，不得捏造。
    /// </summary>
    public class ChzzkNotification
    {
        public ChzzkNoticeType NoticeType { get; set; }
        public string ChannelId { get; set; }
        public string ChannelName { get; set; }
        public string ChannelImageUrl { get; set; }

        /// <summary>場次鍵：<c>channelId + ":" + 正規化 openDate</c>（如 <c>20260915_124110</c>）；消費端以此去重。</summary>
        public string StreamKey { get; set; }

        /// <summary>API 原始開台時間字串。</summary>
        public string OpenDate { get; set; }

        /// <summary>API 回報的關台時間原始字串；確認前或未提供時為 null。</summary>
        public string CloseDate { get; set; }

        /// <summary>轉換後的開台時間（UTC）；顯示用。</summary>
        public DateTime? StreamStartAt { get; set; }

        /// <summary>轉換後的關台時間（UTC）；未確認或無法解析時為 null。</summary>
        public DateTime? StreamEndAt { get; set; }

        public string StreamTitle { get; set; }
        public string Category { get; set; }
    }

    /// <summary>跨層 TwitCasting 開台通知事件（欄位對應 DataBase.Table.TwitcastingStream）。</summary>
    public class TwitcastingNotification
    {
        public string ChannelId { get; set; }
        public string ChannelTitle { get; set; }
        public int StreamId { get; set; }
        public string StreamTitle { get; set; }
        public string StreamSubTitle { get; set; }
        public string Category { get; set; }
        public string ThumbnailUrl { get; set; }
        public DateTime StreamStartAt { get; set; }
        public bool IsPrivate { get; set; }
        public bool IsRecord { get; set; }
    }

    /// <summary>
    /// 跨層：TwitCasting 直播頻道已不存在，Scraper 自動移除爬蟲後通知 Bot 擁有者。
    /// </summary>
    public class TwitcastingSpiderRemovedNotification
    {
        /// <summary>TwitCasting 使用者 Id（twitcasting_spider.channel_id）。</summary>
        public string UserId { get; set; }

        /// <summary>TwitCasting screen_id（使用者可能已改名，僅供顯示連結）。</summary>
        public string ScreenId { get; set; }

        public string ChannelTitle { get; set; }

        /// <summary>爬蟲擁有者清單；0 代表 Bot 擁有者。同一 ChannelId 可能因 screen_id 變更而有多筆。</summary>
        public List<ulong> GuildIds { get; set; } = new();
    }

    /// <summary>跨層伺服器橫幅變更事件（開台時換 banner，需 notifier 端 GetGuild）。</summary>
    public class BannerChangeNotification
    {
        public string ChannelId { get; set; }
        public string VideoId { get; set; }
    }

    /// <summary>
    /// 跨層：Scraper 探索會限影片後，通知 Notifier 將結果寫入對應紀錄頻道的事件。
    /// Notifier 消費後依 shard 守衛發送，對應原 <c>YoutubeMemberService.SendMsgToLogChannelAsync</c> 的參數。
    /// </summary>
    public class YoutubeMemberVideoLogNotification
    {
        /// <summary>會限頻道 Id（= SendMsgToLogChannelAsync 的 checkChannelId，用來反查各 guild 的 log channel）。</summary>
        public string CheckChannelId { get; set; }

        /// <summary>由 Notifier 依 guild locale 排版的穩定訊息代碼。</summary>
        public string MessageCode { get; set; }

        /// <summary>訊息代碼的語言中立參數；不包含 locale。</summary>
        public string[] MessageArguments { get; set; }

        /// <summary>送出後是否移除該會限頻道設定（沿用 SendMsgToLogChannelAsync 語意，各 shard 依守衛刪自己的）。</summary>
        public bool IsNeedRemove { get; set; } = true;

        /// <summary>是否同時私訊 guild owner（沿用 SendMsgToLogChannelAsync 語意）。</summary>
        public bool IsNeedSendToOwner { get; set; } = true;

        /// <summary>非空時，Notifier shard 0 額外私訊 Bot 擁有者（ApplicatonOwner）此診斷訊息。</summary>
        public string BotOwnerMessage { get; set; }
    }

    /// <summary>
    /// 跨層：錄影工具回報 yt-dlp 找不到可下載的影音格式，Scraper 轉發後由 Notifier 私訊 Bot 擁有者。
    /// 全域 24 小時只送一次（Scraper publish 時就占用額度），訊息只用於維運排查。
    /// </summary>
    public class YoutubeYtDlpErrorNotification
    {
        public string VideoId { get; set; }
        public string ChannelTitle { get; set; }
        public string VideoTitle { get; set; }

        /// <summary>yt-dlp 的原始錯誤行，最多 500 字。</summary>
        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// 跨層：Scraper 健康檢查後彙整的結果，由 Notifier shard 0 私訊 Bot 擁有者。
    /// 有異常、解析失敗、抓取失敗、提前停止或手動觸發時才發布；每日排程全部正常的一輪不送這則訊息。
    /// </summary>
    public class YoutubeWebSubHealthNotification
    {
        /// <summary>本輪檢查開始時間（UTC）。</summary>
        public DateTime CheckedAtUtc { get; set; }

        /// <summary>觸發來源："每日排程" 或 "手動觸發"。</summary>
        public string Source { get; set; }

        /// <summary>本輪實際檢查的頻道數（提前停止時為已檢查數，未滿總數）。</summary>
        public int TotalChecked { get; set; }

        /// <summary>Hub 頁面解析失敗的頻道數；代表頁面格式可能已變，須修解析器，不是頻道異常。</summary>
        public int ParseFailedCount { get; set; }

        /// <summary>網路錯誤或其他非 200／400／404／429／503 回應的頻道數。</summary>
        public int FetchFailedCount { get; set; }

        /// <summary>本輪是否完整跑完；Hub 回 429／503、逾時連續失敗或程序關閉時為 false，通知中要註明停止原因。</summary>
        public bool IsCompleted { get; set; } = true;

        /// <summary>提前停止的原因（例：<c>Hub 回 HTTP 429</c>、<c>程序關閉</c>、<c>連續 10 次抓取失敗</c>）；完整跑完時為 null。</summary>
        public string StopReason { get; set; }

        public List<YoutubeWebSubHealthEntry> Entries { get; set; } = new();
    }

    /// <summary>
    /// 健康檢查的單一異常頻道。<see cref="CheckUrl"/> 含 HMAC secret，只能出現在 owner 私訊，絕對不可寫入 log。
    /// </summary>
    public class YoutubeWebSubHealthEntry
    {
        public string ChannelId { get; set; }
        public string ChannelTitle { get; set; }

        /// <summary>異常代碼：SharedService.Youtube.YoutubeWebSubHealthCode 的名稱。</summary>
        public string Code { get; set; }

        /// <summary>判定原因的繁體中文文字。</summary>
        public string Reason { get; set; }

        /// <summary>Hub 頁面上的 State；查詢本身失敗或無 secret 時為 null。</summary>
        public string State { get; set; }

        /// <summary>最後一次送件錯誤，格式為「時間 UTC (原因)」；沒有紀錄時為 null。</summary>
        public string LastDeliveryError { get; set; }

        /// <summary>最後一次成功送達時間（UTC）；無紀錄時為 null。</summary>
        public DateTime? ContentDeliveredUtc { get; set; }

        /// <summary>subscription-details 複查連結（含 HMAC secret）；無 secret 時為 null。</summary>
        public string CheckUrl { get; set; }
    }
}
