using Bot = DiscordStreamNotifyBot.Shared.BotState;
using YTApiVideo = Google.Apis.YouTube.v3.Data.Video;

namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    public partial class YoutubeDetectionService
    {
        /// <summary>聊天室窗口期滿後，每一輪檢查有沒有要做最後確認的影片。</summary>
        private async Task CheckChatOnlyWindowsAsync()
        {
            if (Bot.IsDisconnect)
                return;

            foreach (ChatOnlyWindowItem due in _chatOnlyWindow.GetDueForFinalCheck())
            {
                if (Bot.IsDisconnect)
                    break;

                try
                {
                    await ConfirmChatOnlyWindowAsync(due).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // 例外只記錄；尚未標記的下一輪會再試，已標記的之後交給 WebSub。
                    Log.Error(ex.Demystify(), $"ChatOnlyFinalCheck: {due.VideoId}");
                }
            }
        }

        /// <summary>
        /// 期滿最後確認：拿到排程或開台時間就走正常流程，沿用第一次看到時的來源分類；
        /// 仍是聊天室、資料不完整或查不到影片就停止主動輪詢，不再重試。
        /// </summary>
        private async Task ConfirmChatOnlyWindowAsync(ChatOnlyWindowItem due)
        {
            if (IsKnownVideo(due.VideoId))
            {
                _chatOnlyWindow.Remove(due.VideoId);
                return;
            }

            using var claims = _newStreamClaims.CreateBatch();
            if (!claims.TryClaim(due.VideoId))
                return;

            // 取得 claim 後才標記，斷線或 claim 忙時下一輪還能再確認。
            if (!_chatOnlyWindow.TryStartFinalCheck(due.VideoId))
                return;

            YTApiVideo item;
            try
            {
                item = await GetVideoAsync(due.VideoId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Demystify(), $"ChatOnlyFinalCheck-GetVideo: {due.VideoId}");
                return;
            }

            if (item == null)
            {
                // 查不到影片也不移除：之後若又出現，不能因此重開窗口再查一次。
                Log.Info($"聊天室最後確認查無影片，停止主動輪詢：{due.VideoId}");
                return;
            }

            if (await ProcessDiscoveredVideoAsync(due.VideoId, item, due.SourceType).ConfigureAwait(false) is { Completed: true })
            {
                claims.Complete(due.VideoId);
                _chatOnlyWindow.Remove(due.VideoId);
                return;
            }

            Log.Info($"聊天室最後確認仍沒有開台時間，停止主動輪詢：{due.VideoId}");
        }
    }
}
