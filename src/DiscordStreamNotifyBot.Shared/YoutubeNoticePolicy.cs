using TableVideo = DiscordStreamNotifyBot.DataBase.Table.Video;

namespace DiscordStreamNotifyBot.Shared
{
    /// <summary>YouTube 通知對象的判定，偵測端與通知端共用同一條規則。</summary>
    public static class YoutubeNoticePolicy
    {
        /// <summary>
        /// 明確未認可的爬蟲優先：舊 DTO 帶著 Holo／彩虹社也一樣，一律不加類型廣播。
        /// 兩大箱有官方來源，沒有爬蟲設定也照舊；其他類型只認已認可的爬蟲。
        /// 警告頻道（含爬蟲設定被刪除）與未知值只能通知明確訂閱該頻道的人。
        /// </summary>
        public static bool AddsTypeNotice(TableVideo.YTChannelType channelType, bool? crawlerTrusted)
        {
            if (crawlerTrusted == false)
                return false;

            return channelType switch
            {
                TableVideo.YTChannelType.Holo or TableVideo.YTChannelType.Nijisanji => true,
                TableVideo.YTChannelType.Other => crawlerTrusted == true,
                _ => false,
            };
        }
    }
}
