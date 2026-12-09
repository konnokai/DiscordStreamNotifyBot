# YouTube WebSub 訂閱健康檢查實作計畫

> 狀態：已實作並審查完畢，等待部署後驗證（第 9 節）。
>
> 建立日期：2026-12-09
>
> 分支：`feat/websub-health-check`（本文件建立時已切好）
>
> 執行方式：新 session 先讀本 repo 的 `AGENTS.md`、`docs/YOUTUBE_WEBSUB_ATOM_FALLBACK_PLAN.md`，用 `graphify query` 找相關節點，再從第 8 節第一個未勾選項目開始。改動超過 3 個檔案，動手前先請 opus 看過本計畫。完成一個階段就更新本文件的勾選狀態。未經使用者要求不要 commit、push 或部署。

## 1. 為什麼要做

2026-11-23 起，Cloudflare 的「高風險國家」規則和家用閘道的區域封鎖，都擋掉了 Google Hub 從比利時（`142.250.32.x`，Cloudflare CDG 機房）送來的請求。結果 2 週內至少 502 個頻道收不到 WebSub 通知。

這段期間系統完全沒有察覺：

- 訂閱 challenge 有一部分仍然成功，`LastSubscribeTime` 一直是新的。
- Atom fallback 只補「`LastSubscribeTime` 過期」的頻道（`YoutubeDetectionService.Atom.cs` 的 `ListAtomChannelIdsAsync`），所以不會啟動。
- 被擋的請求根本沒到 Backend，Backend 的 log 裡什麼都沒有。

Google Hub 的 subscription-details 頁面當時就寫著 `Last delivery error ... (HTTP 403)`。只要每天檢查一次，當天就會發現。

## 2. 目標

- 每天 06:00（本機時間）由 Scraper leader 檢查全部 `YoutubeChannelSpider` 在 Hub 上的訂閱狀態（目前約 944 個）。
- 有異常頻道時，私訊 Bot 擁有者。每個頻道附上頻道 ID、狀態、原因，和可以直接打開的複查連結。
- 異常頻道自動加入 Atom fallback 補抓名單，漏掉的影片會被找回來。
- 提供 owner 手動觸發的方式，方便驗證和事後複查。

## 3. 不在範圍

- 不改 Backend。
- 不新增資料表、migration 或 NuGet 套件。
- 不改既有的續訂規則（`IsRenewalDueAsync`）。檢查結果只影響 Atom 補抓名單和通知。
- 不做 Grafana 告警規則，只輸出指標。告警之後另外設定。
- 不做 Slash 指令，只加前綴指令。

## 4. 已確認的外部行為（2026-12-09 實測）

### 4.1 查詢網址

```text
https://pubsubhubbub.appspot.com/subscription-details
  ?hub.callback=<URL-encoded callback URL>
  &hub.topic=<URL-encoded topic>
  &hub.secret=<URL-encoded HMAC secret>
```

- callback URL 用 `YoutubeWebSubContract.CallbackUrl(ApiServerDomain, channelId, DeriveCallbackToken(secret))` 組出來，要和訂閱時送給 Hub 的完全一樣。
- topic 用 `YoutubeWebSubContract.CanonicalTopic(channelId)`（`/xml/feeds/` 版本）。
- **`hub.secret` 一定要帶。** 不帶或帶錯都會回 HTTP 400，頁面內容是 `Error The specified secret is incorrect`。
- secret 從 Redis DB 1 的 `youtube.pubsub.HMACSecret:{channelId}` 讀取（`YoutubeWebSubState.GetSecretAsync`）。

### 4.2 回應的 HTML 結構

成功時回 200。資料放在 `<dl>` 裡，用 `<dt>標籤</dt> <dd>值</dd>` 成對出現。`<dd>` 的值前後可能有空白，要 trim。

