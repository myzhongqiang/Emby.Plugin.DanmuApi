using MediaBrowser.Model.Plugins;

namespace Emby.Plugin.DanmuApi.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        /// <summary>
        /// danmu_api base URL, including the TOKEN path segment when the
        /// server uses one, e.g. http://192.168.1.10:9321/mytoken or
        /// https://danmu.example.com/mytoken
        /// </summary>
        public string ApiBaseUrl { get; set; } = string.Empty;

        /// <summary>When playback starts, immediately fetch this item's
        /// danmu online from danmu_api (fast search-first pipeline) and
        /// cache it as a sidecar file. This is the primary path; the
        /// subtitle provider serves danmu online at playback time too.</summary>
        public bool PrefetchOnPlayback { get; set; } = true;

        /// <summary>Fallback: automatically download danmu sidecar files
        /// when a movie/episode is added to (or updated in) the library,
        /// based on its Emby name/metadata.</summary>
        public bool AutoDownload { get; set; } = true;

        /// <summary>Also save the raw Bilibili-format XML danmu file
        /// (&lt;video&gt;.danmu.xml) next to the ASS file, for clients
        /// that read danmu XML directly.</summary>
        public bool SaveXml { get; set; } = true;

        /// <summary>ASS font size at 1080p (same meaning as the Kodi plugin).
        /// This is the small track, sized for phone/tablet viewing
        /// distance.</summary>
        public int FontSize { get; set; } = 60;

        /// <summary>Generate a second, large-font danmu track
        /// ("chs[&lt;Platform&gt;_DanmuApiTV]") next to the normal one.
        /// The same relative font size that looks right on a tablet
        /// reads too small on a 65" TV across the room, and Emby
        /// serves one subtitle file to every client, so the two
        /// sizes ship as two tracks and the client (or the
        /// auto-select below) picks one. Default on: it is the
        /// feature the user asked for; turn it off to go back to a
        /// single track.</summary>
        public bool DualDanmuTracks { get; set; } = true;

        /// <summary>ASS font size of the TV track at 1080p.</summary>
        public int FontSizeTV { get; set; } = 80;

        /// <summary>At playback start, detect the client/device from
        /// the Emby session and switch the subtitle selection to the
        /// matching danmu track (TV track on TV clients, small track
        /// elsewhere) via Emby's SetSubtitleStreamIndex remote
        /// command. Sent once at playback start; manual changes
        /// afterwards are never overridden. Clients without remote
        /// command support (Infuse, Reflix) are skipped silently and
        /// the user picks the track by hand there.</summary>
        public bool AutoSelectByDevice { get; set; } = true;

        /// <summary>Put the TV danmu track first in the subtitle
        /// stream order (swap stream indexes with the iPad track)
        /// so clients that never receive remote commands (Emby
        /// for Android 3.5.55 on SHIELD: SupportsRemoteControl=
        /// false, SetSubtitleStreamIndex landed 1 of 4 playbacks)
        /// start on the TV track: first-track picks and the
        /// remembered subtitle index (which pointed at the old
        /// iPad-track index) both land on TV, while auto-select
        /// switches small clients (Emby for iOS, reliable command
        /// channel) back. IsDefault/IsForced flags are NOT used:
        /// they change the picker label to "(Default ASS)" /
        /// "(Forced ASS)", and labels must stay exactly
        /// "TV[<Platform>_DanmuApi] (ASS)"; the stamper clears
        /// both flags on danmu streams. Turning this off stops
        /// further swaps; stream order is restored by the next
        /// library refresh rebuild. Non-danmu subtitle streams
        /// are never touched.</summary>
        public bool TvTrackAsDefault { get; set; } = true;

        /// <summary>Pause between titles during automatic danmu
        /// downloads (library-add queue, scheduled scan, queued
        /// playback prefetch), so a large library backfill does
        /// not hammer danmu_api's upstream platforms and trip
        /// their anti-scraping rate limits. Manual subtitle
        /// search/download is never delayed. 0 disables pacing.</summary>
        public int RequestIntervalSeconds { get; set; } = 10;

        /// <summary>When danmu_api answers HTTP 429/403 during
        /// automatic downloads, pause this long before continuing
        /// (next comment retry and next title alike).</summary>
        public int RateLimitBackoffSeconds { get; set; } = 120;

        /// <summary>Maximum titles one run of the "扫描媒体库生成弹幕"
        /// scheduled task will fetch from danmu_api. Local-only work
        /// (TV-track backfill, legacy rename) is not counted and
        /// always completes. At ~a minute per title on a slow
        /// danmu_api, the default 200 bounds one run to a few hours;
        /// schedule the task nightly to chew through a large library
        /// gradually. 0 = unlimited (the pre-0.1.25 behaviour, which
        /// on an 8000-title backlog would run for days).</summary>
        public int ScanLimitPerRun { get; set; } = 200;

        /// <summary>Days a title that genuinely has no danmu upstream
        /// (search + match both empty) is skipped by automatic
        /// downloads before being retried. Manual subtitle search
        /// and playback prefetch always bypass the skip. Network
        /// errors / timeouts / 429 / 403 are never recorded.
        /// 0 disables the skip record entirely.</summary>
        public int NotFoundRetryDays { get; set; } = 30;

        /// <summary>Server-local hour (0-23) for the once-daily
        /// picker-label audit that re-stamps danmu tracks whose
        /// Language/Title were wiped by a library refresh.
        /// Default 3 (03:00). -1 (or blank on the settings page)
        /// disables the nightly audit; the one-time audit shortly
        /// after startup still runs so existing drift self-heals
        /// after an upgrade.</summary>
        public int LabelAuditHour { get; set; } = 3;

        /// <summary>During the label audit (startup + nightly),
        /// clear Emby's remembered subtitle selection
        /// (UserItemData.SubtitleStreamIndex, per user + item,
        /// not per device) when it points at a danmu track.
        /// The remembered index overrides the server default,
        /// so a selection made on the tablet drags the TV back
        /// to the small track and vice versa; clearing it lets
        /// stream order (TV first) + per-device auto-select
        /// decide again. Remembered selections pointing at
        /// non-danmu subtitles and subtitle-off are preserved.
        /// Authorised by Miller 2026-12-12. Same-day alternating
        /// devices can re-remember until the next audit.</summary>
        public bool ClearDanmuRememberedSelection { get; set; } = true;

        /// <summary>Seconds a scrolling danmu takes to cross the screen.</summary>
        public int ScrollSeconds { get; set; } = 12;

        /// <summary>Maximum danmu rows on screen (0 = automatic).</summary>
        public int MaxRows { get; set; } = 18;

        /// <summary>Danmu area height, percent of the screen.</summary>
        public int AreaPercent { get; set; } = 100;

        /// <summary>Danmu opacity percent (100 = fully opaque). Applied to
        /// fill, outline and shadow alike.</summary>
        public int OpacityPercent { get; set; } = 100;

        /// <summary>Whole-track time shift in seconds (positive = later).</summary>
        public int OffsetSeconds { get; set; } = 0;

        /// <summary>Media library root used by the "delete all danmu"
        /// action on the configuration page, as a path INSIDE the Emby
        /// process/container (e.g. /mebia on the user's Synology Docker
        /// setup, which is /docker/emby/mebia on the host). Every file
        /// under it whose name contains "danmu" (case-insensitive) is
        /// deleted. Empty = the action refuses to run.</summary>
        public string DanmuLibraryRoot { get; set; } = string.Empty;
    }
}
