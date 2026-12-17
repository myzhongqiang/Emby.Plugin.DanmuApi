using System.Collections.Generic;

namespace Emby.Plugin.DanmuApi.Danmu
{
    /// <summary>
    /// Decision logic for clearing Emby's remembered subtitle
    /// selection (UserItemData.SubtitleStreamIndex) when it points
    /// at a danmu track. The remembered index is per user + item
    /// (not per device) and overrides the server default, so a
    /// selection made on the tablet drags the TV back to the
    /// small track and vice versa. Miller authorised clearing
    /// danmu-pointing remembered selections in the nightly audit
    /// (2026-12-12); selections pointing at non-danmu subtitles
    /// and subtitle-off (-1 / null) are the user's own choice
    /// and are preserved. Emby-independent for TestApp coverage.
    /// </summary>
    public static class RememberedSelection
    {
        /// <summary>True when the remembered index should be
        /// cleared: it is set, subtitles are not off, and it
        /// points at one of this item's danmu stream indexes
        /// (iPad or TV track, in their current stream order).</summary>
        public static bool ShouldClear(int? rememberedIndex,
            ICollection<int> danmuStreamIndexes)
        {
            if (!rememberedIndex.HasValue || rememberedIndex.Value < 0)
                return false;
            if (danmuStreamIndexes == null || danmuStreamIndexes.Count == 0)
                return false;
            return danmuStreamIndexes.Contains(rememberedIndex.Value);
        }
    }
}
