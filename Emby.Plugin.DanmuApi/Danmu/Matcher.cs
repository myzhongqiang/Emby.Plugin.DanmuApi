using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Plugin.DanmuApi.Danmu
{
/// <summary>
/// Match-candidate construction and the auto-match walk.
/// Direct port of the Kodi plugin's kodiutil.py (v0.2.7), whose
/// behaviour was verified live against danmu_api:
/// - /match on a bare show name silently returns episode 1, so bare
/// show names that prefix a longer candidate are dropped.
/// - A raw bracket release name is never sent to /match; only its
/// cleaned segments (and show+title combos) are.
/// - A matched source entry can serve zero comments, so building
/// walks up to 6 episode ids across sources until one has danmu.
/// </summary>
public class Matcher
{
private readonly DanmuApiClient _api;
private readonly Action<string> _log;

public Matcher(DanmuApiClient api, Action<string> log = null)
{
_api = api;
_log = log?? (msg => {});
}

/// <summary>Automatic-download mode: a 429/403 from danmu_api
/// aborts the whole title immediately (the pacing gate then
/// pauses before the next title) instead of being logged and
/// walked past variant by variant, which would keep hitting a
/// server that just asked us to stop. Manual provider searches
/// leave this off and keep the forgiving walk.</summary>
public bool AbortOnRateLimit { get; set; }

/// <summary>How many danmu_api calls failed with an error
/// (network / timeout / HTTP) during the current pipeline run,
/// as opposed to answering cleanly with no hits. The caller
/// uses this to tell a genuine "no danmu exists" (safe to
/// record in the not-found skip store) from "the server could
/// not be asked properly" (must retry next time). Reset by
/// DanmuService at the start of each pipeline run.</summary>
public int ErrorCount { get; private set; }

public void ResetErrors() { ErrorCount = 0; }

private static readonly Regex[] CleanPatterns =
{
new Regex(@"剧场版\s*\d+"),
new Regex(@"[-_]?(1080p|720p|2160p|4k|480p)", RegexOptions.IgnoreCase),
new Regex(@"[-_]?(bdrip|bluray|web-dl|hdtv|x264|x265|hevc)", RegexOptions.IgnoreCase)
};

private static readonly Regex JunkSegment =
new Regex(@"字幕组|简繁|繁简|简日|繁日|双语|多语|内嵌|外挂|PGS");

private static readonly Regex BracketSegment =
            new Regex("\\[(?<seg>[^\\]]+)\\]|【(?<seg>[^】]+)】");

/// <summary>Extra match candidates with decorations removed.</summary>
public static List<string> CleanVariants(string name)
{
var variants = new List<string>();
if (string.IsNullOrEmpty(name)) return variants;

var segmentMatches = BracketSegment.Matches(name);
if (segmentMatches.Count > 0)
{
// Bracket release name: only the segments are usable.
var cleanedSegments = new List<string>();
foreach (Match match in segmentMatches)
{
var segment = match.Groups[1].Value;
if (JunkSegment.IsMatch(segment)) continue;
var seg = segment;
foreach (var pattern in CleanPatterns) seg = pattern.Replace(seg, string.Empty);
seg = Regex.Replace(seg, @"\s{2,}", " ").Trim(' ', '-', '_');
if (seg.Length > 0)
{
cleanedSegments.Add(seg);
variants.Add(seg);
}
}

// Fansub order is [group][show][title]...: combine a leading
// segment with a later one, later segment first so the
// show+title pair lands early in the list.
for (var j = 1; j < cleanedSegments.Count; j++)
{
for (var i = 0; i < Math.Min(j, 2); i++)
{
var combo = cleanedSegments[i] + " " + cleanedSegments[j];
if (!variants.Contains(combo)) variants.Add(combo);
}
}
return variants;
}

var cleaned = name;
foreach (var pattern in CleanPatterns) cleaned = pattern.Replace(cleaned, string.Empty);
cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim(' ', '-', '_');
if (cleaned.Length > 0 && cleaned!= name) variants.Add(cleaned);

foreach (var sep in new[] { "：", ":"})
{
var idx = cleaned.IndexOf(sep, StringComparison.Ordinal);
if (idx >= 0)
{
var tail = cleaned.Substring(idx + sep.Length).Trim();
if (tail.Length > 0 && tail!= cleaned &&!variants.Contains(tail))
{
variants.Add(tail);
}
}
}

var spaceIdx = cleaned.IndexOf(' ');
if (spaceIdx > 0)
{
var head = cleaned.Substring(0, spaceIdx);
var rest = cleaned.Substring(spaceIdx + 1);
if (head.Length >= 2 && rest.Length > 0 &&!variants.Contains(rest))
{
variants.Add(rest);
}
}
return variants;
}

/// <summary>Build the ordered /match fileName candidates for a video.</summary>
public static List<string> CandidateFileNames(VideoInfo info)
{
var candidates = new List<string>();
var show = (info.TvShow?? string.Empty).Trim();
var title = (info.Title?? string.Empty).Trim();
var season = info.Season;
var episode = info.Episode;

if (show.Length > 0 && episode > 0)
{
candidates.Add(season > 0
? string.Format("{0} S{1:00}E{2:00}", show, season, episode)
: string.Format("{0} E{1:00}", show, episode));
}

var fileName = (info.FileName?? string.Empty).Trim();
if (fileName.Length > 0)
{
// danmu_api parses SxxExx itself; strip only the extension.
var dot = fileName.LastIndexOf('.');
if (dot > 0) fileName = fileName.Substring(0, dot);
candidates.Add(fileName);
}

if (show.Length > 0 && title.Length > 0 && title!= show)
{
candidates.Add(show + " " + title);
}
if (title.Length > 0) candidates.Add(title);

var original = (info.OriginalTitle?? string.Empty).Trim();
if (original.Length > 0 &&!candidates.Contains(original)) candidates.Add(original);

var expanded = new List<string>();
foreach (var candidate in candidates)
{
if (!candidate.Contains("[") &&!candidate.Contains("【"))
{
expanded.Add(candidate);
}
foreach (var variant in CleanVariants(candidate))
{
if (!expanded.Contains(variant)) expanded.Add(variant);
}
}

var unique = new List<string>();
foreach (var candidate in expanded)
{
if (candidate.Length > 0 &&!unique.Contains(candidate)) unique.Add(candidate);
}

// Drop candidates that are just the show part of a longer one:
// /match on a bare show name happily returns EPISODE 1.
unique.RemoveAll(name => unique.Exists(other =>
other!= name && other.StartsWith(name + " ", StringComparison.Ordinal)));

if (unique.Count > 10) unique.RemoveRange(10, unique.Count - 10);
return unique;
}

/// <summary>All /search/episodes hits for this video, across sources.</summary>
public async Task<List<MatchDto>> EpisodeSearchResultsAsync(VideoInfo info,
CancellationToken cancellationToken)
{
var episodeArg = info.Episode > 0? info.Episode.ToString(): "movie";
var names = new List<string>();
foreach (var value in new[] { info.TvShow, info.Title, info.FileName})
{
var trimmed = (value?? string.Empty).Trim();
if (trimmed.Length > 0 &&!names.Contains(trimmed)) names.Add(trimmed);
foreach (var variant in CleanVariants(trimmed))
{
if (!names.Contains(variant)) names.Add(variant);
}
}

var results = new List<MatchDto>();
var seen = new HashSet<long>();
var tried = 0;
foreach (var name in names)
{
if (tried >= 5 || results.Count >= 8) break;
if (IsJunkSearchName(name)) continue;
// One /search/episodes call already returns every platform's
// episode for that name, so once a name produces hits the
// remaining variants (cleaned titles, raw file names) only
// re-find the same episodes at full server cost each. Stop at
// the first productive name; this took whole searches from
// ~10 API calls to ~2.
if (results.Count > 0) break;
tried++;
try
{
var hits = await _api.SearchEpisodesAsync(name, episodeArg, cancellationToken)
.ConfigureAwait(false);
foreach (var hit in hits)
{
if (hit.EpisodeId!= 0 && seen.Add(hit.EpisodeId)) results.Add(hit);
}
}
catch (DanmuApiException ex)
{
if (AbortOnRateLimit && ex.IsRateLimitedOrForbidden) throw;
ErrorCount++;
_log("search failed for '" + name + "': " + ex.Message);
}
}

// danmu_api's source coverage is flaky: a name that misses
// once often hits on a straight retry (a source platform was
// slow or errored inside the aggregate search). When every
// variant came back empty, give the primary name one more
// chance before callers fall back to the slow /match walk.
if (results.Count == 0)
{
string primary = null;
foreach (var name in names)
{
if (!IsJunkSearchName(name)) { primary = name; break; }
}
if (primary != null)
{
try
{
_log("search empty for all variants; retrying '" + primary + "' once");
var hits = await _api.SearchEpisodesAsync(primary, episodeArg, cancellationToken, true)
.ConfigureAwait(false);
foreach (var hit in hits)
{
if (hit.EpisodeId!= 0 && seen.Add(hit.EpisodeId)) results.Add(hit);
}
}
catch (DanmuApiException ex)
{
if (AbortOnRateLimit && ex.IsRateLimitedOrForbidden) throw;
ErrorCount++;
_log("search retry failed for '" + primary + "': " + ex.Message);
}
}
}
return results;
}

/// <summary>Names that can only waste a /search/episodes call:
/// leftover file-name fragments ("2.0.strm") and raw release file
/// names stuffed with scene tags. A name with CJK characters is
/// always plausible and never junk.</summary>
public static bool IsJunkSearchName(string name)
{
if (string.IsNullOrEmpty(name) || name.Length < 2) return true;
if (name.IndexOf(".strm", StringComparison.OrdinalIgnoreCase) >= 0) return true;
var hasCjk = false;
foreach (var ch in name)
{
if (ch >= '\u4e00' && ch <= '\u9fff') { hasCjk = true; break; }
}
if (hasCjk) return false;
var tags = 0;
foreach (var tag in new[] { "2160p", "1080p", "720p", "WEB-DL", "HDR", "H265", "H.265",
"H264", "H.264", "EAC3", "DDP", "REMUX", "fps", "WEBDL" })
{
if (name.IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0) tags++;
}
return tags >= 2;
}

/// <summary>Try the /match candidates in order; fall back to the
/// first /search/episodes hit. Returns null when nothing matches.</summary>
public async Task<MatchDto> AutoMatchAsync(VideoInfo info, CancellationToken cancellationToken)
{
foreach (var name in CandidateFileNames(info))
{
try
{
var match = await _api.MatchAsync(name, cancellationToken).ConfigureAwait(false);
if (match!= null)
{
_log("matched '" + name + "' -> episode " + match.EpisodeId +
" (" + match.AnimeTitle + " / " + match.EpisodeTitle + ")");
return match;
}
}
catch (DanmuApiException ex)
{
if (AbortOnRateLimit && ex.IsRateLimitedOrForbidden) throw;
ErrorCount++;
_log("match failed for '" + name + "': " + ex.Message);
}
}

var results = await EpisodeSearchResultsAsync(info, cancellationToken).ConfigureAwait(false);
if (results.Count > 0)
{
var first = results[0];
_log("search fallback -> episode " + first.EpisodeId +
" (" + first.AnimeTitle + " / " + first.EpisodeTitle + ")");
return first;
}
return null;
}
}
}