```html
<dl class="glue-body glue-body--large">
  <dt>Callback URL</dt> <dd>https://api.example/NotificationCallback?channelId=UC...&amp;token=...</dd>
  <dt>State</dt> <dd>verified</dd>
  <dt>Last successful verification</dt> <dd>Wed, 09 Dec 2026 12:40:25 +0000</dd>
  <dt>Expiration time</dt> <dd>Sat, 19 Dec 2026 12:40:24 +0000</dd>
  <dt>Last subscribe request</dt> <dd>Wed, 09 Dec 2026 12:40:24 +0000</dd>
  <dt>Last unsubscribe request</dt> <dd>n/a</dd>
  <dt>Last verification error</dt> <dd> Thu, 22 Oct 2026 03:41:01 +0000 (Bad response code 522) </dd>
  <dt>Last delivery error</dt> <dd> Wed, 09 Dec 2026 13:31:51 +0000 (HTTP 504) </dd>
  <dt>Aggregate statistics</dt> <dd> 0.003333 delivery request(s) per second to api.example, 0% errors </dd>
</dl>
<p class="glue-headline glue-headline--headline-2">Last item delivered</p>
<dl class="glue-body glue-body--large">
  <dt>Content received</dt> <dd>Thu, 05 Nov 2026 08:20:26 +0000</dd>
  <dt>Content delivered</dt> <dd>Thu, 05 Nov 2026 15:21:11 +0000</dd>
</dl>
```

- 時間格式是 RFC 1123（`ddd, dd MMM yyyy HH:mm:ss +0000`），沒有資料時是 `n/a`。
- 錯誤欄位是「時間 + 空格 + 括號內的原因」，例如 `(HTTP 403)`、`(Bad response code 522)`。
- **`Last delivery error` 不會自動清除。** 問題修好之後它還是會一直顯示舊的錯誤，所以必須和 `Content delivered` 比較，不能「有值就當異常」。
- Hub 沒有官方 API 也沒有文件，這是給人看的除錯頁。格式改了就會解析失敗，所以「解析失敗」要另外計數並通知。
- Google 對這個頁面有沒有頻率限制，目前查不到。

### 4.3 驗證用的真實案例

緹露 Tilu（`UCk40O94DCyxNtfwJQHrQlGw`）在 2026-12-09 的狀態：`Last delivery error` 是 12/09 13:31（HTTP 504），`Content delivered` 是 11/05。照第 5 節規則應判定為異常。如果這個頻道之後已經成功收到過通知，就改用其他實際異常的頻道驗證。

## 5. 異常判定規則

符合任一條就算異常，原因要寫進結果：

| 代碼 | 條件 | 原因文字 |
|---|---|---|
| `NotVerified` | `State` 不是 `verified` | `Hub 狀態：{State}` |
| `DeliveryFailing` | `Last delivery error` 的時間在 48 小時內，而且比 `Content delivered` 新（或 `Content delivered` 是 `n/a`） | `送件失敗：{錯誤原因}` |
| `ExpiringSoon` | `Expiration time` 距離現在不到 1 天 | `訂閱即將到期：{時間}` |
| `HubError` | Hub 回 400 或 404 | `Hub 查詢失敗：HTTP {狀態碼}` |
| `MissingSecret` | Redis 裡沒有這個頻道的 secret | `Redis 無 HMAC secret` |

用 48 小時而不是 24 小時，是為了容忍某一天的檢查沒跑到。錯誤超過 48 小時、之後也沒有新的送件，代表頻道沒有新內容，不必通知。

`ParseFailed`（HTML 結構跟預期不同）不算頻道異常，另外計數。以下情況都算 `ParseFailed`：必要欄位（`State`、`Expiration time`、`Last delivery error`）缺任何一個、頁面找不到 `State` 欄位、任一有值且不是 `n/a` 的時間欄位解析不出來（含錯誤欄位的時間部分）。`Content delivered` 不是必要欄位。

## 6. 設計

### 6.1 Shared

- `SharedService/Youtube/YoutubeWebSubContract.cs`
  - 新增 `SubscriptionDetailsEndpoint` 常數。
  - 新增 `SubscriptionDetailsUrl(string callbackUrl, string topic, string secret)`，回傳 4.1 的完整網址。
- 新增 `SharedService/Youtube/YoutubeWebSubHealth.cs`，全部是純函式，不做 HTTP 或 Redis：
  - `YoutubeWebSubSubscriptionDetails`：`State`、`ExpirationUtc`、`LastVerificationError`、`LastDeliveryError`（時間 + 原因）、`ContentDeliveredUtc`。
  - `TryParse(string html, out details)`：用 regex 讀 `<dt>…</dt>\s*<dd>…</dd>`，`WebUtility.HtmlDecode` 後 trim。`n/a` 轉成 null。必要欄位為 `State`、`Expiration time`、`Last delivery error`，缺任何一個回 false；任一有值且不是 `n/a` 的時間欄位解析不出來也回 false（`Content delivered` 不是必要欄位）。
  - `Evaluate(details, DateTime nowUtc)`：套用第 5 節規則，回傳異常代碼與原因，正常時回傳 null。
