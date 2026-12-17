using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Session;

namespace Emby.Plugin.DanmuApi
{
    /// <summary>
    /// Two triggers, in the user's priority order:
    /// 1) Playback start (primary, online): the moment a movie/episode
    ///    starts playing, fetch its danmu from danmu_api with the fast
    ///    search-first pipeline and cache it as a sidecar — the goal is
    ///    danmu ready within the first seconds of playback. (The
    ///    subtitle provider is the other online path: it streams the
    ///    ASS straight from danmu_api when a client asks for subtitles.)
    /// 2) Library add/update (fallback): queue the item and download
    ///    its danmu from its Emby name/metadata in the background.
    /// </summary>
    public class LibraryAutoDownloader : IServerEntryPoint
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ISessionManager _sessionManager;
        private readonly ISubtitleManager _subtitleManager;
        private readonly ILibraryMonitor _libraryMonitor;
        private readonly IItemRepository _itemRepository;
        private readonly IUserDataManager _userDataManager;
        private readonly IUserManager _userManager;
        private readonly ILogger _logger;
        private readonly ConcurrentQueue<BaseItem> _queue = new ConcurrentQueue<BaseItem>();
        private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly ConcurrentDictionary<string, byte> _inFlight =
            new ConcurrentDictionary<string, byte>();
        private Task _worker;

        public LibraryAutoDownloader(ILibraryManager libraryManager, ISessionManager sessionManager,
            ISubtitleManager subtitleManager, ILibraryMonitor libraryMonitor,
            IItemRepository itemRepository, IUserDataManager userDataManager,
            IUserManager userManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _sessionManager = sessionManager;
            _subtitleManager = subtitleManager;
            _libraryMonitor = libraryMonitor;
            _itemRepository = itemRepository;
            _userDataManager = userDataManager;
            _userManager = userManager;
            _logger = logManager.GetLogger(GetType().ToString());
        }

        /// <summary>
        /// A subtitle downloaded through Emby's remote search gets a
        /// stored stream record (language = the search language, no
        /// title) that never re-reads the file name afterwards —
        /// verified on a real 4.8.1 server: renaming the file, a full
        /// metadata refresh and a library scan all leave the picker
        /// showing "Chinese Simplified (ASS)". The record only goes
        /// away through DeleteSubtitles; after that, a refresh rebuilds
        /// the stream from the renamed file and the picker shows the
        /// file-derived label. The file at the recorded path is already
        /// renamed away, so the delete removes only the record.
        /// </summary>
        private void RebuildSubtitleRecord(string mediaPath, string oldSubtitlePath,
            string newSubtitlePath, string platform = null)
        {
            try
            {
                var items = _libraryManager.GetItemList(
                    new InternalItemsQuery { Path = mediaPath });
                if (items == null || items.Length == 0)
                {
                    _logger.Info("[DanmuApi] stream rebuild: no item found for {0}", mediaPath);
                    return;
                }
                RebuildSubtitleRecord(items[0], oldSubtitlePath, platform, newSubtitlePath);
            }
            catch (Exception ex)
            {
                _logger.Info("[DanmuApi] stream rebuild lookup failed: {0}", ex.Message);
            }
        }

