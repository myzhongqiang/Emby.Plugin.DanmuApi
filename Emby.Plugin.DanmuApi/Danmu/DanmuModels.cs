using System.Collections.Generic;
using System.Runtime.Serialization;

namespace Emby.Plugin.DanmuApi.Danmu
{
    [DataContract]
    public class MatchDto
    {
        [DataMember(Name = "episodeId")] public long EpisodeId { get; set; }
        [DataMember(Name = "animeId")] public long AnimeId { get; set; }
        [DataMember(Name = "animeTitle")] public string AnimeTitle { get; set; }
        [DataMember(Name = "episodeTitle")] public string EpisodeTitle { get; set; }
        [DataMember(Name = "typeDescription")] public string TypeDescription { get; set; }
    }

    [DataContract]
    internal class MatchResponse
    {
        [DataMember(Name = "success")] public bool Success { get; set; }
        [DataMember(Name = "isMatched")] public bool IsMatched { get; set; }
        [DataMember(Name = "matches")] public List<MatchDto> Matches { get; set; }
    }

    [DataContract]
    internal class EpisodeDto
    {
        [DataMember(Name = "episodeId")] public long EpisodeId { get; set; }
        [DataMember(Name = "episodeTitle")] public string EpisodeTitle { get; set; }
    }

    [DataContract]
    internal class AnimeDto
    {
        [DataMember(Name = "animeId")] public long AnimeId { get; set; }
        [DataMember(Name = "animeTitle")] public string AnimeTitle { get; set; }
        [DataMember(Name = "typeDescription")] public string TypeDescription { get; set; }
        [DataMember(Name = "episodes")] public List<EpisodeDto> Episodes { get; set; }
    }

    [DataContract]
    internal class SearchEpisodesResponse
    {
        [DataMember(Name = "success")] public bool Success { get; set; }
        [DataMember(Name = "animes")] public List<AnimeDto> Animes { get; set; }
    }

    [DataContract]
    public class CommentDto
    {
        /// <summary>dandanplay "p" field: "time,mode,color,..." —
        /// mode 1 = scroll, 4 = bottom, 5 = top; color is decimal RGB.</summary>
        [DataMember(Name = "p")] public string P { get; set; }
        [DataMember(Name = "m")] public string M { get; set; }
    }

    [DataContract]
    internal class CommentResponse
    {
        [DataMember(Name = "count")] public int Count { get; set; }
        [DataMember(Name = "comments")] public List<CommentDto> Comments { get; set; }
    }

    /// <summary>Everything the matcher needs to know about a video.
    /// Mirrors the info dict of the Kodi plugin.</summary>
    public class VideoInfo
    {
        public string TvShow { get; set; }
        public string Title { get; set; }
        public string OriginalTitle { get; set; }
        public int Season { get; set; } = -1;
        public int Episode { get; set; } = -1;
        /// <summary>File name without directory (extension allowed).</summary>
        public string FileName { get; set; }
    }

    public class DanmuResult
    {
        public long EpisodeId { get; set; }
        public string AnimeTitle { get; set; }
        public string EpisodeTitle { get; set; }
        /// <summary>Source platform key parsed from the api's
        /// "animeTitle ... from &lt;platform&gt;" suffix (tencent, bilibili,
        /// iqiyi, ...), or null when the title carries none.</summary>
        public string Platform { get; set; }
        public string AssText { get; set; }
        public int Count { get; set; }
        /// <summary>Raw comments the ASS was built from, when the api
        /// answered JSON. Lets the TV track be regenerated at its own
        /// font size (row layout recomputed) instead of rescaling the
        /// small track's ASS. Null when the server answered ASS text
        /// directly.</summary>
        public List<CommentDto> Comments { get; set; }
    }
}
