using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.DanmuApi.Danmu;

namespace DanmuTestApp
{
    internal static class Program
    {
        private static int _failures;

        private static void Check(bool condition, string name)
        {
            Console.WriteLine((condition ? "PASS " : "FAIL ") + name);
            if (!condition) _failures++;
        }

        private static async Task Main(string[] args)
        {
            var baseUrl = args.Length > 0 ? args[0] : "http://127.0.0.1:19321/testtoken";

            // ---------- Candidate construction (ported Kodi logic) ----------
            var conan = new VideoInfo
            {
                TvShow = "名侦探柯南",
                Title = "珍本藏书库的怪事",
                Season = 1,
                Episode = 1222,
                FileName = "Detective.Conan.S01E1222.mkv"
            };
            var candidates = Matcher.CandidateFileNames(conan);
            Console.WriteLine("candidates: " + string.Join(" | ", candidates));
            Check(candidates.Count > 0 && candidates[0] == "名侦探柯南 S01E1222",
                "first candidate is show + SxxExx");
            Check(!candidates.Contains("名侦探柯南"),
                "bare show name dropped (would silently match episode 1)");

            var bracket = new VideoInfo
            {
                FileName = "[银色子弹字幕组][名侦探柯南][剧场版29 高速公路的堕天使][BDRIP][1080P].mkv"
            };
            var bracketCandidates = Matcher.CandidateFileNames(bracket);
            Console.WriteLine("bracket candidates: " + string.Join(" | ", bracketCandidates));
            Check(!bracketCandidates.Exists(c => c.Contains("[")),
                "raw bracket name never sent to /match");
            Check(bracketCandidates.Exists(c => c.Contains("高速公路的堕天使")),
                "bracket segments produce a title candidate");

            // ---------- ASS conversion ----------
            var comments = new List<CommentDto>
            {
                new CommentDto { P = "1.5,1,16777215,0", M = "前方高能" },
                new CommentDto { P = "2.0,5,16711680,0", M = "顶部红字" },
                new CommentDto { P = "3.0,4,65280,0", M = "底部绿字" },
                new CommentDto { P = "4.0,1,16777215,0", M = "{注入}测试\\弹幕" }
            };
            int count;
            var ass = AssConverter.CommentsToAss(comments,
                new AssOptions { OpacityPercent = 50 }, out count);
            Check(count == 4, "all 4 comments rendered");
            Check(ass.Contains("\\move("), "scroll danmu uses \\move");
            Check(ass.Contains("\\pos("), "top/bottom danmu use \\pos");
            Check(ass.Contains("&H80FFFFFF"), "50% opacity -> alpha 80 in style colours");
            Check(ass.Contains("\\1a&H80&\\2a&H80&\\3a&H80&\\4a&H80&"),
                "per-dialogue alpha override on all four colours");
            Check(ass.Contains("\\c&H0000FF&"), "red danmu colour converted to ASS BGR");
            Check(!ass.Contains("{注入}"), "ASS override injection neutralised");

            var opaque = AssConverter.CommentsToAss(comments, new AssOptions(), out count);
            Check(opaque.Contains("&H00FFFFFF") && !opaque.Contains("\\1a&"),
                "100% opacity stays fully opaque without overrides");

            var serverAss = "[Script Info]\n\n[V4+ Styles]\n" +
                "Style: Danmu,SimHei,52,&H00FFFFFF,&H00FFFFFF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,7,0,0,0,1\n";
            var rewritten = AssConverter.ApplyOpacityToAss(serverAss, 50);
            Check(rewritten.Contains("&H80FFFFFF") && rewritten.Contains("&H80000000"),
                "server ASS opacity rewrite touches fill and outline");

            // ---------- Full pipeline against the mock danmu_api ----------
            // Mock behaviour: /match returns episode 101 (zero comments);
            // /search/episodes also lists episode 102 (has comments).
            // The service must walk to 102, like Kodi v0.2.6 does.
            var api = new DanmuApiClient(baseUrl, msg => Console.WriteLine("  api: " + msg),
                new HttpClient(new MockDanmuHandler()))
            {
                // The mock 429s the first two comment fetches (danmu_api's
                // default limit is 3/min); keep test delays tiny.
                RateLimitRetryDelays = new[]
                {
                    TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)
                }
            };
            var service = new DanmuService(api, new AssOptions(), msg => Console.WriteLine("  svc: " + msg));
            var built = await service.BuildForVideoAsync(conan, CancellationToken.None);
            Check(built != null, "pipeline produced a result");
            if (built != null)
            {
                Check(built.EpisodeId == 102, "fell back from empty episode 101 to 102");
                Check(built.Count > 0 && built.AssText.Contains("Dialogue:"),
                    "ASS contains dialogues");
                Console.WriteLine("built: episode=" + built.EpisodeId + " count=" + built.Count +
                                  " anime=" + built.AnimeTitle + " / " + built.EpisodeTitle);
                Check(built.AssText.Contains("; DanmuApi episodeId=102") &&
                      DanmuService.TryParseProvenance(built.AssText) == 102,
                    "ASS stamped with provenance episodeId=102");

                // Sidecar recognition roundtrip, new naming first: the
                // episode id comes straight from the file name.
                var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "danmuapi-test-" + Guid.NewGuid().ToString("N"));
                System.IO.Directory.CreateDirectory(dir);
                var mediaPath = System.IO.Path.Combine(dir, "show.mkv");
                System.IO.File.WriteAllText(mediaPath, "x");
                Check(built.Platform == "bilibili",
                    "platform parsed from 'from bilibili' suffix");
                var namedPath = DanmuService.SidecarAssPathForMediaPath(mediaPath, 102,
                    built.Platform);
                Check(namedPath.EndsWith("show.iPad[Bilibili_DanmuApi].chs.ass"),
                    "canonical sidecar name: <video>.iPad[<Platform>_DanmuApi].chs.ass");
                System.IO.File.WriteAllText(namedPath, built.AssText,
                    new UTF8Encoding(true));
                Check(DanmuService.TryReadSidecarEpisodeId(mediaPath) == 102,
                    "episode id read back from provenance stamp");
                System.IO.File.Delete(namedPath);

