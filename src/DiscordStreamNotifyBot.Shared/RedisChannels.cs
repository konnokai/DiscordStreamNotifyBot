namespace DiscordStreamNotifyBot.Shared
{
    /// <summary>
    /// 集中管理 Redis Pub/Sub 頻道與控制平面鍵。
    /// <para>
    /// 錄影 IPC 頻道（<see cref="Youtube"/> / <see cref="Twitch"/> / <see cref="Twitcasting"/> / <see cref="Chzzk"/> / <see cref="Member"/>）
    /// 為與外部錄影工具 <c>YoutubeStreamRecord</c> 的既有契約，<b>不可單方面更改字串</b>。
    /// </para>
    /// <para>
    /// 控制平面鍵（<see cref="Cluster"/>）是為水平擴展新增的鍵（心跳 / leader 鎖 / shard 租約），詳見計畫 §4.2。
    /// </para>
    /// </summary>
    public static class RedisChannels
    {
        /// <summary>YouTube 錄影 IPC 頻道（與錄影工具共用契約）。</summary>
        public static class Youtube
        {
            public const string StartStream = "youtube.startstream";
            public const string EndStream = "youtube.endstream";
            public const string AddStream = "youtube.addstream";
            public const string DeleteStream = "youtube.deletestream";
            public const string Unarchived = "youtube.unarchived";
            public const string MemberOnly = "youtube.memberonly";
            /// <summary>錄影工具每日檢查發現錄完後才轉會限；只送擁有者私訊，不發直播結束通知。</summary>
            public const string MemberOnlyLate = "youtube.memberonly.late";
            /// <summary>錄影工具回報 yt-dlp 沒有可用的影音格式；Scraper 轉成匯流排事件，Notifier 私訊 Bot 擁有者。</summary>
            public const string YtDlpError = "youtube.ytdlp.error";
            public const string Record = "youtube.record";
            public const string Error429 = "youtube.429error";
            public const string Test = "youtube.test";

            public const string NewStream = "youtube.newstream";
            public const string ChangeStreamTime = "youtube.changestreamtime";
            public const string OtherStart = "youtube.otherStart";

            // PubSubHubbub（由後端轉發的 webhook）
            public const string PubSubCreateOrUpdate = "youtube.pubsub.CreateOrUpdate";
            public const string PubSubDeleted = "youtube.pubsub.Deleted";
            public const string PubSubNeedRegister = "youtube.pubsub.NeedRegister";

            /// <summary>owner 指令觸發 Scraper 重新註冊 WebSub（Bot 內部控制訊息）。</summary>
            public const string ControlSubscribePubSub = "youtube.control.subscribePubSub";

            /// <summary>
            /// <see cref="ControlSubscribePubSub"/> 的 payload 為此值時，照定期續訂的到期規則跑一輪；
            /// 其他值（含舊版送的空字串）維持強制重送全部頻道。
            /// </summary>
            public const string ControlSubscribePubSubDuePayload = "due";

            /// <summary>owner 指令觸發 Scraper 立即跑一輪 WebSub 健康檢查（Bot 內部控制訊息）。</summary>
            public const string ControlCheckWebSubHealth = "youtube.control.checkWebSubHealth";

            /// <summary>彩虹社成員頻道（<c>{affiliation}</c> 為所屬團體）。</summary>
            public const string NijisanjiLiverTemplate = "youtube.nijisanji.liver.{affiliation}";
        }

        /// <summary>
        /// YouTube WebSub（PubSubHubbub）與 Atom fallback 的共享鍵（與 Backend 共用契約）。
        /// <para>
        /// pending action 與 HMAC secret 位於 Redis logical database <see cref="DatabaseNumber"/>，
        /// 與 Backend 的 <c>RedisService</c> 相同；Atom validator 只是一次性快取，留在預設 database 0，
        /// 遺失只會造成下一輪重新下載完整 feed。
        /// </para>
        /// </summary>
        public static class YoutubeWebSub
        {
            /// <summary>pending action 與 HMAC secret 使用的 Redis logical database，需與 Backend 契約一致。</summary>
            public const int DatabaseNumber = 1;

            /// <summary>每頻道一筆的未完成訂閱要求（JSON，見計畫 §7.1）。</summary>
            public static string PendingKey(string channelId) => $"youtube:websub:pending:{channelId}";

            /// <summary>每頻道固定的 HMAC secret（沿用既有鍵名，切換版本時不讓既有訂閱失效）。</summary>
            public static string HmacSecretKey(string channelId) => $"youtube.pubsub.HMACSecret:{channelId}";

            /// <summary>
            /// 同一頻道送出 WebSub 要求的跨程序互斥鎖（Bot 專用協調鍵，不屬 Backend 共用契約）。
            /// Scraper 續訂與 Notifier 取消訂閱可能同時發生，程序內 semaphore 擋不住。
            /// </summary>
            public static string InFlightKey(string channelId) => $"youtube:websub:inflight:{channelId}";

            /// <summary>
            /// Bot 專用的健康檢查異常頻道集合（Redis SET，DB 0），成員為 ChannelId。
            /// Scraper 每輪檢查後覆寫（未完成時只追加），Atom fallback 把集合內的頻道一併補抓；26 小時 TTL 自動過期。
            /// 不屬於 Backend 共用契約。
            /// </summary>
            public const string DeliveryUnhealthyKey = "youtube:websub:delivery-unhealthy";

            public static string AtomEtagKey(string channelId) => $"youtube:atom:etag:{channelId}";

            public static string AtomLastModifiedKey(string channelId) => $"youtube:atom:last-modified:{channelId}";
        }

        /// <summary>Twitch IPC 頻道與設定鍵（與錄影工具 / 後端共用契約）。</summary>
        public static class Twitch
        {
            public const string Record = "twitch.record";
            public const string StreamOnline = "twitch:stream_online";
            public const string ChannelUpdate = "twitch:channel_update";
            public const string StreamOffline = "twitch:stream_offline";
            public const string AuthorizationChanged = "twitch:authorization_changed";
            public const string ReconcileRequested = "twitch:reconcile_requested";
            public const string WebhookSecret = "twitch:webhook_secret";

            public static string StreamData(string userId) => $"twitch:stream_data:{userId}";
            public static string StreamNotification(string streamId) => $"twitch:stream_notified:{streamId}";
        }

        /// <summary>TwitCasting IPC 頻道（與後端 / 錄影工具共用契約）。</summary>
        public static class Twitcasting
        {
            public const string PubSubStartLive = "twitcasting.pubsub.startlive";

            /// <summary>TwitCasting 錄影 IPC 頻道（與錄影工具共用契約）。</summary>
            public const string Record = "twitcasting.record";
        }

        /// <summary>CHZZK IPC 頻道（與錄影工具共用契約）。</summary>
        public static class Chzzk
        {
            /// <summary>CHZZK 錄影請求；payload 為 <see cref="Messages.ChzzkRecordRequest"/> 的 JSON。</summary>
            public const string Record = "chzzk.record";
        }

        /// <summary>YouTube 會限 OAuth Token IPC 頻道（與後端共用契約）。</summary>
        public static class Member
        {
            public const string RevokeToken = "member.revokeToken";
        }

        /// <summary>跨 shard 共享狀態鍵（計畫階段 5）。</summary>
        public static class SharedState
        {
            /// <summary>官方伺服器白名單（Redis SET，成員為 guildId）。取代原 OfficialList.json 檔案同步。</summary>
            public const string OfficialGuildList = "DiscordStreamBot:OfficialGuildList";

            /// <summary>各 shard 伺服器數（HASH，field = shardId）。狀態列彙總顯示用。</summary>
            public const string GuildCountHash = "cluster:stats:guild_count";

            /// <summary>各 shard 所屬伺服器的成員數（HASH，field = shardId）。狀態列彙總顯示用。</summary>
            public const string MemberCountHash = "cluster:stats:member_count";

            /// <summary>各 shard 持有的伺服器快照（HASH，field = shardId，value = JSON guild 清單）。跨 shard 讀取彙總用。</summary>
            public const string GuildSnapshotHash = "cluster:stats:guild_snapshot";
        }

        /// <summary>Notifier 控制平面頻道（指令觸發，廣播至所有 shard）。</summary>
        public static class Notifier
        {
            /// <summary>關閉所有 Notifier shard（廣播 <c>die</c> 指令；各 shard 收到後設 <c>Bot.IsDisconnect = true</c>）。</summary>
            public const string Shutdown = "notifier.control.shutdown";

            /// <summary>離開指定伺服器（payload = guildId；僅持有該伺服器的 shard 會實際離開）。</summary>
            public const string LeaveGuild = "notifier.control.leaveGuild";

            /// <summary>離開未設定通知的伺服器（payload = correlationId；各 shard 離開自己持有的伺服器，並回報數量）。</summary>
            public const string LeaveNoNotifyGuild = "notifier.control.leaveNoNotify";

            /// <summary>全伺服器訊息發送（payload = JSON SendAllPayload；各 shard 對自己持有的伺服器發送）。</summary>
            public const string SendMessageToAll = "notifier.control.sendMessageToAll";
        }

        /// <summary>叢集控制平面鍵（水平擴展新增，詳見計畫 §4.2）。</summary>
        public static class Cluster
        {
            /// <summary>scraper leader 鎖（SET NX EX）。</summary>
            public const string ScraperLeader = "cluster:scraper:leader";

            /// <summary>TOTAL_SHARDS 公告（叢集真實來源）。</summary>
            public const string TotalShards = "cluster:total_shards";

            /// <summary>各程序心跳鍵：<c>cluster:heartbeat:{role}:{id}</c>。</summary>
            public static string Heartbeat(string role, string id) => $"cluster:heartbeat:{role}:{id}";

            /// <summary>跨 shard 查詢請求頻道（scatter-gather；payload 內含 correlationId）。</summary>
            public const string QueryRequest = "cluster:query:request";

            /// <summary>跨 shard 查詢回應頻道：<c>cluster:query:reply:{correlationId}</c>（請求端依 correlationId 訂閱收集）。</summary>
            public static string QueryReply(string correlationId) => $"cluster:query:reply:{correlationId}";
        }

        /// <summary>網頁管理設定 request/reply 頻道（與 Backend 共用契約）。</summary>
        public static class AdminSettings
        {
            public const string SnapshotRequest = "cluster:admin-settings:snapshot:request";
            public const string CommandRequest = "cluster:admin-settings:command:request";

            public static string Reply(string correlationId)
                => $"cluster:admin-settings:reply:{correlationId}";
        }

        /// <summary>Provider OAuth token 協調鍵。</summary>
        public static class OAuth
        {
            /// <summary>Provider token 與 refresh lock 的固定 Redis logical database，需與 Backend 契約一致。</summary>
            public const int DatabaseNumber = 1;

            public static string TwitchRefreshLock(string twitchUserId) => $"twitch:oauth:refresh-lock:{twitchUserId}";

            public static string GoogleOperationLock(ulong discordUserId)
                => $"google:oauth:operation-lock:{discordUserId}";
        }
    }
}