- `Messages/Notifications.cs`
  - `NotifyType.YoutubeWebSubHealth = "youtube_websub_health"`，XML 註解寫清楚只由 shard 0 私訊 owner。
  - `YoutubeWebSubHealthNotification`：`CheckedAtUtc`、`Source`（"每日排程"／"手動觸發"）、`TotalChecked`、`ParseFailedCount`、`FetchFailedCount`、`IsCompleted`、`StopReason`（完整跑完為 null）、`List<YoutubeWebSubHealthEntry> Entries`。
  - `YoutubeWebSubHealthEntry`：`ChannelId`、`ChannelTitle`、`Code`、`Reason`、`State`、`LastDeliveryError`、`ContentDeliveredUtc`、`CheckUrl`。
- `RedisChannels.cs`
  - `Youtube.ControlCheckWebSubHealth = "youtube.control.checkWebSubHealth"`。
  - `YoutubeWebSub.DeliveryUnhealthyKey = "youtube:websub:delivery-unhealthy"`。這是 Bot 專用的 key，不屬於 Backend 共用契約，放在 DB 0（和 `AtomEtagKey` 一樣）。

### 6.2 Scraper

- 新增 `Detection/Youtube/YoutubeDetectionService.WebSubHealth.cs`（partial class）：
  - `CheckWebSubHealthAsync(string source)`：用 `SemaphoreSlim` 防止重入，排程和手動觸發撞在一起時略過後來的那一次。
  - 從 DB 讀出全部 `YoutubeChannelSpider` 的 `ChannelId`、`ChannelTitle`（`AsNoTracking`）。
  - 依序處理，每個頻道之間等 2 秒（944 個約 32 分鐘）。遇到 `Bot.IsDisconnect` 或取消就停止。
  - 每個頻道：讀 secret → 組 callback URL、topic、查詢網址 → GET（單次請求 15 秒逾時，逾時算抓取失敗，與程序關閉的取消分開）→ 解析 → 判定。
  - 遇到 HTTP 429 或 503：停止本輪，記 Warn，`StopReason` 寫 `Hub 回 HTTP {狀態碼}`。已經查到的結果照樣處理，並在通知裡註明停止原因。
  - 單一頻道的網路錯誤：記錄後繼續下一個，不算異常也不算解析失敗。另外計數成 `FetchFailed`。連續 10 個頻道抓取失敗就停止本輪，`StopReason` 寫 `連續 10 次抓取失敗`（程序關閉時為 `程序關閉`）。
  - 結束後：
    1. 用 transaction 覆寫 Redis set `youtube:websub:delivery-unhealthy`（先 DEL 再 SADD），TTL 26 小時。只放 `DeliveryFailing`、`NotVerified`、`HubError`、`MissingSecret` 的頻道。完整跑完時，本輪抓取／解析失敗而原本就在集合裡的頻道要保留（先 SMEMBERS 取交集，一起寫回）；提前停止時只追加新異常。
    2. 更新指標。本輪未完成時不要更新各 code 的 gauge（保留上一輪的值），只更新 parse／fetch failures、`last_run_completed` 與 timestamp。
    3. 有異常頻道、`ParseFailedCount > 0`、`FetchFailedCount > 0`、提前停止（`!IsCompleted`）或手動觸發時，才 `NotificationBus.PublishAsync(Bot.RedisDb, NotifyType.YoutubeWebSubHealth, dto)`；手動觸發一律發布（全部健康也要私訊）。
    4. 寫一行總結 log：檢查數、異常數、解析失敗數、抓取失敗數、花費時間。
- `YoutubeDetectionService.cs`
  - 在 `#if !RELEASE return;` 之後，用 `PeriodicRunner.RunAsync("YT-websubHealth", dueTime, TimeSpan.FromDays(1), ...)` 註冊排程。dueTime 算到下一個本機 06:00，寫法參考 `YT-channelTitleCheck`。
  - 訂閱 `RedisChannels.Youtube.ControlCheckWebSubHealth`，收到時呼叫 `CheckWebSubHealthAsync("手動觸發")`。callback 是 async void，整段要包在 try/catch 裡（參考同檔 `youtube.pubsub.NeedRegister` 的寫法）。
- `YoutubeDetectionService.Atom.cs`
  - `ListAtomChannelIdsAsync` 加入 `SMEMBERS youtube:websub:delivery-unhealthy` 的結果，和原本的條件取聯集，再 `Distinct`。
  - 更新類別和方法的註解：候選頻道多了「Hub 回報送件異常」這個來源。
