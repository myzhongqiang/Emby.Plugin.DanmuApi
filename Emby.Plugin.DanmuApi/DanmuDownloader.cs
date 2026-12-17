using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.DanmuApi.Danmu;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.DanmuApi
{
    /// <summary>
    /// Downloads danmu for one library item from danmu_api and writes the
    /// sidecar files next to the video:
    ///   &lt;video&gt;.episode=&lt;id&gt;.DanmuApi.ass — ASS subtitle; Emby shows
    ///     "episode=&lt;id&gt;.DanmuApi" as its display name
    ///   &lt;video&gt;.episode=&lt;id&gt;.DanmuApi.xml — raw Bilibili XML
    /// (The pre-0.1.4 &lt;video&gt;.danmu.ass name is still recognised.)
    /// Shared by the library-event auto downloader and the scan task.
    /// </summary>
    public static class DanmuDownloader
    {
        // danmu_api matching is slow and sequential server-side too;
        // serialize sidecar downloads plugin-wide (one at a time).
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        /// <summary>Pacing for automatic downloads: pause between
        /// titles (RequestIntervalSeconds, default 10) and back
        /// off after 429/403 (RateLimitBackoffSeconds, default
        /// 120). Shared by the library queue, the scan task and
        /// queued playback prefetch — all funnel through
        /// DownloadForItemAsync. Manual provider search/download
        /// never touches this gate.</summary>
        internal static readonly PacingGate Pace = new PacingGate();

        /// <summary>Result of one automatic download attempt, for
        /// scan-task accounting. The bool wrapper below keeps the
        /// old callers working.</summary>
        public enum Outcome
        {
            /// <summary>Danmu sidecar written from danmu_api.</summary>
            Written,
            /// <summary>Already had danmu; nothing to do.</summary>
            AlreadyExists,
            /// <summary>Local-only work done (TV backfill / legacy
            /// rename); no danmu_api call.</summary>
            LocalOnly,
            /// <summary>Genuinely no danmu upstream; recorded in the
            /// not-found store.</summary>
            NotFound,
            /// <summary>Skipped: recorded not-found within the retry
            /// window.</summary>
            SkippedNotFound,
            /// <summary>Network / HTTP / config error; NOT recorded,
            /// retried next time.</summary>
            Error
        }

        /// <summary>True when the item only needs local work (small
        /// track present, TV track missing/outdated or legacy name):
        /// scan phase 1, never counted against the per-run limit.</summary>
        public static bool IsLocalOnly(BaseItem item)
        {
            return item != null && !string.IsNullOrEmpty(item.Path) &&
                   DanmuService.FindSidecarAss(item.Path) != null &&
                   (NeedsTvBackfill(item) || NeedsLegacyMigration(item));
        }

        /// <summary>True when automatic paths should skip this item
        /// because it was genuinely not-found recently.</summary>
        public static bool IsNotFoundSkipped(BaseItem item)
        {
            if (item == null) return false;
            return Plugin.NotFound.IsSkipped(item.Id.ToString(), item.Path,
                Plugin.CurrentConfig.NotFoundRetryDays, DateTime.UtcNow);
        }

        /// <summary>True when the item already has a danmu sidecar
        /// (new episode-named or legacy .danmu.ass), or any sibling
        /// .ass carrying the plugin's stamp (a provider download
        /// Emby saved moments ago that is not renamed yet).</summary>
        public static bool HasSidecar(BaseItem item)
        {
            return item != null && !string.IsNullOrEmpty(item.Path) &&
                   (DanmuService.FindSidecarAss(item.Path) != null ||
                    DanmuService.HasStampedSidecar(item.Path));
        }

        /// <summary>True when the small danmu track exists but the
        /// large-font TV track is missing (dual tracks enabled).
        /// Backfill is local-only (saved XML / small ASS), so scan,
        /// ItemAdded and playback prefetch may all run it without
        /// touching danmu_api.</summary>
        public static bool NeedsTvBackfill(BaseItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.Path) ||
                !Plugin.CurrentConfig.DualDanmuTracks ||
                DanmuService.FindSidecarAss(item.Path) == null)
            {
                return false;
            }
            var tv = DanmuService.FindSidecarAss(item.Path, tv: true);
            if (tv == null) return true;
            // FontSizeTV changed since this TV track was generated:
            // regenerate it (local XML/ASS, no api call) so the
            // settings page value actually takes effect on scan.
            var size = DanmuService.TryReadAssFontSize(tv);
            return size > 0 && size != Plugin.CurrentConfig.FontSizeTV;
        }

        /// <summary>True when the small track still carries the
        /// pre-dual-track legacy name ("chs[..._DanmuApi]") and
        /// should be renamed to the iPad form so the picker shows
        /// "iPad[..._DanmuApi] (ASS)". Local file rename only.</summary>
        public static bool NeedsLegacyMigration(BaseItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.Path)) return false;
            var existing = DanmuService.FindSidecarAss(item.Path);
            return existing != null &&
                   DanmuService.IsLegacySidecarName(Path.GetFileName(existing));
        }

        public static VideoInfo ToVideoInfo(BaseItem item)
        {
            var info = new VideoInfo
            {
                Title = item.Name,
                FileName = string.IsNullOrEmpty(item.Path) ? null : Path.GetFileName(item.Path)
            };

            var episode = item as Episode;
            if (episode != null)
            {
                info.TvShow = episode.SeriesName;
                info.Season = episode.ParentIndexNumber ?? -1;
                info.Episode = episode.IndexNumber ?? -1;
            }
            else if (item is Movie)
            {
                info.Episode = -1;
                info.Season = -1;
            }
            else
            {
                return null;
            }
            return info;
        }

        /// <summary>Returns true when a danmu ASS was written (or already
        /// existed and overwrite was off). With fast=true the search-first
        /// online pipeline is used (playback-time prefetch).</summary>
        public static async Task<bool> DownloadForItemAsync(BaseItem item, bool overwrite,
            ILogger logger, CancellationToken cancellationToken, bool fast = false)
        {
            var outcome = await DownloadForItemWithOutcomeAsync(item, overwrite,
                logger, cancellationToken, fast).ConfigureAwait(false);
            return outcome == Outcome.Written ||
                   outcome == Outcome.AlreadyExists ||
                   outcome == Outcome.LocalOnly;
        }

        public static async Task<Outcome> DownloadForItemWithOutcomeAsync(
            BaseItem item, bool overwrite, ILogger logger,
            CancellationToken cancellationToken, bool fast = false)
        {
            var info = ToVideoInfo(item);
            if (info == null || string.IsNullOrEmpty(item.Path))
                return Outcome.Error;

            var existing = DanmuService.FindSidecarAss(item.Path);
            if (!overwrite && existing != null && !NeedsTvBackfill(item) &&
                !NeedsLegacyMigration(item))
            {
                logger.Info("[DanmuApi] skip, danmu already exists: {0}", existing);
                return Outcome.AlreadyExists;
            }
            if (!overwrite && existing == null && DanmuService.HasStampedSidecar(item.Path))
            {
                logger.Info("[DanmuApi] skip, stamped danmu sidecar already exists for {0}", item.Path);
                return Outcome.AlreadyExists;
            }

            var config = Plugin.CurrentConfig;
            // TV backfill from local files needs no api configuration.
            if (existing == null &&
                string.IsNullOrEmpty((config.ApiBaseUrl ?? string.Empty).Trim()))
            {
                logger.Info("[DanmuApi] ApiBaseUrl not configured, skipping danmu for {0}", item.Path);
                return Outcome.Error;
            }

            // Not-found skip: automatic paths only. Playback
            // prefetch (fast) bypasses — the user is watching this
            // title right now, and a success clears the record.
            if (!overwrite && !fast && existing == null &&
                IsNotFoundSkipped(item))
            {
                logger.Info("[DanmuApi] skip, no danmu found recently " +
                            "(retry after {0} days): {1}",
                    Plugin.CurrentConfig.NotFoundRetryDays, item.Name);
                return Outcome.SkippedNotFound;
            }

            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!overwrite && existing != null)
                {
                    // Small track present: migrate the legacy name
                    // and/or backfill the TV track, local files
                    // only, never a danmu_api call — and never
                    // paced, since nothing upstream is touched.
                    var smallPath = MigrateLegacySidecar(item, existing, logger);
                    if (NeedsTvBackfill(item))
                    {
                        return BackfillTvSidecar(item, smallPath, logger)
                            ? Outcome.LocalOnly
                            : Outcome.Error;
                    }
                    return Outcome.LocalOnly;
                }
                // Real danmu_api work: honour the pacing window
                // (pause between automatic titles; longer after a
                // 429/403). First title after startup runs at once.
                Action<string> paceLog = msg => logger.Info("[DanmuApi] {0}", msg);
                await Pace.WaitTurnAsync(paceLog, cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    return await DownloadForItemLockedAsync(item, info, overwrite, config,
                        logger, cancellationToken, fast).ConfigureAwait(false);
                }
                finally
                {
                    Pace.MarkItemFinished(TimeSpan.FromSeconds(
                        Math.Max(0, Plugin.CurrentConfig.RequestIntervalSeconds)));
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        private static async Task<Outcome> DownloadForItemLockedAsync(BaseItem item, VideoInfo info,
            bool overwrite, Configuration.PluginConfiguration config,
            ILogger logger, CancellationToken cancellationToken, bool fast)
        {
            if (!overwrite && DanmuService.FindSidecarAss(item.Path) != null)
                return Outcome.AlreadyExists;
            if (!overwrite && DanmuService.HasStampedSidecar(item.Path))
                return Outcome.AlreadyExists;

            Action<string> log = msg => logger.Info("[DanmuApi] {0}", msg);
            var service = Plugin.CreateAutomaticService(log);
            DanmuResult built;
            try
            {
                built = fast
                    ? await service.BuildForVideoFastAsync(info, cancellationToken).ConfigureAwait(false)
                    : await service.BuildForVideoAsync(info, cancellationToken).ConfigureAwait(false);
            }
            catch (DanmuApiException ex)
            {
                // Network / timeout / 429 / 403 / server error: never
                // recorded as not-found, retried next time.
                logger.Info("[DanmuApi] no usable danmu for {0}: {1}", item.Name, ex.Message);
                return Outcome.Error;
            }

            if (built == null)
            {
                if (service.Matcher.ErrorCount > 0)
                {
                    // Some danmu_api calls failed outright, so
                    // "empty" is not proof that no danmu exists.
                    logger.Info("[DanmuApi] no match for {0} (with {1} api " +
                                "error(s); not recorded as not-found)",
                        item.Name, service.Matcher.ErrorCount);
                    return Outcome.Error;
                }
                logger.Info("[DanmuApi] no match for {0}; recording " +
                            "not-found (automatic retry after {1} days)",
                    item.Name, Plugin.CurrentConfig.NotFoundRetryDays);
                Plugin.NotFound.Record(item.Id.ToString(), item.Path,
                    item.Name, DateTime.UtcNow);
                return Outcome.NotFound;
            }

            DanmuService.RecordEpisodePlatform(built.EpisodeId, built.Platform);
            built.AssText = DanmuService.AddProvenance(built.AssText, built.EpisodeId,
                built.Platform);
            var assPath = DanmuService.SidecarAssPathForMediaPath(item.Path, built.EpisodeId,
                built.Platform);
            // UTF-8 with BOM, same as the Kodi plugin: some renderers fall
            // back to a legacy Chinese charset without it and garble text.
            File.WriteAllText(assPath, built.AssText, new UTF8Encoding(true));
            logger.Info("[DanmuApi] wrote {0} danmu ({1} / {2}) -> {3}",
                built.Count, built.AnimeTitle, built.EpisodeTitle, assPath);
            DanmuService.RecordPendingLabel(item.Id, item.Path, assPath, built.Platform);
            if (config.DualDanmuTracks)
            {
                WriteTvSidecar(item, built, logger);
            }

            if (config.SaveXml)
            {
                try
                {
                    var client = Plugin.CreateAutomaticClient(log);
                    var xml = await client.GetCommentXmlAsync(built.EpisodeId, cancellationToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(xml))
                    {
                        var xmlPath = assPath.Substring(0, assPath.Length - ".ass".Length) + ".xml";
                        File.WriteAllText(xmlPath, xml, new UTF8Encoding(true));
                    }
                }
                catch (Exception ex)
                {
                    logger.Info("[DanmuApi] xml sidecar failed for {0}: {1}", item.Name, ex.Message);
                }
            }
            Plugin.NotFound.Clear(item.Id.ToString(), item.Path);
            return Outcome.Written;
        }

        /// <summary>Rename a legacy "chs[..._DanmuApi]" small
        /// sidecar (and its XML sibling) to the iPad name, queue
        /// its picker label, and return the resulting path.
        /// Non-legacy names pass through unchanged.</summary>
        public static string MigrateLegacySidecar(BaseItem item, string smallAssPath,
            ILogger logger)
        {
            try
            {
                if (!DanmuService.IsLegacySidecarName(Path.GetFileName(smallAssPath)))
                {
                    return smallAssPath;
                }
                var platform = DanmuService.TryParsePlatformFromSidecarName(
                    Path.GetFileName(smallAssPath));
                var episodeId = DanmuService.TryReadSidecarEpisodeId(item.Path);
                var target = DanmuService.SidecarAssPathForMediaPath(item.Path,
                    episodeId, platform);
                if (string.Equals(smallAssPath, target,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return smallAssPath;
                }
                if (File.Exists(target)) File.Delete(target);
                File.Move(smallAssPath, target);
                logger.Info("[DanmuApi] migrated legacy danmu sidecar {0} -> {1}",
                    smallAssPath, target);
                var oldXml = smallAssPath.Substring(0,
                    smallAssPath.Length - ".ass".Length) + ".xml";
                var newXml = target.Substring(0,
                    target.Length - ".ass".Length) + ".xml";
                if (File.Exists(oldXml) && !File.Exists(newXml))
                {
                    File.Move(oldXml, newXml);
                }
                DanmuService.RecordPendingLabel(item.Id, item.Path, target, platform);
                return target;
            }
            catch (Exception ex)
            {
                logger.Info("[DanmuApi] legacy sidecar migration failed for {0}: {1}",
                    item.Name, ex.Message);
                return smallAssPath;
            }
        }

        /// <summary>Write the large-font TV sidecar for a freshly
        /// downloaded result and queue its picker label.</summary>
        public static bool WriteTvSidecar(BaseItem item, DanmuResult built, ILogger logger)
        {
            try
            {
                var tvText = DanmuService.BuildAssVariant(built, Plugin.CreateAssOptions(tv: true));
                if (string.IsNullOrEmpty(tvText)) return false;
                var tvPath = DanmuService.SidecarAssPathForMediaPath(item.Path,
                    built.EpisodeId, built.Platform, tv: true);
                File.WriteAllText(tvPath, tvText, new UTF8Encoding(true));
                logger.Info("[DanmuApi] wrote TV danmu track (font {0}) -> {1}",
                    Plugin.CurrentConfig.FontSizeTV, tvPath);
                DanmuService.RecordPendingLabel(item.Id, item.Path, tvPath,
                    built.Platform, tv: true);
                return true;
            }
            catch (Exception ex)
            {
                logger.Info("[DanmuApi] TV danmu track failed for {0}: {1}",
                    item.Name, ex.Message);
                return false;
            }
        }

        /// <summary>Generate the TV track for an item that already
        /// has the small track, from the saved XML sidecar when
        /// present (full regeneration at TV font size), else by
        /// rescaling the small ASS. No danmu_api call either way.</summary>
        public static bool BackfillTvSidecar(BaseItem item, string smallAssPath,
            ILogger logger)
        {
            try
            {
                var platform = DanmuService.TryParsePlatformFromSidecarName(
                    Path.GetFileName(smallAssPath));
                var episodeId = DanmuService.TryReadSidecarEpisodeId(item.Path);
                string head = null;
                try
                {
                    using (var reader = new StreamReader(smallAssPath))
                    {
                        var buffer = new char[4096];
                        var read = reader.Read(buffer, 0, buffer.Length);
                        head = new string(buffer, 0, read);
                    }
                }
                catch (Exception)
                {
                    // Stamp unreadable; filename platform may suffice.
                }
                if (platform == null && head != null)
                {
                    platform = DanmuService.TryParseStampPlatform(head);
                }
                if (episodeId == 0 && head != null)
                {
                    episodeId = DanmuService.TryParseProvenance(head);
                }

                var tvOptions = Plugin.CreateAssOptions(tv: true);
                string tvText = null;
                var xmlPath = FindXmlSidecar(item.Path, smallAssPath);
                if (xmlPath != null)
                {
                    var comments = AssConverter.ParseDanmuXml(File.ReadAllText(xmlPath));
                    if (comments.Count > 0)
                    {
                        int lineCount;
                        tvText = AssConverter.CommentsToAss(comments, tvOptions,
                            out lineCount);
                        if (lineCount == 0) tvText = null;
                        else logger.Info(
                            "[DanmuApi] TV backfill from XML {0}: {1} comments -> {2} lines",
                            xmlPath, comments.Count, lineCount);
                    }
                }
                if (tvText == null)
                {
                    tvText = AssConverter.RescaleFontSize(
                        File.ReadAllText(smallAssPath), tvOptions.FontSize);
                    logger.Info("[DanmuApi] TV backfill by rescaling {0}", smallAssPath);
                }
                tvText = DanmuService.AddProvenance(tvText, episodeId, platform);

                var tvPath = DanmuService.SidecarAssPathForMediaPath(item.Path,
                    episodeId, platform, tv: true);
                File.WriteAllText(tvPath, tvText, new UTF8Encoding(true));
                logger.Info("[DanmuApi] wrote TV danmu track (font {0}, backfill) -> {1}",
                    tvOptions.FontSize, tvPath);
                DanmuService.RecordPendingLabel(item.Id, item.Path, tvPath,
                    platform, tv: true);
                return true;
            }
            catch (Exception ex)
            {
                logger.Info("[DanmuApi] TV backfill failed for {0}: {1}",
                    item.Name, ex.Message);
                return false;
            }
        }

        private static string FindXmlSidecar(string mediaPath, string smallAssPath)
        {
            try
            {
                var sibling = smallAssPath.Substring(0,
                    smallAssPath.Length - ".ass".Length) + ".xml";
                if (File.Exists(sibling)) return sibling;
                var dir = Path.GetDirectoryName(mediaPath);
                var stem = Path.GetFileNameWithoutExtension(mediaPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
                foreach (var file in Directory.GetFiles(dir, "*.xml"))
                {
                    var name = Path.GetFileName(file);
                    if (name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) &&
                        name.IndexOf("danmu", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return file;
                    }
                }
            }
            catch (Exception)
            {
                // No XML; caller falls back to rescaling the ASS.
            }
            return null;
        }
}
}
