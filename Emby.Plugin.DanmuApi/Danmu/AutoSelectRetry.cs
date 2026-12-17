using System;

namespace Emby.Plugin.DanmuApi.Danmu
{
    /// <summary>What the auto-select loop should do after one
    /// observation of the playing session.</summary>
    public enum AutoSelectAction
    {
        /// <summary>Send (or resend) SetSubtitleStreamIndex now.</summary>
        Send,
        /// <summary>Target track not in the stream list yet, or all
        /// sends used up and still verifying; observe again later.</summary>
        Wait,
        /// <summary>Selection now equals the target after at least
        /// one send: delivery confirmed, stop.</summary>
        Confirmed,
        /// <summary>Target was already selected before any send.</summary>
        AlreadySelected,
        /// <summary>Selection changed to an index that is neither the
        /// baseline nor the target: the user picked manually, stop
        /// and never fight it.</summary>
        ManualStop,
        /// <summary>A remote controller is attached and the client
        /// declared a SupportedCommands list without
        /// SetSubtitleStreamIndex: retrying cannot help.</summary>
        UnsupportedStop
    }

    /// <summary>
    /// Retry/verify decision logic for dual-track auto-select,
    /// Emby-independent so the offline TestApp can cover it.
    ///
    /// Why this exists (real log, 2026-12-10, Emby for Android
    /// 3.5.55 on SHIELD): classification was right and the plugin
    /// sent SetSubtitleStreamIndex once at +3 s, but the session
    /// had no remote controller attached
    /// (SupportsRemoteControl=false), the command was dropped, and
    /// the client stayed on the small track. One send is not
    /// delivery. This state machine keeps sending on the caller's
    /// schedule (the websocket controller may attach later, or an
    /// early command may be dropped while the player starts) and
    /// verifies effect through the session's reported
    /// SubtitleStreamIndex: success is the selection actually
    /// becoming the target index, not the send returning.
    ///
    /// Manual-change protection: a selection change to an index
    /// that is neither the baseline nor the target stops the loop.
    /// A null/-1 baseline becoming a real index is the server
    /// reporting its default selection, adopted as the new
    /// baseline rather than treated as a manual pick.
    /// </summary>
    public class AutoSelectRetry
    {
        /// <summary>Send times (seconds after playback start when
        /// the target track is known early). Denser early than the
        /// old +3 s / every-7 s schedule: Miller's v0.1.25 SHIELD
        /// log showed delivery landing ~15 s in one playback and
        /// not within ~38 s in another (client polls / websocket
        /// attaches intermittently), so early sends are cheap
        /// insurance and late sends cover slow attachment.</summary>
        public static readonly double[] SendOffsetsSeconds =
            { 1, 3, 6, 10, 15, 22, 30, 45, 60, 90, 120 };

        /// <summary>Total auto-select window; after the last send
        /// at +120 s the loop keeps verifying until here so a
        /// late-applied selection still confirms.</summary>
        public const double WindowSeconds = 150;

        public const int DefaultMaxSends = 11;

        private readonly int _maxSends;
        private bool _baselineSet;
        private int? _baselineIndex;
        private double? _scheduleStartElapsed;

        public AutoSelectRetry(int maxSends = DefaultMaxSends)
        {
            _maxSends = maxSends > 0 ? maxSends : DefaultMaxSends;
        }

        /// <summary>Commands sent so far (incremented when Observe
        /// returns Send).</summary>
        public int Sends { get; private set; }

        public int MaxSends
        {
            get { return _maxSends; }
        }

        /// <summary>Baseline selection (initial index, with the
        /// null/-1 -&gt; real-index default adoption applied).</summary>
        public int? BaselineIndex
        {
            get { return _baselineIndex; }
        }

        /// <summary>Elapsed time at which the next send becomes
        /// due, or null when no send is scheduled (target not
        /// seen yet, or all sends used). When the target track
        /// only enters the stream list late, the schedule starts
        /// at first sight: first send immediately, then the same
        /// offset spacing from there.</summary>
        public double? NextSendDueElapsedSeconds
        {
            get
            {
                if (!_scheduleStartElapsed.HasValue || Sends >= _maxSends)
                    return null;
                var idx = Sends < SendOffsetsSeconds.Length
                    ? Sends : SendOffsetsSeconds.Length - 1;
                return _scheduleStartElapsed.Value +
                       SendOffsetsSeconds[idx] - SendOffsetsSeconds[0];
            }
        }

