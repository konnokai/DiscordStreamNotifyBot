using System.Collections.Concurrent;

namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    /// <summary>
    /// 輪詢節流：排程查詢發現「排程已過仍是 upcoming」時，記下期限，
    /// 期限內不要每輪重查同一部影片。只擋排程與 Atom 的輪詢，WebSub 不受影響。
    /// 「只有聊天室」改由 <see cref="YoutubeChatOnlyWindow"/> 處理。
    /// </summary>
    internal sealed class YoutubePollThrottle
    {
        private readonly ConcurrentDictionary<string, DateTimeOffset> _until = new(StringComparer.Ordinal);
        private readonly TimeProvider _timeProvider;
        private readonly TimeSpan _ttl;

        internal YoutubePollThrottle(TimeProvider timeProvider, TimeSpan ttl)
        {
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            if (ttl <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ttl));
            _ttl = ttl;
        }

        /// <summary>這次查詢沒有結論，期限內不要再由輪詢重查。</summary>
        internal void Mark(string videoId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(videoId);
            _until[videoId] = _timeProvider.GetUtcNow().Add(_ttl);
        }

        /// <summary>期限內回傳 true；已到期的項目順手移除。</summary>
        internal bool ShouldSkip(string videoId)
        {
            if (!_until.TryGetValue(videoId, out DateTimeOffset until))
                return false;
            if (until > _timeProvider.GetUtcNow())
                return true;

            _until.TryRemove(new KeyValuePair<string, DateTimeOffset>(videoId, until));
            return false;
        }

        /// <summary>移除已到期的項目。</summary>
        internal int RemoveExpired()
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            int removed = 0;
            foreach (KeyValuePair<string, DateTimeOffset> item in _until)
            {
                if (item.Value <= now && _until.TryRemove(item))
                    removed++;
            }
            return removed;
        }
    }
}
