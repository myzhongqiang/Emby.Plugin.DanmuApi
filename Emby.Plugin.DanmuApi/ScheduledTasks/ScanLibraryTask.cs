using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.DanmuApi.Danmu;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace Emby.Plugin.DanmuApi.ScheduledTasks
{
    /// <summary>
    /// Backfill task: scan all movies/episodes that do not have a
    /// danmu sidecar yet (or only the small track) and generate
    /// their danmu. No default trigger — run it manually (or
    /// schedule it nightly) from Dashboard → Scheduled Tasks.
    ///
    /// A large library can have thousands of candidates and a slow
    /// danmu_api costs ~a minute per title, so one run is bounded:
    /// phase 1 does all local-only work (TV-track backfill, legacy
    /// rename — no api calls, no pacing, not counted), phase 2
    /// fetches from danmu_api up to ScanLimitPerRun titles
    /// (default 200, 0 = unlimited), skipping titles recorded as
    /// genuinely not-found within NotFoundRetryDays (default 30).
    /// The rest is deferred to the next run.
    /// </summary>
    public class ScanLibraryTask : IScheduledTask
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger _logger;

        public ScanLibraryTask(ILibraryManager libraryManager, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _logger = logManager.GetLogger(GetType().ToString());
        }

        public string Name => "扫描媒体库生成弹幕";

        public string Key => "DanmuApiScanLibrary";

        public string Description => "扫描缺少弹幕文件的电影/剧集：先本地补齐电视轨/旧名迁移（不调接口），再从 danmu_api 下载（单次上限与找不到跳过天数在插件设置里调整）。";

        public string Category => "Danmu API";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return new List<TaskTriggerInfo>();
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            progress.Report(0);
            var stopwatch = Stopwatch.StartNew();
            var config = Plugin.CurrentConfig;

            var pruned = Plugin.NotFound.Prune(config.NotFoundRetryDays,
                DateTime.UtcNow);
            if (pruned > 0)
            {
                _logger.Info("[DanmuApi] scan task: pruned {0} expired " +
                             "not-found record(s)", pruned);
            }

            var candidates = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Movie", "Episode" }
            }).Where(item => !string.IsNullOrEmpty(item.Path) &&
                             DanmuDownloader.ToVideoInfo(item) != null &&
                             (!DanmuDownloader.HasSidecar(item) ||
                              DanmuDownloader.IsLocalOnly(item)))
              .ToList();

            var plan = ScanPlanner.Plan(candidates, item =>
                DanmuDownloader.IsLocalOnly(item)
                    ? ScanWorkKind.LocalOnly
                    : DanmuDownloader.IsNotFoundSkipped(item)
                        ? ScanWorkKind.SkippedNotFound
                        : ScanWorkKind.ApiDownload,
                config.ScanLimitPerRun);

            _logger.Info("[DanmuApi] scan task: {0} candidate(s) — " +
                         "{1} local-only (TV backfill/migration), " +
                         "{2} api download(s) this run (limit {3}), " +
                         "{4} skipped (not-found within {5} days), " +
                         "{6} deferred to next run",
                candidates.Count, plan.Local.Count, plan.Api.Count,
                config.ScanLimitPerRun <= 0
                    ? "unlimited"
                    : config.ScanLimitPerRun.ToString(),
                plan.SkippedNotFound.Count, config.NotFoundRetryDays,
                plan.Deferred.Count);

            var total = plan.Local.Count + plan.Api.Count;
            var done = 0;
            var localDone = 0;
            var written = 0;
            var notFound = 0;
            var errors = 0;
            var processed = new List<BaseItem>();

            // Phase 1: local-only, fast and free.
            foreach (var item in plan.Local)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var outcome = await DanmuDownloader
                        .DownloadForItemWithOutcomeAsync(item, false, _logger,
                            cancellationToken).ConfigureAwait(false);
                    if (outcome == DanmuDownloader.Outcome.LocalOnly ||
                        outcome == DanmuDownloader.Outcome.Written ||
                        outcome == DanmuDownloader.Outcome.AlreadyExists)
                    {
                        localDone++;
                    }
                    else
                    {
                        errors++;
                    }
                }
                catch (Exception ex)
                {
                    errors++;
                    _logger.Info("[DanmuApi] scan local phase failed for {0}: {1}",
                        item.Name, ex.Message);
                }
                processed.Add(item);
                done++;
                progress.Report(total == 0 ? 100 : (double)done / total * 100);
            }
            if (plan.Local.Count > 0)
            {
                _logger.Info("[DanmuApi] scan task: local phase done, " +
                             "{0}/{1} item(s) in {2:0.0}s",
                    localDone, plan.Local.Count,
                    stopwatch.Elapsed.TotalSeconds);
            }

            // Phase 2: danmu_api downloads, paced, up to the limit.
            var apiDone = 0;
            foreach (var item in plan.Api)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var outcome = await DanmuDownloader
                        .DownloadForItemWithOutcomeAsync(item, false, _logger,
                            cancellationToken).ConfigureAwait(false);
                    switch (outcome)
                    {
                        case DanmuDownloader.Outcome.Written:
                            written++;
                            break;
                        case DanmuDownloader.Outcome.NotFound:
                            notFound++;
                            break;
                        case DanmuDownloader.Outcome.LocalOnly:
                        case DanmuDownloader.Outcome.AlreadyExists:
                            localDone++;
                            break;
                        case DanmuDownloader.Outcome.SkippedNotFound:
                            // Recorded between planning and now (e.g.
                            // by the library-add queue).
                            break;
                        default:
                            errors++;
                            break;
                    }
                }
                catch (Exception ex)
                {
                    errors++;
                    _logger.Info("[DanmuApi] scan failed for {0}: {1}",
                        item.Name, ex.Message);
                }
                processed.Add(item);
                apiDone++;
                done++;
                progress.Report(total == 0 ? 100 : (double)done / total * 100);
                if (apiDone % 50 == 0)
                {
                    _logger.Info("[DanmuApi] scan task progress: {0}/{1} " +
                                 "api item(s), {2} written, {3} not-found, " +
                                 "{4} error(s), elapsed {5:0.0} min",
                        apiDone, plan.Api.Count, written, notFound, errors,
                        stopwatch.Elapsed.TotalMinutes);
                }
            }

            // Re-register picker labels for everything processed:
            // during a long scan the ensure loop started at write
            // time may have expired before the stream entered the
            // list or before the post-scan refresh storm settled.
            // Re-registering extends a running loop's deadline or
            // starts a fresh one (see LibraryAutoDownloader).
            foreach (var item in processed)
            {
                foreach (var tv in new[] { false, true })
                {
                    var sidecar = DanmuService.FindSidecarAss(item.Path, tv);
                    if (string.IsNullOrEmpty(sidecar)) continue;
                    var platform = DanmuService
                        .TryParsePlatformFromSidecarName(
                            System.IO.Path.GetFileName(sidecar));
                    DanmuService.RecordPendingLabel(item.Id, item.Path,
                        sidecar, platform, tv);
                }
            }

            progress.Report(100);
            _logger.Info("[DanmuApi] scan task done in {0:0.0} min: " +
                         "{1} local, {2} written, {3} not-found, " +
                         "{4} skipped-not-found, {5} deferred, {6} error(s)",
                stopwatch.Elapsed.TotalMinutes, localDone, written,
                notFound, plan.SkippedNotFound.Count, plan.Deferred.Count,
                errors);
        }
    }
}
