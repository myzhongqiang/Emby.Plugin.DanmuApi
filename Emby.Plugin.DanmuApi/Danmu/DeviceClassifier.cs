using System;

namespace Emby.Plugin.DanmuApi.Danmu
{
    public enum DanmuDeviceClass
    {
        /// <summary>Phone / tablet / web: the small-font track.</summary>
        Small,
        /// <summary>TV client across the room: the large-font track.</summary>
        Tv,
        /// <summary>Client without Emby remote-command support
        /// (Infuse, Reflix, ...): never auto-select, the user picks
        /// the track by hand.</summary>
        Unsupported
    }

    /// <summary>
    /// Classifies an Emby session's client/device for danmu track
    /// auto-selection. Emby-independent on purpose so the offline
    /// TestApp can cover it. Inputs are the session's Client name,
    /// DeviceName and DeviceType strings, any of which may be null.
    /// </summary>
    public static class DeviceClassifier
    {
        // Third-party clients that do not implement Emby's
        // SetSubtitleStreamIndex remote command. Checked first: an
        // Infuse session on Apple TV is still not controllable.
        private static readonly string[] UnsupportedClients =
        {
            "infuse", "reflix", "kodi", "vlc", "mpv", "potplayer",
            "mx player", "nplayer", "fileball", "vidhub", "senplayer"
        };

        private static readonly string[] TvMarkers =
        {
            "android tv", "google tv", "fire tv", "apple tv",
            "emby for android tv", "emby theater", "shield",
            "bravia", "webos", "tizen", "roku", "chromecast",
            "smart tv", " tv", "tv "
        };

        public static DanmuDeviceClass Classify(string client, string deviceName,
            string deviceType)
        {
            var c = (client ?? string.Empty).Trim().ToLowerInvariant();
            var d = (deviceName ?? string.Empty).Trim().ToLowerInvariant();
            var t = (deviceType ?? string.Empty).Trim().ToLowerInvariant();

            foreach (var marker in UnsupportedClients)
            {
                if (c.Contains(marker)) return DanmuDeviceClass.Unsupported;
            }

            // DeviceType is Emby's own classification when present
            // ("TV", "Mobile", "Tablet", "Desktop", ...).
            if (t == "tv" || t.Contains("television")) return DanmuDeviceClass.Tv;

            var haystack = " " + c + " " + d + " ";
            foreach (var marker in TvMarkers)
            {
                if (haystack.Contains(marker)) return DanmuDeviceClass.Tv;
            }

            return DanmuDeviceClass.Small;
        }
    }
}
