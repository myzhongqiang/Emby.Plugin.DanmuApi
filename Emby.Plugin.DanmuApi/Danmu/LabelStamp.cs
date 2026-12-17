using System;
using System.Text.RegularExpressions;

namespace Emby.Plugin.DanmuApi.Danmu
{
    /// <summary>
    /// Picker-label stamping decisions, Emby-independent so the
    /// offline TestApp can cover them.
    ///
    /// Why this exists (2026-12-11, Miller's screenshots, plugin
    /// v0.1.21 during a library scan): both Emby for Android
    /// 3.5.55 and the web picker showed "Chinese Simplified
    /// (ASS)" as the big line with "iPad[YoukuDanmuApi]" (small
    /// line, underscore stripped) below. That is exactly Emby
    /// 4.10's filename-derived stream (Language=zh-CN from the
    /// .chs token, Title from the bracket token with the
    /// underscore removed) — i.e. the stamper's Language write
    /// was absent or had been wiped by a refresh. Clone proof:
    /// with Language stamped, the web picker dropdown shows
    /// "iPad[Renren_DanmuApi] (ASS)" verbatim; a metadata
    /// refresh wipes Language back to zh-CN and the old
    /// ensure-loop (10 s x 20, stop after 2 stable checks)
    /// could already have exited — during a mass scan the
    /// stream may also enter the list minutes after the file
    /// is written, after the loop gave up.
    ///
    /// Fix shape: stamp BOTH Language (big line / DisplayTitle)
    /// and Title (small line, exact underscore token), keep
    /// the ensure window open for minutes with a renewable
    /// deadline, re-trigger on playback start, and run a
    /// startup + once-nightly library audit that re-stamps any
    /// danmu stream whose stored fields drifted.
    /// </summary>
    public static class LabelStamp
    {
        // <stem>.iPad[<Platform>_DanmuApi].chs.ass (small track)
        // <stem>.TV[<Platform>_DanmuApi].chs.ass   (TV track)
        // <stem>.chs[<Platform>_DanmuApi].chs.ass  (legacy small)
        // interim <stem>.chs[<Platform>_DanmuApiTV].chs.ass
        private static readonly Regex SidecarPattern = new Regex(
            @"\.(iPad|TV|chs)\[([A-Za-z0-9]+)_DanmuApi(TV)?\]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Expected picker label token for a danmu
        /// sidecar path, e.g. "iPad[Youku_DanmuApi]" /
        /// "TV[Youku_DanmuApi]"; null when the path is not a
        /// recognised danmu sidecar name.</summary>
        public static string ExpectedLabel(string sidecarPath)
        {
            if (string.IsNullOrEmpty(sidecarPath)) return null;
            var name = sidecarPath.Replace('\\', '/');
            var slash = name.LastIndexOf('/');
            if (slash >= 0) name = name.Substring(slash + 1);
            var match = SidecarPattern.Match(name);
            if (!match.Success) return null;
            var tv = string.Equals(match.Groups[1].Value, "TV",
                         StringComparison.OrdinalIgnoreCase) ||
                     match.Groups[3].Success;
            return DanmuService.SubtitleLanguage(match.Groups[2].Value, tv);
        }

        /// <summary>True when the stored stream fields do not yet
        /// carry the exact label in both Language and Title.</summary>
        public static bool NeedsStamp(string language, string title, string label)
        {
            if (string.IsNullOrEmpty(label)) return false;
            return !string.Equals(language, label,
                       StringComparison.OrdinalIgnoreCase) ||
                   !string.Equals(title, label,
                       StringComparison.OrdinalIgnoreCase);
        }

        // ---- Default-track flag (v0.1.27) ----
        //
        // Emby for Android 3.5.55 on SHIELD never attaches a
        // remote controller during playback, so the auto-select
        // command only landed in 1 of 4 playbacks (Miller's
        // v0.1.25 log); Emby for iOS on iPad reports
        // SupportsRemoteControl=true and switches reliably.
        // Robust shape: mark the TV danmu stream IsDefault so
        // every client starts on it with no command at all, and
        // let auto-select switch small clients back to the iPad
        // track over their reliable command channel.

        /// <summary>True when the sidecar path is the TV danmu
        /// track (TV[...] or interim ..._DanmuApiTV] name).</summary>
        public static bool IsTvSidecar(string sidecarPath)
        {
            if (string.IsNullOrEmpty(sidecarPath)) return false;
            var name = sidecarPath.Replace('\\', '/');
            var slash = name.LastIndexOf('/');
            if (slash >= 0) name = name.Substring(slash + 1);
            var match = SidecarPattern.Match(name);
            if (!match.Success) return false;
            return string.Equals(match.Groups[1].Value, "TV",
                       StringComparison.OrdinalIgnoreCase) ||
                   match.Groups[3].Success;
        }

        /// <summary>Desired IsDefault/IsForced flags for danmu
        /// streams: always false. Miller constraint (2026-12-11):
        /// picker labels stay exactly
        /// "iPad[<Platform>_DanmuApi] (ASS)" /
        /// "TV[<Platform>_DanmuApi] (ASS)", and clone proof shows
        /// IsDefault renders "(Default ASS)", IsForced "(Forced
        /// ASS)", both "(Default Forced ASS)" — any flag breaks
        /// the exact label. So the stamper actively clears both
        /// flags on danmu streams (also repairs flags set by
        /// other tools); initial-selection leverage comes from
        /// stream order (NeedsIndexSwap) instead. Null for
        /// non-danmu paths: those flags are never touched.</summary>
        public static bool? ExpectedIsDefault(string sidecarPath,
            bool tvTrackAsDefault)
        {
            if (ExpectedLabel(sidecarPath) == null) return null;
            return false;
        }

        /// <summary>Desired IsForced flag: always false, see
        /// ExpectedIsDefault (exact-label constraint).</summary>
        public static bool? ExpectedIsForced(string sidecarPath,
            bool tvTrackAsDefault)
        {
            return ExpectedIsDefault(sidecarPath, tvTrackAsDefault);
        }

        /// <summary>NeedsStamp including the IsDefault flag, so a
        /// refresh that resets stream flags (or toggling
        /// TvTrackAsDefault) is repaired by the same ensure loop
        /// and nightly audit that fix Language/Title.</summary>
        public static bool NeedsStamp(string language, string title,
            string label, bool isDefault, bool? expectedIsDefault)
        {
            if (NeedsStamp(language, title, label)) return true;
            return expectedIsDefault.HasValue &&
                   isDefault != expectedIsDefault.Value;
        }

        /// <summary>NeedsStamp including IsDefault + IsForced.</summary>
        public static bool NeedsStamp(string language, string title,
            string label, bool isDefault, bool isForced,
            bool? expectedFlag)
        {
            if (NeedsStamp(language, title, label, isDefault,
                    expectedFlag))
                return true;
            return expectedFlag.HasValue &&
                   isForced != expectedFlag.Value;
        }

        /// <summary>Whether the TV danmu stream should take the
        /// small track's (lower) stream index. Clone proof
        /// (4.10.2.0): IsDefault alone does NOT drive
        /// PlaybackInfo DefaultSubtitleStreamIndex under the
        /// default SubtitleMode=Smart (returns null; only
        /// Always honours IsDefault), and a remembered subtitle
        /// selection (by index) overrides it — Miller's SHIELD
        /// kept starting on the iPad track. Putting the TV
        /// track first makes first-track picks and remembered
        /// indexes land on TV; auto-select still switches small
        /// clients back by path-derived index. Only external
        /// danmu streams are ever swapped; embedded streams and
        /// non-danmu subtitles keep their indexes. Turning
        /// TvTrackAsDefault off does not swap back — a library
        /// refresh rebuild restores filename order.</summary>
        public static bool NeedsIndexSwap(int smallIndex, int tvIndex,
            bool tvTrackAsDefault)
        {
            return tvTrackAsDefault && tvIndex > smallIndex;
        }

        // ---- Ensure-loop window policy (seconds) ----

        /// <summary>Minimum time the ensure loop stays alive
        /// even when the label looks stable, so a late library
        /// monitor refresh (~90 s after the file change, later
        /// under scan load) is still caught.</summary>
        public const int MinWindowSeconds = 180;

        /// <summary>Default deadline from loop start / last
        /// re-trigger. Covers streams that only enter the list
        /// minutes after a mass-scan write.</summary>
        public const int DefaultWindowSeconds = 480;

        /// <summary>Hard cap so a pathological refresh storm
        /// cannot keep a loop alive forever; the nightly audit
        /// is the backstop after that.</summary>
        public const int MaxWindowSeconds = 1200;

        /// <summary>Delay before the next check given elapsed
        /// seconds: fast at first (label usually lands within
        /// seconds), slower later to bound DB polling when
        /// hundreds of loops run during a mass scan.</summary>
        public static int NextDelaySeconds(int elapsedSeconds)
        {
            if (elapsedSeconds < 30) return 5;
            if (elapsedSeconds < 120) return 10;
            return 20;
        }

        /// <summary>Whether the ensure loop may exit: label
        /// stable for at least 2 consecutive checks AND the
        /// minimum window has elapsed, or the (renewable)
        /// deadline / hard cap has passed.</summary>
        public static bool ShouldExit(int elapsedSeconds, int stableChecks,
            int deadlineSeconds)
        {
            if (elapsedSeconds >= MaxWindowSeconds) return true;
            if (stableChecks >= 2 && elapsedSeconds >= MinWindowSeconds)
                return true;
            return elapsedSeconds >= deadlineSeconds && stableChecks >= 1;
        }

        // ---- Nightly audit schedule ----

        /// <summary>Next daily audit time in server-local wall
        /// clock for the configured hour (0-23), strictly after
        /// <paramref name="nowLocal"/>; null when disabled
        /// (hour outside 0-23, e.g. -1). Computed from the
        /// calendar date each time, so the audit stays at the
        /// same local hour across DST changes; the caller waits
        /// in short chunks and recomputes, which also picks up
        /// settings changes without a restart.</summary>
        public static DateTime? NextNightlyAudit(DateTime nowLocal, int hour)
        {
            if (hour < 0 || hour > 23) return null;
            var candidate = nowLocal.Date.AddHours(hour);
            return candidate > nowLocal ? candidate : candidate.AddDays(1);
        }
    }
}
