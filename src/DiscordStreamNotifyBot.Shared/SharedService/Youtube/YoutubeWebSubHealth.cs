using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace DiscordStreamNotifyBot.SharedService.Youtube
{
    /// <summary>YouTube WebSub 健康檢查的異常代碼（計畫第 5 節）；<c>ParseFailed</c>／<c>FetchFailed</c> 不在此列，只在 Scraper 端另行計數。</summary>
    public enum YoutubeWebSubHealthCode
    {
        /// <summary>Hub 回報的 State 不是 <c>verified</c>。</summary>
        NotVerified,

        /// <summary>最近 48 小時內有送件錯誤，且之後沒有成功的送達紀錄。</summary>
        DeliveryFailing,

        /// <summary>訂閱距到期不到一天。</summary>
        ExpiringSoon,

        /// <summary>Hub 查詢失敗（HTTP 400／404）。頁面格式變了走解析失敗，不算這個代碼。</summary>
        HubError,

        /// <summary>Redis 裡沒有這個頻道的 HMAC secret，無法組出複查網址。</summary>
        MissingSecret,
    }

    /// <summary>單一頻道的異常判定結果；代碼供指標與附件使用，Reason 為可直接顯示的繁體中文原因。</summary>
    public sealed class YoutubeWebSubHealthIssue
    {
        public YoutubeWebSubHealthCode Code { get; init; }
        public string Reason { get; init; }
    }

    /// <summary>
    /// Hub subscription-details 頁面解析結果。時間一律 UTC；頁面寫 <c>n/a</c> 或解析不到時為 null。
    /// 錯誤欄位拆成時間與括號內的原因兩個部分（例如 <c>(HTTP 403)</c>）。
    /// </summary>
    public sealed class YoutubeWebSubSubscriptionDetails
    {
        public string State { get; init; }
        public DateTime? ExpirationUtc { get; init; }
        public DateTime? LastVerificationErrorUtc { get; init; }
        public string LastVerificationErrorReason { get; init; }
        public DateTime? LastDeliveryErrorUtc { get; init; }
        public string LastDeliveryErrorReason { get; init; }
        public DateTime? ContentDeliveredUtc { get; init; }
    }

    /// <summary>
    /// Hub subscription-details 頁面的純函式解析與異常判定（計畫第 5、6.1 節）。
    /// 這頁沒有官方 API，格式變更只會讓解析失敗，所以呼叫端必須把解析失敗另外計數並通知，不能當成頻道正常。
    /// </summary>
    public static class YoutubeWebSubHealth
    {
        private static readonly Regex FieldPattern = new(
            @"<dt[^>]*>(.*?)</dt>\s*<dd[^>]*>(.*?)</dd>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>送件錯誤在幾小時內還算正在發生；用 48 小時容忍漏跑一天的排程（計畫第 5 節）。</summary>
        public static readonly TimeSpan DeliveryErrorWindow = TimeSpan.FromHours(48);

        /// <summary>到期時間距現在不到這段時間就先警告，讓續訂排程還有時間補上。</summary>
        public static readonly TimeSpan ExpiringSoonWindow = TimeSpan.FromDays(1);

        /// <summary>
        /// 解析 subscription-details HTML。必要欄位是 <c>State</c>、<c>Expiration time</c>、<c>Last delivery error</c>，
        /// 缺任何一個回 false；<c>Content delivered</c> 不是必要欄位（從沒送達過的頻道可能整段沒有）。
        /// 任一有值且不是 <c>n/a</c> 的時間欄位解析不出來也回 false：頁面結構若整批改變，受影響的是每一頻道，
        /// 若誤判成個別頻道的 <see cref="YoutubeWebSubHealthCode.HubError"/> 會把全部頻道灌進 Atom 補抓名單，
        /// 應由「解析失敗」這條路徑通知後再修解析器。
        /// </summary>
        public static bool TryParse(string html, out YoutubeWebSubSubscriptionDetails details)
        {
            details = null;
            if (string.IsNullOrWhiteSpace(html))
                return false;

            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in FieldPattern.Matches(html))
            {
                string label = Clean(match.Groups[1].Value);
                string value = Clean(match.Groups[2].Value);
                fields.TryAdd(label, value);
            }

            if (fields.Count == 0
                || !fields.TryGetValue("State", out string state) || string.IsNullOrEmpty(state)
                || !fields.ContainsKey("Expiration time")
                || !fields.ContainsKey("Last delivery error"))
                return false;

            if (!TryParseTimeField(Get(fields, "Expiration time"), out DateTime? expirationUtc)
                || !TryParseTimeField(Get(fields, "Content delivered"), out DateTime? contentDeliveredUtc)
                || !TryParseErrorField(Get(fields, "Last verification error"), out DateTime? verificationErrorUtc, out string verificationErrorReason)
                || !TryParseErrorField(Get(fields, "Last delivery error"), out DateTime? deliveryErrorUtc, out string deliveryErrorReason))
                return false;

            details = new YoutubeWebSubSubscriptionDetails
            {
                State = state,
                ExpirationUtc = expirationUtc,
                LastVerificationErrorUtc = verificationErrorUtc,
                LastVerificationErrorReason = verificationErrorReason,
                LastDeliveryErrorUtc = deliveryErrorUtc,
                LastDeliveryErrorReason = deliveryErrorReason,
                ContentDeliveredUtc = contentDeliveredUtc,
            };
            return true;
        }

        /// <summary>
        /// 依計畫第 5 節規則判定；多條命中時只回第一條（<c>NotVerified</c> → <c>DeliveryFailing</c> → <c>ExpiringSoon</c>），
        /// 否則同一頻道會在每輪檢查換一個代碼，指標與通知會互相矛盾。正常時回傳 null。
        /// </summary>
        public static YoutubeWebSubHealthIssue Evaluate(YoutubeWebSubSubscriptionDetails details, DateTime nowUtc)
        {
            ArgumentNullException.ThrowIfNull(details);

            // State 為空代表呼叫端繞過 TryParse；必要欄位已在 TryParse 保證，不在此處另立判定。
            if (string.IsNullOrWhiteSpace(details.State))
                throw new ArgumentException("State 不得為空，必須先通過 TryParse", nameof(details));

            if (!string.Equals(details.State, "verified", StringComparison.OrdinalIgnoreCase))
                return new YoutubeWebSubHealthIssue
                {
                    Code = YoutubeWebSubHealthCode.NotVerified,
                    Reason = $"Hub 狀態：{details.State}",
                };

            // Last delivery error 不會自動清除，修好之後還一直顯示舊錯誤；必須和最後送達時間比，否則修好也會永遠誤報。
            if (details.LastDeliveryErrorUtc is { } deliveryError
                && deliveryError >= nowUtc.Subtract(DeliveryErrorWindow)
                && (details.ContentDeliveredUtc == null || deliveryError > details.ContentDeliveredUtc.Value))
            {
                return new YoutubeWebSubHealthIssue
                {
                    Code = YoutubeWebSubHealthCode.DeliveryFailing,
                    Reason = $"送件失敗：{(string.IsNullOrWhiteSpace(details.LastDeliveryErrorReason) ? "未知原因" : details.LastDeliveryErrorReason)}",
                };
            }

            if (details.ExpirationUtc is { } expiration && expiration.Subtract(nowUtc) < ExpiringSoonWindow)
            {
                return new YoutubeWebSubHealthIssue
                {
                    Code = YoutubeWebSubHealthCode.ExpiringSoon,
                    Reason = $"訂閱即將到期：{expiration.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC",
                };
            }

            return null;
        }

        private static string Get(Dictionary<string, string> fields, string label)
            => fields.TryGetValue(label, out string value) ? value : null;

        private static string Clean(string html)
            => WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")).Trim();

        private static DateTime? ParseTime(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "n/a", StringComparison.OrdinalIgnoreCase))
                return null;

            // Hub 的時間是 RFC 1123 並帶 +0000；AssumeUniversal 保證沒有 offset 的字串也以 UTC 解讀。
            return DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
                ? parsed.UtcDateTime
                : null;
        }

        /// <summary>欄位缺值或 <c>n/a</c> 算成功（時間為 null）；有其他值但時間解析不出來回 false，讓格式變更走解析失敗。</summary>
        private static bool TryParseTimeField(string value, out DateTime? utc)
        {
            utc = ParseTime(value);
            return utc != null || string.IsNullOrWhiteSpace(value)
                || string.Equals(value.Trim(), "n/a", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParseErrorField(string value, out DateTime? utc, out string reason)
        {
            utc = null;
            reason = null;
            if (string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "n/a", StringComparison.OrdinalIgnoreCase))
                return true;

            string text = value.Trim();
            int open = text.IndexOf('(');
            int close = text.LastIndexOf(')');
            if (open > 0 && close > open)
            {
                utc = ParseTime(text[..open]);
                if (utc == null)
                    return false;

                reason = text[(open + 1)..close].Trim();
                if (string.IsNullOrEmpty(reason))
                    reason = null;
                return true;
            }

            utc = ParseTime(text);
            return utc != null;
        }
    }
}
