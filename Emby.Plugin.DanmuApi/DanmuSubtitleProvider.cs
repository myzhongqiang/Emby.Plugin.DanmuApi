using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.DanmuApi.Danmu;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Providers;

namespace Emby.Plugin.DanmuApi
{
    /// <summary>
    /// Presents danmu_api results as downloadable ASS subtitles, so any
    /// Emby client can pick the danmu track from the normal subtitle menu
    /// (and Emby's own automatic subtitle download can use it too).
    /// Search lists one entry per source episode (via /search/episodes,
    /// with the /match hit first); GetSubtitles builds the ASS for the
    /// chosen episode id, walking other sources when one serves no danmu.
    /// </summary>
    public class DanmuSubtitleProvider : ISubtitleProvider, IHasOrder
    {
        /// <summary>episodeId -> media path, recorded by Search when the
        /// media already has a .danmu.ass sidecar stamped with that same
        /// episode id, so GetSubtitles can serve the file instead of
        /// downloading the same danmu from the api again.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string>
            SidecarByEpisode = new System.Collections.Concurrent.ConcurrentDictionary<long, string>();

        private readonly ILogger _logger;

        public DanmuSubtitleProvider(ILogManager logManager)
        {
            _logger = logManager.GetLogger(GetType().ToString());
        }

        public string Name => "Danmu API";

        public int Order => 10;

        public IEnumerable<VideoContentType> SupportedMediaTypes => new[]
        {
            VideoContentType.Movie,
            VideoContentType.Episode
        };

        public async Task<IEnumerable<RemoteSubtitleInfo>> Search(SubtitleSearchRequest request,
            CancellationToken cancellationToken)
        {
            var list = new List<RemoteSubtitleInfo>();
            if (request == null) return list;

            // Only answer Chinese subtitle requests, so the provider does
            // not pollute searches for other languages.
            var language = (request.Language ?? string.Empty).Trim();
            if (language.Length > 0 &&
                !language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) &&
                !language.StartsWith("chi", StringComparison.OrdinalIgnoreCase))
            {
                return list;
            }

            if (!Plugin.CreateClient(null).IsConfigured) return list;

            var info = new VideoInfo
            {
                TvShow = request.SeriesName,
                Title = request.Name,
                Season = request.ParentIndexNumber ?? -1,
                Episode = request.IndexNumber ?? -1,
                FileName = string.IsNullOrEmpty(request.MediaPath)
                    ? null
                    : Path.GetFileName(request.MediaPath)
            };

            Action<string> log = msg => _logger.Info("[DanmuApi] {0}", msg);
            var service = Plugin.CreateService(log);
            var matcher = service.Matcher;

            var seen = new HashSet<long>();
            // Online-first and fast: Emby hands us the exact series name /
            // season / episode, so /search/episodes answers in about a
            // second. The /match walk (which can take 40+ s) only runs
            // when search finds nothing at all.
            try
            {
                var results = await matcher.EpisodeSearchResultsAsync(info, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var hit in results)
                {
                    if (seen.Add(hit.EpisodeId)) list.Add(ToRemoteInfo(hit));
                }
            }
            catch (Exception ex)
            {
                _logger.Info("[DanmuApi] subtitle search failed: {0}", ex.Message);
            }

