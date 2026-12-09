using DiscordStreamNotifyBot.Shared.Messages;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DiscordStreamNotifyBot
{
    internal static class NotificationDedupPolicy
    {
        /// <summary>
        /// 依 DTO 主鍵與通知類型組去重鍵。解析失敗回傳 null，不做去重。
        /// 鍵必須帶 shardId，避免廣播訊息被其他 shard 的去重鍵誤擋。
        /// </summary>
        internal static string TryGetKey(int shardId, string type, string json)
        {
            try
            {
                var jo = JObject.Parse(json);
                return type switch
                {
                    NotifyType.Youtube => jo.Value<int?>("NoticeType") switch
                    {
                        (int)YoutubeNoticeType.ChangeTime =>
                            $"notified:{shardId}:yt:{jo.Value<string>("VideoId")}:{(int)YoutubeNoticeType.ChangeTime}:{StableHash(json)}",
                        (int)YoutubeNoticeType.Delete =>
                            $"notified:{shardId}:yt:{jo.Value<string>("VideoId")}:{(int)YoutubeNoticeType.Delete}:{jo.Value<bool?>("IsUnarchived")}",
                        var noticeType => $"notified:{shardId}:yt:{jo.Value<string>("VideoId")}:{noticeType}",
                    },
                    // Twitch 以直播場次去重，ChangeStreamData 或缺少 StreamId 時仍只靠 XACK。
                    NotifyType.Twitch => string.IsNullOrEmpty(jo.Value<string>("StreamId"))
                        ? null
                        : $"notified:{shardId}:tw:{jo.Value<string>("StreamId")}:{jo.Value<int?>("NoticeType")}",
                    NotifyType.Twitcasting => $"notified:{shardId}:tc:{jo.Value<string>("ChannelId")}:{jo.Value<int?>("StreamId")}",
                    // TwitCasting 爬蟲自動移除私訊只在 shard 0 發送，各 shard 仍需自己的去重鍵。
                    NotifyType.TwitcastingSpiderRemoved => $"notified:{shardId}:tcremoved:{jo.Value<string>("UserId")}",
                    // CHZZK 以場次鍵去重（開台／關台各一鍵，互不覆蓋）。
                    NotifyType.Chzzk => string.IsNullOrEmpty(jo.Value<string>("StreamKey"))
                        ? null
                        : $"notified:{shardId}:cz:{jo.Value<string>("StreamKey")}:{jo.Value<int?>("NoticeType")}",
                    NotifyType.Banner => $"notified:{shardId}:banner:{jo.Value<string>("ChannelId")}:{jo.Value<string>("VideoId")}",
                    NotifyType.YoutubeMemberVideoLog => $"notified:{shardId}:ytmv:{jo.Value<string>("CheckChannelId")}:{StableHash(json)}",
                    NotifyType.YoutubeArchiveOwner => $"notified:{shardId}:ytarchive:{jo.Value<string>("VideoId")}:{jo.Value<int?>("NoticeType")}",
                    NotifyType.YoutubeYtDlpError => $"notified:{shardId}:ytdlperr:{jo.Value<string>("VideoId")}",
                    // 健康檢查每輪以檢查時間當唯一鍵；同一輪重投只送一次（實際發送本來就只在 shard 0）。
                    NotifyType.YoutubeWebSubHealth => $"notified:{shardId}:websubhealth:{FormatCheckedAt(jo)}",
                    _ => null,
                };
            }
            catch
            {
                return null;
            }
        }

        private static string FormatCheckedAt(JObject jo)
        {
            DateTime? checkedAt = jo.Value<DateTime?>("CheckedAtUtc");
            return checkedAt.HasValue
                ? checkedAt.Value.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
                : StableHash(jo.ToString());
        }

        private static string StableHash(string value)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
        }
    }
}