                // A 0.1.14-style bracket-named file (no trailing .chs)
                // is still recognised via its provenance stamp.
                var oldPath = System.IO.Path.Combine(dir,
                    "show.chs[Bilibili_DanmuApi].ass");
                System.IO.File.WriteAllText(oldPath, built.AssText,
                    new UTF8Encoding(true));
                Check(DanmuService.TryReadSidecarEpisodeId(mediaPath) == 102,
                    "0.1.14 bracket-named sidecar still recognised");
                System.IO.File.Delete(oldPath);

                // A 0.1.4-style episode-named file is still recognised
                // (episode id from the file name, no stamp needed).
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, "show.episode=102.bilibili.DanmuApi.ass"),
                    "[Script Info]\nTitle: old\n");
                Check(DanmuService.TryReadSidecarEpisodeId(mediaPath) == 102,
                    "0.1.4 episode-named sidecar still recognised");
                System.IO.File.Delete(
                    System.IO.Path.Combine(dir, "show.episode=102.bilibili.DanmuApi.ass"));

                // Legacy naming: recognised via the provenance stamp,
                // and an unstamped foreign file is not recognised.
                System.IO.File.WriteAllText(
                    DanmuService.LegacySidecarAssPath(mediaPath), built.AssText,
                    new UTF8Encoding(true));
                Check(DanmuService.TryReadSidecarEpisodeId(mediaPath) == 102,
                    "legacy .danmu.ass recognised via stamp");
                System.IO.File.WriteAllText(
                    DanmuService.LegacySidecarAssPath(mediaPath),
                    "[Script Info]\nTitle: foreign\n");
                Check(DanmuService.TryReadSidecarEpisodeId(mediaPath) == 0,
                    "unstamped sidecar not recognised as ours");
                System.IO.Directory.Delete(dir, true);
            }

            // Subtitle id / language encoding for provider downloads:
            // Emby derives the picker label from the saved file name,
            // which is built from SubtitleResponse.Language.
            long parsedId;
            string parsedPlatform;
            Check(DanmuService.FormatSubtitleId(102, "bilibili") == "102:bilibili" &&
                  DanmuService.TryParseSubtitleId("102:bilibili", out parsedId, out parsedPlatform) &&
                  parsedId == 102 && parsedPlatform == "bilibili",
                "subtitle id roundtrip carries platform");
            Check(DanmuService.TryParseSubtitleId("102", out parsedId, out parsedPlatform) &&
                  parsedId == 102 && parsedPlatform == null,
                "plain numeric subtitle id still parses");
            Check(DanmuService.SubtitleLanguage("tencent") == "iPad[Tencent_DanmuApi]" &&
                  DanmuService.SubtitleLanguage(null) == "iPad[DanmuApi]",
                "download language embeds platform for the picker label");

            // Provenance stamp with platform: fresh stamp, and upgrading
            // an id-only stamp in place (the rename-after-download hook
            // reads the platform back out of the stamp).
            var stamped = DanmuService.AddProvenance(built.AssText, 102, "tencent");
            Check(DanmuService.TryParseProvenance(stamped) == 102 &&
                  DanmuService.TryParseStampPlatform(stamped) == "tencent",
                "stamp carries episode id and platform");
            var idOnly = DanmuService.AddProvenance(built.AssText, 102);
            var upgraded = DanmuService.AddProvenance(idOnly, 102, "iqiyi");
            Check(DanmuService.TryParseStampPlatform(upgraded) == "iqiyi" &&
                  upgraded.IndexOf("episodeId=", StringComparison.Ordinal) ==
                  upgraded.LastIndexOf("episodeId=", StringComparison.Ordinal),
                "re-stamping adds platform without duplicating the stamp");

            // Most-commented selection (automatic downloads): /match
            // points at episode 201 with only 2 danmu, search also
            // offers 202 (9 danmu) and 203 (5). The full pipeline must
            // NOT take the first usable one (201) but the hottest (202).
            var hotInfo = new VideoInfo
            {
                TvShow = "热门剧",
                Title = "热门剧",
                Season = 1,
                Episode = 3,
                FileName = "热门剧.S01E03.mkv"
            };
            var hotBuilt = await service.BuildForVideoAsync(hotInfo, CancellationToken.None);
            Check(hotBuilt != null && hotBuilt.EpisodeId == 202 && hotBuilt.Count == 9 &&
                  hotBuilt.Platform == "tencent",
                "auto-download pipeline picks the most-commented source (episode 202, 9 danmu)");

            // Fast (playback-time) pipeline: search-first, same fallback.
            var fast = await service.BuildForVideoFastAsync(conan, CancellationToken.None);
            Check(fast != null && fast.EpisodeId == 102 && fast.Count > 0,
                "fast pipeline also lands on episode 102");

            var xml = await api.GetCommentXmlAsync(102, CancellationToken.None);
            Check(xml != null && xml.Contains("<i>"), "xml danmu download works");


            // ---------- Dual tracks (v0.1.20): naming + labels ----------
            var smallPath = DanmuService.SidecarAssPathForMediaPath(
                "/media/庆余年 S02E01.mp4", 123, "tencent");
            var tvPath = DanmuService.SidecarAssPathForMediaPath(
                "/media/庆余年 S02E01.mp4", 123, "tencent", tv: true);
            Check(smallPath.EndsWith("庆余年 S02E01.iPad[Tencent_DanmuApi].chs.ass"),
                "small sidecar name unchanged: " + smallPath);
            Check(tvPath.EndsWith("庆余年 S02E01.TV[Tencent_DanmuApi].chs.ass"),
                "TV sidecar name: " + tvPath);
            Check(DanmuService.SubtitleLanguage("tencent") == "iPad[Tencent_DanmuApi]",
                "small picker label token");
            Check(DanmuService.SubtitleLanguage("tencent", tv: true) == "TV[Tencent_DanmuApi]",
                "TV picker label token");
            Check(DanmuService.IsTvSidecarName(tvPath) &&
                  !DanmuService.IsTvSidecarName(smallPath),
                "IsTvSidecarName distinguishes tracks");
            Check(DanmuService.TryParsePlatformFromSidecarName(
                      "x.TV[Renren_DanmuApi].chs.ass") == "Renren",
                "platform parsed from TV sidecar name");
            Check(DanmuService.IsLegacySidecarName(
                      "x.chs[Renren_DanmuApi].chs.ass") &&
                  !DanmuService.IsLegacySidecarName(
                      "x.iPad[Renren_DanmuApi].chs.ass") &&
                  !DanmuService.IsLegacySidecarName(
                      "x.TV[Renren_DanmuApi].chs.ass"),
                "legacy chs name recognised for migration");

            // FindSidecarAss must not return the TV file as the small
            // track (and vice versa).
            var dualDir = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "danmu-dual-test");
            System.IO.Directory.CreateDirectory(dualDir);
            var dualMedia = System.IO.Path.Combine(dualDir, "Movie (2026).mp4");
            System.IO.File.WriteAllText(dualMedia, "x");
            var dualSmall = DanmuService.SidecarAssPathForMediaPath(dualMedia, 1, "360");
            var dualTv = DanmuService.SidecarAssPathForMediaPath(dualMedia, 1, "360", tv: true);
            System.IO.File.WriteAllText(dualTv, "[Script Info]\n; DanmuApi episodeId=1 platform=360\n");
            Check(DanmuService.FindSidecarAss(dualMedia) == null,
                "TV-only sidecar does not satisfy small-track lookup");
            Check(DanmuService.FindSidecarAss(dualMedia, tv: true) == dualTv,
                "TV lookup finds TV sidecar");
            System.IO.File.WriteAllText(dualSmall, "[Script Info]\n; DanmuApi episodeId=1 platform=360\n");
            Check(DanmuService.FindSidecarAss(dualMedia) == dualSmall,
                "small lookup finds small sidecar with both present");
            System.IO.Directory.Delete(dualDir, true);

            // ---------- Dual tracks: font sizes 60 / 80 ----------
            var dualComments = new List<CommentDto>
            {
                new CommentDto { P = "1.5,1,16777215,0", M = "前方高能" },
                new CommentDto { P = "2.0,5,16711680,0", M = "顶部红字" }
            };
            var dualResult = new DanmuResult
            {
                EpisodeId = 42, Platform = "tencent", Comments = dualComments
            };
            var smallAss = DanmuService.BuildAssVariant(dualResult,
                new AssOptions { FontSize = 60 });
            var tvAss = DanmuService.BuildAssVariant(dualResult,
                new AssOptions { FontSize = 80 });
            Check(smallAss.Contains("Style: Danmu,SimHei,60,"),
                "small track style font size 60");
            Check(tvAss.Contains("Style: Danmu,SimHei,80,"),
                "TV track style font size 80");
            Check(tvAss.Contains("DanmuApi episodeId=42"),
                "TV track carries provenance stamp");

            // Rescale fallback (no raw comments).
            var rescaled = AssConverter.RescaleFontSize(smallAss, 80);
            Check(rescaled.Contains("Style: Danmu,SimHei,80,"),
                "rescaled ASS style font size 80");
            Check(!rescaled.Contains("Style: Danmu,SimHei,60,"),
                "rescaled ASS has no 60 style left");

            // XML backfill parsing.
            var xmlComments = AssConverter.ParseDanmuXml(
                "<?xml version=\"1.0\"?><i>" +
                "<d p=\"1.500,1,25,16777215,0,0,0,0\">前方&amp;高能</d>" +
                "<d p=\"2.000,5,25,16711680,0,0,0,0\">顶部</d></i>");
            Check(xmlComments.Count == 2 && xmlComments[0].M == "前方&高能",
                "danmu XML parsed back to comments");

            // ---------- Device classification ----------
            Check(DeviceClassifier.Classify("Emby for Android TV", "Living Room TV", null)
                      == DanmuDeviceClass.Tv,
                "Emby Android TV -> TV track");
            Check(DeviceClassifier.Classify("Emby", "SHIELD Android TV", null)
                      == DanmuDeviceClass.Tv,
                "Shield device name -> TV track");
            Check(DeviceClassifier.Classify("Emby", "iPad mini", "Tablet")
                      == DanmuDeviceClass.Small,
                "iPad Emby -> small track");
            Check(DeviceClassifier.Classify("Emby Web", "Chrome", "Desktop")
                      == DanmuDeviceClass.Small,
                "web -> small track");
            Check(DeviceClassifier.Classify("Infuse", "iPad mini", null)
                      == DanmuDeviceClass.Unsupported,
                "Infuse -> unsupported (manual pick)");
            Check(DeviceClassifier.Classify("Reflix", "iPad mini", null)
                      == DanmuDeviceClass.Unsupported,
                "Reflix -> unsupported (manual pick)");
            Check(DeviceClassifier.Classify("Infuse", "Apple TV", "TV")
                      == DanmuDeviceClass.Unsupported,
                "Infuse on Apple TV still unsupported");

            // ---------- Pacing / backoff (v0.1.21) ----------
            // Fake clock + recording delay: no real 10 s / 120 s waits.
            var fakeNow = new DateTime(2026, 12, 10, 23, 0, 0, DateTimeKind.Utc);
            var recordedDelays = new List<TimeSpan>();
            var gate = new PacingGate(
                (span, token) =>
                {
                    recordedDelays.Add(span);
                    fakeNow = fakeNow.Add(span);
                    return Task.CompletedTask;
                },
                () => fakeNow);
            await gate.WaitTurnAsync(null, CancellationToken.None);
            Check(recordedDelays.Count == 0,
                "pacing: first automatic title runs immediately (no pre-delay)");
            gate.MarkItemFinished(TimeSpan.FromSeconds(10));
            fakeNow = fakeNow.AddSeconds(4); // next title queued 4 s later
            await gate.WaitTurnAsync(null, CancellationToken.None);
            Check(recordedDelays.Count == 1 &&
                  recordedDelays[0] == TimeSpan.FromSeconds(6),
                "pacing: gap enforced between titles (waited remaining 6s of 10s)");
            // Interval already elapsed during a slow download: no wait.
            gate.MarkItemFinished(TimeSpan.FromSeconds(10));
            fakeNow = fakeNow.AddSeconds(30);
            await gate.WaitTurnAsync(null, CancellationToken.None);
            Check(recordedDelays.Count == 1,
                "pacing: no wait when interval already elapsed");
            // 429/403 backoff: 120 s before continuing, and a later
            // normal finish must not shorten it.
            gate.MarkRateLimited(TimeSpan.FromSeconds(120));
            gate.MarkItemFinished(TimeSpan.FromSeconds(10));
            await gate.WaitTurnAsync(null, CancellationToken.None);
            Check(recordedDelays.Count == 2 &&
                  recordedDelays[1] == TimeSpan.FromSeconds(120),
                "backoff: 120s pause after rate limit, not shortened by interval");
            Check(PacingGate.IsRateLimitStatus(429) &&
                  PacingGate.IsRateLimitStatus(403) &&
                  !PacingGate.IsRateLimitStatus(404) &&
                  !PacingGate.IsRateLimitStatus(null),
                "rate-limit statuses are exactly 429/403");

            // Client reports 429/403 to the pacing hook even when the
            // caller swallows the exception; manual clients (no hook)
            // behave exactly as before.
            var hookStatuses = new List<int>();
            var forbiddenApi = new DanmuApiClient(baseUrl + "-403auto", null,
                new HttpClient(new FixedStatusHandler(HttpStatusCode.Forbidden)))
            {
                OnRateLimitStatus = hookStatuses.Add
            };
            var forbiddenService = new DanmuService(forbiddenApi, new AssOptions())
            {
                AutomaticPacing = true
            };
            var aborted = false;
            try
            {
                await forbiddenService.BuildForVideoAsync(conan, CancellationToken.None);
            }
            catch (DanmuApiException ex)
            {
                aborted = ex.IsForbidden;
            }
            Check(aborted, "automatic pipeline aborts title on HTTP 403");
            Check(hookStatuses.Count >= 1 && hookStatuses[0] == 403,
                "pacing hook notified of 403");
            var manualService = new DanmuService(
                new DanmuApiClient(baseUrl + "-403manual", null,
                    new HttpClient(new FixedStatusHandler(HttpStatusCode.Forbidden))),
                new AssOptions());
            var manualResult = await manualService.BuildForVideoAsync(
                conan, CancellationToken.None);
            Check(manualResult == null,
                "manual pipeline unchanged on 403 (forgiving walk, no abort)");

            // ---------- Auto-select retry/verify (v0.1.22) ----------
            // Miller's SHIELD log: baseline index 5 (small track),
            // target 6 (TV track), no remote controller attached.
            var retry1 = new AutoSelectRetry();
            Check(retry1.Observe(5, 6, false, null) == AutoSelectAction.Send &&
                  retry1.Sends == 1,
                "auto-select: first send even with no remote controller");
            Check(retry1.Observe(5, 6, false, null) == AutoSelectAction.Send &&
                  retry1.Sends == 2,
                "auto-select: not applied -> resend (one send is not delivery)");
            Check(retry1.Observe(6, 6, false, null) == AutoSelectAction.Confirmed,
                "auto-select: selection becomes target -> confirmed, stop");

            var retry2 = new AutoSelectRetry();
            Check(retry2.Observe(6, 6, true, true) == AutoSelectAction.AlreadySelected &&
                  retry2.Sends == 0,
                "auto-select: target already selected -> no send");

            var retry3 = new AutoSelectRetry();
            retry3.Observe(5, 6, true, true);
            Check(retry3.Observe(7, 6, true, true) == AutoSelectAction.ManualStop,
                "auto-select: manual change to other index -> stop");
            var retry3b = new AutoSelectRetry();
            retry3b.Observe(5, 6, true, true);
            Check(retry3b.Observe(-1, 6, true, true) == AutoSelectAction.ManualStop,
                "auto-select: user turns subtitles off -> stop");

            // Controller attaches later: keep sending while absent,
            // confirm once a send lands after it attaches.
            var retry4 = new AutoSelectRetry();
            Check(retry4.Observe(5, 6, false, false) == AutoSelectAction.Send,
                "auto-select: not-listed without controller does not stop retries");
            Check(retry4.Observe(5, 6, false, false) == AutoSelectAction.Send,
                "auto-select: still retrying while controller absent");
            Check(retry4.Observe(5, 6, true, true) == AutoSelectAction.Send,
                "auto-select: controller attached -> send again");
            Check(retry4.Observe(6, 6, true, true) == AutoSelectAction.Confirmed &&
                  retry4.Sends == 3,
                "auto-select: confirmed after controller attached");

            var retry5 = new AutoSelectRetry();
            Check(retry5.Observe(5, 6, true, false) == AutoSelectAction.UnsupportedStop &&
                  retry5.Sends == 0,
                "auto-select: controller attached + command not listed -> stop");

            // Baseline adoption: null -> server default index is not
            // a manual pick; then sending proceeds.
            var retry6 = new AutoSelectRetry();
            Check(retry6.Observe(null, 6, true, true) == AutoSelectAction.Send,
                "auto-select: unset baseline still sends");
            Check(retry6.Observe(5, 6, true, true) == AutoSelectAction.Send &&
                  retry6.BaselineIndex == 5,
                "auto-select: null -> default index adopted as baseline");
            Check(retry6.Observe(6, 6, true, true) == AutoSelectAction.Confirmed,
                "auto-select: confirmed after baseline adoption");

            // Track not in stream list yet: wait, but a manual
            // change during the wait still stops the loop.
            var retry7 = new AutoSelectRetry();
            Check(retry7.Observe(5, null, true, true) == AutoSelectAction.Wait &&
                  retry7.Sends == 0,
                "auto-select: target not listed yet -> wait, no send");
            Check(retry7.Observe(7, null, true, true) == AutoSelectAction.ManualStop,
                "auto-select: manual change while waiting -> stop");

            // Send cap: after MaxSends, observe-only until window end.
            var retry8 = new AutoSelectRetry(maxSends: 2);
            retry8.Observe(5, 6, false, null);
            retry8.Observe(5, 6, false, null);
            Check(retry8.Observe(5, 6, false, null) == AutoSelectAction.Wait &&
                  retry8.Sends == 2,
                "auto-select: send cap reached -> wait/verify only");
            Check(retry8.Observe(6, 6, false, null) == AutoSelectAction.Confirmed,
                "auto-select: late-applied selection still confirms after cap");

            // ---------- Send schedule (v0.1.26, fake clock) ----------
            // Dense-early offsets; a send fires only when due.
            var sched = new AutoSelectRetry();
            var sendTimes = new System.Collections.Generic.List<double>();
            foreach (var t in new double[]
                     { 0.5, 1, 2, 3, 5, 6, 9, 10, 14, 15, 21, 22, 29, 30,
                       44, 45, 59, 60, 89, 90, 119, 120, 135, 150 })
            {
                if (sched.Observe(t, 5, 6, false, true) ==
                    AutoSelectAction.Send)
                    sendTimes.Add(t);
            }
            Check(string.Join(",", sendTimes) ==
                  "1,3,6,10,15,22,30,45,60,90,120",
                "schedule: sends exactly at +1/3/6/10/15/22/30/45/60/90/120s");
            Check(sched.Sends == 11 && sched.MaxSends == 11,
                "schedule: cap is 11 sends");
            Check(sched.Observe(150, 6, 6, false, true) ==
                  AutoSelectAction.Confirmed,
                "schedule: late confirm still detected at window end");

            // Target appears late: schedule starts at first sight.
            var late = new AutoSelectRetry();
            Check(late.Observe(10, 5, null, false, true) ==
                  AutoSelectAction.Wait,
                "schedule: target missing -> wait, schedule not started");
            Check(late.Observe(40, 5, 6, false, true) ==
                  AutoSelectAction.Send,
                "schedule: target first seen at +40s -> send immediately");
            Check(late.Observe(41, 5, 6, false, true) ==
                  AutoSelectAction.Wait &&
                  late.Observe(42, 5, 6, false, true) ==
                  AutoSelectAction.Send &&
                  late.Observe(45, 5, 6, false, true) ==
                  AutoSelectAction.Send,
                "schedule: late start keeps offset spacing (+40/42/45)");

            // Confirm/manual detection works between sends too.
            var between = new AutoSelectRetry();
            between.Observe(1, 5, 6, false, true);
            Check(between.Observe(2, 6, 6, false, true) ==
                  AutoSelectAction.Confirmed,
                "schedule: confirm detected between sends");
            var manualBetween = new AutoSelectRetry();
            manualBetween.Observe(1, 5, 6, false, true);
            Check(manualBetween.Observe(2, 7, 6, false, true) ==
                  AutoSelectAction.ManualStop,
                "schedule: manual change between sends -> stop");

            // ---------- Picker label stamping (v0.1.23) ----------
            Check(LabelStamp.ExpectedLabel(
                      "/media/大唐玄奘 (2016).iPad[Youku_DanmuApi].chs.ass") ==
                  "iPad[Youku_DanmuApi]",
                "label: iPad sidecar -> iPad[Youku_DanmuApi]");
            Check(LabelStamp.ExpectedLabel(
                      "/media/大唐玄奘 (2016).TV[Youku_DanmuApi].chs.ass") ==
                  "TV[Youku_DanmuApi]",
                "label: TV sidecar -> TV[Youku_DanmuApi]");
            Check(LabelStamp.ExpectedLabel(
                      "/media/movie.chs[360_DanmuApi].chs.ass") ==
                  "iPad[360_DanmuApi]",
                "label: legacy chs sidecar -> iPad track label");
            Check(LabelStamp.ExpectedLabel(
                      "/media/movie.chs[360_DanmuApiTV].chs.ass") ==
                  "TV[360_DanmuApi]",
                "label: interim DanmuApiTV suffix -> TV track label");
            Check(LabelStamp.ExpectedLabel("/media/movie.zh-CN.ass") == null &&
                  LabelStamp.ExpectedLabel("/media/movie.danmu.ass") == null &&
                  LabelStamp.ExpectedLabel(null) == null,
                "label: non-danmu sidecars have no expected label");
            // Miller's screenshot state: filename-derived fields.
            Check(LabelStamp.NeedsStamp("zh-CN", "iPad[YoukuDanmuApi]",
                      "iPad[Youku_DanmuApi]"),
                "label: zh-CN + underscore-stripped Title needs stamp");
            Check(LabelStamp.NeedsStamp("iPad[Youku_DanmuApi]",
                      "iPad[YoukuDanmuApi]", "iPad[Youku_DanmuApi]"),
                "label: Language stamped but Title drifted needs stamp");
            Check(!LabelStamp.NeedsStamp("iPad[Youku_DanmuApi]",
                      "iPad[Youku_DanmuApi]", "iPad[Youku_DanmuApi]"),
                "label: both fields exact -> no stamp");
            Check(LabelStamp.NeedsStamp(null, null, "TV[360_DanmuApi]") &&
                  !LabelStamp.NeedsStamp("zh-CN", "x", null),
                "label: null fields need stamp, null label never stamps");
            // Ensure-window policy: old loop exited at ~30 s stable;
            // new policy must outlast the ~90 s monitor refresh.
            Check(!LabelStamp.ShouldExit(30, 2, LabelStamp.DefaultWindowSeconds),
                "label window: stable at 30s does not exit (late refresh)");
            Check(!LabelStamp.ShouldExit(120, 5, LabelStamp.DefaultWindowSeconds),
                "label window: stable at 120s still inside min window");
            Check(LabelStamp.ShouldExit(180, 2, LabelStamp.DefaultWindowSeconds),
                "label window: stable past min window exits");
            Check(!LabelStamp.ShouldExit(300, 0, LabelStamp.DefaultWindowSeconds),
                "label window: stream not listed yet keeps waiting");
            Check(LabelStamp.ShouldExit(480, 1, LabelStamp.DefaultWindowSeconds),
                "label window: deadline reached with one stable check exits");
            Check(LabelStamp.ShouldExit(LabelStamp.MaxWindowSeconds, 0,
                      LabelStamp.MaxWindowSeconds + 600),
                "label window: hard cap exits despite extensions");
            Check(LabelStamp.NextDelaySeconds(0) == 5 &&
                  LabelStamp.NextDelaySeconds(60) == 10 &&
                  LabelStamp.NextDelaySeconds(300) == 20,
                "label window: poll delay backs off 5/10/20s");
            // Nightly audit schedule (v0.1.24): once a day at the
            // configured local hour instead of every 15 minutes.
            Check(LabelStamp.NextNightlyAudit(
                      new DateTime(2026, 12, 11, 1, 30, 0), 3) ==
                  new DateTime(2026, 12, 11, 3, 0, 0),
                "nightly audit: before 03:00 -> today 03:00");
            Check(LabelStamp.NextNightlyAudit(
                      new DateTime(2026, 12, 11, 12, 44, 0), 3) ==
                  new DateTime(2026, 12, 12, 3, 0, 0),
                "nightly audit: after 03:00 -> tomorrow 03:00");
            Check(LabelStamp.NextNightlyAudit(
                      new DateTime(2026, 12, 11, 3, 0, 0), 3) ==
                  new DateTime(2026, 12, 12, 3, 0, 0),
                "nightly audit: exactly 03:00 -> tomorrow (no double run)");
            Check(LabelStamp.NextNightlyAudit(
                      new DateTime(2026, 12, 11, 23, 59, 0), 0) ==
                  new DateTime(2026, 12, 12, 0, 0, 0),
                "nightly audit: hour 0 is midnight, a real schedule");
            Check(LabelStamp.NextNightlyAudit(
                      new DateTime(2026, 12, 11, 1, 30, 0), -1) == null &&
                  LabelStamp.NextNightlyAudit(
                      new DateTime(2026, 12, 11, 1, 30, 0), 24) == null,
                "nightly audit: -1 / out-of-range hour disables");

            // ---------- TV default track (v0.1.27) ----------
            // SHIELD/Android never attaches a remote controller
            // (command landed 1/4 playbacks); iPad/iOS does. TV
            // track becomes IsDefault, small clients switch back.
            Check(LabelStamp.ExpectedIsDefault(
                      "/m/x.TV[Youku_DanmuApi].chs.ass", true) == false &&
                  LabelStamp.ExpectedIsDefault(
                      "/m/x.iPad[Youku_DanmuApi].chs.ass", true) == false,
                "default flag: always cleared (exact picker label)");
            Check(LabelStamp.ExpectedIsDefault(
                      "/m/x.TV[Youku_DanmuApi].chs.ass", false) == false &&
                  LabelStamp.ExpectedIsDefault(
                      "/m/x.iPad[Youku_DanmuApi].chs.ass", false) == false,
                "default flag: toggle off -> both false (flags cleared)");
            Check(LabelStamp.ExpectedIsDefault(
                      "/m/x.chs[360_DanmuApi].chs.ass", true) == false &&
                  LabelStamp.ExpectedIsDefault(
                      "/m/x.chs[360_DanmuApiTV].chs.ass", true) == false,
                "default flag: legacy/interim names also cleared");
            Check(LabelStamp.ExpectedIsDefault("/m/x.zh-CN.ass", true) == null &&
                  LabelStamp.ExpectedIsDefault(null, true) == null,
                "default flag: non-danmu streams never touched");
            Check(LabelStamp.NeedsStamp("TV[360_DanmuApi]", "TV[360_DanmuApi]",
                      "TV[360_DanmuApi]", true, false) &&
                  !LabelStamp.NeedsStamp("TV[360_DanmuApi]", "TV[360_DanmuApi]",
                      "TV[360_DanmuApi]", false, false),
                "default flag: set flag is drift, cleared is exact");
            // IsDefault alone does not drive server default under
            // SubtitleMode=Smart (clone: PlaybackInfo default null,
            // remembered index wins), so TV also takes lower index.
            Check(LabelStamp.ExpectedIsForced(
                      "/m/x.TV[Youku_DanmuApi].chs.ass", true) == false &&
                  LabelStamp.NeedsStamp("TV[360_DanmuApi]", "TV[360_DanmuApi]",
                      "TV[360_DanmuApi]", false, true, false) &&
                  !LabelStamp.NeedsStamp("TV[360_DanmuApi]", "TV[360_DanmuApi]",
                      "TV[360_DanmuApi]", false, false, false),
                "forced flag: always cleared (exact picker label)");
            Check(LabelStamp.NeedsIndexSwap(3, 4, true) &&
                  !LabelStamp.NeedsIndexSwap(4, 3, true) &&
                  !LabelStamp.NeedsIndexSwap(3, 4, false),
                "index swap: TV behind small + toggle on -> swap only");
            // Null transient: real baseline -> null is not manual.
            var nullTransient = new AutoSelectRetry();
            Check(nullTransient.Observe(1, 4, 3, true, true) ==
                      AutoSelectAction.Send,
                "null transient: iPad session sends small-track switch");
            Check(nullTransient.Observe(3, null, 3, true, true) ==
                      AutoSelectAction.Wait &&
                  nullTransient.BaselineIndex == 4,
                "null transient: real -> null waits, baseline kept");
            Check(nullTransient.Observe(6, 4, 3, true, true) ==
                      AutoSelectAction.Send,
                "null transient: selection back to baseline resumes sends");
            Check(nullTransient.Observe(10, 3, 3, true, true) ==
                      AutoSelectAction.Confirmed,
                "null transient: later target selection confirms");
            var nullThenManual = new AutoSelectRetry();
            nullThenManual.Observe(1, 4, 3, true, true);
            nullThenManual.Observe(3, null, 3, true, true);
            Check(nullThenManual.Observe(6, 7, 3, true, true) ==
                      AutoSelectAction.ManualStop,
                "null transient: null then other real index is manual");
            var nullThenOff = new AutoSelectRetry();
            nullThenOff.Observe(1, 4, 3, true, true);
            nullThenOff.Observe(3, null, 3, true, true);
            Check(nullThenOff.Observe(6, -1, 3, true, true) ==
                      AutoSelectAction.ManualStop,
                "null transient: null then -1 (subs off) is manual");
            // Loop dedupe: newer playback start supersedes older.
            var registry = new AutoSelectLoopRegistry();
            var gen1 = registry.Register("sess1", "item1");
            Check(registry.IsCurrent("sess1", "item1", gen1),
                "dedupe: first loop current");
            var gen2 = registry.Register("sess1", "item1");
            Check(gen2 > gen1 && !registry.IsCurrent("sess1", "item1", gen1) &&
                  registry.IsCurrent("sess1", "item1", gen2),
                "dedupe: second start supersedes first loop");
            var genOther = registry.Register("sess1", "item2");
            Check(registry.IsCurrent("sess1", "item1", gen2) &&
                  registry.IsCurrent("sess1", "item2", genOther),
                "dedupe: different item loops independent");


            // ---------- Scan controls (v0.1.25) ----------
            // Planner: local-only first & uncounted, API capped,
            // not-found skipped, overflow deferred, order kept.
            var kinds = new Dictionary<string, ScanWorkKind>
            {
                { "api1", ScanWorkKind.ApiDownload },
                { "local1", ScanWorkKind.LocalOnly },
                { "api2", ScanWorkKind.ApiDownload },
                { "skip1", ScanWorkKind.SkippedNotFound },
                { "api3", ScanWorkKind.ApiDownload },
                { "local2", ScanWorkKind.LocalOnly },
                { "api4", ScanWorkKind.ApiDownload }
            };
            var planItems = new List<string>(kinds.Keys);
            var plan = ScanPlanner.Plan(planItems, x => kinds[x], 2);
            Check(plan.Local.Count == 2 && plan.Local[0] == "local1" &&
                  plan.Local[1] == "local2",
                "scan plan: all local-only kept, order preserved");
            Check(plan.Api.Count == 2 && plan.Api[0] == "api1" &&
                  plan.Api[1] == "api2",
                "scan plan: API capped at limit, local not counted");
            Check(plan.Deferred.Count == 2 && plan.Deferred[0] == "api3",
                "scan plan: overflow deferred to next run");
            Check(plan.SkippedNotFound.Count == 1,
                "scan plan: not-found items skipped, not deferred");
            var unlimited = ScanPlanner.Plan(planItems, x => kinds[x], 0);
            Check(unlimited.Api.Count == 4 && unlimited.Deferred.Count == 0,
                "scan plan: limit 0 = unlimited");

            // Not-found store: record/skip/expiry/clear/prune/persist.
            var nfDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "danmuapi-nf-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(nfDir);
            var nfPath = System.IO.Path.Combine(nfDir, "danmu-not-found.json");
            var nfNow = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
            var store = new NotFoundStore(nfPath);
            Check(!store.IsSkipped("id1", "/media/a.mkv", 30, nfNow),
                "not-found: unknown item not skipped");
            store.Record("id1", "/media/a.mkv", "片子A", nfNow);
            Check(store.IsSkipped("id1", "/media/other.mkv", 30, nfNow.AddDays(1)),
                "not-found: skipped by item id");
            Check(store.IsSkipped("newid", "/media/a.mkv", 30, nfNow.AddDays(1)),
                "not-found: skipped by path after re-import");
            Check(!store.IsSkipped("id1", "/media/a.mkv", 30, nfNow.AddDays(31)),
                "not-found: skip expires after retry days");
            Check(!store.IsSkipped("id1", "/media/a.mkv", 0, nfNow.AddDays(1)),
                "not-found: retry days 0 disables skip");
            var reloaded = new NotFoundStore(nfPath);
            Check(reloaded.Count == 1 &&
                  reloaded.IsSkipped("id1", null, 30, nfNow.AddDays(2)),
                "not-found: record persists across reload (JSON file)");
            Check(reloaded.Clear(null, "/media/a.mkv") && reloaded.Count == 0 &&
                  !reloaded.IsSkipped("id1", "/media/a.mkv", 30, nfNow),
                "not-found: clear on success removes record");
            reloaded.Record("id2", "/media/b.mkv", "片子B", nfNow.AddDays(-40));
            reloaded.Record("id3", "/media/c.mkv", "片子C", nfNow);
            Check(reloaded.Prune(30, nfNow) == 1 && reloaded.Count == 1,
                "not-found: prune drops expired entries only");
            System.IO.File.WriteAllText(nfPath, "not json{{{");
            var corrupt = new NotFoundStore(nfPath);
            Check(corrupt.Count == 0 &&
                  !corrupt.IsSkipped("id3", "/media/c.mkv", 30, nfNow),
                "not-found: corrupt store file starts empty, no crash");

            // Genuine not-found vs api error: empty answers record,
            // HTTP failures must not.
            var unknown = new VideoInfo
            {
                Title = "不存在的片子xyz", Season = -1, Episode = -1,
                FileName = "unknown.xyz.mkv"
            };
            var emptyService = new DanmuService(
                new DanmuApiClient(baseUrl, null,
                    new HttpClient(new EmptyDanmuHandler())),
                new AssOptions(), null);
            var emptyBuilt = await emptyService.BuildForVideoAsync(
                unknown, CancellationToken.None);
            Check(emptyBuilt == null && emptyService.Matcher.ErrorCount == 0,
                "not-found: clean empty search+match = genuine not-found");
            var errorService = new DanmuService(
                new DanmuApiClient(baseUrl, null,
                    new HttpClient(new FixedStatusHandler(
                        HttpStatusCode.InternalServerError))),
                new AssOptions(), null);
            var errorBuilt = await errorService.BuildForVideoAsync(
                unknown, CancellationToken.None);
            Check(errorBuilt == null && errorService.Matcher.ErrorCount > 0,
                "not-found: HTTP 500s counted as errors, not recordable");
            var noCommentService = new DanmuService(
                new DanmuApiClient(baseUrl, null,
                    new HttpClient(new NoCommentsHandler())),
                new AssOptions(), null);
            var noCommentBuilt = await noCommentService.BuildForVideoAsync(
                unknown, CancellationToken.None);
            Check(noCommentBuilt == null &&
                  noCommentService.Matcher.ErrorCount == 0,
                "not-found: matched but zero comments = genuine not-found");

            // Remembered-selection clearing decision (v0.1.28):
            // danmu indexes for an item after TV-first swap, e.g.
            // TV=3, iPad=4; non-danmu subtitle at 2.
            var danmuIdx = new System.Collections.Generic.HashSet<int> { 3, 4 };
            Check(RememberedSelection.ShouldClear(3, danmuIdx),
                "remembered: TV danmu index cleared");
            Check(RememberedSelection.ShouldClear(4, danmuIdx),
                "remembered: iPad danmu index cleared");
            Check(!RememberedSelection.ShouldClear(2, danmuIdx),
                "remembered: non-danmu subtitle preserved");
            Check(!RememberedSelection.ShouldClear(-1, danmuIdx),
                "remembered: subtitle-off preserved");
            Check(!RememberedSelection.ShouldClear(null, danmuIdx),
                "remembered: unset preserved");
            Check(!RememberedSelection.ShouldClear(3, null) &&
                  !RememberedSelection.ShouldClear(3,
                      new System.Collections.Generic.HashSet<int>()),
                "remembered: no danmu tracks -> never cleared");

            Console.WriteLine(_failures == 0 ? "ALL TESTS PASSED" : _failures + " TEST(S) FAILED");
            Environment.Exit(_failures == 0 ? 0 : 1);
        }
    }


    /// <summary>Clean empty answers everywhere: genuine not-found.</summary>
    internal class EmptyDanmuHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri.AbsolutePath;
            var body = path.EndsWith("/api/v2/match")
                ? "{\"success\":true,\"isMatched\":false,\"matches\":[]}"
                : "{\"success\":true,\"animes\":[]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8,
                    "application/json")
            });
        }
    }

    /// <summary>Match hits an episode that serves zero comments.</summary>
    internal class NoCommentsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri.AbsolutePath;
            string body;
            if (path.EndsWith("/api/v2/match"))
                body = "{\"success\":true,\"isMatched\":true,\"matches\":[{\"episodeId\":301,\"animeId\":30,\"animeTitle\":\"空弹幕剧 from 360\",\"episodeTitle\":\"第1集\",\"typeDescription\":\"TV\"}]}";
            else if (path.Contains("/api/v2/comment/"))
                body = "{\"count\":0,\"comments\":[]}";
            else
                body = "{\"success\":true,\"animes\":[]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8,
                    "application/json")
            });
        }
    }

    /// <summary>Always answers the given HTTP status (403/429
    /// pacing tests).</summary>
    internal class FixedStatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;

        public FixedStatusHandler(HttpStatusCode status)
        {
            _status = status;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(
                    "{\"success\":false,\"errorMessage\":\"blocked\"}",
                    Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// In-process stand-in for tests/mock_danmu_api.py (same behaviour).
    /// Used because this sandbox blocks direct TCP from .NET processes;
    /// on a real machine the tests can also run against the Python mock
    /// over HTTP. Mirrors the live-verified quirks: /match returns
    /// episode 101 which serves ZERO comments; search also lists 102.
    /// </summary>
    internal class MockDanmuHandler : HttpMessageHandler
    {
        private int _commentFetches;

        private static HttpResponseMessage Json(string body)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri.AbsolutePath;
            var query = request.RequestUri.Query ?? string.Empty;

            if (path.EndsWith("/api/v2/match"))
            {
                var body = request.Content == null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync();
                if (body.Contains("热门"))
                {
                    return Json("{\"success\":true,\"isMatched\":true,\"matches\":[{" +
                        "\"episodeId\":201,\"animeId\":20,\"animeTitle\":\"热门剧 from bilibili\"," +
                        "\"episodeTitle\":\"第3集\",\"typeDescription\":\"TV动画\"}]}");
                }
                if (body.Contains("柯南") || body.Contains("Conan"))
                {
                    return Json("{\"success\":true,\"isMatched\":true,\"matches\":[{" +
                        "\"episodeId\":101,\"animeId\":10,\"animeTitle\":\"名侦探柯南 from bilibili\"," +
                        "\"episodeTitle\":\"珍本藏书库的怪事（来源A）\",\"typeDescription\":\"TV动画\"}]}");
                }
                return Json("{\"success\":true,\"isMatched\":false,\"matches\":[]}");
            }

            if (path.EndsWith("/api/v2/search/episodes"))
            {
                if (System.Uri.UnescapeDataString(query).Contains("热门"))
                {
                    return Json("{\"success\":true,\"animes\":[" +
                        "{\"animeId\":20,\"animeTitle\":\"热门剧 from bilibili\",\"typeDescription\":\"TV动画\",\"episodes\":[{\"episodeId\":201,\"episodeTitle\":\"第3集\"}]}," +
                        "{\"animeId\":21,\"animeTitle\":\"热门剧 from tencent\",\"typeDescription\":\"TV动画\",\"episodes\":[{\"episodeId\":202,\"episodeTitle\":\"第3集\"}]}," +
                        "{\"animeId\":22,\"animeTitle\":\"热门剧 from iqiyi\",\"typeDescription\":\"TV动画\",\"episodes\":[{\"episodeId\":203,\"episodeTitle\":\"第3集\"}]}]}");
                }
                return Json("{\"success\":true,\"animes\":[{" +
                    "\"animeId\":10,\"animeTitle\":\"名侦探柯南 from bilibili\",\"typeDescription\":\"TV动画\"," +
                    "\"episodes\":[" +
                    "{\"episodeId\":101,\"episodeTitle\":\"珍本藏书库的怪事（来源A）\"}," +
                    "{\"episodeId\":102,\"episodeTitle\":\"珍本藏书库的怪事（来源B）\"}]}]}");
            }

            if (path.Contains("/api/v2/comment/"))
            {
                // danmu_api's rate limiter: the first two comment fetches
                // in this run get a 429, the client must wait and retry.
                if (!query.Contains("format=xml") &&
                    System.Threading.Interlocked.Increment(ref _commentFetches) <= 2)
                {
                    return new HttpResponseMessage((HttpStatusCode)429)
                    {
                        Content = new StringContent(
                            "{\"errorCode\":429,\"success\":false,\"errorMessage\":" +
                            "\"Too many requests, please try again later\"}",
                            Encoding.UTF8, "application/json")
                    };
                }

                if (query.Contains("format=xml"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><i>" +
                            "<d p=\"1.500,1,25,16777215,0,0,0,0\">前方高能</d></i>",
                            Encoding.UTF8, "text/xml")
                    };
                }

                if (path.EndsWith("/201") || path.EndsWith("/202") || path.EndsWith("/203"))
                {
                    var n = path.EndsWith("/201") ? 2 : path.EndsWith("/202") ? 9 : 5;
                    var sb = new System.Text.StringBuilder("{\"count\":" + n + ",\"comments\":[");
                    for (var i = 1; i <= n; i++)
                    {
                        if (i > 1) sb.Append(",");
                        sb.Append("{\"cid\":").Append(i)
                          .Append(",\"p\":\"").Append(i).Append(".000,1,16777215,0\"")
                          .Append(",\"m\":\"热门弹幕").Append(i).Append("\"}");
                    }
                    return Json(sb.Append("]}").ToString());
                }
                if (path.EndsWith("/102"))
                {
                    return Json("{\"count\":4,\"comments\":[" +
                        "{\"cid\":1,\"p\":\"1.500,1,16777215,0\",\"m\":\"前方高能\"}," +
                        "{\"cid\":2,\"p\":\"2.000,5,16711680,0\",\"m\":\"顶部红字\"}," +
                        "{\"cid\":3,\"p\":\"3.250,4,65280,0\",\"m\":\"底部绿字\"}," +
                        "{\"cid\":4,\"p\":\"10.000,1,16777215,0\",\"m\":\"柯南君！\"}]}");
                }
                return Json("{\"count\":0,\"comments\":[]}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