            if (list.Count == 0)
            {
                // The /match walk is the last resort: each candidate
                // can take 40+ s server-side and the old code walked
                // up to 10 of them, so a missing show kept the
                // client's spinner alive until the CLIENT canceled
                // (~60 s) — the "search never returns" complaint.
                // Cap it at 3 candidates inside a 40 s budget and
                // return (possibly empty) cleanly instead.
                try
                {
                    using (var matchBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        matchBudget.CancelAfter(TimeSpan.FromSeconds(40));
                        var triedMatches = 0;
                        foreach (var candidate in Matcher.CandidateFileNames(info))
                        {
                            if (triedMatches >= 3) break;
                            triedMatches++;
                            var match = await Plugin.CreateClient(log)
                                .MatchAsync(candidate, matchBudget.Token).ConfigureAwait(false);
                            if (match != null && match.EpisodeId != 0 && seen.Add(match.EpisodeId))
                            {
                                list.Add(ToRemoteInfo(match));
                                break;
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    _logger.Info("[DanmuApi] subtitle search match fallback exceeded its time budget");
                }
                catch (DanmuApiException ex)
                {
                    _logger.Info("[DanmuApi] subtitle search match failed: {0}", ex.Message);
                }
            }

            // Show how many danmu each platform has. The count goes
            // into the result NAME ("Tencent_DanmuApi（10622条）"):
            // that is the one field every client renders. DownloadCount
            // is deliberately NOT used — clients label it "N 个下载"
            // (downloads), which misreads as a download counter, and
            // the Comment text is not rendered by several clients at
            // all (both verified in the user's client screenshot).
            // Sorting hottest first happens here server-side.
            if (list.Count > 0)
            {
                // Counts used to be fetched one at a time, each a
                // full comment download of 10-30+ s: a single search
                // could pass 2 minutes and the client killed it
                // ("搜不到"). Now: up to 4 counts, 3 at a time, no
                // 429 retries, one 45 s budget for the whole phase —
                // a hit whose count misses the budget is listed
                // without its （N条） instead of sinking the search.
                var client = Plugin.CreateClient(log);
                var counts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
                using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    budget.CancelAfter(TimeSpan.FromSeconds(45));
                    var gate = new SemaphoreSlim(3);
                    var tasks = new List<Task>();
                    var counted = 0;
                    foreach (var hit in list)
                    {
                        if (counted >= 4) break;
                        counted++;
                        long hitId;
                        string ignoredPlatform;
                        if (!DanmuService.TryParseSubtitleId(hit.Id, out hitId, out ignoredPlatform))
                        {
                            continue;
                        }
                        var capturedHit = hit;
                        var capturedId = hitId;
                        tasks.Add(Task.Run(async () =>
                        {
                            var acquired = false;
                            try
                            {
                                await gate.WaitAsync(budget.Token).ConfigureAwait(false);
                                acquired = true;
                                var count = await client.GetCommentCountFastAsync(capturedId,
                                    budget.Token).ConfigureAwait(false);
                                counts[capturedHit.Id] = count;
                                capturedHit.Name = capturedHit.Name + "（" + count + "条）";
                                capturedHit.Comment = (capturedHit.Comment ?? string.Empty) +
                                    " · 共 " + count + " 条弹幕";
                            }
                            catch (Exception ex)
                            {
                                _logger.Info("[DanmuApi] comment count failed for episode {0}: {1}",
                                    capturedId, ex.Message);
                            }
                            finally
                            {
                                if (acquired) gate.Release();
                            }
                        }));
                    }
                    try
                    {
                        await Task.WhenAll(tasks).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Individual failures are logged per hit; the
                        // search itself must still return its results.
                    }
                }
                list.Sort((a, b) =>
                {
                    int ca, cb;
                    var ha = counts.TryGetValue(a.Id, out ca) ? ca : -1;
                    var hb = counts.TryGetValue(b.Id, out cb) ? cb : -1;
                    return hb.CompareTo(ha);
                });
            }

            if (!string.IsNullOrEmpty(request.MediaPath))
            {
                foreach (var hit in list)
                {
                    long hitId;
                    string ignoredPlatform;
                    if (DanmuService.TryParseSubtitleId(hit.Id, out hitId, out ignoredPlatform))
                    {
                        DanmuService.RecordEpisodeMediaPath(hitId, request.MediaPath);
                    }
                }
            }

            // Remember when one of the results is already on disk as
            // this media's sidecar (same api, same episode): the later
            // GetSubtitles for it can be served from the file.
            if (!string.IsNullOrEmpty(request.MediaPath) && list.Count > 0)
            {
                var sidecarEpisodeId = DanmuService.TryReadSidecarEpisodeId(request.MediaPath);
                if (sidecarEpisodeId > 0 && seen.Contains(sidecarEpisodeId))
                {
                    SidecarByEpisode[sidecarEpisodeId] = request.MediaPath;
                    _logger.Info("[DanmuApi] sidecar already holds episode {0} for {1}; " +
                                 "download will reuse it", sidecarEpisodeId, request.MediaPath);
                }
            }

            return list;
        }

        public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
        {
            long episodeId;
            string platform;
            if (!DanmuService.TryParseSubtitleId(id, out episodeId, out platform))
            {
                throw new ArgumentException("Invalid danmu episode id: " + id);
            }

            DanmuService.RecordEpisodePlatform(episodeId, platform);
#if !DANMU_TEST_NORENAME
            DanmuService.RecordPendingRename(episodeId,
                DanmuService.EpisodeMediaPath(episodeId), platform);
#endif
            _logger.Info("[DanmuApi] served download episode {0} platform {1}; " +
                         "watching for Emby's saved file", episodeId, platform);

            // Same api + same episode already downloaded as a sidecar:
            // serve the file, do not hit the api again. The content is
            // re-stamped with the platform first, because the sidecar
            // may predate platform stamping.
            string mediaPath;
            if (SidecarByEpisode.TryGetValue(episodeId, out mediaPath) &&
                DanmuService.TryReadSidecarEpisodeId(mediaPath) == episodeId)
            {
                var sidecar = DanmuService.FindSidecarAss(mediaPath);
                _logger.Info("[DanmuApi] episode {0} already downloaded to {1}, reusing",
                    episodeId, sidecar);
                Plugin.NotFound.Clear(null, mediaPath);
                var text = File.ReadAllText(sidecar);
                text = DanmuService.AddProvenance(text, episodeId, platform);
                MaybeWriteTvSidecar(mediaPath, new DanmuResult
                {
                    EpisodeId = episodeId,
                    Platform = platform,
                    AssText = text
                });
                return new SubtitleResponse
                {
                    Format = "ass",
                    Language = DanmuService.SubtitleLanguage(platform),
                    IsForced = false,
                    Stream = new MemoryStream(new UTF8Encoding(true).GetBytes(text))
                };
            }

            Action<string> log = msg => _logger.Info("[DanmuApi] {0}", msg);
            var service = Plugin.CreateService(log);
            var built = await service.BuildAssForEpisodeAsync(episodeId, cancellationToken)
                .ConfigureAwait(false);

            DanmuService.RecordEpisodePlatform(built.EpisodeId,
                platform ?? built.Platform);
            built.Platform = platform ?? built.Platform;
            built.AssText = DanmuService.AddProvenance(built.AssText, built.EpisodeId,
                built.Platform);
            Plugin.NotFound.Clear(null,
                DanmuService.EpisodeMediaPath(episodeId));
            MaybeWriteTvSidecar(DanmuService.EpisodeMediaPath(episodeId), built);
            var bytes = new UTF8Encoding(true).GetBytes(built.AssText);
            return new SubtitleResponse
            {
                Format = "ass",
                Language = DanmuService.SubtitleLanguage(platform),
                IsForced = false,
                Stream = new MemoryStream(bytes)
            };
        }

        /// <summary>Provider downloads land as the small track (Emby
        /// saves what we serve); the large-font TV track is written
        /// directly beside the media here so both tracks exist after
        /// a manual subtitle download too. Its picker label is
        /// stamped by the entry point's label fixer when the rename
        /// refresh updates the item.</summary>
        private void MaybeWriteTvSidecar(string mediaPath, DanmuResult built)
        {
            try
            {
                if (!Plugin.CurrentConfig.DualDanmuTracks ||
                    string.IsNullOrEmpty(mediaPath) || built == null)
                {
                    return;
                }
                if (DanmuService.FindSidecarAss(mediaPath, tv: true) != null) return;
                var tvText = DanmuService.BuildAssVariant(built,
                    Plugin.CreateAssOptions(tv: true));
                if (string.IsNullOrEmpty(tvText)) return;
                var tvPath = DanmuService.SidecarAssPathForMediaPath(mediaPath,
                    built.EpisodeId, built.Platform, tv: true);
                File.WriteAllText(tvPath, tvText, new UTF8Encoding(true));
                _logger.Info("[DanmuApi] wrote TV danmu track (font {0}) -> {1}",
                    Plugin.CurrentConfig.FontSizeTV, tvPath);
            }
            catch (Exception ex)
            {
                _logger.Info("[DanmuApi] TV danmu track failed: {0}", ex.Message);
            }
        }

        private static RemoteSubtitleInfo ToRemoteInfo(MatchDto match)
        {
            var title = match.AnimeTitle ?? string.Empty;
            if (!string.IsNullOrEmpty(match.EpisodeTitle))
            {
                title = title.Length > 0 ? title + " - " + match.EpisodeTitle : match.EpisodeTitle;
            }
            if (!string.IsNullOrEmpty(match.TypeDescription))
            {
                title += " [" + match.TypeDescription + "]";
            }

            return new RemoteSubtitleInfo
            {
                Id = DanmuService.FormatSubtitleId(match.EpisodeId,
                    DanmuService.ExtractPlatform(match.AnimeTitle)),
                // Short display name in Emby's subtitle lists, telling
                // which platform the danmu is from: "<platform>.DanmuApi"
                // (just "DanmuApi" when the source names no platform).
                // The human-readable title stays in Comment below.
                Name = DanmuService.ExtractPlatform(match.AnimeTitle) != null
                    ? DanmuService.PlatformDisplayName(
                        DanmuService.ExtractPlatform(match.AnimeTitle)) + "_DanmuApi"
                    : "DanmuApi",
                ProviderName = "Danmu API",
                Language = "chi",
                Format = "ass",
                Comment = title
            };
        }
    }
}