- `ScraperMetrics.cs`，名稱照既有慣例，下面只是暫定：
  - gauge `youtube_websub_health_unhealthy_channels`（label：`code`，值為 snake_case）
  - gauge `youtube_websub_health_parse_failures`
  - gauge `youtube_websub_health_fetch_failures`
  - gauge `youtube_websub_health_last_run_completed`（1=完整跑完，0=提前停止）
  - gauge `youtube_websub_health_last_run_timestamp_seconds`

### 6.3 Notifier

- `NotificationBusConsumer.cs`：在 switch 加 `case NotifyType.YoutubeWebSubHealth`，反序列化後呼叫 `YoutubeStreamService.DispatchWebSubHealthFromBusAsync`。
- `NotificationDedupPolicy.cs`：去重 key 用 `notified:{shardId}:websubhealth:{CheckedAtUtc:yyyyMMddHHmmss}`。
- `NotifierMetrics.cs`：補上 `NotifyType.YoutubeWebSubHealth => "youtube_websub_health"`。
- `SharedService/Youtube/YoutubeStreamService.cs` 新增 `DispatchWebSubHealthFromBusAsync`，寫法照 `DispatchYtDlpErrorFromBusAsync`：
  - 只在 `Bot.ShardId == 0` 執行。Discord 還沒 ready 時丟例外，讓匯流排重試。owner 關閉私訊時記 Warn 後放行。
  - 營運訊息，固定用繁體中文，不走 localization。
  - Embed（異常時 `WithErrorColor()`，全部正常時 `WithOkColor()`）：
    - 標題：`YouTube WebSub 健康檢查：{異常數} 個頻道異常`；全部正常（無異常、無解析／抓取失敗且完整跑完）時為 `YouTube WebSub 健康檢查：全部正常`。
    - 描述：檢查時間、來源、檢查數、異常數、解析失敗數；本輪提前停止時顯示 `本輪提前停止：{StopReason}`。
    - 前 10 個異常頻道，每個一個 field：名稱用 `頻道名稱 (ChannelId)`，內容是原因、最後送件錯誤、最後成功送達，加上 `[複查](CheckUrl)`。頻道名稱、Hub 的 State 與錯誤原因顯示前用 `Format.Sanitize`。
  - 異常超過 10 個，或任何欄位被截短／因預算被丟掉時，另外附 `websub-health-yyyyMMdd.md`，列出全部異常頻道：頻道 ID、名稱、代碼、原因、最後送件錯誤、最後成功送達、YouTube 頻道連結、複查連結（無 secret 時寫「無複查連結」）。用 `SendFileAsync` 一起送出。空間不夠時整行拿掉複查連結，不截斷網址。
  - 所有欄位都要確認沒有超過 Discord 的長度上限（field value 1024、description 4096、整個 embed 6000）。
- `Command/Youtube/YoutubeStream.cs`：新增前綴指令 `s!CheckWebSubHealth`，只限 owner，寫法照同檔發布 `youtube.control.*` 的既有指令。發布控制頻道後回覆「已觸發，完成後會私訊結果」。
- 如果前綴指令有說明檔（`Data/HelpDescription.txt`），一併補上。

### 6.4 secret 外洩風險（使用者已同意）

複查連結和附件會包含每個頻道的 HMAC secret，這是 Hub 規定的。使用者已確認私訊照樣放 secret。拿到 secret 的人加上 callback token，就能偽造該頻道的 WebSub 通知。所以 secret 只能出現在 owner 私訊裡，**不得寫進 log**，也不要出現在 Loki 或 Grafana 上。Scraper 的 log 只能寫頻道 ID 和異常代碼。

## 7. 文件

- `docs/YOUTUBE_WEBSUB_ATOM_FALLBACK_PLAN.md`：補一節「Hub 訂閱健康檢查」，說明 Atom 候選頻道多了一個來源，並連到本文件。
- `docs/PROMETHEUS_GRAFANA.md`：補上新指標的名稱、label 和意義。
- `README.md` 不用改，這是營運功能，不影響部署。

## 8. 實作步驟

### 8.0 計畫審查後的調整（2026-12-09）

