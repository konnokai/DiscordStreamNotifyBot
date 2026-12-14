using Discord.Net.Rest;
using System.Globalization;

namespace DiscordStreamNotifyBot
{
    /// <summary>
    /// 包裝原本 transport 的 <see cref="IRestClient"/>，供 Discord.Net 3.20.1 以外層 Provider 注入：
    /// 所有要求與回應皆原樣轉交，不改參數、取消、Dispose，也不讀取回應 body；
    /// 回應抵達後只依 StatusCode 與標頭做限流觀測。觀測（含 metrics 與 log）失敗時吞下例外，直接回傳原回應，
    /// 不得影響發送。內層 transport 拋出的例外亦原樣向上傳遞。
    /// </summary>
    internal sealed class ObservingRestClient(
        IRestClient inner,
        Action<DiscordRateLimitObservation> observer,
        Func<DateTimeOffset> clock = null) : IRestClient
    {
        private readonly DiscordRateLimitLogThrottle _logThrottle = new(clock);

        public void SetHeader(string key, string value) => inner.SetHeader(key, value);

        public void SetCancelToken(CancellationToken cancelToken) => inner.SetCancelToken(cancelToken);

        public void Dispose() => inner.Dispose();

        public async Task<RestResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken,
            bool headerOnly = false, string reason = null,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders = null)
        {
            var response = await inner.SendAsync(method, endpoint, cancelToken, headerOnly, reason, requestHeaders)
                .ConfigureAwait(false);
            Observe(endpoint, response);
            return response;
        }

        public async Task<RestResponse> SendAsync(string method, string endpoint, string json, CancellationToken cancelToken,
            bool headerOnly = false, string reason = null,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders = null)
        {
            var response = await inner.SendAsync(method, endpoint, json, cancelToken, headerOnly, reason, requestHeaders)
                .ConfigureAwait(false);
            Observe(endpoint, response);
            return response;
        }

        public async Task<RestResponse> SendAsync(string method, string endpoint,
            IReadOnlyDictionary<string, object> multipartParams, CancellationToken cancelToken,
            bool headerOnly = false, string reason = null,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>> requestHeaders = null)
        {
            var response = await inner.SendAsync(method, endpoint, multipartParams, cancelToken, headerOnly, reason, requestHeaders)
                .ConfigureAwait(false);
            Observe(endpoint, response);
            return response;
        }

        private void Observe(string endpoint, RestResponse response)
        {
            try
            {
                var observation = DiscordRateLimitObservation.Classify(response.StatusCode, response.Headers, endpoint);
                observer?.Invoke(observation);
                if (observation.Kind == DiscordRateLimitKind.Http429
                    && _logThrottle.TryAcquire(observation.Scope, observation.Category))
                {
                    // 只印固定 scope/category 與已解析的秒數，不印 endpoint、ID 或任何回應內容。
                    string retryAfterText = observation.RetryAfterSeconds.HasValue
                        ? $" retryAfterSeconds={observation.RetryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture)}"
                        : "";
                    Log.Warn($"[DiscordRateLimit] 實際 HTTP 429 scope={observation.Scope} category={observation.Category}{retryAfterText}");
                }
            }
            catch (Exception)
            {
                // 監控不能影響發送：觀測失敗直接略過，回傳原回應。
            }
        }
    }

    /// <summary>
    /// 429 log 節流：每個 (scope, category) 首筆立即輸出，同組合在視窗內不再輸出，避免限流期間高頻洗版。
    /// </summary>
    internal sealed class DiscordRateLimitLogThrottle
    {
        private static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(1);

        private readonly Func<DateTimeOffset> _clock;
        private readonly TimeSpan _window;
        private readonly Dictionary<string, DateTimeOffset> _lastLoggedAt = new(StringComparer.Ordinal);
        private readonly object _lock = new();

        internal DiscordRateLimitLogThrottle(Func<DateTimeOffset> clock = null, TimeSpan? window = null)
        {
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _window = window ?? DefaultWindow;
        }

        internal bool TryAcquire(string scope, string category)
        {
            string key = $"{scope}/{category}";
            var now = _clock();
            lock (_lock)
            {
                if (_lastLoggedAt.TryGetValue(key, out var lastLoggedAt) && now - lastLoggedAt < _window)
                    return false;
                _lastLoggedAt[key] = now;
                return true;
            }
        }
    }
}
