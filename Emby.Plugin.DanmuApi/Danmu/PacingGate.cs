using System;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Plugin.DanmuApi.Danmu
{
    /// <summary>
    /// Pacing for AUTOMATIC danmu downloads (ItemAdded queue,
    /// scheduled scan, queued playback prefetch): pause between
    /// titles and back off hard when danmu_api answers 429/403,
    /// so a large library backfill does not hammer the upstream
    /// platforms through danmu_api and trip their anti-scraping
    /// rate limits (the home-broadband IP is what they see).
    /// Manual subtitle-provider search/download never touches
    /// this gate — the user is waiting on those.
    ///
    /// Semantics: the first automatic title runs immediately.
    /// After an automatic title finishes (success, no match or
    /// failure — anything that hit danmu_api), the next one may
    /// not start until interval seconds later. A 429/403 pushes
    /// the next allowed start to backoff seconds after the
    /// response, whichever is later. Local-only work (TV-track
    /// backfill, legacy rename) does not mark the gate.
    ///
    /// Delay and clock are injectable so tests do not wait real
    /// 10 s / 120 s.
    /// </summary>
    public class PacingGate
    {
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Func<DateTime> _utcNow;
        private readonly object _lock = new object();
        private DateTime? _nextAllowedUtc;

        public PacingGate(
            Func<TimeSpan, CancellationToken, Task> delay = null,
            Func<DateTime> utcNow = null)
        {
            _delay = delay ?? ((span, token) => Task.Delay(span, token));
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>Earliest UTC time the next automatic title may
        /// start, or null when nothing has run yet.</summary>
        public DateTime? NextAllowedUtc
        {
            get { lock (_lock) { return _nextAllowedUtc; } }
        }

        public static bool IsRateLimitStatus(int? statusCode)
        {
            return statusCode.HasValue &&
                   (statusCode.Value == 429 || statusCode.Value == 403);
        }

        /// <summary>Wait until the pacing window opens. No wait at
        /// all for the first title or when the interval has
        /// already elapsed while the previous title downloaded.</summary>
        public async Task WaitTurnAsync(Action<string> log,
            CancellationToken cancellationToken)
        {
            TimeSpan wait;
            lock (_lock)
            {
                if (!_nextAllowedUtc.HasValue) return;
                wait = _nextAllowedUtc.Value - _utcNow();
            }
            if (wait <= TimeSpan.Zero) return;
            if (log != null)
            {
                log("pacing: waiting " +
                    Math.Ceiling(wait.TotalSeconds) +
                    "s before next automatic danmu download");
            }
            await _delay(wait, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>An automatic title that hit danmu_api just
        /// finished; the next one waits interval seconds.</summary>
        public void MarkItemFinished(TimeSpan interval)
        {
            PushNextAllowed(interval);
        }

        /// <summary>danmu_api answered 429/403 during automatic
        /// work; pause backoff seconds before continuing.</summary>
        public void MarkRateLimited(TimeSpan backoff)
        {
            PushNextAllowed(backoff);
        }

        private void PushNextAllowed(TimeSpan span)
        {
            if (span < TimeSpan.Zero) span = TimeSpan.Zero;
            lock (_lock)
            {
                var candidate = _utcNow() + span;
                if (!_nextAllowedUtc.HasValue || candidate > _nextAllowedUtc.Value)
                {
                    _nextAllowedUtc = candidate;
                }
            }
        }
    }
}
