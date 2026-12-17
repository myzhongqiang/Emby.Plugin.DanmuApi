using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Plugin.DanmuApi.Danmu
{
    /// <summary>Orchestrates matching + comment download + ASS building,
    /// with the multi-source fallback proven in the Kodi plugin: a source
    /// can list an episode yet serve zero comments, so walk up to 6
    /// episode ids for the same episode until one has danmu.</summary>
    public class DanmuService
    {
        private readonly DanmuApiClient _api;
        private readonly Matcher _matcher;
        private readonly AssOptions _assOptions;
        private readonly System.Action<string> _log;

        public DanmuService(DanmuApiClient api, AssOptions assOptions, System.Action<string> log = null)
        {
            _api = api;
            _assOptions = assOptions ?? new AssOptions();
            _log = log ?? (msg => { });
            _matcher = new Matcher(api, _log);
        }

        public Matcher Matcher => _matcher;

        private bool _automaticPacing;

        /// <summary>Automatic-download mode (library queue, scan
        /// task, playback prefetch): a 429/403 aborts the title at
        /// once so the pacing gate can pause before the next one,
        /// instead of walking more sources against a server that
        /// just rate-limited us. Manual provider searches keep
        /// the forgiving walk (429 already rethrew there).</summary>
        public bool AutomaticPacing
        {
            get { return _automaticPacing; }
            set
            {
                _automaticPacing = value;
                _matcher.AbortOnRateLimit = value;
            }
        }

        /// <summary>Fetch comments for one episode id and build the ASS.
        /// Throws DanmuApiException when the episode has no comments.</summary>
        public async Task<DanmuResult> BuildAssForEpisodeAsync(long episodeId,
            CancellationToken cancellationToken)
        {
            var result = await _api.GetCommentsAsync(episodeId, cancellationToken).ConfigureAwait(false);

            var assFromServer = result as string;
            if (assFromServer != null)
            {
                var count = CountOccurrences(assFromServer, "Dialogue:");
                var ass = AssConverter.ApplyOpacityToAss(assFromServer, _assOptions.OpacityPercent);
                if (count == 0)
                {
                    throw new DanmuApiException("No danmu comments for episode " + episodeId) { IsNoComments = true };
                }
                return new DanmuResult
                {
                    EpisodeId = episodeId,
                    AssText = AddProvenance(ass, episodeId),
                    Count = count
                };
            }

            var comments = (List<CommentDto>)result;
            int lineCount;
            var text = AssConverter.CommentsToAss(comments, _assOptions, out lineCount);
            if (lineCount == 0)
            {
                throw new DanmuApiException("No danmu comments for episode " + episodeId) { IsNoComments = true };
            }
            return new DanmuResult
            {
                EpisodeId = episodeId,
                AssText = AddProvenance(text, episodeId),
                Count = lineCount
            };
        }

        /// <summary>Build the same danmu at a different font size
        /// (the TV track). Regenerates from the raw comments when
        /// they are available so row layout is recomputed for the
        /// larger font; falls back to rescaling the small ASS when
        /// the server answered ASS text directly.</summary>
        public static string BuildAssVariant(DanmuResult result, AssOptions options)
        {
            if (result == null || options == null) return null;
            string text;
            if (result.Comments != null && result.Comments.Count > 0)
            {
                int lineCount;
                text = AssConverter.CommentsToAss(result.Comments, options, out lineCount);
                if (lineCount == 0) return null;
            }
            else
            {
                text = AssConverter.RescaleFontSize(result.AssText, options.FontSize);
                text = AssConverter.ApplyOpacityToAss(text, options.OpacityPercent);
            }
            return AddProvenance(text, result.EpisodeId, result.Platform);
        }

        /// <summary>Full pipeline for a video (automatic downloads and
        /// the library scan task): collect the matched episode plus
        /// other sources' entries for the same episode (up to 8 ids),
        /// fetch each one's danmu, and keep the one with the MOST
        /// comments — the hottest source wins, per the user's rule for
        /// unattended downloads. Returns null when nothing matches.
        /// </summary>
        public async Task<DanmuResult> BuildForVideoAsync(VideoInfo info, CancellationToken cancellationToken)
        {
            _matcher.ResetErrors();
            var firstMatch = await _matcher.AutoMatchAsync(info, cancellationToken).ConfigureAwait(false);
            if (firstMatch == null) return null;

            var episodeIds = new List<long>();
            var titles = new Dictionary<long, MatchDto>();
            if (firstMatch.EpisodeId != 0)
            {
                episodeIds.Add(firstMatch.EpisodeId);
                titles[firstMatch.EpisodeId] = firstMatch;
            }

            var searchResults = await _matcher.EpisodeSearchResultsAsync(info, cancellationToken)
                .ConfigureAwait(false);
            foreach (var hit in searchResults)
            {
                if (hit.EpisodeId != 0 && !episodeIds.Contains(hit.EpisodeId))
                {
                    episodeIds.Add(hit.EpisodeId);
                    titles[hit.EpisodeId] = hit;
                }
            }

            DanmuApiException lastError = null;
            var sawRealError = false;
            DanmuResult best = null;
            var tried = 0;
            foreach (var episodeId in episodeIds)
            {
                if (tried >= 8) break;
                tried++;
                try
                {
                    var built = await BuildAssForEpisodeAsync(episodeId, cancellationToken)
                        .ConfigureAwait(false);
                    MatchDto match;
                    if (titles.TryGetValue(episodeId, out match))
                    {
                        built.AnimeTitle = match.AnimeTitle;
                        built.EpisodeTitle = match.EpisodeTitle;
                        built.Platform = ExtractPlatform(match.AnimeTitle);
                    }
                    _log("candidate episode " + episodeId + " (" + built.Platform +
                         "): " + built.Count + " danmu");
                    if (best == null || built.Count > best.Count) best = built;
                }
                catch (DanmuApiException ex)
                {
                    // A 429 (after the client's own retries) means the
                    // server asked us to slow down; fetching more sources
                    // would only burn more of the per-minute quota.
                    if (ex.IsRateLimited ||
                        (AutomaticPacing && ex.IsForbidden)) throw;
                    _log("episode " + episodeId + " unusable: " + ex.Message);
                    if (!ex.IsNoComments) sawRealError = true;
                    lastError = ex;
                }
            }

            if (best != null)
            {
                _log("picked episode " + best.EpisodeId + " (" + best.Platform +
                     ") with " + best.Count + " danmu (most of " + tried + " candidates)");
                return best;
            }
            if (lastError != null && (sawRealError ||
                                       _matcher.ErrorCount > 0))
            {
                throw lastError;
            }
            return null;
        }

        /// <summary>Fast pipeline used at playback time: /search/episodes
        /// results first (about a second), walking sources until one has
        /// comments; only when search finds nothing at all does it fall
        /// back to the full /match pipeline.</summary>
        public async Task<DanmuResult> BuildForVideoFastAsync(VideoInfo info, CancellationToken cancellationToken)
        {
            _matcher.ResetErrors();
            var hits = await _matcher.EpisodeSearchResultsAsync(info, cancellationToken)
                .ConfigureAwait(false);
            if (hits.Count == 0)
            {
                return await BuildForVideoAsync(info, cancellationToken).ConfigureAwait(false);
            }

            DanmuApiException lastError = null;
            var sawRealError = false;
            var tried = 0;
            foreach (var hit in hits)
            {
                if (tried >= 6) break;
                tried++;
                try
                {
                    var built = await BuildAssForEpisodeAsync(hit.EpisodeId, cancellationToken)
                        .ConfigureAwait(false);
                    built.AnimeTitle = hit.AnimeTitle;
                    built.EpisodeTitle = hit.EpisodeTitle;
                    built.Platform = ExtractPlatform(hit.AnimeTitle);
                    return built;
                }
                catch (DanmuApiException ex)
                {
                    if (ex.IsRateLimited ||
                        (AutomaticPacing && ex.IsForbidden)) throw;
                    _log("episode " + hit.EpisodeId + " unusable: " + ex.Message);
                    if (!ex.IsNoComments) sawRealError = true;
                    lastError = ex;
                }
            }

            if (lastError != null && (sawRealError ||
                                       _matcher.ErrorCount > 0))
            {
                throw lastError;
            }
            return null;
        }

        /// <summary>episodeId -> platform for danmu this process has
        /// served or downloaded, so the rename-after-download hook can
        /// learn the platform even from files whose stamp predates
        /// platform stamping.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string>
            EpisodePlatforms = new System.Collections.Concurrent.ConcurrentDictionary<long, string>();

        public static void RecordEpisodePlatform(long episodeId, string platform)
        {
            if (episodeId > 0 && !string.IsNullOrEmpty(platform))
            {
                EpisodePlatforms[episodeId] = platform;
            }
        }

        public static string RecordedEpisodePlatform(long episodeId)
        {
            string platform;
            return episodeId > 0 && EpisodePlatforms.TryGetValue(episodeId, out platform)
                ? platform
                : null;
        }

        // ---- pending rename registry ----------------------------------
        // Emby 4.8 raises neither SubtitlesDownloaded nor ItemUpdated
        // when a remote subtitle is downloaded and saved (verified in
        // the user's server log), so the provider records each serve
        // here and the entry point's own timer watches the item folder
        // for the file Emby saves, then renames it.

        public sealed class PendingRename
        {
            public string MediaPath;
            public long EpisodeId;
            public string Platform;
            public System.DateTime ServedAtUtc;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingRename>
            PendingRenames = new System.Collections.Concurrent.ConcurrentDictionary<string, PendingRename>();

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string>
            EpisodeMediaPaths = new System.Collections.Concurrent.ConcurrentDictionary<long, string>();

        public static void RecordEpisodeMediaPath(long episodeId, string mediaPath)
        {
            if (episodeId > 0 && !string.IsNullOrEmpty(mediaPath))
            {
                EpisodeMediaPaths[episodeId] = mediaPath;
            }
        }

        public static string EpisodeMediaPath(long episodeId)
        {
            string path;
            return episodeId > 0 && EpisodeMediaPaths.TryGetValue(episodeId, out path)
                ? path
                : null;
        }

        public static void RecordPendingRename(long episodeId, string mediaPath, string platform)
        {
            if (episodeId <= 0 || string.IsNullOrEmpty(mediaPath)) return;
            PendingRenames[mediaPath + "|" + episodeId] = new PendingRename
            {
                MediaPath = mediaPath,
                EpisodeId = episodeId,
                Platform = platform,
                ServedAtUtc = System.DateTime.UtcNow
            };
        }

        public static System.Collections.Generic.List<PendingRename> SnapshotPendingRenames()
        {
            return new System.Collections.Generic.List<PendingRename>(PendingRenames.Values);
        }

        public static void CompletePendingRename(PendingRename pending)
        {
            PendingRename ignored;
            PendingRenames.TryRemove(pending.MediaPath + "|" + pending.EpisodeId, out ignored);
        }

        // ---- pending picker-label registry ----------------------------
        // Pipeline downloads write the sidecar directly; nothing else
        // reliably raises an episode-level ItemUpdated afterwards
        // (the library monitor refreshes the season folder), so the
        // downloader records each write here and the entry point's
        // timer picks it up and stamps the 4.8-style label onto the
        // stored subtitle stream once Emby has derived it.

        public sealed class PendingLabel
        {
            public System.Guid ItemId;
            public string MediaPath;
            public string SidecarPath;
            public string Platform;
            public bool Tv;
            public System.DateTime WrittenAtUtc;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingLabel>
            PendingLabels = new System.Collections.Concurrent.ConcurrentDictionary<string, PendingLabel>();

        public static void RecordPendingLabel(System.Guid itemId, string mediaPath,
            string sidecarPath, string platform, bool tv = false)
        {
            if (itemId == System.Guid.Empty || string.IsNullOrEmpty(mediaPath) ||
                string.IsNullOrEmpty(sidecarPath))
            {
                return;
            }
            // Keyed by sidecar path: the small and TV tracks of one
            // item are labelled independently.
            PendingLabels[sidecarPath] = new PendingLabel
            {
                ItemId = itemId,
                MediaPath = mediaPath,
                SidecarPath = sidecarPath,
                Platform = platform,
                Tv = tv,
                WrittenAtUtc = System.DateTime.UtcNow
            };
        }

        public static System.Collections.Generic.List<PendingLabel> SnapshotPendingLabels()
        {
            return new System.Collections.Generic.List<PendingLabel>(PendingLabels.Values);
        }

        public static void CompletePendingLabel(PendingLabel pending)
        {
            PendingLabel ignored;
            PendingLabels.TryRemove(pending.SidecarPath, out ignored);
        }

        // ---- subtitle-provider id / language encoding ------------------
        //
        // Emby saves a downloaded subtitle next to the video as
        // "<video>.<SubtitleResponse.Language>.ass" (appending .0/.1
        // counters on collisions) and derives the entry shown in the
        // subtitle picker from that file name: a bare language code
        // renders as just the language name ("Chinese Simplified"),
        // while extra dot tokens become the title. So the download's
        // Language is composed as "chi.<platform>.DanmuApi", making the
        // picker show the platform instead of an anonymous language.

        /// <summary>Opaque provider id carrying episode + platform.</summary>
        public static string FormatSubtitleId(long episodeId, string platform)
        {
            return string.IsNullOrEmpty(platform)
                ? episodeId.ToString()
                : episodeId + ":" + platform;
        }

        public static bool TryParseSubtitleId(string id, out long episodeId, out string platform)
        {
            episodeId = 0;
            platform = null;
            if (string.IsNullOrEmpty(id)) return false;
            var parts = id.Split(':');
            if (!long.TryParse(parts[0], out episodeId))
            {
                // Emby clients post "<hash>_<language>_<our id>"; some
                // flows hand us the id with the language segment still
                // attached ("zh-CN_16416:tencent"). Retry with the tail
                // after the last underscore.
                var cut = id.LastIndexOf('_');
                if (cut > 0 && cut < id.Length - 1)
                {
                    return TryParseSubtitleId(id.Substring(cut + 1),
                        out episodeId, out platform);
                }
                return false;
            }
            if (parts.Length > 1 && parts[1].Length > 0) platform = parts[1];
            return true;
        }

        /// <summary>Language value for the download response. Emby
        /// saves downloads as "&lt;video&gt;.&lt;Language&gt;.ass" and
        /// its external-subtitle parser shows the first dot token of
        /// the file name verbatim when it is not a known language
        /// (verified on a real 4.8.1 server), so the whole display
        /// string "chs[&lt;Platform&gt;_DanmuApi]" travels as ONE
        /// token: the saved file is already named so the picker shows
        /// "chs[Tencent_DanmuApi] (ASS)".</summary>
        public static string SubtitleLanguage(string platform, bool tv = false)
        {
#if DANMU_TEST_OLDLANG
            // Test-only: forces Emby to save the download under a
            // plain language name so the watcher's rename + record
            // rebuild fallback can be exercised end to end.
            return "chi";
#else
            // Device name in the language position, per the user's
            // final label format: "iPad[Tencent_DanmuApi] (ASS)" on
            // tablet/phone, "TV[Tencent_DanmuApi] (ASS)" on TV.
            var device = tv ? "TV" : "iPad";
            return string.IsNullOrEmpty(platform)
                ? device + "[DanmuApi]"
                : device + "[" + PlatformDisplayName(platform) + "_DanmuApi]";
#endif
        }

        /// <summary>True for the large-font TV sidecar name
        /// ("&lt;stem&gt;.TV[&lt;Platform&gt;_DanmuApi].chs.ass"; the
        /// interim "_DanmuApiTV]" suffix form is also recognised).</summary>
        public static bool IsTvSidecarName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            return fileName.IndexOf(".TV[", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                   fileName.IndexOf("_DanmuApiTV]",
                       System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>True for the pre-dual-track legacy small sidecar
        /// name ("&lt;stem&gt;.chs[&lt;Platform&gt;_DanmuApi].chs.ass"),
        /// which is the iPad track under its old name and gets
        /// renamed to the iPad form during migration.</summary>
        public static bool IsLegacySidecarName(string fileName)
        {
            return !string.IsNullOrEmpty(fileName) &&
                   fileName.IndexOf(".chs[", System.StringComparison.OrdinalIgnoreCase) >= 0 &&
                   fileName.IndexOf("_DanmuApi]",
                       System.StringComparison.OrdinalIgnoreCase) >= 0 &&
                   !IsTvSidecarName(fileName);
        }

        /// <summary>Platform key from a canonical sidecar file name
        /// ("chs[Tencent_DanmuApi].chs.ass" -&gt; "Tencent"), or null.</summary>
        public static string TryParsePlatformFromSidecarName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return null;
            var match = System.Text.RegularExpressions.Regex.Match(fileName,
                @"(?:chs|iPad|TV)\[([A-Za-z0-9]+)_DanmuApi(TV)?\]");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>Platform key from a danmu_api anime title: sources
        /// name their entries "...【type】from &lt;platform&gt;" (tencent,
        /// bilibili, iqiyi, youku, migu, ...). Sanitised for use in a
        /// file name; null when the title has no such suffix.</summary>
        public static string ExtractPlatform(string animeTitle)
        {
            if (string.IsNullOrEmpty(animeTitle)) return null;
            var match = System.Text.RegularExpressions.Regex.Match(animeTitle,
                @"from\s+([A-Za-z0-9_\-]+)\s*$");
            if (!match.Success) return null;
            var platform = match.Groups[1].Value.Trim();
            return platform.Length > 0 ? platform : null;
        }

        // ---- provenance: recognising our own danmu files ---------------

        /// <summary>Stamp the ASS with the danmu_api episode it came
        /// from, as a comment line inside [Script Info]. This is how the
        /// plugin later recognises "this file already is the danmu from
        /// my api for exactly this episode" and skips re-downloading.</summary>
        public static string AddProvenance(string assText, long episodeId, string platform = null)
        {
            if (string.IsNullOrEmpty(assText) || episodeId <= 0) return assText;
            var stamp = "; DanmuApi episodeId=" + episodeId +
                        (string.IsNullOrEmpty(platform) ? string.Empty : " platform=" + platform);
            var existing = System.Text.RegularExpressions.Regex.Match(assText,
                @";\s*DanmuApi episodeId=\d+( platform=\S+)?");
            if (existing.Success)
            {
                // Re-stamp in place (e.g. adding the platform once known).
                return assText.Substring(0, existing.Index) + stamp +
                       assText.Substring(existing.Index + existing.Length);
            }
            const string marker = "[Script Info]";
            var idx = assText.IndexOf(marker, System.StringComparison.Ordinal);
            if (idx < 0) return assText;
            var insertAt = idx + marker.Length;
            return assText.Insert(insertAt, "\n" + stamp);
        }

        /// <summary>Platform recorded in an ASS provenance stamp, or
        /// null when the stamp (or file) carries none.</summary>
        public static string TryParseStampPlatform(string assText)
        {
            if (string.IsNullOrEmpty(assText)) return null;
            var match = System.Text.RegularExpressions.Regex.Match(assText,
                @";\s*DanmuApi episodeId=\d+ platform=(\S+)");
            return match.Success ? match.Groups[1].Value : null;
        }

        public static long TryParseProvenance(string assText)
        {
            if (string.IsNullOrEmpty(assText)) return 0;
            var match = System.Text.RegularExpressions.Regex.Match(assText,
                @";\s*DanmuApi episodeId=(\d+)");
            long id;
            return match.Success && long.TryParse(match.Groups[1].Value, out id) ? id : 0;
        }

        /// <summary>Canonical sidecar path for a media file:
        /// &lt;video&gt;.&lt;platform&gt;.DanmuApi.ass, so Emby's subtitle list
        /// shows "&lt;platform&gt;.DanmuApi" — short, and tells which source
        /// the danmu came from. Without a known platform it is
        /// &lt;video&gt;.DanmuApi.ass. Which episode it was is stamped
        /// inside the file (provenance), not in the name.</summary>
        /// <summary>Platform key capitalised for display: "tencent" -&gt; "Tencent".</summary>
        public static string PlatformDisplayName(string platform)
        {
            if (string.IsNullOrEmpty(platform)) return platform;
            return char.ToUpperInvariant(platform[0]) + platform.Substring(1);
        }

        public static string SidecarAssPathForMediaPath(string mediaPath, long episodeId,
            string platform = null, bool tv = false)
        {
            if (string.IsNullOrEmpty(mediaPath)) return null;
            // File name mirrors the picker label: device name in
            // the language position, platform inside the bracket:
            // "<stem>.iPad[Tencent_DanmuApi].chs.ass" /
            // "<stem>.TV[Tencent_DanmuApi].chs.ass". The trailing
            // ".chs" keeps Emby recognising Chinese; the label
            // stamper sets the exact Language regardless.
            var device = tv ? "TV" : "iPad";
            var title = string.IsNullOrEmpty(platform)
                ? "DanmuApi"
                : PlatformDisplayName(platform) + "_DanmuApi";
            // Trailing ".chs" token (0.1.15): Emby 4.10's parser
            // tokenises the file name, keeps only a KNOWN language
            // code as Language and moves the rest to the stream
            // Title, so a bare ".chs[<P>_DanmuApi].ass" ends up with
            // Language null and a bare "(ASS)" picker label there.
            // The extra ".chs" gives 4.10 a code it knows (stream:
            // Language zh-CN, Title "chs[<P>DanmuApi]", DisplayTitle
            // "Chinese Simplified (ASS)"), while 4.8's parser, which
            // shows the FIRST token verbatim, is unaffected and still
            // renders "chs[<P>_DanmuApi] (ASS)". Probed on a real
            // 4.10.2.0 server, 2026-12-09.
            return System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(mediaPath) ?? string.Empty,
                System.IO.Path.GetFileNameWithoutExtension(mediaPath) +
                "." + device + "[" + title + "].chs.ass");
        }

        /// <summary>The pre-0.1.4 sidecar name (&lt;video&gt;.danmu.ass),
        /// still recognised so existing downloads keep being skipped.</summary>
        public static string LegacySidecarAssPath(string mediaPath)
        {
            if (string.IsNullOrEmpty(mediaPath)) return null;
            return System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(mediaPath) ?? string.Empty,
                System.IO.Path.GetFileNameWithoutExtension(mediaPath) + ".danmu.ass");
        }

        /// <summary>Existing danmu ASS sidecar for a media file (new or
        /// legacy naming), or null. With tv=false (default) this is
        /// the small track and TV sidecars are NOT returned — callers
        /// checking "danmu already downloaded" must not be satisfied
        /// by the TV file alone, and the provider must never serve
        /// the large-font file as the normal track. With tv=true
        /// only the TV sidecar is returned.</summary>
        public static string FindSidecarAss(string mediaPath, bool tv = false)
        {
            if (string.IsNullOrEmpty(mediaPath)) return null;
            try
            {
                var dir = System.IO.Path.GetDirectoryName(mediaPath);
                var stem = System.IO.Path.GetFileNameWithoutExtension(mediaPath);
                // Any *.DanmuApi.ass for this video counts: the current
                // <platform>.DanmuApi naming and 0.1.4's episode-named
                // files alike, so those downloads stay skipped/reused.
                if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
                {
                    // Enumerate and filter (no glob pattern built from
                    // the stem: brackets in a file name would break it).
                    // Current "<Platform>_Danmu" names and every older
                    // DanmuApi naming count.
                    foreach (var file in System.IO.Directory.GetFiles(dir))
                    {
                        var name = System.IO.Path.GetFileName(file);
                        if (!name.StartsWith(stem + ".", System.StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (tv)
                        {
                            if (IsTvSidecarName(name) &&
                                name.EndsWith(".ass", System.StringComparison.OrdinalIgnoreCase))
                                return file;
                            continue;
                        }
                        if (IsTvSidecarName(name)) continue;
                        if (name.EndsWith("].ass", System.StringComparison.OrdinalIgnoreCase) ||
                            name.EndsWith("].chs.ass", System.StringComparison.OrdinalIgnoreCase) ||
                            name.EndsWith("_DanmuApi.ass", System.StringComparison.OrdinalIgnoreCase) ||
                            name.EndsWith("_Danmu.ass", System.StringComparison.OrdinalIgnoreCase) ||
                            name.EndsWith(".DanmuApi.ass", System.StringComparison.OrdinalIgnoreCase))
                            return file;
                    }
                    if (tv) return null;
                    var bare = System.IO.Path.Combine(dir, stem + ".DanmuApi.ass");
                    if (System.IO.File.Exists(bare)) return bare;
                }
                var legacy = LegacySidecarAssPath(mediaPath);
                return legacy != null && System.IO.File.Exists(legacy) ? legacy : null;
            }
            catch (System.Exception)
            {
                return null;
            }
        }

        /// <summary>Episode id of the media's existing danmu sidecar:
        /// parsed from the new-style file name, or from the provenance
        /// stamp inside a legacy .danmu.ass. 0 when there is no sidecar
        /// from this plugin.</summary>
        public static long TryReadSidecarEpisodeId(string mediaPath)
        {
            try
            {
                var sidecar = FindSidecarAss(mediaPath);
                if (sidecar == null) return 0;
                var nameMatch = System.Text.RegularExpressions.Regex.Match(
                    System.IO.Path.GetFileName(sidecar), @"\.episode=(\d+)(\..*)?\.DanmuApi\.ass$");
                if (nameMatch.Success)
                {
                    long fromName;
                    if (long.TryParse(nameMatch.Groups[1].Value, out fromName)) return fromName;
                }
                using (var reader = new System.IO.StreamReader(sidecar))
                {
                    var buffer = new char[4096];
                    var read = reader.Read(buffer, 0, buffer.Length);
                    return TryParseProvenance(new string(buffer, 0, read));
                }
            }
            catch (System.Exception)
            {
                return 0;
            }
        }

        /// <summary>True when ANY sibling .ass of the media carries
        /// this plugin's provenance stamp — including a provider
        /// download Emby just saved as &lt;stem&gt;.zh-CN.ass that the
        /// rename watcher has not processed yet. The file-name-based
        /// FindSidecarAss misses that window, which used to make the
        /// auto-downloader treat a just-downloaded danmu as missing
        /// and download it again (and again, via refresh loops).</summary>
        /// <summary>Style font size of an ASS sidecar, or 0 when
        /// unreadable. Used to detect a TV track generated at an
        /// older FontSizeTV setting.</summary>
        public static int TryReadAssFontSize(string assPath)
        {
            try
            {
                using (var reader = new System.IO.StreamReader(assPath))
                {
                    var buffer = new char[8192];
                    var read = reader.Read(buffer, 0, buffer.Length);
                    var head = new string(buffer, 0, read);
                    var match = System.Text.RegularExpressions.Regex.Match(head,
                        @"Style:\s*Danmu,[^,]+,(\d+),");
                    int size;
                    return match.Success &&
                           int.TryParse(match.Groups[1].Value, out size) ? size : 0;
                }
            }
            catch (System.Exception)
            {
                return 0;
            }
        }

        public static bool HasStampedSidecar(string mediaPath)
        {
            try
            {
                if (string.IsNullOrEmpty(mediaPath)) return false;
                var dir = System.IO.Path.GetDirectoryName(mediaPath);
                if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) return false;
                var stem = System.IO.Path.GetFileNameWithoutExtension(mediaPath);
                var checkedCount = 0;
                foreach (var file in System.IO.Directory.GetFiles(dir, "*.ass"))
                {
                    if (checkedCount >= 10) break;
                    var name = System.IO.Path.GetFileName(file);
                    if (!name.StartsWith(stem, System.StringComparison.OrdinalIgnoreCase)) continue;
                    checkedCount++;
                    try
                    {
                        using (var reader = new System.IO.StreamReader(file))
                        {
                            var buffer = new char[4096];
                            var read = reader.Read(buffer, 0, buffer.Length);
                            if (TryParseProvenance(new string(buffer, 0, read)) != 0) return true;
                        }
                    }
                    catch (System.Exception)
                    {
                        // Unreadable sibling; keep looking.
                    }
                }
                return false;
            }
            catch (System.Exception)
            {
                return false;
            }
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            var count = 0;
            var idx = 0;
            while ((idx = haystack.IndexOf(needle, idx, System.StringComparison.Ordinal)) >= 0)
            {
                count++;
                idx += needle.Length;
            }
            return count;
        }
    }
}