        private int? FindStoredSubtitleIndex(BaseItem item, string subtitlePath)
        {
            var normalized = (subtitlePath ?? string.Empty).Replace('\\', '/');
            foreach (var source in item.GetMediaSources(false, false,
                _libraryManager.GetLibraryOptions(item)))
            {
                foreach (var stream in source.MediaStreams)
                {
                    if (stream.Type == MediaBrowser.Model.Entities.MediaStreamType.Subtitle &&
                        stream.IsExternal &&
                        string.Equals((stream.Path ?? string.Empty).Replace('\\', '/'),
                            normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        return stream.Index;
                    }
                }
            }
            return null;
        }

        private void RebuildSubtitleRecord(BaseItem item, string oldSubtitlePath,
            string platform = null, string newSubtitlePath = null)
        {
            var itemId = item.Id;
            Task.Run(async () =>
            {
                try
                {
                    // Emby writes the downloaded-subtitle record a few
                    // seconds after the file lands, and the rename can
                    // beat it; retry the lookup before giving up.
                    int? streamIndex = null;
                    for (var attempt = 0; attempt < 6 && !streamIndex.HasValue; attempt++)
                    {
                        var current = _libraryManager.GetItemById(itemId) ?? item;
                        streamIndex = FindStoredSubtitleIndex(current, oldSubtitlePath);
                        if (!streamIndex.HasValue)
                        {
                            await Task.Delay(5000, _cts.Token).ConfigureAwait(false);
                        }
                    }

                    if (streamIndex.HasValue)
                    {
                        var current = _libraryManager.GetItemById(itemId) ?? item;
                        await _subtitleManager.DeleteSubtitles(current, streamIndex.Value)
                            .ConfigureAwait(false);
                        _logger.Info("[DanmuApi] removed stale downloaded-subtitle record " +
                                     "(index {0}) for {1}", streamIndex.Value, current.Name);
                        await current.RefreshMetadata(_cts.Token).ConfigureAwait(false);
                        _logger.Info("[DanmuApi] refreshed {0} after subtitle rename",
                            current.Name);
                    }
                    else
                    {
                        _logger.Info("[DanmuApi] stream rebuild: no stored stream for {0}",
                            oldSubtitlePath);
                    }

                    if (!string.IsNullOrEmpty(newSubtitlePath))
                    {
                        await EnsurePickerLabelAsync(itemId, newSubtitlePath, platform)
                            .ConfigureAwait(false);
                        var tvSidecar = Danmu.DanmuService.FindSidecarAss(
                            item.Path, tv: true);
                        if (!string.IsNullOrEmpty(tvSidecar))
                        {
                            await EnsurePickerLabelAsync(itemId, tvSidecar, platform,
                                tv: true).ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Info("[DanmuApi] stream rebuild failed: {0}", ex.Message);
                }
            });
        }

        // Renewable ensure-loop deadlines, keyed by sidecar path.
        // A re-trigger (ItemUpdated, playback start, scan-task
        // completion, label audit) pushes the deadline out
        // instead of being dropped while a loop is running.
        private readonly ConcurrentDictionary<string, DateTime> _labelDeadlines =
            new ConcurrentDictionary<string, DateTime>();

        private void ExtendLabelDeadline(string sidecarPath)
        {
            var until = DateTime.UtcNow.AddSeconds(
                Danmu.LabelStamp.DefaultWindowSeconds);
            _labelDeadlines.AddOrUpdate(sidecarPath, until,
                (key, old) => old > until ? old : until);
        }

        /// <summary>
        /// Emby 4.10's external-subtitle parser normalises the file
        /// name into a known language (zh-CN) plus a Title, so the
        /// rebuilt stream's picker label becomes "Chinese Simplified
        /// (ASS)" with the bracket token (underscore stripped) as
        /// the small line. DisplayTitle is not stored anywhere:
        /// Emby computes it from the stream's Language, and an
        /// unrecognised language renders verbatim. So stamp the
        /// bracket token into BOTH the stored stream's Language
        /// (big line) and Title (small line, exact underscore).
        /// Persistence goes through IItemRepository.SaveMediaStreams
        /// (UpdateItem does not save streams, and a DB-fetched
        /// item's MediaStreams list can be null;
        /// BaseItem.GetMediaStreams() returns the item's own list).
        ///
        /// The loop stays alive for minutes (see LabelStamp
        /// policy): a refresh re-derives the stream from the file
        /// name and wipes the stamp, the library monitor refresh
        /// lands ~90 s after a file change (later under scan
        /// load), and during a mass scan the stream may only
        /// enter the list minutes after the sidecar was written.
        /// The old 10 s x 20 / 2-stable loop exited before all
        /// three, leaving "Chinese Simplified (ASS)" in the
        /// picker (Miller, 2026-12-11). A wipe detected after the
        /// label had been stable extends the deadline; the
        /// nightly audit is the backstop after the hard cap.
        /// </summary>
        private async Task EnsurePickerLabelAsync(Guid itemId, string sidecarPath,
            string platform, bool tv = false)
        {
            var label = Danmu.DanmuService.SubtitleLanguage(platform, tv);
            var normalized = (sidecarPath ?? string.Empty).Replace('\\', '/');
            var started = DateTime.UtcNow;
            ExtendLabelDeadline(sidecarPath);
            var stable = 0;
            var everStamped = false;
            var targetSeen = false;
            while (!_cts.IsCancellationRequested)
            {
                var elapsed = (int)(DateTime.UtcNow - started).TotalSeconds;
                DateTime deadline;
                var deadlineSeconds = _labelDeadlines.TryGetValue(
                        sidecarPath, out deadline)
                    ? (int)(deadline - started).TotalSeconds
                    : Danmu.LabelStamp.DefaultWindowSeconds;
                if (Danmu.LabelStamp.ShouldExit(elapsed, stable, deadlineSeconds))
                {
                    if (!targetSeen)
                    {
                        _logger.Info("[DanmuApi] picker label: stream for {0} " +
                                     "never appeared within {1}s; nightly " +
                                     "audit will retry", sidecarPath, elapsed);
                    }
                    return;
                }
                try
                {
                    // Stagger first checks so a mass scan does not
                    // poll the DB in lockstep for hundreds of items.
                    var delay = elapsed == 0
                        ? 3 + Math.Abs(sidecarPath.GetHashCode() % 5)
                        : Danmu.LabelStamp.NextDelaySeconds(elapsed);
                    await Task.Delay(TimeSpan.FromSeconds(delay), _cts.Token)
                        .ConfigureAwait(false);
                    var fresh = _libraryManager.GetItemById(itemId);
                    if (fresh == null) return;
                    var streams = fresh.GetMediaStreams();
                    if (streams == null) continue;
                    MediaBrowser.Model.Entities.MediaStream target = null;
                    foreach (var stream in streams)
                    {
                        if (stream.Type == MediaBrowser.Model.Entities.MediaStreamType.Subtitle &&
                            stream.IsExternal &&
                            string.Equals((stream.Path ?? string.Empty).Replace('\\', '/'),
                                normalized, StringComparison.OrdinalIgnoreCase))
                        {
                            target = stream;
                            break;
                        }
                    }
                    if (target == null) continue; // rebuild still pending
                    targetSeen = true;
                    // TV track carries IsDefault (when enabled) so
                    // clients that never receive remote commands
                    // (Emby for Android on SHIELD) still start on
                    // it; see LabelStamp.ExpectedIsDefault. It also
                    // takes the lower stream index (NeedsIndexSwap):
                    // IsDefault alone does not drive the server's
                    // default selection under SubtitleMode=Smart,
                    // and remembered selections are by index.
                    var expectedDefault = Danmu.LabelStamp.ExpectedIsDefault(
                        sidecarPath, Plugin.CurrentConfig.TvTrackAsDefault)
                        ?? (tv && Plugin.CurrentConfig.TvTrackAsDefault);
                    MediaBrowser.Model.Entities.MediaStream smallDanmu = null;
                    MediaBrowser.Model.Entities.MediaStream tvDanmu = null;
                    foreach (var stream in streams)
                    {
                        if (stream.Type != MediaBrowser.Model.Entities.MediaStreamType.Subtitle ||
                            !stream.IsExternal ||
                            Danmu.LabelStamp.ExpectedLabel(stream.Path) == null)
                        {
                            continue;
                        }
                        if (Danmu.LabelStamp.IsTvSidecar(stream.Path))
                            tvDanmu = stream;
                        else
                            smallDanmu = stream;
                    }
                    var swapNeeded = smallDanmu != null && tvDanmu != null &&
                        Danmu.LabelStamp.NeedsIndexSwap(smallDanmu.Index,
                            tvDanmu.Index,
                            Plugin.CurrentConfig.TvTrackAsDefault);
                    if (!swapNeeded && !Danmu.LabelStamp.NeedsStamp(
                            target.Language, target.Title, label,
                            target.IsDefault, target.IsForced,
                            expectedDefault))
                    {
                        stable++;
                        continue;
                    }
                    if (everStamped && stable > 0)
                    {
                        // A refresh wiped a previously good stamp:
                        // stay alive longer to catch the next one.
                        ExtendLabelDeadline(sidecarPath);
                        _logger.Info("[DanmuApi] picker label for {0} was " +
                                     "wiped by a refresh; re-stamping {1} (ASS)",
                            fresh.Name, label);
                    }
                    target.Language = label;
                    target.Title = label;
                    target.IsDefault = expectedDefault;
                    target.IsForced = expectedDefault;
                    if (swapNeeded)
                    {
                        var tmp = smallDanmu.Index;
                        smallDanmu.Index = tvDanmu.Index;
                        tvDanmu.Index = tmp;
                    }
                    _itemRepository.SaveMediaStreams(fresh.InternalId, streams,
                        _cts.Token);
                    fresh.MediaStreams = streams;
                    stable = 0;
                    everStamped = true;
                    _logger.Info("[DanmuApi] picker label set to {0} (ASS) for {1}" +
                                 " (IsDefault={2}{3})",
                        label, fresh.Name, expectedDefault,
                        swapNeeded
                            ? ", TV track moved to index " + tvDanmu.Index
                            : string.Empty);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.Info("[DanmuApi] picker label failed: {0}", ex.Message);
                }
            }
        }

        /// <summary>
        /// Backstop for every wipe path the ensure loop cannot
        /// outlast (manual full refresh hours later, stream
        /// entering the list after the loop's hard cap, labels
        /// wiped before this version was installed): walk
        /// movies/episodes, and for any external danmu stream
        /// whose stored Language/Title drifted from the
        /// sidecar-derived label, schedule the label ensurer.
        /// Stream fields only — no file IO unless a fix is
        /// actually scheduled.
        ///
        /// Schedule (Miller, 2026-12-11: every 15 minutes was
        /// too frequent): once shortly after startup (90 s, so
        /// drift from before an upgrade self-heals), then once
        /// a day at LabelAuditHour server-local time (default
        /// 03:00; -1 disables the nightly run, startup audit
        /// still runs).
        /// </summary>
        private async Task LabelAuditLoopAsync()
        {
            try
            {
                LogNextNightlyAudit();
                await Task.Delay(TimeSpan.FromSeconds(90), _cts.Token)
                    .ConfigureAwait(false);
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        await AuditPickerLabelsAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.Info("[DanmuApi] picker label audit failed: {0}",
                            ex.Message);
                    }
                    await WaitForNextNightlyAuditAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // shutting down
            }
        }

        private void LogNextNightlyAudit()
        {
            var hour = Plugin.CurrentConfig.LabelAuditHour;
            var next = Danmu.LabelStamp.NextNightlyAudit(DateTime.Now, hour);
            if (next.HasValue)
            {
                _logger.Info("[DanmuApi] picker label audit: next nightly " +
                             "audit at {0:yyyy-MM-dd HH:mm} local time",
                    next.Value);
            }
            else
            {
                _logger.Info("[DanmuApi] picker label audit: nightly " +
                             "audit disabled (LabelAuditHour={0})", hour);
            }
        }

        /// <summary>Wait until the next nightly audit time,
        /// logging it once (and again only if the configured
        /// hour changes). Wakes every minute to recompute from
        /// the wall clock, so DST shifts and settings changes
        /// take effect without a restart; the audit itself
        /// still runs only once a day.</summary>
        private async Task WaitForNextNightlyAuditAsync()
        {
            DateTime? loggedNext = null;
            var loggedDisabled = false;
            while (!_cts.IsCancellationRequested)
            {
                var hour = Plugin.CurrentConfig.LabelAuditHour;
                var now = DateTime.Now;
                var next = Danmu.LabelStamp.NextNightlyAudit(now, hour);
                if (!next.HasValue)
                {
                    if (!loggedDisabled)
                    {
                        LogNextNightlyAudit();
                        loggedDisabled = true;
                        loggedNext = null;
                    }
                    await Task.Delay(TimeSpan.FromMinutes(1), _cts.Token)
                        .ConfigureAwait(false);
                    continue;
                }
                loggedDisabled = false;
                if (loggedNext != next)
                {
                    LogNextNightlyAudit();
                    loggedNext = next;
                }
                var remaining = next.Value - now;
                if (remaining <= TimeSpan.Zero) return;
                var chunk = remaining < TimeSpan.FromMinutes(1)
                    ? remaining
                    : TimeSpan.FromMinutes(1);
                await Task.Delay(chunk, _cts.Token).ConfigureAwait(false);
            }
        }

        private async Task AuditPickerLabelsAsync()
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Movie", "Episode" }
            });
            var drifted = 0;
            var checkedCount = 0;
            // Danmu items + their stream indexes, for the
            // remembered-selection clearing below.
            var danmuItems =
                new List<KeyValuePair<BaseItem, HashSet<int>>>();
            foreach (var item in items)
            {
                if (_cts.IsCancellationRequested) return;
                if (item == null || string.IsNullOrEmpty(item.Path)) continue;
                var streams = item.GetMediaStreams();
                if (streams == null) continue;
                var needsFix = false;
                int? smallIndex = null;
                int? tvIndex = null;
                foreach (var stream in streams)
                {
                    if (stream.Type != MediaBrowser.Model.Entities.MediaStreamType.Subtitle ||
                        !stream.IsExternal)
                    {
                        continue;
                    }
                    var expected = Danmu.LabelStamp.ExpectedLabel(stream.Path);
                    if (expected == null) continue;
                    if (Danmu.LabelStamp.IsTvSidecar(stream.Path))
                        tvIndex = stream.Index;
                    else
                        smallIndex = stream.Index;
                    if (Danmu.LabelStamp.NeedsStamp(
                            stream.Language, stream.Title, expected,
                            stream.IsDefault, stream.IsForced,
                            Danmu.LabelStamp.ExpectedIsDefault(stream.Path,
                                Plugin.CurrentConfig.TvTrackAsDefault)))
                    {
                        needsFix = true;
                    }
                }
                if (smallIndex.HasValue && tvIndex.HasValue &&
                    Danmu.LabelStamp.NeedsIndexSwap(smallIndex.Value,
                        tvIndex.Value,
                        Plugin.CurrentConfig.TvTrackAsDefault))
                {
                    needsFix = true;
                }
                if (smallIndex.HasValue || tvIndex.HasValue)
                {
                    var indexes = new HashSet<int>();
                    if (smallIndex.HasValue) indexes.Add(smallIndex.Value);
                    if (tvIndex.HasValue) indexes.Add(tvIndex.Value);
                    danmuItems.Add(
                        new KeyValuePair<BaseItem, HashSet<int>>(
                            item, indexes));
                }
                checkedCount++;
                if (needsFix)
                {
                    drifted++;
                    ScheduleLabelFix(item);
                }
                if (checkedCount % 200 == 0)
                {
                    // Yield so a big library audit never monopolises
                    // a thread or hammers the DB in one burst.
                    await Task.Delay(50, _cts.Token).ConfigureAwait(false);
                }
            }
            _logger.Info("[DanmuApi] picker label audit: checked {0} " +
                         "item(s), {1} with drifted danmu labels " +
                         "scheduled for re-stamp", checkedCount, drifted);
            ClearDanmuRememberedSelections(danmuItems);
        }

        /// <summary>
        /// Clear remembered subtitle selections pointing at danmu
        /// tracks (Miller authorised 2026-12-12). Runs as part of
        /// the label audit, i.e. once shortly after startup and
        /// once nightly at LabelAuditHour. The remembered index
        /// (UserItemData.SubtitleStreamIndex, per user + item, not
        /// per device) overrides the server default, so a tablet
        /// selection drags the TV back to the small track.
        /// Selections pointing at non-danmu subtitles and
        /// subtitle-off (-1/null) are preserved. Batched per user:
        /// one GetAllUserData read, one SaveAllUserData write of
        /// only the changed records. User-data errors are logged
        /// and never break the audit.
        /// </summary>
        private void ClearDanmuRememberedSelections(
            List<KeyValuePair<BaseItem, HashSet<int>>> danmuItems)
        {
            if (!Plugin.CurrentConfig.ClearDanmuRememberedSelection)
                return;
            var checkedRecords = 0;
            var cleared = 0;
            var preserved = 0;
            var danmuItemCount = danmuItems == null ? 0 : danmuItems.Count;
            try
            {
                if (_userDataManager == null || _userManager == null ||
                    danmuItemCount == 0)
                {
                    _logger.Info("[DanmuApi] remembered-selection audit: " +
                                 "skipped (danmu items {0}, user data " +
                                 "manager {1}, user manager {2})",
                        danmuItemCount,
                        _userDataManager != null,
                        _userManager != null);
                    return;
                }
                foreach (var user in _userManager.Users)
                {
                    if (_cts.IsCancellationRequested) return;
                    if (user == null) continue;
                    try
                    {
                        // Batched read: all of this user's records
                        // in one call, indexed by user-data key.
                        var all = _userDataManager.GetAllUserData(
                            user.InternalId);
                        var byKey = new Dictionary<string, UserItemData>(
                            StringComparer.OrdinalIgnoreCase);
                        var anyIndexed = false;
                        if (all != null)
                        {
                            foreach (var record in all)
                            {
                                if (record == null ||
                                    string.IsNullOrEmpty(record.Key))
                                {
                                    continue;
                                }
                                byKey[record.Key] = record;
                                if (record.SubtitleStreamIndex.HasValue)
                                    anyIndexed = true;
                            }
                        }
                        if (!anyIndexed) continue;
                        var changed = new List<KeyValuePair<BaseItem, UserItemData>>();
                        var seenKeys = new HashSet<string>(
                            StringComparer.OrdinalIgnoreCase);
                        foreach (var pair in danmuItems)
                        {
                            if (_cts.IsCancellationRequested) return;
                            var item = pair.Key;
                            UserItemData record = null;
                            // NOTE: BaseItem.GetUserDataKey() exists
                            // in the 4.8 compile API but not in the
                            // 4.10.2 runtime; referencing it
                            // JIT-fails the whole audit method. The
                            // UserDataKey property exists in both
                            // but is not always populated on audit
                            // items, hence the GetUserData fallback.
                            var key = item.UserDataKey;
                            if (!string.IsNullOrEmpty(key))
                                byKey.TryGetValue(key, out record);
                            if (record == null)
                            {
                                record = _userDataManager.GetUserData(
                                    user, item);
                                if (record != null &&
                                    !string.IsNullOrEmpty(record.Key))
                                {
                                    UserItemData batched;
                                    if (byKey.TryGetValue(record.Key,
                                            out batched))
                                    {
                                        record = batched;
                                    }
                                }
                            }
                            if (record == null ||
                                !record.SubtitleStreamIndex.HasValue)
                            {
                                continue;
                            }
                            if (!string.IsNullOrEmpty(record.Key) &&
                                !seenKeys.Add(record.Key))
                            {
                                continue;
                            }
                            checkedRecords++;
                            if (Danmu.RememberedSelection.ShouldClear(
                                    record.SubtitleStreamIndex,
                                    pair.Value))
                            {
                                record.SubtitleStreamIndex = null;
                                changed.Add(new KeyValuePair<BaseItem,
                                    UserItemData>(item, record));
                            }
                            else
                            {
                                preserved++;
                            }
                        }
                        // SaveAllUserData threw SQLiteException in
                        // clone testing (it is an import-style bulk
                        // replace); per-record SaveUserData is the
                        // supported path and changed records are
                        // few. Count cleared only after save.
                        foreach (var pair in changed)
                        {
                            try
                            {
                                _userDataManager.SaveUserData(
                                    user, pair.Key, pair.Value,
                                    MediaBrowser.Model.Entities
                                        .UserDataSaveReason.Import,
                                    _cts.Token);
                                cleared++;
                            }
                            catch (Exception ex)
                            {
                                _logger.Info("[DanmuApi] remembered-" +
                                             "selection: save failed " +
                                             "for {0} / {1}: {2}",
                                    user.Name, pair.Key.Name,
                                    ex.Message);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.Info("[DanmuApi] remembered-selection: " +
                                     "clearing failed for user {0}: {1}",
                            user.Name, ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Info("[DanmuApi] remembered-selection: " +
                             "clearing failed: {0}", ex.Message);
                return;
            }
            _logger.Info("[DanmuApi] remembered-selection audit: " +
                         "danmu items {0}, checked {1} record(s) " +
                         "with a remembered index, cleared {2} " +
                         "danmu-pointing, preserved {3}",
                danmuItemCount, checkedRecords, cleared, preserved);
        }

        /// <summary>Tell Emby's library monitor a file changed so the
        /// item's subtitle list refreshes within seconds instead of
        /// waiting for the next filesystem scan cycle.</summary>
        private void NotifyLibraryChanged(string path)
        {
            try
            {
                if (_libraryMonitor != null) _libraryMonitor.ReportFileSystemChanged(path);
            }
            catch (Exception ex)
            {
                _logger.Info("[DanmuApi] library monitor notify failed: {0}", ex.Message);
            }
        }

        public void Run()
        {
            _sessionManager.PlaybackStart += OnPlaybackStart;
            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemUpdated += OnItemUpdated;
            if (_subtitleManager != null)
            {
                _subtitleManager.SubtitlesDownloaded += OnSubtitlesDownloaded;
                _logger.Info("[DanmuApi] subtitle rename hook subscribed");
            }
            else
            {
                _logger.Info("[DanmuApi] WARNING: no ISubtitleManager injected; " +
                             "rename hook unavailable, item-update fallback still active");
            }
            _worker = Task.Run(ProcessQueueAsync);
            Task.Run(WatchPendingRenamesAsync);
            Task.Run(LabelAuditLoopAsync);
            _logger.Info("[DanmuApi] entry point started (PrefetchOnPlayback={0}, AutoDownload={1})",
                Plugin.CurrentConfig.PrefetchOnPlayback, Plugin.CurrentConfig.AutoDownload);
        }

        private void OnPlaybackStart(object sender, PlaybackProgressEventArgs args)
        {
            try
            {
                var item = args != null ? args.Item : null;
                if (item == null || string.IsNullOrEmpty(item.Path)) return;
                if (DanmuDownloader.ToVideoInfo(item) == null) return;

                // A refresh may have wiped the picker label since
                // the last trigger; playback is a cheap moment to
                // re-stamp (also extends a running ensure loop).
                ScheduleLabelFix(item);

                // Device-based danmu track auto-select runs whether
                // or not playback prefetch is enabled.
                ScheduleAutoSelect(args, item);

                if (!Plugin.CurrentConfig.PrefetchOnPlayback) return;
                if (DanmuDownloader.HasSidecar(item) &&
                    !DanmuDownloader.NeedsTvBackfill(item) &&
                    !DanmuDownloader.NeedsLegacyMigration(item)) return;
                if (!_inFlight.TryAdd(item.Path, 0)) return; // already fetching

                _logger.Info("[DanmuApi] playback started, fetching danmu online: {0}", item.Name);
                Task.Run(async () =>
                {
                    try
                    {
                        await DanmuDownloader.DownloadForItemAsync(item, false, _logger,
                            _cts.Token, fast: true).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.Info("[DanmuApi] playback prefetch failed for {0}: {1}",
                            item.Name, ex.Message);
                    }
                    finally
                    {
                        byte ignored;
                        _inFlight.TryRemove(item.Path, out ignored);
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.Info("[DanmuApi] playback prefetch error: {0}", ex.Message);
            }
        }

        private readonly ConcurrentDictionary<string, byte> _autoSelectUnsupportedLogged =
            new ConcurrentDictionary<string, byte>();

        // Overlapping PlaybackStart reports for one session+item
        // supersede the earlier auto-select loop (see
        // AutoSelectLoopRegistry).
        private readonly Danmu.AutoSelectLoopRegistry _autoSelectLoops =
            new Danmu.AutoSelectLoopRegistry();

        /// <summary>
        /// Dual-track auto-select: classify the playing client
        /// (TV vs phone/tablet/web) and switch the session's
        /// subtitle selection to the matching danmu track via
        /// Emby's SetSubtitleStreamIndex remote command. Clients
        /// without remote-command support (Infuse/Reflix/...) are
        /// skipped silently. Delivery is retried and verified for
        /// up to ~150 s (see AutoSelectTrackAsync): one send is not
        /// proof the client switched. If the user changes the
        /// subtitle selection manually in that window, stop —
        /// never fight a manual choice.
        /// </summary>
        private void ScheduleAutoSelect(PlaybackProgressEventArgs args, BaseItem item)
        {
            try
            {
                var config = Plugin.CurrentConfig;
                if (!config.DualDanmuTracks || !config.AutoSelectByDevice) return;
                var session = args.Session;
                var client = args.ClientName ??
                             (session != null ? session.Client : null);
                var deviceName = args.DeviceName ??
                                 (session != null ? session.DeviceName : null);
                var deviceType = session != null ? session.DeviceType : null;
                var deviceClass = Danmu.DeviceClassifier.Classify(
                    client, deviceName, deviceType);

                if (deviceClass == Danmu.DanmuDeviceClass.Unsupported)
                {
                    var key = (client ?? "unknown").ToLowerInvariant();
                    if (_autoSelectUnsupportedLogged.TryAdd(key, 0))
                    {
                        _logger.Info("[DanmuApi] auto-select: client {0} has no " +
                                     "remote-command support; pick the danmu " +
                                     "track manually there", client);
                    }
                    return;
                }
                if (session == null || string.IsNullOrEmpty(session.Id))
                {
                    _logger.Info("[DanmuApi] auto-select: no session for {0}; skipped",
                        item.Name);
                    return;
                }

                var wantTv = deviceClass == Danmu.DanmuDeviceClass.Tv;
                _logger.Info("[DanmuApi] auto-select: client={0} device={1} type={2} " +
                             "-> {3} danmu track for {4}",
                    client, deviceName, deviceType,
                    wantTv ? "TV" : "small", item.Name);

                var sessionId = session.Id;
                var itemId = item.Id;
                var mediaPath = item.Path;
                var generation = _autoSelectLoops.Register(
                    sessionId, itemId.ToString());
                Task.Run(async () =>
                {
                    try
                    {
                        await AutoSelectTrackAsync(sessionId, itemId, mediaPath,
                            wantTv, generation).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.Info("[DanmuApi] auto-select failed: {0}", ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.Info("[DanmuApi] auto-select error: {0}", ex.Message);
            }
        }

        /// <summary>
        /// Send SetSubtitleStreamIndex and verify it took effect,
        /// retrying on a dense-early schedule within a ~150 s
        /// window (AutoSelectRetry.SendOffsetsSeconds: +1/3/6/10/
        /// 15/22/30/45/60/90/120 s). Evidence: 2026-12-10 SHIELD
        /// log, one send at +3 s with no remote controller was
        /// dropped; 2026-12-11 v0.1.25 log, sends at +3/+10 s
        /// landed at ~+15 s in one playback and had not landed
        /// within ~38 s in another — delivery works but is
        /// delayed/inconsistent (client polls / websocket attaches
        /// intermittently), so sends start earlier and denser.
        /// Effect is verified through the session's reported
        /// SubtitleStreamIndex; a manual selection change stops
        /// the loop. If the target track enters the stream list
        /// late, the send schedule starts at first sight.
        /// </summary>
        private async Task AutoSelectTrackAsync(string sessionId, Guid itemId,
            string mediaPath, bool wantTv, int generation)
        {
            var retry = new Danmu.AutoSelectRetry();
            string lastRemoteState = null;
            int? lastTargetIndex = null;
            int? lastCurrentIndex = null;
            var lastSupportsRemote = false;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var nextPollElapsed = Danmu.AutoSelectRetry.SendOffsetsSeconds[0];
            while (nextPollElapsed <= Danmu.AutoSelectRetry.WindowSeconds)
            {
                var waitMs = (int)Math.Max(0,
                    (nextPollElapsed - clock.Elapsed.TotalSeconds) * 1000);
                if (waitMs > 0)
                    await Task.Delay(waitMs, _cts.Token)
                        .ConfigureAwait(false);
                var elapsed = clock.Elapsed.TotalSeconds;

                if (!_autoSelectLoops.IsCurrent(sessionId,
                        itemId.ToString(), generation))
                {
                    _logger.Info("[DanmuApi] auto-select: superseded by a " +
                                 "newer playback start for same session+item; stopped");
                    return;
                }

                SessionInfo session = null;
                foreach (var candidate in _sessionManager.Sessions)
                {
                    if (candidate != null && candidate.Id == sessionId)
                    {
                        session = candidate;
                        break;
                    }
                }
                if (session == null)
                {
                    _logger.Info("[DanmuApi] auto-select: session gone; stopped");
                    return;
                }
                var playing = session.FullNowPlayingItem;
                if (playing != null && playing.Id != itemId)
                {
                    _logger.Info("[DanmuApi] auto-select: session moved to " +
                                 "another item; stopped");
                    return;
                }

                var currentIndex = session.PlayState != null
                    ? session.PlayState.SubtitleStreamIndex
                    : null;
                lastCurrentIndex = currentIndex;

                var item = _libraryManager.GetItemById(itemId);
                if (item == null) return;
                var targetIndex = FindDanmuStreamIndex(item, mediaPath, wantTv);
                if (targetIndex.HasValue) lastTargetIndex = targetIndex;

                var supportsRemote = session.SupportsRemoteControl;
                lastSupportsRemote = supportsRemote;
                var supported = session.SupportedCommands;
                bool? commandSupported = null;
                if (supported != null && supported.Length > 0)
                {
                    commandSupported =
                        Array.IndexOf(supported, "SetSubtitleStreamIndex") >= 0;
                }
                var remoteState = "remoteControl=" + supportsRemote +
                    " setSubtitleStreamIndex=" +
                    (commandSupported.HasValue
                        ? (commandSupported.Value ? "supported" : "not-listed")
                        : "unknown(no command list)");
                if (remoteState != lastRemoteState)
                {
                    _logger.Info("[DanmuApi] auto-select: {0} (current index {1}, " +
                                 "target {2} index {3})",
                        remoteState,
                        currentIndex.HasValue ? currentIndex.Value.ToString() : "null",
                        wantTv ? "TV" : "small",
                        targetIndex.HasValue ? targetIndex.Value.ToString() : "not-in-list-yet");
                    lastRemoteState = remoteState;
                }

                var action = retry.Observe(elapsed, currentIndex,
                    targetIndex, supportsRemote, commandSupported);
                switch (action)
                {
                    case Danmu.AutoSelectAction.Confirmed:
                        _logger.Info("[DanmuApi] auto-select: confirmed {0} danmu " +
                                     "track selected (index {1}) after {2} send(s) " +
                                     "at +{3:0.0}s",
                            wantTv ? "TV" : "small", targetIndex.Value, retry.Sends,
                            elapsed);
                        return;
                    case Danmu.AutoSelectAction.AlreadySelected:
                        _logger.Info("[DanmuApi] auto-select: {0} danmu track " +
                                     "already selected (index {1})",
                            wantTv ? "TV" : "small", targetIndex.Value);
                        return;
                    case Danmu.AutoSelectAction.ManualStop:
                        _logger.Info("[DanmuApi] auto-select: selection changed " +
                                     "manually (baseline {0} -> {1}, target {2}); stopped",
                            retry.BaselineIndex.HasValue
                                ? retry.BaselineIndex.Value.ToString() : "null",
                            currentIndex.HasValue
                                ? currentIndex.Value.ToString() : "null",
                            targetIndex.HasValue
                                ? targetIndex.Value.ToString() : "not-in-list-yet");
                        return;
                    case Danmu.AutoSelectAction.UnsupportedStop:
                        _logger.Info("[DanmuApi] auto-select: remote controller " +
                                     "attached but client does not support " +
                                     "SetSubtitleStreamIndex; skipped");
                        return;
                    case Danmu.AutoSelectAction.Send:
                        // Send even with no controller attached: the
                        // server delivers only if one exists, and a
                        // failure here must never break playback.
                        // Not applied by the next poll -> resend.
                        var command = new GeneralCommand
                        {
                            Name = GeneralCommandType.SetSubtitleStreamIndex.ToString(),
                            Arguments = new System.Collections.Generic.Dictionary<string, string>
                            {
                                { "Index", targetIndex.Value.ToString() }
                            }
                        };
                        await _sessionManager.SendGeneralCommand(sessionId, sessionId,
                            command, _cts.Token).ConfigureAwait(false);
                        _logger.Info("[DanmuApi] auto-select: sent " +
                                     "SetSubtitleStreamIndex {0} ({1} danmu track, " +
                                     "send {2}/{3} at +{4:0.0}s, remoteControl={5})",
                            targetIndex.Value, wantTv ? "TV" : "small",
                            retry.Sends, retry.MaxSends, elapsed, supportsRemote);
                        break;
                    default: // Wait: track not listed yet, or verifying
                        break;
                }

                // Next poll: at the next scheduled send when the
                // target is known; while it is missing, poll
                // frequently so the schedule can start at first
                // sight; after sends are exhausted, verify every
                // 15 s until the window ends.
                var due = retry.NextSendDueElapsedSeconds;
                if (due.HasValue)
                    nextPollElapsed = Math.Max(due.Value, elapsed + 0.5);
                else if (!lastTargetIndex.HasValue)
                    nextPollElapsed = elapsed + (elapsed < 30 ? 2 : 5);
                else
                    nextPollElapsed = elapsed + 15;
            }
            if (!lastTargetIndex.HasValue)
            {
                _logger.Info("[DanmuApi] auto-select: {0} danmu track never appeared " +
                             "in the stream list; gave up (remoteControl={1})",
                    wantTv ? "TV" : "small", lastSupportsRemote);
            }
            else
            {
                _logger.Info("[DanmuApi] auto-select: gave up after {0} send(s); " +
                             "selection still {1}, target {2} index {3}, " +
                             "remoteControl={4} — if remoteControl stayed False, " +
                             "the client never attached a remote controller and " +
                             "server commands cannot be delivered",
                    retry.Sends,
                    lastCurrentIndex.HasValue
                        ? lastCurrentIndex.Value.ToString() : "null",
                    wantTv ? "TV" : "small", lastTargetIndex.Value,
                    lastSupportsRemote);
            }
        }

        /// <summary>Stream index of the small or TV danmu sidecar in
        /// the item's media streams, matched by file path first and
        /// by stamped picker label second.</summary>
        private int? FindDanmuStreamIndex(BaseItem item, string mediaPath, bool wantTv)
        {
            var sidecar = Danmu.DanmuService.FindSidecarAss(mediaPath, wantTv);
            var normalized = (sidecar ?? string.Empty).Replace('\\', '/');
            var streams = item.GetMediaStreams();
            if (streams == null) return null;
            foreach (var stream in streams)
            {
                if (stream.Type != MediaBrowser.Model.Entities.MediaStreamType.Subtitle ||
                    !stream.IsExternal)
                {
                    continue;
                }
                var streamPath = (stream.Path ?? string.Empty).Replace('\\', '/');
                if (normalized.Length > 0 &&
                    string.Equals(streamPath, normalized,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return stream.Index;
                }
            }
            foreach (var stream in streams)
            {
                if (stream.Type != MediaBrowser.Model.Entities.MediaStreamType.Subtitle ||
                    !stream.IsExternal)
                {
                    continue;
                }
                var language = stream.Language ?? string.Empty;
                var isDanmu = language.IndexOf("_DanmuApi",
                    StringComparison.OrdinalIgnoreCase) >= 0 ||
                    language.IndexOf("[DanmuApi]",
                        StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isDanmu) continue;
                // TV[..._DanmuApi] is the TV track; iPad[...] and
                // the legacy chs[...] are the small track.
                var isTv = language.StartsWith("TV[",
                    StringComparison.OrdinalIgnoreCase);
                if (isTv == wantTv) return stream.Index;
            }
            return null;
        }

        private void OnItemAdded(object sender, ItemChangeEventArgs args)
        {
            OnItemChanged(args, true);
        }

        private void OnItemUpdated(object sender, ItemChangeEventArgs args)
        {
            OnItemChanged(args, false);
        }

        private void OnItemChanged(ItemChangeEventArgs args, bool isAdded)
        {
            try
            {
                var item = args != null ? args.Item : null;
                if (item == null || string.IsNullOrEmpty(item.Path)) return;
                if (DanmuDownloader.ToVideoInfo(item) == null) return;
                ScheduleRenameScan(item);
                ScheduleLabelFix(item);
                // Metadata updates NEVER enqueue a danmu download.
                // They fire for every refresh — including the refresh
                // the plugin itself triggers after renaming a
                // downloaded subtitle — and treating them like new
                // arrivals produced the refresh/download loop that
                // saturated danmu_api and stalled library scans.
                // New items are covered by ItemAdded; backfill is
                // the scheduled scan task's job.
                if (!isAdded) return;
                if (!Plugin.CurrentConfig.AutoDownload) return;
                if (DanmuDownloader.HasSidecar(item) &&
                    !DanmuDownloader.NeedsTvBackfill(item) &&
                    !DanmuDownloader.NeedsLegacyMigration(item)) return;

                _queue.Enqueue(item);
                _signal.Release();
            }
            catch (Exception ex)
            {
                _logger.Info("[DanmuApi] auto download queue error: {0}", ex.Message);
            }
        }

        private async Task ProcessQueueAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await _signal.WaitAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                BaseItem item;
                if (!_queue.TryDequeue(out item)) continue;

                try
                {
                    // Let the library scan finish writing metadata first;
                    // /match on a fresh item is wasted work before that.
                    await Task.Delay(TimeSpan.FromSeconds(10), _cts.Token).ConfigureAwait(false);
                    await DanmuDownloader.DownloadForItemAsync(item, false, _logger, _cts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Info("[DanmuApi] auto download failed for {0}: {1}",
                        item.Name, ex.Message);
                }
            }
        }

        public void Dispose()
        {
            _sessionManager.PlaybackStart -= OnPlaybackStart;
            _libraryManager.ItemAdded -= OnItemAdded;
            _libraryManager.ItemUpdated -= OnItemUpdated;
            _cts.Cancel();
            _cts.Dispose();
            _signal.Dispose();
        }

        /// <summary>
        /// Emby saves provider downloads as "&lt;video&gt;.&lt;language&gt;.ass"
        /// (normalising the language), so the picker shows an anonymous
        /// "Chinese Simplified" for every download. Our ASS carries a
        /// provenance stamp with episode id + platform, so rename such a
        /// file to "&lt;video&gt;.&lt;platform&gt;.DanmuApi.ass" — Emby's file
        /// watcher then re-reads it and the picker shows the platform.
        /// Triggered by the SubtitlesDownloaded event, and again on item
        /// updates as a fallback in case the event does not fire. Every
        /// step is logged so a failure says where it stopped.
        /// </summary>
        private void OnSubtitlesDownloaded(object sender, SubtitleDownloadEventArgs args)
        {
            try
            {
                if (args == null)
                {
                    _logger.Info("[DanmuApi] SubtitlesDownloaded fired with no args");
                    return;
                }

                _logger.Info("[DanmuApi] SubtitlesDownloaded: provider={0} item={1} language={2}",
                    args.Provider, args.Item != null ? args.Item.Name : "(null)", args.Language);
                if (args.Item == null || string.IsNullOrEmpty(args.Item.Path)) return;

                var item = args.Item;
                Task.Run(async () =>
                {
                    try
                    {
                        // Let Emby finish writing/closing the file.
                        await Task.Delay(1500, _cts.Token).ConfigureAwait(false);
                        RenameDownloadedDanmu(item);
                    }
                    catch (Exception ex)
                    {
                        _logger.Info("[DanmuApi] subtitle rename failed for {0}: {1}",
                            item.Name, ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.Info("[DanmuApi] subtitle download hook error: {0}", ex.Message);
            }
        }

        private readonly ConcurrentDictionary<string, DateTime> _renameScans =
            new ConcurrentDictionary<string, DateTime>();

        private readonly ConcurrentDictionary<string, byte> _labelFixes =
            new ConcurrentDictionary<string, byte>();

        /// <summary>
        /// Pipeline downloads (library scan task, auto-download queue,
        /// playback prefetch) write the sidecar file directly, so no
        /// rename/rebuild path runs for them — but Emby still derives
        /// the subtitle stream from the file name, which on 4.10 loses
        /// the bracket label the same way. Any library update for an
        /// item that has a DanmuApi sidecar therefore schedules the
        /// label-ensurer for it (at most one loop per item at a time);
        /// the loop is a no-op once the label is right.
        /// </summary>
        private void ScheduleLabelFix(BaseItem item)
        {
            string sidecar;
            string tvSidecar;
            try
            {
                sidecar = Danmu.DanmuService.FindSidecarAss(item.Path);
                tvSidecar = Danmu.DanmuService.FindSidecarAss(item.Path, tv: true);
            }
            catch (Exception)
            {
                return;
            }
            if (string.IsNullOrEmpty(sidecar) && string.IsNullOrEmpty(tvSidecar)) return;
            if (string.IsNullOrEmpty(sidecar)) sidecar = tvSidecar;

            string platform = null;
            try
            {
                using (var reader = new System.IO.StreamReader(sidecar))
                {
                    var buffer = new char[4096];
                    var read = reader.Read(buffer, 0, buffer.Length);
                    var head = new string(buffer, 0, read);
                    platform = Danmu.DanmuService.TryParseStampPlatform(head);
                    if (platform == null)
                    {
                        var episodeId = Danmu.DanmuService.TryParseProvenance(head);
                        if (episodeId != 0)
                        {
                            platform = Danmu.DanmuService
                                .RecordedEpisodePlatform(episodeId);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Stamp unreadable; fall through to the file name.
            }
            if (platform == null)
            {
                // The sidecar name itself carries the platform;
                // without this the label would be the generic
                // DanmuApi token and the audit would (correctly)
                // keep flagging it as drifted forever.
                platform = Danmu.DanmuService.TryParsePlatformFromSidecarName(
                    System.IO.Path.GetFileName(sidecar));
            }
            StartLabelEnsure(item.Id, item.Path, sidecar, platform,
                Danmu.DanmuService.IsTvSidecarName(
                    System.IO.Path.GetFileName(sidecar)));
            if (!string.IsNullOrEmpty(tvSidecar) &&
                !string.Equals(tvSidecar, sidecar, StringComparison.OrdinalIgnoreCase))
            {
                StartLabelEnsure(item.Id, item.Path, tvSidecar, platform, tv: true);
            }
        }

        /// <summary>Run the label-ensurer for one item unless one is
        /// already running for it. Returns true when a loop was
        /// started.</summary>
        private bool StartLabelEnsure(Guid itemId, string mediaPath,
            string sidecarPath, string platform, bool tv = false)
        {
            // Keyed by sidecar path so small and TV label loops for
            // one item run independently. A re-trigger while a
            // loop is running extends its deadline instead of
            // being dropped.
            ExtendLabelDeadline(sidecarPath);
            if (!_labelFixes.TryAdd(sidecarPath, 0)) return false;
            Task.Run(async () =>
            {
                try
                {
                    await EnsurePickerLabelAsync(itemId, sidecarPath, platform, tv)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Info("[DanmuApi] label fix failed for {0}: {1}",
                        mediaPath, ex.Message);
                }
                finally
                {
                    byte ignored;
                    _labelFixes.TryRemove(sidecarPath, out ignored);
                    DateTime ignoredDeadline;
                    _labelDeadlines.TryRemove(sidecarPath, out ignoredDeadline);
                }
            });
            return true;
        }

        /// <summary>Fallback trigger: any library update for a video
        /// re-checks its folder for a not-yet-renamed danmu download
        /// (throttled to once per 15 s per item).</summary>
        private void ScheduleRenameScan(BaseItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.Path)) return;
            var now = DateTime.UtcNow;
            DateTime last;
            if (_renameScans.TryGetValue(item.Path, out last) &&
                (now - last).TotalSeconds < 15)
            {
                return;
            }

            _renameScans[item.Path] = now;
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(2000, _cts.Token).ConfigureAwait(false);
                    RenameDownloadedDanmu(item);
                }
                catch (Exception ex)
                {
                    _logger.Info("[DanmuApi] subtitle rename scan failed for {0}: {1}",
                        item.Name, ex.Message);
                }
            });
        }

        private void RenameDownloadedDanmu(BaseItem item)
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(item.Path);
            var dirs = new System.Collections.Generic.List<string>();
            var mediaDir = System.IO.Path.GetDirectoryName(item.Path);
            if (!string.IsNullOrEmpty(mediaDir)) dirs.Add(mediaDir);
            try
            {
                var metaDir = item.GetInternalMetadataPath();
                if (!string.IsNullOrEmpty(metaDir) && !dirs.Contains(metaDir)) dirs.Add(metaDir);
            }
            catch (Exception)
            {
                // Media folder only.
            }

            foreach (var dir in dirs)
            {
                if (!System.IO.Directory.Exists(dir)) continue;
                // No wildcard pattern built from the file name (stems can
                // contain brackets): list all .ass files and filter.
                foreach (var file in System.IO.Directory.GetFiles(dir))
                {
                    var name = System.IO.Path.GetFileName(file);
                    if (!name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith(".ass", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (name.EndsWith("_DanmuApi.ass", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".DanmuApi.ass", StringComparison.OrdinalIgnoreCase) ||
                        name.IndexOf("_DanmuApi].chs.ass",
                            StringComparison.OrdinalIgnoreCase) >= 0 ||
                        Danmu.DanmuService.IsTvSidecarName(name))
                    {
                        continue; // already carries the platform in its name
                    }

                    string head;
                    try
                    {
                        using (var reader = new System.IO.StreamReader(file))
                        {
                            var buffer = new char[4096];
                            var read = reader.Read(buffer, 0, buffer.Length);
                            head = new string(buffer, 0, read);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Info("[DanmuApi] cannot read {0}: {1}", file, ex.Message);
                        continue;
                    }

                    var episodeId = Danmu.DanmuService.TryParseProvenance(head);
                    if (episodeId == 0) continue; // not one of ours

                    var platform = Danmu.DanmuService.TryParseStampPlatform(head) ??
                                   Danmu.DanmuService.RecordedEpisodePlatform(episodeId);
                    if (string.IsNullOrEmpty(platform))
                    {
                        _logger.Info("[DanmuApi] downloaded danmu {0} has episode stamp " +
                                     "but no platform anywhere; cannot rename", file);
                        continue;
                    }

                    var target = Danmu.DanmuService.SidecarAssPathForMediaPath(
                        item.Path, episodeId, platform);
                    if (string.Equals(file, target, StringComparison.OrdinalIgnoreCase)) continue;
                    if (System.IO.File.Exists(target)) System.IO.File.Delete(target);
                    System.IO.File.Move(file, target);
                    _logger.Info("[DanmuApi] renamed downloaded subtitle {0} -> {1}",
                        file, target);
                    NotifyLibraryChanged(target);
                    RebuildSubtitleRecord(item, file, platform, target);
                }
            }
        }

        /// <summary>
        /// The reliable rename trigger: Emby 4.8 fires neither
        /// SubtitlesDownloaded nor ItemUpdated for a manual subtitle
        /// download (verified in the user's log), so this loop polls
        /// the pending-rename registry the provider fills at serve time
        /// and renames the file Emby saved as soon as it appears.
        /// </summary>
        private async Task WatchPendingRenamesAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token).ConfigureAwait(false);
                    foreach (var pendingLabel in Danmu.DanmuService.SnapshotPendingLabels())
                    {
                        var labelAge = DateTime.UtcNow - pendingLabel.WrittenAtUtc;
                        if (labelAge.TotalMinutes > 15)
                        {
                            _logger.Info("[DanmuApi] label watch expired for {0}",
                                pendingLabel.MediaPath);
                            Danmu.DanmuService.CompletePendingLabel(pendingLabel);
                            continue;
                        }

                        if (StartLabelEnsure(pendingLabel.ItemId, pendingLabel.MediaPath,
                            pendingLabel.SidecarPath, pendingLabel.Platform,
                            pendingLabel.Tv))
                        {
                            Danmu.DanmuService.CompletePendingLabel(pendingLabel);
                        }
                    }

                    foreach (var pending in Danmu.DanmuService.SnapshotPendingRenames())
                    {
                        var age = DateTime.UtcNow - pending.ServedAtUtc;
                        if (age.TotalMinutes > 15)
                        {
                            _logger.Info("[DanmuApi] rename watch expired for episode {0} ({1})",
                                pending.EpisodeId, pending.MediaPath);
                            Danmu.DanmuService.CompletePendingRename(pending);
                            continue;
                        }

                        if (TryRenameServedFile(pending))
                        {
                            Danmu.DanmuService.CompletePendingRename(pending);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.Info("[DanmuApi] rename watcher error: {0}", ex.Message);
                }
            }
        }

        private bool TryRenameServedFile(Danmu.DanmuService.PendingRename pending)
        {
            var dir = System.IO.Path.GetDirectoryName(pending.MediaPath);
            if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) return false;
            var stem = System.IO.Path.GetFileNameWithoutExtension(pending.MediaPath);

            foreach (var file in System.IO.Directory.GetFiles(dir))
            {
                var name = System.IO.Path.GetFileName(file);
                if (!name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) ||
                    !name.EndsWith(".ass", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("].ass", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("_DanmuApi.ass", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".DanmuApi.ass", StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOf("_DanmuApi].chs.ass",
                        StringComparison.OrdinalIgnoreCase) >= 0 ||
                    Danmu.DanmuService.IsTvSidecarName(name))
                {
                    continue;
                }

                string head;
                try
                {
                    using (var reader = new System.IO.StreamReader(file))
                    {
                        var buffer = new char[4096];
                        var read = reader.Read(buffer, 0, buffer.Length);
                        head = new string(buffer, 0, read);
                    }
                }
                catch (Exception)
                {
                    continue; // still being written; try again next pass
                }

                if (Danmu.DanmuService.TryParseProvenance(head) != pending.EpisodeId) continue;

                var platform = Danmu.DanmuService.TryParseStampPlatform(head) ?? pending.Platform;
                if (string.IsNullOrEmpty(platform))
                {
                    _logger.Info("[DanmuApi] served file {0} has no platform; cannot rename", file);
                    return true; // nothing more to wait for
                }

                var target = Danmu.DanmuService.SidecarAssPathForMediaPath(
                    pending.MediaPath, pending.EpisodeId, platform);
                if (string.Equals(file, target, StringComparison.OrdinalIgnoreCase)) return true;
                if (System.IO.File.Exists(target)) System.IO.File.Delete(target);
                System.IO.File.Move(file, target);
                _logger.Info("[DanmuApi] renamed downloaded subtitle {0} -> {1}", file, target);
                NotifyLibraryChanged(target);
                RebuildSubtitleRecord(pending.MediaPath, file, target, platform);
                return true;
            }

            return false;
        }
    }
}
