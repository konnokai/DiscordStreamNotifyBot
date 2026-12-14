using TableVideo = DiscordStreamNotifyBot.DataBase.Table.Video;

namespace DiscordStreamNotifyBot.Shared
{
    /// <summary>影片要存進哪一張表，偵測端與通知端共用同一條規則。</summary>
    public static class YoutubeChannelTypePolicy
    {
        /// <summary>
        /// 明確未認可的爬蟲優先於錄影、歷史彩虹社、Holo 與類型對照。
        /// 沒有爬蟲設定時，兩大箱的官方來源（排程、歷史影片、類型對照）仍算正常頻道；
        /// 其餘（含只有錄影）一律是警告頻道，通知只給明確訂閱者。
        /// </summary>
        /// <param name="crawlerTrusted">爬蟲認可狀態；沒有爬蟲設定時為 null。</param>
        /// <param name="sourceType">來源本身的類型：Holo／彩虹社排程帶入，其餘為 Other。</param>
        /// <param name="ownedType">Bot 擁有者設定的頻道類型，沒有就 null。</param>
        /// <param name="historicalType">資料庫既有的兩大箱影片分類，沒有就 null。擁有類型有值時不採用。</param>
        public static TableVideo.YTChannelType Resolve(bool? crawlerTrusted, TableVideo.YTChannelType sourceType,
            TableVideo.YTChannelType? ownedType, TableVideo.YTChannelType? historicalType)
        {
            if (crawlerTrusted == false)
                return TableVideo.YTChannelType.NonApproved;

            // 兩大箱排程本身就是官方來源，沒有爬蟲也保留原分類。
            if (sourceType is TableVideo.YTChannelType.Holo or TableVideo.YTChannelType.Nijisanji)
                return sourceType;

            // 擁有類型是擁有者明確設定，有值就不再拿歷史影片覆蓋（連 Other 也不行）。
            if (ownedType is { } owned)
            {
                if (owned is TableVideo.YTChannelType.Holo or TableVideo.YTChannelType.Nijisanji)
                    return owned;
                if (owned == TableVideo.YTChannelType.NonApproved)
                    return TableVideo.YTChannelType.NonApproved;

                // owned 是 Other：只有已認可的爬蟲才進其他類型。
                return crawlerTrusted == true ? TableVideo.YTChannelType.Other : TableVideo.YTChannelType.NonApproved;
            }

            if (historicalType.HasValue)
                return historicalType.Value;

            // 只有已認可的爬蟲才進其他類型；只有錄影或完全沒有登記都算警告頻道。
            return crawlerTrusted == true ? TableVideo.YTChannelType.Other : TableVideo.YTChannelType.NonApproved;
        }
    }
}