        /// <summary>
        /// Observe one poll of the session and decide the next
        /// step. commandSupported is null when the client declared
        /// no SupportedCommands list (unknown), otherwise whether
        /// SetSubtitleStreamIndex is listed. While no remote
        /// controller is attached the declared list may be stale or
        /// empty, so an unsupported declaration only stops the loop
        /// once a controller is actually attached; until then sends
        /// keep being attempted on schedule.
        /// </summary>
        public AutoSelectAction Observe(int? currentIndex, int? targetIndex,
            bool supportsRemoteControl, bool? commandSupported)
        {
            // Untimed callers (older tests): advance a virtual
            // clock to the next due send so each call may send.
            var elapsed = NextSendDueElapsedSeconds ??
                          (_scheduleStartElapsed ?? SendOffsetsSeconds[0]);
            return Observe(elapsed, currentIndex, targetIndex,
                supportsRemoteControl, commandSupported);
        }

        /// <summary>Timed observation: elapsedSeconds is time
        /// since playback start. A send is only returned once
        /// its scheduled offset is due; before that, Wait (the
        /// caller still gets confirm/manual detection at every
        /// poll).</summary>
        public AutoSelectAction Observe(double elapsedSeconds,
            int? currentIndex, int? targetIndex,
            bool supportsRemoteControl, bool? commandSupported)
        {
            // Effect verification first: selection == target is
            // success whether we sent or it was already right, and
            // is never a "manual change".
            if (targetIndex.HasValue && currentIndex.HasValue &&
                currentIndex.Value == targetIndex.Value)
            {
                return Sends > 0
                    ? AutoSelectAction.Confirmed
                    : AutoSelectAction.AlreadySelected;
            }

            if (!_baselineSet)
            {
                _baselineSet = true;
                _baselineIndex = currentIndex;
            }
            else if (!currentIndex.HasValue &&
                     _baselineIndex.HasValue && _baselineIndex.Value >= 0)
            {
                // Real baseline -> null is the client transiently
                // reporting no selection (player rebuffering /
                // stream switch in flight), not the user turning
                // subtitles off — that reports -1. Keep the
                // baseline and keep waiting; sending into the
                // unset state could fight a manual choice, and
                // stopping here was a false manual-change.
                return AutoSelectAction.Wait;
            }
            else if (currentIndex != _baselineIndex)
            {
                var wasUnset = !_baselineIndex.HasValue ||
                               _baselineIndex.Value < 0;
                var isReal = currentIndex.HasValue && currentIndex.Value >= 0;
                if (wasUnset && isReal)
                {
                    // Server reporting its default selection.
                    _baselineIndex = currentIndex;
                }
                else
                {
                    // Changed to neither baseline nor target
                    // (target equality handled above): manual pick,
                    // including turning subtitles off.
                    return AutoSelectAction.ManualStop;
                }
            }

            if (!targetIndex.HasValue)
            {
                // Danmu track not in the stream list yet (prefetch
                // or library refresh still running). Schedule
                // starts when it first appears.
                return AutoSelectAction.Wait;
            }

            if (!_scheduleStartElapsed.HasValue)
            {
                // First sight of the target: anchor the schedule
                // so the first send is due now if we are already
                // past the first offset, else at that offset.
                _scheduleStartElapsed = Math.Max(elapsedSeconds,
                    SendOffsetsSeconds[0]);
            }

            if (supportsRemoteControl && commandSupported.HasValue &&
                !commandSupported.Value)
            {
                return AutoSelectAction.UnsupportedStop;
            }

            if (Sends >= _maxSends)
            {
                // Out of sends; keep observing for a late-applied
                // selection until the caller's window ends.
                return AutoSelectAction.Wait;
            }

            var due = NextSendDueElapsedSeconds;
            if (due.HasValue && elapsedSeconds < due.Value - 0.001)
            {
                // Next scheduled send not due yet; keep verifying.
                return AutoSelectAction.Wait;
            }

            Sends++;
            return AutoSelectAction.Send;
        }
    }

    /// <summary>
    /// Dedupe for overlapping auto-select loops: a second
    /// PlaybackStart for the same session+item (resume, replay,
    /// client re-reporting start) supersedes the earlier loop
    /// instead of two loops sending interleaved commands and
    /// reading each other's selection changes as manual picks.
    /// Register returns a generation; a loop stays current only
    /// while its generation is the latest for its key.
    /// Emby-independent so the TestApp can cover it.
    /// </summary>
    public class AutoSelectLoopRegistry
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int>
            _generations =
                new System.Collections.Concurrent.ConcurrentDictionary<string, int>();

        public int Register(string sessionId, string itemId)
        {
            var key = (sessionId ?? string.Empty) + "|" +
                      (itemId ?? string.Empty);
            return _generations.AddOrUpdate(key, 1,
                (k, old) => old + 1);
        }

        public bool IsCurrent(string sessionId, string itemId, int generation)
        {
            var key = (sessionId ?? string.Empty) + "|" +
                      (itemId ?? string.Empty);
            int current;
            return _generations.TryGetValue(key, out current) &&
                   current == generation;
        }
    }
}
