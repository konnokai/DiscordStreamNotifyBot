using System.Globalization;
using System.Net;

namespace DiscordStreamNotifyBot
{
    internal enum DiscordRateLimitKind
    {
        /// <summary>一般回應，未觸及限流。</summary>
        None,

        /// <summary>
        /// 實際收到 Discord HTTP 429，只以 RestResponse.StatusCode 判別，不以 Retry-After 推斷
        /// （503 等回應也可能帶 Retry-After，429 也可能缺少或非整數）。
        /// </summary>
        Http429,

        /// <summary>
        /// 2xx 成功回應顯示該桶 Remaining=0：之後的請求會在 Discord.Net 內部排隊預等，
        /// 但 3.20.1 公開 API 未提供預等事件，故此值只是預等壓力訊號，不等於實際預等次數。
        /// </summary>
        BucketExhausted
    }

    /// <summary>
    /// Discord REST 回應的限流觀察結果。Scope 與 Category 都是固定字串集合，絕不帶入 endpoint、bucket 或任何 ID，
    /// 避免高基數 label 與敏感資訊外洩；<see cref="RetryAfterSeconds"/> 只在 429 且標頭能解析為非負數值時有值。
    /// </summary>
    internal readonly record struct DiscordRateLimitObservation(
        DiscordRateLimitKind Kind, string Scope, string Category, double? RetryAfterSeconds)
    {
        internal static readonly string[] Scopes = ["global", "route"];
        internal static readonly string[] Categories = ["message", "crosspost", "scheduled_event", "other"];

        internal static DiscordRateLimitObservation Classify(HttpStatusCode statusCode,
            IReadOnlyDictionary<string, string> headers, string endpoint)
        {
            string scope = ResolveScope(headers);
            string category = CategorizeEndpoint(endpoint);

            if (statusCode == HttpStatusCode.TooManyRequests)
            {
                double? retryAfterSeconds = TryGetHeader(headers, "Retry-After", out string retryAfter)
                    ? ParseRetryAfterSeconds(retryAfter)
                    : null;
                return new DiscordRateLimitObservation(DiscordRateLimitKind.Http429, scope, category, retryAfterSeconds);
            }

            if ((int)statusCode is >= 200 and < 300
                && TryGetHeader(headers, "X-RateLimit-Remaining", out string remaining)
                && int.TryParse(remaining, NumberStyles.Integer, CultureInfo.InvariantCulture, out int remainingCount)
                && remainingCount == 0)
            {
                return new DiscordRateLimitObservation(DiscordRateLimitKind.BucketExhausted, scope, category, null);
            }

            return new DiscordRateLimitObservation(DiscordRateLimitKind.None, scope, category, null);
        }

        private static string ResolveScope(IReadOnlyDictionary<string, string> headers)
        {
            if (TryGetHeader(headers, "X-RateLimit-Global", out string global)
                && bool.TryParse(global, out bool isGlobal) && isGlobal)
                return "global";
            if (TryGetHeader(headers, "X-RateLimit-Scope", out string scopeHeader)
                && string.Equals(scopeHeader?.Trim(), "global", StringComparison.OrdinalIgnoreCase))
                return "global";
            return "route";
        }

        /// <summary>只接受能解析的非負秒數（可帶小數）；缺少、非數值或負數回 null。</summary>
        internal static double? ParseRetryAfterSeconds(string headerValue)
        {
            if (string.IsNullOrWhiteSpace(headerValue))
                return null;
            return double.TryParse(headerValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
                && double.IsFinite(seconds) && seconds >= 0
                ? seconds
                : null;
        }

        private static bool TryGetHeader(IReadOnlyDictionary<string, string> headers, string name, out string value)
        {
            value = null;
            if (headers == null)
                return false;
            if (headers.TryGetValue(name, out value))
                return true;
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = pair.Value;
                    return true;
                }
            }
            return false;
        }

        /// <summary>依 endpoint 路徑尾段歸類；只辨識固定尾段，完整路徑（含頻道/伺服器 ID）不輸出。</summary>
        internal static string CategorizeEndpoint(string endpoint)
        {
            if (string.IsNullOrEmpty(endpoint))
                return "other";
            if (endpoint.Contains("/crosspost", StringComparison.OrdinalIgnoreCase))
                return "crosspost";
            if (endpoint.Contains("scheduled-events", StringComparison.OrdinalIgnoreCase))
                return "scheduled_event";
            if (endpoint.Contains("/messages", StringComparison.OrdinalIgnoreCase))
                return "message";
            return "other";
        }
    }
}
