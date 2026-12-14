using System.Collections.Concurrent;
using TableVideo = DiscordStreamNotifyBot.DataBase.Table.Video;

namespace DiscordStreamNotifyBot.Scraper.Detection.Youtube
{
    /// <summary>
    /// 「只有聊天室、還沒有排程或實際開台時間」的影片窗口：從第一次看到起算固定 30 分鐘，
    /// 窗口內跳過主動輪詢，期滿只做一次最後確認；確認仍沒有開台時間就停止主動輪詢，
    /// 之後只等新的 WebSub。期限不隨事件延長，也不會被後到的 WebSub 重開。
    /// </summary>
    internal sealed class YoutubeChatOnlyWindow
    {
        private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly TimeProvider _timeProvider;
        private readonly TimeSpan _window;
        private readonly TimeSpan _idleRetention;

        internal YoutubeChatOnlyWindow(TimeProvider timeProvider, TimeSpan window, TimeSpan idleRetention)
        {
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            if (window <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(window));
            if (idleRetention <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(idleRetention));

            _window = window;
            _idleRetention = idleRetention;
        }

        /// <summary>
        /// 記錄第一次看到聊天室的時間；已存在就只更新最後看到時間，不會延後或重開窗口。
        /// 來源分類只從 Other 升級成兩大箱，時間仍以第一次看到的為準。
        /// </summary>
        internal void Observe(string videoId, TableVideo.YTChannelType sourceType)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

            Entry entry = _entries.GetOrAdd(videoId, _ => new Entry(_timeProvider.GetUtcNow(), sourceType));
            Touch(entry);
            UpgradeSource(entry, sourceType);
        }

        /// <summary>
        /// 排程或 feed 又看到這個 ID：只更新最後看到時間與來源分類，不做任何查詢。
        /// 持續出現的影片因此不會被清掉重開窗口；Holo 排程後到也能把分類補回來。
        /// </summary>
        internal void Touch(string videoId, TableVideo.YTChannelType sourceType = TableVideo.YTChannelType.Other)
        {
            if (!_entries.TryGetValue(videoId, out Entry entry))
                return;

            Touch(entry);
            UpgradeSource(entry, sourceType);
        }

        /// <summary>排程與 Atom 要不要跳過這個 ID：窗口內或已停止都不要再查。</summary>
        internal ChatOnlyPollingAction GetPollingAction(string videoId)
        {
            if (!_entries.TryGetValue(videoId, out Entry entry))
                return ChatOnlyPollingAction.None;

            return Volatile.Read(ref entry.FinalCheckStarted) == 0
                ? ChatOnlyPollingAction.Wait
                : ChatOnlyPollingAction.Stop;
        }

        /// <summary>已過 30 分鐘窗口：期滿前就在跑的延遲重試要停；期滿後的新 WebSub 由呼叫端另外判斷。</summary>
        internal bool IsExpired(string videoId)
            => _entries.TryGetValue(videoId, out Entry entry) && _timeProvider.GetUtcNow() >= entry.FirstSeen + _window;

        /// <summary>
        /// 期滿且還沒開始最後確認的影片。這裡不先標記，讓呼叫端取得 claim 後再標，
        /// 才不會因為斷線或 claim 忙而漏查。
        /// </summary>
        internal IReadOnlyList<ChatOnlyWindowItem> GetDueForFinalCheck()
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            var due = new List<ChatOnlyWindowItem>();
            foreach (KeyValuePair<string, Entry> pair in _entries)
            {
                Entry entry = pair.Value;
                if (now < entry.FirstSeen + _window)
                    continue;
                if (Volatile.Read(ref entry.FinalCheckStarted) != 0)
                    continue;

                due.Add(new ChatOnlyWindowItem(pair.Key, entry.SourceType));
            }