- secret 在 Redis DB 1，`YoutubeWebSubState` 被包在 `YoutubeWebSubService` 裡。在 `YoutubeWebSubService` 加一個 `GetSecretAsync(channelId)` 轉呼叫，不另外建 state。callback URL 的網域用 `BotConfig.ApiServerDomain`。
- 時間用 `DateTimeOffset.TryParse(..., CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, ...)` 解析，再取 `UtcDateTime`。
- 本輪因 429／503 提前停止時，不要 DEL 異常名單，只 SADD 新查到的異常頻道並刷新 TTL。不然還沒查到的頻道會從 Atom 補抓名單掉出去。完整跑完才用 DEL + SADD 覆寫；沒有異常頻道就只 DEL。
- 指標名稱沿用 `ScraperMetrics` 的 `discord_stream_notify_` 前綴，`code` label 用 enum 轉字串。每輪把每個 code 都設一次值（沒有就設 0），舊的數字才不會留著。`ScraperMetrics` 用建構子注入。
- 除了 400／404／429／503 以外的非 200 回應（例如 500），算 `FetchFailed`，繼續下一個頻道。
- 記錄網路錯誤時只寫頻道 ID 和例外類型，不要把 request URI 或整個例外字串寫進 log，避免 secret 外洩。
- `youtube.control.checkWebSubHealth` 的訂閱和其他 `youtube.control.*` 放在一起（`#if !RELEASE return;` 之前），Debug 也能手動觸發。每日排程才放在 `return;` 之後。
- 已知取捨：異常名單有幾百個頻道時，Atom fallback 每 15 分鐘會多抓這些頻道的 feed。這是補漏的代價，使用者已接受。

- [x] 1. 請 opus 看過本計畫，依意見調整。
- [x] 2. Shared：`YoutubeWebSubContract.SubscriptionDetailsUrl`、`YoutubeWebSubHealth`（解析與判定）。
- [x] 3. 用第 4.2 節的 HTML 和 Tilu 的實際狀態，手動驗證 `TryParse` 和 `Evaluate` 的結果（這個 repo 沒有測試專案，可以寫一個暫時的 console 或在 Debug 用 `#if` 跑一次，驗完刪掉）。（2026-12-09 以暫存 console 實跑通過：樣本→`DeliveryFailing`、`State=pending`→`NotVerified`、送件錯誤舊於送達→null、到期剩 12 小時→`ExpiringSoon`、無 `State`→`TryParse` 失敗；暫存專案已刪除。）
- [x] 4. Shared：`NotifyType`、DTO、`RedisChannels` 常數。
- [x] 5. Scraper：`YoutubeDetectionService.WebSubHealth.cs`、排程與控制頻道註冊、指標。
- [x] 6. Scraper：`ListAtomChannelIdsAsync` 加上異常名單。
- [x] 7. Notifier：consumer、去重、指標、私訊與附件、`s!CheckWebSubHealth`。（`Data/HelpDescription.txt` 是一般介紹文字、未列逐指令說明，未加 owner 指令。）
- [x] 8. 文件：第 7 節。
- [x] 9. `dotnet build DiscordStreamNotifyBot.sln -c Release`，0 error、不新增 warning。（改動前 baseline：0 warning／0 error；改動後含 `--no-incremental` 全編：0 warning／0 error。）
- [x] 10. 用 `engineering-code-reviewer` 審查整個 diff，修完回報。（無 Blocker；2 Major、7 Minor、5 Nit 已修，regex timeout 未加。）
- [x] 11. 回報使用者：改了哪些檔案、建置結果、哪些項目沒有驗證。提醒使用者自行執行 `graphify update .`。

## 9. 部署後驗證（需要使用者部署）

先部署 Notifier，再部署 Scraper；舊版 Notifier 會把新的通知類型 ACK 後丟棄。

1. 在 Discord 下 `s!CheckWebSubHealth`。
2. 看 Scraper log 的總結那一行：檢查數應該接近 `YoutubeChannelSpider` 的總數，解析失敗應該是 0。
3. 確認收到私訊，異常清單裡有 4.3 節的驗證頻道，原因是 `DeliveryFailing`，複查連結打得開，而且內容和私訊一致。
4. 確認下一輪 Atom fallback 的 log 有處理異常頻道。
5. 確認 Prometheus 抓得到新指標。
6. 隔天 06:00 後確認排程有自動執行。

## 10. 回退

revert 這個分支的 commit 就好。Redis 的 `youtube:websub:delivery-unhealthy` 會在 26 小時後自動過期，也可以手動 `DEL`。不涉及資料庫或 Backend。
