using System.Collections.Concurrent;

namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    /// <summary>
    /// YouTube 排程影片 ID 的程序內 claim 快取。同一 ID 在 absolute TTL 內只允許一個來源繼續執行後續檢查。
    /// </summary>
    internal sealed class YoutubeVideoClaimCache
    {
        private readonly ConcurrentDictionary<string, Claim> _claims = new(StringComparer.Ordinal);
        private readonly TimeProvider _timeProvider;
        private readonly TimeSpan _ttl;

        internal YoutubeVideoClaimCache(TimeProvider timeProvider, TimeSpan ttl)
        {
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            if (ttl <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ttl));
            _ttl = ttl;
        }

        /// <summary>
        /// 嘗試取得影片 ID 的 claim。未過期時不延長期限；不存在或已到期時只有一個併發呼叫會成功。
        /// </summary>
        private bool TryClaim(string videoId, out Claim claim)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

            DateTimeOffset now = _timeProvider.GetUtcNow();
            while (true)
            {
                if (!_claims.TryGetValue(videoId, out Claim current))
                {
                    claim = new Claim(now.Add(_ttl));
                    if (_claims.TryAdd(videoId, claim))
                        return true;
                    continue;
                }

                if (current.ExpiresAt > now)
                {
                    claim = null;
                    return false;
                }

                claim = new Claim(now.Add(_ttl));
                if (_claims.TryUpdate(videoId, claim, current))
                    return true;
            }
        }

        internal Batch CreateBatch() => new(this);

        /// <summary>
        /// 只釋放已完成處理的 claim。刪除事件後影片可能重新公開，留著會讓新的 WebSub 被當成處理中；
        /// 處理中的 claim 不動，避免同一個事件被重複處理。
        /// </summary>
        internal bool ReleaseCompleted(string videoId)
        {
            if (!_claims.TryGetValue(videoId, out Claim claim) || !Volatile.Read(ref claim.Completed))
                return false;

            return _claims.TryRemove(new KeyValuePair<string, Claim>(videoId, claim));
        }

        /// <summary>
        /// 排程批次只保留已完成處理的 claim；API 失敗、未回傳影片或提早結束都釋放未完成項目。
        /// 釋放時比對 claim 實例，避免移除其他批次在 TTL 到期後取得的新 claim。
        /// </summary>
        internal sealed class Batch(YoutubeVideoClaimCache cache) : IDisposable
        {
            private readonly Dictionary<string, Claim> _pending = new(StringComparer.Ordinal);

            internal bool TryClaim(string videoId)
            {
                if (!cache.TryClaim(videoId, out Claim claim))
                    return false;
                _pending[videoId] = claim;
                return true;
            }

            internal void Complete(string videoId)
            {
                if (_pending.Remove(videoId, out Claim claim))
                    Volatile.Write(ref claim.Completed, true);
            }

            public void Dispose()
            {
                foreach (KeyValuePair<string, Claim> claim in _pending)
                    cache._claims.TryRemove(claim);
                _pending.Clear();
            }
        }

        /// <summary>移除已到期且未被其他執行緒更新的 claim。</summary>
        internal int RemoveExpired()
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            int removed = 0;
            foreach (KeyValuePair<string, Claim> claim in _claims)
            {
                if (claim.Value.ExpiresAt <= now && _claims.TryRemove(claim))
                    removed++;
            }
            return removed;
        }

        private sealed class Claim(DateTimeOffset expiresAt)
        {
            internal DateTimeOffset ExpiresAt { get; } = expiresAt;

            /// <summary>處理完成後仍留著擋重複事件；只有刪除流程會提早釋放已完成的 claim。</summary>
            internal bool Completed;
        }
    }
}