            return due;
        }

        /// <summary>原子取得最後確認的執行權；已有其他流程做過就回傳 false。</summary>
        internal bool TryStartFinalCheck(string videoId)
            => _entries.TryGetValue(videoId, out Entry entry)
                && Interlocked.Exchange(ref entry.FinalCheckStarted, 1) == 0;

        /// <summary>
        /// 後到的 WebSub 在期滿後仍會即時查一次；查到還是聊天室，就等於做過最後確認，不再另排一次。
        /// </summary>
        internal void MarkFinalCheckDone(string videoId)
        {
            if (_entries.TryGetValue(videoId, out Entry entry))
                Interlocked.Exchange(ref entry.FinalCheckStarted, 1);
        }

        /// <summary>影片已正常分類，不用再管這個窗口。</summary>
        internal void Remove(string videoId) => _entries.TryRemove(videoId, out _);

        /// <summary>正常分類時取回窗口並帶出第一次看到的來源分類。</summary>
        internal bool TryRemove(string videoId, out ChatOnlyWindowItem item)
        {
            if (_entries.TryRemove(videoId, out Entry entry))
            {
                item = new ChatOnlyWindowItem(videoId, entry.SourceType);
                return true;
            }

            item = default;
            return false;
        }

        /// <summary>
        /// 喚醒端原本只知道 Other 時，用窗口保存的兩大箱分類補回來；已經有明確來源就不覆蓋。
        /// </summary>
        internal static TableVideo.YTChannelType PreferSavedSource(
            TableVideo.YTChannelType sourceType, TableVideo.YTChannelType savedSource)
            => sourceType == TableVideo.YTChannelType.Other
                && savedSource is TableVideo.YTChannelType.Holo or TableVideo.YTChannelType.Nijisanji
                ? savedSource
                : sourceType;

        /// <summary>
        /// 只清掉超過一天沒再出現在排程、Atom 或事件裡的項目；持續出現的影片會一直被 Touch，不會重開窗口。
        /// </summary>
        internal int RemoveIdle()
        {
            long idleBefore = (_timeProvider.GetUtcNow() - _idleRetention).UtcTicks;
            int removed = 0;
            foreach (KeyValuePair<string, Entry> pair in _entries)
            {
                // 還沒做最後確認的窗口不能先清掉，否則會重開再查一次。
                if (Volatile.Read(ref pair.Value.FinalCheckStarted) == 0)
                    continue;
                if (Volatile.Read(ref pair.Value.LastSeenTicks) > idleBefore)
                    continue;
                if (_entries.TryRemove(pair))
                    removed++;
            }

            return removed;
        }

        private void Touch(Entry entry)
            => Volatile.Write(ref entry.LastSeenTicks, _timeProvider.GetUtcNow().UtcTicks);

        /// <summary>Other 可以被兩大箱的官方排程補成分類，反過來不行。</summary>
        private static void UpgradeSource(Entry entry, TableVideo.YTChannelType sourceType)
        {
            if (entry.SourceType == TableVideo.YTChannelType.Other
                && sourceType is TableVideo.YTChannelType.Holo or TableVideo.YTChannelType.Nijisanji)
            {
                entry.SourceType = sourceType;
            }
        }

        private sealed class Entry(DateTimeOffset firstSeen, TableVideo.YTChannelType sourceType)
        {
            internal DateTimeOffset FirstSeen { get; } = firstSeen;
            internal TableVideo.YTChannelType SourceType { get; set; } = sourceType;
            internal long LastSeenTicks = firstSeen.UtcTicks;

            /// <summary>0 = 還沒做最後確認；1 = 已排定或已完成，之後不再主動輪詢。</summary>
            internal int FinalCheckStarted;
        }
    }

    /// <summary>主動輪詢對聊天室窗口的處置。</summary>
    internal enum ChatOnlyPollingAction
    {
        /// <summary>沒有窗口，照正常流程查。</summary>
        None,

        /// <summary>窗口內，暫時不查。</summary>
        Wait,

        /// <summary>已做過最後確認，不再主動輪詢。</summary>
        Stop,
    }

    /// <summary>期滿要確認的影片與第一次看到時的來源分類。</summary>
    internal readonly record struct ChatOnlyWindowItem(string VideoId, TableVideo.YTChannelType SourceType);
}
