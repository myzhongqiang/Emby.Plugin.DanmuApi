using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace Emby.Plugin.DanmuApi.Danmu
{
    /// <summary>
    /// Persistent record of titles the automatic pipeline genuinely
    /// found no danmu for (search + match both empty, no network /
    /// rate-limit error involved). A large library has thousands of
    /// titles with no upstream danmu at all; without this record
    /// every scan re-spends ~a minute of danmu_api calls on each of
    /// them. Automatic paths (scan task, library-add queue) skip a
    /// recorded title for NotFoundRetryDays; manual subtitle search
    /// and playback prefetch bypass the skip (the user is waiting /
    /// watching) and clear the record on success.
    ///
    /// Stored as JSON in the plugin data folder. Entries are keyed
    /// by Emby item id AND media path (either matching counts, so a
    /// re-imported item with a new id but the same file, or a moved
    /// file with the same id, is still recognised). Expired entries
    /// are pruned on load/save. Emby-independent for offline tests.
    /// </summary>
    public class NotFoundStore
    {
        [DataContract]
        public class Entry
        {
            [DataMember] public string ItemId { get; set; }
            [DataMember] public string Path { get; set; }
            [DataMember] public string Name { get; set; }
            /// <summary>UTC ticks of the last genuine not-found.</summary>
            [DataMember] public long RecordedAtUtcTicks { get; set; }
        }

        private readonly string _filePath;
        private readonly object _lock = new object();
        private List<Entry> _entries;
        private bool _loaded;

        public NotFoundStore(string filePath)
        {
            _filePath = filePath;
        }

        public string FilePath => _filePath;

        public int Count
        {
            get { lock (_lock) { EnsureLoaded(); return _entries.Count; } }
        }

        /// <summary>True when this title was recorded not-found
        /// within the retry window. retryDays &lt;= 0 disables the
        /// skip entirely (feature off).</summary>
        public bool IsSkipped(string itemId, string path, int retryDays,
            DateTime nowUtc)
        {
            if (retryDays <= 0) return false;
            lock (_lock)
            {
                EnsureLoaded();
                var entry = Find(itemId, path);
                if (entry == null) return false;
                var recorded = new DateTime(entry.RecordedAtUtcTicks,
                    DateTimeKind.Utc);
                return nowUtc - recorded < TimeSpan.FromDays(retryDays);
            }
        }

        /// <summary>Record (or refresh) a genuine not-found.</summary>
        public void Record(string itemId, string path, string name,
            DateTime nowUtc)
        {
            lock (_lock)
            {
                EnsureLoaded();
                var entry = Find(itemId, path);
                if (entry == null)
                {
                    entry = new Entry();
                    _entries.Add(entry);
                }
                if (!string.IsNullOrEmpty(itemId)) entry.ItemId = itemId;
                if (!string.IsNullOrEmpty(path)) entry.Path = path;
                if (!string.IsNullOrEmpty(name)) entry.Name = name;
                entry.RecordedAtUtcTicks = nowUtc.Ticks;
                Save();
            }
        }

        /// <summary>Drop any record for this title (danmu was found
        /// after all). Returns true when something was removed.</summary>
        public bool Clear(string itemId, string path)
        {
            lock (_lock)
            {
                EnsureLoaded();
                var entry = Find(itemId, path);
                if (entry == null) return false;
                _entries.Remove(entry);
                Save();
                return true;
            }
        }

        /// <summary>Remove entries older than the retry window (they
        /// no longer cause a skip, so keeping them only bloats the
        /// file). Returns how many were pruned.</summary>
        public int Prune(int retryDays, DateTime nowUtc)
        {
            if (retryDays <= 0) return 0;
            lock (_lock)
            {
                EnsureLoaded();
                var cutoff = nowUtc - TimeSpan.FromDays(retryDays);
                var removed = _entries.RemoveAll(e =>
                    new DateTime(e.RecordedAtUtcTicks, DateTimeKind.Utc) <= cutoff);
                if (removed > 0) Save();
                return removed;
            }
        }

        private Entry Find(string itemId, string path)
        {
            foreach (var entry in _entries)
            {
                if (!string.IsNullOrEmpty(itemId) &&
                    !string.IsNullOrEmpty(entry.ItemId) &&
                    string.Equals(entry.ItemId, itemId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
                if (!string.IsNullOrEmpty(path) &&
                    !string.IsNullOrEmpty(entry.Path) &&
                    string.Equals(entry.Path, path,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }
            return null;
        }

        private void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            _entries = new List<Entry>();
            try
            {
                if (string.IsNullOrEmpty(_filePath) || !File.Exists(_filePath))
                    return;
                var json = File.ReadAllText(_filePath);
                if (string.IsNullOrWhiteSpace(json)) return;
                var serializer = new DataContractJsonSerializer(
                    typeof(List<Entry>));
                using (var stream = new MemoryStream(
                    Encoding.UTF8.GetBytes(json)))
                {
                    var loaded = serializer.ReadObject(stream) as List<Entry>;
                    if (loaded != null) _entries = loaded;
                }
            }
            catch (Exception)
            {
                // Corrupt/unreadable store must never break downloads:
                // start empty; the next Record rewrites the file.
                _entries = new List<Entry>();
            }
        }

        private void Save()
        {
            try
            {
                if (string.IsNullOrEmpty(_filePath)) return;
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var serializer = new DataContractJsonSerializer(
                    typeof(List<Entry>));
                string json;
                using (var stream = new MemoryStream())
                {
                    serializer.WriteObject(stream, _entries);
                    json = Encoding.UTF8.GetString(stream.ToArray());
                }
                // Write-then-move so a crash mid-save cannot leave a
                // truncated store behind.
                var tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(_filePath)) File.Delete(_filePath);
                File.Move(tmp, _filePath);
            }
            catch (Exception)
            {
                // Persistence is best-effort; in-memory state still
                // applies for this process run.
            }
        }
    }

    /// <summary>How one scan candidate will be handled.</summary>
    public enum ScanWorkKind
    {
        /// <summary>TV backfill / legacy migration from local files:
        /// no danmu_api call, no pacing, not counted by the limit.</summary>
        LocalOnly,
        /// <summary>Needs danmu_api calls.</summary>
        ApiDownload,
        /// <summary>Recorded not-found within the retry window.</summary>
        SkippedNotFound
    }

    public class ScanPlan<T>
    {
        public readonly List<T> Local = new List<T>();
        public readonly List<T> Api = new List<T>();
        public readonly List<T> SkippedNotFound = new List<T>();
        /// <summary>API items beyond this run's limit; a later run
        /// (e.g. the next nightly schedule) picks them up.</summary>
        public readonly List<T> Deferred = new List<T>();
    }

    /// <summary>
    /// Pure scan planning: local-only work first (fast, free), then
    /// API downloads up to the per-run limit. The limit counts only
    /// API items — a library with thousands of missing TV tracks
    /// still gets them all backfilled in one run, while the
    /// expensive upstream work is capped. limit &lt;= 0 = unlimited.
    /// Input order is preserved within each phase.
    /// </summary>
    public static class ScanPlanner
    {
        public static ScanPlan<T> Plan<T>(IList<T> items,
            Func<T, ScanWorkKind> classify, int limit)
        {
            var plan = new ScanPlan<T>();
            if (items == null) return plan;
            foreach (var item in items)
            {
                switch (classify(item))
                {
                    case ScanWorkKind.LocalOnly:
                        plan.Local.Add(item);
                        break;
                    case ScanWorkKind.SkippedNotFound:
                        plan.SkippedNotFound.Add(item);
                        break;
                    default:
                        if (limit > 0 && plan.Api.Count >= limit)
                            plan.Deferred.Add(item);
                        else
                            plan.Api.Add(item);
                        break;
                }
            }
            return plan;
        }
    }
}
